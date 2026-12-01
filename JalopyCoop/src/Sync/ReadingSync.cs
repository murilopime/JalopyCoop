using System;
using System.IO;
using HarmonyLib;
using JalopyCoop.Net;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Mapa e papéis (MapLogicC, MagazineLogicC: folha do carro, catálogos, prancheta): mostra ao outro jogador que este está
    /// lendo. No jogo de quem vê aparece uma cópia só visual, na frente do rosto do modelo, e o original some do lugar.
    /// A cópia não tem scripts, colisão nem som, e o original continua clicável: os dois podem ler ao mesmo tempo.
    /// Só por evento (abriu/fechou); por quadro, só segue a cabeça enquanto o outro lê.
    /// </summary>
    [DefaultExecutionOrder(200)] // depois do HostPuppet e do olhar do tio (LateUpdate)
    public class ReadingSync : MonoBehaviour
    {
        private static ReadingSync instance;

        // distância mínima do centro da cabeça do modelo (o osso fica dentro da cabeça; a câmera de quem lê, não)
        private const float MinForward = 0.8f;

        // eu lendo
        private MapLogicC myMap;
        private MagazineLogicC myPaper;
        private bool opened, sentOpen;
        private float since;

        // o outro lendo
        private GameObject copy;
        private Vector3 offset;
        private Quaternion turn;
        private Component original;
        private Renderer[] hidden;

        private void Awake() { instance = this; }

        private void Start()
        {
            var net = CoopNet.Instance;
            net.OnReliableData += OnReliableData;
            net.OnConnectionChanged += c => { StopShowing(); myMap = null; myPaper = null; sentOpen = false; };
            SceneManager.sceneLoaded += (s, m) => { StopShowing(); myMap = null; myPaper = null; sentOpen = false; };
        }

        // ================= eu lendo =================

        /// <summary>O livro está indo para a frente da câmera (a câmera já virou).</summary>
        internal static void Opening(MapLogicC map, MagazineLogicC paper)
        {
            if (instance == null) return;
            try { instance.Begin(map, paper); }
            catch (Exception e) { Plugin.Log.LogError("Lendo: " + e); }
        }

        internal static void Opened(Component c)
        {
            if (instance != null && (c == (Component)instance.myMap || c == (Component)instance.myPaper)) instance.opened = true;
        }

        private void Begin(MapLogicC map, MagazineLogicC paper)
        {
            Component c = map != null ? (Component)map : paper;
            if (original == c) ShowOriginal(); // o outro lê o mesmo: o meu precisa aparecer na minha mão
            var net = CoopNet.Instance;
            var cam = GameRefs.Cam;
            var hold = map != null ? map.holdingPosition : paper.holdingPosition;
            if (net == null || !net.Connected || cam == null || hold == null) return;
            myMap = map; myPaper = paper; opened = false; since = Time.realtimeSinceStartup; sentOpen = true;
            var inv = Quaternion.Inverse(cam.transform.rotation);
            var pos = inv * (hold.position - cam.transform.position);
            var rot = inv * hold.rotation;
            net.SendReliable(Msg.ReadOpen, w =>
            {
                w.Write(map != null);
                JoinSync.WriteAddress(w, c.transform);
                w.Write(c.name);
                NetIO.Put(w, pos); NetIO.Put(w, rot);
            });
            Plugin.Log.LogInfo("Lendo: abri " + c.name + " (na câmera: " + pos.ToString("0.00") + ").");
        }

        private void Update()
        {
            if (!sentOpen) return;
            bool done;
            if (myMap != null) done = opened && !myMap.isBookOpen;
            else if (myPaper != null) done = opened && !myPaper.isBookOpen;
            else done = true;
            if (!opened && Time.realtimeSinceStartup - since > 6f) done = true; // não abriu
            if (!done) return;
            sentOpen = false; myMap = null; myPaper = null;
            CoopNet.Instance.SendReliable(Msg.ReadClose);
            Plugin.Log.LogInfo("Lendo: fechei.");
        }

        // ================= o outro lendo =================

        private void OnReliableData(Msg type, BinaryReader r)
        {
            if (type != Msg.ReadOpen && type != Msg.ReadClose) return;
            try
            {
                StopShowing();
                if (type == Msg.ReadClose || !GameRefs.InGame) return;
                bool isMap = r.ReadBoolean();
                var t = JoinSync.ReadAddress(r, SceneManager.GetActiveScene().GetRootGameObjects());
                string name = r.ReadString();
                offset = NetIO.GetVector3(r); turn = NetIO.GetQuaternion(r);
                if (offset.z < MinForward) offset.z = MinForward;
                Component c = t == null ? null : isMap ? (Component)t.GetComponent<MapLogicC>() : t.GetComponent<MagazineLogicC>();
                if (c == null)
                {
                    // na minha mão agora (fora do lugar dele): acha pelo nome, só neste clique
                    foreach (var o in isMap ? (UnityEngine.Object[])FindObjectsOfType<MapLogicC>() : FindObjectsOfType<MagazineLogicC>())
                        if (o.name == name) { c = (Component)o; break; }
                }
                if (c == null) { Plugin.Log.LogWarning("Lendo: " + name + " sem par aqui."); return; }
                Show(c);
            }
            catch (Exception e) { StopShowing(); Plugin.Log.LogError("Lendo: " + e); }
        }

        private void Show(Component c)
        {
            var map = c as MapLogicC;
            var paper = c as MagazineLogicC;
            bool mine = sentOpen && (c == (Component)myMap || c == (Component)myPaper);

            // pai desligado: a cópia nasce sem rodar Awake/OnEnable de nenhum script do jogo
            var nest = new GameObject("JalopyCoop_Lendo");
            nest.SetActive(false);
            copy = nest;
            var go = (GameObject)Instantiate(c.gameObject, nest.transform);
            go.name = "Copia";
            // scripts saem em mais de uma passada: alguns exigem outro (RequireComponent)
            for (int pass = 0; pass < 4; pass++)
            {
                var list = go.GetComponentsInChildren<MonoBehaviour>(true);
                if (list.Length == 0) break;
                for (int i = list.Length - 1; i >= 0; i--) if (list[i] != null) DestroyImmediate(list[i]);
            }
            if (go.GetComponentsInChildren<MonoBehaviour>(true).Length > 0) { Plugin.Log.LogWarning("Lendo: sobrou script na cópia de " + c.name + "; não mostro."); StopShowing(); return; }
            foreach (var x in go.GetComponentsInChildren<AudioSource>(true)) DestroyImmediate(x);
            foreach (var x in go.GetComponentsInChildren<Collider>(true)) DestroyImmediate(x);
            foreach (var x in go.GetComponentsInChildren<Rigidbody>(true)) DestroyImmediate(x);
            foreach (var x in go.GetComponentsInChildren<Transform>(true)) { x.gameObject.layer = 0; x.gameObject.tag = "Untagged"; }

            if (map != null)
            {
                var rg = RouteGeneratorC.Global;
                if (rg != null && map.destinations != null && rg.routeLevel >= 0 && rg.routeLevel < map.destinations.Length)
                    ShowPart(c, go, map.destinations[rg.routeLevel]);
                FixGlow(c, go, map.book, map.startMaterial);
            }
            else if (paper != null)
            {
                if (paper.page != null && paper.page.Length > 0) ShowPart(c, go, paper.page[0]);
                if (paper.glowTargets != null) foreach (var g in paper.glowTargets) FixGlow(c, go, g, paper.startMaterial);
            }

            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = c.transform.lossyScale;
            go.SetActive(true);
            nest.SetActive(true);
            foreach (var an in go.GetComponentsInChildren<Animator>(true))
            {
                an.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                an.fireEvents = false;
                if (!an.isActiveAndEnabled || an.runtimeAnimatorController == null) continue;
                foreach (var p in an.parameters)
                    if (p.type == AnimatorControllerParameterType.Bool && (p.name == "isBookOpen" || p.name == "open")) an.SetBool(p.name, true);
            }

            original = c;
            if (!mine)
            {
                var all = c.GetComponentsInChildren<Renderer>(true);
                hidden = Array.FindAll(all, x => x.enabled);
                foreach (var x in hidden) x.enabled = false;
            }
            Place();
            Plugin.Log.LogInfo("Lendo: o outro jogador abriu " + c.name + " (" + go.GetComponentsInChildren<Renderer>().Length + " partes, distância " + offset.ToString("0.00") + ").");
        }

        private static Transform Twin(Component c, GameObject go, GameObject part)
        {
            if (part == null) return null;
            if (part.transform == c.transform) return go.transform;
            return part.transform.IsChildOf(c.transform) ? ItemSync.FollowPath(go.transform, ItemSync.PathFrom(c.transform, part.transform)) : null;
        }

        private static void ShowPart(Component c, GameObject go, GameObject part)
        {
            var t = Twin(c, go, part);
            if (t != null) t.gameObject.SetActive(true);
        }

        /// <summary>Se eu estava mirando nele, a cópia vinha brilhando.</summary>
        private static void FixGlow(Component c, GameObject go, GameObject part, Material m)
        {
            var t = Twin(c, go, part);
            var rd = t != null ? t.GetComponent<Renderer>() : null;
            if (rd != null && m != null) rd.sharedMaterial = m;
        }

        private void ShowOriginal()
        {
            if (hidden != null) foreach (var x in hidden) if (x != null) x.enabled = true;
            hidden = null;
        }

        private void StopShowing()
        {
            ShowOriginal();
            original = null;
            if (copy != null) Destroy(copy);
            copy = null;
        }

        private void LateUpdate()
        {
            if (copy == null) return;
            try { Place(); }
            catch (Exception e) { StopShowing(); Plugin.Log.LogError("Lendo: " + e); }
        }

        private void Place()
        {
            Transform head; Vector3 look; bool seated;
            var net = CoopNet.Instance;
            bool ok = net != null && net.Mode == CoopMode.Client
                ? HostPuppet.ReadingPose(out head, out look, out seated)
                : UncleSync.ReadingPose(out head, out look, out seated);
            if (!ok) { copy.transform.localScale = Vector3.zero; return; } // modelo ainda não existe
            copy.transform.localScale = Vector3.one;
            var car = GameRefs.Car;
            var rot = Quaternion.LookRotation(look, seated && car != null ? car.up : Vector3.up);
            copy.transform.position = head.position + rot * offset;
            copy.transform.rotation = rot * turn;
        }
    }

    [HarmonyPatch(typeof(MapLogicC), "TweenBookPos")]
    internal static class MapReadPatch { private static void Postfix(MapLogicC __instance) { ReadingSync.Opening(__instance, null); } }

    [HarmonyPatch(typeof(MagazineLogicC), "TweenBookPos")]
    internal static class PaperReadPatch { private static void Postfix(MagazineLogicC __instance) { ReadingSync.Opening(null, __instance); } }

    // o corpo do OpenBook (corrotina) roda nesta mesma chamada e marca isBookOpen
    [HarmonyPatch(typeof(MapLogicC), "OpenBook")]
    internal static class MapOpenPatch { private static void Prefix(MapLogicC __instance) { ReadingSync.Opened(__instance); } }

    [HarmonyPatch(typeof(MagazineLogicC), "OpenBook")]
    internal static class PaperOpenPatch { private static void Prefix(MagazineLogicC __instance) { ReadingSync.Opened(__instance); } }
}

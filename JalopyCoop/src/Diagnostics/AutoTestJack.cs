using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using JalopyCoop.Sync;
using UnityEngine;

namespace JalopyCoop.Diagnostics
{
    /// <summary>
    /// Roteiro "macaco": o tio entra com o carro levantado num macaco COMPRADO (o da lista com lugar vazio), um parafuso
    /// solto e o relógio do jogo parado. Depois: host aperta, baixa e tira; tio põe, levanta, solta, aperta e baixa.
    /// Os passos usam os métodos do próprio jogo (os mesmos do clique). Os dois escrevem o mesmo ESTADO, para comparar.
    /// </summary>
    public partial class AutoTest
    {
        private void JackPrepUpdate()
        {
            if (joinPrepStarted) return;
            if (!GameRefs.InGame || GameRefs.CarLogic == null) { joinInGame = -1f; return; }
            if (joinInGame < 0f) joinInGame = Time.realtimeSinceStartup;
            if (Time.realtimeSinceStartup - joinInGame < 20f) return;
            joinPrepStarted = true;
            StartCoroutine(JackPrep());
        }

        private static CarJackC TheJack
        {
            get
            {
                // o único macaco solto/no carro comprado pelo teste: marcado pelo nome do filho (vai no save de ninguém)
                var all = FindObjectsOfType<CarJackC>().Where(j => j.GetComponent<ObjectPickupC>().isPurchased);
                var cl = GameRefs.CarLogic;
                return all.FirstOrDefault(j => cl.jackInUse == j.gameObject) ?? all.OrderBy(j => (j.transform.position - GameRefs.Car.position).sqrMagnitude).FirstOrDefault();
            }
        }

        private static CarJackReceiverC Receiver(int type)
        {
            return GameRefs.Car.root.GetComponentsInChildren<CarJackReceiverC>(true).First(r => r.type == type);
        }

        private static EngineComponentC Tyre()
        {
            return GameRefs.CarLogic.GetComponent<CarPerformanceC>().frontRightTyre.GetComponent<EngineComponentC>();
        }

        private static DragRigidbodyC Hands { get { return GameRefs.Cam.GetComponent<DragRigidbodyC>(); } }

        private IEnumerator TakeJack(CarJackC jack)
        {
            // como ObjectPickupC.PickUp: sai do lugar, avisa o macaco (PickUp) e limpa a lista (IntoInventory)
            Try(() =>
            {
                jack.transform.parent = Hands.holdingParent1.transform;
                jack.transform.localPosition = Vector3.zero;
                jack.SendMessage("IntoInventory", SendMessageOptions.DontRequireReceiver);
                AccessTools.Method(typeof(CarJackC), "PickUp").Invoke(jack, null);
                Hands.isHolding1 = jack.gameObject;
            }, "pegar macaco");
            yield return new WaitForSeconds(2f);
        }

        private IEnumerator PlaceJack(CarJackC jack)
        {
            // como o DragRigidbodyC (tag CarJack)
            Try(() =>
            {
                var rec = Receiver(2);
                jack.jackInstalledAt = rec.gameObject;
                jack.GetComponent<ObjectPickupC>().targetDropOff = rec.gameObject;
                jack.JackEngaged();
                Hands.isHolding1 = null;
            }, "pôr macaco");
            yield return new WaitForSeconds(2.5f);
        }

        private IEnumerator TurnBolt(CarJackC jack)
        {
            Try(() =>
            {
                var iron = jack.tyreIron.GetComponent<TyreIronC>();
                iron.targetBolt = Tyre().bolt;
                iron.actionGo = false;
                iron.Action();
            }, "parafuso");
            yield return new WaitForSeconds(4f);
        }

        private IEnumerator JackPrep()
        {
            side = "host";
            Line("preparo sozinho (tio ainda fechado)");
            CarJackC jack = null;
            Try(() =>
            {
                var prefab = Resources.FindObjectsOfTypeAll<CarJackC>().FirstOrDefault(j => j.transform.parent == null && !j.gameObject.scene.IsValid());
                var go = Instantiate(prefab.gameObject, GameRefs.Car.position + GameRefs.Car.right * 3f + Vector3.up, Quaternion.identity);
                jack = go.GetComponent<CarJackC>();
                foreach (var o in go.GetComponentsInChildren<ObjectPickupC>(true)) o.isPurchased = true;
                var rb = go.GetComponent<Rigidbody>();
                if (rb != null) rb.isKinematic = true;
                Line("macaco comprado criado; lista de pontos: " + jack.carJackDropOffs.Count + ", vazios " + jack.carJackDropOffs.Count(o => o == null));
            }, "criar macaco");
            if (jack == null) yield break;
            yield return new WaitForSeconds(2f);
            yield return TakeJack(jack);
            yield return PlaceJack(jack);
            Try(() => jack.StartCoroutine("JackUp"), "levantar");
            yield return new WaitForSeconds(3f);
            yield return TurnBolt(jack);
            // espera o relógio parar sozinho às 7:30 (como no jogo); se não for manhã, para na mão
            float limit = Time.realtimeSinceStartup + 150f;
            while (!TimeSync.Clock.isPaused && TimeSync.Clock.isMorning && Time.realtimeSinceStartup < limit) yield return new WaitForSeconds(1f);
            if (!TimeSync.Clock.isPaused) { Line("relógio não parou sozinho; parei na mão"); TimeSync.Clock.isPaused = true; }
            Line("hora parada: " + TimeSync.Clock.timeInHours.ToString("0.00"));
            joinPrepDone = true;
            File.WriteAllText(Path.Combine(JoinDir(), "host-pronto.txt"), "ok");
            Line("host pronto: pode abrir o tio");
        }

        private void JackReport(string when)
        {
            Try(() =>
            {
                System.Action<string, object> S = (k, v) => Line("ESTADO " + when + " | " + k + " = " + v);
                var cl = GameRefs.CarLogic;
                var perf = cl.GetComponent<CarPerformanceC>();
                var jack = cl.jackInUse != null ? cl.jackInUse.GetComponent<CarJackC>() : null;
                S("macaco em uso", jack != null);
                S("macaco levantado", jack != null && jack.isJackedUp);
                S("altura do macaco (10 cm)", jack == null ? "-" : Mathf.RoundToInt(GameRefs.Car.InverseTransformPoint(jack.transform.position).y * 10f).ToString());
                S("lado levantado", cl.sideJackedUp);
                S("macaco preso ao ponto", jack != null && jack.transform.parent != null && jack.transform.parent.GetComponent<CarJackReceiverC>() != null);
                S("trava do macaco", jack == null ? "-" : jack.preventJackReleaseFL + "/" + jack.preventJackReleaseFR + "/" + jack.preventJackReleaseRL + "/" + jack.preventJackReleaseRR);
                foreach (var t in new[] { perf.frontLeftTyre, perf.frontRightTyre, perf.rearLeftTyre, perf.rearRightTyre })
                {
                    var ec = t != null ? t.GetComponent<EngineComponentC>() : null;
                    var b = ec != null && ec.bolt != null ? ec.bolt.GetComponent<BoltLogicC>() : null;
                    S("roda " + (ec != null ? ec.wheelInstallID.ToString() : "?"), b == null ? "-" : "solta " + b.boltStateLoose + ", clicável " + b.GetComponent<BoxCollider>().enabled + ", tag " + t.tag);
                }
                S("macacos e chaves", FindObjectsOfType<CarJackC>().Length + "/" + FindObjectsOfType<TyreIronC>().Length);
                var c = TimeSync.Clock;
                var env = c.GetCurrentEnvironmentState();
                S("hora/parada/dia", c.timeInHours.ToString("0.0") + "/" + c.isPaused + "/" + c.isDay);
                S("céu", env.skyboxBlendValue.ToString("0.0") + " sol " + env.sunIntensity.ToString("0.0") + " luz " + env.ambientLight.r.ToString("0.0") + "," + env.ambientLight.g.ToString("0.0") + "," + env.ambientLight.b.ToString("0.0"));
                Line("macaco em (" + when + "): " + (jack != null ? GameRefs.Car.InverseTransformPoint(jack.transform.position).ToString("0.00") : "-") + ", carro inclinado " + GameRefs.Car.eulerAngles.z.ToString("0.00"));
            }, "estado");
        }

        private IEnumerator JackScript(bool host)
        {
            float t0 = Time.time;
            yield return Until(t0, 10f);
            JackReport("1-entrou");
            yield return Shot("1_entrou");
            CarJackC jack = TheJack;
            Check("tem o macaco do teste", jack != null, "");
            if (jack == null) { yield return Finish(t0, 20f); yield break; }

            yield return Until(t0, 14f);
            if (host) yield return TurnBolt(jack);               // aperta
            yield return Until(t0, 22f);
            JackReport("2-host apertou");
            yield return Until(t0, 24f);
            if (host) Try(() => jack.JackDown(), "baixar");
            yield return Until(t0, 29f);
            JackReport("3-host baixou");
            yield return Until(t0, 31f);
            if (host) yield return TakeJack(jack);
            yield return Until(t0, 37f);
            JackReport("4-host tirou");
            if (host) Try(() => { jack.transform.parent = null; jack.transform.position = GameRefs.Car.position + GameRefs.Car.right * 3f + Vector3.up; Hands.isHolding1 = null; }, "soltar");
            yield return Until(t0, 42f);

            // agora o tio faz tudo
            if (!host) { yield return TakeJack(jack); yield return PlaceJack(jack); }
            yield return Until(t0, 50f);
            JackReport("5-tio pôs");
            yield return Until(t0, 52f);
            if (!host) Try(() => jack.StartCoroutine("JackUp"), "levantar");
            yield return Until(t0, 58f);
            JackReport("6-tio levantou");
            yield return Until(t0, 60f);
            if (!host) yield return TurnBolt(jack);              // solta
            yield return Until(t0, 68f);
            JackReport("7-tio soltou");
            yield return Until(t0, 70f);
            if (!host) yield return TurnBolt(jack);              // aperta
            yield return Until(t0, 78f);
            JackReport("8-tio apertou");
            yield return Until(t0, 80f);
            if (!host) Try(() => jack.JackDown(), "baixar");
            yield return Until(t0, 86f);
            JackReport("9-tio baixou");
            Check("menu do jogo vivo (MainMenuC.Global)", MainMenuC.Global != null, "");
            Check("sem exceções durante o roteiro", errors == 0, errors + " erros");
            yield return Finish(t0, 92f);
        }
    }
}

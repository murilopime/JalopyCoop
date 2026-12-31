using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using JalopyCoop.Net;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Tio que entra (ou volta) com o host já jogando. O save que ele carrega é o do último salvamento; aqui ele recebe
    /// o que o host fez depois disso. Tudo em um pedido só, na entrada: nada de varrer a cena depois.
    ///  1. Tio acordou no mundo: pede (WorldAsk).
    ///  2. Host responde (WorldState): rota desta viagem (com o plano de quando ela foi criada), carros do trânsito,
    ///     prateleiras de casa e quartos de motel pagos. O tio cria a rota e espera ela nascer.
    ///  3. Só então o ItemSync casa os itens (WorldReady) e o tio avisa (JoinReady).
    ///  4. Host manda o resto (JoinState): portas, gavetas/torneiras/cortinas, pagos, portões, balcões, dinheiro das portas;
    ///     e as outras sincronias mandam o estado atual de novo.
    /// </summary>
    public class JoinSync : MonoBehaviour
    {
        public static JoinSync Instance { get; private set; }

        /// <summary>Tio: a rota do host já existe aqui; pode casar os itens.</summary>
        public static bool WorldReady { get; private set; }

        private float askTimer;
        private bool preparing;
        private int noSnapshot; // host: pedidos com rota marcada e sem registro
        private bool askAgain;
        private float inGameSince = -1f;
        private Coroutine prep;

        /// <summary>
        /// Segundos de jogo RODANDO. O mundo termina de carregar por rotinas do jogo, que não andam enquanto ele está travado:
        /// num PC lento que congela 14 s carregando, pelo relógio normal o mundo já estaria pronto e o tio entrava com ele
        /// pela metade (itens da garagem inicial, opções de rota erradas).
        /// </summary>
        internal static float Running { get; private set; }

        private static IEnumerator Wait(float seconds)
        {
            float until = Running + seconds;
            while (Running < until) yield return null;
        }

        private void Awake() { Instance = this; }

        private void Start()
        {
            var net = CoopNet.Instance;
            net.OnReliableData += OnReliableData;
            net.OnReliable += m =>
            {
                try
                {
                    if (net.Mode != CoopMode.Host) return;
                    if (m == Msg.WorldAsk) HostAnswer();
                    else if (m == Msg.JoinReady) HostSendState();
                    else if (m == Msg.PlaceAsk && GameRefs.InGame && RouteGeneratorC.Global != null)
                    {
                        bool has = hasPlace && !DayBusy; int lvl = RouteGeneratorC.Global.routeLevel;
                        net.SendReliable(Msg.PlaceState, w => { w.Write(has); w.Write(placeSeated); w.Write(lvl); NetIO.Put(w, placeBody); });
                    }
                }
                catch (Exception e) { Plugin.Log.LogError("Entrada: " + e); }
            };
            net.OnConnectionChanged += c => { ResetClient(); uncleJoined = false; };
            net.OnClientState += RememberUncle;
            SceneManager.sceneLoaded += (s, m) =>
            {
                inGameSince = -1f; dayBusyUntil = -1f;
                ResetWake();
                if (m == LoadSceneMode.Single) hasPlace = false; // outro mundo (ou o mesmo, recarregado)
            };
        }

        private void ResetClient()
        {
            if (prep != null) StopCoroutine(prep);
            prep = null;
            WorldReady = false; preparing = false; askAgain = false;
            askTimer = 0f; inGameSince = -1f;
            ResetWake();
        }

        // ================= tio: voltar ao lugar sem esperar a entrada toda =================

        private bool sawWake, gotPlace, placedEarly, earlyWanted;
        private float placeTimer, earlyTimer;
        private int earlyLevel;
        private Vector3 earlyBody;

        private void ResetWake()
        {
            sawWake = gotPlace = placedEarly = earlyWanted = false;
            placeTimer = earlyTimer = 0f;
        }

        /// <summary>
        /// A pé, o tio vai para o lugar dele assim que o jogo para de mexer no jogador (2 s depois de acordar no motel, quando
        /// liga o restrictPause): dali em diante só a câmera, filha dele, se move. Itens e rota esperam o fim, como antes.
        /// </summary>
        private void EarlyPlace(CoopNet net)
        {
            if (placedEarly || RouteGeneratorC.Global == null) return;
            if (!gotPlace)
            {
                placeTimer -= Time.unscaledDeltaTime;
                if (placeTimer > 0f) return;
                placeTimer = 1f;
                net.SendReliable(Msg.PlaceAsk);
                return;
            }
            if (!earlyWanted || !sawWake || RouteGeneratorC.Global.routeLevel != earlyLevel) return;
            earlyTimer -= Time.unscaledDeltaTime;
            if (earlyTimer > 0f) return;
            earlyTimer = 0.5f; // o lugar pode ainda não ter chão (na rota): tenta de novo, e no fim da entrada
            placedEarly = GoBack(false, earlyBody);
        }

        // ================= host: onde o tio estava =================
        // Só na memória do host, até ele dormir ou sair do mundo. Só vale o que o tio manda depois de entrar por completo:
        // antes disso ele ainda está na cama do save, e sair nesse meio apagaria o lugar certo.

        /// <summary>Host: o tio terminou de entrar (antes disso o jogo dele ainda pode travar carregando).</summary>
        internal static bool UncleJoined { get { return uncleJoined; } }

        private static bool hasPlace;
        private static bool uncleJoined, placeSeated;
        private static Vector3 placeBody;

        private static void RememberUncle(ClientStateData s)
        {
            if (!uncleJoined || DayBusy || CoopNet.Instance.Mode != CoopMode.Host || !GameRefs.InGame) return;
            if (s.BodyPos.sqrMagnitude < 0.001f) return; // já sem jogador (menu)
            hasPlace = true; placeSeated = s.Seated; placeBody = s.BodyPos;
        }

        // ================= host dormindo =================
        // Da hora de dormir até o jogo salvar, o save é o de ontem e o mundo está mudando: ninguém entra nesse meio.

        private static float dayBusyUntil = -1f;
        internal static bool DayBusy { get { return Time.realtimeSinceStartup < dayBusyUntil; } }
        internal static void DayStarted() { dayBusyUntil = Time.realtimeSinceStartup + 60f; hasPlace = false; }
        internal static void DaySaved() { dayBusyUntil = -1f; }

        // ================= tio: pedir e preparar o mundo =================

        private void Update()
        {
            Running += Mathf.Min(Time.unscaledDeltaTime, Time.maximumDeltaTime);
            var net = CoopNet.Instance;
            if (!GameRefs.InGame) { inGameSince = -1f; return; }
            if (inGameSince < 0f) inGameSince = Running;
            if (net == null || !net.Connected || net.Mode != CoopMode.Client || WorldReady) return;
            var rgw = RouteGeneratorC.Global;
            if (rgw != null && rgw.routeLevel > 0 && MainMenuC.Global != null && MainMenuC.Global.restrictPause) sawWake = true;
            try { EarlyPlace(net); }
            catch (Exception e) { placedEarly = false; earlyWanted = false; Plugin.Log.LogError("Entrada: lugar: " + e); }
            if (preparing) return;
            if (!Awakened()) return;
            askTimer -= Time.unscaledDeltaTime;
            if (askTimer > 0f) return;
            askTimer = 3f;
            net.SendReliable(Msg.WorldAsk);
        }

        /// <summary>
        /// O jogo terminou de acordar? No motel ele zera a contagem da rota e mexe na câmera durante uns 10 s
        /// (BedLogicC.WakeUpFromLoad): criar a rota antes disso dava errado.
        /// </summary>
        private bool Awakened()
        {
            float t = Running - inGameSince;
            var rg = RouteGeneratorC.Global;
            if (rg == null || t < 4f) return false;
            if (rg.routeLevel == 0) return true;
            // ligou e desligou: o WakeUpFromLoad chegou ao fim (era uma espera fixa de 11 s, uns 4 s a mais que o preciso)
            if (sawWake && MainMenuC.Global != null && !MainMenuC.Global.restrictPause) return true;
            return t > 11f && (MainMenuC.Global == null || !MainMenuC.Global.restrictPause || t > 45f);
        }

        /// <summary>O host escolheu a rota enquanto este jogo ainda entrava: pede tudo de novo no fim.</summary>
        internal static void DeferRoute()
        {
            if (Instance != null) Instance.askAgain = true;
            Plugin.Log.LogInfo("Entrada: o host escolheu a rota enquanto eu entrava; pego na sequência.");
        }

        private IEnumerator Prepare(bool hasRoute, byte[] plan, int number, int distance, bool home, int level, uint salt,
            int shelves, List<MotelState> motels, bool back, bool backSeated, Vector3 backBody)
        {
            var rg = RouteGeneratorC.Global;
            SeededRandom.WorldSalt = salt;
            if (hasRoute && !rg.routeGenerated)
            {
                // em casa a câmera de acordar também leva alguns segundos
                while (Running - inGameSince < 11f) yield return null;
                var before = rg.firstSegmentTarget;
                bool ok = false;
                try
                {
                    RoutePlanSync.ApplyBytes(plan);
                    RouteSync.Instance.CreateRoute(number, distance, home, level);
                    ok = true;
                }
                catch (Exception e) { Plugin.Log.LogError("Entrada: rota: " + e); }
                if (ok)
                {
                    float limit = Running + 30f;
                    // a cidade do fim da rota é a última coisa a nascer e troca este ponto
                    while (rg != null && rg.firstSegmentTarget == before && Running < limit) yield return null;
                    if (rg != null && rg.firstSegmentTarget == before) Plugin.Log.LogWarning("Entrada: a cidade do fim da rota não nasceu em 30 s.");
                    yield return StartCoroutine(Wait(6f)); // lojas, motel, caixas e itens
                }
            }
            try { HomeStorageSync.BuildUpTo(shelves); }
            catch (Exception e) { Plugin.Log.LogError("Entrada: prateleiras: " + e); }
            bool key = false;
            foreach (var m in motels)
            {
                try { key |= MotelSync.ApplyJoin(m.pos, m.room, m.key); }
                catch (Exception e) { Plugin.Log.LogError("Entrada: motel: " + e); }
            }
            if (key) yield return StartCoroutine(Wait(1.5f)); // a chave nasce depois de 0,2 s
            // em casa a câmera de acordar leva alguns segundos e mexe no jogador
            if (back && rg.routeLevel == 0)
            {
                while (Running - inGameSince < 11f && (MainMenuC.Global == null || !MainMenuC.Global.hasWokenUp)) yield return null;
                yield return StartCoroutine(Wait(0.3f));
            }
            prep = null;
            preparing = false;
            if (askAgain)
            {
                askAgain = false; askTimer = 0f;
                yield break;
            }
            WorldReady = true;
            Plugin.Log.LogInfo("Entrada: mundo pronto (" + (hasRoute ? "rota " + number : "sem rota") + ", " + motels.Count + " motel(éis) pago(s)).");
            try { if (placedEarly) { } else if (!back || !GoBack(backSeated, backBody)) MoveNearHost(); }
            catch (Exception e) { Plugin.Log.LogError("Entrada: ir para perto do host: " + e); }
        }

        /// <summary>Tio que voltou: vai para onde estava quando saiu. false = não deu (aí vale a regra de quem entra).</summary>
        private static bool GoBack(bool wasSeated, Vector3 body)
        {
            var cs = CarSync.Instance;
            var player = GameRefs.Player;
            var us = UncleSync.Instance;
            if (cs == null || !cs.HasLatest || player == null || us == null || us.IsSeated) return false;
            var s = cs.Latest;
            if (wasSeated)
            {
                if (s.HostSat && s.HostPassenger && !s.RemoteDriving) return false; // o host está no lugar dele
                us.SitPassenger();
                Plugin.Log.LogInfo("Entrada: voltei para o banco do carro, onde eu estava.");
                return true;
            }
            // o host e o carro já foram embora: voltar para lá deixaria o tio a pé e sozinho na estrada
            if ((body - s.HostBody).magnitude > 300f && (body - GameRefs.Car.position).magnitude > 300f)
            {
                Plugin.Log.LogInfo("Entrada: o host e o carro já estão longe de onde eu estava.");
                return false;
            }
            for (int i = 0; i <= 16; i++)
            {
                var spot = i == 0 ? body : body + Quaternion.Euler(0f, i * 45f, 0f) * Vector3.forward * (i <= 8 ? 1.5f : 3f);
                if (!CanStand(player, spot, s)) continue;
                player.transform.position = spot;
                Plugin.Log.LogInfo("Entrada: voltei para onde eu estava" + (i == 0 ? "." : " (o lugar exato está ocupado; ao lado)."));
                return true;
            }
            Plugin.Log.LogInfo("Entrada: o lugar onde eu estava não está livre.");
            return false;
        }

        /// <summary>O corpo cabe nessa altura exata e tem chão perto? (Sem procurar de cima: dentro de casa acharia o telhado.)</summary>
        private static bool CanStand(GameObject player, Vector3 pos, HostStateData s)
        {
            var toHost = pos - s.HostBody; toHost.y = 0f;
            if (!s.HostSat && toHost.magnitude < 1.2f && Mathf.Abs(pos.y - s.HostBody.y) < 2f) return false;
            float radius = 0.4f, height = 1.8f, scale = player.transform.lossyScale.y;
            var center = Vector3.zero;
            var cc = player.GetComponent<CharacterController>();
            var cap = player.GetComponent<CapsuleCollider>();
            if (cc != null) { radius = cc.radius * scale; height = cc.height * scale; center = cc.center * scale; }
            else if (cap != null) { radius = cap.radius * scale; height = cap.height * scale; center = cap.center * scale; }
            var mid = pos + center;
            bool floor = false;
            foreach (var h in Physics.RaycastAll(mid, Vector3.down, height / 2f + 2f, ~0, QueryTriggerInteraction.Ignore))
            {
                if (h.transform.IsChildOf(player.transform)) continue;
                floor = true; break;
            }
            if (!floor) return false;
            // um pouco menor que o corpo: encostado na parede ou pisando num degrau também vale
            radius *= 0.8f;
            var bottom = mid + Vector3.down * (height / 2f - radius - Mathf.Min(0.4f, height * 0.2f));
            var top = mid + Vector3.up * Mathf.Max(0f, height / 2f - radius - 0.1f);
            foreach (var c in Physics.OverlapCapsule(bottom, top, radius, ~0, QueryTriggerInteraction.Ignore))
                if (!c.transform.IsChildOf(player.transform)) return false;
            return true;
        }

        /// <summary>Host longe (já na estrada): senta no passageiro, ou aparece ao lado dele se ele está a pé.</summary>
        private static void MoveNearHost()
        {
            var cs = CarSync.Instance;
            var player = GameRefs.Player;
            if (cs == null || !cs.HasLatest || player == null || UncleSync.Instance == null || UncleSync.Instance.IsSeated) return;
            var s = cs.Latest;
            if ((player.transform.position - s.HostBody).magnitude < 60f) return;
            if (s.HostSat && !s.HostPassenger)
            {
                UncleSync.Instance.SitPassenger();
                Plugin.Log.LogInfo("Entrada: o host está na estrada; sentei no passageiro.");
                return;
            }
            for (int i = 0; i < 16; i++)
            {
                var dir = Quaternion.Euler(0f, i * 45f, 0f) * Vector3.forward;
                Vector3 spot;
                if (!UncleSync.FreeSpot(player, s.HostBody + dir * (i < 8 ? 2.5f : 4f), out spot)) continue;
                player.transform.position = spot;
                Plugin.Log.LogInfo("Entrada: o host está longe; apareci ao lado dele.");
                return;
            }
            UncleSync.Instance.SitPassenger();
            Plugin.Log.LogInfo("Entrada: sem lugar livre perto do host; sentei no passageiro.");
        }

        // ================= host: responder =================

        private struct MotelState { public Vector3 pos; public int room; public bool key; }

        private void HostAnswer()
        {
            var net = CoopNet.Instance;
            var rg = RouteGeneratorC.Global;
            if (!GameRefs.InGame || rg == null || inGameSince < 0f || Running - inGameSince < 4f) return; // o tio pede de novo
            if (DayBusy) { Plugin.Log.LogInfo("Entrada: o tio está entrando, mas o dia está passando; respondo depois."); return; }
            var snap = RouteSync.Snapshot;
            bool hasRoute = snap != null && snap.owner == rg && rg.routeGenerated;
            // rota marcada no mapa mas ainda não criada (a animação leva ~1 s): o tio pede de novo em 3 s
            if (rg.routeGenerated && !hasRoute && ++noSnapshot < 5) return;
            noSnapshot = 0;
            var motels = new List<MotelState>();
            foreach (var m in FindObjectsOfType<MotelLogicC>())
            {
                if (!m.hasPaid || m.hasSlept) continue; // já dormido: vem do save
                var k = Traverse.Create(m).Field("spawnedRoomKey").GetValue<GameObject>();
                motels.Add(new MotelState { pos = m.transform.position, room = m.roomNumber, key = k != null && k.GetComponent<ObjectPickupC>() != null });
            }
            var hs = HomeStorageClipboardC.Global;
            int shelves = hs != null ? hs.storageInventory.Count : 0;
            if (TrafficSync.Instance != null) TrafficSync.Instance.SendAll();
            int levelNow = rg.routeLevel;
            net.SendReliable(Msg.WorldState, w =>
            {
                w.Write(levelNow); w.Write(SeededRandom.WorldSalt);
                w.Write(hasRoute);
                if (hasRoute)
                {
                    w.Write(snap.plan.Length); w.Write(snap.plan);
                    w.Write(snap.number); w.Write(snap.distance); w.Write(snap.home); w.Write(snap.level);
                }
                w.Write(shelves);
                w.Write(motels.Count);
                foreach (var m in motels) { NetIO.Put(w, m.pos); w.Write(m.room); w.Write(m.key); }
                w.Write(hasPlace); w.Write(placeSeated); NetIO.Put(w, placeBody);
            });
            if (rg.routeGenerated && !hasRoute) Plugin.Log.LogWarning("Entrada: tem rota criada, mas sem registro dela; o tio fica sem a estrada.");
            Plugin.Log.LogInfo("Entrada: mandei ao tio " + (hasRoute ? "a rota " + snap.number : "que não há rota") + ", " + motels.Count + " quarto(s) pago(s), " + shelves + " prateleira(s).");
        }

        // ================= host: o resto do estado =================

        private const byte KDial = 1, KLid = 2, KCurtain = 3, KOven = 4, KDrawer = 5, KBin = 6, KVisor = 7, KLight = 8, KYardGate = 9, KBoot = 10, KHood = 11, KLighter = 12;

        private struct Thing { public byte kind; public Component c; public int state; }

        private static List<Thing> Things()
        {
            var l = new List<Thing>();
            foreach (var c in FindObjectsOfType<OvenDialC>()) l.Add(new Thing { kind = KDial, c = c, state = c.currentPos });
            foreach (var c in FindObjectsOfType<ToiletSeatLogicC>()) l.Add(new Thing { kind = KLid, c = c, state = c.currentPos });
            foreach (var c in FindObjectsOfType<CurtainsLogicC>()) l.Add(new Thing { kind = KCurtain, c = c, state = c.open ? 1 : 0 });
            foreach (var c in FindObjectsOfType<OvenDoorC>()) l.Add(new Thing { kind = KOven, c = c, state = c.currentPos });
            foreach (var c in FindObjectsOfType<PushDrawC>()) l.Add(new Thing { kind = KDrawer, c = c, state = c.currentPos });
            foreach (var c in FindObjectsOfType<BreadBinDoorC>()) l.Add(new Thing { kind = KBin, c = c, state = c.currentPos });
            foreach (var c in FindObjectsOfType<MirrorLogicC>()) l.Add(new Thing { kind = KVisor, c = c, state = c.currentPos });
            // luz de parede: o normal é acesa; só as apagadas interessam (a do carro vai pelo ControlSync)
            foreach (var c in FindObjectsOfType<LightSwitchC>()) if (!c.isCarComponent && !InteractSync.Lit(c)) l.Add(new Thing { kind = KLight, c = c, state = 0 });
            // carros abandonados: o normal é tudo fechado e a luz apagada
            foreach (var car in FindObjectsOfType<AbandonCarC>())
            {
                var boot = car.GetComponentInChildren<DoorLogicC>();
                if (boot != null) l.Add(new Thing { kind = KBoot, c = boot, state = boot.open ? 1 : 0 });
                var hood = car.GetComponentInChildren<BonnetLogicC>();
                if (hood != null) l.Add(new Thing { kind = KHood, c = hood, state = AbandonedCars.HoodState(hood) });
                foreach (var c in car.GetComponentsInChildren<LightSwitchC>()) if (InteractSync.Lit(c)) l.Add(new Thing { kind = KLight, c = c, state = 1 });
            }
            foreach (var c in FindObjectsOfType<CigLighterC>()) l.Add(new Thing { kind = KLighter, c = c, state = c.heatStage });
            foreach (var c in FindObjectsOfType<ScrapYardC>()) if (InteractSync.YardGateIsOpen(c)) l.Add(new Thing { kind = KYardGate, c = c, state = 1 });
            return l;
        }

        // Endereço de um objeto: raiz (nome e lugar) + caminho. A posição não serve: gaveta aberta sai do lugar.
        internal static void WriteAddress(BinaryWriter w, Transform t)
        {
            var car = GameRefs.Car;
            bool inCar = car != null && t.IsChildOf(car);
            var root = inCar ? car : t.root;
            w.Write(inCar); w.Write(root.name); NetIO.Put(w, root.position);
            w.Write(ItemSync.PathFrom(root, t));
        }

        internal static Transform ReadAddress(BinaryReader r, GameObject[] roots)
        {
            bool inCar = r.ReadBoolean(); string rootName = r.ReadString(); var pos = NetIO.GetVector3(r); string path = r.ReadString();
            Transform root = null;
            if (inCar) root = GameRefs.Car;
            else
            {
                float bd = 4f;
                foreach (var g in roots)
                {
                    if (g == null || g.name != rootName) continue;
                    float d = (g.transform.position - pos).sqrMagnitude;
                    if (d < bd) { bd = d; root = g.transform; }
                }
            }
            if (root == null) return null;
            return path == "" ? root : ItemSync.FollowPath(root, path);
        }

        private static void HostSendState()
        {
            if (!GameRefs.InGame) return;
            uncleJoined = true; // já está no lugar: daqui em diante o host lembra onde ele está
            var net = CoopNet.Instance;
            var things = Things();
            things.RemoveAll(t => t.state == 0 && t.kind != KCurtain && t.kind != KLight); // o tio acabou de carregar: só o que saiu do normal
            var doors = FindObjectsOfType<EnvironmentDoorsC>();
            var paid = ShopSync.Instance != null ? ShopSync.Instance.PurchasedIds() : new List<int>();
            var stores = FindObjectsOfType<StoreC>();
            net.SendReliable(Msg.JoinState, w =>
            {
                w.Write(things.Count);
                foreach (var t in things) { w.Write(t.kind); w.Write(t.state); WriteAddress(w, t.c.transform); }
                w.Write(doors.Length);
                foreach (var d in doors) { NetIO.Put(w, EnvDoorSync.Hinge(d)); w.Write(d.open); w.Write(d.isLocked); }
                w.Write(paid.Count);
                foreach (var id in paid) w.Write(id);
                w.Write(stores.Length);
                foreach (var s in stores) { NetIO.Put(w, s.transform.position); w.Write(s.gateClosed); }
                MotelSync.WriteDoorCash(w);
                ShopCounterSync.WriteState(w);
                TyreSync.WriteState(w);
            });
            // as outras sincronias só mandam o que MUDA: manda o estado de agora
            if (RoutePlanSync.Instance != null) RoutePlanSync.Instance.Resend();
            if (EconomySync.Instance != null) EconomySync.Instance.Resend();
            if (BorderSync.Instance != null) BorderSync.Instance.Resend();
            if (ControlSync.Instance != null) ControlSync.Instance.Resend();
            if (CarLookSync.Instance != null) CarLookSync.Instance.Resend();
            Plugin.Log.LogInfo("Entrada: mandei o estado ao tio (" + things.Count + " objetos, " + doors.Length + " portas, " + paid.Count + " itens pagos).");
        }

        private static void ClientApplyState(BinaryReader r)
        {
            var roots = SceneManager.GetActiveScene().GetRootGameObjects();
            int n = r.ReadInt32(), changed = 0, lost = 0;
            for (int i = 0; i < n; i++)
            {
                byte kind = r.ReadByte(); int state = r.ReadInt32();
                var t = ReadAddress(r, roots);
                try
                {
                    if (t == null) lost++;
                    else if (Set(t, kind, state)) changed++;
                }
                catch (Exception e) { Plugin.Log.LogWarning("Entrada: " + t.name + ": " + e.Message); }
            }
            Plugin.Log.LogInfo("Entrada: objetos do host: " + n + ", mudados aqui " + changed + ", não achados " + lost + ".");

            var doors = FindObjectsOfType<EnvironmentDoorsC>();
            n = r.ReadInt32(); changed = 0; lost = 0;
            for (int i = 0; i < n; i++)
            {
                var pos = NetIO.GetVector3(r); bool open = r.ReadBoolean(), locked = r.ReadBoolean();
                EnvironmentDoorsC door = null; float bd = 1f;
                foreach (var d in doors)
                {
                    if (d == null) continue;
                    float dist = (EnvDoorSync.Hinge(d) - pos).sqrMagnitude;
                    if (dist < bd) { bd = dist; door = d; }
                }
                if (door == null) { lost++; continue; }
                if (door.open == open && door.isLocked == locked) continue;
                try { if (EnvDoorSync.Instance != null) EnvDoorSync.Instance.ApplyJoin(door, open, locked); changed++; }
                catch (Exception e) { Plugin.Log.LogWarning("Entrada: porta: " + e.Message); }
            }
            Plugin.Log.LogInfo("Entrada: portas do host: " + n + ", mudadas aqui " + changed + ", não achadas " + lost + ".");

            var paid = new HashSet<int>();
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) paid.Add(r.ReadInt32());
            int paidChanged = ShopSync.Instance != null ? ShopSync.Instance.ApplyPurchasedList(paid) : 0;
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var pos = NetIO.GetVector3(r); bool closed = r.ReadBoolean();
                try { if (ShopSync.Instance != null) ShopSync.Instance.ApplyGateState(pos, closed); }
                catch (Exception e) { Plugin.Log.LogWarning("Entrada: portão: " + e.Message); }
            }
            MotelSync.ReadDoorCash(r);
            ShopCounterSync.ReadState(r);
            TyreSync.ReadState(r);
            Plugin.Log.LogInfo("Entrada: estado do host aplicado (" + paidChanged + " itens pagos/não pagos acertados).");
        }

        private static bool Set(Transform t, byte kind, int state)
        {
            InteractSync.Applying = true;
            try
            {
                switch (kind)
                {
                    case KDial: { var c = t.GetComponent<OvenDialC>(); if (c == null || c.currentPos == state) return false; c.Trigger(); return true; }
                    case KLid: { var c = t.GetComponent<ToiletSeatLogicC>(); if (c == null || c.currentPos == state) return false; c.StartCoroutine(c.Trigger()); return true; }
                    case KCurtain: { var c = t.GetComponent<CurtainsLogicC>(); if (c == null || c.open == (state == 1)) return false; c.Trigger(); return true; }
                    case KOven: { var c = t.GetComponent<OvenDoorC>(); if (c == null || c.currentPos == state) return false; c.Trigger(); return true; }
                    case KDrawer: { var c = t.GetComponent<PushDrawC>(); if (c == null || c.currentPos == state) return false; c.Trigger(); return true; }
                    case KBin:
                    {
                        var c = t.GetComponent<BreadBinDoorC>();
                        if (c == null || c.currentPos == state) return false;
                        c.isLocked = false;
                        c.Trigger();
                        return true;
                    }
                    case KLight:
                    {
                        var c = t.GetComponent<LightSwitchC>();
                        if (c == null || InteractSync.Lit(c) == (state == 1)) return false;
                        InteractSync.ApplyLight(c, state == 1, false);
                        return true;
                    }
                    case KBoot:
                    {
                        var c = t.GetComponent<DoorLogicC>();
                        if (c == null || c.open == (state == 1)) return false;
                        AbandonedCars.ApplyBoot(c, state == 1);
                        return true;
                    }
                    case KHood:
                    {
                        var c = t.GetComponent<BonnetLogicC>();
                        if (c == null || AbandonedCars.HoodState(c) == state) return false;
                        AbandonedCars.ApplyHood(c, state);
                        return true;
                    }
                    case KLighter:
                    {
                        var c = t.GetComponent<CigLighterC>();
                        if (c == null || c.heatStage != 0) return false;
                        InteractSync.LighterHot(c);
                        return true;
                    }
                    case KYardGate:
                    {
                        var c = t.GetComponent<ScrapYardC>();
                        if (c == null || c.gateObj == null || InteractSync.YardGateIsOpen(c)) return false;
                        InteractSync.PutYardGateOpen(c);
                        return true;
                    }
                    case KVisor:
                    {
                        var c = t.GetComponent<MirrorLogicC>();
                        if (c == null || c.currentPos == state) return false;
                        // a chave escondida atrás é do ItemSync; com ela o Trigger pegaria a chave na mão deste jogador
                        var kh = c.keyHolder;
                        c.keyHolder = null;
                        try { c.Trigger(); } catch (NullReferenceException) { } finally { c.keyHolder = kh; }
                        return true;
                    }
                }
                return false;
            }
            finally { InteractSync.Applying = false; }
        }

        // ================= rede =================

        private void OnReliableData(Msg type, BinaryReader r)
        {
            if (type != Msg.WorldState && type != Msg.JoinState && type != Msg.PlaceState) return;
            if (CoopNet.Instance.Mode != CoopMode.Client || !GameRefs.InGame) return;
            try
            {
                if (type == Msg.PlaceState)
                {
                    bool has = r.ReadBoolean(), sat = r.ReadBoolean();
                    earlyLevel = r.ReadInt32(); earlyBody = NetIO.GetVector3(r);
                    gotPlace = true; earlyWanted = has && !sat; // sentado espera acordar: o jogo ainda mexe na câmera
                    return;
                }
                if (type == Msg.JoinState) { ClientApplyState(r); return; }
                if (WorldReady || preparing) return;
                var rg = RouteGeneratorC.Global;
                if (rg == null) return;
                int hostLevel = r.ReadInt32(); uint salt = r.ReadUInt32();
                bool hasRoute = r.ReadBoolean();
                byte[] plan = null; int number = 0, distance = 0, level = 0; bool home = false;
                if (hasRoute)
                {
                    plan = r.ReadBytes(r.ReadInt32());
                    number = r.ReadInt32(); distance = r.ReadInt32(); home = r.ReadBoolean(); level = r.ReadInt32();
                }
                int shelves = r.ReadInt32();
                var motels = new List<MotelState>();
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++) motels.Add(new MotelState { pos = NetIO.GetVector3(r), room = r.ReadInt32(), key = r.ReadBoolean() });
                bool back = r.ReadBoolean(), backSeated = r.ReadBoolean(); var backBody = NetIO.GetVector3(r);
                if (rg.routeLevel != hostLevel)
                {
                    Plugin.Log.LogWarning("Entrada: o host mudou de país enquanto eu carregava (host " + hostLevel + ", meu " + rg.routeLevel + ").");
                    HostLeaveSync.LeaveBecause(JalopyCoop.UI.Phrase.Of("hostslept"));
                    return;
                }
                askAgain = false;
                preparing = true;
                prep = StartCoroutine(Prepare(hasRoute, plan, number, distance, home, level, salt, shelves, motels, back, backSeated, backBody));
            }
            catch (Exception e) { Plugin.Log.LogError("Entrada " + type + ": " + e); }
        }
    }

    /// <summary>O jogo salvou o dia novo: quem entrar agora recebe o save certo.</summary>
    [HarmonyPatch(typeof(MainMenuC), "SaveData")]
    internal static class DaySavedPatch
    {
        private static void Postfix(int state) { if (state == 0) JoinSync.DaySaved(); }
    }
}

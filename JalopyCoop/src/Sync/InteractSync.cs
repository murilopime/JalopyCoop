using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using JalopyCoop.Net;
using UnityEngine;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Coisas pequenas dos prédios iguais nos dois (motel, casa):
    ///  - Registros/torneiras (OvenDialC: currentPos 0 fechado, 1 aberto; a torneira é o FaucetLogicC alvo dele).
    ///  - Tampas/portinholas (ToiletSeatLogicC: tampa da privada, geladeira...: currentPos 0/1).
    ///  - Descarga (ToiletFlushC: um puxão; vai como evento).
    ///  - Abrir/fechar: cortinas (CurtainsLogicC.open), porta do forno (OvenDoorC), gavetas (PushDrawC), portinhas/
    ///    caixa de pão/armários (BreadBinDoorC) e quebra-sol do carro (MirrorLogicC). Os do carro vão no espaço do carro
    ///    (o carro do tio chega um pouco atrasado). TriggerClose (fechar porque bateu/abriu o vizinho) vai como fechar.
    ///  - Interruptores de parede (LightSwitchC): casa (lâmpada, placa, abajur) e postos. O do nosso carro é do
    ///    ControlSync; o dos carros abandonados vai por aqui.
    ///  - Carros abandonados: porta-malas e capô (AbandonedCars) e acendedor de cigarro do nosso carro (CigLighterC).
    ///  - Alavanca (ShopLeverC: lojas, postos e ferro-velho; só a animação, o cancelar é do ShopCounterSync) e portão do
    ///    ferro-velho (ScrapYardC.GateOpen, quando a alavanca liga o motor mesmo).
    /// Quem mexe pelo jogo manda (tipo, posição, estado); o outro chama o mesmo Trigger do jogo.
    /// Vai pelo clique (patch no Trigger), sem varrer a cena toda hora (isso dava lag).
    /// </summary>
    public class InteractSync : MonoBehaviour
    {
        private const byte Dial = 1, Lid = 2, Flush = 3, Briefcase = 4, Letter = 5,
            Curtain = 6, OvenDoor = 7, Drawer = 8, BinDoor = 9, Visor = 10, Light = 11, Lever = 12, YardGate = 13, Boot = 14, Hood = 15, Cigarette = 16;
        private const byte CarSpace = 0x80; // bit no tipo: posição no espaço do carro

        internal static bool Applying;

        private void Start()
        {
            Instance = this;
            var net = CoopNet.Instance;
            net.OnReliableData += OnReliableData;
        }

        /// <summary>Registro/torneira ou tampa clicado aqui: manda o estado que vai ficar (o Trigger alterna).</summary>
        internal static void LocalToggle(Component c, byte kind, int currentPos)
        {
            if (Applying) return;
            var net = CoopNet.Instance;
            if (net == null || !net.Connected || !GameRefs.InGame) return;
            int state = currentPos == 0 ? 1 : 0;
            SendState(c, kind, state);
            Plugin.Log.LogInfo("Objeto: " + c.name + (kind == Dial ? (state == 1 ? " aberto (torneira/registro)" : " fechado (torneira/registro)") : (state == 1 ? " aberto" : " fechado")));
        }

        internal const byte KindDial = Dial, KindLid = Lid, KindCurtain = Curtain, KindOvenDoor = OvenDoor,
            KindDrawer = Drawer, KindBinDoor = BinDoor, KindVisor = Visor, KindBoot = Boot, KindHood = Hood;

        /// <summary>Dá para mandar um clique daqui (não é eco do outro, tem conexão e o mundo está aberto)?</summary>
        internal static bool CanSend { get { var net = CoopNet.Instance; return !Applying && net != null && net.Connected && GameRefs.InGame; } }

        /// <summary>Abrir/fechar clicado aqui (ou fechado pelo jogo): manda o estado que vai ficar.</summary>
        internal static void LocalState(Component c, byte kind, int state)
        {
            if (Applying) return;
            var net = CoopNet.Instance;
            if (net == null || !net.Connected || !GameRefs.InGame) return;
            SendState(c, kind, state);
            Plugin.Log.LogInfo("Objeto: " + c.name + (state == 1 ? " aberto" : " fechado"));
        }

        // ---------- interruptores de luz ----------

        /// <summary>
        /// A luz está acesa? Vale a lâmpada, não o isOn: no posto a lista de lâmpadas tem espaços vazios, o LightOff do jogo
        /// para no meio com erro e o isOn fica ligado para sempre (lá a luz só apaga, também sem o mod).
        /// </summary>
        internal static bool Lit(LightSwitchC s)
        {
            if (s.lightObj != null)
                foreach (var l in s.lightObj) if (l != null) return l.activeSelf;
            return s.isOn;
        }

        /// <summary>Luz que vai por aqui: de parede e a de dentro dos carros abandonados (a do nosso carro é do ControlSync).</summary>
        internal static bool IsMine(LightSwitchC s) { return !s.isCarComponent || AbandonedCars.Of(s) != null; }

        /// <summary>Interruptor clicado aqui (o Trigger do jogo decide pelo isOn).</summary>
        internal static void LocalLight(LightSwitchC s)
        {
            if (!CanSend || !IsMine(s)) return;
            if (s.isCarComponent && !OurCarHasPower()) return; // sem força o botão volta sozinho
            int state = s.isOn ? 0 : 1;
            SendState(s, Light, state);
            Plugin.Log.LogInfo("Luz: eu " + (state == 1 ? "acendi " : "apaguei ") + LightName(s));
        }

        /// <summary>
        /// A luz de um carro abandonado depende da bateria do NOSSO carro (o LightSwitchC procura o carro pela etiqueta). As
        /// mesmas contas do Trigger dele.
        /// </summary>
        private static bool OurCarHasPower()
        {
            var cl = GameRefs.CarLogic;
            var perf = cl != null ? cl.GetComponent<CarPerformanceC>() : null;
            var battery = perf != null && perf.installedBattery != null ? perf.installedBattery.GetComponent<EngineComponentC>() : null;
            return battery != null && battery.Condition > 0f && (battery.charge > 0f || cl.engineOn);
        }

        internal static string LightName(LightSwitchC s) { return s.name + " (" + s.transform.root.name + ")"; }

        /// <summary>
        /// Deixa a luz como no outro jogo: o mesmo que o Trigger faz (botão, som, LightOn/LightOff), mas na hora. O Trigger só
        /// troca o isOn no fim da animação: dois cliques chegando juntos (rede lenta) deixariam a luz ao contrário.
        /// </summary>
        internal static void ApplyLight(LightSwitchC s, bool on, bool sound)
        {
            iTween.Stop(s.gameObject);
            if (sound)
            {
                var audio = s.GetComponent<AudioSource>();
                if (audio != null && s.audioClip != null) audio.PlayOneShot(s.audioClip, 1f);
            }
            if (s.rotation != null && s.rotation.Length > 1)
                iTween.RotateTo(s.gameObject, iTween.Hash("rotation", s.rotation[on ? 1 : 0], "islocal", true, "time", 0.05));
            // posto: a lâmpada muda e depois o jogo dá erro nos espaços vazios da lista (ver Lit)
            try { if (on) s.LightOn(); else s.LightOff(); } catch (NullReferenceException) { }
        }

        // ---------- alavanca e portão do ferro-velho ----------

        /// <summary>Alavanca puxada aqui: o outro só vê a animação (o Trigger de lá cancelaria a compra de novo).</summary>
        internal static void LocalLever(ShopLeverC l)
        {
            if (Applying) return;
            var net = CoopNet.Instance;
            if (net == null || !net.Connected || !GameRefs.InGame) return;
            SendState(l, Lever, 1);
            Plugin.Log.LogInfo("Alavanca: eu puxei (" + l.transform.root.name + ")");
        }

        /// <summary>O motor do portão funcionou aqui e o portão está abrindo.</summary>
        internal static void LocalYardGate(ScrapYardC y)
        {
            if (Applying) return;
            var net = CoopNet.Instance;
            if (net == null || !net.Connected || !GameRefs.InGame) return;
            SendState(y, YardGate, 1);
            Plugin.Log.LogInfo("Ferro-velho: abri o portão.");
        }

        private static readonly Vector3 YardGateOpenPos = new Vector3(54.11253f, 4.159318f, 23.11248f); // do ScrapYardC.GateOpen

        /// <summary>O jogo não guarda se o portão abriu; vale o lugar dele (fechado z = 0,11, aberto z = 23,11; não fecha mais).</summary>
        internal static bool YardGateIsOpen(ScrapYardC y) { return y.gateObj != null && y.gateObj.transform.localPosition.z > 1f; }

        /// <summary>
        /// Abre como no outro jogo: motor tremendo, som, fumaça e portão deslizando. A bateria e a gasolina descem nos dois e
        /// o PartSync do host acerta o valor.
        /// </summary>
        private static void OpenYardGate(ScrapYardC y)
        {
            if (y.gateEngine != null && y.gateBattery != null && y.gateGasTank != null) { y.GateOpen(); return; }
            // peça que ainda não encaixou aqui: o GateOpen do jogo daria erro antes de mexer o portão
            iTween.MoveTo(y.gateObj, iTween.Hash("position", YardGateOpenPos, "time", 8.0, "islocal", true, "easetype", "easeoutsine"));
            y.EngineSmoke();
        }

        /// <summary>Quem entra depois: portão já aberto, sem som e sem gastar nada.</summary>
        internal static void PutYardGateOpen(ScrapYardC y)
        {
            y.gateObj.transform.localPosition = YardGateOpenPos;
            y.EngineSmoke();
        }

        // ---------- acendedor de cigarro ----------

        private const int LighterOut = 0, LighterIn = 1, LighterNoPower = 2;

        /// <summary>Acendedor clicado aqui: entra e esquenta (motor ligado), volta ao normal, ou só vai e volta (motor desligado).</summary>
        internal static void LocalLighter(CigLighterC c)
        {
            if (!CanSend) return;
            bool power = c.carLogic.GetComponent<CarLogicC>().engineOn;
            if (power && c.heatStage == 1) return; // esquentando: o jogo não faz nada
            int state = !power ? LighterNoPower : c.heatStage == 0 ? LighterIn : LighterOut;
            SendState(c, Cigarette, state);
            Plugin.Log.LogInfo("Acendedor: eu apertei" + (power ? "." : " (motor desligado)."));
        }

        /// <summary>O mesmo clique com o motor e o ponto em que estava no outro jogo.</summary>
        internal static void ApplyLighter(CigLighterC c, int state)
        {
            var cl = c.carLogic.GetComponent<CarLogicC>();
            bool engine = cl.engineOn;
            if (state != LighterNoPower) c.heatStage = state == LighterIn ? 0 : 2;
            cl.engineOn = state != LighterNoPower;
            try { c.StartCoroutine("Trigger"); } // decide tudo antes da primeira espera
            finally { cl.engineOn = engine; }
        }

        internal static void LighterHot(CigLighterC c) { ApplyLighter(c, LighterIn); }

        private static void SendState(Component c, byte kind, int state)
        {
            var car = GameRefs.Car;
            var pos = c.transform.position;
            if (car != null && c.transform.IsChildOf(car)) { kind |= CarSpace; pos = car.InverseTransformPoint(pos); }
            Send(pos, kind, state);
        }

        internal static void Send(Vector3 pos, byte kind, int state)
        {
            CoopNet.Instance.SendReliable(Msg.Interact, w => { w.Write(kind); NetIO.Put(w, pos); w.Write(state); });
        }

        /// <summary>Carta da maleta lida (carimbo do diário): vale para os dois (o host salva).</summary>
        internal static void LocalLetter(int id)
        {
            if (Applying) return;
            var net = CoopNet.Instance;
            if (net == null || !net.Connected) return;
            net.SendReliable(Msg.Interact, w => { w.Write(Letter); NetIO.Put(w, Vector3.zero); w.Write(id); });
            Plugin.Log.LogInfo("Carta: li a carta " + id + " (carimbo no diário).");
        }

        /// <summary>
        /// Manhã depois de dormir: a maleta do tio abre no carro com a carta do país (no co-op o tio do jogo não deita,
        /// então a maleta não abria de noite e as cartas se perdiam). É o que o jogo faz quando o tio não está
        /// (UncleLogicC.UncleGoneForeverLogic → OpenBriefcaseLogicC.CarTrigger). Roda igual nos dois.
        /// </summary>
        internal static void OpenUncleBriefcaseForMorning()
        {
            var uncle = GameRefs.Uncle;
            var logic = uncle != null ? uncle.GetComponent<UncleLogicC>() : null;
            var relay = logic != null && logic.suitcase != null ? logic.suitcase.GetComponent<SuitcaseRelayC>() : null;
            var lk = relay != null && relay._lock != null ? relay._lock.GetComponent<OpenBriefcaseLogicC>() : null;
            if (lk == null) { Plugin.Log.LogWarning("Carta: maleta do tio não achada."); return; }
            if (!logic.suitcase.activeInHierarchy) { Plugin.Log.LogInfo("Carta: a maleta do tio está escondida no co-op; não abri."); return; }
            if (lk.currentPos != 0) return;
            Applying = true;
            try { lk.CarTrigger(); }
            finally { Applying = false; }
            Plugin.Log.LogInfo("Carta: a maleta do tio abriu com a carta do país (estado " + lk.currentPos + ").");
        }

        internal static InteractSync Instance;

        private static void Said(int state, Component c)
        {
            Plugin.Log.LogInfo("Objeto: o outro jogador " + (state == 1 ? "abriu " : "fechou ") + c.name);
        }

        internal static void LocalFlush(ToiletFlushC f)
        {
            if (Applying || f.currentPos != 0) return;
            var net = CoopNet.Instance;
            if (net == null || !net.Connected) return;
            var pos = f.transform.position;
            net.SendReliable(Msg.Interact, w => { w.Write(Flush); NetIO.Put(w, pos); w.Write(1); });
            Plugin.Log.LogInfo("Objeto: dei descarga (" + f.name + ").");
        }

        private static T Nearest<T>(Vector3 pos, Predicate<T> ok = null) where T : Component
        {
            T best = null; float bd = 0.36f; // 60 cm
            foreach (var c in FindObjectsOfType<T>())
            {
                if (ok != null && !ok(c)) continue;
                float d = (c.transform.position - pos).sqrMagnitude;
                if (d < bd) { bd = d; best = c; }
            }
            return best;
        }

        private void OnReliableData(Msg type, BinaryReader r)
        {
            if (type != Msg.Interact) return;
            byte kind = r.ReadByte();
            var pos = NetIO.GetVector3(r);
            int state = r.ReadInt32();
            if ((kind & CarSpace) != 0)
            {
                kind = (byte)(kind & ~CarSpace);
                var car = GameRefs.Car;
                if (car == null) return;
                pos = car.TransformPoint(pos);
            }
            try
            {
                Applying = true;
                switch (kind)
                {
                    case Dial:
                    {
                        var d = Nearest<OvenDialC>(pos);
                        if (d == null) { Plugin.Log.LogWarning("Objeto: registro sem par aqui."); return; }
                        if (d.currentPos != state) d.Trigger();
                        Plugin.Log.LogInfo("Objeto: o outro jogador " + (state == 1 ? "abriu " : "fechou ") + d.name);
                        break;
                    }
                    case Lid:
                    {
                        var l = Nearest<ToiletSeatLogicC>(pos);
                        if (l == null) { Plugin.Log.LogWarning("Objeto: tampa sem par aqui."); return; }
                        if (l.currentPos != state) l.StartCoroutine(l.Trigger());
                        Plugin.Log.LogInfo("Objeto: o outro jogador " + (state == 1 ? "abriu " : "fechou ") + l.name);
                        break;
                    }
                    case Briefcase:
                    {
                        var b = Nearest<OpenBriefcaseLogicC>(pos);
                        if (b == null) { Plugin.Log.LogWarning("Objeto: maleta sem par aqui."); return; }
                        if (b.currentPos == state) return;
                        if (state == 0 || b.currentPos != 0) b.Trigger();     // fecha
                        else if (state == 2) b.CarTrigger();                   // abre no carro
                        else b.Trigger();                                      // abre fora do carro
                        Plugin.Log.LogInfo("Objeto: o outro jogador " + (state == 0 ? "fechou" : "abriu") + " a maleta do tio.");
                        break;
                    }
                    case Letter:
                    {
                        var menu = MainMenuC.Global;
                        if (menu == null) return;
                        menu.UnlockLetter(state);
                        Plugin.Log.LogInfo("Carta: o outro jogador leu a carta " + state + " (carimbo no diário aqui também).");
                        break;
                    }
                    case Curtain:
                    {
                        var c = Nearest<CurtainsLogicC>(pos);
                        if (c == null) { Plugin.Log.LogWarning("Objeto: cortina sem par aqui."); return; }
                        if (c.open != (state == 1)) c.Trigger();
                        Said(state, c);
                        break;
                    }
                    case OvenDoor:
                    {
                        var d = Nearest<OvenDoorC>(pos);
                        if (d == null) { Plugin.Log.LogWarning("Objeto: porta do forno sem par aqui."); return; }
                        if (d.currentPos != state) d.Trigger();
                        Said(state, d);
                        break;
                    }
                    case Drawer:
                    {
                        var d = Nearest<PushDrawC>(pos);
                        if (d == null) { Plugin.Log.LogWarning("Objeto: gaveta sem par aqui."); return; }
                        if (d.currentPos != state) { if (state == 0) d.TriggerClose(); else d.Trigger(); }
                        Said(state, d);
                        break;
                    }
                    case BinDoor:
                    {
                        var d = Nearest<BreadBinDoorC>(pos);
                        if (d == null) { Plugin.Log.LogWarning("Objeto: portinha sem par aqui."); return; }
                        if (d.currentPos == state) return;
                        if (state == 0) d.TriggerClose();
                        else { d.isLocked = false; d.Trigger(); } // o outro abriu: lá ela já estava destrancada
                        Said(state, d);
                        break;
                    }
                    case Visor:
                    {
                        var m = Nearest<MirrorLogicC>(pos);
                        if (m == null) { Plugin.Log.LogWarning("Objeto: quebra-sol sem par aqui."); return; }
                        if (m.currentPos == state) return;
                        // A chave escondida atrás é do ItemSync (quem clicou é quem pega); aqui só mexe o quebra-sol.
                        var kh = m.keyHolder;
                        m.keyHolder = null;
                        // O quebra-sol L_Door não tem AudioSource: o Trigger do jogo gira e depois dá erro no som (só o som falta).
                        try { m.Trigger(); } catch (NullReferenceException) { } finally { m.keyHolder = kh; }
                        Said(state, m);
                        break;
                    }
                    case Light:
                    {
                        var s = Nearest<LightSwitchC>(pos, IsMine);
                        if (s == null) { Plugin.Log.LogWarning("Luz: interruptor sem par aqui."); return; }
                        ApplyLight(s, state == 1, true);
                        Plugin.Log.LogInfo("Luz: o outro jogador " + (state == 1 ? "acendeu " : "apagou ") + LightName(s));
                        break;
                    }
                    case Boot:
                    case Hood:
                    {
                        var car = Nearest<AbandonCarC>(pos);
                        if (car == null) { Plugin.Log.LogWarning("Carro abandonado: sem par aqui."); return; }
                        AbandonedCars.Apply(car, kind, state);
                        break;
                    }
                    case Cigarette:
                    {
                        var c = Nearest<CigLighterC>(pos);
                        if (c == null) { Plugin.Log.LogWarning("Acendedor: sem par aqui."); return; }
                        ApplyLighter(c, state);
                        Plugin.Log.LogInfo("Acendedor: o outro jogador apertou" + (state == LighterNoPower ? " (motor desligado)." : "."));
                        break;
                    }
                    case Lever:
                    {
                        var l = Nearest<ShopLeverC>(pos);
                        var anim = l != null && l.transform.parent != null ? l.transform.parent.GetComponent<Animator>() : null;
                        if (anim == null) { Plugin.Log.LogWarning("Alavanca: sem par aqui."); return; }
                        anim.SetTrigger("Pull");
                        Plugin.Log.LogInfo("Alavanca: o outro jogador puxou (" + l.transform.root.name + ")");
                        break;
                    }
                    case YardGate:
                    {
                        var y = Nearest<ScrapYardC>(pos);
                        if (y == null || y.gateObj == null) { Plugin.Log.LogWarning("Ferro-velho: portão sem par aqui."); return; }
                        OpenYardGate(y);
                        Plugin.Log.LogInfo("Ferro-velho: o outro jogador abriu o portão.");
                        break;
                    }
                    case Flush:
                    {
                        var f = Nearest<ToiletFlushC>(pos);
                        if (f == null) { Plugin.Log.LogWarning("Objeto: descarga sem par aqui."); return; }
                        if (f.currentPos == 0) f.StartCoroutine(f.Trigger());
                        Plugin.Log.LogInfo("Objeto: o outro jogador deu descarga.");
                        break;
                    }
                }
            }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
            finally { Applying = false; }
        }
    }

    [HarmonyPatch(typeof(MainMenuC), "UnlockLetter")]
    internal static class LetterReadPatch
    {
        private static void Postfix(int id)
        {
            try { InteractSync.LocalLetter(id); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    [HarmonyPatch(typeof(OvenDialC), "Trigger")]
    internal static class OvenDialClickPatch
    {
        private static void Prefix(OvenDialC __instance)
        {
            try { InteractSync.LocalToggle(__instance, InteractSync.KindDial, __instance.currentPos); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    /// <summary>Tampa: o Trigger é corrotina; o prefixo roda no clique, antes de trocar o currentPos.</summary>
    [HarmonyPatch(typeof(ToiletSeatLogicC), "Trigger")]
    internal static class ToiletSeatClickPatch
    {
        private static void Prefix(ToiletSeatLogicC __instance)
        {
            try { InteractSync.LocalToggle(__instance, InteractSync.KindLid, __instance.currentPos); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    [HarmonyPatch(typeof(CurtainsLogicC), "Trigger")]
    internal static class CurtainClickPatch
    {
        private static void Prefix(CurtainsLogicC __instance)
        {
            try { InteractSync.LocalState(__instance, InteractSync.KindCurtain, __instance.open ? 0 : 1); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    /// <summary>Porta do forno: o currentPos só troca no fim da animação (o colisor fica desligado até lá).</summary>
    [HarmonyPatch(typeof(OvenDoorC), "Trigger")]
    internal static class OvenDoorClickPatch
    {
        private static void Prefix(OvenDoorC __instance)
        {
            try { InteractSync.LocalToggle(__instance, InteractSync.KindOvenDoor, __instance.currentPos); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    [HarmonyPatch(typeof(PushDrawC), "Trigger")]
    internal static class DrawerClickPatch
    {
        private static void Prefix(PushDrawC __instance)
        {
            try { InteractSync.LocalToggle(__instance, InteractSync.KindDrawer, __instance.currentPos); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    [HarmonyPatch(typeof(PushDrawC), "TriggerClose")]
    internal static class DrawerClosePatch
    {
        private static void Prefix(PushDrawC __instance)
        {
            try { if (__instance.currentPos != 0) InteractSync.LocalState(__instance, InteractSync.KindDrawer, 0); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    /// <summary>Portinha/caixa de pão/armário. Trancada só toca o som: não manda nada.</summary>
    [HarmonyPatch(typeof(BreadBinDoorC), "Trigger")]
    internal static class BinDoorClickPatch
    {
        private static void Prefix(BreadBinDoorC __instance)
        {
            try { if (!__instance.isLocked) InteractSync.LocalToggle(__instance, InteractSync.KindBinDoor, __instance.currentPos); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    [HarmonyPatch(typeof(BreadBinDoorC), "TriggerClose")]
    internal static class BinDoorClosePatch
    {
        private static void Prefix(BreadBinDoorC __instance)
        {
            try { if (__instance.currentPos != 0) InteractSync.LocalState(__instance, InteractSync.KindBinDoor, 0); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    [HarmonyPatch(typeof(MirrorLogicC), "Trigger")]
    internal static class VisorClickPatch
    {
        private static void Prefix(MirrorLogicC __instance)
        {
            try { InteractSync.LocalToggle(__instance, InteractSync.KindVisor, __instance.currentPos); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    /// <summary>Interruptor: o Trigger é uma corrotina; o prefixo roda no clique, antes de trocar o isOn.</summary>
    [HarmonyPatch(typeof(LightSwitchC), "Trigger")]
    internal static class LightSwitchClickPatch
    {
        private static void Prefix(LightSwitchC __instance)
        {
            try { InteractSync.LocalLight(__instance); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    /// <summary>Acendedor: o Trigger é uma corrotina; o prefixo roda no clique, antes de mudar o heatStage.</summary>
    [HarmonyPatch(typeof(CigLighterC), "Trigger")]
    internal static class LighterClickPatch
    {
        private static void Prefix(CigLighterC __instance)
        {
            try { InteractSync.LocalLighter(__instance); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    [HarmonyPatch(typeof(ShopLeverC), "Trigger")]
    internal static class LeverClickPatch
    {
        private static void Prefix(ShopLeverC __instance)
        {
            try { InteractSync.LocalLever(__instance); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    /// <summary>O jogo só chama o GateOpen com as quatro peças boas: aqui o portão abriu mesmo.</summary>
    [HarmonyPatch(typeof(ScrapYardC), "GateOpen")]
    internal static class YardGatePatch
    {
        private static void Postfix(ScrapYardC __instance)
        {
            try { InteractSync.LocalYardGate(__instance); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }

    /// <summary>Descarga: o Trigger é uma corrotina; o prefixo roda no clique (antes do puxão).</summary>
    [HarmonyPatch(typeof(ToiletFlushC), "Trigger")]
    internal static class ToiletFlushPatch
    {
        private static void Prefix(ToiletFlushC __instance)
        {
            try { InteractSync.LocalFlush(__instance); }
            catch (Exception e) { Plugin.Log.LogError("InteractSync: " + e); }
        }
    }
}

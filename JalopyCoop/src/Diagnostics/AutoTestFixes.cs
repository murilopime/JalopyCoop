using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using JalopyCoop.Net;
using JalopyCoop.Sync;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JalopyCoop.Diagnostics
{
    /// <summary>
    /// Roteiro "correcoes": confere no jogo as correções de 2026-12-26 (save e configurações do tio, espera ao carregar, item
    /// fantasma, os dois pegando o mesmo item, tio saindo com itens na mão, história do tio acabada, erro no freio, internet do
    /// tio travando no volante, idioma do guarda). O host abre sozinho e escreve host-pronto.txt; só então se abre o tio.
    /// Neste roteiro nenhum dos dois grava o arquivo de save (AutoTestNoSavePatch) e o save lido é o do -coop-testsave, com
    /// marcas diferentes no host e no tio (AutoTestReadPatch), como em dois PCs.
    /// </summary>
    public partial class AutoTest
    {
        internal const string Fixes = "correcoes";

        /// <summary>Idioma que o AutoContinue escolhe na tela inicial (null = o que já está marcado).</summary>
        internal static string ForceLanguage;
        /// <summary>Tio: teclas de direção "apertadas" pelo teste.</summary>
        internal static ushort FakeBits;
        /// <summary>Host: o freio de mão do jogo dá erro (o que derrubava a conexão). BrakeCalls conta os cliques.</summary>
        internal static bool BrakeThrows;
        internal static int BrakeCalls;

        private static readonly string[] Args = Environment.GetCommandLineArgs();
        /// <summary>Pela linha de comando, não pelo Instance: ao fechar o jogo ele já foi destruído e o save era gravado.</summary>
        internal static readonly bool FixesMode = Args.Contains("-coop-autotest=" + Fixes);
        internal static readonly bool FixesTio = Args.Any(a => a.StartsWith("-coop-join="));
        internal static readonly string TestSave = Args.Where(a => a.StartsWith("-coop-testsave=")).Select(a => a.Substring("-coop-testsave=".Length)).FirstOrDefault();
        /// <summary>Tio: vezes em que o jogo quis gravar o save do host sem o mod estar protegendo.</summary>
        internal static int SaveLeaks;
        /// <summary>Tio: configurações que o save dele tem (marcadas na leitura).</summary>
        internal static readonly Dictionary<string, object> Expected = new Dictionary<string, object>();

        private bool fixInit, fixSlept, fixHostReady;
        private float fixInGame = -1f;
        private int fixDrops;
        private string fixLanguage;
        private ModErrors modErrors;

        /// <summary>Erros que o próprio mod escreve no log (não passam pelo log da Unity).</summary>
        private class ModErrors : BepInEx.Logging.ILogListener
        {
            public readonly List<string> list = new List<string>();
            public readonly List<string> entry = new List<string>(); // sinais de que o tio entrou com o mundo pela metade
            public void LogEvent(object sender, BepInEx.Logging.LogEventArgs e)
            {
                if (e.Source.SourceName != Plugin.Name) return; // os do jogo contam em "errors"
                var s = e.Data != null ? e.Data.ToString() : "";
                if (s.StartsWith("Itens: tirei ") || s.StartsWith("Rota: plano diferente")) entry.Add(s.Length > 60 ? s.Substring(0, 60) + "..." : s);
                if ((e.Level & (BepInEx.Logging.LogLevel.Error | BepInEx.Logging.LogLevel.Fatal)) == 0) return;
                if (!s.Contains("erro de propósito")) list.Add(s.Split('\n')[0]);
            }
            public void Dispose() { }
        }

        // ================= antes do roteiro =================

        /// <summary>Todo quadro, antes de o roteiro começar. false = ainda preparando (host).</summary>
        private bool FixPrep(CoopNet net)
        {
            bool host = !FixesTio;
            if (!fixInit)
            {
                fixInit = true;
                side = host ? "host" : "tio";
                modErrors = new ModErrors();
                BepInEx.Logging.Logger.Listeners.Add(modErrors);
                net.OnConnectionChanged += c => { if (!c) fixDrops++; };
                fixLanguage = PlayerPrefs.GetString("M2H_lastLanguage");
                if (!host) ForceLanguage = "FR"; // cada um em um idioma
            }
            if (!GameRefs.InGame || GameRefs.CarLogic == null) { fixInGame = -1f; return host ? fixHostReady : true; }
            if (fixInGame < 0f) fixInGame = Time.realtimeSinceStartup;
            if (host)
            {
                if (fixHostReady || Time.realtimeSinceStartup - fixInGame < 15f) return fixHostReady;
                fixHostReady = true;
                Try(() =>
                {
                    var u = GameRefs.Uncle;
                    var far = u != null && u.transform.childCount > 0 && u.transform.GetChild(0).position.x < -1500f;
                    Check("preparo: sem ninguém conectado o jogo escondeu o tio", far && u.GetComponent<UncleLogicC>().uncleGoneForever, u != null ? u.transform.GetChild(0).position.ToString() : "-");
                }, "preparo");
                File.WriteAllText(Path.Combine(JoinDir(), "host-pronto.txt"), "ok");
                Line("host pronto: pode abrir o tio");
                return true;
            }
            if (!fixSlept && net.Connected && !JoinSync.WorldReady)
            {
                fixSlept = true;
                Line("tio: congelando o jogo por 14 s (PC lento carregando)");
                System.Threading.Thread.Sleep(14000);
            }
            return true;
        }

        private static FieldInfo SaveField(string name) { return typeof(SaveFile).GetField(name); }

        /// <summary>O save que o jogo acabou de ler: vira o do teste, com a marca de cada lado (só na memória).</summary>
        internal static SaveFile MarkSave(SaveFile read)
        {
            if (TestSave != null)
                using (var fs = File.OpenRead(TestSave)) read = (SaveFile)new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(fs);
            read.uncleStoryCompleted = !FixesTio; // host: a história do tio já acabou; tio: não (dá para saber de quem é o save)
            if (!FixesTio) return read;
            foreach (var kv in new Dictionary<string, object> { { "lookInvert", !read.lookInvert }, { "mouseSmooth", !read.mouseSmooth }, { "reticule", !read.reticule }, { "preventFlickeringLights", !read.preventFlickeringLights }, { "fov", 71f } })
            {
                SaveField(kv.Key).SetValue(read, kv.Value);
                if (!Expected.ContainsKey(kv.Key)) Expected[kv.Key] = kv.Value;
            }
            return read;
        }

        private static bool OwnSaveBack { get { return !SaveTransfer.HostSaveInMemory && !HostLeaveSync.InHostWorld && ES3.loadedSave != null && !ES3.loadedSave.uncleStoryCompleted; } }

        private static string SaveNow()
        {
            return "save " + (ES3.loadedSave == null ? "vazio" : ES3.loadedSave.uncleStoryCompleted ? "do host" : "do tio") + ", travado " + SaveTransfer.HostSaveInMemory + "/" + HostLeaveSync.InHostWorld;
        }

        /// <summary>Tio, de volta à tela inicial: segue para o menu.</summary>
        private IEnumerator SplashToMenu()
        {
            var splash = FindObjectOfType<SplashScreen>();
            if (splash == null) { Line("sem tela inicial aqui (cena " + SceneManager.GetActiveScene().buildIndex + ")"); yield break; }
            Try(() => AutoContinue.SkipSplash(splash), "tela inicial");
            float until = Time.realtimeSinceStartup + 12f;
            while (SceneManager.GetActiveScene().buildIndex != 1 && Time.realtimeSinceStartup < until) yield return null;
            until = Time.realtimeSinceStartup + 3f;
            while (Time.realtimeSinceStartup < until) yield return null;
        }

        private void CheckSettings(string when)
        {
            var wrong = Expected.Where(kv => !Equals(SaveField(kv.Key).GetValue(ES3.loadedSave), kv.Value)).Select(kv => kv.Key + "=" + SaveField(kv.Key).GetValue(ES3.loadedSave)).ToArray();
            Check("configurações do tio continuam dele (" + when + ")", Expected.Count == 5 && wrong.Length == 0, wrong.Length == 0 ? Expected.Count + " conferidas" : string.Join(", ", wrong));
        }

        // ================= ferramentas =================

        private static IEnumerator At(float t0, float t) { while (Time.realtimeSinceStartup - t0 < t) yield return null; } // relógio de verdade: congelar não atrasa

        private static ObjectPickupC fixPrefab;

        /// <summary>Os dois criam o mesmo item, comprado e parado, no mesmo lugar (ao lado do carro).</summary>
        private ObjectPickupC Spawn(float right, float forward)
        {
            if (fixPrefab == null)
            {
                var all = Resources.FindObjectsOfTypeAll<ObjectPickupC>().Where(p => p != null && p.transform.parent == null && !p.gameObject.scene.IsValid()).ToList();
                foreach (var n in new[] { "crowbar", "Spanner", "WaterBottle", "Coffee", "GasCan" })
                {
                    fixPrefab = all.FirstOrDefault(p => p.name == n);
                    if (fixPrefab != null) break;
                }
                if (fixPrefab == null) throw new Exception("nenhum modelo de item na memória");
                Line("item do teste: " + fixPrefab.name);
            }
            var car = GameRefs.Car;
            var go = (GameObject)Instantiate(fixPrefab.gameObject, car.position + car.right * right + car.forward * forward + Vector3.up * 1.5f, Quaternion.identity);
            var op = go.GetComponent<ObjectPickupC>();
            op.isPurchased = true;
            var rb = go.GetComponent<Rigidbody>();
            if (rb != null) rb.isKinematic = true;
            return op;
        }

        private static int IdOf(ObjectPickupC op) { int id; return op != null && ItemSync.Instance.TryGetId(op, out id) ? id : -1; }

        private void Pick(ObjectPickupC op, string what)
        {
            if (op == null) { Line("FALHOU  pegar " + what + ": não existe aqui"); fail++; return; }
            Try(() => op.gameObject.SendMessage("PickUp"), "pegar " + what); // o que o clique do jogo faz
        }

        private static bool InHand(ObjectPickupC op) { return op != null && (Hands.isHolding1 == op.gameObject || Hands.isHolding2 == op.gameObject || Hands.isHolding3 == op.gameObject); }

        private static string HandNames()
        {
            return string.Join(" / ", new[] { Hands.isHolding1, Hands.isHolding2, Hands.isHolding3 }.Select(g => g != null ? g.name : "-").ToArray());
        }

        private void Where(string label, ObjectPickupC op)
        {
            Line("ESTADO " + label + " = " + (op != null ? op.transform.position.ToString("0.0") : "não existe"));
        }

        private static bool Clickable(ObjectPickupC op) { return op != null && op.GetComponents<Collider>().Any(c => c.enabled); }

        // ================= host =================

        private IEnumerator HostFixesScript()
        {
            float t0 = Time.realtimeSinceStartup;
            var items = ItemSync.Instance;
            var net = CoopNet.Instance;

            yield return At(t0, 2f);
            Check("o tio congelou 14 s carregando e não caiu", fixDrops == 0, fixDrops + " quedas");
            int papers = FindObjectsOfType<NewspaperC>().Length;
            CheckUncleFollow("história do tio acabada: o host vê o tio");
            Check("tio com o corpo ligado", GameRefs.Uncle.GetComponent<Animator>().enabled, "");
            yield return ObserverShot(UncleT(), "1_tio_de_volta", 2.2f);

            // item gasto e item novo
            ObjectPickupC x = null, y = null, w = null, a = null;
            yield return At(t0, 5f); Try(() => x = Spawn(3f, 0f), "criar item 1");
            yield return At(t0, 11f);
            int idX = IdOf(x);
            Line("item 1: id " + idX);
            if (x != null) Destroy(x.gameObject);
            yield return At(t0, 14f); Try(() => y = Spawn(3f, 0f), "criar item 2");
            yield return At(t0, 20f);
            int idY = IdOf(y);
            Check("item novo não reaproveita o número do que sumiu", idX >= 0 && idY > idX, idX + " depois " + idY);
            yield return At(t0, 23f);
            Check("item gasto pelo tio some no host (sem fantasma)", y == null, "");

            // os dois pegam o mesmo item
            yield return At(t0, 24f); Try(() => { w = Spawn(3f, 0f); a = Spawn(3f, 1.5f); }, "criar itens 3 e 4");
            yield return At(t0, 30f); Pick(w, "item 3");
            yield return At(t0, 33f); Check("os dois pegaram juntos: o host ficou com o item", InHand(w), HandNames());
            yield return At(t0, 33.5f); Try(() => Hands.DropAllItems(), "largar");
            yield return At(t0, 40f); Where("item 3 largado pelo host", w);
            yield return At(t0, 43f); Pick(w, "item 3 de novo");
            yield return At(t0, 46f); Check("de novo, com o tio segurando outro: ficou com o host", InHand(w) && items.HeldByOther(a), HandNames() + ", tio com o item 4: " + items.HeldByOther(a));
            yield return At(t0, 46.5f); Try(() => Hands.DropAllItems(), "largar");
            yield return At(t0, 56f); Check("depois o tio consegue pegar o item normalmente", items.HeldByOther(w) && items.HeldByOther(a), "");
            yield return At(t0, 64f); Where("item 3 largado pelo tio", w); Where("item 4 largado pelo tio", a);

            // erro no freio + tio no volante
            BrakeThrows = true;
            yield return At(t0, 69f);
            int calls = BrakeCalls;
            Check("tio está no volante", DriveSync.Instance.RemoteDriving, "");
            yield return At(t0, 71.5f); Check("o freio deu erro no clique do tio e ninguém caiu", BrakeCalls == calls + 1 && net.Connected && fixDrops == 0, (BrakeCalls - calls) + " clique(s)");
            BrakeThrows = false;
            yield return At(t0, 73f); Check("o clique seguinte no freio chega normal", BrakeCalls == calls + 2 && net.Connected, (BrakeCalls - calls) + " clique(s)");
            string gas = MainMenuC.Global.assignedInputStrings[DriveKeys.First];
            yield return At(t0, 74.3f); Check("tio acelerando: o host recebe a tecla", CoopInput.GetKey(gas), "");
            yield return At(t0, 76.2f); Check("internet do tio travou: o acelerador solta", !CoopInput.GetKey(gas) && net.Connected, "");
            yield return At(t0, 78.6f); Check("a internet voltou: a tecla volta", CoopInput.GetKey(gas) && net.Connected, "");

            // guarda da fronteira
            yield return At(t0, 83f);
            Try(() =>
            {
                var text = Language.Get("ba_gen_journ_13", "Speech") + " 3 " + Language.Get("ba_gen_journ_29", "Speech");
                var phrases = (List<KeyValuePair<string, string>>)AccessTools.Method(typeof(BorderSync), "GuardPhrases").Invoke(null, null);
                var parts = GuardSpeech.Split(text, phrases);
                Check("fala do guarda separada em frases", parts.Count == 3 && parts[0].text == "ba_gen_journ_13" && parts[2].text == "ba_gen_journ_29", phrases.Count + " frases; \"" + text + "\"");
                var b = FindObjectsOfType<BorderLogicC>().OrderBy(o => o.transform.position.z).FirstOrDefault();
                if (b != null) BorderSync.HostSaid(b, text);
                Line("fronteira na cena: " + (b != null ? "sim, mandei a fala" : "não"));
            }, "fala do guarda");

            // o tio sai com três itens na mão
            yield return At(t0, 90f);
            var sponge = FindObjectsOfType<SpongeC>().FirstOrDefault(s => items.HeldByOther(s.GetComponent<ObjectPickupC>()));
            var unpaid = FindObjectsOfType<ObjectPickupC>().FirstOrDefault(o => !o.isPurchased && o != null && (sponge == null || o.gameObject != sponge.gameObject) && items.HeldByOther(o));
            var store = unpaid != null && unpaid.store != null ? unpaid.store.GetComponent<StoreC>() : null;
            Check("tio com três itens na mão", items.HeldByOther(w) && sponge != null && unpaid != null, "item 3 " + items.HeldByOther(w) + ", esponja " + (sponge != null) + ", não pago " + (unpaid != null ? unpaid.name : "-"));
            Line("portão da loja: " + (store != null ? (store.gateClosed ? "fechado" : "aberto") : "-"));
            Check("o jornal do host não some por causa do idioma do tio", papers > 0 && FindObjectsOfType<NewspaperC>().Length == papers, papers + " jornal(is), agora " + FindObjectsOfType<NewspaperC>().Length);
            Check("nenhum erro do mod até aqui", modErrors.list.Count == 0, modErrors.list.Count == 0 ? "" : string.Join(" || ", modErrors.list.Take(8).ToArray()));
            Check("nenhum erro do jogo até aqui", errors == 0, errors + " erros");
            Check("ninguém caiu até aqui", fixDrops == 0, fixDrops + " quedas");

            yield return At(t0, 95f);
            Check("host percebeu que o tio saiu", !net.Connected && net.Mode == CoopMode.Host, net.Status);
            float ground = 0f;
            bool hasGround = w != null && Ground(w.transform.position, w.transform, out ground);
            Check("o item da mão do tio ficou no chão e dá para clicar", w != null && Clickable(w) && hasGround && Mathf.Abs(w.transform.position.y - ground) < 1f, w != null ? "altura " + (w.transform.position.y - ground).ToString("0.00") + " m, clicável " + Clickable(w) + ", pai " + (w.transform.parent != null ? w.transform.parent.name : "-") : "-");
            if (w != null) yield return ObserverShot(w.transform, "2_item_no_chao", 2f);
            Check("a esponja voltou para o balde", sponge != null && sponge.transform.parent == sponge.bucket.transform, sponge != null && sponge.transform.parent != null ? sponge.transform.parent.name : "-");
            Check("o não pago voltou para a prateleira", unpaid != null && unpaid.transform.parent == unpaid.returnPosition && unpaid.transform.localPosition.magnitude < 0.01f, "");
            Check("o portão da loja abriu", store != null && !store.gateClosed, "");
            var logic = GameRefs.Uncle.GetComponent<UncleLogicC>();
            Check("sem o tio, a história acabada volta a valer", logic.uncleGoneForever && logic.transform.GetChild(0).position.x < -1500f && !logic.GetComponent<Animator>().enabled, "");

            // as outras coisas que têm lugar certo: como se estivessem na mão do tio quando ele saiu
            var hold = AccessTools.Method(typeof(ItemSync), "RemoteHold");
            var leave = AccessTools.Method(typeof(ItemSync), "LeaveHere");
            Action<ObjectPickupC> gone = op => { hold.Invoke(items, new object[] { op }); op.transform.position = GameRefs.Player.transform.position + Vector3.up; leave.Invoke(items, new object[] { op }); };
            var pass = FindObjectsOfType<PassportLogicC>().FirstOrDefault(p => p.holdingPosition != null && p.GetComponent<ObjectPickupC>() != null);
            var iron = FindObjectsOfType<TyreIronC>().FirstOrDefault(i => i.carJack != null && i.GetComponent<ObjectPickupC>() != null);
            var pump = FindObjectsOfType<RefuelLogicC>().FirstOrDefault(p => p.holderObj != null && p.GetComponent<ObjectPickupC>() != null);
            var key = FindObjectsOfType<ObjectPickupC>().FirstOrDefault(o => o.name == "CarKey");
            yield return At(t0, 97f);
            if (pass != null) Try(() => gone(pass.GetComponent<ObjectPickupC>()), "passaporte");
            if (iron != null) Try(() => gone(iron.GetComponent<ObjectPickupC>()), "chave de roda");
            if (pump != null) Try(() => gone(pump.GetComponent<ObjectPickupC>()), "pistola da bomba");
            if (key != null) Try(() => gone(key), "chave do carro");
            if (a != null) Try(() =>
            {
                // dentro do carro: no banco do passageiro
                var car = GameRefs.Car;
                var seat = car.InverseTransformPoint(GameRefs.DriverSeatLoc.position); seat.x = -seat.x;
                hold.Invoke(items, new object[] { a });
                a.transform.position = car.TransformPoint(seat) + Vector3.up * 0.5f;
                leave.Invoke(items, new object[] { a });
            }, "item no carro");
            yield return At(t0, 100f);
            Check("passaporte no lugar dele", pass != null && pass.transform.parent == pass.holdingPosition, pass != null ? "" : "sem passaporte nesta cena");
            Check("chave de roda no macaco", iron != null && iron.transform.parent == iron.carJack.transform, iron != null ? "" : "sem macaco nesta cena");
            Check("pistola na bomba", pump != null && pump.transform.parent == pump.holderObj.transform, pump != null && pump.transform.parent != null ? pump.transform.parent.name : "sem posto nesta cena");
            var kp = key != null && key.transform.parent != null ? key.transform.parent.GetComponent<HoldingLogicC>() : null;
            Check("chave do carro na ignição", kp != null && key.placedAt == kp.gameObject, key != null && key.transform.parent != null ? key.transform.parent.name : "sem chave ou solta");
            Check("item que estava dentro do carro ficou no carro", a != null && a.transform.parent == GameRefs.Car, a != null ? "no espaço do carro " + GameRefs.Car.InverseTransformPoint(a.transform.position).ToString("0.00") : "-");
            if (a != null) yield return ObserverShot(a.transform, "3_item_no_carro", 2.5f);

            yield return At(t0, 105f); Pick(w, "item 3 do chão");
            yield return At(t0, 107f); Check("o host pega do chão o item que era do tio", InHand(w), HandNames());
            Try(() => Hands.DropAllItems(), "largar");

            // o tio volta a conectar e cai no meio da entrada
            yield return At(t0, 165f);
            Check("a sala continua aberta depois de tudo", net.Mode == CoopMode.Host && !net.Connected, net.Status);
            Check("nenhum erro do mod no roteiro todo", modErrors.list.Count == 0, modErrors.list.Count == 0 ? "" : string.Join(" || ", modErrors.list.Take(8).ToArray()));
            FixEnd();
            yield return Finish(Time.time, 1f);
        }

        // ================= tio =================

        private IEnumerator ClientFixesScript()
        {
            float t0 = Time.realtimeSinceStartup;
            var items = ItemSync.Instance;
            var net = CoopNet.Instance;

            yield return At(t0, 2f);
            Check("congelou 14 s carregando e não caiu", fixSlept && fixDrops == 0, fixDrops + " quedas");
            Check("conectei na tela inicial e estou no save do host, travado para gravar", SaveTransfer.HostSaveInMemory && ES3.loadedSave.uncleStoryCompleted, SaveNow());
            CheckSettings("no mundo do host");
            Check("entrei com o mundo pronto, mesmo tendo congelado", modErrors.entry.Count == 0, modErrors.entry.Count == 0 ? "" : string.Join(" || ", modErrors.entry.ToArray()));
            CheckHostPuppetStanding("vejo o host");
            yield return ObserverShot(HostPuppetT(), "1_host");

            ObjectPickupC x = null, y = null, w = null, a = null;
            yield return At(t0, 5f); Try(() => x = Spawn(3f, 0f), "criar item 1");
            yield return At(t0, 10f); int idX = IdOf(x); Line("item 1: id " + idX);
            yield return At(t0, 13.5f); Check("item gasto pelo host some aqui", x == null, "");
            yield return At(t0, 14f); Try(() => y = Spawn(3f, 0f), "criar item 2");
            yield return At(t0, 20f); Line("item 2: id " + IdOf(y));
            Check("item novo chegou com outro número", idX >= 0 && IdOf(y) > idX, idX + " depois " + IdOf(y));
            if (y != null) Destroy(y.gameObject); // agora quem gasta é o tio

            yield return At(t0, 24f); Try(() => { w = Spawn(3f, 0f); a = Spawn(3f, 1.5f); }, "criar itens 3 e 4");
            yield return At(t0, 29.9f); Pick(w, "item 3");
            yield return null;
            Line("logo depois de clicar: na minha mão " + InHand(w));
            yield return At(t0, 33f); Check("os dois pegaram juntos: saiu da minha mão e segue a do host", !InHand(w) && items.HeldByOther(w), "mãos: " + HandNames());
            yield return At(t0, 40f); Where("item 3 largado pelo host", w);
            Check("o item largado pelo host dá para clicar aqui", Clickable(w) && !items.HeldByOther(w), "");
            yield return At(t0, 41f); Pick(a, "item 4");
            yield return At(t0, 42.9f); Pick(w, "item 3 de novo");
            yield return At(t0, 46f); Check("de novo, segurando outro: só o item 3 saiu, o item 4 ficou", !InHand(w) && Hands.isHolding1 == (a != null ? a.gameObject : null) && Hands.isHolding2 == null, "mãos: " + HandNames());
            yield return At(t0, 53f); Pick(w, "item 3 sozinho");
            yield return At(t0, 55f); Check("depois consigo pegar o item 3", InHand(w) && InHand(a), "mãos: " + HandNames());
            yield return At(t0, 56.5f); Try(() => Hands.DropAllItems(), "largar");
            yield return At(t0, 64f); Where("item 3 largado pelo tio", w); Where("item 4 largado pelo tio", a);

            ES3.loadedSave.fov = 83f; Expected["fov"] = 83f; // mudou uma opção no menu de pausa, jogando
            yield return At(t0, 65f); Try(() => DriveSync.Instance.ClientRequestDriver(), "pedir o volante");
            yield return At(t0, 69.3f); Check("estou no volante", DriveSync.Instance.ClientDriving && UncleSync.Instance.IsSeated, "");
            var hb = GameRefs.Car.root.GetComponentInChildren<HandbrakeLogicC>(true);
            Try(() => hb.Trigger(), "freio");
            yield return At(t0, 72f); Try(() => hb.Trigger(), "freio de volta");
            yield return At(t0, 73.5f); FakeBits = 1;
            yield return At(t0, 74.7f);
            System.Threading.Thread.Sleep(2800); // a internet do tio trava com o acelerador apertado
            yield return At(t0, 79.5f); FakeBits = 0;
            yield return At(t0, 80f); Try(() => DriveSync.Instance.ClientLeaveDriver(), "sair do volante");
            yield return At(t0, 82f); Check("saí do volante", !DriveSync.Instance.ClientDriving && !UncleSync.Instance.IsSeated, "");

            yield return At(t0, 84.5f);
            Try(() =>
            {
                var here = AccessTools.Method(typeof(BorderSync), "PhraseHere");
                var parts = new List<GuardSpeech.Part> { new GuardSpeech.Part { isKey = true, text = "ba_gen_journ_13" }, new GuardSpeech.Part { text = " 3 " }, new GuardSpeech.Part { isKey = true, text = "ba_gen_journ_29" } };
                var mine = GuardSpeech.Join(parts, k => (string)here.Invoke(null, new object[] { k }));
                Check("fala do guarda no meu idioma (francês)", mine != null && mine.StartsWith("Nous avons"), "\"" + mine + "\"");
                if (FindObjectsOfType<BorderLogicC>().Length > 0)
                {
                    var dc = GameObject.FindWithTag("Director").GetComponent<DirectorC>();
                    var word = dc.dialogueHolder.GetComponent<DialogueStuffsC>().word;
                    Check("a fala que o host mandou apareceu em francês", word == mine, "\"" + word + "\"");
                }
            }, "fala do guarda");

            yield return At(t0, 85f); Pick(w, "item 3");
            var sponge = FindObjectsOfType<SpongeC>().Where(s => s.bucket != null && s.water != null && IdOf(s.GetComponent<ObjectPickupC>()) >= 0).OrderBy(s => (s.transform.position - GameRefs.Car.position).sqrMagnitude).FirstOrDefault();
            yield return At(t0, 85.8f); Pick(sponge != null ? sponge.GetComponent<ObjectPickupC>() : null, "esponja");
            var unpaid = FindObjectsOfType<ObjectPickupC>().Where(o => !o.isPurchased && o.returnPosition != null && o.store != null && o.store.GetComponent<StoreC>() != null && o.transform.parent == o.returnPosition && IdOf(o) >= 0)
                .OrderBy(o => o.name, StringComparer.Ordinal).FirstOrDefault();
            yield return At(t0, 86.6f); Pick(unpaid, "item não pago");
            yield return At(t0, 89f); Line("mãos antes de sair: " + HandNames());
            Check("nenhum erro do mod até aqui", modErrors.list.Count == 0, modErrors.list.Count == 0 ? "" : string.Join(" || ", modErrors.list.Take(8).ToArray()));
            Check("nenhum erro do jogo até aqui", errors == 0, errors + " erros");

            yield return At(t0, 91f);
            Line("saindo da sala com os itens na mão");
            net.Stop();
            yield return At(t0, 106f);
            Check("saí: voltei à tela inicial", SceneManager.GetActiveScene().buildIndex == 0 && !GameRefs.InGame, "cena " + SceneManager.GetActiveScene().buildIndex);
            Check("saí: o meu save voltou para a memória", OwnSaveBack, SaveNow());
            CheckSettings("de volta à tela inicial");
            yield return SplashToMenu();
            Check("no menu: continua o meu save", SceneManager.GetActiveScene().buildIndex == 1 && OwnSaveBack, SaveNow() + ", cena " + SceneManager.GetActiveScene().buildIndex);
            CheckSettings("no menu, com a opção que mudei jogando");

            // conecta no menu e a conexão cai com os olhos fechando
            net.StartClient("127.0.0.1", net.Port);
            float now = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - now < 30f && !SaveTransfer.EnterStarted) yield return null;
            Check("conectei no menu e comecei a entrar", SaveTransfer.EnterStarted && SaveTransfer.HostSaveInMemory && ES3.loadedSave.uncleStoryCompleted, SaveNow());
            now = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - now < 0.4f) yield return null;
            Line("caindo no meio da entrada (cena " + SceneManager.GetActiveScene().buildIndex + ")");
            net.Stop();
            now = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - now < 12f) yield return null;
            Check("caí entrando: voltei à tela inicial", SceneManager.GetActiveScene().buildIndex == 0 && !GameRefs.InGame, "cena " + SceneManager.GetActiveScene().buildIndex);
            Check("caí entrando: o meu save voltou para a memória", OwnSaveBack, SaveNow());
            yield return SplashToMenu();
            Check("no menu de novo: continua o meu save", SceneManager.GetActiveScene().buildIndex == 1 && OwnSaveBack, SaveNow() + ", cena " + SceneManager.GetActiveScene().buildIndex);
            CheckSettings("no fim");
            Check("o save do host nunca ia ser gravado no lugar do meu", SaveLeaks == 0, SaveLeaks + " vez(es)");
            Check("nenhum erro do mod no roteiro todo", modErrors.list.Count == 0, modErrors.list.Count == 0 ? "" : string.Join(" || ", modErrors.list.Take(8).ToArray()));
            FixEnd();
            yield return Finish(Time.time, 1f);
        }

        private void FixEnd()
        {
            if (side == "tio") { PlayerPrefs.SetString("M2H_lastLanguage", fixLanguage); PlayerPrefs.Save(); } // o idioma de antes
        }
    }

    /// <summary>Roteiro "correcoes": ninguém grava o arquivo de save (o do host está com a história do tio marcada como acabada).</summary>
    [HarmonyPatch(typeof(ES3), "SaveFiles")]
    internal static class AutoTestNoSavePatch
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix()
        {
            if (!AutoTest.FixesMode) return true;
            if (AutoTest.FixesTio && ES3.loadedSave != null && ES3.loadedSave.uncleStoryCompleted && !SaveTransfer.HostSaveInMemory && !HostLeaveSync.InHostWorld) AutoTest.SaveLeaks++;
            return false;
        }
    }

    [HarmonyPatch(typeof(JalopyCoop.Patches.SaveLoadPatch), "ReadFile")]
    internal static class AutoTestReadPatch
    {
        private static void Postfix(ref SaveFile __result)
        {
            if (AutoTest.FixesMode && __result != null) __result = AutoTest.MarkSave(__result);
        }
    }

    [HarmonyPatch(typeof(HandbrakeLogicC), "Trigger")]
    internal static class AutoTestBrakePatch
    {
        private static void Prefix()
        {
            if (!AutoTest.FixesMode) return;
            AutoTest.BrakeCalls++;
            if (AutoTest.BrakeThrows) throw new Exception("erro de propósito");
        }
    }

    [HarmonyPatch(typeof(CoopInput), "ReadLocalDriveBits")]
    internal static class AutoTestDriveBitsPatch
    {
        private static void Postfix(ref ushort __result) { __result |= AutoTest.FakeBits; }
    }
}

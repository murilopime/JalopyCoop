using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using JalopyCoop.Net;
using JalopyCoop.UI;
using UnityEngine;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Save no co-op: o mundo é o do host.
    ///  - O tio, ao conectar no menu, pede o save do host. O host manda o save que tem na memória (ES3.loadedSave).
    ///  - O tio troca o save só NA MEMÓRIA (o arquivo dele nunca é gravado no co-op) e guarda as configurações dele
    ///    (vídeo, volumes, mouse, teclas). Assim, em outro PC, o tio começa no mesmo dia, com o mesmo
    ///    dinheiro, carro e mundo do host. No mesmo PC é o mesmo arquivo, nada muda.
    ///  - Se o tio clicar em Continuar antes de o save chegar, o Continuar espera e vai sozinho quando chegar.
    ///  - Dormir: o host salva no fim do dia (BedLogicC → SaveData); o tio não salva.
    /// </summary>
    public class SaveTransfer : MonoBehaviour
    {
        public static SaveTransfer Instance { get; private set; }

        public static bool Joining
        {
            get
            {
                foreach (var a in Environment.GetCommandLineArgs()) if (a.StartsWith("-coop-join=")) return true;
                var n = CoopNet.Instance;
                return n != null && n.Mode == CoopMode.Client;
            }
        }

        /// <summary>Tio: já tem o save do host na memória.</summary>
        public static bool HaveHostSave { get; private set; }
        internal static MainMenuBookC PendingContinue;
        internal static bool ContinuingNow;
        /// <summary>Tio: o Continuar para o mundo do host já foi dado (bloqueia um 2º). Zera no menu principal e ao desconectar.</summary>
        internal static bool EnterStarted;

        /// <summary>
        /// Tio: o ES3.loadedSave de agora é a cópia do save do host. Enquanto for, nada pode ir para o arquivo deste PC,
        /// mesmo sem conexão: ao trocar de cena ou fechar, o menu do jogo grava sozinho o que está na memória.
        /// </summary>
        internal static bool HostSaveInMemory { get; private set; }
        private static SaveFile ownSave; // o save deste PC, como estava antes da troca

        private float askTimer;

        private void Start()
        {
            Instance = this;
            var net = CoopNet.Instance;
            net.OnReliableData += OnReliableData;
            net.OnReliable += m => { if (m == Msg.SaveRequest) SendSave(); };
            net.OnConnectionChanged += c =>
            {
                if (c) return;
                askTimer = 0f;
                if (!GameRefs.InGame && !EnterStarted) { HaveHostSave = false; PendingContinue = null; } // no menu: na próxima conexão pede o save de novo
            };
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (s, m) =>
            {
                if (s.buildIndex == 1) mySettings = null; // o menu já leu o save
                if (s.buildIndex != 0) return; // 0 = tela inicial (idioma), 1 = menu, 2 = carregando, 3 = mundo; o jogo volta com LoadLevel(0)
                EnterStarted = false; HaveHostSave = false; PendingContinue = null;
            };
        }

        private float menuCheck;
        private float menuSince = -1f;

        private void Update()
        {
            var net = CoopNet.Instance;
            if (net == null || net.Mode != CoopMode.Client || !net.Connected || GameRefs.InGame) { menuSince = -1f; return; }
            if (HaveHostSave) { EnterWhenMenuReady(); return; }
            askTimer -= Time.unscaledDeltaTime;
            if (askTimer > 0f) return;
            askTimer = 5f; // pede de novo se não chegar
            net.SendReliable(Msg.SaveRequest);
            Plugin.Log.LogInfo("Save: pedi o save do host.");
        }

        /// <summary>
        /// O save chegou antes do menu principal (tio conectou na tela inicial): quando o menu aparecer e não tiver mais
        /// a tela "aperte uma tecla", entra sozinho. Procura 1x/s, só fora do jogo.
        /// </summary>
        private void EnterWhenMenuReady()
        {
            if (EnterStarted) return;
            menuCheck -= Time.unscaledDeltaTime;
            if (menuCheck > 0f) return;
            menuCheck = 1f;
            var book = FindObjectOfType<MainMenuBookC>();
            if (book == null || FindObjectOfType<SplashScreen>() != null) { menuSince = -1f; return; }
            if (menuSince < 0f) { menuSince = Time.realtimeSinceStartup; return; }
            if (Time.realtimeSinceStartup - menuSince < 2f) return; // deixa o menu terminar de abrir
            EnterStarted = true;
            ContinuingNow = true;
            try { book.CloseEyes(); } finally { ContinuingNow = false; }
            Plugin.Log.LogInfo("Save: entrando no mundo do host (o menu abriu depois do save chegar).");
        }

        private static float inGameHintUntil = -1f;

        /// <summary>Tio: o que está acontecendo, no meio da tela, até entrar no mundo do host.</summary>
        private void OnGUI()
        {
            var net = CoopNet.Instance;
            string msg = null;
            if (Time.realtimeSinceStartup < inGameHintUntil)
                msg = Lang.T("alreadyin");
            else if (net != null && net.Mode == CoopMode.Client && !GameRefs.InGame)
            {
                if (!net.Connected) msg = Lang.T("connectinghost");
                else if (!HaveHostSave) msg = Lang.T("waithost");
                else if (EnterStarted) msg = Lang.T("entering");
            }
            if (msg == null) return;
            var style = new GUIStyle(GUI.skin.label) { fontSize = 22, alignment = TextAnchor.MiddleCenter };
            style.normal.textColor = Color.white;
            GUI.Label(new Rect(0, Screen.height * 0.5f - 40, Screen.width, 80), msg, style);
        }

        // ================= host =================

        private static bool loggedNotInGame;

        private static void SendSave()
        {
            var net = CoopNet.Instance;
            if (net == null || net.Mode != CoopMode.Host) return;
            // Só manda com o host dentro do mundo (o tio pede de novo a cada 5 s e espera; -coop-host abre a sala no menu)
            if (!GameRefs.InGame)
            {
                if (!loggedNotInGame) { loggedNotInGame = true; Plugin.Log.LogInfo("Save: o tio pediu o save, mas ainda estou no menu; mando quando eu entrar no jogo."); }
                return;
            }
            loggedNotInGame = false;
            // passando o dia: o save ainda é o de ontem (o tio pede de novo a cada 5 s)
            if (JoinSync.DayBusy) { Plugin.Log.LogInfo("Save: o tio pediu o save, mas o dia está passando; mando depois de salvar."); return; }
            try
            {
                var save = ES3.loadedSave;
                if (save == null)
                {
                    var path = Application.persistentDataPath + "/Saves/Save.sfminsk";
                    if (!File.Exists(path)) { Plugin.Log.LogWarning("Save: o host não tem save para mandar."); return; }
                    save = JalopyCoop.Patches.SaveLoadPatch.ReadOnce(path);
                }
                var data = SaveBytes(save);
                net.SendReliable(Msg.SaveData, w => { w.Write(data.Length); w.Write(data); w.Write(SeededRandom.WorldSalt); });
                Plugin.Log.LogInfo("Save: mandei o save ao tio (" + data.Length + " bytes, #" + SeededRandom.Hash(Convert.ToBase64String(data)).ToString("X8") + ").");
            }
            catch (Exception e) { Plugin.Log.LogError("Save: falha ao mandar: " + Privacy.Hide(e.ToString())); }
        }

        /// <summary>Host: o save em bytes, só os valores (com o trânsito do -coop-traffic, só na cópia).</summary>
        internal static byte[] SaveBytes(SaveFile save)
        {
            var skipped = new List<string>();
            // -coop-traffic: o tio usa o aiCount do save do host; manda o valor que o host usa (só na cópia enviada)
            int keepAi = save.aiCount;
            if (Plugin.TrafficOverride >= 0) save.aiCount = Plugin.TrafficOverride;
            try { return SaveWire.Write(save, skipped); }
            finally
            {
                save.aiCount = keepAi;
                if (skipped.Count > 0) Plugin.Log.LogWarning("Save: partes que o mod não sabe mandar (outra versão do jogo?): " + string.Join(", ", skipped.ToArray()));
            }
        }

        /// <summary>
        /// Tio: troca o save da memória pelo do host, mantendo as configurações deste jogador.
        /// Save estragado: exceção, e nada muda aqui.
        /// </summary>
        internal static void UseHostSave(byte[] data)
        {
            var skipped = new List<string>();
            var host = SaveWire.Read(data, skipped);
            if (skipped.Count > 0) Plugin.Log.LogWarning("Save: o save do host tem partes que este jogo não conhece (outra versão do jogo?): " + string.Join(", ", skipped.ToArray()));
            var mine = ES3.loadedSave;
            if (mine != null) CopySettings(mine, host);
            if (!HostSaveInMemory) ownSave = mine;
            HostSaveInMemory = true;
            ES3.loadedSave = host; // só memória: o tio nunca grava o arquivo no co-op
        }

        /// <summary>
        /// Tio fora do mundo do host: o save deste PC volta para a memória (lido do arquivo; se não der, o que estava antes da
        /// troca), com as configurações que o jogador mudou enquanto jogava.
        /// </summary>
        internal static void RestoreOwnSave()
        {
            var played = ES3.loadedSave;
            mySettings = !HostSaveInMemory || ownSave != null ? played : null; // senão as da memória são as do host
            // Lê direto: o ES3.Global costuma estar null aqui (o ES3 repetido de cada cena zera ele ao ser destruído)
            var own = JalopyCoop.Patches.SaveLoadPatch.ReadFile();
            // sem arquivo vem um save em branco: se havia um na memória (o arquivo pode estar sendo regravado), vale ele
            bool noFile = !File.Exists(Application.persistentDataPath + "/Saves/Save.sfminsk");
            if (own == null || (noFile && ownSave != null)) own = HostSaveInMemory ? ownSave : played;
            if (own != null && mySettings != null && mySettings != own) CopySettings(mySettings, own);
            ES3.loadedSave = own;
            ownSave = null;
            HostSaveInMemory = false;
            Plugin.Log.LogInfo("Sair: o save deste PC voltou para a memória (o do host era só cópia).");
        }

        private static SaveFile mySettings; // tio: configurações de quando saiu do mundo do host, até o menu abrir

        /// <summary>
        /// O jogo leu o save deste PC (o ES3 nasce no MENU, cena 1, e lê de novo quando se volta a ele). Se o tio conectou na
        /// tela inicial (cena 0), o save do host já está na memória: esta leitura o apagava e o tio entrava no mundo dele.
        /// </summary>
        internal static void OwnSaveRead(SaveFile own)
        {
            if (own != null && mySettings != null) CopySettings(mySettings, own);
            if (!HostSaveInMemory) { ES3.loadedSave = own; return; }
            ownSave = own;
            if (own != null) CopySettings(own, ES3.loadedSave);
            Plugin.Log.LogInfo("Save: o jogo leu o save deste PC, mas o do host continua valendo (só as configurações são deste PC).");
        }

        private static void CopySettings(SaveFile from, SaveFile to)
        {
            foreach (var name in KeepLocal)
            {
                var f = typeof(SaveFile).GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null) f.SetValue(to, f.GetValue(from));
                else Plugin.Log.LogWarning("Save: configuração " + name + " não existe no save deste jogo.");
            }
        }

        // ================= tio =================

        // Tudo o que é do jogador ou do PC dele, não do mundo. O trânsito (aiCount) fica o do host: muda o mundo.
        private static readonly string[] KeepLocal =
        {
            "fov", "masterVolume", "effectsVolume", "musicVolume",
            "mouseSensitivity", "mouseSmooth", "lookInvert", "padInput2", "assignedInputStrings", "reticule",
            "resolutionX", "resolutionY", "fullScreenState", "newMonitorIndex", "vSyncState", "qualityState",
            "aaSetting", "ssaoSetting", "mirrorEnabled", "mirrorState", "preventFlickeringLights", "preventFlickerLight"
        };

        private void OnReliableData(Msg type, BinaryReader r)
        {
            if (type != Msg.SaveData) return;
            if (CoopNet.Instance.Mode != CoopMode.Client) return;
            if (GameRefs.InGame) { Plugin.Log.LogWarning("Save: chegou com o jogo já carregado; para entrar no mundo do host, volte ao menu."); inGameHintUntil = Time.realtimeSinceStartup + 10f; return; }
            try
            {
                var data = SaveWire.ReadBlock(r);
                uint salt = r.ReadUInt32();
                UseHostSave(data); // as configurações são do jogador, não do mundo
                DaySeed.Apply(salt, "do host"); // antes de a cidade nascer
                HaveHostSave = true;
                Plugin.Log.LogInfo("Save: usando o save do host (" + data.Length + " bytes, #" + SeededRandom.Hash(Convert.ToBase64String(data)).ToString("X8") + "). O save deste PC não foi mexido.");
                // Entra sozinho no mundo do host: o tio só clicou Conectar no menu (ou já tinha clicado Continuar)
                var book = PendingContinue != null ? PendingContinue : FindObjectOfType<MainMenuBookC>();
                PendingContinue = null;
                if (book != null && !EnterStarted)
                {
                    EnterStarted = true;
                    ContinuingNow = true;
                    try { book.CloseEyes(); } finally { ContinuingNow = false; }
                    Plugin.Log.LogInfo("Save: entrando no mundo do host.");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Save: save do host inválido: " + e);
                if (!HaveHostSave) CoopNet.Instance.Leave(Phrase.Of("badsave")); // senão pediria o mesmo save para sempre
            }
        }
    }

    /// <summary>Tio: Continuar só depois de ter o save do host (senão o mundo não bate).</summary>
    [HarmonyPatch(typeof(MainMenuBookC), "CloseEyes")]
    internal static class ContinueWaitsForSavePatch
    {
        private static bool Prefix(MainMenuBookC __instance)
        {
            if (SaveTransfer.ContinuingNow) return true;
            // Já está entrando no mundo do host: um 2º Continuar (clique ou -coop-continue) carregaria a cena de novo
            if (SaveTransfer.Joining && SaveTransfer.EnterStarted) { Plugin.Log.LogInfo("Save: Continuar ignorado (já entrando no mundo do host)."); return false; }
            if (!SaveTransfer.Joining) return true;
            if (SaveTransfer.HaveHostSave) { SaveTransfer.EnterStarted = true; return true; }
            SaveTransfer.PendingContinue = __instance;
            Plugin.Log.LogInfo("Save: Continuar vai esperar o save do host.");
            return false;
        }
    }
}

using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using JalopyCoop.Net;
using JalopyCoop.UI;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Host saiu do mundo: "Salvar e sair para o menu" (MainMenuC.SaveData(2)) ou fechou o jogo.
    ///  - Host: manda "saí" (HostLeft); fechando o jogo, a conexão cai de qualquer jeito.
    ///  - Tio: com "saí" ou com a conexão caindo dentro do mundo do host, desconecta e volta ao menu principal.
    ///  - Tio "Salvar e sair" dele: o save fica bloqueado (só o host salva), então desconecta e vai ao menu também.
    ///  - Save do tio protegido: enquanto ele está no mundo do host (InHostWorld) ou com o save do host na memória
    ///    (SaveTransfer.HostSaveInMemory, já no menu) nada grava o arquivo, mesmo depois de desconectar; no menu o save
    ///    do PC dele volta para a memória (o do host era só cópia).
    /// Só por evento: nada de varrer a cena.
    /// </summary>
    public class HostLeaveSync : MonoBehaviour
    {
        /// <summary>Tio: está (ou estava, até chegar no menu) dentro do mundo do host.</summary>
        internal static bool InHostWorld;

        private static HostLeaveSync instance;
        private static bool leaving;
        private static Phrase notice;
        private static float noticeUntil = -1f;

        private void Start()
        {
            instance = this;
            var net = CoopNet.Instance;
            net.OnReliable += m => { if (m == Msg.HostLeft) OnHostLeft(); };
            net.OnConnectionChanged += OnConnectionChanged;
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private void OnSceneLoaded(Scene s, LoadSceneMode m)
        {
            var net = CoopNet.Instance;
            if (s.buildIndex == 1) return; // o menu ainda não é o mundo do host, mesmo conectado
            if (s.buildIndex >= FirstWorldScene)
            {
                if (net != null && net.Mode == CoopMode.Client) InHostWorld = true;
                else if (SaveTransfer.HostSaveInMemory)
                {
                    InHostWorld = true; // a conexão caiu com os olhos fechando: não fica sozinho na cópia do mundo do host
                    GoToMenu(Lost);
                }
                return;
            }
            leaving = false;
            if (!InHostWorld && !SaveTransfer.HostSaveInMemory) return;
            InHostWorld = false;
            SaveTransfer.RestoreOwnSave();
        }

        // 0 = tela inicial (idioma), 1 = menu, 2 = carregando, 3 = mundo
        private const int FirstWorldScene = 2;

        private static readonly Phrase Lost = Phrase.Of("lost");

        private void OnConnectionChanged(bool connected)
        {
            var net = CoopNet.Instance;
            if (connected || net.Connected) return; // SessionReset (voltar para casa) não é saída
            if (leaving) return;
            if (SceneManager.GetActiveScene().buildIndex >= FirstWorldScene)
            {
                if (InHostWorld) GoToMenu(Lost);
                return;
            }
            // Ainda na tela inicial ou no menu, já com o save do host na memória
            if (!SaveTransfer.HostSaveInMemory) return;
            if (SaveTransfer.EnterStarted) GoToMenu(Lost); // já entrando: volta à tela inicial, e lá o save volta
            else SaveTransfer.RestoreOwnSave();
        }

        private static void OnHostLeft()
        {
            var net = CoopNet.Instance;
            if (net.Mode != CoopMode.Client) return;
            Plugin.Log.LogInfo("Sair: o host saiu do mundo.");
            if (!InHostWorld || leaving) { net.Stop(); return; }
            GoToMenu(Phrase.Of("hostleft"));
            net.Stop();
        }

        /// <summary>Tio escolheu "Salvar e sair": no co-op só o host salva; sai da sala e vai ao menu.</summary>
        internal static void ClientQuit()
        {
            var net = CoopNet.Instance;
            if (leaving) return;
            GoToMenu(Phrase.Of("youleft"));
            if (net != null) net.Stop();
        }

        private static void GoToMenu(Phrase why)
        {
            if (leaving || instance == null) return;
            leaving = true;
            notice = why;
            noticeUntil = Time.realtimeSinceStartup + 8f;
            Plugin.Log.LogInfo("Sair: " + why.Log);
            instance.StartCoroutine(instance.LoadMenu());
        }

        /// <summary>Tio: volta ao menu por um motivo do co-op (ex.: o save que ele carregou ficou velho).</summary>
        internal static void LeaveBecause(Phrase why)
        {
            GoToMenu(why);
            CoopNet.Instance.Stop();
        }

        private IEnumerator LoadMenu()
        {
            Time.timeScale = 1f; // o menu de pausa pode estar aberto
            yield return new WaitForSecondsRealtime(0.5f);
            Application.LoadLevel(0);
        }

        // ================= host =================

        internal static void HostQuitToMenu()
        {
            var net = CoopNet.Instance;
            if (net == null || net.Mode != CoopMode.Host || !net.Connected) return;
            net.SendReliable(Msg.HostLeft);
            Plugin.Log.LogInfo("Sair: fui para o menu; avisei o tio.");
        }

        private void OnGUI()
        {
            if (notice == null || Time.realtimeSinceStartup > noticeUntil) return;
            var style = new GUIStyle(GUI.skin.label) { fontSize = 22, alignment = TextAnchor.MiddleCenter };
            style.normal.textColor = Color.white;
            GUI.Label(new Rect(0, Screen.height * 0.5f - 40, Screen.width, 80), notice.ToString(), style);
        }
    }

    [HarmonyPatch(typeof(MainMenuC), "SaveData")]
    internal static class HostQuitSavePatch
    {
        private static void Postfix(int state)
        {
            if (state != 2) return;
            try { HostLeaveSync.HostQuitToMenu(); }
            catch (Exception e) { Plugin.Log.LogError("HostLeaveSync: " + e); }
        }
    }
}

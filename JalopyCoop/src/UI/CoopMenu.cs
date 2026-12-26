using BepInEx.Configuration;
using JalopyCoop.Net;
using UnityEngine;

namespace JalopyCoop.UI
{
    /// <summary>
    /// Janela F7: o host cria a sala dentro do save; o tio, no menu principal, vê as salas da rede e conecta (ou digita o IP).
    /// Também a linha de status no canto.
    /// </summary>
    public class CoopMenu : MonoBehaviour
    {
        public ConfigEntry<string> HostAddress;
        public ConfigEntry<int> Port;
        public ConfigEntry<string> RoomName;
        public ConfigEntry<string> Nick;
        public ConfigEntry<bool> ShowStatus;

        private bool open;
        /// <summary>Testes: janela aberta sem apertar F7 (LangShots).</summary>
        internal static bool ForceOpen;
        private Rect window = new Rect(20, 60, 460, 120);
        private const float LabelWidth = 150f; // cabe o texto mais comprido entre os idiomas
        private string ipText;
        private string portText;
        private bool cursorWasVisible;
        private bool wasInGame;
        private CursorLockMode cursorWasLock;

        private void Start()
        {
            ipText = HostAddress.Value;
            portText = Port.Value.ToString();
        }

        // FPS médio do último meio segundo (tempo real, não muda com a pausa do jogo)
        private int fps;
        private int frames;
        private float fpsTimer;
        private bool fpsLogged;

        private void Update()
        {
            frames++;
            fpsTimer += Time.unscaledDeltaTime;
            if (fpsTimer >= 0.5f)
            {
                fps = Mathf.RoundToInt(frames / fpsTimer); frames = 0; fpsTimer = 0f;
                if (!fpsLogged && JalopyCoop.Sync.GameRefs.InGame)
                {
                    fpsLogged = true;
                    Plugin.Log.LogInfo("FPS: " + fps + " (limite do jogo " + Application.targetFrameRate + ", vsync " + QualitySettings.vSyncCount
                        + ", tela " + Screen.currentResolution.refreshRate + " Hz).");
                }
            }
            bool inGame = JalopyCoop.Sync.GameRefs.InGame;
            // O tio clica Conectar e a janela ficava aberta a viagem toda, com o mouse solto. O mundo abriu: fecha
            // (sem mexer no mouse: o MouseLook do jogo prende ele de novo).
            if (inGame && !wasInGame) open = false;
            wasInGame = inGame;
            if (Input.GetKeyDown(KeyCode.F3) && ShowStatus != null) ShowStatus.Value = !ShowStatus.Value; // esconde/mostra a linha do co-op (fica salvo)
            if (Input.GetKeyDown(KeyCode.F7))
            {
                open = !open;
                if (open)
                {
                    window.height = 120f; // volta a crescer só o que precisar
                    cursorWasVisible = Cursor.visible;
                    cursorWasLock = Cursor.lockState;
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                }
                else
                {
                    Cursor.visible = cursorWasVisible;
                    Cursor.lockState = cursorWasLock;
                }
            }
            else if (open)
            {
                // O jogo esconde o cursor sozinho; mantém visível com a janela aberta.
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
        }

        /// <summary>
        /// A janela nunca sai da tela (resolução menor, arrasto com o mouse preso no jogo): fora dela o F7 parecia não
        /// funcionar, e só abrir o jogo de novo resolvia.
        /// </summary>
        private void KeepOnScreen()
        {
            float x = Mathf.Clamp(window.x, 0f, Mathf.Max(0f, Screen.width - window.width));
            float y = Mathf.Clamp(window.y, 0f, Mathf.Max(0f, Screen.height - window.height));
            if (x == window.x && y == window.y) return;
            if (window.xMax < 40f || window.x > Screen.width - 40f || window.yMax < 40f || window.y > Screen.height - 40f)
                Plugin.Log.LogInfo("F7: a janela estava fora da tela (" + (int)window.x + ", " + (int)window.y + "); trouxe de volta.");
            window.x = x;
            window.y = y;
        }

        private void OnGUI()
        {
            var net = CoopNet.Instance;
            if (net == null) return;

            string line = "Co-op: " + net.Status; // no idioma do jogo (Lang)
            if (net.Connected) line += " | ping " + net.PingMs + " ms";
            line += " | " + fps + " fps";
            line += "   [" + Lang.T("keys") + "]";
            if (ShowStatus == null || ShowStatus.Value) GUI.Label(new Rect(10, 6, 1400, 22), line);

            // Avisos (DriveSync.Hint) não aparecem mais na tela: pedido do usuário. Vão para o log.

            if (open || ForceOpen) KeepOnScreen();
            if (open || ForceOpen) window = GUILayout.Window(0x4A43, window, DrawWindow, "Jalopy Co-op", GUILayout.Width(460));
            var disc = RoomDiscovery.Instance;
            if (disc != null) disc.Listening = open && !JalopyCoop.Sync.GameRefs.InGame;
        }

        /// <summary>
        /// Dentro do save: "Criar sala" (host). No menu principal: lista das salas da rede + IP (tio).
        /// O tio conectando no menu entra sozinho no mundo do host (SaveTransfer).
        /// </summary>
        private void DrawWindow(int id)
        {
            var net = CoopNet.Instance;
            bool inGame = JalopyCoop.Sync.GameRefs.InGame;
            GUILayout.Label(Lang.T("status", net.Status));
            GUILayout.Space(6);

            if (net.Mode == CoopMode.Host)
            {
                GUILayout.Label(Lang.T("roomopen", RoomName.Value, Lang.T("connect")));
                if (GUILayout.Button(Lang.T(net.Connected ? "closeroomkick" : "closeroom"))) net.Stop();
            }
            else if (net.Mode == CoopMode.Client)
            {
                if (GUILayout.Button(Lang.T("disconnect"))) net.Stop();
            }
            else if (inGame)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(Lang.T("roomname"), GUILayout.Width(LabelWidth));
                RoomName.Value = GUILayout.TextField(RoomName.Value ?? "", 40, GUILayout.Width(200));
                GUILayout.EndHorizontal();
                PortField();
                if (GUILayout.Button(Lang.T("create")))
                {
                    SavePort();
                    var rd = RoomDiscovery.Instance;
                    if (rd != null) rd.RoomName = RoomName.Value;
                    net.StartHost(Port.Value);
                }
                GUILayout.Label(Lang.T("joinhint"));
            }
            else
            {
                var rd = RoomDiscovery.Instance;
                GUILayout.BeginHorizontal();
                GUILayout.Label(Lang.T("nick"), GUILayout.Width(LabelWidth));
                Nick.Value = GUILayout.TextField(Nick.Value ?? "", CoopNet.MaxNick, GUILayout.Width(200));
                GUILayout.EndHorizontal();
                net.Nick = Nick.Value;
                GUILayout.Space(8);
                GUILayout.Label(Lang.T("rooms"));
                if (rd != null && rd.ListenError != null) GUILayout.Label("  " + Lang.T("searchfail", rd.ListenError));
                else if (rd == null || rd.Rooms.Count == 0) GUILayout.Label("  " + Lang.T("searching"));
                else
                {
                    foreach (var r in rd.Rooms.ToArray())
                    {
                        GUILayout.BeginHorizontal();
                        bool sameVersion = r.Protocol == CoopNet.ProtocolVersion;
                        GUILayout.Label("  " + r.Name + "  (" + r.Ip + ":" + r.Port + ")" + (sameVersion ? "" : "  - " + Lang.T("otherversion")), GUILayout.Width(300));
                        GUI.enabled = sameVersion;
                        if (GUILayout.Button(Lang.T("connect")))
                        {
                            HostAddress.Value = r.Ip;
                            ipText = r.Ip;
                            net.StartClient(r.Ip, r.Port);
                        }
                        GUI.enabled = true;
                        GUILayout.EndHorizontal();
                    }
                }
                GUILayout.Space(8);
                GUILayout.Label(Lang.T("byinternet"));
                GUILayout.BeginHorizontal();
                GUILayout.Label(Lang.T("hostip"), GUILayout.Width(LabelWidth));
                ipText = GUILayout.TextField(ipText, GUILayout.Width(170));
                GUILayout.EndHorizontal();
                PortField();
                if (GUILayout.Button(Lang.T("connectip")))
                {
                    SavePort();
                    HostAddress.Value = ipText.Trim();
                    net.StartClient(HostAddress.Value, Port.Value);
                }
            }
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 20f)); // só pela barra do título
        }

        private void PortField()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(Lang.T("port"), GUILayout.Width(LabelWidth));
            portText = GUILayout.TextField(portText, GUILayout.Width(60));
            GUILayout.EndHorizontal();
        }

        private void SavePort()
        {
            int p;
            if (int.TryParse(portText, out p) && p > 0 && p < 65536) Port.Value = p;
            portText = Port.Value.ToString();
        }
    }
}

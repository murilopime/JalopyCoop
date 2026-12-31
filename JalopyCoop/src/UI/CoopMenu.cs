using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using JalopyCoop.Net;
using UnityEngine;

namespace JalopyCoop.UI
{
    /// <summary>
    /// Menu F7, em uma folha do caderno do jogo: o host cria a sala dentro do save; o tio, no menu principal, vê as salas da
    /// rede e conecta (ou digita o IP). Também a etiqueta do co-op no canto da tela.
    /// </summary>
    public class CoopMenu : MonoBehaviour
    {
        public ConfigEntry<string> HostAddress;
        public ConfigEntry<int> Port;
        public ConfigEntry<string> RoomName;
        public ConfigEntry<string> Nick;
        public ConfigEntry<bool> ShowStatus;

        internal enum Page { Join, Create, Hosting, Client }

        private static bool open;
        /// <summary>Testes: menu aberto sem apertar F7, e em qual folha (LangShots).</summary>
        internal static bool ForceOpen;
        internal static Page? ForcePage;

        internal static bool Showing { get { return open || ForceOpen; } }

        private static Rect sheet; // onde a folha está agora (pixels)
        /// <summary>O mouse está em cima do menu: o clique é dele, e não do jogo atrás.</summary>
        internal static bool MouseOver
        {
            get
            {
                if (!Showing) return false;
                var m = Input.mousePosition;
                return sheet.Contains(new Vector2(m.x, Screen.height - m.y));
            }
        }

        /// <summary>Escrevendo num campo da folha: o teclado não é do jogo.</summary>
        internal static bool Typing { get { return open && typing; } }
        private static bool typing;

        internal static bool OnTheRight { get { return sheet.center.x > Screen.width / 2f; } }

        private Vector2 moved;     // quanto o jogador arrastou a folha (unidades do Theme)
        private bool dragging;
        private bool typeIp;       // campos do IP à mostra
        private bool typePort;
        private string ipText;
        private string portText;
        private bool cursorWasVisible;
        private bool wasInGame;
        private bool wasLoading;
        internal const int LoadingScene = 2; // 0 = tela inicial, 1 = menu, 2 = carregando, 3 = mundo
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
            if (inGame && !wasInGame) CloseSheet();
            wasInGame = inGame;
            // Começou a carregar o mundo: a folha sai da frente da tela de loading (F7 ainda abre, para desconectar)
            bool loading = !inGame && (Application.loadedLevel == LoadingScene || JalopyCoop.Sync.SaveTransfer.EnterStarted);
            if (loading && !wasLoading) CloseSheet();
            wasLoading = loading;
            if (Input.GetKeyDown(KeyCode.F3) && ShowStatus != null) ShowStatus.Value = !ShowStatus.Value; // esconde/mostra a linha do co-op (fica salvo)
            if (Input.GetKeyDown(KeyCode.F7))
            {
                open = !open;
                if (open)
                {
                    moved = Vector2.zero; // sempre abre no lugar certo, mesmo que tenha sido arrastada
                    dragging = false;
                    cursorWasVisible = Cursor.visible;
                    cursorWasLock = Cursor.lockState;
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                }
                else
                {
                    GUIUtility.keyboardControl = 0; // solta o campo em que estava escrevendo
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

        /// <summary>Fecha sem mexer no mouse: quem cuida dele daqui em diante é o jogo.</summary>
        private static void CloseSheet()
        {
            if (!open) return;
            open = false;
            GUIUtility.keyboardControl = 0; // solta o campo em que estava escrevendo
        }

        // ================= etiqueta do canto =================

        private void OnGUI()
        {
            var net = CoopNet.Instance;
            if (net == null) return;
            if (Event.current.type == EventType.Repaint && (ShowStatus == null || ShowStatus.Value))
            {
                Theme.Begin();
                DrawTag(net);
            }

            // Avisos (DriveSync.Hint) não aparecem mais na tela: pedido do usuário. Vão para o log.

            if (Showing)
            {
                Theme.Begin();
                DrawSheet(net);
                typing = GUIUtility.keyboardControl != 0; // só os campos ficam com o teclado
            }
            var disc = RoomDiscovery.Instance;
            if (disc != null) disc.Listening = open && !JalopyCoop.Sync.GameRefs.InGame;
        }

        // Está sempre na tela: só mede os textos de novo quando algum muda
        private string tagText, tagPing, tagRate, tagKeys, chatKeys, chatFor;
        private float tagW, tagPingW, tagRateW, tagKeysW;
        private int tagFps = -1, tagMs = -1, tagLook = -1;
        private List<string> tagLines;

        private void DrawTag(CoopNet net)
        {
            const float Size = 22f, Gap = 20f, Left = 14f, Top = 12f, MaxStatus = 760f;
            bool waiting = net.WaitingUncle; // o texto inteiro (porta e IP do Radmin) fica no menu
            bool told = Showing && net.Mode == CoopMode.Off; // por que não conectou: já está escrito na folha aberta
            string text = waiting ? Lang.T("waituncle") : told ? Lang.T("off") : net.Status; // no idioma do jogo (Lang)
            if (!net.Connected) text = "Co-op: " + text;
            string keys = Lang.T("keys");
            if (JalopyCoop.Sync.ChatSync.CanOpen)
            {
                if (chatFor != keys) { chatFor = keys; chatKeys = Lang.T("chatopen", JalopyCoop.Sync.ChatSync.KeyName) + " | " + keys; }
                keys = chatKeys;
            }
            int ms = net.Connected ? net.PingMs : -1000;
            if (text != tagText || keys != tagKeys || fps != tagFps || ms != tagMs || Theme.Look != tagLook)
            {
                tagText = text; tagKeys = keys; tagFps = fps; tagMs = ms; tagLook = Theme.Look;
                tagPing = net.Connected ? "ping " + ms + " ms" : null;
                tagRate = fps + " fps";
                tagLines = Theme.Wrap(text, Size, true, MaxStatus);
                tagW = 0f;
                foreach (var l in tagLines) tagW = Mathf.Max(tagW, Theme.Width(l, Size, true));
                tagPingW = tagPing != null ? Theme.Width(tagPing, Size, false) + Gap : 0f;
                tagRateW = Theme.Width(tagRate, Size, false) + Gap;
                tagKeysW = Theme.Width(keys, Size, false) + Gap;
            }
            Theme.Box(Left, Top, 24f + tagW + tagPingW + tagRateW + tagKeysW, 9f + tagLines.Count * 26f, Theme.Paper);
            float x = Left + 12f, y = Top + 17.5f;
            for (int i = 0; i < tagLines.Count; i++) Theme.Text(x, y + i * 26f, tagLines[i], Size, net.Connected ? Theme.Green : Theme.Gray, true);
            x += tagW + Gap;
            if (tagPing != null) { Theme.Text(x, y, tagPing, Size, Theme.Gray, false); x += tagPingW; }
            Theme.Text(x, y, tagRate, Size, Theme.Gray, false); x += tagRateW;
            Theme.Text(x, y, tagKeys, Size, Theme.Brown, false);
        }

        // ================= a folha =================

        private const float SheetWidth = 600f, PadLeft = 50f, PadRight = 34f, Inner = SheetWidth - PadLeft - PadRight;

        // Onde a folha está sendo desenhada. Medindo = só soma a altura, sem desenhar nem criar botões.
        private bool measuring;
        private float left, at;

        private void DrawSheet(CoopNet net)
        {
            bool inGame = JalopyCoop.Sync.GameRefs.InGame;
            var page = ForcePage ?? (net.Mode == CoopMode.Host ? Page.Hosting : net.Mode == CoopMode.Client ? Page.Client : inGame ? Page.Create : Page.Join);
            float screenW = Screen.width / Theme.S, screenH = Screen.height / Theme.S;

            measuring = true;
            at = 0f;
            DrawPage(page, net);
            float h = Mathf.Max(at, 340f), full = Theme.S;
            measuring = false;
            if (h > screenH - 8f) // mensagem comprida, muitas salas: a folha inteira encolhe até caber
            {
                Theme.Zoom((screenH - 8f) / h);
                screenW = Screen.width / Theme.S;
                screenH = Screen.height / Theme.S;
            }

            // No menu à direita; no mundo à esquerda. Nunca sai da tela (resolução menor, arrasto).
            float x = screenW * (page == Page.Join || !inGame ? 0.75f : 0.27f) - SheetWidth / 2f, y = (screenH - h) / 2f;
            Drag(ref x, ref y, screenW, screenH, h);
            sheet = Theme.Pixels(x, y, SheetWidth, h);
            Theme.Sheet(x, y, SheetWidth, h);
            left = x + PadLeft;
            at = y;
            DrawPage(page, net);
            Theme.Zoom(full / Theme.S);
            // Clique na folha fora dos campos: para de escrever
            if (Event.current.type == EventType.MouseDown && sheet.Contains(Event.current.mousePosition)) { GUIUtility.keyboardControl = 0; Event.current.Use(); }
        }

        /// <summary>Arrastar pela espiral.</summary>
        private void Drag(ref float x, ref float y, float screenW, float screenH, float h)
        {
            var e = Event.current;
            float maxX = Mathf.Max(0f, screenW - SheetWidth), maxY = Mathf.Max(0f, screenH - h);
            float px = Mathf.Clamp(x + moved.x, 0f, maxX), py = Mathf.Clamp(y + moved.y, 0f, maxY);
            if (e.type == EventType.MouseDown && e.button == 0 && Theme.Pixels(px, py, SheetWidth, Theme.SpiralHeight(SheetWidth)).Contains(e.mousePosition)) dragging = true;
            else if (e.rawType == EventType.MouseUp) dragging = false;
            else if (e.type == EventType.MouseDrag && dragging)
            {
                moved = new Vector2(px - x, py - y) + e.delta / Theme.S;
                px = Mathf.Clamp(x + moved.x, 0f, maxX);
                py = Mathf.Clamp(y + moved.y, 0f, maxY);
                e.Use();
            }
            x = px;
            y = py;
        }

        /// <summary>
        /// Dentro do save: "Criar sala" (host). No menu principal: lista das salas da rede + IP (tio).
        /// O tio conectando no menu entra sozinho no mundo do host (SaveTransfer).
        /// </summary>
        private void DrawPage(Page page, CoopNet net)
        {
            at += Theme.SpiralHeight(SheetWidth) + 15f;
            if (page == Page.Join) JoinPage(net);
            else if (page == Page.Create) CreatePage(net);
            else if (page == Page.Hosting) HostingPage(net);
            else ClientPage(net);

            at += 22f;
            string help = Lang.T("menukeys");
            Para(help, Mathf.Max(18f, Theme.Fit(help, 21f, false, Inner - 80f)), Theme.Brown, false, Inner - 80f);
            string v = "v" + Plugin.Version;
            if (!measuring) Theme.Text(left + Inner - Theme.Width(v, 21f, false), at - 13f, v, 21f, Theme.Brown, false);
            at += 24f;
        }

        private void JoinPage(CoopNet net)
        {
            Title(Lang.T("jointrip"));
            Problem(net);
            Field("nick", Lang.T("nick"), Theme.Width(Lang.T("nick"), 27f, false), Nick, CoopNet.MaxNick);
            net.Nick = Nick.Value;

            at += 12f;
            Para(Lang.T("rooms"), 27f, Theme.Gray, false, Inner);
            at += 8f;
            Rule();
            var rd = RoomDiscovery.Instance;
            bool any = rd != null && rd.Rooms.Count > 0;
            if (any) foreach (var r in rd.Rooms.Take(5).ToArray()) RoomRow(net, r);
            at += 10f;
            if (rd != null && rd.ListenError != null) Para(Lang.T("searchfail", rd.ListenError), 23f, Theme.Red, false, Inner);
            else Para(Lang.T(any ? "searchmore" : "searching"), 23f, Theme.Brown, false, Inner);

            at += 26f;
            Para(Lang.T("noroom"), 24f, Theme.Gray, false, Inner);
            at += 6f;
            if (Button(0f, 230f, 46f, Lang.T("typeip"), 25f, false, true)) typeIp = !typeIp;
            at += 46f;
            if (!typeIp) return;
            at += 14f;
            float label = Mathf.Max(Theme.Width(Lang.T("hostip"), 27f, false), Theme.Width(Lang.T("port"), 27f, false));
            ipText = Field("ip", Lang.T("hostip"), label, ipText, 60);
            portText = Field("port", Lang.T("port"), label, portText, 5);
            if (Button(0f, 230f, 48f, Lang.T("connect"), 27f, true, true))
            {
                SavePort();
                HostAddress.Value = ipText.Trim();
                net.StartClient(HostAddress.Value, Port.Value);
            }
            at += 48f;
        }

        private void RoomRow(CoopNet net, RoomDiscovery.Room r)
        {
            const float ButtonWidth = 160f, Height = 88f;
            bool sameVersion = r.Protocol == CoopNet.ProtocolVersion;
            if (!measuring)
            {
                float w = Inner - ButtonWidth - 16f;
                Theme.Line1(left, at + 30f, r.Name, 29f, Theme.Navy, true, w);
                Theme.Line1(left, at + 62f, Lang.T(sameVersion ? "ready" : "otherversion"), 23f, sameVersion ? Theme.Green : Theme.Red, true, w);
            }
            at += 20f;
            if (Button(Inner - ButtonWidth, ButtonWidth, 48f, Lang.T("connect"), 27f, true, sameVersion))
            {
                if (CoopNet.IsRadmin(r.Ip)) { HostAddress.Value = r.Ip; ipText = r.Ip; } // o da rede de casa não aparece no campo
                net.StartClient(r.Ip, r.Port);
            }
            at += Height - 20f;
            Rule();
        }

        private void CreatePage(CoopNet net)
        {
            Title(Lang.T("opentrip"));
            Problem(net);
            float label = Theme.Width(Lang.T("roomname"), 27f, false);
            if (typePort) label = Mathf.Max(label, Theme.Width(Lang.T("port"), 27f, false));
            Field("room", Lang.T("roomname"), label, RoomName, 40);
            if (typePort) portText = Field("port", Lang.T("port"), label, portText, 5);
            at += 8f;
            if (Button(0f, Inner, 56f, Lang.T("create"), 30f, true, true))
            {
                SavePort();
                var rd = RoomDiscovery.Instance;
                if (rd != null) rd.RoomName = RoomName.Value;
                net.StartHost(Port.Value);
            }
            at += 56f + 14f;
            Para(Lang.T("driverhint"), 24f, Theme.Brown, false, Inner);
            if (typePort) return;
            at += 16f;
            if (Button(0f, 200f, 44f, Lang.T("port") + " " + portText, 23f, false, true)) typePort = true;
            at += 44f;
        }

        private void HostingPage(CoopNet net)
        {
            Title(RoomName.Value);
            if (net.Connected) Para(net.Status, 27f, Theme.Green, true, Inner);
            else
            {
                Para(Lang.T("roomopen", RoomName.Value, Lang.T("connect")), 25f, Theme.Gray, false, Inner);
                at += 10f;
                Para(net.Status, 23f, Theme.Brown, false, Inner);
            }
            at += 22f;
            if (Button(0f, Inner, 52f, Lang.T(net.Connected ? "closeroomkick" : "closeroom"), 27f, true, true)) net.Stop();
            at += 52f;
        }

        private void ClientPage(CoopNet net)
        {
            Title("Jalopy Co-op");
            Para(net.Status, 27f, net.Connected ? Theme.Green : Theme.Gray, true, Inner);
            at += 22f;
            if (Button(0f, Inner, 52f, Lang.T("disconnect"), 27f, true, true)) net.Stop();
            at += 52f;
        }

        // ================= peças da folha =================

        private void Title(string text)
        {
            if (!measuring)
            {
                Theme.Fill(left - 6f, at, Inner + 12f, 56f, new Color(1f, 1f, 1f, 0.27f)); // a faixa clara da ficha do jogo
                float size = Theme.Fit(text, 42f, true, Inner);
                Theme.Line1(left + Mathf.Max(0f, (Inner - Theme.Width(text, size, true)) / 2f), at + 28f, text, 42f, Theme.Gray, true, Inner);
            }
            at += 56f + 22f;
        }

        /// <summary>Por que não conectou ou caiu (com o co-op desligado, o status guarda o motivo).</summary>
        private void Problem(CoopNet net)
        {
            if (net.Mode != CoopMode.Off || net.StatusIs("off")) return;
            Para(net.Status, 23f, Theme.Red, true, Inner);
            at += 14f;
        }

        private void Para(string text, float size, Color color, bool bold, float width)
        {
            float step = size * 1.26f;
            foreach (var line in Theme.Wrap(text, size, bold, width))
            {
                if (!measuring) Theme.Text(left, at + step / 2f, line, size, color, bold);
                at += step;
            }
        }

        private void Rule()
        {
            if (!measuring) Theme.Fill(left, at, Inner, 1.5f, Theme.Line);
            at += 1.5f;
        }

        private bool Button(float x, float w, float h, string text, float size, bool solid, bool enabled)
        {
            return !measuring && Theme.Button(left + x, at, w, h, text, size, solid, enabled);
        }

        private void Field(string id, string label, float labelWidth, ConfigEntry<string> value, int max)
        {
            string now = Field(id, label, labelWidth, value.Value, max);
            if (now != value.Value) value.Value = now; // cada mudança grava o arquivo de configuração
        }

        private string Field(string id, string label, float labelWidth, string value, int max)
        {
            bool above = labelWidth > Inner * 0.5f; // nome do campo comprido: fica em cima da linha
            if (above) Para(label, 27f, Theme.Gray, false, Inner);
            if (!measuring)
            {
                if (!above) Theme.Text(left, at + 20f, label, 27f, Theme.Gray, false);
                float x = above ? 0f : labelWidth + 14f;
                value = Theme.Field(id, left + x, at + 20f, Inner - x, value, max);
            }
            at += 56f;
            return value;
        }

        private void SavePort()
        {
            int p;
            if (int.TryParse(portText, out p) && p > 0 && p < 65536) Port.Value = p;
            portText = Port.Value.ToString();
        }
    }
}

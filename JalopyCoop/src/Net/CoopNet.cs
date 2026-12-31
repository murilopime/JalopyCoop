using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using JalopyCoop.UI;
using UnityEngine;

namespace JalopyCoop.Net
{
    public enum CoopMode { Off, Host, Client }

    /// <summary>
    /// Conexão host/cliente por IP direto, sem bibliotecas externas
    /// (o LiteNetLib não roda no Mono antigo do Jalopy: falta System.Runtime.Serialization).
    ///
    ///  - TCP na porta escolhida: aperto de mão (Hello/Welcome) e mensagens que não podem se perder.
    ///  - UDP na mesma porta: estado contínuo (carro, olhar), 20x/s, com número de sequência
    ///    para descartar pacotes velhos.
    ///
    /// Tudo roda na thread principal da Unity (sockets não bloqueantes lidos no Update).
    /// O host é a autoridade: roda o jogo de verdade e manda o estado.
    /// </summary>
    public class CoopNet : MonoBehaviour
    {
        public const int ProtocolVersion = 54;
        private const float SendInterval = 0.05f;   // 20 pacotes por segundo
        private const float TimeoutSeconds = 20f;
        private const float LoadingTimeoutSeconds = 120f; // alguém está carregando o mundo: o jogo dele pode travar no fim
        private const float ReplaceAfterSeconds = 12f;    // o mesmo tio voltando, com a conexão velha muda
        private const float ConnectTimeoutSeconds = 8f;
        private const float HelloTimeoutSeconds = 15f;    // conectou e não disse quem é: solta a vaga (só cabe um)
        public const int MaxNick = 20;
        private const int SIO_UDP_CONNRESET = -1744830452;

        public static CoopNet Instance { get; private set; }

        public CoopMode Mode { get; private set; }
        public bool Connected { get; private set; }
        private Phrase status = Phrase.Of("off");
        /// <summary>O que está acontecendo, no idioma do jogo (para a tela).</summary>
        public string Status { get { return status.ToString(); } }
        /// <summary>O status é este texto (pelo nome dele em src/Lang)?</summary>
        internal bool StatusIs(string key) { return status.Is(key); }
        /// <summary>Host: sala aberta e ninguém entrou ainda.</summary>
        internal bool WaitingUncle { get { return StatusIs("hosting") || StatusIs("hostingnoip"); } }
        public int PingMs { get; private set; }
        /// <summary>Tio: como o host me vê (escolhido no F7; vazio = só "tio"). Nunca o nome de usuário do Windows.</summary>
        public string Nick = "";
        /// <summary>Host: o apelido do tio que está conectado (vazio = não escolheu).</summary>
        internal string PeerNick { get; private set; }

        // Cada assinante roda separado (Call): um erro num sistema não derruba a conexão nem cala os outros.
        private Action<HostStateData>[] hostStateSubs = new Action<HostStateData>[0];
        private Action<ClientStateData>[] clientStateSubs = new Action<ClientStateData>[0];
        private Action<bool>[] connectionSubs = new Action<bool>[0];
        private Action<Msg>[] reliableSubs = new Action<Msg>[0];
        private Action<Msg, BinaryReader>[] reliableDataSubs = new Action<Msg, BinaryReader>[0];

        public event Action<HostStateData> OnHostState { add { hostStateSubs = With(hostStateSubs, value); } remove { hostStateSubs = Without(hostStateSubs, value); } }
        public event Action<ClientStateData> OnClientState { add { clientStateSubs = With(clientStateSubs, value); } remove { clientStateSubs = Without(clientStateSubs, value); } }
        public Func<HostStateData> BuildHostState;
        public Func<HostStateData, HostStateData> BuildHostStateExtra; // outros sistemas completam o pacote
        public Func<ClientStateData> BuildClientState;
        public event Action<bool> OnConnectionChanged { add { connectionSubs = With(connectionSubs, value); } remove { connectionSubs = Without(connectionSubs, value); } }
        /// <summary>Mensagens confiáveis simples (só o tipo), ex.: pedido/entrega do volante.</summary>
        public event Action<Msg> OnReliable { add { reliableSubs = With(reliableSubs, value); } remove { reliableSubs = Without(reliableSubs, value); } }
        /// <summary>Mensagem confiável com dados (o leitor já passou do byte de tipo, para cada assinante).</summary>
        public event Action<Msg, BinaryReader> OnReliableData { add { reliableDataSubs = With(reliableDataSubs, value); } remove { reliableDataSubs = Without(reliableDataSubs, value); } }

        private TcpListener listener;
        private TcpClient tcp;
        private FramedSocket link;             // as mensagens por cima do tcp (null enquanto conecta)
        private IAsyncResult connecting;
        private float connectStarted;
        private float acceptedAt;              // host: quando a conexão atual chegou
        private string typedAddress;           // tio: o endereço que digitou (não vai para o log)
        private UdpClient udp;
        private IPEndPoint remoteUdp;          // para onde mando UDP
        private IPAddress remoteIp;
        private int port;
        public int Port { get { return port; } }

        private readonly Dictionary<byte, uint> lastSeqIn = new Dictionary<byte, uint>();
        private uint seqOut;
        private float sendTimer;
        private float pingTimer;
        private float lastHeard;

        private void Awake()
        {
            Instance = this;
            PingMs = -1;
            PeerNick = "";
        }

        // ================= início / fim =================

        public void StartHost(int port)
        {
            Stop();
            try
            {
                this.port = port;
                listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                udp = MakeUdp(port);
                Mode = CoopMode.Host;
                string radmin = RadminIp();
                status = radmin != null ? Phrase.Of("hosting", port, radmin) : Phrase.Of("hostingnoip", port);
                Plugin.Log.LogInfo(ForLog(status.Log));
            }
            catch (Exception e)
            {
                Fail(Phrase.Of("hostfail", port, e.Message));
            }
        }

        public void StartClient(string address, int port)
        {
            Stop();
            try
            {
                this.port = port;
                typedAddress = address;
                remoteIp = Resolve(address);
                udp = MakeUdp(0);
                tcp = new TcpClient();
                tcp.NoDelay = true;
                connecting = tcp.BeginConnect(remoteIp, port, null, null);
                connectStarted = Time.realtimeSinceStartup;
                remoteUdp = new IPEndPoint(remoteIp, port);
                Mode = CoopMode.Client;
                status = Phrase.Of("connecting", Shown(remoteIp.ToString()) + ":" + port);
                Plugin.Log.LogInfo(ForLog(status.Log));
            }
            catch (Exception e)
            {
                Fail(Phrase.Of("connectfail", Shown(address) + ":" + port, e.Message));
            }
        }

        public void Stop()
        {
            bool was = Connected;
            Connected = false;
            CloseTcp(300); // o último aviso ("o host saiu") precisa sair
            if (listener != null) { try { listener.Stop(); } catch { } listener = null; }
            if (udp != null) { try { udp.Close(); } catch { } udp = null; }
            connecting = null;
            remoteUdp = null;
            lastSeqIn.Clear();
            Mode = CoopMode.Off;
            status = Phrase.Of("off");
            PingMs = -1;
            if (was) RaiseConnection(false);
        }

        private void Fail(Phrase msg)
        {
            Plugin.Log.LogError(ForLog(msg.Log));
            Stop();
            status = msg;
        }

        /// <summary>Tio: sai da sala e mostra o motivo no F7.</summary>
        internal void Leave(Phrase why)
        {
            if (Mode == CoopMode.Client) Fail(why);
        }

        /// <summary>Texto para o log, sem IP: quem relata um bug publica esse arquivo. (Na tela só aparece o do Radmin: Shown.)</summary>
        private string ForLog(string text) { return Privacy.Hide(text, typedAddress); }

        /// <summary>Perdeu o outro lado. O host volta a esperar; o cliente desliga.</summary>
        /// <param name="detail">Detalhe técnico, só para o log.</param>
        private void Drop(Phrase reason, string detail = null)
        {
            Plugin.Log.LogInfo("Desconectado: " + ForLog(reason.Log + (detail != null ? " [" + detail + "]" : "")));
            bool was = Connected;
            Connected = false;
            CloseTcp(0);
            remoteUdp = null;
            lastSeqIn.Clear();
            PingMs = -1;
            if (Mode == CoopMode.Host)
            {
                status = Phrase.Of("uncleleft", reason);
            }
            else
            {
                if (udp != null) { try { udp.Close(); } catch { } udp = null; }
                Mode = CoopMode.Off;
                status = Phrase.Of("disconnected", reason);
            }
            if (was) RaiseConnection(false);
        }

        private void CloseTcp(int waitMs)
        {
            if (link != null) { link.Close(waitMs); link = null; }
            if (tcp != null) { try { tcp.Close(); } catch { } tcp = null; }
            lagTcp.Clear();
            lagUdp.Clear();
        }

        private static UdpClient MakeUdp(int port)
        {
            var u = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            // No Windows, um "porta inalcançável" faz o próximo Receive dar erro. Desliga isso.
            try { u.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
            u.Client.Blocking = false;
            return u;
        }

        private static IPAddress Resolve(string address)
        {
            IPAddress ip;
            if (IPAddress.TryParse(address, out ip)) return ip;
            foreach (var a in Dns.GetHostAddresses(address))
            {
                if (a.AddressFamily == AddressFamily.InterNetwork) return a;
            }
            throw new SocketException((int)SocketError.HostNotFound); // a mensagem vem no idioma do Windows
        }

        // ================= assinantes =================

        private static T[] With<T>(T[] list, T item)
        {
            var l = new T[list.Length + 1];
            list.CopyTo(l, 0);
            l[list.Length] = item;
            return l;
        }

        private static T[] Without<T>(T[] list, T item)
        {
            var l = new List<T>(list);
            l.Remove(item);
            return l.ToArray();
        }

        private void RaiseConnection(bool connected)
        {
            foreach (var h in connectionSubs)
            {
                try { h(connected); }
                catch (Exception e) { LogHandlerError(connected ? "ao conectar" : "ao desconectar", e); }
            }
        }

        private void RaiseReliable(Msg type, BinaryReader r)
        {
            if (!Connected) return;
            foreach (var h in reliableSubs)
            {
                try { h(type); }
                catch (Exception e) { LogHandlerError("mensagem " + type, e); }
            }
            long start = r.BaseStream.Position;
            foreach (var h in reliableDataSubs)
            {
                if (!Connected) return; // um deles saiu da sala
                r.BaseStream.Position = start; // cada um lê do começo, mesmo que outro tenha parado no meio
                try { h(type, r); }
                catch (Exception e) { LogHandlerError("mensagem " + type, e); }
            }
        }

        private struct ErrorSeen { public float last; public int hidden; }
        private readonly Dictionary<string, ErrorSeen> errorsSeen = new Dictionary<string, ErrorSeen>();

        /// <summary>Erro num sistema do mod: vai para o log, no máximo 1x a cada 5 s para o mesmo erro (o estado chega 20x/s).</summary>
        private void LogHandlerError(string where, Exception e)
        {
            string key = where + "|" + e.GetType().Name + "|" + e.Message;
            ErrorSeen seen;
            float now = Time.realtimeSinceStartup;
            if (errorsSeen.TryGetValue(key, out seen) && now - seen.last < 5f)
            {
                seen.hidden++;
                errorsSeen[key] = seen;
                return;
            }
            if (errorsSeen.Count > 200) errorsSeen.Clear();
            Plugin.Log.LogError("Erro " + where + (seen.hidden > 0 ? " (+" + seen.hidden + " iguais)" : "") + ": " + ForLog(e.ToString()));
            errorsSeen[key] = new ErrorSeen { last = now };
        }

        // ================= laço principal =================

        /// <summary>Quanto tempo esperar sem ouvir o outro lado. Carregar o mundo num PC lento pode passar de 10 s parado.</summary>
        private float SilenceLimit()
        {
            bool loading = JalopyCoop.Sync.ReturnHomeSync.Reloading
                || (Mode == CoopMode.Host ? !JalopyCoop.Sync.JoinSync.UncleJoined : !JalopyCoop.Sync.JoinSync.WorldReady);
            return loading ? LoadingTimeoutSeconds : TimeoutSeconds;
        }

        private void Update()
        {
            if (Mode == CoopMode.Off) return;
            try
            {
                if (Mode == CoopMode.Host) AcceptClient();
                else FinishConnect();
                if (Mode == CoopMode.Off) return;

                ReadTcp();
                ReadUdp();
                FlushLag();
                if (Mode == CoopMode.Off) return;
                if (Mode == CoopMode.Host && !Connected && tcp != null && Time.realtimeSinceStartup - acceptedAt > HelloTimeoutSeconds)
                {
                    Plugin.Log.LogInfo("Uma conexão não disse quem era em " + (int)HelloTimeoutSeconds + " s; fechei para liberar a vaga.");
                    CloseTcp(0);
                    lastSeqIn.Clear();
                }

                float silent = Time.realtimeSinceStartup - lastHeard;
                if (Connected && silent > TimeoutSeconds && silent > SilenceLimit())
                {
                    Drop(Phrase.Of("silence", (int)silent));
                    return;
                }
                if (Connected) SendPeriodic();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Erro de rede: " + ForLog(e.ToString()));
                if (Mode == CoopMode.Host) Drop(Phrase.Of("neterror", e.Message));
                else Fail(Phrase.Of("neterror", e.Message));
            }
        }

        private void AcceptClient()
        {
            if (listener == null || !listener.Pending()) return;
            var incoming = listener.AcceptTcpClient();
            var ip = ((IPEndPoint)incoming.Client.RemoteEndPoint).Address;
            // A internet do tio caiu e ele está voltando: a conexão velha ainda parece aberta aqui
            if (tcp != null && ip.Equals(remoteIp) && Time.realtimeSinceStartup - lastHeard > ReplaceAfterSeconds) Drop(Phrase.Of("returning"));
            if (tcp != null)
            {
                incoming.Close(); // MVP: só um tio por vez
                return;
            }
            tcp = incoming;
            tcp.NoDelay = true;
            link = new FramedSocket(tcp.Client);
            remoteIp = ip;
            lastHeard = acceptedAt = Time.realtimeSinceStartup;
            Plugin.Log.LogInfo("Conexão TCP de " + ForLog(ip.ToString()) + ", aguardando Hello...");
        }

        private void FinishConnect()
        {
            if (connecting == null) return;
            if (!connecting.IsCompleted)
            {
                if (Time.realtimeSinceStartup - connectStarted > ConnectTimeoutSeconds)
                {
                    Fail(Phrase.Of("noanswer", Shown(remoteIp.ToString()) + ":" + port));
                }
                return;
            }
            try { tcp.EndConnect(connecting); }
            catch (Exception e) { connecting = null; Fail(Phrase.Of("connectfail", Shown(remoteIp.ToString()) + ":" + port, e.Message)); return; }
            connecting = null;
            link = new FramedSocket(tcp.Client);
            lastHeard = Time.realtimeSinceStartup;

            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write((byte)Msg.Hello);
            w.Write(ProtocolVersion);
            w.Write(Privacy.CleanName(Nick, MaxNick, ""));
            w.Write(((IPEndPoint)udp.Client.LocalEndPoint).Port);
            w.Write(Plugin.Version); // no fim: um host antigo lê o começo e ignora isto
            SendTcp(ms.ToArray());
            status = Phrase.Of("waitaccept");
        }

        // ================= TCP (mensagens com tamanho) =================

        private void SendTcp(byte[] payload)
        {
            if (link != null) link.Send(payload); // não trava: o que não couber agora sai nos próximos quadros
        }

        private void ReadTcp()
        {
            var l = link;
            if (l == null) return;
            l.Flush();
            l.Receive();
            byte[] payload;
            while (link == l && (payload = l.Next()) != null) // quem recebe pode fechar a conexão no meio
            {
                lastHeard = Time.realtimeSinceStartup;
                if (LagMs > 0) lagTcp.Enqueue(new KeyValuePair<float, byte[]>(Time.realtimeSinceStartup + LagMs / 2000f, payload));
                else HandleTcp(new BinaryReader(new MemoryStream(payload)));
            }
            // Só depois de entregar o que chegou: o "o host saiu" vem junto com o fim da conexão
            if (link == l && l.Error != null) Drop(Phrase.Of("closed"), l.Error);
        }

        // ================= atraso simulado (só para teste local: -coop-lag=ms) =================
        // Cada lado segura o que chega por metade do ping pedido: ping total ~ LagMs, como no online.
        // TCP sai na mesma ordem; UDP tem uma variação pequena (pode chegar fora de ordem, como na internet).

        /// <summary>Ping simulado em ms (0 = desligado). Só pela linha de comando de teste.</summary>
        public static int LagMs;
        private readonly Queue<KeyValuePair<float, byte[]>> lagTcp = new Queue<KeyValuePair<float, byte[]>>();
        private readonly List<LagPacket> lagUdp = new List<LagPacket>();
        private struct LagPacket { public float due; public byte[] data; public IPEndPoint from; }

        private void FlushLag()
        {
            if (LagMs <= 0) return;
            float now = Time.realtimeSinceStartup;
            while (lagTcp.Count > 0 && lagTcp.Peek().Key <= now && Mode != CoopMode.Off)
            {
                var payload = lagTcp.Dequeue().Value;
                HandleTcp(new BinaryReader(new MemoryStream(payload)));
            }
            for (int i = 0; i < lagUdp.Count && Mode != CoopMode.Off; )
            {
                if (lagUdp[i].due <= now) { var pk = lagUdp[i]; lagUdp.RemoveAt(i); HandleUdp(pk.data, pk.from); }
                else i++;
            }
        }

        private void HandleTcp(BinaryReader r)
        {
            var type = (Msg)r.ReadByte();
            switch (type)
            {
                case Msg.Hello:
                {
                    if (Mode != CoopMode.Host || Connected) break;
                    int version = r.ReadInt32();
                    string name = Privacy.CleanName(r.ReadString(), MaxNick, "");
                    int clientUdpPort = r.ReadInt32();
                    string mod = HasMore(r) ? Privacy.CleanName(r.ReadString(), 12, "?") : null; // mods antigos não mandam
                    remoteUdp = new IPEndPoint(remoteIp, clientUdpPort);
                    Plugin.Log.LogInfo("Hello de " + (name == "" ? "(sem apelido)" : name) + " (mod " + (mod ?? "antigo") + ", protocolo " + version + "), UDP " + clientUdpPort + ".");
                    if (version != ProtocolVersion)
                    {
                        Reply(Msg.Refuse);
                        Refused(Phrase.Of("uncletried", name == "" ? (object)Phrase.Of("uncle") : name, Other(mod, version), Plugin.Version));
                        break;
                    }
                    Reply(Msg.Welcome);
                    PeerNick = name;
                    SetConnected(name == "" ? Phrase.Of("uncleon") : Phrase.Of("uncleon_name", name));
                    break;
                }
                case Msg.Welcome:
                {
                    if (Mode != CoopMode.Client) break;
                    r.ReadInt32(); // id do tio
                    int version = HasMore(r) ? r.ReadInt32() : 0; // host antigo: só o id
                    string mod = version != 0 ? Privacy.CleanName(r.ReadString(), 12, "?") : null;
                    if (version != ProtocolVersion) { Fail(HostDiffers(mod)); break; }
                    SetConnected(Phrase.Of("hoston"));
                    break;
                }
                case Msg.Refuse:
                {
                    if (Mode != CoopMode.Client) break;
                    r.ReadInt32(); // no lugar do id do Welcome
                    r.ReadInt32(); // protocolo
                    Fail(HostDiffers(Privacy.CleanName(r.ReadString(), 12, "?")));
                    break;
                }
                default:
                    RaiseReliable(type, r);
                    break;
            }
        }

        private static bool HasMore(BinaryReader r) { return r.BaseStream.Position < r.BaseStream.Length; }

        /// <summary>Resposta do host ao Hello: aceito (Welcome) ou versão diferente (Refuse), sempre com a versão deste lado.</summary>
        private void Reply(Msg answer)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write((byte)answer);
            w.Write(1); // id do tio
            w.Write(ProtocolVersion);
            w.Write(Plugin.Version);
            SendTcp(ms.ToArray());
        }

        private static object Other(string mod, int protocol)
        {
            return mod ?? (object)Phrase.Of(protocol > 0 && protocol < ProtocolVersion ? "older" : "different");
        }

        private static Phrase HostDiffers(string mod)
        {
            return Phrase.Of("hostdiffers", mod ?? (object)Phrase.Of("older"), Plugin.Version);
        }

        /// <summary>Host: não deixou entrar. A sala continua aberta.</summary>
        private void Refused(Phrase why)
        {
            Plugin.Log.LogWarning(why.Log);
            CloseTcp(300);
            remoteUdp = null;
            lastSeqIn.Clear();
            status = why;
        }

        /// <summary>Manda uma mensagem confiável (TCP) que é só o tipo.</summary>
        public void SendReliable(Msg type)
        {
            if (!Connected || tcp == null) return;
            try { SendTcp(new[] { (byte)type }); }
            catch (Exception e) { Plugin.Log.LogWarning("Falha ao enviar " + type + ": " + e.Message); }
        }

        /// <summary>Manda uma mensagem confiável (TCP) com dados.</summary>
        public void SendReliable(Msg type, Action<BinaryWriter> body)
        {
            if (!Connected || tcp == null) return;
            try
            {
                var ms = new MemoryStream();
                var w = new BinaryWriter(ms);
                w.Write((byte)type);
                body(w);
                SendTcp(ms.ToArray());
            }
            catch (Exception e) { Plugin.Log.LogWarning("Falha ao enviar " + type + ": " + e.Message); }
        }

        /// <summary>
        /// A cena recarregou com os dois conectados (voltar para casa): avisa as sincronias como numa reconexão
        /// (false antes de recarregar, true depois), sem fechar a conexão.
        /// </summary>
        public void SessionReset(bool connected)
        {
            if (Connected) RaiseConnection(connected);
        }

        private void SetConnected(Phrase now)
        {
            Connected = true;
            status = now;
            lastHeard = Time.realtimeSinceStartup;
            Plugin.Log.LogInfo(now.Log);
            RaiseConnection(true);
        }

        // ================= UDP (estado contínuo) =================

        private void SendUdp(Msg type, Action<BinaryWriter> body)
        {
            if (udp == null || remoteUdp == null) return;
            var ms = new MemoryStream(128);
            var w = new BinaryWriter(ms);
            w.Write((byte)type);
            w.Write(++seqOut);
            body(w);
            var data = ms.ToArray();
            try { udp.Send(data, data.Length, remoteUdp); }
            catch (SocketException) { /* fila cheia ou rede caiu: o timeout cuida */ }
        }

        private void ReadUdp()
        {
            if (udp == null) return;
            while (udp != null && udp.Available > 0)
            {
                IPEndPoint from = null;
                byte[] data;
                try { data = udp.Receive(ref from); }
                catch (SocketException) { break; }
                if (remoteIp == null || !from.Address.Equals(remoteIp)) continue; // pacote de outro lugar
                if (data.Length < 5) continue;
                if (LagMs > 0)
                {
                    float d = LagMs / 2000f * UnityEngine.Random.Range(0.85f, 1.15f);
                    lagUdp.Add(new LagPacket { due = Time.realtimeSinceStartup + d, data = data, from = from });
                    lastHeard = Time.realtimeSinceStartup;
                    continue;
                }
                HandleUdp(data, from);
            }
        }

        private void HandleUdp(byte[] data, IPEndPoint from)
        {
            {

                var r = new BinaryReader(new MemoryStream(data));
                var type = (Msg)r.ReadByte();
                uint seq = r.ReadUInt32();
                uint last;
                if (lastSeqIn.TryGetValue((byte)type, out last) && seq <= last) return; // velho/duplicado
                lastSeqIn[(byte)type] = seq;
                lastHeard = Time.realtimeSinceStartup;
                if (Mode == CoopMode.Host && Connected) remoteUdp = from; // segue a porta real (NAT/VPN)
                if (!Connected) return;

                try
                {
                    switch (type)
                    {
                        case Msg.HostState:
                        {
                            var s = HostStateData.Read(r);
                            foreach (var h in hostStateSubs)
                            {
                                try { h(s); }
                                catch (Exception e) { LogHandlerError("no estado do host", e); }
                            }
                            break;
                        }
                        case Msg.ClientState:
                        {
                            var s = ClientStateData.Read(r);
                            foreach (var h in clientStateSubs)
                            {
                                try { h(s); }
                                catch (Exception e) { LogHandlerError("no estado do tio", e); }
                            }
                            break;
                        }
                        case Msg.Ping:
                        {
                            float t = r.ReadSingle();
                            SendUdp(Msg.Pong, w => w.Write(t));
                            break;
                        }
                        case Msg.Pong:
                            PingMs = (int)((Time.realtimeSinceStartup - r.ReadSingle()) * 1000f);
                            break;
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError("Pacote UDP inválido (" + type + "): " + e.Message);
                }
            }
        }

        private void SendPeriodic()
        {
            pingTimer += Time.unscaledDeltaTime;
            if (pingTimer >= 1f)
            {
                pingTimer = 0f;
                float now = Time.realtimeSinceStartup;
                SendUdp(Msg.Ping, w => w.Write(now));
            }

            sendTimer += Time.unscaledDeltaTime;
            if (sendTimer < SendInterval) return;
            sendTimer = 0f;

            try
            {
                if (Mode == CoopMode.Host && BuildHostState != null)
                {
                    var s = BuildHostState();
                    if (BuildHostStateExtra != null) s = BuildHostStateExtra(s);
                    SendUdp(Msg.HostState, w => s.Write(w));
                }
                else if (Mode == CoopMode.Client && BuildClientState != null)
                {
                    var s = BuildClientState();
                    SendUdp(Msg.ClientState, w => s.Write(w));
                }
            }
            catch (Exception e) { LogHandlerError("ao montar o meu estado", e); } // pula só este pacote
        }

        private void OnDestroy() { Stop(); }
        private void OnApplicationQuit()
        {
            // Host fechando o jogo: avisa o tio antes de fechar (se não chegar, a conexão caindo resolve igual)
            if (Mode == CoopMode.Host && Connected) { try { SendReliable(Msg.HostLeft); } catch { } }
            Stop();
        }

        /// <summary>Radmin VPN: 26.0.0.0/8. É o único IP que o mod mostra na tela (o da casa da pessoa não aparece).</summary>
        internal static bool IsRadmin(string ip)
        {
            IPAddress a;
            return IPAddress.TryParse(ip, out a) && a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes()[0] == 26;
        }

        /// <summary>Endereço para mostrar: o do Radmin inteiro, outro IP só o começo; nome digitado fica como está.</summary>
        internal static string Shown(string address) { return IsRadmin(address) ? address : Privacy.Hide(address, null); }

        /// <summary>O IP deste PC no Radmin, ou null se o Radmin não está ligado.</summary>
        private static string RadminIp()
        {
            try
            {
                foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()))
                    if (IsRadmin(ip.ToString())) return ip.ToString();
            }
            catch { }
            return null;
        }
    }
}

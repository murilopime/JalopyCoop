using System;
using System.Collections.Generic;
using System.Net.Sockets;

namespace JalopyCoop.Net
{
    /// <summary>
    /// Mensagens com tamanho (4 bytes + conteúdo) por TCP, sem nunca travar quem chama.
    /// O outro lado pode ficar muitos segundos sem ler (carregando o mundo): o que não couber no sistema espera numa fila
    /// e sai aos poucos (Flush, todo quadro). Antes o envio era bloqueante, e a fila cheia do tio congelava o host.
    /// Sem Unity aqui dentro: dá para testar fora do jogo.
    /// </summary>
    public sealed class FramedSocket
    {
        public const int MaxFrame = 1 << 20;        // mensagem maior que isso é erro
        public const int MaxPending = 8 << 20;      // fila de saída maior que isso: o outro lado parou de vez
        private const int ChunkOut = 32 * 1024;
        private const int MaxReadPerCall = 4 << 20; // não prende um quadro só lendo

        private readonly Socket sock;
        private readonly Queue<byte[]> outQueue = new Queue<byte[]>();
        private int outOffset;                      // quanto do primeiro da fila já saiu
        private byte[] inBuf = new byte[64 * 1024];
        private int inStart, inEnd;                 // bytes recebidos e ainda não entregues: [inStart, inEnd)

        /// <summary>Por que a conexão acabou (null = ainda viva).</summary>
        public string Error { get; private set; }
        /// <summary>Bytes esperando para sair.</summary>
        public int Pending { get; private set; }

        public FramedSocket(Socket connected)
        {
            sock = connected;
            sock.Blocking = false;
        }

        /// <summary>Põe na fila e já tenta mandar. Conexão com erro: ignora (Receive devolve false e o dono fecha).</summary>
        public void Send(byte[] payload)
        {
            if (payload.Length > MaxFrame) throw new ArgumentException("mensagem grande demais (" + payload.Length + " bytes)");
            if (Error != null) return;
            var frame = new byte[payload.Length + 4];
            frame[0] = (byte)payload.Length;
            frame[1] = (byte)(payload.Length >> 8);
            frame[2] = (byte)(payload.Length >> 16);
            frame[3] = (byte)(payload.Length >> 24);
            Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
            outQueue.Enqueue(frame);
            Pending += frame.Length;
            Flush();
            if (Error == null && Pending > MaxPending) Error = "o outro lado parou de receber";
        }

        /// <summary>Manda o que couber agora; o resto fica para a próxima.</summary>
        public void Flush()
        {
            while (Error == null && outQueue.Count > 0)
            {
                var frame = outQueue.Peek();
                int n;
                SocketError err;
                try { n = sock.Send(frame, outOffset, Math.Min(ChunkOut, frame.Length - outOffset), SocketFlags.None, out err); }
                catch (Exception e) { Error = e.Message; return; } // fechado
                if (err != SocketError.Success)
                {
                    if (!Busy(err)) Error = "conexão fechada (" + err + ")";
                    return;
                }
                if (n <= 0) return;
                outOffset += n;
                Pending -= n;
                if (outOffset < frame.Length) continue;
                outQueue.Dequeue();
                outOffset = 0;
            }
        }

        /// <summary>Lê tudo o que chegou. false = a conexão acabou (as mensagens já recebidas ainda saem no Next).</summary>
        public bool Receive()
        {
            for (int total = 0; Error == null && total < MaxReadPerCall; )
            {
                if (inEnd == inBuf.Length) MakeRoom();
                int n;
                SocketError err;
                try { n = sock.Receive(inBuf, inEnd, inBuf.Length - inEnd, SocketFlags.None, out err); }
                catch (Exception e) { Error = e.Message; break; }
                if (err != SocketError.Success)
                {
                    if (!Busy(err)) Error = "conexão fechada (" + err + ")";
                    break;
                }
                if (n <= 0) { Error = "conexão fechada"; break; }
                inEnd += n;
                total += n;
            }
            return Error == null;
        }

        /// <summary>Próxima mensagem inteira, ou null.</summary>
        public byte[] Next()
        {
            int have = inEnd - inStart;
            if (have < 4) return null;
            int len = inBuf[inStart] | inBuf[inStart + 1] << 8 | inBuf[inStart + 2] << 16 | inBuf[inStart + 3] << 24;
            if (len < 0 || len > MaxFrame)
            {
                Error = "pacote TCP inválido";
                inStart = inEnd = 0;
                return null;
            }
            if (have < 4 + len) return null;
            var payload = new byte[len];
            Buffer.BlockCopy(inBuf, inStart + 4, payload, 0, len);
            inStart += 4 + len;
            if (inStart == inEnd) inStart = inEnd = 0;
            return payload;
        }

        /// <summary>Fecha. O que ainda está na fila tem até <paramref name="waitMs"/> para sair (ex.: "o host saiu").</summary>
        public void Close(int waitMs)
        {
            int until = Environment.TickCount + waitMs;
            Flush();
            while (Error == null && outQueue.Count > 0)
            {
                int left = until - Environment.TickCount;
                if (left <= 0) break;
                try { if (!sock.Poll(left * 1000, SelectMode.SelectWrite)) break; }
                catch { break; }
                Flush();
            }
            if (Error == null) Error = "fechada";
            outQueue.Clear();
            Pending = 0;
            try { sock.Close(); } catch { }
        }

        private static bool Busy(SocketError e)
        {
            return e == SocketError.WouldBlock || e == SocketError.IOPending || e == SocketError.InProgress
                || e == SocketError.NoBufferSpaceAvailable || e == SocketError.Interrupted;
        }

        /// <summary>Junta o que falta entregar no começo; se já está cheio, dobra (cabe pelo menos uma mensagem inteira).</summary>
        private void MakeRoom()
        {
            int have = inEnd - inStart;
            var to = have > inBuf.Length / 2 ? new byte[inBuf.Length * 2] : inBuf;
            Buffer.BlockCopy(inBuf, inStart, to, 0, have);
            inBuf = to;
            inStart = 0;
            inEnd = have;
        }
    }
}

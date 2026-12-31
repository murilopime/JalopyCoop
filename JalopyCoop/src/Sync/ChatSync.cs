using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx.Configuration;
using JalopyCoop.Net;
using JalopyCoop.Patches;
using JalopyCoop.UI;
using UnityEngine;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Conversa entre os dois jogadores, na caixa de fala do jogo (ChatBubble). A tecla do chat abre a caixa, Enter manda, Esc
    /// cancela. Do outro lado a mensagem aparece letra por letra, como a fala de um personagem, e some sozinha. Quando é o tio
    /// quem fala, o corpo dele na tela do host faz a voz e o gesto do jogo. O texto não vai para o log nem para o save.
    /// </summary>
    public class ChatSync : MonoBehaviour
    {
        public ConfigEntry<KeyCode> Key;

        private struct Line { public string who, text; }

        private const float ReadTime = 4f, ReadPerLetter = 0.05f;

        private static ChatSync self;

        private ChatBubble box;   // a mensagem que chegou, ou a que está sendo escrita
        private DirectorC director;
        private float nextBuild;

        private readonly List<Line> waiting = new List<Line>(); // chegaram e ainda não apareceram
        private readonly ChatLimit sending = new ChatLimit(4f, 1f);
        private readonly ChatLimit receiving = new ChatLimit(8f, 1.5f); // com folga: a internet pode entregar várias juntas

        private bool writing;
        private readonly StringBuilder draft = new StringBuilder();
        private bool openKeyHeld; // a tecla que abriu ainda está apertada: a repetição dela não é texto
        private bool composing;
        private string shownDraft;

        private bool speaking;    // uma mensagem está na caixa
        private Line line;
        private int letters;
        private bool dots;        // reticências: o jogo demora mais em cada ponto
        private float nextLetter, closeAt;
        private float talkUntil;  // o corpo de quem falou faz o gesto até aqui
        private bool talking;

        private AudioSource ownVoice; // o tio ouvindo a si mesmo (a caixa se apaga antes de a voz acabar)

        private void Awake()
        {
            self = this;
            ownVoice = gameObject.AddComponent<AudioSource>();
            ownVoice.playOnAwake = false;
            ownVoice.spatialBlend = 0f;
            ownVoice.volume = 0.4f;
        }

        private void Start()
        {
            var net = CoopNet.Instance;
            net.OnReliableData += Received;
            net.OnConnectionChanged += connected => { Forget(); };
        }

        /// <summary>Dá para conversar agora: os dois dentro do mundo.</summary>
        internal static bool Available
        {
            get
            {
                var net = CoopNet.Instance;
                if (net == null || !net.Connected || ReturnHomeSync.Reloading || !GameRefs.InGame) return false;
                return net.Mode == CoopMode.Host ? JoinSync.UncleJoined : JoinSync.WorldReady;
            }
        }

        /// <summary>A tecla do chat funciona agora (para a etiqueta do canto).</summary>
        internal static bool CanOpen { get { return self != null && self.Key != null && self.Key.Value != KeyCode.None && Available; } }

        internal static string KeyName { get { return self != null && self.Key != null ? self.Key.Value.ToString() : "T"; } }

        private static bool Paused { get { return MainMenuC.Global != null && MainMenuC.Global.isPaused != 0; } }

        private void Update()
        {
            try { Step(); }
            catch (Exception e)
            {
                writing = false;
                Forget();
                Plugin.Log.LogError("Conversa: " + e);
            }
            TypingBlock.Set(writing || CoopMenu.Typing);
        }

        private void Step()
        {
            float now = Time.unscaledTime;
            Talk(now < talkUntil);
            if (!Available) { if (writing || speaking || waiting.Count > 0) Forget(); return; }
            if (Paused) // o menu de pausa fica na frente; o que chegou espera
            {
                if (writing) StopWriting();
                PutBack();
                if (box != null) box.Hide();
                return;
            }
            if (!Prepare(now)) return;

            bool busy = ChatBubble.Busy(director); // um personagem do jogo está falando
            if (writing)
            {
                if (CoopMenu.Showing) StopWriting();
                else Write();
            }
            else if (Key != null && Key.Value != KeyCode.None && !CoopMenu.Showing && Input.GetKeyDown(Key.Value)) StartWriting(busy);

            if (!writing) Read(now, busy);
            if (busy) box.Raise();
            box.Tick(Time.unscaledDeltaTime);
        }

        /// <summary>A caixa é uma cópia da do jogo: refaz quando a cena ou o tamanho da janela muda.</summary>
        private bool Prepare(float now)
        {
            if (box != null && !box.Stale) return true;
            if (now < nextBuild) return false;
            nextBuild = now + 0.5f;
            if (box != null) box.Destroy();
            box = null;
            if (writing) StopWriting();
            PutBack();
            var d = GameObject.FindWithTag("Director");
            director = d != null ? d.GetComponent<DirectorC>() : null;
            box = ChatBubble.Make(director, "JalopyCoop_Chat");
            if (box == null) return false;
            Plugin.Log.LogInfo("Conversa: caixa pronta (tecla " + KeyName + ").");
            return true;
        }

        // ================= escrever =================

        private void StartWriting(bool busy)
        {
            writing = true;
            openKeyHeld = true;
            composing = false;
            draft.Length = 0;
            shownDraft = null;
            if (speaking && letters < line.text.Length) PutBack(); // ainda estava aparecendo: volta inteira depois
            speaking = false;                     // já estava toda na caixa: foi lida
            Input.imeCompositionMode = IMECompositionMode.On; // japonês, chinês e coreano
            box.Text = "";
            box.Hint = Lang.T("chatkeys");
            box.Open(Lang.T("you"), busy, true);
        }

        private void StopWriting()
        {
            writing = false;
            Input.imeCompositionMode = IMECompositionMode.Auto;
            if (box == null) return;
            box.Hint = "";
            box.Close();
        }

        private void Write()
        {
            // Japonês, chinês e coreano: o Enter e o Esc também escolhem as letras; só valem para o chat depois disso
            bool choosing = composing;
            string pending = Input.compositionString ?? "";
            composing = pending.Length > 0;
            choosing |= composing;

            if (openKeyHeld && !TypingBlock.Held(Key.Value)) openKeyHeld = false;
            foreach (char c in Input.inputString)
            {
                if (c == '\b')
                {
                    if (draft.Length > 0) draft.Length--;
                }
                else if (openKeyHeld && IsOpenKey(c)) { }
                else if (draft.Length < ChatText.Max && ChatText.Allowed(c)) draft.Append(c);
            }
            if (!choosing)
            {
                if (TypingBlock.Pressed(KeyCode.Escape)) { StopWriting(); return; }
                if ((TypingBlock.Pressed(KeyCode.Return) || TypingBlock.Pressed(KeyCode.KeypadEnter)) && Send(draft.ToString())) { StopWriting(); return; }
            }
            string shown = draft + pending + (Time.unscaledTime % 1f < 0.6f ? "|" : "");
            if (shown != shownDraft) box.Text = shownDraft = shown;
        }

        private bool IsOpenKey(char c)
        {
            return string.Equals(Key.Value.ToString(), c.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>false = continua escrevendo (mandou muitas seguidas).</summary>
        private bool Send(string typed)
        {
            string clean = ChatText.Clean(typed);
            if (clean.Length == 0) return true; // Enter sem nada escrito: só fecha
            if (!sending.Take(Time.unscaledTime)) return false;
            var net = CoopNet.Instance;
            net.SendReliable(Msg.Chat, w => w.Write(clean));
            if (net.Mode == CoopMode.Client) UncleVoice.Say(ownVoice); // o tio ouve a própria voz
            return true;
        }

        // ================= receber =================

        private void Received(Msg type, BinaryReader r)
        {
            if (type != Msg.Chat) return;
            if (r.BaseStream.Length - r.BaseStream.Position > ChatText.MaxBytes || !receiving.Take(Time.unscaledTime)) return;
            string clean = ChatText.Clean(r.ReadString());
            if (clean.Length == 0 || !Available) return;
            var net = CoopNet.Instance;
            string who = net.Mode == CoopMode.Host ? (net.PeerNick.Length > 0 ? net.PeerNick : Lang.T("uncle")) : Lang.T("driver");
            waiting.Add(new Line { who = who, text = clean }); // se estou escrevendo, aparece quando eu terminar
            if (waiting.Count > 10) waiting.RemoveAt(0);
        }

        /// <summary>A mensagem da caixa volta para a frente da fila e aparece de novo, do começo.</summary>
        private void PutBack()
        {
            if (speaking) waiting.Insert(0, line);
            speaking = false;
        }

        /// <summary>Mostra as mensagens que chegaram, uma de cada vez, letra por letra (DialogueStuffsC.TypeText).</summary>
        private void Read(float now, bool busy)
        {
            if (!speaking)
            {
                if (waiting.Count == 0 || !box.Closed) return;
                line = waiting[0];
                waiting.RemoveAt(0);
                speaking = true;
                letters = 0;
                dots = false;
                closeAt = 0f;
                nextLetter = now;
                box.Text = "";
                box.Hint = "";
                box.Open(line.who, busy, true);
                Voice();
                return;
            }
            if (!box.Ready) return;
            if (letters < line.text.Length)
            {
                talkUntil = now + 0.2f;
                if (now < nextLetter) return;
                char c = line.text[letters++];
                box.Text = line.text.Substring(0, letters);
                box.Letter();
                bool dot = c == '.';
                nextLetter = now + box.LetterPause * (dot && dots ? 5f : 1f);
                dots = dot;
                if (letters == line.text.Length) closeAt = now + ReadTime + ReadPerLetter * letters;
            }
            else if (now >= closeAt - (waiting.Count > 0 ? ReadTime * 0.6f : 0f)) // tem outra na fila: passa mais rápido
            {
                speaking = false;
                box.Close();
            }
        }

        // ================= voz e gesto de quem falou =================

        private void Voice()
        {
            talkUntil = Time.unscaledTime + 0.3f; // e enquanto as letras aparecem
            if (CoopNet.Instance.Mode == CoopMode.Host) UncleVoice.Say(null); // o motorista não tem voz no jogo
        }

        private void Talk(bool on)
        {
            if (!on && !talking) return;
            talking = on;
            var net = CoopNet.Instance;
            HostPuppet.Talking = on && net != null && net.Mode == CoopMode.Client;
            if (UncleSync.Instance != null) UncleSync.Instance.Talk(on && net != null && net.Mode == CoopMode.Host);
        }

        private void Forget()
        {
            if (writing) Input.imeCompositionMode = IMECompositionMode.Auto;
            writing = speaking = false;
            waiting.Clear();
            talkUntil = 0f;
            Talk(false);
            if (box != null) box.Hide();
        }
    }

    /// <summary>A voz do tio nas conversas do jogo (UncleLogicC.AudioSpeech): um resmungo por fala.</summary>
    internal static class UncleVoice
    {
        private static readonly System.Random dice = new System.Random();

        /// <param name="own">null = sai da cabeça do tio, na tela do host. Senão, o som do próprio jogador-tio: o corpo dele
        /// está escondido na tela dele, então a voz sai baixa, sem lugar.</param>
        internal static void Say(AudioSource own)
        {
            var uncle = GameRefs.Uncle;
            var logic = uncle != null ? uncle.GetComponent<UncleLogicC>() : null;
            if (logic == null || logic.speech == null || logic.speech.Length == 0) return;
            var clip = logic.speech[dice.Next(Mathf.Max(1, logic.speech.Length - 1))]; // o jogo também nunca usa a última
            if (own != null) { if (clip != null) own.PlayOneShot(clip, 1f); return; }
            var mouth = logic.sleepParticle != null ? logic.sleepParticle.GetComponent<AudioSource>() : null;
            if (mouth != null && clip != null) mouth.PlayOneShot(clip, 1f);
        }
    }
}

using HarmonyLib;
using UnityEngine;

namespace JalopyCoop.UI
{
    /// <summary>
    /// Uma cópia da caixa de fala do jogo ("UI Root/Dialogue", a mesma do tio, do guarda e das lojas), só para o chat. A
    /// original não serve: é uma só para todos os personagens, espera um clique e trava as mãos do jogador. Copiando o objeto,
    /// letra, tamanho, cores e sons são os do jogo; o mod só tira o ícone do mouse e o script da conversa, e abre, escreve e
    /// fecha por conta própria.
    /// </summary>
    internal sealed class ChatBubble
    {
        // Posições na interface do jogo (0 = meio da tela, para cima = +)
        private const float Floor = -380f;                      // de onde a caixa menor "cresce"
        private const float RaisedBy = 218f, RaisedScale = 0.85f; // em cima da caixa de um personagem que está falando
        private const float OpenTime = 0.1f, CloseTime = 0.2f;  // como o jogo (DirectorC.BubbleOn/BubbleOff)

        private readonly GameObject go;
        private readonly UILabel text, name, hint;
        private readonly AudioSource voice;
        private readonly AudioClip[] letters;
        private readonly AudioClip opening;
        private readonly Vector3 home;
        private readonly int screenW, screenH;

        /// <summary>Tempo entre as letras, o do jogo.</summary>
        internal readonly float LetterPause;

        private bool wanted;   // aberta ou abrindo
        private float at;      // 0 = fechada, 1 = aberta
        private float raised;  // 0 = no lugar do jogo, 1 = em cima
        private bool raise;

        /// <summary>null = agora não dá (um personagem está falando, ou o mundo ainda está abrindo): tentar de novo depois.</summary>
        internal static ChatBubble Make(DirectorC director, string name)
        {
            var original = director != null ? director.dialogueHolder : null;
            if (original == null || Busy(director) || original.GetComponent<iTween>() != null) return null;
            return new ChatBubble(director, original, name);
        }

        /// <summary>Um personagem do jogo está falando? (fechada, a caixa dele fica com tamanho zero)</summary>
        internal static bool Busy(DirectorC director)
        {
            return director != null && director.dialogueHolder != null && director.dialogueHolder.transform.localScale.x > 0.01f;
        }

        private ChatBubble(DirectorC director, GameObject original, string called)
        {
            screenW = Screen.width;
            screenH = Screen.height;
            go = (GameObject)Object.Instantiate(original, original.transform.parent, false);
            go.name = called;
            var script = go.GetComponent<DialogueStuffsC>();
            text = go.GetComponent<UILabel>();
            name = script._nameHolder.GetComponent<UILabel>();
            voice = go.GetComponent<AudioSource>();
            letters = script.talkSound;
            opening = director.bubbleGrowAudio;
            float pause = Traverse.Create(original.GetComponent<DialogueStuffsC>()).Field("letterPauseOriginal").GetValue<float>(); // letterPause vira 0 com o clique apertado
            LetterPause = pause > 0f ? pause : 0.015f;

            var mouse = script.spriteHolder;
            if (mouse != null && mouse.transform.IsChildOf(go.transform)) Object.DestroyImmediate(mouse); // o ícone do mouse
            Object.DestroyImmediate(script);
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
            {
                if (!t.CompareTag("Untagged")) t.tag = "Untagged"; // o jogo acha coisas pela tag
                t.gameObject.SetActive(true); // com a conversa fechada, o jogo desliga a parte branca
            }

            // As peças se ajustam sozinhas à tela, presas na original. Uma vez já basta: depois ficam soltas para o mod mover.
            go.transform.localScale = Vector3.one;
            foreach (var label in new[] { text, name })
            {
                label.ResetAndUpdateAnchors();
                label.SetAnchor((Transform)null);
                label.overflowMethod = UILabel.Overflow.ShrinkContent; // mensagem comprida: a letra diminui até caber, nada é cortado
                label.supportEncoding = false; // "[b]" escrito por um jogador é texto, e não negrito
                label.text = "";
            }
            home = go.transform.localPosition;
            name.pivot = UIWidget.Pivot.TopLeft;
            name.width = Mathf.Max(name.width, text.width - 40); // apelido comprido: o espaço do jogo é para nomes curtos

            hint = ((GameObject)Object.Instantiate(name.gameObject, name.transform.parent, false)).GetComponent<UILabel>();
            hint.name = "Hint";
            hint.pivot = UIWidget.Pivot.BottomRight;
            hint.fontStyle = FontStyle.Normal;
            hint.fontSize = 22;
            hint.spacingX = 0;
            hint.effectStyle = UILabel.Effect.None;
            hint.alignment = NGUIText.Alignment.Right;
            hint.transform.localPosition = new Vector3(text.width / 2f - 20f - hint.transform.parent.localPosition.x, -78f, hint.transform.localPosition.z);

            foreach (var w in go.GetComponentsInChildren<UIWidget>(true)) w.depth += 10; // na frente da caixa do personagem
            go.transform.localScale = Vector3.zero;
            go.SetActive(false);
        }

        /// <summary>A cena trocou, ou a janela mudou de tamanho: fazer outra.</summary>
        internal bool Stale { get { return go == null || screenW != Screen.width || screenH != Screen.height; } }

        internal void Destroy() { if (go != null) Object.Destroy(go); }

        internal bool Closed { get { return !wanted && at <= 0f; } }
        internal bool Ready { get { return wanted && at >= 1f; } }

        internal string Text { set { text.text = value; } }
        internal string Hint { set { hint.text = value; } }

        /// <param name="up">Em cima da caixa de um personagem que está falando.</param>
        internal void Open(string who, bool up, bool sound)
        {
            name.text = who;
            raise = up;
            if (Closed) raised = up ? 1f : 0f;
            if (!go.activeSelf) go.SetActive(true);
            if (sound && !wanted) Play(opening);
            wanted = true;
        }

        /// <summary>Um personagem começou a falar: sai da frente dele.</summary>
        internal void Raise() { raise = true; }

        internal void Close() { wanted = false; }

        /// <summary>Some na hora (pausa, saiu do mundo).</summary>
        internal void Hide()
        {
            wanted = false;
            at = 0f;
            if (go != null && go.activeSelf) go.SetActive(false);
        }

        internal void Tick(float dt)
        {
            if (Closed) return;
            at = Mathf.Clamp01(at + (wanted ? dt / OpenTime : -dt / CloseTime));
            raised = Mathf.MoveTowards(raised, raise ? 1f : 0f, dt / 0.15f);
            if (!wanted && at <= 0f) { Hide(); return; }

            bool shown = at >= 1f || !wanted; // como no jogo: as letras só aparecem com a caixa aberta
            text.enabled = name.enabled = hint.enabled = shown;
            float full = Mathf.Lerp(1f, RaisedScale, raised);
            float grow = wanted ? Bounce(at) : at * at * at * at;
            go.transform.localScale = Vector3.one * Mathf.Max(full * grow, 0.001f);
            go.transform.localPosition = new Vector3(home.x * full, Floor + (home.y - Floor) * full + RaisedBy * raised, home.z);
        }

        /// <summary>O barulhinho de uma letra.</summary>
        internal void Letter()
        {
            if (letters != null && letters.Length > 0) Play(letters[dice.Next(letters.Length)]);
        }

        private void Play(AudioClip clip)
        {
            if (clip != null && voice != null && voice.isActiveAndEnabled) voice.PlayOneShot(clip, 1f);
        }

        private static readonly System.Random dice = new System.Random(); // o sorteio do jogo é igual nos dois PCs: não mexer nele

        private static float Bounce(float v) // iTween.easeOutBounce
        {
            if (v < 1f / 2.75f) return 7.5625f * v * v;
            if (v < 2f / 2.75f) { v -= 1.5f / 2.75f; return 7.5625f * v * v + 0.75f; }
            if (v < 2.5f / 2.75f) { v -= 2.25f / 2.75f; return 7.5625f * v * v + 0.9375f; }
            v -= 2.625f / 2.75f;
            return 7.5625f * v * v + 0.984375f;
        }
    }
}

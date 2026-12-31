using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace JalopyCoop.UI
{
    /// <summary>
    /// O visual do mod: o caderno, as letras e as tintas da ficha de peças do Jalopy. Tudo é medido em "unidades" (uma tela
    /// de 900 de altura) e o Theme converte para pixels, para o menu ter o mesmo tamanho em qualquer resolução.
    /// Só pode ser usado dentro de OnGUI.
    /// </summary>
    internal static class Theme
    {
        // As cores da ficha do jogo (DragRigidbodyC e UI Root/Container)
        internal static readonly Color Gray = Ink(49, 49, 49);
        internal static readonly Color Navy = Ink(0, 10, 81);
        internal static readonly Color Green = Ink(79, 114, 61);
        internal static readonly Color Red = Ink(124, 54, 54);
        internal static readonly Color Brown = Ink(118, 92, 62);
        internal static readonly Color Paper = Ink(247, 241, 198);
        internal static readonly Color Line = Ink(214, 205, 165);
        private static readonly Color Shadow = Ink(198, 164, 150);

        private const float ArtSize = 520f, ArtTop = 60f, ArtBottom = 22f; // a imagem do caderno: espiral, folha, borda de baixo

        private static Color Ink(int r, int g, int b) { return new Color(r / 255f, g / 255f, b / 255f, 1f); }

        /// <summary>Pixels por unidade.</summary>
        internal static float S { get; private set; }

        /// <summary>Encolhe (ou volta ao tamanho) o que for desenhado a partir daqui: folha mais alta que a tela.</summary>
        internal static void Zoom(float times) { S *= times; }

        /// <summary>Muda quando as medidas guardadas deixam de valer (outra letra, outro idioma, outro tamanho de tela).</summary>
        internal static int Look { get; private set; }

        private static readonly GUIContent content = new GUIContent();
        private static readonly Dictionary<int, GUIStyle> styles = new Dictionary<int, GUIStyle>();
        private static readonly Dictionary<string, List<string>> wraps = new Dictionary<string, List<string>>();
        private static GUIStyle rounded;
        private static Texture2D roundedTex;
        private static string code;
        private static Font thin;      // CHAMPAGNE & LIMOUSINES: a letra do caderno fora do inglês
        private static Font asian;     // MSJH: a do menu do jogo em chinês e japonês
        private static int fontsLevel = -1;
        private static float fontsRetry;
        private static GameArt.TypeFont typed; // a letra do caderno em inglês (null nos outros idiomas)
        private static Material typedMaterial;

        /// <summary>No começo de cada OnGUI: tamanho da tela e idioma de agora.</summary>
        internal static void Begin()
        {
            float s = Mathf.Max(0.5f, Mathf.Min(Screen.height / 900f, Screen.width / 1200f));
            string now = Lang.Code;
            if (s == S && now == code && Application.loadedLevel == fontsLevel && (thin != null || Time.realtimeSinceStartup < fontsRetry)) return;
            fontsRetry = Time.realtimeSinceStartup + 2f;
            if (s != S && roundedTex != null) { Object.Destroy(roundedTex); roundedTex = null; }
            FindFonts(now);
            S = s;
            code = now;
            Look++;
            styles.Clear();
            wraps.Clear();
            typed = null;
            if (code == Lang.English && thin != null)
            {
                typed = GameArt.Typewriter;
                if (typed != null && typedMaterial == null)
                {
                    typedMaterial = new Material(thin.material) { hideFlags = HideFlags.HideAndDontSave, mainTexture = typed.Sheet };
                    if (typedMaterial.HasProperty("_Color")) typedMaterial.color = Color.white;
                }
            }
        }

        /// <summary>As letras já vêm carregadas pelo jogo. Procura uma vez por cena ou troca de idioma, só enquanto faltar (a cada 2 s se nem a principal apareceu).</summary>
        private static void FindFonts(string lang)
        {
            fontsLevel = Application.loadedLevel;
            bool needAsian = (lang == "ZH" || lang == "JA") && asian == null;
            if (thin != null && !needAsian) return;
            foreach (var f in Resources.FindObjectsOfTypeAll<Font>())
            {
                if (f.name == "CHAMPAGNE & LIMOUSINES") thin = f;
                else if (f.name == "MSJH" && needAsian) asian = f;
            }
        }

        // ================= texto =================

        private static float Scaled(float size) { return typed != null ? size * 0.84f : size; } // a de máquina é mais larga

        private static GUIStyle Style(float size, bool bold)
        {
            int px = Mathf.Max(8, Mathf.RoundToInt(size * S));
            int key = px * 2 + (bold ? 1 : 0);
            GUIStyle st;
            if (styles.TryGetValue(key, out st)) return st;
            st = new GUIStyle { fontSize = px, fontStyle = bold ? FontStyle.Bold : FontStyle.Normal, alignment = TextAnchor.MiddleLeft };
            st.richText = false; // um apelido com <...> aparece como foi escrito
            st.wordWrap = false;
            st.normal.textColor = Color.white;
            // Coreano (e chinês/japonês fora do menu): a letra padrão, que já mostra tudo
            st.font = code == "KO" ? null : code == "ZH" || code == "JA" ? asian : thin;
            if (st.font == null) st.font = GUI.skin.font;
            styles[key] = st;
            return st;
        }

        private static readonly Dictionary<char, string> split = new Dictionary<char, string>(); // "ã" -> "a" + til

        /// <summary>
        /// A letra de máquina não tem acentos: "ã" vira "a" com o "~" da própria letra em cima. mark = 0 quando não tem.
        /// false = nem assim (cirílico, "ł"...): essa sai na outra letra do caderno.
        /// </summary>
        private static bool Typed(char c, out GameArt.TypeFont.Glyph g, out char mark)
        {
            mark = '\0';
            if (typed.Glyphs.TryGetValue(c, out g)) return true;
            if (c < 0xC0 || c > 0x17F) return false;
            string parts;
            if (!split.TryGetValue(c, out parts))
            {
                try { parts = c.ToString().Normalize(NormalizationForm.FormD); } catch { parts = ""; }
                split[c] = parts;
            }
            if (parts.Length != 2) return false;
            int i = "\u0303\u0302\u0301\u0300\u0308\u0327".IndexOf(parts[1]);
            if (i < 0) return false;
            mark = "~^'`\","[i];
            return typed.Glyphs.TryGetValue(parts[0], out g) && typed.Glyphs.ContainsKey(mark);
        }

        /// <summary>Largura em unidades.</summary>
        internal static float Width(string text, float size, bool bold)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            size = Scaled(size);
            if (typed == null) return StyleWidth(text, size, bold);
            float w = 0f, k = size / typed.Size;
            foreach (char c in text)
            {
                GameArt.TypeFont.Glyph g;
                char mark;
                w += Typed(c, out g, out mark) ? g.Advance * k : StyleWidth(c.ToString(), size, bold);
            }
            return w;
        }

        /// <summary>A letra fina não tem ș e ț (romeno com vírgula), mas tem as antigas, com cedilha: quase iguais.</summary>
        private static string Shown(string text)
        {
            return code != "RO" ? text : text.Replace('\u0219', '\u015F').Replace('\u021B', '\u0163').Replace('\u0218', '\u015E').Replace('\u021A', '\u0162');
        }

        private static float StyleWidth(string text, float size, bool bold)
        {
            content.text = Shown(text);
            return Style(size, bold).CalcSize(content).x / S;
        }

        /// <summary>Uma linha de texto; y é o meio da linha. Tudo em unidades.</summary>
        internal static void Text(float x, float y, string text, float size, Color color, bool bold)
        {
            if (Event.current.type != EventType.Repaint || string.IsNullOrEmpty(text)) return;
            size = Scaled(size);
            if (typed == null) { StyleText(x, y, text, size, color, bold); return; }

            float k = size * S / typed.Size, px = Mathf.Round(x * S), top = Mathf.Round(y * S - typed.Size * k / 2f);
            int passes = bold ? 2 : 1; // negrito: a mesma letra outra vez, um pouco para o lado
            typedMaterial.SetPass(0);
            GL.PushMatrix();
            GL.LoadPixelMatrix(0f, Screen.width, Screen.height, 0f);
            GL.Begin(GL.QUADS);
            GL.Color(color);
            for (int pass = 0; pass < passes; pass++)
            {
                float x1 = px + pass * Mathf.Max(1f, Mathf.Round(0.9f * S));
                foreach (char c in text)
                {
                    GameArt.TypeFont.Glyph g;
                    char mark;
                    if (!Typed(c, out g, out mark)) { x1 += StyleWidth(c.ToString(), size, bold) * S; continue; }
                    Glyph(g, x1, top, k);
                    if (mark != '\0')
                    {
                        var m = typed.Glyphs[mark];
                        float mx = x1 + (g.OffsetX + (g.Width - m.Width) / 2f - m.OffsetX) * k; // no meio da letra
                        float my = mark == ',' ? g.OffsetY + g.Height - 3f : g.OffsetY - m.Height - 3f;
                        Glyph(m, mx, top + (my - m.OffsetY) * k, k);
                    }
                    x1 += g.Advance * k;
                }
            }
            GL.End();
            GL.PopMatrix();

            float x2 = x;
            foreach (char c in text)
            {
                GameArt.TypeFont.Glyph g;
                char mark;
                if (Typed(c, out g, out mark)) { x2 += g.Advance * k / S; continue; }
                StyleText(x2, y, c.ToString(), size, color, bold);
                x2 += StyleWidth(c.ToString(), size, bold);
            }
        }

        private static void Glyph(GameArt.TypeFont.Glyph g, float x, float top, float k)
        {
            if (g.Width <= 0 || g.Height <= 0) return;
            float w = typed.Sheet.width, h = typed.Sheet.height;
            const float In = 0.5f; // meio ponto para dentro: na borda exata, a letra pegava um risquinho da vizinha na folha
            float l = x + (g.OffsetX + In) * k, t = top + (g.OffsetY + In) * k, r = l + (g.Width - 2f * In) * k, b = t + (g.Height - 2f * In) * k;
            float u0 = (g.X + In) / w, u1 = (g.X + g.Width - In) / w, v0 = 1f - (g.Y + In) / h, v1 = 1f - (g.Y + g.Height - In) / h;
            GL.TexCoord2(u0, v0); GL.Vertex3(l, t, 0f);
            GL.TexCoord2(u1, v0); GL.Vertex3(r, t, 0f);
            GL.TexCoord2(u1, v1); GL.Vertex3(r, b, 0f);
            GL.TexCoord2(u0, v1); GL.Vertex3(l, b, 0f);
        }

        private static void StyleText(float x, float y, string text, float size, Color color, bool bold)
        {
            content.text = Shown(text);
            var st = Style(size, bold);
            var sz = st.CalcSize(content);
            var before = GUI.contentColor;
            GUI.contentColor = color;
            st.Draw(new Rect(Mathf.Round(x * S), Mathf.Round(y * S - sz.y / 2f), sz.x + 2f, sz.y), content, false, false, false, false);
            GUI.contentColor = before;
        }

        /// <summary>O maior tamanho (até 60% do pedido) em que o texto cabe em uma linha.</summary>
        internal static float Fit(string text, float size, bool bold, float width)
        {
            float w = Width(text, size, bold);
            return w <= width ? size : Mathf.Max(size * 0.6f, size * width / w * 0.98f);
        }

        /// <summary>Uma linha só, com "..." se nem no menor tamanho couber.</summary>
        internal static void Line1(float x, float y, string text, float size, Color color, bool bold, float width)
        {
            size = Fit(text, size, bold, width);
            if (Width(text, size, bold) > width)
            {
                while (text.Length > 1 && Width(text + "...", size, bold) > width) text = text.Substring(0, text.Length - 1);
                text += "...";
            }
            Text(x, y, text, size, color, bold);
        }

        /// <summary>Quebra o texto em linhas que cabem na largura (por palavra; sem espaços, por letra).</summary>
        internal static List<string> Wrap(string text, float size, bool bold, float width)
        {
            string key = size + "|" + width + "|" + bold + "|" + text;
            List<string> lines;
            if (wraps.TryGetValue(key, out lines)) return lines;
            if (wraps.Count > 100) wraps.Clear(); // o status muda (ping, segundos)
            lines = new List<string>();
            foreach (var part in text.Split('\n'))
            {
                var line = new StringBuilder();
                foreach (var word in part.Split(' '))
                {
                    string more = line.Length == 0 ? word : " " + word;
                    if (Width(line + more, size, bold) <= width) { line.Append(more); continue; }
                    if (line.Length > 0 && Width(word, size, bold) <= width) { lines.Add(line.ToString()); line.Length = 0; line.Append(word); continue; }
                    foreach (char c in more) // palavra maior que a linha: chinês, japonês, endereços
                    {
                        if (line.Length > 0 && ")]}.,:;!?。、，．！？：；）」』”»".IndexOf(c) < 0 && Width(line.ToString() + c, size, bold) > width)
                        {
                            lines.Add(line.ToString());
                            line.Length = 0;
                            if (c == ' ') continue;
                        }
                        line.Append(c);
                    }
                }
                lines.Add(line.ToString());
            }
            wraps[key] = lines;
            return lines;
        }

        // ================= desenho =================

        private static Rect Px(float x, float y, float w, float h)
        {
            float l = Mathf.Round(x * S), t = Mathf.Round(y * S);
            return new Rect(l, t, Mathf.Round((x + w) * S) - l, Mathf.Round((y + h) * S) - t);
        }

        internal static Rect Pixels(float x, float y, float w, float h) { return Px(x, y, w, h); }

        internal static void Fill(float x, float y, float w, float h, Color color)
        {
            if (Event.current.type != EventType.Repaint) return;
            var r = Px(x, y, w, h);
            if (r.height < 1f) r.height = 1f;
            var before = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = before;
        }

        /// <summary>Retângulo de cantos redondos.</summary>
        internal static void Box(float x, float y, float w, float h, Color color)
        {
            if (Event.current.type != EventType.Repaint) return;
            if (roundedTex == null)
            {
                int r = Mathf.Max(2, Mathf.RoundToInt(5f * S)), n = r * 2 + 2;
                roundedTex = new Texture2D(n, n, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp };
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                    {
                        float dx = Mathf.Max(0f, Mathf.Max(r - (i + 0.5f), i + 0.5f - (n - r))), dy = Mathf.Max(0f, Mathf.Max(r - (j + 0.5f), j + 0.5f - (n - r)));
                        roundedTex.SetPixel(i, j, new Color(1f, 1f, 1f, Mathf.Clamp01(r + 0.5f - Mathf.Sqrt(dx * dx + dy * dy))));
                    }
                roundedTex.Apply();
                rounded = new GUIStyle { border = new RectOffset(r, r, r, r) };
                rounded.normal.background = roundedTex;
            }
            var before = GUI.color;
            GUI.color = color;
            rounded.Draw(Px(x, y, w, h), GUIContent.none, false, false, false, false);
            GUI.color = before;
        }

        /// <summary>A folha do caderno. A espiral e a borda não esticam; só a parte lisa da folha.</summary>
        internal static void Sheet(float x, float y, float w, float h)
        {
            if (Event.current.type != EventType.Repaint) return;
            float k = w / ArtSize, top = ArtTop * k, bottom = ArtBottom * k;
            var art = GameArt.Notebook;
            if (art == null)
            {
                Box(x + 6f * k, y + 18f * k, w - 8f * k, h - 18f * k, Shadow);
                Box(x + 2f * k, y + 12f * k, w - 10f * k, h - 18f * k, Paper);
                Fill(x + 18f * k, y + 66f * k, 2f, h - 80f * k, Shadow);
                for (int i = 0; i < 11; i++) { float rx = x + (20f + i * 45f) * k; Box(rx, y, 7f * k, 48f * k, Gray); Box(rx + 13f * k, y, 7f * k, 48f * k, Gray); }
                return;
            }
            Slice(art, Px(x, y, w, top), 0f, ArtTop);
            Slice(art, Px(x, y + top, w, h - top - bottom), ArtTop, ArtSize - ArtBottom);
            Slice(art, Px(x, y + h - bottom, w, bottom), ArtSize - ArtBottom, ArtSize);
        }

        private static void Slice(Texture2D art, Rect to, float fromY, float toY)
        {
            GUI.DrawTextureWithTexCoords(to, art, new Rect(0f, 1f - toY / ArtSize, 1f, (toY - fromY) / ArtSize), true);
        }

        /// <summary>Altura (em unidades) da parte da espiral, para um caderno desta largura.</summary>
        internal static float SpiralHeight(float w) { return ArtTop * w / ArtSize; }

        /// <summary>
        /// Um aviso no meio da tela, em uma folha do caderno: a primeira linha do texto em destaque, o resto menor.
        /// middle = altura na tela (0 = em cima, 1 = embaixo).
        /// </summary>
        internal static void Notice(string text, float middle)
        {
            if (Event.current.type != EventType.Repaint) return;
            Begin();
            const float MaxWidth = 560f;
            int cut = text.IndexOf('\n');
            var big = Wrap(cut < 0 ? text : text.Substring(0, cut), 29f, true, MaxWidth);
            var small = cut < 0 ? null : Wrap(text.Substring(cut + 1), 24f, false, MaxWidth);
            float w = 0f;
            foreach (var l in big) w = Mathf.Max(w, Width(l, 29f, true));
            if (small != null) foreach (var l in small) w = Mathf.Max(w, Width(l, 24f, false));
            w = Mathf.Max(470f, w + 100f);
            float top = SpiralHeight(w) + 14f;
            float h = top + big.Count * 38f + (small != null ? small.Count * 32f + 6f : 0f) + 34f;
            // Com o F7 aberto, o aviso vai para o outro lado da tela
            float across = !CoopMenu.Showing ? 0.5f : CoopMenu.OnTheRight ? 0.27f : 0.73f;
            float x = Mathf.Clamp(Screen.width / S * across - w / 2f, 0f, Mathf.Max(0f, Screen.width / S - w)), y = Mathf.Clamp(Screen.height / S * middle - h / 2f, 0f, Mathf.Max(0f, Screen.height / S - h));
            Sheet(x, y, w, h);
            float center = x + w / 2f + 6f, at = y + top + 19f; // a margem fica à esquerda
            foreach (var l in big) { Text(center - Width(l, 29f, true) / 2f, at, l, 29f, Navy, true); at += 38f; }
            at += 3f;
            if (small != null) foreach (var l in small) { Text(center - Width(l, 24f, false) / 2f, at, l, 24f, Brown, false); at += 32f; }
        }

        // ================= controles =================

        /// <summary>Botão: cheio (o principal da folha) ou só o contorno.</summary>
        internal static bool Button(float x, float y, float w, float h, string text, float size, bool solid, bool enabled)
        {
            var r = Px(x, y, w, h);
            bool hover = enabled && GUI.enabled && r.Contains(Event.current.mousePosition);
            var main = enabled ? Red : Line;
            if (hover) main = Color.Lerp(main, Navy, 0.35f);
            Box(x, y, w, h, main);
            if (!solid) { float b = Mathf.Max(1f, Mathf.Round(1.5f * S)) / S; Box(x + b, y + b, w - 2f * b, h - 2f * b, Paper); }
            size = Fit(text, size, solid, w - 16f);
            Text(x + (w - Width(text, size, solid)) / 2f, y + h / 2f, text, size, solid ? Paper : main, solid);
            bool was = GUI.enabled;
            GUI.enabled = was && enabled;
            bool clicked = GUI.Button(r, GUIContent.none, GUIStyle.none);
            GUI.enabled = was;
            return clicked;
        }

        /// <summary>Linha de escrever do caderno.</summary>
        internal static string Field(string id, float x, float y, float w, string value, int max)
        {
            const float Size = 27f;
            var r = Px(x + 6f, y - 18f, w - 8f, 36f);
            Fill(x, y + 19f, w, 1.6f, Brown);
            var st = new GUIStyle(Style(Size, true)) { clipping = TextClipping.Clip };
            // Em inglês quem desenha as letras e o risquinho é o Text (essa letra não é uma fonte da Unity); o campo só edita
            st.normal.textColor = typed != null ? Color.clear : Navy;
            var settings = GUI.skin.settings;
            Color cursor = settings.cursorColor, selection = settings.selectionColor;
            settings.cursorColor = typed != null ? Color.clear : Navy;
            settings.selectionColor = new Color(0f, 0.04f, 0.32f, typed != null ? 0f : 0.2f);
            GUI.SetNextControlName(id);
            value = GUI.TextField(r, value ?? "", max, st);
            settings.cursorColor = cursor;
            settings.selectionColor = selection;
            if (typed != null && Event.current.type == EventType.Repaint) TypedField(id, x + 6f, y, w - 8f, value, Size);
            return value;
        }

        private static void TypedField(string id, float x, float y, float w, string value, float size)
        {
            bool focused = GUI.GetNameOfFocusedControl() == id;
            int caret = value.Length, anchor = value.Length;
            if (focused)
            {
                var ed = (TextEditor)GUIUtility.GetStateObject(typeof(TextEditor), GUIUtility.keyboardControl);
                caret = Mathf.Clamp(ed.cursorIndex, 0, value.Length);
                anchor = Mathf.Clamp(ed.selectIndex, 0, value.Length);
            }
            int first = 0; // nome comprido: mostra o pedaço onde está o risquinho
            while (first < caret && Width(value.Substring(first, caret - first), size, true) > w - 6f) first++;
            int last = value.Length;
            while (last > caret && Width(value.Substring(first, last - first), size, true) > w) last--;
            if (focused && caret != anchor)
            {
                int a = Mathf.Clamp(Mathf.Min(caret, anchor), first, last), b = Mathf.Clamp(Mathf.Max(caret, anchor), first, last);
                float ax = Width(value.Substring(first, a - first), size, true), bx = Width(value.Substring(first, b - first), size, true);
                Fill(x + ax, y - 14f, bx - ax, 28f, new Color(0f, 0.04f, 0.32f, 0.2f));
            }
            Text(x, y, value.Substring(first, last - first), size, Navy, true);
            if (focused && Time.realtimeSinceStartup % 1f < 0.6f)
                Fill(x + Width(value.Substring(first, caret - first), size, true) + 1f, y - 14f, 1.6f, 28f, Navy);
        }
    }
}

using System.Globalization;
using System.Text;

namespace JalopyCoop.Net
{
    /// <summary>
    /// O texto do chat vem do outro PC: antes de mostrar passa pela mesma limpeza dos dois lados. Nunca vai para o log nem para
    /// o save.
    /// </summary>
    internal static class ChatText
    {
        internal const int Max = 120;
        /// <summary>Uma mensagem maior que isto (bytes) não é do mod: nem lê.</summary>
        internal const int MaxBytes = Max * 4 + 8;

        /// <summary>Uma linha só, sem letras invisíveis, sem emoji (a letra do jogo não tem) e com no máximo 120 letras.</summary>
        internal static string Clean(string text)
        {
            var sb = new StringBuilder();
            bool space = false;
            int marks = 0;
            foreach (char c in text ?? "")
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = true; continue; }
                if (!Allowed(c)) continue;
                // Acento solto em cima de outro acento: 2 bastam em qualquer idioma (dezenas deles cobrem a tela)
                marks = CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark ? marks + 1 : 0;
                if (marks > 2) continue;
                if (space && sb.Length > 0 && sb.Length < Max) sb.Append(' ');
                space = false;
                if (sb.Length >= Max) break;
                sb.Append(c);
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Pode ser digitado? (o espaço também)</summary>
        internal static bool Allowed(char c)
        {
            if (char.IsControl(c) || char.IsSurrogate(c)) return false;
            var kind = CharUnicodeInfo.GetUnicodeCategory(c);
            return kind != UnicodeCategory.Format && kind != UnicodeCategory.PrivateUse && kind != UnicodeCategory.OtherNotAssigned
                && kind != UnicodeCategory.LineSeparator && kind != UnicodeCategory.ParagraphSeparator;
        }
    }

    /// <summary>Quantas mensagens cabem: algumas seguidas, depois uma a cada tanto.</summary>
    internal sealed class ChatLimit
    {
        private readonly float burst, perSecond;
        private float left, last;

        internal ChatLimit(float burst, float perSecond) { this.burst = left = burst; this.perSecond = perSecond; }

        internal bool Take(float now)
        {
            left += (now - last) * perSecond;
            if (left > burst) left = burst;
            last = now;
            if (left < 1f) return false;
            left -= 1f;
            return true;
        }
    }
}

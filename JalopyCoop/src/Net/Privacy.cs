using System.Text;
using System.Text.RegularExpressions;

namespace JalopyCoop.Net
{
    /// <summary>
    /// O LogOutput.log é anexado em lugar público quando alguém relata um bug: não pode levar o IP nem o nome de usuário
    /// do Windows. Também limpa os nomes que chegam pela rede antes de mostrar na tela.
    /// </summary>
    internal static class Privacy
    {
        private static readonly Regex Ipv4 = new Regex(@"\b(\d{1,3})\.\d{1,3}\.\d{1,3}\.\d{1,3}\b");
        private static readonly Regex UserFolder = new Regex(@"([\\/]Users[\\/])[^\\/\r\n]+", RegexOptions.IgnoreCase);

        /// <summary>
        /// Texto para o log. Do IP fica só o primeiro número (26 = Radmin, 192 = rede de casa), que ajuda a achar problemas.
        /// </summary>
        /// <param name="typed">O endereço digitado, se for um nome (ex.: casa.ddns.net) em vez de um IP.</param>
        internal static string Hide(string text, string typed = null)
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = Ipv4.Replace(text, "$1.x.x.x");
            text = UserFolder.Replace(text, "$1...");
            if (typed != null && typed.Length > 3 && typed != "localhost") text = text.Replace(typed, "(endereço)");
            return text;
        }

        /// <summary>Nome vindo de fora: sem quebra de linha nem &lt; &gt; (a tela trata como formatação) e com tamanho máximo.</summary>
        internal static string CleanName(string text, int max, string fallback)
        {
            var sb = new StringBuilder();
            foreach (char c in text ?? "")
            {
                if (char.IsControl(c) || c == '<' || c == '>') continue;
                if (sb.Length == max) break;
                sb.Append(c);
            }
            string clean = sb.ToString().Trim();
            return clean.Length > 0 ? clean : fallback;
        }
    }
}

using System;
using System.Collections.Generic;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Fala do guarda da fronteira, que o host manda ao tio. Cada um pode jogar em um idioma: em vez do texto pronto vão as
    /// frases pelo nome delas no jogo ("ba_gen_journ_13") e o que o jogo põe no meio (quantidade, valor da multa).
    /// O BorderLogicC só monta de três jeitos: "frase", "frase N frase" e "frase [b]N[/b]".
    /// </summary>
    internal static class GuardSpeech
    {
        internal struct Part
        {
            public bool isKey;   // true = nome da frase; false = texto igual nos dois
            public string text;
        }

        /// <summary>Separa a fala. phrases = nome → texto no idioma daqui. Não reconheceu: lista vazia (vale o texto pronto).</summary>
        internal static List<Part> Split(string said, IEnumerable<KeyValuePair<string, string>> phrases)
        {
            var parts = new List<Part>();
            string first = null, firstText = "";
            foreach (var p in phrases)
            {
                if (string.IsNullOrEmpty(p.Value) || p.Value.Length <= firstText.Length || !said.StartsWith(p.Value, StringComparison.Ordinal)) continue;
                if (p.Value.Length < said.Length && said[p.Value.Length] != ' ') continue; // só o começo de outra palavra
                first = p.Key; firstText = p.Value;
            }
            if (first == null) return parts;
            string rest = said.Substring(firstText.Length);
            string last = null, lastText = "";
            foreach (var p in phrases)
            {
                if (string.IsNullOrEmpty(p.Value) || p.Value.Length <= lastText.Length || !rest.EndsWith(" " + p.Value, StringComparison.Ordinal)) continue;
                last = p.Key; lastText = p.Value;
            }
            string middle = rest.Substring(0, rest.Length - lastText.Length);
            if (middle.Length > 0 && !HasDigit(middle)) return parts; // sobrou texto que não é número: não é o que eu esperava
            parts.Add(new Part { isKey = true, text = first });
            if (middle.Length > 0) parts.Add(new Part { text = middle });
            if (last != null) parts.Add(new Part { isKey = true, text = last });
            return parts;
        }

        /// <summary>Monta a fala no idioma daqui (get: nome → texto, ou null se não existe). null = use o texto do host.</summary>
        internal static string Join(List<Part> parts, Func<string, string> get)
        {
            if (parts.Count == 0) return null;
            var s = "";
            foreach (var p in parts)
            {
                var t = p.isKey ? get(p.text) : p.text;
                if (string.IsNullOrEmpty(t)) return null;
                s += t;
            }
            return s;
        }

        private static bool HasDigit(string s)
        {
            foreach (var c in s) if (char.IsDigit(c)) return true;
            return false;
        }
    }
}

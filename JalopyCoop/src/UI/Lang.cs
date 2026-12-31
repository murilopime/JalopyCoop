using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace JalopyCoop.UI
{
    /// <summary>
    /// Textos do mod na tela, no idioma escolhido no Jalopy. Um arquivo por idioma em src/Lang (vai dentro da DLL); o que
    /// faltar em um idioma sai em inglês. O log continua em português, para quem mexe no mod.
    /// </summary>
    internal static class Lang
    {
        internal const string English = "EN";
        internal const string ForLog = "PT_BR";

        /// <summary>Testes: mostra este idioma sem trocar o do jogo.</summary>
        internal static string Forced;

        private static readonly Dictionary<string, Dictionary<string, string>> tables = new Dictionary<string, Dictionary<string, string>>();
        private static string code = English;
        private static float nextCheck = -1f;

        /// <summary>
        /// Idioma de agora ("EN", "PT_BR"...). Lê a preferência que o jogo grava ao escolher o idioma, em vez de perguntar à
        /// classe Language: a primeira chamada a ela carrega os textos do jogo e avisa a cena toda, e o mod abre antes do jogo.
        /// O jogador escolhe na tela inicial, com o mod já ligado: por isso confere de novo a cada meio segundo.
        /// </summary>
        internal static string Code
        {
            get
            {
                if (Forced != null) return Forced;
                float now = Time.realtimeSinceStartup;
                if (now >= nextCheck)
                {
                    nextCheck = now + 0.5f;
                    var chosen = PlayerPrefs.GetString("M2H_lastLanguage", English);
                    code = Table(chosen).Count > 0 ? chosen : English;
                }
                return code;
            }
        }

        /// <summary>O texto no idioma de agora.</summary>
        internal static string T(string key, params object[] args) { return In(Code, key, args); }

        internal static string In(string code, string key, params object[] args)
        {
            string text;
            if (!Table(code).TryGetValue(key, out text) && !Table(English).TryGetValue(key, out text)) return key;
            if (args == null || args.Length == 0) return text;
            var shown = new object[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                var inner = args[i] as Phrase;
                shown[i] = inner != null ? inner.In(code) : args[i];
            }
            try { return string.Format(text, shown); }
            catch (FormatException) { return text; } // tradução com um {n} errado: melhor o texto cru do que um erro na tela
        }

        /// <summary>Todos os textos de um idioma (vazio = o mod não tem esse idioma).</summary>
        internal static Dictionary<string, string> Table(string code)
        {
            Dictionary<string, string> t;
            if (tables.TryGetValue(code, out t)) return t;
            t = new Dictionary<string, string>();
            using (var s = typeof(Lang).Assembly.GetManifestResourceStream("lang." + code + ".txt"))
            {
                if (s != null)
                {
                    string line;
                    var r = new StreamReader(s, Encoding.UTF8);
                    while ((line = r.ReadLine()) != null)
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0 || line[0] == '#') continue;
                        t[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim().Replace("\\n", "\n");
                    }
                }
            }
            tables[code] = t;
            return t;
        }
    }

    /// <summary>
    /// Um texto do mod guardado pelo nome, e não já traduzido: se o jogador troca o idioma, o que está na tela troca junto.
    /// </summary>
    internal sealed class Phrase
    {
        private readonly string key;
        private readonly object[] args;

        private Phrase(string key, object[] args) { this.key = key; this.args = args; }

        /// <param name="args">O que entra no lugar de {0}, {1}... (pode ser outra Phrase).</param>
        internal static Phrase Of(string key, params object[] args) { return new Phrase(key, args); }

        internal string In(string code) { return Lang.In(code, key, args); }

        internal bool Is(string other) { return key == other; }

        /// <summary>No idioma de agora, para a tela.</summary>
        public override string ToString() { return In(Lang.Code); }

        /// <summary>Em português, para o log.</summary>
        internal string Log { get { return In(Lang.ForLog); } }
    }
}

using System;
using System.Globalization;
using HarmonyLib;
using JalopyCoop.Net;
using UnityEngine.SceneManagement;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Seed do mundo, como no jogo original: nova a cada vez que se abre o save, a cada dia e ao voltar para casa.
    /// Nada fica gravado. Quem decide o sorteio: o host (ou quem joga sozinho); o tio recebe com o save e com o "dormir".
    ///
    /// Sorteada no MENU, antes de o mundo carregar: os objetos da cena usam a seed desde que nascem, e no tio ela
    /// tem que ser a mesma nessa hora.
    /// </summary>
    internal static class DaySeed
    {
        private const string Arg = "-coop-seed=";
        private static bool hasFixed;
        private static uint fixedSeed;

        internal static void Init()
        {
            // só para testes: repetir um mundo (a seed usada fica no log). 0 = o sorteio das versões antigas
            foreach (var a in Environment.GetCommandLineArgs())
                if (a.StartsWith(Arg)) hasFixed = uint.TryParse(a.Substring(Arg.Length), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out fixedSeed);
            Apply(Fresh(), "jogo aberto");
            SceneManager.sceneLoaded += (s, m) =>
            {
                var n = CoopNet.Instance;
                if (s.buildIndex != 0 || (n != null && n.Mode == CoopMode.Client)) return; // 0 = menu principal
                Apply(Fresh(), "menu");
            };
        }

        /// <summary>Um número novo, sem gastar o sorteio do jogo.</summary>
        internal static uint Fresh()
        {
            return hasFixed ? fixedSeed : SeededRandom.Hash(Guid.NewGuid().ToString());
        }

        /// <summary>Sempre zera as contagens: os dois jogos partem do mesmo ponto.</summary>
        internal static void Apply(uint salt, string why)
        {
            SeededRandom.SetSalt(salt);
            Plugin.Log.LogInfo("Seed: " + salt.ToString("X8") + " (" + why + ").");
        }
    }

    /// <summary>Voltar para casa recarrega a cena: seed nova, antes de o ReturnHomeSync mandar o save (e ela) ao tio.</summary>
    [HarmonyPatch(typeof(MainMenuC), "SaveData")]
    internal static class DaySeedReturnPatch
    {
        [HarmonyPriority(Priority.First)]
        private static void Postfix(int state, bool __runOriginal)
        {
            if (__runOriginal && state == 3) DaySeed.Apply(DaySeed.Fresh(), "voltar para casa");
        }
    }
}

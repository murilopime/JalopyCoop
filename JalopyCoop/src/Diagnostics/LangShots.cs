using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using JalopyCoop.UI;
using UnityEngine;

namespace JalopyCoop.Diagnostics
{
    /// <summary>
    /// Conferência dos idiomas (-coop-langshots): um print da janela F7 e de todos os textos do mod em cada idioma, em
    /// autotest/idiomas, e o jogo fecha. Fica parado na tela inicial: o save só é aberto no menu, então não é lido nem
    /// gravado. Não troca o idioma do jogo (Lang.Forced é só do mod).
    /// </summary>
    public class LangShots : MonoBehaviour
    {
        private string all;

        private IEnumerator Start()
        {
            var dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(BepInEx.Paths.ExecutablePath), Path.Combine("..", Path.Combine("autotest", "idiomas"))));
            Directory.CreateDirectory(dir);
            yield return new WaitForSecondsRealtime(6f); // a tela inicial termina de aparecer
            CoopMenu.ForceOpen = true;
            var codes = typeof(Lang).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("lang.") && n.EndsWith(".txt"))
                .Select(n => n.Substring(5, n.Length - 9)).OrderBy(n => n).ToArray();
            foreach (var code in codes)
            {
                Lang.Forced = code;
                var sb = new StringBuilder(code + "\n");
                foreach (var kv in Lang.Table(code)) sb.Append(kv.Value.Replace("\n", " / ")).Append('\n');
                all = sb.ToString();
                yield return new WaitForSecondsRealtime(0.4f);
                yield return new WaitForEndOfFrame();
                var tex = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0);
                tex.Apply();
                File.WriteAllBytes(Path.Combine(dir, code + ".png"), tex.EncodeToPNG());
                Destroy(tex);
            }
            Plugin.Log.LogInfo("Idiomas: " + codes.Length + " prints em autotest/idiomas.");
            Application.Quit();
        }

        private void OnGUI()
        {
            if (all == null) return;
            GUI.Box(new Rect(490, 30, Screen.width - 500, Screen.height - 40), "");
            GUI.Label(new Rect(500, 34, Screen.width - 520, Screen.height - 48), all);
        }
    }
}

using System.Collections;
using System.IO;
using System.Linq;
using JalopyCoop.UI;
using UnityEngine;

namespace JalopyCoop.Diagnostics
{
    /// <summary>
    /// Conferência do visual nos 19 idiomas (-coop-langshots): dois prints por idioma em autotest/idiomas (a folha do tio com
    /// uma sala de mentira + um aviso, e a folha do host + outro aviso), e o jogo fecha. Fica parado na tela inicial: o save
    /// só é aberto no menu, então não é lido nem gravado. Não troca o idioma do jogo (Lang.Forced é só do mod).
    /// </summary>
    public class LangShots : MonoBehaviour
    {
        private string notice;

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
                for (int page = 1; page <= 2; page++)
                {
                    CoopMenu.ForcePage = page == 1 ? CoopMenu.Page.Join : CoopMenu.Page.Create;
                    notice = page == 1 ? "waitlie" : "alreadyin";
                    yield return new WaitForSecondsRealtime(0.3f);
                    yield return new WaitForEndOfFrame();
                    var tex = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
                    tex.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0);
                    tex.Apply();
                    File.WriteAllBytes(Path.Combine(dir, code + "_" + page + ".png"), tex.EncodeToPNG());
                    Destroy(tex);
                }
            }
            Plugin.Log.LogInfo("Idiomas: " + codes.Length * 2 + " prints em autotest/idiomas.");
            Application.Quit();
        }

        private void LateUpdate()
        {
            var rd = Net.RoomDiscovery.Instance; // ela esvazia a lista todo quadro com o F7 fechado
            if (notice == null || rd == null || rd.Rooms.Count > 0) return;
            rd.Rooms.Add(new Net.RoomDiscovery.Room { Id = "teste", Ip = "127.0.0.1", Port = 7777, Name = "Jalopy Co-op", Protocol = Net.CoopNet.ProtocolVersion, Seen = Time.realtimeSinceStartup });
        }

        private void OnGUI()
        {
            if (notice != null) Theme.Notice(Lang.T(notice), 0.6f);
        }
    }
}

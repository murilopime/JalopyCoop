using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace JalopyCoop.UI
{
    /// <summary>
    /// O caderno e a letra de máquina de escrever do próprio Jalopy (a ficha que aparece ao olhar para uma peça). O jogo só
    /// os carrega dentro do mundo, e o F7 também abre no menu: por isso são lidos direto do arquivo do jogo instalado
    /// (sharedassets3.assets). Nada disso vai dentro do mod. Se o arquivo for de outra versão do jogo, devolve null e o
    /// Theme desenha um caderno simples.
    /// </summary>
    internal static class GameArt
    {
        private const string FileName = "sharedassets3.assets";
        private const long TypewriterId = 321559; // o UIFont "ModernTypewriter" (conferido pelo nome antes de usar)

        private static Texture2D notebook;
        private static bool notebookTried;
        private static TypeFont typewriter;
        private static bool typewriterTried;

        /// <summary>O caderno espiral (520x520), ou null.</summary>
        internal static Texture2D Notebook
        {
            get
            {
                if (notebook == null && !notebookTried)
                {
                    notebookTried = true;
                    notebook = Load("caderno", f => f.ReadTexture("UIBackground"));
                }
                return notebook;
            }
        }

        /// <summary>A letra do caderno em inglês (só tem letras sem acento), ou null.</summary>
        internal static TypeFont Typewriter
        {
            get
            {
                if (!typewriterTried)
                {
                    typewriterTried = true;
                    typewriter = Load("letra de máquina de escrever", f => f.ReadTypeFont(TypewriterId, "ModernTypewriter"));
                }
                return typewriter;
            }
        }

        private static T Load<T>(string what, Func<AssetsFile, T> read) where T : class
        {
            try
            {
                using (var f = new AssetsFile(Path.Combine(Application.dataPath, FileName)))
                {
                    var r = read(f);
                    Plugin.Log.LogInfo("Menu: " + what + " do jogo " + (r != null ? "ok." : "não encontrado; uso o do mod."));
                    return r;
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Menu: não deu para ler do jogo: " + what + " (" + e.GetType().Name + "); uso o do mod.");
                return null;
            }
        }

        /// <summary>Uma letra em imagem do jogo: a folha de letras e onde fica cada uma.</summary>
        internal sealed class TypeFont
        {
            internal struct Glyph { public int X, Y, Width, Height, OffsetX, OffsetY, Advance; }

            internal Texture2D Sheet;
            internal int Size;
            internal readonly Dictionary<char, Glyph> Glyphs = new Dictionary<char, Glyph>();
        }

        /// <summary>
        /// Leitor mínimo dos arquivos de dados da Unity 2017.4 (formato 17), só com o que o menu precisa. Lê aos pedaços: o
        /// arquivo tem quase 600 MB.
        /// </summary>
        private sealed class AssetsFile : IDisposable
        {
            private const int EntrySize = 20;
            private const int TextureClass = 28, ScriptClass = 114, GameObjectClass = 1;

            private readonly string path;
            private readonly FileStream file;
            private readonly BinaryReader r;
            private readonly int[] classes;
            private readonly int count;
            private readonly long table;
            private readonly long dataStart;

            private struct Entry { public long Id; public long Start; public int Size; public int Class; }

            internal AssetsFile(string path)
            {
                this.path = path;
                file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 8192);
                r = new BinaryReader(file);
                try
                {
                    BigEndian(); // tamanho dos metadados
                    BigEndian(); // tamanho do arquivo
                    if (BigEndian() != 17) throw new InvalidDataException("formato");
                    dataStart = BigEndian();
                    if (r.ReadInt32() != 0) throw new InvalidDataException("ordem dos bytes");
                    while (r.ReadByte() != 0) { } // versão da Unity
                    r.ReadInt32(); // plataforma
                    if (r.ReadByte() != 0) throw new InvalidDataException("tipos"); // com a árvore de tipos a tabela é outra
                    int n = Limit(r.ReadInt32(), 5000);
                    classes = new int[n];
                    for (int i = 0; i < n; i++)
                    {
                        classes[i] = r.ReadInt32();
                        r.ReadByte();
                        r.ReadInt16();
                        file.Seek(classes[i] == ScriptClass ? 32 : 16, SeekOrigin.Current);
                    }
                    count = Limit(r.ReadInt32(), 10000000);
                    table = (file.Position + 3) & ~3L;
                }
                catch { Dispose(); throw; }
            }

            public void Dispose() { r.Close(); }

            private uint BigEndian()
            {
                var b = r.ReadBytes(4);
                return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
            }

            private static int Limit(int value, int max)
            {
                if (value < 0 || value > max) throw new InvalidDataException("tamanho");
                return value;
            }

            private Entry At(int index)
            {
                if (index < 0 || index >= count) throw new InvalidDataException("objeto");
                file.Position = table + (long)index * EntrySize;
                var e = new Entry { Id = r.ReadInt64(), Start = dataStart + r.ReadUInt32(), Size = r.ReadInt32() };
                e.Class = classes[Limit(r.ReadInt32(), classes.Length - 1)];
                return e;
            }

            /// <summary>Os objetos têm números seguidos a partir do 1; se não tiverem, é outro arquivo.</summary>
            private BinaryReader Open(long id, int cls)
            {
                var e = At((int)(id - 1));
                if (e.Id != id || e.Class != cls) throw new InvalidDataException("objeto");
                file.Position = e.Start;
                return new BinaryReader(new MemoryStream(r.ReadBytes(Limit(e.Size, 200000))));
            }

            private static string ReadString(BinaryReader from)
            {
                int n = Limit(from.ReadInt32(), 1000);
                string s = Encoding.UTF8.GetString(from.ReadBytes(n));
                from.ReadBytes((4 - n % 4) % 4);
                return s;
            }

            internal Texture2D ReadTexture(string name)
            {
                for (int i = 0; i < Math.Min(count, 2000); i++) // as texturas ficam no começo do arquivo
                {
                    var e = At(i);
                    if (e.Class != TextureClass) continue;
                    file.Position = e.Start;
                    int n = r.ReadInt32();
                    if (n != name.Length || Encoding.UTF8.GetString(r.ReadBytes(n)) != name) continue;

                    var o = Open(e.Id, TextureClass);
                    ReadString(o);
                    o.ReadInt32(); o.ReadInt32();
                    int w = Limit(o.ReadInt32(), 2048), h = Limit(o.ReadInt32(), 2048);
                    int size = Limit(o.ReadInt32(), 32 * 1024 * 1024);
                    var format = (TextureFormat)o.ReadInt32();
                    o.ReadInt32(); // cópias menores: não uso (nelas uma letra pega um pedaço da vizinha)
                    if (format != TextureFormat.RGBA32 && format != TextureFormat.DXT5) return null;
                    for (int k = 0; k < 11; k++) o.ReadInt32(); // leitura, quantidade, dimensão, filtro, repetição, luz, cor
                    if (o.ReadInt32() != 0) return null; // a imagem fica no arquivo .resS ao lado
                    uint offset = o.ReadUInt32();
                    if (o.ReadInt32() != size) return null;
                    string where = ReadString(o);
                    if (where != Path.GetFileName(where)) return null;
                    byte[] data;
                    using (var res = new BinaryReader(new FileStream(Path.Combine(Path.GetDirectoryName(path), where), FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                    {
                        res.BaseStream.Position = offset;
                        data = res.ReadBytes(size);
                    }
                    int first = format == TextureFormat.RGBA32 ? w * h * 4 : (w + 3) / 4 * ((h + 3) / 4) * 16;
                    if (data.Length != size || size < first) return null;
                    Array.Resize(ref data, first);
                    var tex = new Texture2D(w, h, format, false);
                    tex.hideFlags = HideFlags.HideAndDontSave; // continua valendo quando o jogo troca de cena
                    tex.wrapMode = TextureWrapMode.Clamp;
                    tex.LoadRawTextureData(data);
                    tex.Apply(false, true);
                    return tex;
                }
                return null;
            }

            internal TypeFont ReadTypeFont(long id, string name)
            {
                var o = Open(id, ScriptClass);
                o.ReadInt32();
                var go = Open(o.ReadInt64(), GameObjectClass);
                int parts = Limit(go.ReadInt32(), 100);
                for (int i = 0; i < parts; i++) { go.ReadInt32(); go.ReadInt64(); }
                go.ReadInt32();
                if (ReadString(go) != name) return null;

                o.ReadInt32(); o.ReadInt32(); o.ReadInt64(); // ligado, script
                ReadString(o);
                o.ReadInt32(); o.ReadInt64(); // material
                for (int i = 0; i < 4; i++) o.ReadSingle();
                var font = new TypeFont { Size = Limit(o.ReadInt32(), 200) };
                o.ReadInt32(); o.ReadInt32(); o.ReadInt32();
                ReadString(o);
                int n = Limit(o.ReadInt32(), 2000);
                for (int i = 0; i < n; i++)
                {
                    char c = (char)o.ReadInt32();
                    var g = new TypeFont.Glyph
                    {
                        X = o.ReadInt32(), Y = o.ReadInt32(), Width = o.ReadInt32(), Height = o.ReadInt32(),
                        OffsetX = o.ReadInt32(), OffsetY = o.ReadInt32(), Advance = o.ReadInt32()
                    };
                    o.ReadInt32();
                    int kern = Limit(o.ReadInt32(), 5000);
                    for (int k = 0; k < kern; k++) o.ReadInt32();
                    font.Glyphs[c] = g;
                }
                if (font.Size == 0 || !font.Glyphs.ContainsKey('a')) return null;
                font.Sheet = ReadTexture(name);
                return font.Sheet != null ? font : null;
            }
        }
    }
}

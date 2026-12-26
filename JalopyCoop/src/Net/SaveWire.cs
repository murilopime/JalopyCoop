using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace JalopyCoop.Net
{
    /// <summary>
    /// O save do host pela rede: só o nome e o valor de cada campo do SaveFile (número, texto, listas e cores).
    ///
    /// Antes ia o arquivo do jogo (BinaryFormatter). Ao ler, esse formato cria qualquer objeto que o arquivo pedir, então um
    /// host mal-intencionado podia rodar coisas no PC do tio. Filtrar os tipos (SerializationBinder) não resolve no Mono do
    /// Jalopy: os tipos do sistema passam por fora do filtro (ObjectReader.ReadTypeMetadata).
    /// Aqui quem lê só preenche campos que já existem no SaveFile, com o tipo que eles já têm. O arquivo do save, no PC de
    /// cada um, continua no formato do jogo.
    /// </summary>
    internal static class SaveWire
    {
        private const byte Format = 1;

        private enum Kind : byte { None = 0, Bool = 1, Int = 2, Float = 3, Text = 4, Ints = 5, Floats = 6, Texts = 7, Color = 8 }

        private static Dictionary<string, FieldInfo> fields;

        private static Dictionary<string, FieldInfo> Fields
        {
            get
            {
                if (fields != null) return fields;
                var found = new Dictionary<string, FieldInfo>();
                foreach (var f in typeof(SaveFile).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    if (!f.IsNotSerialized) found[f.Name] = f;
                return fields = found;
            }
        }

        private static Kind KindOf(Type t)
        {
            if (t == typeof(bool)) return Kind.Bool;
            if (t == typeof(int)) return Kind.Int;
            if (t == typeof(float)) return Kind.Float;
            if (t == typeof(string)) return Kind.Text;
            if (t == typeof(List<int>)) return Kind.Ints;
            if (t == typeof(List<float>)) return Kind.Floats;
            if (t == typeof(List<string>)) return Kind.Texts;
            if (t == typeof(ColorClass)) return Kind.Color;
            return Kind.None;
        }

        // ================= escrever (host) =================

        /// <param name="skipped">Campos que este mod não sabe mandar (outra versão do jogo).</param>
        internal static byte[] Write(SaveFile save, List<string> skipped)
        {
            var send = new List<FieldInfo>();
            foreach (var f in Fields.Values)
            {
                if (KindOf(f.FieldType) != Kind.None) send.Add(f);
                else skipped.Add(f.Name);
            }
            var ms = new MemoryStream(64 * 1024);
            var w = new BinaryWriter(ms);
            w.Write(Format);
            w.Write(send.Count);
            foreach (var f in send)
            {
                var kind = KindOf(f.FieldType);
                WriteText(w, f.Name);
                w.Write((byte)kind);
                WriteValue(w, kind, f.GetValue(save));
            }
            return ms.ToArray();
        }

        private static void WriteValue(BinaryWriter w, Kind kind, object v)
        {
            switch (kind)
            {
                case Kind.Bool: w.Write((bool)v); break;
                case Kind.Int: w.Write((int)v); break;
                case Kind.Float: w.Write((float)v); break;
                case Kind.Text: WriteText(w, (string)v); break;
                case Kind.Ints:
                {
                    var l = (List<int>)v;
                    w.Write(l == null ? -1 : l.Count);
                    if (l != null) foreach (var x in l) w.Write(x);
                    break;
                }
                case Kind.Floats: WriteFloats(w, (List<float>)v); break;
                case Kind.Texts:
                {
                    var l = (List<string>)v;
                    w.Write(l == null ? -1 : l.Count);
                    if (l != null) foreach (var x in l) WriteText(w, x);
                    break;
                }
                case Kind.Color:
                {
                    var c = (ColorClass)v;
                    w.Write(c != null);
                    if (c != null) WriteFloats(w, c.values);
                    break;
                }
            }
        }

        private static void WriteFloats(BinaryWriter w, ICollection<float> l)
        {
            w.Write(l == null ? -1 : l.Count);
            if (l != null) foreach (var x in l) w.Write(x);
        }

        private static void WriteText(BinaryWriter w, string s)
        {
            if (s == null) { w.Write(-1); return; }
            var b = Encoding.UTF8.GetBytes(s);
            w.Write(b.Length);
            w.Write(b);
        }

        // ================= ler (tio) =================

        /// <summary>Save novo só com os valores que chegaram. Dados estragados: exceção, sem nada pela metade.</summary>
        /// <param name="skipped">Campos que este jogo não tem (outra versão do jogo).</param>
        internal static SaveFile Read(byte[] data, List<string> skipped)
        {
            var r = new BinaryReader(new MemoryStream(data, false));
            if (r.ReadByte() != Format) throw new InvalidDataException("formato desconhecido");
            var save = new SaveFile();
            int n = Count(r, 6, false); // o menor campo: tamanho do nome (4) + tipo (1) + bool (1)
            for (int i = 0; i < n; i++)
            {
                string name = ReadText(r) ?? "";
                var kind = (Kind)r.ReadByte();
                object v = ReadValue(r, kind);
                FieldInfo f;
                if (Fields.TryGetValue(name, out f) && KindOf(f.FieldType) == kind) f.SetValue(save, v);
                else if (skipped.Count < 20) skipped.Add(Privacy.CleanName(name, 40, "?"));
            }
            if (Left(r) != 0) throw new InvalidDataException("sobraram dados no fim");
            return save;
        }

        private static object ReadValue(BinaryReader r, Kind kind)
        {
            switch (kind)
            {
                case Kind.Bool: return r.ReadBoolean();
                case Kind.Int: return r.ReadInt32();
                case Kind.Float: return r.ReadSingle();
                case Kind.Text: return ReadText(r);
                case Kind.Ints:
                {
                    int n = Count(r, 4, true);
                    if (n < 0) return null;
                    var l = new List<int>(n);
                    for (int i = 0; i < n; i++) l.Add(r.ReadInt32());
                    return l;
                }
                case Kind.Floats: return ReadFloats(r);
                case Kind.Texts:
                {
                    int n = Count(r, 4, true);
                    if (n < 0) return null;
                    var l = new List<string>(n);
                    for (int i = 0; i < n; i++) l.Add(ReadText(r));
                    return l;
                }
                case Kind.Color:
                {
                    if (!r.ReadBoolean()) return null;
                    var values = ReadFloats(r);
                    var c = new ColorClass();
                    if (values == null) c.values = null;                      // o jogo trata como "sem cor"
                    else if (values.Count == 4) c.values = values.ToArray();  // o jogo lê sempre as 4
                    return c;
                }
                default: throw new InvalidDataException("tipo de campo desconhecido (" + (byte)kind + ")");
            }
        }

        private static List<float> ReadFloats(BinaryReader r)
        {
            int n = Count(r, 4, true);
            if (n < 0) return null;
            var l = new List<float>(n);
            for (int i = 0; i < n; i++) l.Add(r.ReadSingle());
            return l;
        }

        private static string ReadText(BinaryReader r)
        {
            int n = Count(r, 1, true);
            return n < 0 ? null : Encoding.UTF8.GetString(r.ReadBytes(n), 0, n);
        }

        /// <summary>
        /// Quantos vêm agora (-1 = null). Confere com o que ainda falta ler ANTES de reservar memória: um número falso
        /// enorme fecharia o jogo.
        /// </summary>
        private static int Count(BinaryReader r, int minBytes, bool canBeNull)
        {
            int n = r.ReadInt32();
            if (n == -1 && canBeNull) return -1;
            if (n < 0 || (long)n * minBytes > Left(r)) throw new InvalidDataException("tamanho inválido (" + n + ")");
            return n;
        }

        private static long Left(BinaryReader r) { return r.BaseStream.Length - r.BaseStream.Position; }

        /// <summary>Bloco de bytes com o tamanho na frente, sem confiar no tamanho.</summary>
        internal static byte[] ReadBlock(BinaryReader r)
        {
            return r.ReadBytes(Count(r, 1, false));
        }
    }
}

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using Windows.Data.Pdf;
using Windows.Foundation;

namespace GambarKePdf
{
    public class PageSpec
    {
        public string Path;
        public int Rotation;     // 0, 90, 180, 270 (searah jarum jam)
        public bool IsPdf;       // false = gambar, true = halaman dari file PDF
        public int PdfPageIndex; // 0-based jika IsPdf == true
        public double WidthPt;
        public double HeightPt;
    }

    public class PdfPageInfo
    {
        public int PageIndex;
        public double WidthPt;
        public double HeightPt;
        public int Rotate;
    }

    public class PdfDocInfo
    {
        public int PageCount;
        public List<PdfPageInfo> Pages = new List<PdfPageInfo>();
    }

    public class PdfSettings
    {
        public int PageMode;    // 0 = A4, 1 = Letter, 2 = sesuai ukuran gambar
        public int MarginMm;
        public int JpegQuality; // 1..100
        public int MaxPixels;   // sisi terpanjang maksimum (px)
        public bool CompressPdf; // true = rasterisasi & kompres halaman PDF sesuai kualitas
    }

    public static class ImageUtil
    {
        public static readonly string[] Extensions =
            { ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico" };

        public static bool IsSupported(string path)
        {
            string ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            return Array.IndexOf(Extensions, ext.ToLowerInvariant()) >= 0;
        }

        /// <summary>Baca tag orientasi EXIF (1..8) langsung dari byte JPEG. 0 = tidak ada / bukan JPEG.</summary>
        static int JpegOrientation(Stream s)
        {
            try
            {
                s.Position = 0;
                if (s.ReadByte() != 0xFF || s.ReadByte() != 0xD8) return 0;
                while (true)
                {
                    int b = s.ReadByte();
                    if (b < 0) return 0;
                    if (b != 0xFF) continue;
                    int m;
                    do { m = s.ReadByte(); } while (m == 0xFF);
                    if (m < 0 || m == 0xD9 || m == 0xDA) return 0;
                    if (m == 0x01 || (m >= 0xD0 && m <= 0xD7)) continue;
                    int len = (s.ReadByte() << 8) | s.ReadByte();
                    if (len < 2) return 0;
                    if (m == 0xE1 && len >= 16)
                    {
                        byte[] seg = new byte[len - 2];
                        int got = 0;
                        while (got < seg.Length)
                        {
                            int r = s.Read(seg, got, seg.Length - got);
                            if (r <= 0) return 0;
                            got += r;
                        }
                        if (seg[0] == 'E' && seg[1] == 'x' && seg[2] == 'i' && seg[3] == 'f' && seg[4] == 0 && seg[5] == 0)
                            return TiffOrientation(seg, 6);
                    }
                    else s.Seek(len - 2, SeekOrigin.Current);
                }
            }
            catch { return 0; }
        }

        static int TiffOrientation(byte[] d, int t)
        {
            if (d.Length < t + 8) return 0;
            bool le = d[t] == (byte)'I';
            Func<int, int> u16 = delegate(int p) { return le ? d[p] | (d[p + 1] << 8) : (d[p] << 8) | d[p + 1]; };
            Func<int, long> u32 = delegate(int p)
            {
                uint v = le ? ((uint)d[p] | ((uint)d[p + 1] << 8) | ((uint)d[p + 2] << 16) | ((uint)d[p + 3] << 24))
                            : (((uint)d[p] << 24) | ((uint)d[p + 1] << 16) | ((uint)d[p + 2] << 8) | (uint)d[p + 3]);
                return v;
            };
            long ifd = u32(t + 4);
            int pos = (int)(t + ifd);
            if (pos < 0 || pos + 2 > d.Length) return 0;
            int count = u16(pos);
            for (int i = 0; i < count; i++)
            {
                int e = pos + 2 + i * 12;
                if (e + 12 > d.Length) return 0;
                if (u16(e) == 0x0112)
                {
                    int v = u16(e + 8);
                    return v >= 1 && v <= 8 ? v : 0;
                }
            }
            return 0;
        }

        static RotateFlipType ExifToRotateFlip(Image img, int knownOrientation)
        {
            int o = knownOrientation;
            if (o == 0)
            {
                try
                {
                    if (Array.IndexOf(img.PropertyIdList, 0x0112) >= 0)
                        o = BitConverter.ToUInt16(img.GetPropertyItem(0x0112).Value, 0);
                }
                catch { }
            }
            switch (o)
            {
                case 2: return RotateFlipType.RotateNoneFlipX;
                case 3: return RotateFlipType.Rotate180FlipNone;
                case 4: return RotateFlipType.Rotate180FlipX;
                case 5: return RotateFlipType.Rotate90FlipX;
                case 6: return RotateFlipType.Rotate90FlipNone;
                case 7: return RotateFlipType.Rotate270FlipX;
                case 8: return RotateFlipType.Rotate270FlipNone;
            }
            return RotateFlipType.RotateNoneFlipNone;
        }

        /// <summary>
        /// Muat gambar, terapkan orientasi EXIF (foto HP), ratakan ke latar putih (PNG transparan),
        /// dan kecilkan bila sisi terpanjang melebihi maxSide (0 = tanpa batas).
        /// File tidak dikunci setelah selesai.
        /// </summary>
        public static Bitmap Load(string path, int maxSide, out int origW, out int origH)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int exif = JpegOrientation(fs);
                fs.Position = 0;
            using (Image img = Image.FromStream(fs, false, false))
            {
                RotateFlipType rf = ExifToRotateFlip(img, exif);
                int w = img.Width, h = img.Height;
                bool swap = (((int)rf) & 1) == 1;
                origW = swap ? h : w;
                origH = swap ? w : h;

                int tw = w, th = h;
                if (maxSide > 0 && Math.Max(w, h) > maxSide)
                {
                    double s = (double)maxSide / Math.Max(w, h);
                    tw = Math.Max(1, (int)Math.Round(w * s));
                    th = Math.Max(1, (int)Math.Round(h * s));
                }

                Bitmap bmp = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
                try
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    using (ImageAttributes ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY);
                        g.Clear(Color.White);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(img, new Rectangle(0, 0, tw, th), 0, 0, w, h, GraphicsUnit.Pixel, ia);
                    }
                    if (rf != RotateFlipType.RotateNoneFlipNone)
                    {
                        Bitmap copy = (Bitmap)bmp.Clone();
                        bmp.Dispose();
                        bmp = copy;
                        bmp.RotateFlip(rf);
                    }
                }
                catch
                {
                    bmp.Dispose();
                    throw;
                }
                return bmp;
            }
            }
        }

        /// <summary>Mengembalikan salinan baru yang sudah diputar (pemanggil wajib Dispose).</summary>
        public static Bitmap Rotate(Bitmap src, int rotation)
        {
            Bitmap c = (Bitmap)src.Clone();
            rotation = ((rotation % 360) + 360) % 360;
            if (rotation == 90) c.RotateFlip(RotateFlipType.Rotate90FlipNone);
            else if (rotation == 180) c.RotateFlip(RotateFlipType.Rotate180FlipNone);
            else if (rotation == 270) c.RotateFlip(RotateFlipType.Rotate270FlipNone);
            return c;
        }
    }

    public static class PdfUtil
    {
        public static bool IsPdf(string path)
        {
            string ext = Path.GetExtension(path);
            return !string.IsNullOrEmpty(ext) && ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        }
    }

    #region PDF AST & Reader

    abstract class PdfVal
    {
        public abstract void WriteTo(Stream s, Func<int, int> remapRef);
    }

    sealed class PdfNull : PdfVal
    {
        public static readonly PdfNull Instance = new PdfNull();
        public override void WriteTo(Stream s, Func<int, int> remapRef) { PdfIO.W(s, "null"); }
    }

    sealed class PdfBool : PdfVal
    {
        public readonly bool Value;
        public PdfBool(bool v) { Value = v; }
        public override void WriteTo(Stream s, Func<int, int> remapRef) { PdfIO.W(s, Value ? "true" : "false"); }
    }

    sealed class PdfInt : PdfVal
    {
        public readonly long Value;
        public PdfInt(long v) { Value = v; }
        public override void WriteTo(Stream s, Func<int, int> remapRef) { PdfIO.W(s, Value.ToString(CultureInfo.InvariantCulture)); }
    }

    sealed class PdfReal : PdfVal
    {
        public readonly string Raw;
        public readonly double Value;
        public PdfReal(string raw, double v) { Raw = raw; Value = v; }
        public override void WriteTo(Stream s, Func<int, int> remapRef) { PdfIO.W(s, Raw); }
    }

    sealed class PdfName : PdfVal
    {
        public readonly string Raw; // tanpa '/' di depan
        public PdfName(string raw) { Raw = raw; }
        public override void WriteTo(Stream s, Func<int, int> remapRef) { PdfIO.W(s, "/" + Raw); }
    }

    sealed class PdfString : PdfVal
    {
        public readonly byte[] RawBytes;
        public readonly bool IsHex;
        public PdfString(byte[] rawBytes, bool isHex) { RawBytes = rawBytes; IsHex = isHex; }
        public override void WriteTo(Stream s, Func<int, int> remapRef)
        {
            s.WriteByte((byte)(IsHex ? '<' : '('));
            if (RawBytes.Length > 0) s.Write(RawBytes, 0, RawBytes.Length);
            s.WriteByte((byte)(IsHex ? '>' : ')'));
        }
    }

    sealed class PdfRef : PdfVal
    {
        public readonly int ObjNum;
        public readonly int Gen;
        public PdfRef(int objNum, int gen) { ObjNum = objNum; Gen = gen; }
        public override void WriteTo(Stream s, Func<int, int> remapRef)
        {
            int mapped = remapRef != null ? remapRef(ObjNum) : ObjNum;
            PdfIO.W(s, mapped + " 0 R");
        }
    }

    sealed class PdfArray : PdfVal
    {
        public readonly List<PdfVal> Items = new List<PdfVal>();
        public override void WriteTo(Stream s, Func<int, int> remapRef)
        {
            s.WriteByte((byte)'[');
            for (int i = 0; i < Items.Count; i++)
            {
                if (i > 0) s.WriteByte((byte)' ');
                Items[i].WriteTo(s, remapRef);
            }
            s.WriteByte((byte)']');
        }
    }

    sealed class PdfDict : PdfVal
    {
        public readonly List<KeyValuePair<string, PdfVal>> Entries = new List<KeyValuePair<string, PdfVal>>();

        public PdfVal Get(string key)
        {
            for (int i = Entries.Count - 1; i >= 0; i--)
                if (Entries[i].Key == key) return Entries[i].Value;
            return null;
        }

        public bool ContainsKey(string key) { return Get(key) != null; }

        public void Set(string key, PdfVal val)
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].Key == key) { Entries[i] = new KeyValuePair<string, PdfVal>(key, val); return; }
            }
            Entries.Add(new KeyValuePair<string, PdfVal>(key, val));
        }

        public void Remove(string key)
        {
            for (int i = Entries.Count - 1; i >= 0; i--)
                if (Entries[i].Key == key) Entries.RemoveAt(i);
        }

        public override void WriteTo(Stream s, Func<int, int> remapRef)
        {
            PdfIO.W(s, "<<");
            for (int i = 0; i < Entries.Count; i++)
            {
                PdfIO.W(s, " /" + Entries[i].Key + " ");
                Entries[i].Value.WriteTo(s, remapRef);
            }
            PdfIO.W(s, " >>");
        }
    }

    sealed class PdfStream : PdfVal
    {
        public readonly PdfDict Dict;
        public readonly byte[] Data;
        public PdfStream(PdfDict dict, byte[] data) { Dict = dict; Data = data; }
        public override void WriteTo(Stream s, Func<int, int> remapRef)
        {
            PdfDict outDict = new PdfDict();
            foreach (KeyValuePair<string, PdfVal> kv in Dict.Entries)
            {
                if (kv.Key == "Length") continue;
                outDict.Entries.Add(kv);
            }
            outDict.Set("Length", new PdfInt(Data.Length));
            outDict.WriteTo(s, remapRef);
            PdfIO.W(s, "\nstream\n");
            if (Data.Length > 0) s.Write(Data, 0, Data.Length);
            PdfIO.W(s, "\nendstream");
        }
    }

    static class PdfIO
    {
        public static void W(Stream s, string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            s.Write(b, 0, b.Length);
        }
    }

    sealed class PdfReader
    {
        struct XRefEntry
        {
            public bool Compressed;
            public long OffsetOrStm;
            public int GenOrIndex;
        }

        sealed class PageNode
        {
            public int PageObjNum;
            public PdfDict PageDict;
            public PdfVal InheritedMediaBox;
            public PdfVal InheritedCropBox;
            public PdfVal InheritedResources;
            public int EffectiveRotate;
            public double WidthPt;
            public double HeightPt;
        }

        readonly byte[] data;
        readonly Dictionary<int, XRefEntry> xref = new Dictionary<int, XRefEntry>();
        readonly Dictionary<int, PdfVal> objCache = new Dictionary<int, PdfVal>();
        readonly Dictionary<int, Dictionary<int, PdfVal>> objStmCache = new Dictionary<int, Dictionary<int, PdfVal>>();
        readonly List<PageNode> pages = new List<PageNode>();
        int rootObjNum = -1;

        public PdfReader(string path)
        {
            data = File.ReadAllBytes(path);
            ParseXRefChain();
            if (rootObjNum < 0) throw new InvalidOperationException("Struktur Root PDF tidak ditemukan.");
            PdfDict catalog = Resolve(GetObject(rootObjNum)) as PdfDict;
            if (catalog == null) throw new InvalidOperationException("Catalog PDF tidak valid.");
            PdfRef pagesRef = catalog.Get("Pages") as PdfRef;
            if (pagesRef == null) throw new InvalidOperationException("Halaman PDF tidak ditemukan.");
            CollectPages(pagesRef.ObjNum, null, null, null, 0);
        }

        public static PdfDocInfo ReadInfo(string path)
        {
            PdfReader r = new PdfReader(path);
            PdfDocInfo info = new PdfDocInfo();
            info.PageCount = r.pages.Count;
            for (int i = 0; i < r.pages.Count; i++)
            {
                PageNode p = r.pages[i];
                PdfPageInfo pi = new PdfPageInfo();
                pi.PageIndex = i;
                pi.WidthPt = p.WidthPt;
                pi.HeightPt = p.HeightPt;
                pi.Rotate = p.EffectiveRotate;
                info.Pages.Add(pi);
            }
            return info;
        }

        public int PageCount { get { return pages.Count; } }

        static bool IsWs(byte b)
        {
            return b == 0x00 || b == 0x09 || b == 0x0A || b == 0x0C || b == 0x0D || b == 0x20;
        }

        static bool IsDelim(byte b)
        {
            return b == '(' || b == ')' || b == '<' || b == '>' || b == '[' || b == ']' || b == '{' || b == '}' || b == '/' || b == '%';
        }

        void SkipWs(ref int pos)
        {
            while (pos < data.Length)
            {
                byte b = data[pos];
                if (IsWs(b)) { pos++; continue; }
                if (b == '%')
                {
                    while (pos < data.Length && data[pos] != '\n' && data[pos] != '\r') pos++;
                    continue;
                }
                break;
            }
        }

        string ReadToken(ref int pos)
        {
            SkipWs(ref pos);
            int start = pos;
            while (pos < data.Length && !IsWs(data[pos]) && !IsDelim(data[pos])) pos++;
            return Encoding.ASCII.GetString(data, start, pos - start);
        }

        bool MatchKeyword(ref int pos, string kw)
        {
            int save = pos;
            string t = ReadToken(ref pos);
            if (t == kw) return true;
            pos = save;
            return false;
        }

        int FindStartXRef()
        {
            int min = Math.Max(0, data.Length - 8192);
            for (int i = data.Length - 9; i >= min; i--)
            {
                if (data[i] == 's' && data[i + 1] == 't' && data[i + 2] == 'a' && data[i + 3] == 'r' &&
                    data[i + 4] == 't' && data[i + 5] == 'x' && data[i + 6] == 'r' && data[i + 7] == 'e' && data[i + 8] == 'f')
                {
                    int p = i + 9;
                    long off;
                    if (long.TryParse(ReadToken(ref p), NumberStyles.Integer, CultureInfo.InvariantCulture, out off))
                        return (int)off;
                }
            }
            throw new InvalidOperationException("Penanda startxref PDF tidak ditemukan.");
        }

        void ParseXRefChain()
        {
            HashSet<long> visited = new HashSet<long>();
            long off = FindStartXRef();
            while (off >= 0 && off < data.Length && !visited.Contains(off))
            {
                visited.Add(off);
                int p = (int)off;
                SkipWs(ref p);
                if (p + 4 <= data.Length && data[p] == 'x' && data[p + 1] == 'r' && data[p + 2] == 'e' && data[p + 3] == 'f')
                {
                    off = ParseClassicXRef(p);
                }
                else
                {
                    off = ParseXRefStream(p);
                }
            }
        }

        long ParseClassicXRef(int p)
        {
            p += 4; // "xref"
            while (true)
            {
                SkipWs(ref p);
                if (MatchKeyword(ref p, "trailer")) break;
                int startObj = int.Parse(ReadToken(ref p), CultureInfo.InvariantCulture);
                int count = int.Parse(ReadToken(ref p), CultureInfo.InvariantCulture);
                for (int i = 0; i < count; i++)
                {
                    string offStr = ReadToken(ref p);
                    string genStr = ReadToken(ref p);
                    string flag = ReadToken(ref p);
                    if (flag == "n")
                    {
                        int objNum = startObj + i;
                        if (!xref.ContainsKey(objNum))
                        {
                            XRefEntry e = new XRefEntry();
                            e.Compressed = false;
                            e.OffsetOrStm = long.Parse(offStr, CultureInfo.InvariantCulture);
                            e.GenOrIndex = int.Parse(genStr, CultureInfo.InvariantCulture);
                            if (e.OffsetOrStm > 0) xref[objNum] = e;
                        }
                    }
                }
            }
            PdfDict trailer = ParseValue(ref p, data, false) as PdfDict;
            if (trailer == null) throw new InvalidOperationException("Trailer PDF tidak valid.");
            if (trailer.ContainsKey("Encrypt"))
                throw new InvalidOperationException("PDF terenkripsi / dilindungi kata sandi belum didukung.");
            if (rootObjNum < 0)
            {
                PdfRef rr = trailer.Get("Root") as PdfRef;
                if (rr != null) rootObjNum = rr.ObjNum;
            }
            PdfInt xrefStm = trailer.Get("XRefStm") as PdfInt;
            if (xrefStm != null && xrefStm.Value > 0 && xrefStm.Value < data.Length)
                ParseXRefStream((int)xrefStm.Value);
            PdfInt prev = trailer.Get("Prev") as PdfInt;
            return prev != null ? prev.Value : -1;
        }

        long ParseXRefStream(int p)
        {
            ReadToken(ref p); // objNum
            ReadToken(ref p); // gen
            if (!MatchKeyword(ref p, "obj")) throw new InvalidOperationException("Objek XRef stream tidak valid.");
            PdfStream stm = ParseValue(ref p, data, true) as PdfStream;
            if (stm == null) throw new InvalidOperationException("Stream XRef PDF tidak valid.");
            if (stm.Dict.ContainsKey("Encrypt"))
                throw new InvalidOperationException("PDF terenkripsi / dilindungi kata sandi belum didukung.");
            if (rootObjNum < 0)
            {
                PdfRef rr = stm.Dict.Get("Root") as PdfRef;
                if (rr != null) rootObjNum = rr.ObjNum;
            }

            byte[] raw = DecodeStream(stm);
            PdfArray wArr = stm.Dict.Get("W") as PdfArray;
            if (wArr == null || wArr.Items.Count < 3) throw new InvalidOperationException("Field /W pada XRef stream tidak valid.");
            int w1 = (int)((PdfInt)wArr.Items[0]).Value;
            int w2 = (int)((PdfInt)wArr.Items[1]).Value;
            int w3 = (int)((PdfInt)wArr.Items[2]).Value;
            int stride = w1 + w2 + w3;

            int size = (int)((PdfInt)stm.Dict.Get("Size")).Value;
            List<int> indexPairs = new List<int>();
            PdfArray idxArr = stm.Dict.Get("Index") as PdfArray;
            if (idxArr != null && idxArr.Items.Count >= 2)
            {
                for (int i = 0; i < idxArr.Items.Count; i++)
                    indexPairs.Add((int)((PdfInt)idxArr.Items[i]).Value);
            }
            else
            {
                indexPairs.Add(0);
                indexPairs.Add(size);
            }

            int rp = 0;
            for (int k = 0; k + 1 < indexPairs.Count; k += 2)
            {
                int startObj = indexPairs[k];
                int count = indexPairs[k + 1];
                for (int i = 0; i < count; i++)
                {
                    if (rp + stride > raw.Length) break;
                    long f1 = w1 == 0 ? 1 : ReadUIntBE(raw, rp, w1);
                    long f2 = ReadUIntBE(raw, rp + w1, w2);
                    long f3 = ReadUIntBE(raw, rp + w1 + w2, w3);
                    rp += stride;

                    int objNum = startObj + i;
                    if (xref.ContainsKey(objNum)) continue;
                    if (f1 == 1)
                    {
                        XRefEntry e = new XRefEntry();
                        e.Compressed = false;
                        e.OffsetOrStm = f2;
                        e.GenOrIndex = (int)f3;
                        if (e.OffsetOrStm > 0) xref[objNum] = e;
                    }
                    else if (f1 == 2)
                    {
                        XRefEntry e = new XRefEntry();
                        e.Compressed = true;
                        e.OffsetOrStm = f2;
                        e.GenOrIndex = (int)f3;
                        xref[objNum] = e;
                    }
                }
            }

            PdfInt prev = stm.Dict.Get("Prev") as PdfInt;
            return prev != null ? prev.Value : -1;
        }

        static long ReadUIntBE(byte[] b, int pos, int len)
        {
            long v = 0;
            for (int i = 0; i < len; i++) v = (v << 8) | b[pos + i];
            return v;
        }

        byte[] DecodeStream(PdfStream stm)
        {
            byte[] buf = stm.Data;
            PdfVal filterVal = Resolve(stm.Dict.Get("Filter"));
            string filter = null;
            if (filterVal is PdfName) filter = ((PdfName)filterVal).Raw;
            else if (filterVal is PdfArray && ((PdfArray)filterVal).Items.Count == 1)
            {
                PdfName fn = Resolve(((PdfArray)filterVal).Items[0]) as PdfName;
                if (fn != null) filter = fn.Raw;
            }

            if (filter == "FlateDecode")
            {
                int skip = (buf.Length >= 2 && (buf[0] & 0x0F) == 8) ? 2 : 0;
                using (MemoryStream ms = new MemoryStream(buf, skip, buf.Length - skip))
                using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Decompress))
                using (MemoryStream outMs = new MemoryStream())
                {
                    ds.CopyTo(outMs);
                    buf = outMs.ToArray();
                }
            }
            else if (!string.IsNullOrEmpty(filter))
            {
                throw new InvalidOperationException("Filter stream PDF belum didukung: /" + filter);
            }

            PdfVal dpVal = Resolve(stm.Dict.Get("DecodeParms"));
            if (dpVal is PdfArray && ((PdfArray)dpVal).Items.Count > 0) dpVal = Resolve(((PdfArray)dpVal).Items[0]);
            PdfDict dp = dpVal as PdfDict;
            if (dp != null)
            {
                PdfInt pred = dp.Get("Predictor") as PdfInt;
                if (pred != null && pred.Value >= 10)
                {
                    int cols = dp.Get("Columns") is PdfInt ? (int)((PdfInt)dp.Get("Columns")).Value : 1;
                    int colors = dp.Get("Colors") is PdfInt ? (int)((PdfInt)dp.Get("Colors")).Value : 1;
                    int bpc = dp.Get("BitsPerComponent") is PdfInt ? (int)((PdfInt)dp.Get("BitsPerComponent")).Value : 8;
                    buf = UnpredictPng(buf, cols, colors, bpc);
                }
            }
            return buf;
        }

        static byte[] UnpredictPng(byte[] src, int cols, int colors, int bpc)
        {
            int bpp = Math.Max(1, (colors * bpc + 7) / 8);
            int rowBytes = (cols * colors * bpc + 7) / 8;
            int stride = 1 + rowBytes;
            int rows = src.Length / stride;
            byte[] dst = new byte[rows * rowBytes];
            for (int r = 0; r < rows; r++)
            {
                int sOff = r * stride;
                int dOff = r * rowBytes;
                int f = src[sOff];
                for (int c = 0; c < rowBytes; c++)
                {
                    byte x = src[sOff + 1 + c];
                    byte left = c >= bpp ? dst[dOff + c - bpp] : (byte)0;
                    byte up = r > 0 ? dst[dOff - rowBytes + c] : (byte)0;
                    byte upLeft = (r > 0 && c >= bpp) ? dst[dOff - rowBytes + c - bpp] : (byte)0;
                    byte val;
                    switch (f)
                    {
                        case 0: val = x; break;
                        case 1: val = (byte)(x + left); break;
                        case 2: val = (byte)(x + up); break;
                        case 3: val = (byte)(x + ((left + up) >> 1)); break;
                        case 4: val = (byte)(x + Paeth(left, up, upLeft)); break;
                        default: val = x; break;
                    }
                    dst[dOff + c] = val;
                }
            }
            return dst;
        }

        static byte Paeth(byte a, byte b, byte c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            if (pa <= pb && pa <= pc) return a;
            if (pb <= pc) return b;
            return c;
        }

        public PdfVal Resolve(PdfVal v)
        {
            PdfRef r = v as PdfRef;
            return r != null ? GetObject(r.ObjNum) : v;
        }

        public PdfVal GetObject(int objNum)
        {
            PdfVal cached;
            if (objCache.TryGetValue(objNum, out cached)) return cached;

            XRefEntry e;
            if (!xref.TryGetValue(objNum, out e)) return PdfNull.Instance;

            PdfVal val;
            if (!e.Compressed)
            {
                int p = (int)e.OffsetOrStm;
                ReadToken(ref p); // objNum
                ReadToken(ref p); // gen
                MatchKeyword(ref p, "obj");
                val = ParseValue(ref p, data, true);
            }
            else
            {
                val = GetFromObjStm((int)e.OffsetOrStm, objNum);
            }
            objCache[objNum] = val;
            return val;
        }

        PdfVal GetFromObjStm(int stmObjNum, int targetObjNum)
        {
            Dictionary<int, PdfVal> map;
            if (!objStmCache.TryGetValue(stmObjNum, out map))
            {
                map = new Dictionary<int, PdfVal>();
                PdfStream stm = GetObject(stmObjNum) as PdfStream;
                if (stm != null)
                {
                    byte[] raw = DecodeStream(stm);
                    int n = (int)((PdfInt)stm.Dict.Get("N")).Value;
                    int first = (int)((PdfInt)stm.Dict.Get("First")).Value;
                    int hp = 0;
                    int[] nums = new int[n];
                    int[] offs = new int[n];
                    for (int i = 0; i < n; i++)
                    {
                        nums[i] = int.Parse(ReadTokenFrom(raw, ref hp), CultureInfo.InvariantCulture);
                        offs[i] = int.Parse(ReadTokenFrom(raw, ref hp), CultureInfo.InvariantCulture);
                    }
                    for (int i = 0; i < n; i++)
                    {
                        int vp = first + offs[i];
                        map[nums[i]] = ParseValue(ref vp, raw, false);
                    }
                }
                objStmCache[stmObjNum] = map;
            }
            PdfVal v;
            return map.TryGetValue(targetObjNum, out v) ? v : PdfNull.Instance;
        }

        static void SkipWsIn(byte[] buf, ref int pos)
        {
            while (pos < buf.Length)
            {
                byte b = buf[pos];
                if (IsWs(b)) { pos++; continue; }
                if (b == '%')
                {
                    while (pos < buf.Length && buf[pos] != '\n' && buf[pos] != '\r') pos++;
                    continue;
                }
                break;
            }
        }

        static string ReadTokenFrom(byte[] buf, ref int pos)
        {
            SkipWsIn(buf, ref pos);
            int start = pos;
            while (pos < buf.Length && !IsWs(buf[pos]) && !IsDelim(buf[pos])) pos++;
            return Encoding.ASCII.GetString(buf, start, pos - start);
        }

        PdfVal ParseValue(ref int pos, byte[] buf, bool allowStream)
        {
            SkipWsIn(buf, ref pos);
            if (pos >= buf.Length) return PdfNull.Instance;

            byte b = buf[pos];
            if (b == '/')
            {
                pos++;
                int s = pos;
                while (pos < buf.Length && !IsWs(buf[pos]) && !IsDelim(buf[pos])) pos++;
                return new PdfName(Encoding.ASCII.GetString(buf, s, pos - s));
            }
            if (b == '(')
            {
                pos++;
                int s = pos, depth = 1;
                while (pos < buf.Length && depth > 0)
                {
                    byte c = buf[pos++];
                    if (c == '\\') { if (pos < buf.Length) pos++; }
                    else if (c == '(') depth++;
                    else if (c == ')') depth--;
                }
                int len = Math.Max(0, (pos - 1) - s);
                byte[] raw = new byte[len];
                Buffer.BlockCopy(buf, s, raw, 0, len);
                return new PdfString(raw, false);
            }
            if (b == '<')
            {
                if (pos + 1 < buf.Length && buf[pos + 1] == '<')
                {
                    pos += 2;
                    PdfDict d = new PdfDict();
                    while (true)
                    {
                        SkipWsIn(buf, ref pos);
                        if (pos >= buf.Length) break;
                        if (pos + 1 < buf.Length && buf[pos] == '>' && buf[pos + 1] == '>') { pos += 2; break; }
                        PdfName key = ParseValue(ref pos, buf, false) as PdfName;
                        if (key == null) break;
                        PdfVal val = ParseValue(ref pos, buf, false);
                        d.Set(key.Raw, val);
                    }
                    if (allowStream)
                    {
                        int save = pos;
                        string kw = ReadTokenFrom(buf, ref pos);
                        if (kw == "stream")
                        {
                            if (pos < buf.Length && buf[pos] == '\r') pos++;
                            if (pos < buf.Length && buf[pos] == '\n') pos++;
                            int len = -1;
                            PdfVal lenVal = d.Get("Length");
                            if (lenVal is PdfInt) len = (int)((PdfInt)lenVal).Value;
                            else if (lenVal is PdfRef && buf == data)
                            {
                                PdfInt resolvedLen = GetObject(((PdfRef)lenVal).ObjNum) as PdfInt;
                                if (resolvedLen != null) len = (int)resolvedLen.Value;
                            }
                            if (len < 0 || pos + len > buf.Length)
                                len = FindEndStream(buf, pos) - pos;
                            if (len < 0) len = 0;
                            byte[] sdata = new byte[len];
                            Buffer.BlockCopy(buf, pos, sdata, 0, len);
                            pos += len;
                            return new PdfStream(d, sdata);
                        }
                        pos = save;
                    }
                    return d;
                }
                else
                {
                    pos++;
                    int s = pos;
                    while (pos < buf.Length && buf[pos] != '>') pos++;
                    int len = pos - s;
                    if (pos < buf.Length) pos++;
                    byte[] raw = new byte[len];
                    Buffer.BlockCopy(buf, s, raw, 0, len);
                    return new PdfString(raw, true);
                }
            }
            if (b == '[')
            {
                pos++;
                PdfArray arr = new PdfArray();
                while (true)
                {
                    SkipWsIn(buf, ref pos);
                    if (pos >= buf.Length) break;
                    if (buf[pos] == ']') { pos++; break; }
                    arr.Items.Add(ParseValue(ref pos, buf, false));
                }
                return arr;
            }

            string tok = ReadTokenFrom(buf, ref pos);
            if (tok == "true") return new PdfBool(true);
            if (tok == "false") return new PdfBool(false);
            if (tok == "null" || tok.Length == 0) return PdfNull.Instance;

            long iv;
            if (long.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
            {
                int save = pos;
                string tok2 = ReadTokenFrom(buf, ref pos);
                long gen;
                if (long.TryParse(tok2, NumberStyles.Integer, CultureInfo.InvariantCulture, out gen))
                {
                    string tok3 = ReadTokenFrom(buf, ref pos);
                    if (tok3 == "R") return new PdfRef((int)iv, (int)gen);
                }
                pos = save;
                return new PdfInt(iv);
            }

            double dv;
            if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out dv))
                return new PdfReal(tok, dv);

            return PdfNull.Instance;
        }

        static int FindEndStream(byte[] buf, int start)
        {
            for (int i = start; i <= buf.Length - 9; i++)
            {
                if (buf[i] == 'e' && buf[i + 1] == 'n' && buf[i + 2] == 'd' && buf[i + 3] == 's' &&
                    buf[i + 4] == 't' && buf[i + 5] == 'r' && buf[i + 6] == 'e' && buf[i + 7] == 'a' && buf[i + 8] == 'm')
                {
                    int e = i;
                    if (e > start && buf[e - 1] == '\n') e--;
                    if (e > start && buf[e - 1] == '\r') e--;
                    return e;
                }
            }
            return buf.Length;
        }

        void CollectPages(int nodeObjNum, PdfVal mediaBox, PdfVal cropBox, PdfVal resources, int rotate)
        {
            PdfDict dict = Resolve(GetObject(nodeObjNum)) as PdfDict;
            if (dict == null) return;

            PdfVal mb = dict.Get("MediaBox") ?? mediaBox;
            PdfVal cb = dict.Get("CropBox") ?? cropBox;
            PdfVal res = dict.Get("Resources") ?? resources;
            PdfInt rotVal = Resolve(dict.Get("Rotate")) as PdfInt;
            int rot = rotVal != null ? (int)rotVal.Value : rotate;

            PdfName type = Resolve(dict.Get("Type")) as PdfName;
            if (type != null && type.Raw == "Page")
            {
                double w = 595.28, h = 841.89;
                PdfArray box = Resolve(cb ?? mb) as PdfArray;
                if (box != null && box.Items.Count >= 4)
                {
                    double x1 = AsDouble(Resolve(box.Items[0]));
                    double y1 = AsDouble(Resolve(box.Items[1]));
                    double x2 = AsDouble(Resolve(box.Items[2]));
                    double y2 = AsDouble(Resolve(box.Items[3]));
                    w = Math.Abs(x2 - x1);
                    h = Math.Abs(y2 - y1);
                }
                int normRot = ((rot % 360) + 360) % 360;
                if (normRot == 90 || normRot == 270) { double t = w; w = h; h = t; }

                PageNode pn = new PageNode();
                pn.PageObjNum = nodeObjNum;
                pn.PageDict = dict;
                pn.InheritedMediaBox = mb;
                pn.InheritedCropBox = cb;
                pn.InheritedResources = res;
                pn.EffectiveRotate = normRot;
                pn.WidthPt = w;
                pn.HeightPt = h;
                pages.Add(pn);
                return;
            }

            PdfArray kids = Resolve(dict.Get("Kids")) as PdfArray;
            if (kids != null)
            {
                for (int i = 0; i < kids.Items.Count; i++)
                {
                    PdfRef kr = kids.Items[i] as PdfRef;
                    if (kr != null) CollectPages(kr.ObjNum, mb, cb, res, rot);
                }
            }
        }

        static double AsDouble(PdfVal v)
        {
            if (v is PdfInt) return ((PdfInt)v).Value;
            if (v is PdfReal) return ((PdfReal)v).Value;
            return 0;
        }

        public int CopyPageTo(int pageIndex, int userRotation, Stream outStream, List<long> offs, Dictionary<int, int> objMap)
        {
            PageNode pn = pages[pageIndex];
            PdfDict newPage = new PdfDict();
            foreach (KeyValuePair<string, PdfVal> kv in pn.PageDict.Entries)
            {
                if (kv.Key == "Parent" || kv.Key == "StructParents" || kv.Key == "B" || kv.Key == "Thumb") continue;
                newPage.Entries.Add(kv);
            }
            newPage.Set("Type", new PdfName("Page"));
            newPage.Set("Parent", new PdfRef(2, 0));
            if (!newPage.ContainsKey("MediaBox") && pn.InheritedMediaBox != null) newPage.Set("MediaBox", pn.InheritedMediaBox);
            if (!newPage.ContainsKey("CropBox") && pn.InheritedCropBox != null) newPage.Set("CropBox", pn.InheritedCropBox);
            if (!newPage.ContainsKey("Resources") && pn.InheritedResources != null) newPage.Set("Resources", pn.InheritedResources);

            int totalRot = (((pn.EffectiveRotate + userRotation) % 360) + 360) % 360;
            if (totalRot != 0) newPage.Set("Rotate", new PdfInt(totalRot));
            else newPage.Remove("Rotate");

            int newPageId = offs.Count;
            offs.Add(0);
            Queue<int> queue = new Queue<int>();
            EnqueueRefs(newPage, objMap, offs, queue);

            offs[newPageId] = outStream.Position;
            PdfIO.W(outStream, newPageId + " 0 obj\n");
            newPage.WriteTo(outStream, delegate(int oldId) { return objMap[oldId]; });
            PdfIO.W(outStream, "\nendobj\n");

            while (queue.Count > 0)
            {
                int oldId = queue.Dequeue();
                int newId = objMap[oldId];
                PdfVal val = GetObject(oldId);
                EnqueueRefs(val, objMap, offs, queue);
                offs[newId] = outStream.Position;
                PdfIO.W(outStream, newId + " 0 obj\n");
                val.WriteTo(outStream, delegate(int id) { return objMap[id]; });
                PdfIO.W(outStream, "\nendobj\n");
            }
            return newPageId;
        }

        static void EnqueueRefs(PdfVal v, Dictionary<int, int> objMap, List<long> offs, Queue<int> queue)
        {
            if (v is PdfRef)
            {
                int oldId = ((PdfRef)v).ObjNum;
                if (!objMap.ContainsKey(oldId))
                {
                    int newId = offs.Count;
                    offs.Add(0);
                    objMap[oldId] = newId;
                    queue.Enqueue(oldId);
                }
            }
            else if (v is PdfArray)
            {
                PdfArray a = (PdfArray)v;
                for (int i = 0; i < a.Items.Count; i++) EnqueueRefs(a.Items[i], objMap, offs, queue);
            }
            else if (v is PdfDict)
            {
                PdfDict d = (PdfDict)v;
                for (int i = 0; i < d.Entries.Count; i++) EnqueueRefs(d.Entries[i].Value, objMap, offs, queue);
            }
            else if (v is PdfStream)
            {
                PdfStream s = (PdfStream)v;
                for (int i = 0; i < s.Dict.Entries.Count; i++)
                {
                    if (s.Dict.Entries[i].Key == "Length") continue;
                    EnqueueRefs(s.Dict.Entries[i].Value, objMap, offs, queue);
                }
            }
        }
    }

    #endregion

    public static class PdfBuilder
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static ImageCodecInfo JpegCodec()
        {
            foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                if (c.MimeType == "image/jpeg") return c;
            throw new InvalidOperationException("Encoder JPEG tidak ditemukan.");
        }

        static byte[] EncodeJpeg(Bitmap bmp, int quality)
        {
            using (MemoryStream ms = new MemoryStream())
            using (EncoderParameters ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                bmp.Save(ms, JpegCodec(), ep);
                return ms.ToArray();
            }
        }

        static void W(Stream s, string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            s.Write(b, 0, b.Length);
        }

        static string N(double v) { return v.ToString("0.####", Inv); }

        static int WriteJpegPage(FileStream fs, List<long> offs, byte[] jpg, int pw, int ph,
            double pageW, double pageH, double x, double y, double dw, double dh)
        {
            int pageId = offs.Count; offs.Add(0);
            int contentId = offs.Count; offs.Add(0);
            int imageId = offs.Count; offs.Add(0);

            offs[pageId] = fs.Position;
            W(fs, pageId + " 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + N(pageW) + " " + N(pageH) +
                  "] /Resources << /XObject << /Im0 " + imageId + " 0 R >> >> /Contents " + contentId + " 0 R >>\nendobj\n");

            string content = "q " + N(dw) + " 0 0 " + N(dh) + " " + N(x) + " " + N(y) + " cm /Im0 Do Q\n";
            offs[contentId] = fs.Position;
            W(fs, contentId + " 0 obj\n<< /Length " + content.Length + " >>\nstream\n" + content + "endstream\nendobj\n");

            offs[imageId] = fs.Position;
            W(fs, imageId + " 0 obj\n<< /Type /XObject /Subtype /Image /Width " + pw + " /Height " + ph +
                  " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + jpg.Length + " >>\nstream\n");
            fs.Write(jpg, 0, jpg.Length);
            W(fs, "\nendstream\nendobj\n");

            return pageId;
        }

        public static void Build(string outPath, IList<PageSpec> pages, PdfSettings st, Action<int> progress)
        {
            int n = pages.Count;
            if (n == 0) throw new InvalidOperationException("Tidak ada halaman untuk disimpan.");

            string dir = Path.GetDirectoryName(outPath);
            string tmpPath = Path.Combine(string.IsNullOrEmpty(dir) ? "." : dir, ".gkp_" + Guid.NewGuid().ToString("N") + ".tmp");
            bool ok = false;

            Dictionary<string, PdfReader> pdfCache = new Dictionary<string, PdfReader>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Dictionary<int, int>> pdfObjMaps = new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);

            try
            {
                List<long> offs = new List<long>();
                offs.Add(0); // 0: free head
                offs.Add(0); // 1: Catalog
                offs.Add(0); // 2: Pages

                List<int> pageIds = new List<int>(n);

                using (FileStream fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    W(fs, "%PDF-1.4\n");
                    fs.Write(new byte[] { 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A }, 0, 6);

                    offs[1] = fs.Position;
                    W(fs, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

                    for (int i = 0; i < n; i++)
                    {
                        PageSpec spec = pages[i];
                        if (spec.IsPdf)
                        {
                            int pid = -1;
                            if (st.CompressPdf)
                            {
                                try
                                {
                                    using (Bitmap raw = PdfRasterizer.TryRenderPage(spec.Path, spec.PdfPageIndex, spec.WidthPt, spec.HeightPt, st.MaxPixels, false))
                                    {
                                        if (raw != null)
                                        {
                                            byte[] jpg;
                                            int pw, ph;
                                            using (Bitmap bmp = ImageUtil.Rotate(raw, spec.Rotation))
                                            {
                                                pw = bmp.Width;
                                                ph = bmp.Height;
                                                jpg = EncodeJpeg(bmp, st.JpegQuality);
                                            }
                                            double pageW = spec.WidthPt > 0 ? spec.WidthPt : (pw * 72.0 / 96.0);
                                            double pageH = spec.HeightPt > 0 ? spec.HeightPt : (ph * 72.0 / 96.0);
                                            if (spec.Rotation == 90 || spec.Rotation == 270) { double t = pageW; pageW = pageH; pageH = t; }
                                            pid = WriteJpegPage(fs, offs, jpg, pw, ph, pageW, pageH, 0, 0, pageW, pageH);
                                        }
                                    }
                                }
                                catch { pid = -1; }
                            }
                            if (pid < 0)
                            {
                                PdfReader reader;
                                if (!pdfCache.TryGetValue(spec.Path, out reader))
                                {
                                    reader = new PdfReader(spec.Path);
                                    pdfCache[spec.Path] = reader;
                                    pdfObjMaps[spec.Path] = new Dictionary<int, int>();
                                }
                                pid = reader.CopyPageTo(spec.PdfPageIndex, spec.Rotation, fs, offs, pdfObjMaps[spec.Path]);
                            }
                            pageIds.Add(pid);
                        }
                        else
                        {
                            int ow, oh;
                            byte[] jpg;
                            int pw, ph;
                            using (Bitmap raw = ImageUtil.Load(spec.Path, st.MaxPixels, out ow, out oh))
                            using (Bitmap bmp = ImageUtil.Rotate(raw, spec.Rotation))
                            {
                                pw = bmp.Width;
                                ph = bmp.Height;
                                jpg = EncodeJpeg(bmp, st.JpegQuality);
                            }

                            double pageW, pageH, x, y, dw, dh;
                            if (st.PageMode == 2)
                            {
                                double sc = 842.0 / Math.Max(pw, ph);
                                pageW = dw = pw * sc;
                                pageH = dh = ph * sc;
                                x = 0; y = 0;
                            }
                            else
                            {
                                double bw = st.PageMode == 1 ? 612.0 : 595.28;
                                double bh = st.PageMode == 1 ? 792.0 : 841.89;
                                if (pw > ph) { double t = bw; bw = bh; bh = t; }
                                pageW = bw; pageH = bh;
                                double m = st.MarginMm * 72.0 / 25.4;
                                double sc = Math.Min((bw - 2 * m) / pw, (bh - 2 * m) / ph);
                                dw = pw * sc; dh = ph * sc;
                                x = (bw - dw) / 2; y = (bh - dh) / 2;
                            }

                            pageIds.Add(WriteJpegPage(fs, offs, jpg, pw, ph, pageW, pageH, x, y, dw, dh));
                        }

                        if (progress != null) progress(i + 1);
                    }

                    StringBuilder kids = new StringBuilder();
                    for (int i = 0; i < pageIds.Count; i++) kids.Append(pageIds[i]).Append(" 0 R ");
                    offs[2] = fs.Position;
                    W(fs, "2 0 obj\n<< /Type /Pages /Count " + pageIds.Count + " /Kids [ " + kids + "] >>\nendobj\n");

                    int infoId = offs.Count;
                    offs.Add(fs.Position);
                    W(fs, infoId + " 0 obj\n<< /Producer (Gambar ke PDF) /CreationDate (D:" +
                          DateTime.Now.ToString("yyyyMMddHHmmss", Inv) + ") >>\nendobj\n");

                    long xrefPos = fs.Position;
                    StringBuilder sb = new StringBuilder();
                    sb.Append("xref\n0 ").Append(offs.Count).Append("\n");
                    sb.Append("0000000000 65535 f \n");
                    for (int k = 1; k < offs.Count; k++)
                        sb.Append(offs[k].ToString("D10", Inv)).Append(" 00000 n \n");
                    sb.Append("trailer\n<< /Size ").Append(offs.Count).Append(" /Root 1 0 R /Info ").Append(infoId)
                      .Append(" 0 R >>\nstartxref\n").Append(xrefPos).Append("\n%%EOF\n");
                    W(fs, sb.ToString());
                }

                if (File.Exists(outPath)) File.Delete(outPath);
                File.Move(tmpPath, outPath);
                ok = true;
            }
            finally
            {
                if (!ok) { try { File.Delete(tmpPath); } catch { } }
            }
        }
    }

    public static class PdfRasterizer
    {
        static readonly object sync = new object();
        static string cachedPath;
        static Windows.Storage.Streams.InMemoryRandomAccessStream cachedStream;
        static PdfDocument cachedDoc;

        static T WaitOp<T>(IAsyncOperation<T> op)
        {
            using (ManualResetEventSlim ev = new ManualResetEventSlim(false))
            {
                op.Completed = delegate { ev.Set(); };
                if (op.Status == AsyncStatus.Started) ev.Wait();
                return op.GetResults();
            }
        }

        static void WaitAction(IAsyncAction op)
        {
            using (ManualResetEventSlim ev = new ManualResetEventSlim(false))
            {
                op.Completed = delegate { ev.Set(); };
                if (op.Status == AsyncStatus.Started) ev.Wait();
                op.GetResults();
            }
        }

        public static void ClearCache()
        {
            lock (sync)
            {
                cachedDoc = null;
                cachedPath = null;
                if (cachedStream != null)
                {
                    try { cachedStream.Dispose(); } catch { }
                    cachedStream = null;
                }
            }
        }

        public static Bitmap TryRenderPage(string path, int pageIndex, double widthPt, double heightPt, int maxPx, bool drawBorder)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

            lock (sync)
            {
                if (cachedDoc == null || !string.Equals(cachedPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    ClearCache();
                    Windows.Storage.Streams.InMemoryRandomAccessStream inRas = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                    try
                    {
                        byte[] buf = new byte[65536];
                        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (Windows.Storage.Streams.DataWriter dw = new Windows.Storage.Streams.DataWriter(inRas.GetOutputStreamAt(0)))
                        {
                            int n;
                            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                            {
                                if (n == buf.Length) dw.WriteBytes(buf);
                                else
                                {
                                    byte[] tail = new byte[n];
                                    System.Buffer.BlockCopy(buf, 0, tail, 0, n);
                                    dw.WriteBytes(tail);
                                }
                            }
                            WaitOp(dw.StoreAsync());
                            WaitOp(dw.FlushAsync());
                            dw.DetachStream();
                        }
                        inRas.Seek(0);
                        cachedDoc = WaitOp(PdfDocument.LoadFromStreamAsync(inRas));
                        cachedStream = inRas;
                        cachedPath = path;
                    }
                    catch
                    {
                        try { inRas.Dispose(); } catch { }
                        throw;
                    }
                }

                if (cachedDoc == null || pageIndex < 0 || pageIndex >= (int)cachedDoc.PageCount) return null;

                using (PdfPage page = cachedDoc.GetPage((uint)pageIndex))
                using (Windows.Storage.Streams.InMemoryRandomAccessStream outRas = new Windows.Storage.Streams.InMemoryRandomAccessStream())
                {
                    PdfPageRenderOptions opts = new PdfPageRenderOptions();
                    if (widthPt > 0 && heightPt > 0 && heightPt > widthPt)
                        opts.DestinationHeight = (uint)maxPx;
                    else
                        opts.DestinationWidth = (uint)maxPx;

                    WaitAction(page.RenderToStreamAsync(outRas, opts));
                    uint len = (uint)outRas.Size;
                    if (len == 0) return null;

                    byte[] imgBytes = new byte[len];
                    using (Windows.Storage.Streams.DataReader dr = new Windows.Storage.Streams.DataReader(outRas.GetInputStreamAt(0)))
                    {
                        WaitOp(dr.LoadAsync(len));
                        dr.ReadBytes(imgBytes);
                        dr.DetachStream();
                    }

                    using (MemoryStream ms = new MemoryStream(imgBytes))
                    using (Bitmap tmp = new Bitmap(ms))
                    {
                        int tw = tmp.Width, th = tmp.Height;
                        if (maxPx > 0 && Math.Max(tw, th) > maxPx)
                        {
                            double sc = (double)maxPx / Math.Max(tw, th);
                            tw = Math.Max(1, (int)Math.Round(tw * sc));
                            th = Math.Max(1, (int)Math.Round(th * sc));
                        }
                        Bitmap bmp = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
                        using (Graphics g = Graphics.FromImage(bmp))
                        {
                            g.Clear(Color.White);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(tmp, 0, 0, tw, th);
                            if (drawBorder)
                            {
                                using (Pen border = new Pen(Color.FromArgb(195, 195, 195)))
                                    g.DrawRectangle(border, 0, 0, tw - 1, th - 1);
                            }
                        }
                        return bmp;
                    }
                }
            }
        }
    }
}

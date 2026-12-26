using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
        public double CropLeft, CropTop, CropRight, CropBottom; // fraksi 0..1 dari tepi halaman
        public bool HasCrop { get { return CropLeft > 0 || CropTop > 0 || CropRight > 0 || CropBottom > 0; } }
        public string Password; // kata sandi PDF sumber (jika terenkripsi)
        public List<RedactionRect> Redactions; // area redaksi permanen (fraksi 0..1 setelah rotasi & crop)
    }

    public class RedactionRect
    {
        public double X;
        public double Y;
        public double W;
        public double H;
        public Color FillColor = Color.Black;

        public RedactionRect Clone()
        {
            return new RedactionRect { X = X, Y = Y, W = W, H = H, FillColor = FillColor };
        }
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
        public string Title = "";
        public string Author = "";
        public string Subject = "";
        public string Keywords = "";
        public string Creator = "";
        public string Producer = "";
    }

    public class PdfMetadata
    {
        public bool Enabled;
        public string Title = "";
        public string Author = "";
        public string Subject = "";
        public string Keywords = "";
    }

    public class MultiPageLayoutSettings
    {
        public bool Enabled;
        public int PagesPerSheet = 2; // 2, 4, 6, 9, 16
        public int Orientation;       // 0=Otomatis, 1=Portrait, 2=Landscape
        public bool AddBorder = true;
    }

    public class PageNumberSettings
    {
        public bool Enabled;
        public int Position = 8;        // 1..9 (1=kiri atas .. 8=tengah bawah .. 9=kanan bawah)
        public int StartNumber = 1;
        public string Format = "{n}";   // mendukung {n} dan {total}
        public double FontSize = 11.0;
        public double MarginFactor = 0.035; // 0.02=kecil, 0.035=sedang, 0.05=besar
        public int FontKind;            // 0=Helvetica, 1=Times-Roman, 2=Courier
        public Color TextColor = Color.Black;
    }

    public class WatermarkSettings
    {
        public bool Enabled;
        public bool IsImage;
        public string Text = "RAHASIA";
        public string ImagePath;
        public double FontSize = 48.0;
        public double ImageScale = 0.35; // fraksi lebar halaman (0.05..1.0)
        public double Rotation = 45.0;   // derajat berlawanan jarum jam
        public double Opacity = 0.30;    // 0.05..1.0
        public bool Tiled;
        public int Spacer = 80;          // jarak antar tile (pt)
        public int FontKind;             // 0=Helvetica, 1=Times-Roman, 2=Courier
        public Color TextColor = Color.Gray;
    }

    public class PdfSettings
    {
        public int PageMode;    // 0 = A4, 1 = Letter, 2 = sesuai ukuran gambar
        public int MarginMm;
        public int JpegQuality; // 1..100
        public int MaxPixels;   // sisi terpanjang maksimum (px)
        public bool CompressPdf; // true = rasterisasi & kompres halaman PDF sesuai kualitas
        public bool Grayscale;   // true = konversi halaman/gambar ke abu-abu (grayscale)
        public bool FlattenPdf;  // true = ratakan form & anotasi
        public bool FlattenRaster = true; // true = rasterisasi, false = panggang /AP vektor
        public PageNumberSettings PageNumbers;
        public WatermarkSettings Watermark;
        public PdfMetadata Metadata;
        public MultiPageLayoutSettings MultiPageLayout;
        public PdfSecuritySettings Security;
    }

    public class PdfPasswordException : InvalidOperationException
    {
        public string PdfPath { get; private set; }
        public PdfPasswordException(string path, string message) : base(message) { PdfPath = path; }
    }

    public static class PdfPasswordCache
    {
        static readonly object sync = new object();
        static readonly Dictionary<string, string> cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static void Set(string path, string password)
        {
            if (string.IsNullOrEmpty(path)) return;
            lock (sync)
            {
                if (password == null) cache.Remove(path);
                else cache[path] = password;
            }
        }

        public static string Get(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            lock (sync)
            {
                string pwd;
                return cache.TryGetValue(path, out pwd) ? pwd : null;
            }
        }

        public static void Clear()
        {
            lock (sync) { cache.Clear(); }
        }
    }

    public class PdfSecuritySettings
    {
        public bool Enabled;
        public string UserPassword = "";
        public string OwnerPassword = "";
        public int EncryptionLevel; // 0 = AES-128 (V=4/R=4), 1 = AES-256 (V=5/R=6), 2 = RC4-128 (V=2/R=3)
        public bool AllowPrint = true;
        public bool AllowModify = true;
        public bool AllowCopy = true;
        public bool AllowAnnotations = true;
        public bool AllowFillForms = true;
        public bool AllowAssemble = true;

        public int ComputePermissionsFlag()
        {
            unchecked
            {
                uint p = 0xFFFFF0C0u;
                if (AllowPrint) p |= (1u << 2) | (1u << 11);
                if (AllowModify) p |= (1u << 3);
                if (AllowCopy) p |= (1u << 4) | (1u << 9);
                if (AllowAnnotations) p |= (1u << 5);
                if (AllowFillForms) p |= (1u << 8);
                if (AllowAssemble) p |= (1u << 10);
                return (int)p;
            }
        }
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

        /// <summary>Normalisasi sudut rotasi ke 0, 90, 180, atau 270.</summary>
        public static int NormRot(int deg) { return ((deg % 360) + 360) % 360; }

        /// <summary>Mengembalikan salinan baru yang sudah diputar (pemanggil wajib Dispose).</summary>
        public static Bitmap Rotate(Bitmap src, int rotation)
        {
            Bitmap c = (Bitmap)src.Clone();
            rotation = NormRot(rotation);
            if (rotation == 90) c.RotateFlip(RotateFlipType.Rotate90FlipNone);
            else if (rotation == 180) c.RotateFlip(RotateFlipType.Rotate180FlipNone);
            else if (rotation == 270) c.RotateFlip(RotateFlipType.Rotate270FlipNone);
            return c;
        }

        public static Bitmap ToGrayscale(Bitmap src)
        {
            Bitmap dst = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(dst))
            using (ImageAttributes ia = new ImageAttributes())
            {
                ColorMatrix cm = new ColorMatrix(new float[][]
                {
                    new float[] { 0.299f, 0.299f, 0.299f, 0, 0 },
                    new float[] { 0.587f, 0.587f, 0.587f, 0, 0 },
                    new float[] { 0.114f, 0.114f, 0.114f, 0, 0 },
                    new float[] { 0,      0,      0,      1, 0 },
                    new float[] { 0,      0,      0,      0, 1 }
                });
                ia.SetColorMatrix(cm);
                g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            }
            return dst;
        }

        public static Bitmap CropNormalized(Bitmap src, double left, double top, double right, double bottom)
        {
            if (left <= 0 && top <= 0 && right <= 0 && bottom <= 0)
                return (Bitmap)src.Clone();

            int w = src.Width, h = src.Height;
            int x = Math.Max(0, Math.Min(w - 1, (int)Math.Round(left * w)));
            int y = Math.Max(0, Math.Min(h - 1, (int)Math.Round(top * h)));
            int cw = Math.Max(1, w - x - (int)Math.Round(right * w));
            int ch = Math.Max(1, h - y - (int)Math.Round(bottom * h));
            if (x + cw > w) cw = w - x;
            if (y + ch > h) ch = h - y;

            Bitmap dst = new Bitmap(cw, ch, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.Clear(Color.White);
                g.DrawImage(src, new Rectangle(0, 0, cw, ch), new Rectangle(x, y, cw, ch), GraphicsUnit.Pixel);
            }
            return dst;
        }

        public static void ApplyRedactions(Bitmap bmp, IList<RedactionRect> redactions)
        {
            if (bmp == null || redactions == null || redactions.Count == 0) return;
            using (Graphics g = Graphics.FromImage(bmp))
            {
                for (int i = 0; i < redactions.Count; i++)
                {
                    RedactionRect r = redactions[i];
                    if (r == null || r.W <= 0 || r.H <= 0) continue;
                    int rx = Math.Max(0, (int)Math.Floor(r.X * bmp.Width));
                    int ry = Math.Max(0, (int)Math.Floor(r.Y * bmp.Height));
                    int rw = Math.Max(1, (int)Math.Ceiling((r.X + r.W) * bmp.Width) - rx);
                    int rh = Math.Max(1, (int)Math.Ceiling((r.Y + r.H) * bmp.Height) - ry);
                    if (rx + rw > bmp.Width) rw = bmp.Width - rx;
                    if (ry + rh > bmp.Height) rh = bmp.Height - ry;
                    if (rw <= 0 || rh <= 0) continue;
                    using (SolidBrush br = new SolidBrush(r.FillColor.A == 0 ? Color.Black : Color.FromArgb(255, r.FillColor)))
                        g.FillRectangle(br, rx, ry, rw, rh);
                }
            }
        }

        /// <summary>Deteksi margin putih di sekeliling konten (port dari CropController Stirling-PDF).</summary>
        public static void DetectContentBounds(Bitmap bmp, out double left, out double top, out double right, out double bottom)
        {
            int w = bmp.Width, h = bmp.Height;
            left = top = right = bottom = 0;
            if (w < 4 || h < 4) return;

            const int white = 250;
            int step = (w > 2000 || h > 2000) ? 2 : 1;

            int topPx = 0;
            bool found = false;
            for (int y = 0; y < h && !found; y += step)
            {
                for (int x = 0; x < w; x += step)
                {
                    Color c = bmp.GetPixel(x, y);
                    if (c.R < white || c.G < white || c.B < white) { topPx = y; found = true; break; }
                }
            }
            if (!found) return; // halaman kosong seluruhnya

            int bottomPx = h - 1;
            found = false;
            for (int y = h - 1; y >= topPx && !found; y -= step)
            {
                for (int x = 0; x < w; x += step)
                {
                    Color c = bmp.GetPixel(x, y);
                    if (c.R < white || c.G < white || c.B < white) { bottomPx = y; found = true; break; }
                }
            }

            int leftPx = 0;
            found = false;
            for (int x = 0; x < w && !found; x += step)
            {
                for (int y = topPx; y <= bottomPx; y += step)
                {
                    Color c = bmp.GetPixel(x, y);
                    if (c.R < white || c.G < white || c.B < white) { leftPx = x; found = true; break; }
                }
            }

            int rightPx = w - 1;
            found = false;
            for (int x = w - 1; x >= leftPx && !found; x -= step)
            {
                for (int y = topPx; y <= bottomPx; y += step)
                {
                    Color c = bmp.GetPixel(x, y);
                    if (c.R < white || c.G < white || c.B < white) { rightPx = x; found = true; break; }
                }
            }

            int pad = Math.Max(2, Math.Min(w, h) / 100);
            leftPx = Math.Max(0, leftPx - pad);
            topPx = Math.Max(0, topPx - pad);
            rightPx = Math.Min(w - 1, rightPx + pad);
            bottomPx = Math.Min(h - 1, bottomPx + pad);

            left = (double)leftPx / w;
            top = (double)topPx / h;
            right = (double)(w - 1 - rightPx) / w;
            bottom = (double)(h - 1 - bottomPx) / h;
        }

        static ImageCodecInfo JpegCodec()
        {
            foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                if (c.MimeType == "image/jpeg") return c;
            throw new InvalidOperationException("Encoder JPEG tidak ditemukan.");
        }

        public static byte[] EncodeJpeg(Bitmap bmp, int quality)
        {
            using (MemoryStream ms = new MemoryStream())
            using (EncoderParameters ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                bmp.Save(ms, JpegCodec(), ep);
                return ms.ToArray();
            }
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
        public abstract void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null);
    }

    sealed class PdfNull : PdfVal
    {
        public static readonly PdfNull Instance = new PdfNull();
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null) { PdfIO.W(s, "null"); }
    }

    sealed class PdfBool : PdfVal
    {
        public readonly bool Value;
        public PdfBool(bool v) { Value = v; }
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null) { PdfIO.W(s, Value ? "true" : "false"); }
    }

    sealed class PdfInt : PdfVal
    {
        public readonly long Value;
        public PdfInt(long v) { Value = v; }
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null) { PdfIO.W(s, Value.ToString(CultureInfo.InvariantCulture)); }
    }

    sealed class PdfReal : PdfVal
    {
        public readonly string Raw;
        public readonly double Value;
        public PdfReal(double v) : this(v.ToString("0.####", CultureInfo.InvariantCulture), v) { }
        public PdfReal(string raw, double v) { Raw = raw; Value = v; }
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null) { PdfIO.W(s, Raw); }
    }

    sealed class PdfName : PdfVal
    {
        public readonly string Raw; // tanpa '/' di depan
        public PdfName(string raw) { Raw = raw; }
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null) { PdfIO.W(s, "/" + Raw); }
    }

    sealed class PdfString : PdfVal
    {
        public readonly byte[] RawBytes;
        public readonly bool IsHex;
        public PdfString(byte[] rawBytes, bool isHex) { RawBytes = rawBytes; IsHex = isHex; }
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null)
        {
            if (encrypt != null)
            {
                byte[] enc = encrypt(GetRawDecodedBytes(), false);
                s.WriteByte((byte)'<');
                PdfIO.W(s, PdfSecurityHandler.ToHex(enc));
                s.WriteByte((byte)'>');
                return;
            }
            s.WriteByte((byte)(IsHex ? '<' : '('));
            if (RawBytes.Length > 0) s.Write(RawBytes, 0, RawBytes.Length);
            s.WriteByte((byte)(IsHex ? '>' : ')'));
        }

        public byte[] GetRawDecodedBytes()
        {
            if (IsHex)
            {
                List<byte> list = new List<byte>(RawBytes.Length / 2);
                int hi = -1;
                for (int i = 0; i < RawBytes.Length; i++)
                {
                    int v = HexVal(RawBytes[i]);
                    if (v < 0) continue;
                    if (hi < 0) hi = v;
                    else { list.Add((byte)((hi << 4) | v)); hi = -1; }
                }
                if (hi >= 0) list.Add((byte)(hi << 4));
                return list.ToArray();
            }
            List<byte> res = new List<byte>(RawBytes.Length);
            for (int i = 0; i < RawBytes.Length; i++)
            {
                byte c = RawBytes[i];
                if (c != '\\') { res.Add(c); continue; }
                if (i + 1 >= RawBytes.Length) break;
                byte n = RawBytes[++i];
                if (n == 'n') res.Add((byte)'\n');
                else if (n == 'r') res.Add((byte)'\r');
                else if (n == 't') res.Add((byte)'\t');
                else if (n == 'b') res.Add((byte)'\b');
                else if (n == 'f') res.Add((byte)'\f');
                else if (n == '\r') { if (i + 1 < RawBytes.Length && RawBytes[i + 1] == '\n') i++; }
                else if (n == '\n') { }
                else if (n >= '0' && n <= '7')
                {
                    int oct = n - '0';
                    for (int k = 0; k < 2 && i + 1 < RawBytes.Length; k++)
                    {
                        byte d = RawBytes[i + 1];
                        if (d < '0' || d > '7') break;
                        oct = (oct << 3) | (d - '0');
                        i++;
                    }
                    res.Add((byte)(oct & 0xFF));
                }
                else res.Add(n);
            }
            return res.ToArray();
        }

        public string Decode()
        {
            byte[] bytes = GetRawDecodedBytes();
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            return Encoding.GetEncoding(28591).GetString(bytes);
        }

        static int HexVal(byte b)
        {
            if (b >= '0' && b <= '9') return b - '0';
            if (b >= 'a' && b <= 'f') return b - 'a' + 10;
            if (b >= 'A' && b <= 'F') return b - 'A' + 10;
            return -1;
        }
    }

    sealed class PdfRef : PdfVal
    {
        public readonly int ObjNum;
        public readonly int Gen;
        public PdfRef(int objNum, int gen) { ObjNum = objNum; Gen = gen; }
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null)
        {
            int mapped = remapRef != null ? remapRef(ObjNum) : ObjNum;
            PdfIO.W(s, mapped + " 0 R");
        }
    }

    sealed class PdfRawRef : PdfVal
    {
        public readonly int ObjNum;
        public PdfRawRef(int objNum) { ObjNum = objNum; }
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null) { PdfIO.W(s, ObjNum + " 0 R"); }
    }

    sealed class PdfArray : PdfVal
    {
        public readonly List<PdfVal> Items = new List<PdfVal>();
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null)
        {
            s.WriteByte((byte)'[');
            for (int i = 0; i < Items.Count; i++)
            {
                if (i > 0) s.WriteByte((byte)' ');
                Items[i].WriteTo(s, remapRef, encrypt);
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

        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null)
        {
            PdfIO.W(s, "<<");
            for (int i = 0; i < Entries.Count; i++)
            {
                PdfIO.W(s, " /" + Entries[i].Key + " ");
                Entries[i].Value.WriteTo(s, remapRef, encrypt);
            }
            PdfIO.W(s, " >>");
        }
    }

    sealed class PdfStream : PdfVal
    {
        public readonly PdfDict Dict;
        public readonly byte[] Data;
        public PdfStream(PdfDict dict, byte[] data) { Dict = dict; Data = data; }
        public override void WriteTo(Stream s, Func<int, int> remapRef, Func<byte[], bool, byte[]> encrypt = null)
        {
            byte[] outData = encrypt != null ? encrypt(Data, true) : Data;
            PdfDict outDict = new PdfDict();
            foreach (KeyValuePair<string, PdfVal> kv in Dict.Entries)
            {
                if (kv.Key == "Length") continue;
                outDict.Entries.Add(kv);
            }
            outDict.Set("Length", new PdfInt(outData.Length));
            outDict.WriteTo(s, remapRef, encrypt);
            PdfIO.W(s, "\nstream\n");
            if (outData.Length > 0) s.Write(outData, 0, outData.Length);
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

    sealed class PdfSecurityHandler
    {
        static readonly byte[] Padding = new byte[]
        {
            0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41,
            0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
            0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80,
            0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A
        };

        const int CryptNone = 0;
        const int CryptRc4 = 1;
        const int CryptAes128 = 2;
        const int CryptAes256 = 3;

        public int V;
        public int R;
        public int P;
        public int KeyLenBytes;
        public bool EncryptMetadata = true;
        public byte[] FileKey;
        public byte[] Id0;
        public byte[] O;
        public byte[] U;
        public byte[] OE;
        public byte[] UE;
        public byte[] Perms;
        public int StmMode;
        public int StrMode;

        public static PdfSecurityHandler FromEncryptDict(PdfDict d, byte[] id0, Func<PdfVal, PdfVal> resolve, string[] candidatePasswords, string pdfPath)
        {
            PdfName filter = resolve(d.Get("Filter")) as PdfName;
            if (filter != null && filter.Raw != "Standard")
                throw new InvalidOperationException("Handler keamanan PDF tidak didukung: /" + filter.Raw);

            PdfInt vVal = resolve(d.Get("V")) as PdfInt;
            PdfInt rVal = resolve(d.Get("R")) as PdfInt;
            PdfInt pVal = resolve(d.Get("P")) as PdfInt;
            if (vVal == null || rVal == null || pVal == null)
                throw new InvalidOperationException("Kamus /Encrypt PDF tidak lengkap.");

            PdfSecurityHandler h = new PdfSecurityHandler();
            h.V = (int)vVal.Value;
            h.R = (int)rVal.Value;
            h.P = (int)pVal.Value;
            h.Id0 = id0 ?? new byte[0];

            PdfBool em = resolve(d.Get("EncryptMetadata")) as PdfBool;
            if (em != null) h.EncryptMetadata = em.Value;

            PdfInt lenVal = resolve(d.Get("Length")) as PdfInt;
            int bitLen = lenVal != null ? (int)lenVal.Value : (h.V == 1 ? 40 : (h.V == 5 ? 256 : 128));
            if (h.V == 5) bitLen = 256;
            h.KeyLenBytes = Math.Max(5, bitLen / 8);

            PdfString oStr = resolve(d.Get("O")) as PdfString;
            PdfString uStr = resolve(d.Get("U")) as PdfString;
            h.O = oStr != null ? oStr.GetRawDecodedBytes() : new byte[0];
            h.U = uStr != null ? uStr.GetRawDecodedBytes() : new byte[0];

            if (h.V == 5)
            {
                PdfString oeStr = resolve(d.Get("OE")) as PdfString;
                PdfString ueStr = resolve(d.Get("UE")) as PdfString;
                h.OE = oeStr != null ? oeStr.GetRawDecodedBytes() : new byte[0];
                h.UE = ueStr != null ? ueStr.GetRawDecodedBytes() : new byte[0];
            }

            if (h.V <= 3)
            {
                h.StmMode = CryptRc4;
                h.StrMode = CryptRc4;
            }
            else
            {
                PdfDict cf = resolve(d.Get("CF")) as PdfDict;
                string stmF = (resolve(d.Get("StmF")) as PdfName) != null ? ((PdfName)resolve(d.Get("StmF"))).Raw : "Identity";
                string strF = (resolve(d.Get("StrF")) as PdfName) != null ? ((PdfName)resolve(d.Get("StrF"))).Raw : "Identity";
                h.StmMode = ResolveCryptMode(cf, stmF, resolve, h.V);
                h.StrMode = ResolveCryptMode(cf, strF, resolve, h.V);
            }

            if (candidatePasswords != null)
            {
                for (int i = 0; i < candidatePasswords.Length; i++)
                {
                    if (candidatePasswords[i] == null) continue;
                    if (h.Authenticate(candidatePasswords[i])) return h;
                }
            }
            throw new PdfPasswordException(pdfPath, "PDF dilindungi kata sandi atau kata sandi salah.");
        }

        static int ResolveCryptMode(PdfDict cf, string name, Func<PdfVal, PdfVal> resolve, int v)
        {
            if (string.IsNullOrEmpty(name) || name == "Identity") return CryptNone;
            if (cf != null)
            {
                PdfDict entry = resolve(cf.Get(name)) as PdfDict;
                if (entry != null)
                {
                    PdfName cfm = resolve(entry.Get("CFM")) as PdfName;
                    if (cfm != null)
                    {
                        if (cfm.Raw == "None") return CryptNone;
                        if (cfm.Raw == "V2") return CryptRc4;
                        if (cfm.Raw == "AESV2") return CryptAes128;
                        if (cfm.Raw == "AESV3") return CryptAes256;
                    }
                }
            }
            return v >= 5 ? CryptAes256 : CryptAes128;
        }

        bool Authenticate(string password)
        {
            if (V == 5) return AuthenticateV5(password);
            byte[] key = TryUserPasswordLegacy(password);
            if (key != null) { FileKey = key; return true; }
            key = TryOwnerPasswordLegacy(password);
            if (key != null) { FileKey = key; return true; }
            return false;
        }

        static byte[] PadPwdLegacy(string password)
        {
            byte[] raw = Encoding.GetEncoding(28591).GetBytes(password ?? "");
            byte[] res = new byte[32];
            int copy = Math.Min(32, raw.Length);
            if (copy > 0) Buffer.BlockCopy(raw, 0, res, 0, copy);
            if (copy < 32) Buffer.BlockCopy(Padding, 0, res, copy, 32 - copy);
            return res;
        }

        byte[] ComputeKeyLegacy(byte[] paddedUserPwd)
        {
            using (MD5 md5 = MD5.Create())
            {
                md5.TransformBlock(paddedUserPwd, 0, 32, null, 0);
                md5.TransformBlock(O, 0, Math.Min(32, O.Length), null, 0);
                byte[] pBytes = new byte[4]
                {
                    (byte)(P & 0xFF),
                    (byte)((P >> 8) & 0xFF),
                    (byte)((P >> 16) & 0xFF),
                    (byte)((P >> 24) & 0xFF)
                };
                md5.TransformBlock(pBytes, 0, 4, null, 0);
                if (Id0 != null && Id0.Length > 0)
                    md5.TransformBlock(Id0, 0, Id0.Length, null, 0);
                if (R >= 4 && !EncryptMetadata)
                {
                    byte[] ff = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF };
                    md5.TransformBlock(ff, 0, 4, null, 0);
                }
                md5.TransformFinalBlock(new byte[0], 0, 0);
                byte[] digest = md5.Hash;
                if (R >= 3)
                {
                    md5.Initialize();
                    for (int i = 0; i < 50; i++)
                    {
                        byte[] sub = new byte[KeyLenBytes];
                        Buffer.BlockCopy(digest, 0, sub, 0, KeyLenBytes);
                        digest = md5.ComputeHash(sub);
                    }
                }
                byte[] key = new byte[KeyLenBytes];
                Buffer.BlockCopy(digest, 0, key, 0, KeyLenBytes);
                return key;
            }
        }

        byte[] ComputeULegacy(byte[] fileKey, byte[] salt16)
        {
            if (R == 2) return Rc4(fileKey, Padding);
            byte[] hash;
            using (MD5 md5 = MD5.Create())
            {
                md5.TransformBlock(Padding, 0, 32, null, 0);
                if (Id0 != null && Id0.Length > 0)
                    md5.TransformBlock(Id0, 0, Id0.Length, null, 0);
                md5.TransformFinalBlock(new byte[0], 0, 0);
                hash = md5.Hash;
            }
            byte[] cur = Rc4(fileKey, hash);
            byte[] tmpKey = new byte[fileKey.Length];
            for (int i = 1; i <= 19; i++)
            {
                for (int k = 0; k < fileKey.Length; k++) tmpKey[k] = (byte)(fileKey[k] ^ i);
                cur = Rc4(tmpKey, cur);
            }
            byte[] u = new byte[32];
            Buffer.BlockCopy(cur, 0, u, 0, 16);
            if (salt16 != null && salt16.Length >= 16) Buffer.BlockCopy(salt16, 0, u, 16, 16);
            return u;
        }

        byte[] TryUserPasswordLegacy(string password)
        {
            if (U.Length < 16) return null;
            byte[] key = ComputeKeyLegacy(PadPwdLegacy(password));
            byte[] expected = ComputeULegacy(key, null);
            int cmpLen = R == 2 ? 32 : 16;
            if (U.Length < cmpLen) return null;
            for (int i = 0; i < cmpLen; i++)
                if (expected[i] != U[i]) return null;
            return key;
        }

        byte[] TryOwnerPasswordLegacy(string password)
        {
            if (O.Length < 32) return null;
            byte[] paddedOwner = PadPwdLegacy(password);
            byte[] digest;
            using (MD5 md5 = MD5.Create())
            {
                digest = md5.ComputeHash(paddedOwner);
                if (R >= 3)
                {
                    for (int i = 0; i < 50; i++)
                        digest = md5.ComputeHash(digest);
                }
            }
            byte[] key = new byte[KeyLenBytes];
            Buffer.BlockCopy(digest, 0, key, 0, KeyLenBytes);
            byte[] cur = new byte[32];
            Buffer.BlockCopy(O, 0, cur, 0, 32);
            if (R == 2)
            {
                cur = Rc4(key, cur);
            }
            else
            {
                byte[] tmpKey = new byte[KeyLenBytes];
                for (int i = 19; i >= 0; i--)
                {
                    for (int k = 0; k < KeyLenBytes; k++) tmpKey[k] = (byte)(key[k] ^ i);
                    cur = Rc4(tmpKey, cur);
                }
            }
            byte[] fk = ComputeKeyLegacy(cur);
            byte[] expected = ComputeULegacy(fk, null);
            int cmpLen = R == 2 ? 32 : 16;
            if (U.Length < cmpLen) return null;
            for (int i = 0; i < cmpLen; i++)
                if (expected[i] != U[i]) return null;
            return fk;
        }

        static byte[] Utf8Max127(string s)
        {
            byte[] raw = Encoding.UTF8.GetBytes(s ?? "");
            if (raw.Length <= 127) return raw;
            byte[] t = new byte[127];
            Buffer.BlockCopy(raw, 0, t, 0, 127);
            return t;
        }

        static byte[] HashV5(int r, byte[] pwd, byte[] salt8, byte[] u48)
        {
            byte[] k;
            using (SHA256 sha = SHA256.Create())
            {
                sha.TransformBlock(pwd, 0, pwd.Length, null, 0);
                sha.TransformBlock(salt8, 0, salt8.Length, null, 0);
                if (u48 != null && u48.Length > 0) sha.TransformBlock(u48, 0, u48.Length, null, 0);
                sha.TransformFinalBlock(new byte[0], 0, 0);
                k = sha.Hash;
            }
            if (r < 6) return k;

            int uLen = u48 != null ? u48.Length : 0;
            for (int round = 0; ; )
            {
                int unitLen = pwd.Length + k.Length + uLen;
                byte[] k1 = new byte[unitLen * 64];
                for (int i = 0; i < 64; i++)
                {
                    int off = i * unitLen;
                    Buffer.BlockCopy(pwd, 0, k1, off, pwd.Length);
                    Buffer.BlockCopy(k, 0, k1, off + pwd.Length, k.Length);
                    if (uLen > 0) Buffer.BlockCopy(u48, 0, k1, off + pwd.Length + k.Length, uLen);
                }

                byte[] aesKey = new byte[16];
                byte[] aesIv = new byte[16];
                Buffer.BlockCopy(k, 0, aesKey, 0, 16);
                Buffer.BlockCopy(k, 16, aesIv, 0, 16);
                byte[] e;
                using (Aes aes = Aes.Create())
                {
                    aes.Key = aesKey;
                    aes.IV = aesIv;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.None;
                    using (ICryptoTransform enc = aes.CreateEncryptor())
                        e = enc.TransformFinalBlock(k1, 0, k1.Length);
                }

                int rem = 0;
                for (int i = 0; i < 16; i++) rem = (rem * 256 + e[i]) % 3;
                if (rem == 0) using (SHA256 s = SHA256.Create()) k = s.ComputeHash(e);
                else if (rem == 1) using (SHA384 s = SHA384.Create()) k = s.ComputeHash(e);
                else using (SHA512 s = SHA512.Create()) k = s.ComputeHash(e);

                round++;
                if (round >= 64 && e[e.Length - 1] <= round - 32) break;
            }
            byte[] res = new byte[32];
            Buffer.BlockCopy(k, 0, res, 0, 32);
            return res;
        }

        bool AuthenticateV5(string password)
        {
            if (U.Length < 48 || UE.Length < 32) return false;
            byte[] pwd = Utf8Max127(password);

            byte[] uValSalt = new byte[8];
            byte[] uKeySalt = new byte[8];
            Buffer.BlockCopy(U, 32, uValSalt, 0, 8);
            Buffer.BlockCopy(U, 40, uKeySalt, 0, 8);

            byte[] uHash = HashV5(R, pwd, uValSalt, null);
            bool uMatch = true;
            for (int i = 0; i < 32; i++) if (uHash[i] != U[i]) { uMatch = false; break; }
            if (uMatch)
            {
                byte[] kKey = HashV5(R, pwd, uKeySalt, null);
                FileKey = AesCbcNoPad(kKey, new byte[16], UE, false);
                return true;
            }

            if (O.Length < 48 || OE.Length < 32) return false;
            byte[] u48 = new byte[48];
            Buffer.BlockCopy(U, 0, u48, 0, 48);
            byte[] oValSalt = new byte[8];
            byte[] oKeySalt = new byte[8];
            Buffer.BlockCopy(O, 32, oValSalt, 0, 8);
            Buffer.BlockCopy(O, 40, oKeySalt, 0, 8);

            byte[] oHash = HashV5(R, pwd, oValSalt, u48);
            bool oMatch = true;
            for (int i = 0; i < 32; i++) if (oHash[i] != O[i]) { oMatch = false; break; }
            if (oMatch)
            {
                byte[] kKey = HashV5(R, pwd, oKeySalt, u48);
                FileKey = AesCbcNoPad(kKey, new byte[16], OE, false);
                return true;
            }
            return false;
        }

        public static PdfSecurityHandler CreateForEncryption(PdfSecuritySettings st, byte[] id0)
        {
            PdfSecurityHandler h = new PdfSecurityHandler();
            h.Id0 = id0;
            h.P = st.ComputePermissionsFlag();
            h.EncryptMetadata = true;

            string userPwd = st.UserPassword ?? "";
            string ownerPwd = !string.IsNullOrEmpty(st.OwnerPassword) ? st.OwnerPassword : (!string.IsNullOrEmpty(userPwd) ? userPwd : Guid.NewGuid().ToString("N"));

            if (st.EncryptionLevel == 1)
            {
                // AES-256 (V=5, R=6)
                h.V = 5;
                h.R = 6;
                h.KeyLenBytes = 32;
                h.StmMode = CryptAes256;
                h.StrMode = CryptAes256;

                h.FileKey = new byte[32];
                byte[] uValSalt = new byte[8], uKeySalt = new byte[8], oValSalt = new byte[8], oKeySalt = new byte[8], permRand = new byte[4];
                using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
                {
                    rng.GetBytes(h.FileKey);
                    rng.GetBytes(uValSalt);
                    rng.GetBytes(uKeySalt);
                    rng.GetBytes(oValSalt);
                    rng.GetBytes(oKeySalt);
                    rng.GetBytes(permRand);
                }

                byte[] uPwd = Utf8Max127(userPwd);
                byte[] uHash = HashV5(6, uPwd, uValSalt, null);
                h.U = new byte[48];
                Buffer.BlockCopy(uHash, 0, h.U, 0, 32);
                Buffer.BlockCopy(uValSalt, 0, h.U, 32, 8);
                Buffer.BlockCopy(uKeySalt, 0, h.U, 40, 8);
                byte[] uWrapKey = HashV5(6, uPwd, uKeySalt, null);
                h.UE = AesCbcNoPad(uWrapKey, new byte[16], h.FileKey, true);

                byte[] oPwd = Utf8Max127(ownerPwd);
                byte[] oHash = HashV5(6, oPwd, oValSalt, h.U);
                h.O = new byte[48];
                Buffer.BlockCopy(oHash, 0, h.O, 0, 32);
                Buffer.BlockCopy(oValSalt, 0, h.O, 32, 8);
                Buffer.BlockCopy(oKeySalt, 0, h.O, 40, 8);
                byte[] oWrapKey = HashV5(6, oPwd, oKeySalt, h.U);
                h.OE = AesCbcNoPad(oWrapKey, new byte[16], h.FileKey, true);

                byte[] permsPlain = new byte[16];
                permsPlain[0] = (byte)(h.P & 0xFF);
                permsPlain[1] = (byte)((h.P >> 8) & 0xFF);
                permsPlain[2] = (byte)((h.P >> 16) & 0xFF);
                permsPlain[3] = (byte)((h.P >> 24) & 0xFF);
                permsPlain[4] = 0xFF; permsPlain[5] = 0xFF; permsPlain[6] = 0xFF; permsPlain[7] = 0xFF;
                permsPlain[8] = (byte)'T';
                permsPlain[9] = (byte)'a'; permsPlain[10] = (byte)'d'; permsPlain[11] = (byte)'b';
                Buffer.BlockCopy(permRand, 0, permsPlain, 12, 4);
                using (Aes aes = Aes.Create())
                {
                    aes.Key = h.FileKey;
                    aes.Mode = CipherMode.ECB;
                    aes.Padding = PaddingMode.None;
                    using (ICryptoTransform enc = aes.CreateEncryptor())
                        h.Perms = enc.TransformFinalBlock(permsPlain, 0, 16);
                }
            }
            else
            {
                // AES-128 (V=4, R=4) or RC4-128 (V=2, R=3)
                bool isRc4 = st.EncryptionLevel == 2;
                h.V = isRc4 ? 2 : 4;
                h.R = isRc4 ? 3 : 4;
                h.KeyLenBytes = 16;
                h.StmMode = isRc4 ? CryptRc4 : CryptAes128;
                h.StrMode = isRc4 ? CryptRc4 : CryptAes128;

                byte[] paddedOwner = PadPwdLegacy(ownerPwd);
                byte[] paddedUser = PadPwdLegacy(userPwd);
                byte[] oKey;
                using (MD5 md5 = MD5.Create())
                {
                    oKey = md5.ComputeHash(paddedOwner);
                    for (int i = 0; i < 50; i++) oKey = md5.ComputeHash(oKey);
                }
                byte[] oCur = Rc4(oKey, paddedUser);
                byte[] tmpKey = new byte[16];
                for (int i = 1; i <= 19; i++)
                {
                    for (int k = 0; k < 16; k++) tmpKey[k] = (byte)(oKey[k] ^ i);
                    oCur = Rc4(tmpKey, oCur);
                }
                h.O = oCur;

                h.FileKey = h.ComputeKeyLegacy(paddedUser);
                byte[] salt16 = new byte[16];
                using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(salt16);
                h.U = h.ComputeULegacy(h.FileKey, salt16);
            }
            return h;
        }

        public string BuildEncryptDictString()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("<< /Filter /Standard /V ").Append(V).Append(" /R ").Append(R)
              .Append(" /Length ").Append(KeyLenBytes * 8)
              .Append(" /P ").Append(P)
              .Append(" /O <").Append(ToHex(O)).Append(">")
              .Append(" /U <").Append(ToHex(U)).Append(">");
            if (V == 4)
            {
                sb.Append(" /CF << /StdCF << /AuthEvent /DocOpen /CFM /AESV2 /Length 16 >> >> /StmF /StdCF /StrF /StdCF");
            }
            else if (V == 5)
            {
                sb.Append(" /OE <").Append(ToHex(OE)).Append(">")
                  .Append(" /UE <").Append(ToHex(UE)).Append(">")
                  .Append(" /Perms <").Append(ToHex(Perms)).Append(">")
                  .Append(" /CF << /StdCF << /AuthEvent /DocOpen /CFM /AESV3 /Length 32 >> >> /StmF /StdCF /StrF /StdCF");
            }
            sb.Append(" >>");
            return sb.ToString();
        }

        public static string ToHex(byte[] b)
        {
            char[] c = new char[b.Length * 2];
            const string hex = "0123456789ABCDEF";
            for (int i = 0; i < b.Length; i++)
            {
                c[i * 2] = hex[b[i] >> 4];
                c[i * 2 + 1] = hex[b[i] & 0x0F];
            }
            return new string(c);
        }

        byte[] DeriveObjectKey(int objNum, int genNum, bool isAes)
        {
            if (V == 5) return FileKey;
            byte[] inp = new byte[KeyLenBytes + 5 + (isAes ? 4 : 0)];
            Buffer.BlockCopy(FileKey, 0, inp, 0, KeyLenBytes);
            inp[KeyLenBytes] = (byte)(objNum & 0xFF);
            inp[KeyLenBytes + 1] = (byte)((objNum >> 8) & 0xFF);
            inp[KeyLenBytes + 2] = (byte)((objNum >> 16) & 0xFF);
            inp[KeyLenBytes + 3] = (byte)(genNum & 0xFF);
            inp[KeyLenBytes + 4] = (byte)((genNum >> 8) & 0xFF);
            if (isAes)
            {
                inp[KeyLenBytes + 5] = 0x73; // s
                inp[KeyLenBytes + 6] = 0x41; // A
                inp[KeyLenBytes + 7] = 0x6C; // l
                inp[KeyLenBytes + 8] = 0x54; // T
            }
            byte[] hash;
            using (MD5 md5 = MD5.Create()) hash = md5.ComputeHash(inp);
            int kLen = Math.Min(KeyLenBytes + 5, 16);
            byte[] res = new byte[kLen];
            Buffer.BlockCopy(hash, 0, res, 0, kLen);
            return res;
        }

        public byte[] EncryptData(byte[] plain, int objNum, int genNum, bool isStream)
        {
            int mode = isStream ? StmMode : StrMode;
            if (mode == CryptNone) return plain;
            if (mode == CryptRc4) return Rc4(DeriveObjectKey(objNum, genNum, false), plain);
            byte[] key = DeriveObjectKey(objNum, genNum, true);
            byte[] iv = new byte[16];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(iv);
            using (Aes aes = Aes.Create())
            {
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using (ICryptoTransform enc = aes.CreateEncryptor())
                {
                    byte[] cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
                    byte[] res = new byte[16 + cipher.Length];
                    Buffer.BlockCopy(iv, 0, res, 0, 16);
                    Buffer.BlockCopy(cipher, 0, res, 16, cipher.Length);
                    return res;
                }
            }
        }

        public byte[] DecryptData(byte[] cipher, int objNum, int genNum, bool isStream)
        {
            int mode = isStream ? StmMode : StrMode;
            if (mode == CryptNone || cipher == null || cipher.Length == 0) return cipher;
            if (mode == CryptRc4) return Rc4(DeriveObjectKey(objNum, genNum, false), cipher);
            if (cipher.Length < 16) return new byte[0];
            byte[] key = DeriveObjectKey(objNum, genNum, true);
            byte[] iv = new byte[16];
            Buffer.BlockCopy(cipher, 0, iv, 0, 16);
            using (Aes aes = Aes.Create())
            {
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using (ICryptoTransform dec = aes.CreateDecryptor())
                    return dec.TransformFinalBlock(cipher, 16, cipher.Length - 16);
            }
        }

        static byte[] AesCbcNoPad(byte[] key, byte[] iv, byte[] data, bool encrypt)
        {
            using (Aes aes = Aes.Create())
            {
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.None;
                using (ICryptoTransform t = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor())
                    return t.TransformFinalBlock(data, 0, data.Length);
            }
        }

        static byte[] Rc4(byte[] key, byte[] input)
        {
            byte[] s = new byte[256];
            for (int i = 0; i < 256; i++) s[i] = (byte)i;
            int j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (j + s[i] + key[i % key.Length]) & 0xFF;
                byte tmp = s[i]; s[i] = s[j]; s[j] = tmp;
            }
            byte[] output = new byte[input.Length];
            int x = 0, y = 0;
            for (int i = 0; i < input.Length; i++)
            {
                x = (x + 1) & 0xFF;
                y = (y + s[x]) & 0xFF;
                byte tmp = s[x]; s[x] = s[y]; s[y] = tmp;
                output[i] = (byte)(input[i] ^ s[(s[x] + s[y]) & 0xFF]);
            }
            return output;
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

        readonly string filePath;
        readonly byte[] data;
        readonly Dictionary<int, XRefEntry> xref = new Dictionary<int, XRefEntry>();
        readonly Dictionary<int, PdfVal> objCache = new Dictionary<int, PdfVal>();
        readonly Dictionary<int, Dictionary<int, PdfVal>> objStmCache = new Dictionary<int, Dictionary<int, PdfVal>>();
        readonly List<PageNode> pages = new List<PageNode>();
        int rootObjNum = -1;
        int infoObjNum = -1;
        PdfDict inlineInfoDict;
        int encryptObjNum = -1;
        PdfDict inlineEncryptDict;
        byte[] trailerId0;
        PdfSecurityHandler secHandler;

        public PdfReader(string path, string password = null)
        {
            filePath = path;
            data = File.ReadAllBytes(path);
            ParseXRefChain();
            if (encryptObjNum > 0 || inlineEncryptDict != null)
            {
                PdfDict encDict = encryptObjNum > 0 ? Resolve(GetObject(encryptObjNum)) as PdfDict : inlineEncryptDict;
                if (encDict != null)
                {
                    string cached = PdfPasswordCache.Get(path);
                    string[] candidates = new string[] { password, cached, "" };
                    secHandler = PdfSecurityHandler.FromEncryptDict(encDict, trailerId0, Resolve, candidates, path);
                    if (password != null) PdfPasswordCache.Set(path, password);
                }
            }
            if (rootObjNum < 0) throw new InvalidOperationException("Struktur Root PDF tidak ditemukan.");
            PdfDict catalog = Resolve(GetObject(rootObjNum)) as PdfDict;
            if (catalog == null) throw new InvalidOperationException("Catalog PDF tidak valid.");
            PdfRef pagesRef = catalog.Get("Pages") as PdfRef;
            if (pagesRef == null) throw new InvalidOperationException("Halaman PDF tidak ditemukan.");
            CollectPages(pagesRef.ObjNum, null, null, null, 0);
        }

        public static PdfDocInfo ReadInfo(string path, string password = null)
        {
            PdfReader r = new PdfReader(path, password);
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
            PdfDict idict = r.infoObjNum > 0 ? r.Resolve(r.GetObject(r.infoObjNum)) as PdfDict : r.inlineInfoDict;
            if (idict != null)
            {
                info.Title = ReadInfoStr(idict, "Title");
                info.Author = ReadInfoStr(idict, "Author");
                info.Subject = ReadInfoStr(idict, "Subject");
                info.Keywords = ReadInfoStr(idict, "Keywords");
                info.Creator = ReadInfoStr(idict, "Creator");
                info.Producer = ReadInfoStr(idict, "Producer");
            }
            return info;
        }

        static string ReadInfoStr(PdfDict d, string key)
        {
            PdfString ps = d.Get(key) as PdfString;
            return ps != null ? ps.Decode() : "";
        }

        public int PageCount { get { return pages.Count; } }
        internal bool IsEncrypted { get { return secHandler != null; } }

        static bool IsWs(byte b)
        {
            return b == 0x00 || b == 0x09 || b == 0x0A || b == 0x0C || b == 0x0D || b == 0x20;
        }

        static bool IsDelim(byte b)
        {
            return b == '(' || b == ')' || b == '<' || b == '>' || b == '[' || b == ']' || b == '{' || b == '}' || b == '/' || b == '%';
        }

        void SkipWs(ref int pos) { SkipWsIn(data, ref pos); }

        string ReadToken(ref int pos) { return ReadTokenFrom(data, ref pos); }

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

        void ReadTrailerMeta(PdfDict d)
        {
            if (encryptObjNum < 0 && inlineEncryptDict == null)
            {
                PdfVal ev = d.Get("Encrypt");
                if (ev is PdfRef) encryptObjNum = ((PdfRef)ev).ObjNum;
                else if (ev is PdfDict) inlineEncryptDict = (PdfDict)ev;
            }
            if (trailerId0 == null)
            {
                PdfArray idArr = d.Get("ID") as PdfArray;
                if (idArr != null && idArr.Items.Count > 0)
                {
                    PdfString id0 = idArr.Items[0] as PdfString;
                    if (id0 != null) trailerId0 = id0.GetRawDecodedBytes();
                }
            }
            if (rootObjNum < 0)
            {
                PdfRef rr = d.Get("Root") as PdfRef;
                if (rr != null) rootObjNum = rr.ObjNum;
            }
            if (infoObjNum < 0 && inlineInfoDict == null)
            {
                PdfVal iv = d.Get("Info");
                if (iv is PdfRef) infoObjNum = ((PdfRef)iv).ObjNum;
                else if (iv is PdfDict) inlineInfoDict = (PdfDict)iv;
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
            ReadTrailerMeta(trailer);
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
            ReadTrailerMeta(stm.Dict);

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
            else if (filter == "Crypt")
            {
                // Sudah didekripsi oleh PdfSecurityHandler saat objek dibaca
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
                if (secHandler != null && objNum != encryptObjNum)
                    val = DecryptVal(val, objNum, e.GenOrIndex);
            }
            else
            {
                val = GetFromObjStm((int)e.OffsetOrStm, objNum);
            }
            objCache[objNum] = val;
            return val;
        }

        PdfVal DecryptVal(PdfVal v, int objNum, int genNum)
        {
            if (v is PdfString)
            {
                byte[] dec = secHandler.DecryptData(((PdfString)v).GetRawDecodedBytes(), objNum, genNum, false);
                return new PdfString(Encoding.ASCII.GetBytes(PdfSecurityHandler.ToHex(dec)), true);
            }
            if (v is PdfArray)
            {
                PdfArray arr = (PdfArray)v;
                for (int i = 0; i < arr.Items.Count; i++)
                    arr.Items[i] = DecryptVal(arr.Items[i], objNum, genNum);
                return arr;
            }
            if (v is PdfDict)
            {
                PdfDict d = (PdfDict)v;
                for (int i = 0; i < d.Entries.Count; i++)
                {
                    PdfVal dv = DecryptVal(d.Entries[i].Value, objNum, genNum);
                    d.Entries[i] = new KeyValuePair<string, PdfVal>(d.Entries[i].Key, dv);
                }
                return d;
            }
            if (v is PdfStream)
            {
                PdfStream stm = (PdfStream)v;
                PdfDict d = (PdfDict)DecryptVal(stm.Dict, objNum, genNum);
                bool skipMeta = !secHandler.EncryptMetadata && (d.Get("Type") is PdfName) && ((PdfName)d.Get("Type")).Raw == "Metadata";
                byte[] decData = skipMeta ? stm.Data : secHandler.DecryptData(stm.Data, objNum, genNum, true);
                return new PdfStream(d, decData);
            }
            return v;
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
                int normRot = ImageUtil.NormRot(rot);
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
            return CopyPageTo(pageIndex, userRotation, 0, 0, 0, 0, null, null, false, outStream, offs, objMap, null);
        }

        void ComputePageBoxAndRot(PageNode pn, int userRotation,
            double cropL, double cropT, double cropR, double cropB,
            out double bx1, out double by1, out double bx2, out double by2, out int totalRot)
        {
            totalRot = ImageUtil.NormRot(pn.EffectiveRotate + userRotation);
            bx1 = 0; by1 = 0; bx2 = 595.28; by2 = 841.89;
            PdfVal boxVal = pn.PageDict.Get("CropBox") ?? pn.InheritedCropBox ?? pn.PageDict.Get("MediaBox") ?? pn.InheritedMediaBox;
            PdfArray box = Resolve(boxVal) as PdfArray;
            if (box != null && box.Items.Count >= 4)
            {
                bx1 = AsDouble(Resolve(box.Items[0]));
                by1 = AsDouble(Resolve(box.Items[1]));
                bx2 = AsDouble(Resolve(box.Items[2]));
                by2 = AsDouble(Resolve(box.Items[3]));
                if (bx2 < bx1) { double t = bx1; bx1 = bx2; bx2 = t; }
                if (by2 < by1) { double t = by1; by1 = by2; by2 = t; }
            }

            if (cropL > 0 || cropT > 0 || cropR > 0 || cropB > 0)
            {
                double rL = cropL, rB = cropB, rR = cropR, rT = cropT;
                if (totalRot == 90) { rB = cropL; rL = cropT; rT = cropR; rR = cropB; }
                else if (totalRot == 180) { rR = cropL; rT = cropB; rL = cropR; rB = cropT; }
                else if (totalRot == 270) { rT = cropL; rR = cropT; rB = cropR; rL = cropB; }

                double w = bx2 - bx1, h = by2 - by1;
                bx1 = bx1 + rL * w;
                by1 = by1 + rB * h;
                bx2 = bx2 - rR * w;
                by2 = by2 - rT * h;
            }
        }

        internal int CopyPageAsFormXObject(int pageIndex, int userRotation,
            double cropL, double cropT, double cropR, double cropB,
            Stream outStream, List<long> offs, Dictionary<int, int> objMap,
            out double bx1, out double by1, out double bx2, out double by2, out int totalRot, PdfSecurityHandler sec = null)
        {
            PageNode pn = pages[pageIndex];
            ComputePageBoxAndRot(pn, userRotation, cropL, cropT, cropR, cropB, out bx1, out by1, out bx2, out by2, out totalRot);

            byte[] contentBytes;
            PdfVal contentsVal = Resolve(pn.PageDict.Get("Contents"));
            using (MemoryStream ms = new MemoryStream())
            {
                if (contentsVal is PdfStream)
                {
                    byte[] d = DecodeStream((PdfStream)contentsVal);
                    ms.Write(d, 0, d.Length);
                }
                else if (contentsVal is PdfArray)
                {
                    PdfArray arr = (PdfArray)contentsVal;
                    for (int i = 0; i < arr.Items.Count; i++)
                    {
                        PdfStream ps = Resolve(arr.Items[i]) as PdfStream;
                        if (ps != null)
                        {
                            byte[] d = DecodeStream(ps);
                            if (ms.Length > 0) ms.WriteByte((byte)'\n');
                            ms.Write(d, 0, d.Length);
                        }
                    }
                }
                contentBytes = ms.ToArray();
            }

            PdfDict formDict = new PdfDict();
            formDict.Set("Type", new PdfName("XObject"));
            formDict.Set("Subtype", new PdfName("Form"));
            formDict.Set("FormType", new PdfInt(1));
            PdfArray bbox = new PdfArray();
            bbox.Items.Add(new PdfReal(bx1));
            bbox.Items.Add(new PdfReal(by1));
            bbox.Items.Add(new PdfReal(bx2));
            bbox.Items.Add(new PdfReal(by2));
            formDict.Set("BBox", bbox);
            PdfVal res = pn.PageDict.Get("Resources") ?? pn.InheritedResources;
            if (res != null) formDict.Set("Resources", res);

            PdfStream formStm = new PdfStream(formDict, contentBytes);
            int formId = offs.Count;
            offs.Add(0);
            Queue<int> queue = new Queue<int>();
            EnqueueRefs(formStm, objMap, offs, queue);
            WriteObj(outStream, offs, formId, formStm, objMap, sec);

            while (queue.Count > 0)
            {
                int oldId = queue.Dequeue();
                PdfVal val = GetObject(oldId);
                EnqueueRefs(val, objMap, offs, queue);
                WriteObj(outStream, offs, objMap[oldId], val, objMap, sec);
            }
            return formId;
        }

        internal int CopyPageTo(int pageIndex, int userRotation, double cropL, double cropT, double cropR, double cropB,
            PdfBuilder.PageOverlayContext overlay, string pnText, bool flattenVector,
            Stream outStream, List<long> offs, Dictionary<int, int> objMap, PdfSecurityHandler sec = null)
        {
            PageNode pn = pages[pageIndex];
            PdfDict newPage = new PdfDict();
            foreach (KeyValuePair<string, PdfVal> kv in pn.PageDict.Entries)
            {
                if (kv.Key == "Parent" || kv.Key == "StructParents" || kv.Key == "B" || kv.Key == "Thumb") continue;
                newPage.Entries.Add(kv);
            }
            newPage.Set("Type", new PdfName("Page"));
            newPage.Set("Parent", new PdfRawRef(2));
            if (!newPage.ContainsKey("MediaBox") && pn.InheritedMediaBox != null) newPage.Set("MediaBox", pn.InheritedMediaBox);
            if (!newPage.ContainsKey("CropBox") && pn.InheritedCropBox != null) newPage.Set("CropBox", pn.InheritedCropBox);
            if (!newPage.ContainsKey("Resources") && pn.InheritedResources != null) newPage.Set("Resources", pn.InheritedResources);

            double bx1, by1, bx2, by2;
            int totalRot;
            ComputePageBoxAndRot(pn, userRotation, cropL, cropT, cropR, cropB, out bx1, out by1, out bx2, out by2, out totalRot);

            if (totalRot != 0) newPage.Set("Rotate", new PdfInt(totalRot));
            else newPage.Remove("Rotate");

            if (cropL > 0 || cropT > 0 || cropR > 0 || cropB > 0)
            {
                PdfArray croppedBox = new PdfArray();
                croppedBox.Items.Add(new PdfReal(bx1));
                croppedBox.Items.Add(new PdfReal(by1));
                croppedBox.Items.Add(new PdfReal(bx2));
                croppedBox.Items.Add(new PdfReal(by2));
                newPage.Set("MediaBox", croppedBox);
                newPage.Set("CropBox", croppedBox);
            }

            bool hasPn = overlay != null && overlay.PnFontId > 0 && !string.IsNullOrEmpty(pnText) && overlay.Pn != null;
            bool hasWm = overlay != null && overlay.WmGsId > 0 && overlay.Wm != null;
            List<KeyValuePair<string, PdfVal>> flatXObjs = null;
            StringBuilder flatStream = null;
            if (flattenVector)
            {
                PdfArray annots = Resolve(newPage.Get("Annots")) as PdfArray;
                if (annots != null && annots.Items.Count > 0)
                {
                    flatXObjs = new List<KeyValuePair<string, PdfVal>>();
                    flatStream = new StringBuilder();
                    for (int i = 0; i < annots.Items.Count; i++)
                    {
                        PdfDict annot = Resolve(annots.Items[i]) as PdfDict;
                        if (annot == null) continue;
                        PdfInt flagsVal = Resolve(annot.Get("F")) as PdfInt;
                        long flags = flagsVal != null ? flagsVal.Value : 0;
                        if ((flags & 2) != 0 || (flags & 32) != 0) continue; // Hidden atau NoView

                        PdfArray rect = Resolve(annot.Get("Rect")) as PdfArray;
                        PdfDict ap = Resolve(annot.Get("AP")) as PdfDict;
                        if (rect == null || rect.Items.Count < 4 || ap == null) continue;
                        PdfVal apN = ap.Get("N");
                        PdfVal apNResolved = Resolve(apN);
                        if (apNResolved is PdfDict && !(apNResolved is PdfStream))
                        {
                            PdfName asName = Resolve(annot.Get("AS")) as PdfName;
                            if (asName != null)
                            {
                                apN = ((PdfDict)apNResolved).Get(asName.Raw);
                                apNResolved = Resolve(apN);
                            }
                        }
                        PdfStream apStm = apNResolved as PdfStream;
                        if (apStm == null) continue;

                        double rx1 = AsDouble(Resolve(rect.Items[0])), ry1 = AsDouble(Resolve(rect.Items[1]));
                        double rx2 = AsDouble(Resolve(rect.Items[2])), ry2 = AsDouble(Resolve(rect.Items[3]));
                        if (rx2 < rx1) { double t = rx1; rx1 = rx2; rx2 = t; }
                        if (ry2 < ry1) { double t = ry1; ry1 = ry2; ry2 = t; }
                        double rw = rx2 - rx1, rh = ry2 - ry1;
                        if (rw <= 0 || rh <= 0) continue;

                        double abx1 = 0, aby1 = 0, abx2 = rw, aby2 = rh;
                        PdfArray abox = Resolve(apStm.Dict.Get("BBox")) as PdfArray;
                        if (abox != null && abox.Items.Count >= 4)
                        {
                            abx1 = AsDouble(Resolve(abox.Items[0])); aby1 = AsDouble(Resolve(abox.Items[1]));
                            abx2 = AsDouble(Resolve(abox.Items[2])); aby2 = AsDouble(Resolve(abox.Items[3]));
                        }
                        double abw = Math.Max(0.001, abx2 - abx1), abh = Math.Max(0.001, aby2 - aby1);
                        double sx = rw / abw, sy = rh / abh;
                        double tx = rx1 - sx * abx1, ty = ry1 - sy * aby1;

                        string name = "GkpFl" + flatXObjs.Count;
                        flatXObjs.Add(new KeyValuePair<string, PdfVal>(name, apN));
                        flatStream.Append("q\n")
                            .Append(sx.ToString("0.####", CultureInfo.InvariantCulture)).Append(" 0 0 ")
                            .Append(sy.ToString("0.####", CultureInfo.InvariantCulture)).Append(' ')
                            .Append(tx.ToString("0.####", CultureInfo.InvariantCulture)).Append(' ')
                            .Append(ty.ToString("0.####", CultureInfo.InvariantCulture)).Append(" cm\n/")
                            .Append(name).Append(" Do\nQ\n");
                    }
                }
                newPage.Remove("Annots");
            }
            bool hasFlat = flatXObjs != null && flatXObjs.Count > 0;
            if (hasPn || hasWm || hasFlat)
            {
                PdfDict resDict = CloneDictShallow(Resolve(newPage.Get("Resources")) as PdfDict);
                if (hasFlat)
                {
                    PdfDict xobjDict = CloneDictShallow(Resolve(resDict.Get("XObject")) as PdfDict);
                    for (int i = 0; i < flatXObjs.Count; i++)
                        xobjDict.Set(flatXObjs[i].Key, flatXObjs[i].Value);
                    resDict.Set("XObject", xobjDict);
                }
                if (hasPn)
                {
                    PdfDict fontDict = CloneDictShallow(Resolve(resDict.Get("Font")) as PdfDict);
                    fontDict.Set("GkpPn", new PdfRawRef(overlay.PnFontId));
                    resDict.Set("Font", fontDict);
                }
                if (hasWm)
                {
                    PdfDict gsDict = CloneDictShallow(Resolve(resDict.Get("ExtGState")) as PdfDict);
                    gsDict.Set("GkpWmGs", new PdfRawRef(overlay.WmGsId));
                    resDict.Set("ExtGState", gsDict);
                    if (overlay.WmFontId > 0)
                    {
                        PdfDict fontDict = CloneDictShallow(Resolve(resDict.Get("Font")) as PdfDict);
                        fontDict.Set("GkpWmF", new PdfRawRef(overlay.WmFontId));
                        resDict.Set("Font", fontDict);
                    }
                    if (overlay.WmImgId > 0)
                    {
                        PdfDict xobjDict = CloneDictShallow(Resolve(resDict.Get("XObject")) as PdfDict);
                        xobjDict.Set("GkpWmImg", new PdfRawRef(overlay.WmImgId));
                        resDict.Set("XObject", xobjDict);
                    }
                }
                newPage.Set("Resources", resDict);

                StringBuilder ov = new StringBuilder();
                if (hasFlat) ov.Append(flatStream.ToString());
                if (hasWm) ov.Append(PdfBuilder.BuildWatermarkStream(bx1, by1, bx2, by2, totalRot, overlay));
                if (hasPn) ov.Append(PdfBuilder.BuildPageNumberStream(bx1, by1, bx2, by2, totalRot, pnText, overlay.Pn));
                string ovStr = ov.ToString();

                int ovContentId = offs.Count;
                offs.Add(0);
                offs[ovContentId] = outStream.Position;
                byte[] ovBytes = Encoding.ASCII.GetBytes(ovStr);
                if (sec != null) ovBytes = sec.EncryptData(ovBytes, ovContentId, 0, true);
                PdfIO.W(outStream, ovContentId + " 0 obj\n<< /Length " + ovBytes.Length + " >>\nstream\n");
                if (ovBytes.Length > 0) outStream.Write(ovBytes, 0, ovBytes.Length);
                PdfIO.W(outStream, "endstream\nendobj\n");

                PdfVal existingContents = newPage.Get("Contents");
                PdfArray newContents = new PdfArray();
                if (existingContents is PdfArray)
                {
                    PdfArray arr = (PdfArray)existingContents;
                    for (int i = 0; i < arr.Items.Count; i++) newContents.Items.Add(arr.Items[i]);
                }
                else if (existingContents != null)
                {
                    newContents.Items.Add(existingContents);
                }
                newContents.Items.Add(new PdfRawRef(ovContentId));
                newPage.Set("Contents", newContents);
            }

            int newPageId = offs.Count;
            offs.Add(0);
            Queue<int> queue = new Queue<int>();
            EnqueueRefs(newPage, objMap, offs, queue);
            WriteObj(outStream, offs, newPageId, newPage, objMap, sec);

            while (queue.Count > 0)
            {
                int oldId = queue.Dequeue();
                PdfVal val = GetObject(oldId);
                EnqueueRefs(val, objMap, offs, queue);
                WriteObj(outStream, offs, objMap[oldId], val, objMap, sec);
            }
            return newPageId;
        }

        internal void WriteDecryptedPdf(Stream outStream)
        {
            List<long> offs = new List<long>();
            offs.Add(0); // 0: free head
            offs.Add(0); // 1: Catalog
            offs.Add(0); // 2: Pages

            PdfIO.W(outStream, "%PDF-1.7\n");
            outStream.Write(new byte[] { 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A }, 0, 6);

            offs[1] = outStream.Position;
            PdfIO.W(outStream, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

            Dictionary<int, int> objMap = new Dictionary<int, int>();
            List<int> pageIds = new List<int>(pages.Count);
            for (int i = 0; i < pages.Count; i++)
                pageIds.Add(CopyPageTo(i, 0, outStream, offs, objMap));

            StringBuilder kids = new StringBuilder();
            for (int i = 0; i < pageIds.Count; i++) kids.Append(pageIds[i]).Append(" 0 R ");
            offs[2] = outStream.Position;
            PdfIO.W(outStream, "2 0 obj\n<< /Type /Pages /Count " + pageIds.Count + " /Kids [ " + kids + "] >>\nendobj\n");

            long xrefPos = outStream.Position;
            StringBuilder sb = new StringBuilder();
            sb.Append("xref\n0 ").Append(offs.Count).Append("\n");
            sb.Append("0000000000 65535 f \n");
            for (int k = 1; k < offs.Count; k++)
                sb.Append(offs[k].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            sb.Append("trailer\n<< /Size ").Append(offs.Count).Append(" /Root 1 0 R >>\nstartxref\n").Append(xrefPos).Append("\n%%EOF\n");
            PdfIO.W(outStream, sb.ToString());
        }

        internal void ExtractImages(IList<int> pageIndices, string outputDir, string baseName,
            List<string> created, ref int skipped, HashSet<int> visitedObjs, Action<int> progress)
        {
            int count = pageIndices != null ? pageIndices.Count : pages.Count;
            for (int i = 0; i < count; i++)
            {
                int pi = pageIndices != null ? pageIndices[i] : i;
                if (pi >= 0 && pi < pages.Count)
                {
                    PageNode pn = pages[pi];
                    PdfDict resDict = Resolve(pn.PageDict.Get("Resources") ?? pn.InheritedResources) as PdfDict;
                    if (resDict != null)
                        ExtractImagesFromResources(resDict, outputDir, baseName, created, ref skipped, visitedObjs);
                }
                if (progress != null) progress(i + 1);
            }
        }

        void ExtractImagesFromResources(PdfDict resDict, string outputDir, string baseName,
            List<string> created, ref int skipped, HashSet<int> visitedObjs)
        {
            PdfDict xobjDict = Resolve(resDict.Get("XObject")) as PdfDict;
            if (xobjDict == null) return;
            for (int i = 0; i < xobjDict.Entries.Count; i++)
            {
                PdfVal v = xobjDict.Entries[i].Value;
                if (v is PdfRef)
                {
                    int objNum = ((PdfRef)v).ObjNum;
                    if (!visitedObjs.Add(objNum)) continue;
                }
                PdfStream stm = Resolve(v) as PdfStream;
                if (stm == null) continue;
                PdfName sub = Resolve(stm.Dict.Get("Subtype")) as PdfName;
                if (sub == null) continue;
                if (sub.Raw == "Form")
                {
                    PdfDict formRes = Resolve(stm.Dict.Get("Resources")) as PdfDict;
                    if (formRes != null)
                        ExtractImagesFromResources(formRes, outputDir, baseName, created, ref skipped, visitedObjs);
                }
                else if (sub.Raw == "Image")
                {
                    string outFile;
                    if (TrySaveImageStream(stm, outputDir, baseName, created.Count + 1, out outFile))
                        created.Add(outFile);
                    else
                        skipped++;
                }
            }
        }

        string GetSingleFilterName(PdfStream stm)
        {
            PdfVal fv = Resolve(stm.Dict.Get("Filter"));
            if (fv is PdfName) return ((PdfName)fv).Raw;
            if (fv is PdfArray && ((PdfArray)fv).Items.Count == 1)
            {
                PdfName fn = Resolve(((PdfArray)fv).Items[0]) as PdfName;
                if (fn != null) return fn.Raw;
            }
            if (fv is PdfArray && ((PdfArray)fv).Items.Count > 1) return "__MULTI__";
            return null;
        }

        bool TrySaveImageStream(PdfStream stm, string outputDir, string baseName, int seq, out string outPath)
        {
            outPath = null;
            string filter = GetSingleFilterName(stm);
            string num = seq.ToString("D3", CultureInfo.InvariantCulture);

            if (filter == "DCTDecode")
            {
                outPath = Path.Combine(outputDir, baseName + "_" + num + ".jpg");
                File.WriteAllBytes(outPath, stm.Data);
                return true;
            }

            if (filter != null && filter != "FlateDecode") return false;

            PdfInt wVal = Resolve(stm.Dict.Get("Width")) as PdfInt;
            PdfInt hVal = Resolve(stm.Dict.Get("Height")) as PdfInt;
            if (wVal == null || hVal == null || wVal.Value <= 0 || hVal.Value <= 0) return false;
            int w = (int)wVal.Value, h = (int)hVal.Value;
            PdfInt bpcVal = Resolve(stm.Dict.Get("BitsPerComponent")) as PdfInt;
            int bpc = bpcVal != null ? (int)bpcVal.Value : 8;

            int channels = 0;
            byte[] palette = null;
            PdfVal csVal = Resolve(stm.Dict.Get("ColorSpace"));
            if (csVal is PdfName)
            {
                string cs = ((PdfName)csVal).Raw;
                if (cs == "DeviceRGB") channels = 3;
                else if (cs == "DeviceGray") channels = 1;
            }
            else if (csVal is PdfArray && ((PdfArray)csVal).Items.Count >= 2)
            {
                PdfArray csArr = (PdfArray)csVal;
                PdfName csName = Resolve(csArr.Items[0]) as PdfName;
                if (csName != null && csName.Raw == "ICCBased")
                {
                    PdfStream icc = Resolve(csArr.Items[1]) as PdfStream;
                    PdfInt nVal = icc != null ? Resolve(icc.Dict.Get("N")) as PdfInt : null;
                    if (nVal != null && (nVal.Value == 1 || nVal.Value == 3)) channels = (int)nVal.Value;
                }
                else if (csName != null && csName.Raw == "Indexed" && csArr.Items.Count >= 4)
                {
                    PdfName baseCs = Resolve(csArr.Items[1]) as PdfName;
                    if (baseCs != null && baseCs.Raw == "DeviceRGB")
                    {
                        PdfVal lookupVal = Resolve(csArr.Items[3]);
                        if (lookupVal is PdfString) palette = ((PdfString)lookupVal).GetRawDecodedBytes();
                        else if (lookupVal is PdfStream) palette = DecodeStream((PdfStream)lookupVal);
                        if (palette != null && palette.Length >= 3) channels = 1;
                    }
                }
            }

            if (channels == 0 || (bpc != 8 && !(bpc == 1 && channels == 1 && palette == null))) return false;

            byte[] raw;
            try { raw = DecodeStream(stm); }
            catch { return false; }

            byte[] alpha = null;
            PdfStream smStm = Resolve(stm.Dict.Get("SMask")) as PdfStream;
            if (smStm != null)
            {
                PdfInt sw = Resolve(smStm.Dict.Get("Width")) as PdfInt;
                PdfInt sh = Resolve(smStm.Dict.Get("Height")) as PdfInt;
                PdfInt sbpc = Resolve(smStm.Dict.Get("BitsPerComponent")) as PdfInt;
                string sf = GetSingleFilterName(smStm);
                if (sw != null && sh != null && sw.Value == w && sh.Value == h &&
                    (sbpc == null || sbpc.Value == 8) && (sf == null || sf == "FlateDecode"))
                {
                    try
                    {
                        byte[] smRaw = DecodeStream(smStm);
                        if (smRaw.Length >= w * h) alpha = smRaw;
                    }
                    catch { alpha = null; }
                }
            }

            bool hasAlpha = alpha != null;
            PixelFormat pf = hasAlpha ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb;
            int bpp = hasAlpha ? 4 : 3;

            using (Bitmap bmp = new Bitmap(w, h, pf))
            {
                BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, pf);
                try
                {
                    int stride = bd.Stride;
                    byte[] dst = new byte[stride * h];
                    if (bpc == 1)
                    {
                        int rowBytes = (w + 7) / 8;
                        for (int y = 0; y < h; y++)
                        {
                            int srcRow = y * rowBytes;
                            int dstRow = y * stride;
                            for (int x = 0; x < w; x++)
                            {
                                int sIdx = srcRow + (x >> 3);
                                byte gray = (sIdx < raw.Length && ((raw[sIdx] >> (7 - (x & 7))) & 1) != 0) ? (byte)255 : (byte)0;
                                int dIdx = dstRow + x * bpp;
                                dst[dIdx] = gray; dst[dIdx + 1] = gray; dst[dIdx + 2] = gray;
                                if (hasAlpha) dst[dIdx + 3] = alpha[y * w + x];
                            }
                        }
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                        {
                            int dstRow = y * stride;
                            for (int x = 0; x < w; x++)
                            {
                                int px = y * w + x;
                                int sIdx = px * channels;
                                byte r = 0, g = 0, b = 0;
                                if (palette != null && sIdx < raw.Length)
                                {
                                    int pIdx = raw[sIdx] * 3;
                                    if (pIdx + 2 < palette.Length) { r = palette[pIdx]; g = palette[pIdx + 1]; b = palette[pIdx + 2]; }
                                }
                                else if (channels == 3 && sIdx + 2 < raw.Length)
                                {
                                    r = raw[sIdx]; g = raw[sIdx + 1]; b = raw[sIdx + 2];
                                }
                                else if (channels == 1 && sIdx < raw.Length)
                                {
                                    r = g = b = raw[sIdx];
                                }
                                int dIdx = dstRow + x * bpp;
                                dst[dIdx] = b; dst[dIdx + 1] = g; dst[dIdx + 2] = r;
                                if (hasAlpha) dst[dIdx + 3] = alpha[px];
                            }
                        }
                    }
                    Marshal.Copy(dst, 0, bd.Scan0, dst.Length);
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }

                outPath = Path.Combine(outputDir, baseName + "_" + num + ".png");
                bmp.Save(outPath, ImageFormat.Png);
                return true;
            }
        }

        static PdfDict CloneDictShallow(PdfDict src)
        {
            PdfDict d = new PdfDict();
            if (src != null)
                for (int i = 0; i < src.Entries.Count; i++) d.Entries.Add(src.Entries[i]);
            return d;
        }

        static void WriteObj(Stream s, List<long> offs, int id, PdfVal val, Dictionary<int, int> objMap, PdfSecurityHandler sec = null)
        {
            offs[id] = s.Position;
            PdfIO.W(s, id + " 0 obj\n");
            Func<byte[], bool, byte[]> enc = sec == null ? (Func<byte[], bool, byte[]>)null : delegate(byte[] b, bool isStm) { return sec.EncryptData(b, id, 0, isStm); };
            val.WriteTo(s, delegate(int oldId) { return objMap[oldId]; }, enc);
            PdfIO.W(s, "\nendobj\n");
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

        static byte[] EncodeRotatedJpeg(Bitmap src, int rotation, double cropL, double cropT, double cropR, double cropB, int quality, bool grayscale, out int pw, out int ph, IList<RedactionRect> redactions = null)
        {
            using (Bitmap rot = ImageUtil.Rotate(src, rotation))
            using (Bitmap cropped = ImageUtil.CropNormalized(rot, cropL, cropT, cropR, cropB))
            using (Bitmap bmp = grayscale ? ImageUtil.ToGrayscale(cropped) : null)
            {
                Bitmap finalBmp = bmp ?? cropped;
                if (redactions != null && redactions.Count > 0)
                    ImageUtil.ApplyRedactions(finalBmp, redactions);
                pw = finalBmp.Width;
                ph = finalBmp.Height;
                return ImageUtil.EncodeJpeg(finalBmp, quality);
            }
        }

        static string N(double v) { return v.ToString("0.####", Inv); }

        static string EscapePdfText(string s)
        {
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' || c == '(' || c == ')') sb.Append('\\').Append(c);
                else if (c >= 32 && c <= 255) sb.Append(c);
                else sb.Append('?');
            }
            return sb.ToString();
        }

        internal static string BuildPageNumberStream(double bx1, double by1, double bx2, double by2,
            int totalRot, string text, PageNumberSettings pn)
        {
            double bw = Math.Max(1.0, bx2 - bx1), bh = Math.Max(1.0, by2 - by1);
            double visW = (totalRot == 90 || totalRot == 270) ? bh : bw;
            double visH = (totalRot == 90 || totalRot == 270) ? bw : bh;

            double fontSize = Math.Max(6.0, Math.Min(72.0, pn.FontSize));
            double charFactor = pn.FontKind == 2 ? 0.60 : 0.52;
            double textWidth = text.Length * fontSize * charFactor;
            double ascent = fontSize * 0.72, descent = -fontSize * 0.20;

            int pos = Math.Max(1, Math.Min(9, pn.Position));
            int col = ((pos - 1) % 3) + 1;
            int row = ((pos - 1) / 3) + 1;
            double mf = Math.Max(0.005, Math.Min(0.25, pn.MarginFactor));

            double leftX = mf * visW, midX = visW / 2.0, rightX = visW - mf * visW;
            double botY = mf * visH, midY = visH / 2.0, topY = visH - mf * visH;

            double x = col == 1 ? leftX : (col == 2 ? midX - textWidth / 2.0 : rightX - textWidth);
            double y = row == 1 ? (topY - ascent) : (row == 2 ? (midY - (ascent + descent) / 2.0) : botY);

            double ox = bx1 + x, oy = by1 + y;
            string tm = "1 0 0 1";
            if (totalRot == 90) { ox = bx2 - y; oy = by1 + x; tm = "0 1 -1 0"; }
            else if (totalRot == 180) { ox = bx2 - x; oy = by2 - y; tm = "-1 0 0 -1"; }
            else if (totalRot == 270) { ox = bx1 + y; oy = by2 - x; tm = "0 -1 1 0"; }

            double r = pn.TextColor.R / 255.0, g = pn.TextColor.G / 255.0, b = pn.TextColor.B / 255.0;
            return "q\nBT\n/GkpPn " + N(fontSize) + " Tf\n" + N(r) + " " + N(g) + " " + N(b) + " rg\n" +
                   tm + " " + N(ox) + " " + N(oy) + " Tm\n(" + EscapePdfText(text) + ") Tj\nET\nQ\n";
        }

        internal sealed class PageOverlayContext
        {
            public PageNumberSettings Pn;
            public int PnFontId;
            public WatermarkSettings Wm;
            public int WmGsId;
            public int WmFontId;
            public int WmImgId;
            public int WmImgW;
            public int WmImgH;
        }

        internal static string BuildWatermarkStream(double bx1, double by1, double bx2, double by2,
            int totalRot, PageOverlayContext ov)
        {
            WatermarkSettings wm = ov.Wm;
            double bw = Math.Max(1.0, bx2 - bx1), bh = Math.Max(1.0, by2 - by1);
            double visW = (totalRot == 90 || totalRot == 270) ? bh : bw;
            double visH = (totalRot == 90 || totalRot == 270) ? bw : bh;

            string visCm = "1 0 0 1 " + N(bx1) + " " + N(by1);
            if (totalRot == 90) visCm = "0 1 -1 0 " + N(bx2) + " " + N(by1);
            else if (totalRot == 180) visCm = "-1 0 0 -1 " + N(bx2) + " " + N(by2);
            else if (totalRot == 270) visCm = "0 -1 1 0 " + N(bx1) + " " + N(by2);

            double rad = wm.Rotation * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);

            StringBuilder sb = new StringBuilder();
            sb.Append("q\n").Append(visCm).Append(" cm\n/GkpWmGs gs\n");

            if (wm.IsImage && ov.WmImgId > 0 && ov.WmImgW > 0 && ov.WmImgH > 0)
            {
                double dw = Math.Max(10.0, visW * Math.Max(0.05, Math.Min(1.0, wm.ImageScale)));
                double dh = dw * ov.WmImgH / ov.WmImgW;
                double rotW = Math.Abs(dw * cos) + Math.Abs(dh * sin);
                double rotH = Math.Abs(dw * sin) + Math.Abs(dh * cos);

                if (wm.Tiled)
                {
                    double stepX = Math.Max(20.0, rotW + Math.Max(10, wm.Spacer));
                    double stepY = Math.Max(20.0, rotH + Math.Max(10, wm.Spacer));
                    int cols = Math.Min(60, (int)Math.Ceiling(visW / stepX) + 1);
                    int rows = Math.Min(60, (int)Math.Ceiling(visH / stepY) + 1);
                    for (int r = 0; r < rows; r++)
                        for (int c = 0; c < cols; c++)
                            AppendImageAt(sb, c * stepX + stepX * 0.5, r * stepY + stepY * 0.5, dw, dh, cos, sin);
                }
                else
                {
                    AppendImageAt(sb, visW / 2.0, visH / 2.0, dw, dh, cos, sin);
                }
            }
            else if (!wm.IsImage && ov.WmFontId > 0 && !string.IsNullOrWhiteSpace(wm.Text))
            {
                string txt = wm.Text.Trim();
                double fontSize = Math.Max(8.0, Math.Min(200.0, wm.FontSize));
                double charFactor = wm.FontKind == 2 ? 0.60 : 0.52;
                double tw = txt.Length * fontSize * charFactor;
                double th = fontSize;
                double cr = wm.TextColor.R / 255.0, cg = wm.TextColor.G / 255.0, cb = wm.TextColor.B / 255.0;
                string escaped = EscapePdfText(txt);

                sb.Append(N(cr)).Append(' ').Append(N(cg)).Append(' ').Append(N(cb)).Append(" rg\n");
                double rotW = Math.Abs(tw * cos) + Math.Abs(th * sin);
                double rotH = Math.Abs(tw * sin) + Math.Abs(th * cos);

                if (wm.Tiled)
                {
                    double stepX = Math.Max(30.0, rotW + Math.Max(10, wm.Spacer));
                    double stepY = Math.Max(30.0, rotH + Math.Max(10, wm.Spacer));
                    int cols = Math.Min(60, (int)Math.Ceiling(visW / stepX) + 1);
                    int rows = Math.Min(60, (int)Math.Ceiling(visH / stepY) + 1);
                    for (int r = 0; r < rows; r++)
                        for (int c = 0; c < cols; c++)
                            AppendTextAt(sb, c * stepX + stepX * 0.5, r * stepY + stepY * 0.5, tw, fontSize, cos, sin, escaped);
                }
                else
                {
                    AppendTextAt(sb, visW / 2.0, visH / 2.0, tw, fontSize, cos, sin, escaped);
                }
            }

            sb.Append("Q\n");
            return sb.ToString();
        }

        static void AppendTextAt(StringBuilder sb, double cx, double cy, double tw, double fontSize,
            double cos, double sin, string escapedText)
        {
            double lx = -tw / 2.0, ly = -fontSize * 0.35;
            double ox = cx + lx * cos - ly * sin;
            double oy = cy + lx * sin + ly * cos;
            sb.Append("BT\n/GkpWmF ").Append(N(fontSize)).Append(" Tf\n")
              .Append(N(cos)).Append(' ').Append(N(sin)).Append(' ').Append(N(-sin)).Append(' ').Append(N(cos)).Append(' ')
              .Append(N(ox)).Append(' ').Append(N(oy)).Append(" Tm\n(")
              .Append(escapedText).Append(") Tj\nET\n");
        }

        static void AppendImageAt(StringBuilder sb, double cx, double cy, double dw, double dh, double cos, double sin)
        {
            sb.Append("q\n1 0 0 1 ").Append(N(cx)).Append(' ').Append(N(cy)).Append(" cm\n")
              .Append(N(cos)).Append(' ').Append(N(sin)).Append(' ').Append(N(-sin)).Append(' ').Append(N(cos)).Append(" 0 0 cm\n")
              .Append(N(dw)).Append(" 0 0 ").Append(N(dh)).Append(' ').Append(N(-dw / 2.0)).Append(' ').Append(N(-dh / 2.0))
              .Append(" cm\n/GkpWmImg Do\nQ\n");
        }

        static int WriteJpegPage(FileStream fs, List<long> offs, byte[] jpg, int pw, int ph,
            double pageW, double pageH, double x, double y, double dw, double dh,
            PageOverlayContext overlay, string pnText, PdfSecurityHandler sec = null)
        {
            int pageId = offs.Count; offs.Add(0);
            int contentId = offs.Count; offs.Add(0);
            int imageId = offs.Count; offs.Add(0);

            bool hasPn = overlay != null && overlay.PnFontId > 0 && !string.IsNullOrEmpty(pnText) && overlay.Pn != null;
            bool hasWm = overlay != null && overlay.WmGsId > 0 && overlay.Wm != null;

            StringBuilder fontEntries = new StringBuilder();
            if (hasPn) fontEntries.Append(" /GkpPn ").Append(overlay.PnFontId).Append(" 0 R");
            if (hasWm && overlay.WmFontId > 0) fontEntries.Append(" /GkpWmF ").Append(overlay.WmFontId).Append(" 0 R");
            string fontRes = fontEntries.Length > 0 ? " /Font <<" + fontEntries + " >>" : "";
            string gsRes = hasWm ? " /ExtGState << /GkpWmGs " + overlay.WmGsId + " 0 R >>" : "";
            string wmXobj = (hasWm && overlay.WmImgId > 0) ? " /GkpWmImg " + overlay.WmImgId + " 0 R" : "";

            offs[pageId] = fs.Position;
            PdfIO.W(fs, pageId + " 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + N(pageW) + " " + N(pageH) +
                  "] /Resources << /XObject << /Im0 " + imageId + " 0 R" + wmXobj + " >>" + fontRes + gsRes + " >> /Contents " + contentId + " 0 R >>\nendobj\n");

            string content = "q " + N(dw) + " 0 0 " + N(dh) + " " + N(x) + " " + N(y) + " cm /Im0 Do Q\n";
            if (hasWm) content += BuildWatermarkStream(0, 0, pageW, pageH, 0, overlay);
            if (hasPn) content += BuildPageNumberStream(0, 0, pageW, pageH, 0, pnText, overlay.Pn);

            offs[contentId] = fs.Position;
            byte[] contBytes = Encoding.ASCII.GetBytes(content);
            if (sec != null) contBytes = sec.EncryptData(contBytes, contentId, 0, true);
            PdfIO.W(fs, contentId + " 0 obj\n<< /Length " + contBytes.Length + " >>\nstream\n");
            if (contBytes.Length > 0) fs.Write(contBytes, 0, contBytes.Length);
            PdfIO.W(fs, "endstream\nendobj\n");

            offs[imageId] = fs.Position;
            byte[] imgBytes = sec != null ? sec.EncryptData(jpg, imageId, 0, true) : jpg;
            PdfIO.W(fs, imageId + " 0 obj\n<< /Type /XObject /Subtype /Image /Width " + pw + " /Height " + ph +
                  " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + imgBytes.Length + " >>\nstream\n");
            fs.Write(imgBytes, 0, imgBytes.Length);
            PdfIO.W(fs, "\nendstream\nendobj\n");

            return pageId;
        }

        static string EncodePdfString(string s, int objId = 0, PdfSecurityHandler sec = null)
        {
            if (sec != null)
            {
                byte[] raw;
                bool asciiEnc = true;
                for (int i = 0; i < s.Length; i++) if (s[i] < 0x20 || s[i] > 0x7E) { asciiEnc = false; break; }
                if (asciiEnc)
                {
                    raw = Encoding.ASCII.GetBytes(s ?? "");
                }
                else
                {
                    byte[] u16 = Encoding.BigEndianUnicode.GetBytes(s ?? "");
                    raw = new byte[2 + u16.Length];
                    raw[0] = 0xFE; raw[1] = 0xFF;
                    Buffer.BlockCopy(u16, 0, raw, 2, u16.Length);
                }
                byte[] enc = sec.EncryptData(raw, objId, 0, false);
                return "<" + PdfSecurityHandler.ToHex(enc) + ">";
            }
            if (string.IsNullOrEmpty(s)) return "()";
            bool ascii = true;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 0x20 || c > 0x7E) { ascii = false; break; }
            }
            if (ascii)
            {
                StringBuilder sb = new StringBuilder(s.Length + 4);
                sb.Append('(');
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == '(' || c == ')' || c == '\\') sb.Append('\\');
                    sb.Append(c);
                }
                sb.Append(')');
                return sb.ToString();
            }
            byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(s);
            StringBuilder hx = new StringBuilder(6 + utf16.Length * 2);
            hx.Append("<FEFF");
            for (int i = 0; i < utf16.Length; i++) hx.Append(utf16[i].ToString("X2", Inv));
            hx.Append('>');
            return hx.ToString();
        }

        static int WriteImageAsFormXObject(FileStream fs, List<long> offs, byte[] jpg, int pw, int ph, double subW, double subH, PdfSecurityHandler sec = null)
        {
            int imgId = offs.Count;
            offs.Add(fs.Position);
            byte[] imgBytes = sec != null ? sec.EncryptData(jpg, imgId, 0, true) : jpg;
            PdfIO.W(fs, imgId + " 0 obj\n<< /Type /XObject /Subtype /Image /Width " + pw + " /Height " + ph +
                  " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + imgBytes.Length + " >>\nstream\n");
            fs.Write(imgBytes, 0, imgBytes.Length);
            PdfIO.W(fs, "\nendstream\nendobj\n");

            string body = "q\n" + N(subW) + " 0 0 " + N(subH) + " 0 0 cm\n/Im0 Do\nQ\n";
            int formId = offs.Count;
            offs.Add(fs.Position);
            byte[] bodyBytes = Encoding.ASCII.GetBytes(body);
            if (sec != null) bodyBytes = sec.EncryptData(bodyBytes, formId, 0, true);
            PdfIO.W(fs, formId + " 0 obj\n<< /Type /XObject /Subtype /Form /FormType 1 /BBox [ 0 0 " + N(subW) + " " + N(subH) +
                  " ] /Resources << /XObject << /Im0 " + imgId + " 0 R >> >> /Length " + bodyBytes.Length + " >>\nstream\n");
            if (bodyBytes.Length > 0) fs.Write(bodyBytes, 0, bodyBytes.Length);
            PdfIO.W(fs, "endstream\nendobj\n");
            return formId;
        }

        static byte[] TryRasterizePdfPage(PageSpec spec, PdfSettings st, bool hasRedact, out int pw, out int ph, out double pageW, out double pageH)
        {
            pw = 0; ph = 0; pageW = 0; pageH = 0;
            Exception renderEx = null;
            try
            {
                int renderMax = (st.FlattenPdf || hasRedact) && !st.CompressPdf ? Math.Max(st.MaxPixels, 2400) : st.MaxPixels;
                using (Bitmap raw = PdfRasterizer.TryRenderPage(spec.Path, spec.PdfPageIndex, spec.WidthPt, spec.HeightPt, renderMax, false))
                {
                    if (raw != null)
                    {
                        byte[] jpg = EncodeRotatedJpeg(raw, spec.Rotation, spec.CropLeft, spec.CropTop, spec.CropRight, spec.CropBottom, st.JpegQuality, st.Grayscale, out pw, out ph, spec.Redactions);
                        pageW = spec.WidthPt > 0 ? spec.WidthPt : (pw * 72.0 / 96.0);
                        pageH = spec.HeightPt > 0 ? spec.HeightPt : (ph * 72.0 / 96.0);
                        if (spec.Rotation == 90 || spec.Rotation == 270) { double t = pageW; pageW = pageH; pageH = t; }
                        pageW = Math.Max(1.0, pageW * (1.0 - spec.CropLeft - spec.CropRight));
                        pageH = Math.Max(1.0, pageH * (1.0 - spec.CropTop - spec.CropBottom));
                        return jpg;
                    }
                }
            }
            catch (Exception ex)
            {
                renderEx = ex;
            }
            if (hasRedact)
            {
                string detail = renderEx != null ? renderEx.Message : "renderer mengembalikan hasil kosong.";
                throw new InvalidOperationException(
                    "Gagal menerapkan redaksi pada \"" + Path.GetFileName(spec.Path) + "\" halaman " + (spec.PdfPageIndex + 1) + ": " + detail,
                    renderEx);
            }
            return null;
        }

        static void BuildMultiPageSheets(FileStream fs, List<long> offs, IList<PageSpec> pages, PdfSettings st,
            MultiPageLayoutSettings nup, PageOverlayContext overlay, PageNumberSettings pn, List<int> pageIds,
            Dictionary<string, PdfReader> pdfCache, Dictionary<string, Dictionary<int, int>> pdfObjMaps, Action<int> progress, PdfSecurityHandler sec = null)
        {
            int n = pages.Count;
            int perSheet = nup.PagesPerSheet;
            if (perSheet != 2 && perSheet != 4 && perSheet != 6 && perSheet != 9 && perSheet != 16) perSheet = 2;

            bool landscape = nup.Orientation == 2 || (nup.Orientation == 0 && (perSheet == 2 || perSheet == 6));
            double bw = st.PageMode == 1 ? 612.0 : 595.28;
            double bh = st.PageMode == 1 ? 792.0 : 841.89;
            double sheetW = landscape ? bh : bw;
            double sheetH = landscape ? bw : bh;

            int cols, rows;
            if (perSheet == 2) { cols = landscape ? 2 : 1; rows = landscape ? 1 : 2; }
            else if (perSheet == 4) { cols = 2; rows = 2; }
            else if (perSheet == 6) { cols = landscape ? 3 : 2; rows = landscape ? 2 : 3; }
            else if (perSheet == 9) { cols = 3; rows = 3; }
            else { cols = 4; rows = 4; }

            double outerM = Math.Min(st.MarginMm * 72.0 / 25.4, Math.Min(sheetW, sheetH) * 0.25);
            double gap = 8.0;
            double cellW = Math.Max(10.0, (sheetW - 2 * outerM - (cols - 1) * gap) / cols);
            double cellH = Math.Max(10.0, (sheetH - 2 * outerM - (rows - 1) * gap) / rows);

            int totalSheets = (n + perSheet - 1) / perSheet;
            int sheetIdx = 0;

            for (int start = 0; start < n; start += perSheet)
            {
                int count = Math.Min(perSheet, n - start);
                StringBuilder body = new StringBuilder();
                StringBuilder xobjs = new StringBuilder();

                for (int k = 0; k < count; k++)
                {
                    int idx = start + k;
                    PageSpec spec = pages[idx];
                    int formId = -1;
                    double bx1 = 0, by1 = 0, bx2 = 0, by2 = 0;
                    int totalRot = 0;

                    bool hasRedact = spec.Redactions != null && spec.Redactions.Count > 0;
                    if (spec.IsPdf)
                    {
                        if (st.CompressPdf || st.Grayscale || (st.FlattenPdf && st.FlattenRaster) || hasRedact)
                        {
                            int pw, ph;
                            double pwPt, phPt;
                            byte[] jpg = TryRasterizePdfPage(spec, st, hasRedact, out pw, out ph, out pwPt, out phPt);
                            if (jpg != null)
                            {
                                bx2 = pwPt; by2 = phPt;
                                formId = WriteImageAsFormXObject(fs, offs, jpg, pw, ph, pwPt, phPt, sec);
                            }
                        }
                        if (formId < 0)
                        {
                            PdfReader reader;
                            if (!pdfCache.TryGetValue(spec.Path, out reader))
                            {
                                reader = new PdfReader(spec.Path, spec.Password);
                                pdfCache[spec.Path] = reader;
                                pdfObjMaps[spec.Path] = new Dictionary<int, int>();
                            }
                            formId = reader.CopyPageAsFormXObject(spec.PdfPageIndex, spec.Rotation, spec.CropLeft, spec.CropTop, spec.CropRight, spec.CropBottom,
                                fs, offs, pdfObjMaps[spec.Path], out bx1, out by1, out bx2, out by2, out totalRot, sec);
                        }
                    }
                    else
                    {
                        int ow, oh, pw, ph;
                        byte[] jpg;
                        using (Bitmap raw = ImageUtil.Load(spec.Path, st.MaxPixels, out ow, out oh))
                            jpg = EncodeRotatedJpeg(raw, spec.Rotation, spec.CropLeft, spec.CropTop, spec.CropRight, spec.CropBottom, st.JpegQuality, st.Grayscale, out pw, out ph, spec.Redactions);
                        double scImg = 842.0 / Math.Max(pw, ph);
                        bx2 = pw * scImg; by2 = ph * scImg;
                        formId = WriteImageAsFormXObject(fs, offs, jpg, pw, ph, bx2, by2, sec);
                    }

                    string fmName = "/Fm" + k;
                    xobjs.Append(fmName).Append(' ').Append(formId).Append(" 0 R ");

                    double bwSub = Math.Max(1.0, bx2 - bx1), bhSub = Math.Max(1.0, by2 - by1);
                    double visW = (totalRot == 90 || totalRot == 270) ? bhSub : bwSub;
                    double visH = (totalRot == 90 || totalRot == 270) ? bwSub : bhSub;
                    double sc = Math.Min(cellW / visW, cellH / visH);
                    double drawW = visW * sc, drawH = visH * sc;

                    int r = k / cols, c = k % cols;
                    double cellX = outerM + c * (cellW + gap);
                    double cellY = sheetH - outerM - (r + 1) * cellH - r * gap;
                    double dx = cellX + (cellW - drawW) / 2.0;
                    double dy = cellY + (cellH - drawH) / 2.0;

                    double ma = sc, mb = 0, mc = 0, md = sc, me = dx - sc * bx1, mf = dy - sc * by1;
                    if (totalRot == 90)
                    {
                        ma = 0; mb = -sc; mc = sc; md = 0; me = dx - sc * by1; mf = dy + sc * bx2;
                    }
                    else if (totalRot == 180)
                    {
                        ma = -sc; mb = 0; mc = 0; md = -sc; me = dx + sc * bx2; mf = dy + sc * by2;
                    }
                    else if (totalRot == 270)
                    {
                        ma = 0; mb = sc; mc = -sc; md = 0; me = dx + sc * by2; mf = dy - sc * bx1;
                    }

                    body.Append("q\n")
                        .Append(N(ma)).Append(' ').Append(N(mb)).Append(' ').Append(N(mc)).Append(' ').Append(N(md)).Append(' ')
                        .Append(N(me)).Append(' ').Append(N(mf)).Append(" cm\n")
                        .Append(fmName).Append(" Do\nQ\n");

                    if (nup.AddBorder)
                    {
                        body.Append("q\n0.5 w 0.65 0.65 0.65 RG\n")
                            .Append(N(dx)).Append(' ').Append(N(dy)).Append(' ').Append(N(drawW)).Append(' ').Append(N(drawH)).Append(" re S\nQ\n");
                    }

                    if (progress != null) progress(idx + 1);
                }

                string pnText = null;
                if (pn != null)
                {
                    string fmt = string.IsNullOrEmpty(pn.Format) ? "{n}" : pn.Format;
                    pnText = fmt.Replace("{n}", (pn.StartNumber + sheetIdx).ToString(Inv))
                                .Replace("{total}", totalSheets.ToString(Inv));
                }

                bool hasPn = overlay != null && overlay.PnFontId > 0 && !string.IsNullOrEmpty(pnText) && overlay.Pn != null;
                bool hasWm = overlay != null && overlay.WmGsId > 0 && overlay.Wm != null;
                if (hasWm) body.Append(BuildWatermarkStream(0, 0, sheetW, sheetH, 0, overlay));
                if (hasPn) body.Append(BuildPageNumberStream(0, 0, sheetW, sheetH, 0, pnText, overlay.Pn));

                string bodyStr = body.ToString();
                int contId = offs.Count;
                offs.Add(fs.Position);
                byte[] bodyBytes = Encoding.ASCII.GetBytes(bodyStr);
                if (sec != null) bodyBytes = sec.EncryptData(bodyBytes, contId, 0, true);
                PdfIO.W(fs, contId + " 0 obj\n<< /Length " + bodyBytes.Length + " >>\nstream\n");
                if (bodyBytes.Length > 0) fs.Write(bodyBytes, 0, bodyBytes.Length);
                PdfIO.W(fs, "endstream\nendobj\n");

                StringBuilder res = new StringBuilder();
                res.Append("<< /XObject << ").Append(xobjs);
                if (hasWm && overlay.WmImgId > 0) res.Append("/GkpWmImg ").Append(overlay.WmImgId).Append(" 0 R ");
                res.Append(">> ");
                if (hasPn || (hasWm && overlay.WmFontId > 0))
                {
                    res.Append("/Font << ");
                    if (hasPn) res.Append("/GkpPn ").Append(overlay.PnFontId).Append(" 0 R ");
                    if (hasWm && overlay.WmFontId > 0) res.Append("/GkpWmF ").Append(overlay.WmFontId).Append(" 0 R ");
                    res.Append(">> ");
                }
                if (hasWm) res.Append("/ExtGState << /GkpWmGs ").Append(overlay.WmGsId).Append(" 0 R >> ");
                res.Append(">>");

                int pageId = offs.Count;
                offs.Add(fs.Position);
                PdfIO.W(fs, pageId + " 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + N(sheetW) + " " + N(sheetH) +
                      "] /Resources " + res + " /Contents " + contId + " 0 R >>\nendobj\n");
                pageIds.Add(pageId);
                sheetIdx++;
            }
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

                byte[] id0 = new byte[16];
                using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(id0);
                PdfSecurityHandler sec = (st.Security != null && st.Security.Enabled)
                    ? PdfSecurityHandler.CreateForEncryption(st.Security, id0)
                    : null;

                using (FileStream fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    PdfIO.W(fs, (sec != null && sec.V == 5) ? "%PDF-1.7\n" : (sec != null && sec.V == 4 ? "%PDF-1.6\n" : "%PDF-1.4\n"));
                    fs.Write(new byte[] { 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A }, 0, 6);

                    offs[1] = fs.Position;
                    PdfIO.W(fs, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

                    PageOverlayContext overlay = new PageOverlayContext();
                    PageNumberSettings pn = st.PageNumbers != null && st.PageNumbers.Enabled ? st.PageNumbers : null;
                    if (pn != null)
                    {
                        overlay.Pn = pn;
                        overlay.PnFontId = offs.Count;
                        offs.Add(0);
                        offs[overlay.PnFontId] = fs.Position;
                        string baseFont = pn.FontKind == 1 ? "Times-Roman" : (pn.FontKind == 2 ? "Courier" : "Helvetica");
                        PdfIO.W(fs, overlay.PnFontId + " 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /" + baseFont + " /Encoding /WinAnsiEncoding >>\nendobj\n");
                    }

                    WatermarkSettings wm = st.Watermark != null && st.Watermark.Enabled ? st.Watermark : null;
                    if (wm != null)
                    {
                        bool validWm = wm.IsImage
                            ? (!string.IsNullOrEmpty(wm.ImagePath) && File.Exists(wm.ImagePath))
                            : !string.IsNullOrWhiteSpace(wm.Text);
                        if (validWm)
                        {
                            overlay.Wm = wm;
                            double op = Math.Max(0.05, Math.Min(1.0, wm.Opacity));
                            overlay.WmGsId = offs.Count;
                            offs.Add(0);
                            offs[overlay.WmGsId] = fs.Position;
                            PdfIO.W(fs, overlay.WmGsId + " 0 obj\n<< /Type /ExtGState /ca " + N(op) + " /CA " + N(op) + " >>\nendobj\n");

                            if (wm.IsImage)
                            {
                                int ow, oh;
                                using (Bitmap bmp = ImageUtil.Load(wm.ImagePath, 1600, out ow, out oh))
                                {
                                    overlay.WmImgW = bmp.Width;
                                    overlay.WmImgH = bmp.Height;
                                    byte[] wmJpg = ImageUtil.EncodeJpeg(bmp, 85);
                                    overlay.WmImgId = offs.Count;
                                    offs.Add(0);
                                    offs[overlay.WmImgId] = fs.Position;
                                    byte[] wmBytes = sec != null ? sec.EncryptData(wmJpg, overlay.WmImgId, 0, true) : wmJpg;
                                    PdfIO.W(fs, overlay.WmImgId + " 0 obj\n<< /Type /XObject /Subtype /Image /Width " + bmp.Width + " /Height " + bmp.Height +
                                          " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + wmBytes.Length + " >>\nstream\n");
                                    fs.Write(wmBytes, 0, wmBytes.Length);
                                    PdfIO.W(fs, "\nendstream\nendobj\n");
                                }
                            }
                            else
                            {
                                overlay.WmFontId = offs.Count;
                                offs.Add(0);
                                offs[overlay.WmFontId] = fs.Position;
                                string baseFont = wm.FontKind == 1 ? "Times-Roman" : (wm.FontKind == 2 ? "Courier" : "Helvetica");
                                PdfIO.W(fs, overlay.WmFontId + " 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /" + baseFont + " /Encoding /WinAnsiEncoding >>\nendobj\n");
                            }
                        }
                    }

                    MultiPageLayoutSettings nup = st.MultiPageLayout != null && st.MultiPageLayout.Enabled ? st.MultiPageLayout : null;
                    if (nup != null)
                    {
                        BuildMultiPageSheets(fs, offs, pages, st, nup, overlay, pn, pageIds, pdfCache, pdfObjMaps, progress, sec);
                    }
                    else
                    for (int i = 0; i < n; i++)
                    {
                        PageSpec spec = pages[i];
                        string pnText = null;
                        if (pn != null)
                        {
                            string fmt = string.IsNullOrEmpty(pn.Format) ? "{n}" : pn.Format;
                            pnText = fmt.Replace("{n}", (pn.StartNumber + i).ToString(Inv))
                                        .Replace("{total}", n.ToString(Inv));
                        }
                        bool hasRedact = spec.Redactions != null && spec.Redactions.Count > 0;
                        if (spec.IsPdf)
                        {
                            int pid = -1;
                            if (st.CompressPdf || st.Grayscale || (st.FlattenPdf && st.FlattenRaster) || hasRedact)
                            {
                                int pw, ph;
                                double pageW, pageH;
                                byte[] jpg = TryRasterizePdfPage(spec, st, hasRedact, out pw, out ph, out pageW, out pageH);
                                if (jpg != null)
                                    pid = WriteJpegPage(fs, offs, jpg, pw, ph, pageW, pageH, 0, 0, pageW, pageH, overlay, pnText, sec);
                            }
                            if (pid < 0)
                            {
                                PdfReader reader;
                                if (!pdfCache.TryGetValue(spec.Path, out reader))
                                {
                                    reader = new PdfReader(spec.Path, spec.Password);
                                    pdfCache[spec.Path] = reader;
                                    pdfObjMaps[spec.Path] = new Dictionary<int, int>();
                                }
                                pid = reader.CopyPageTo(spec.PdfPageIndex, spec.Rotation, spec.CropLeft, spec.CropTop, spec.CropRight, spec.CropBottom, overlay, pnText, st.FlattenPdf && !st.FlattenRaster, fs, offs, pdfObjMaps[spec.Path], sec);
                            }
                            pageIds.Add(pid);
                        }
                        else
                        {
                            int ow, oh, pw, ph;
                            byte[] jpg;
                            using (Bitmap raw = ImageUtil.Load(spec.Path, st.MaxPixels, out ow, out oh))
                                jpg = EncodeRotatedJpeg(raw, spec.Rotation, spec.CropLeft, spec.CropTop, spec.CropRight, spec.CropBottom, st.JpegQuality, st.Grayscale, out pw, out ph, spec.Redactions);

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

                            pageIds.Add(WriteJpegPage(fs, offs, jpg, pw, ph, pageW, pageH, x, y, dw, dh, overlay, pnText, sec));
                        }

                        if (progress != null) progress(i + 1);
                    }

                    StringBuilder kids = new StringBuilder();
                    for (int i = 0; i < pageIds.Count; i++) kids.Append(pageIds[i]).Append(" 0 R ");
                    offs[2] = fs.Position;
                    PdfIO.W(fs, "2 0 obj\n<< /Type /Pages /Count " + pageIds.Count + " /Kids [ " + kids + "] >>\nendobj\n");

                    int infoId = offs.Count;
                    offs.Add(fs.Position);
                    StringBuilder infoSb = new StringBuilder();
                    infoSb.Append(infoId).Append(" 0 obj\n<< ");
                    PdfMetadata md = st.Metadata != null && st.Metadata.Enabled ? st.Metadata : null;
                    if (md != null)
                    {
                        if (!string.IsNullOrEmpty(md.Title)) infoSb.Append("/Title ").Append(EncodePdfString(md.Title, infoId, sec)).Append(' ');
                        if (!string.IsNullOrEmpty(md.Author)) infoSb.Append("/Author ").Append(EncodePdfString(md.Author, infoId, sec)).Append(' ');
                        if (!string.IsNullOrEmpty(md.Subject)) infoSb.Append("/Subject ").Append(EncodePdfString(md.Subject, infoId, sec)).Append(' ');
                        if (!string.IsNullOrEmpty(md.Keywords)) infoSb.Append("/Keywords ").Append(EncodePdfString(md.Keywords, infoId, sec)).Append(' ');
                    }
                    string nowDate = "D:" + DateTime.Now.ToString("yyyyMMddHHmmss", Inv);
                    infoSb.Append("/Producer ").Append(EncodePdfString("Gambar ke PDF", infoId, sec))
                          .Append(" /CreationDate ").Append(EncodePdfString(nowDate, infoId, sec))
                          .Append(" /ModDate ").Append(EncodePdfString(nowDate, infoId, sec))
                          .Append(" >>\nendobj\n");
                    PdfIO.W(fs, infoSb.ToString());

                    int encryptId = -1;
                    if (sec != null)
                    {
                        encryptId = offs.Count;
                        offs.Add(fs.Position);
                        PdfIO.W(fs, encryptId + " 0 obj\n" + sec.BuildEncryptDictString() + "\nendobj\n");
                    }

                    long xrefPos = fs.Position;
                    StringBuilder sb = new StringBuilder();
                    sb.Append("xref\n0 ").Append(offs.Count).Append("\n");
                    sb.Append("0000000000 65535 f \n");
                    for (int k = 1; k < offs.Count; k++)
                        sb.Append(offs[k].ToString("D10", Inv)).Append(" 00000 n \n");
                    sb.Append("trailer\n<< /Size ").Append(offs.Count).Append(" /Root 1 0 R /Info ").Append(infoId).Append(" 0 R");
                    if (encryptId > 0) sb.Append(" /Encrypt ").Append(encryptId).Append(" 0 R");
                    string idHex = PdfSecurityHandler.ToHex(id0);
                    sb.Append(" /ID [<").Append(idHex).Append("> <").Append(idHex).Append(">] >>\nstartxref\n").Append(xrefPos).Append("\n%%EOF\n");
                    PdfIO.W(fs, sb.ToString());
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

        static void CopyStreamToRas(Stream src, Windows.Storage.Streams.InMemoryRandomAccessStream ras)
        {
            byte[] buf = new byte[65536];
            using (Windows.Storage.Streams.DataWriter dw = new Windows.Storage.Streams.DataWriter(ras.GetOutputStreamAt(0)))
            {
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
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
            ras.Seek(0);
        }

        static PdfDocument LoadPdfDocWithPassword(ref Windows.Storage.Streams.InMemoryRandomAccessStream inRas, string path)
        {
            try
            {
                inRas.Seek(0);
                return WaitOp(PdfDocument.LoadFromStreamAsync(inRas));
            }
            catch (Exception firstEx)
            {
                string pwd = PdfPasswordCache.Get(path);
                if (pwd != null)
                {
                    try
                    {
                        inRas.Seek(0);
                        return WaitOp(PdfDocument.LoadFromStreamAsync(inRas, pwd));
                    }
                    catch { }
                }

                // Windows.Data.Pdf tidak mendukung enkripsi AES-256 (0x80048040): dekripsi lewat PdfReader.
                PdfReader reader = new PdfReader(path);
                if (!reader.IsEncrypted || reader.PageCount <= 0) throw firstEx;

                Windows.Storage.Streams.InMemoryRandomAccessStream decRas = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                try
                {
                    using (MemoryStream ms = new MemoryStream())
                    {
                        reader.WriteDecryptedPdf(ms);
                        ms.Position = 0;
                        CopyStreamToRas(ms, decRas);
                    }
                    PdfDocument doc = WaitOp(PdfDocument.LoadFromStreamAsync(decRas));
                    try { inRas.Dispose(); } catch { }
                    inRas = decRas;
                    return doc;
                }
                catch
                {
                    try { decRas.Dispose(); } catch { }
                    throw;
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
                        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            CopyStreamToRas(fs, inRas);
                        cachedDoc = LoadPdfDocWithPassword(ref inRas, path);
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

    public static class PdfSplitter
    {
        public static List<List<int>> SplitEveryN(int totalPages, int everyN)
        {
            if (totalPages <= 0) throw new ArgumentException("Tidak ada halaman untuk dipisah.");
            if (everyN < 1) throw new ArgumentException("Jumlah halaman per file minimal 1.");
            List<List<int>> groups = new List<List<int>>();
            for (int i = 0; i < totalPages; i += everyN)
            {
                List<int> g = new List<int>();
                int end = Math.Min(totalPages, i + everyN);
                for (int p = i; p < end; p++) g.Add(p);
                groups.Add(g);
            }
            return groups;
        }

        /// <summary>
        /// Mem-parse ekspresi rentang halaman (1-based) menjadi kelompok indeks 0-based.
        /// Contoh: "1-3, 4-5, 6" atau "all".
        /// </summary>
        public static List<List<int>> ParseRanges(string expr, int totalPages)
        {
            if (totalPages <= 0) throw new ArgumentException("Tidak ada halaman untuk dipisah.");
            string trimmed = (expr ?? "").Trim();
            if (trimmed.Length == 0)
                throw new ArgumentException("Masukkan rentang halaman (contoh: 1-3, 4-6).");

            if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "semua", StringComparison.OrdinalIgnoreCase))
            {
                return SplitEveryN(totalPages, 1);
            }

            List<List<int>> groups = new List<List<int>>();
            string[] parts = trimmed.Split(',');
            foreach (string rawPart in parts)
            {
                string part = rawPart.Trim();
                if (part.Length == 0)
                    throw new ArgumentException("Format rentang tidak valid (ada bagian kosong).");

                int dash = part.IndexOf('-');
                List<int> g = new List<int>();
                if (dash < 0)
                {
                    int p;
                    if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out p) ||
                        p < 1 || p > totalPages)
                    {
                        throw new ArgumentException("Nomor halaman tidak valid: \"" + part + "\" (harus 1.." + totalPages + ").");
                    }
                    g.Add(p - 1);
                }
                else
                {
                    string left = part.Substring(0, dash).Trim();
                    string right = part.Substring(dash + 1).Trim();
                    int a, b;
                    if (!int.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out a) ||
                        !int.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out b) ||
                        a < 1 || b < 1 || a > totalPages || b > totalPages || a > b)
                    {
                        throw new ArgumentException("Rentang halaman tidak valid: \"" + part + "\" (harus 1.." + totalPages + ").");
                    }
                    for (int p = a; p <= b; p++) g.Add(p - 1);
                }
                groups.Add(g);
            }
            return groups;
        }

        public static List<string> SplitToFiles(
            string outputDir,
            string baseName,
            IList<PageSpec> pages,
            IList<List<int>> groups,
            PdfSettings st,
            Action<int> progress)
        {
            if (pages == null || pages.Count == 0)
                throw new InvalidOperationException("Tidak ada halaman untuk dipisah.");
            if (groups == null || groups.Count == 0)
                throw new InvalidOperationException("Tidak ada kelompok halaman untuk disimpan.");

            string safeBase = SanitizeFileName(baseName, "Split");
            Directory.CreateDirectory(outputDir);

            List<string> created = new List<string>(groups.Count);
            int padWidth = Math.Max(1, groups.Count.ToString(CultureInfo.InvariantCulture).Length);

            for (int i = 0; i < groups.Count; i++)
            {
                List<int> idxs = groups[i];
                List<PageSpec> chunk = new List<PageSpec>(idxs.Count);
                for (int j = 0; j < idxs.Count; j++) chunk.Add(pages[idxs[j]]);

                string num = (i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(padWidth, '0');
                string outFile = Path.Combine(outputDir, safeBase + "_" + num + ".pdf");
                PdfBuilder.Build(outFile, chunk, st, null);
                created.Add(outFile);
                if (progress != null) progress(i + 1);
            }
            return created;
        }

        internal static string SanitizeFileName(string name, string fallback)
        {
            string s = (name ?? "").Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');
            return s.Length > 0 ? s : fallback;
        }
    }

    public static class PdfImageExporter
    {
        public static List<string> ExportToFiles(
            string outputDir,
            string baseName,
            IList<PageSpec> pages,
            bool useJpg,
            int dpi,
            int jpegQuality,
            Action<int> progress)
        {
            if (pages == null || pages.Count == 0)
                throw new InvalidOperationException("Tidak ada halaman untuk diekspor.");
            if (dpi < 36 || dpi > 600)
                throw new ArgumentException("DPI harus antara 36 dan 600.");

            string safeBase = PdfSplitter.SanitizeFileName(baseName, "Halaman");
            Directory.CreateDirectory(outputDir);

            string ext = useJpg ? ".jpg" : ".png";
            int padWidth = Math.Max(1, pages.Count.ToString(CultureInfo.InvariantCulture).Length);
            List<string> created = new List<string>(pages.Count);

            for (int i = 0; i < pages.Count; i++)
            {
                PageSpec spec = pages[i];
                double maxPt = Math.Max(spec.WidthPt, spec.HeightPt);
                int maxPx = maxPt > 0
                    ? Math.Max(100, (int)Math.Round(maxPt * dpi / 72.0))
                    : Math.Max(100, (int)Math.Round(11.69 * dpi));

                Bitmap raw = null;
                try
                {
                    if (spec.IsPdf)
                    {
                        raw = PdfRasterizer.TryRenderPage(spec.Path, spec.PdfPageIndex, spec.WidthPt, spec.HeightPt, maxPx, false);
                        if (raw == null)
                            throw new InvalidOperationException("Gagal merender halaman PDF ke-" + (spec.PdfPageIndex + 1) + " dari " + Path.GetFileName(spec.Path));
                    }
                    else
                    {
                        int ow, oh;
                        raw = ImageUtil.Load(spec.Path, maxPx, out ow, out oh);
                    }

                    using (Bitmap rotated = ImageUtil.Rotate(raw, spec.Rotation))
                    using (Bitmap cropped = ImageUtil.CropNormalized(rotated, spec.CropLeft, spec.CropTop, spec.CropRight, spec.CropBottom))
                    {
                        string num = (i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(padWidth, '0');
                        string outFile = Path.Combine(outputDir, safeBase + "_" + num + ext);
                        if (useJpg)
                        {
                            byte[] jpg = ImageUtil.EncodeJpeg(cropped, jpegQuality);
                            File.WriteAllBytes(outFile, jpg);
                        }
                        else
                        {
                            cropped.Save(outFile, ImageFormat.Png);
                        }
                        created.Add(outFile);
                    }
                }
                finally
                {
                    if (raw != null) raw.Dispose();
                }

                if (progress != null) progress(i + 1);
            }
            return created;
        }
    }

    public class ExtractImagesResult
    {
        public List<string> Files = new List<string>();
        public int Skipped;
    }

    public static class PdfImageExtractor
    {
        public static ExtractImagesResult ExtractFromPdfs(
            IList<KeyValuePair<string, List<int>>> pdfTargets,
            string outputDir,
            Action<int> progress)
        {
            if (pdfTargets == null || pdfTargets.Count == 0)
                throw new InvalidOperationException("Tidak ada file PDF untuk diekstrak.");

            Directory.CreateDirectory(outputDir);
            ExtractImagesResult res = new ExtractImagesResult();
            int donePages = 0;

            for (int i = 0; i < pdfTargets.Count; i++)
            {
                string pdfPath = pdfTargets[i].Key;
                List<int> pageIndices = pdfTargets[i].Value;
                string baseName = PdfSplitter.SanitizeFileName(Path.GetFileNameWithoutExtension(pdfPath), "Gambar");
                PdfReader reader = new PdfReader(pdfPath);
                HashSet<int> visited = new HashSet<int>();
                reader.ExtractImages(pageIndices, outputDir, baseName, res.Files, ref res.Skipped, visited, delegate
                {
                    donePages++;
                    if (progress != null) progress(donePages);
                });
            }
            return res;
        }
    }
}

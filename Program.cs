using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace GambarKePdf
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(args));
        }
    }

    class Item : IDisposable
    {
        public string Path;
        public int Rotation;
        public bool IsPdf;
        public int PdfPageIndex; // 0-based
        public int PdfPageCount;
        public double WidthPt;
        public double HeightPt;
        public double CropL, CropT, CropR, CropB;
        public bool HasCrop { get { return CropL > 0 || CropT > 0 || CropR > 0 || CropB > 0; } }
        public string PdfPassword;
        public List<RedactionRect> Redactions = new List<RedactionRect>();
        public Bitmap Thumb;   // thumbnail berorientasi benar, tanpa rotasi pengguna (null untuk PDF)
        public Bitmap Tile;    // ubin untuk ListView (sudah dirotasi); null = perlu dibuat ulang
        public int W, H;       // ukuran asli (px) untuk gambar

        public Item Clone()
        {
            Item cp = (Item)MemberwiseClone();
            cp.Tile = null;
            cp.Thumb = Thumb != null ? (Bitmap)Thumb.Clone() : null;
            cp.Redactions = new List<RedactionRect>(Redactions.Count);
            foreach (RedactionRect r in Redactions) cp.Redactions.Add(r.Clone());
            return cp;
        }

        public void Dispose()
        {
            if (Thumb != null) { Thumb.Dispose(); Thumb = null; }
            if (Tile != null) { Tile.Dispose(); Tile = null; }
        }
    }

    class LoadResult
    {
        public List<Item> Items = new List<Item>();
        public List<string> Failed = new List<string>();
        public int InsertAt;
    }

    class MainForm : Form
    {
        const string ReorderFormat = "GambarKePdf.Reorder";

        readonly List<Item> items = new List<Item>();
        ListView lv;
        ImageList il;
        PictureBox pic;
        Label info, hint;
        ToolStrip tools;
        ToolStripButton btnPageNum, btnWatermark, btnMetadata, btnNup, btnExtractImg, btnCompress, btnFlatten, btnSecurity, btnRedact;
        ComboBox cbPage, cbMargin, cbQuality;
        PageNumberSettings pageNumbers = new PageNumberSettings();
        WatermarkSettings watermark = new WatermarkSettings();
        PdfMetadata metadata = new PdfMetadata();
        MultiPageLayoutSettings multiPage = new MultiPageLayoutSettings();
        PdfSecuritySettings security = new PdfSecuritySettings();
        bool advCompActive;
        int advJpegQuality = 75;
        int advMaxPixels = 1800;
        bool advCompressPdf = true;
        bool advGrayscale;
        bool flattenPdf;
        bool flattenRaster = true;
        Button btnSave;
        Panel bottom;
        StatusStrip status;
        ToolStripStatusLabel lblStatus;
        ToolStripProgressBar prog;
        SplitContainer split;

        float scale = 1f;
        int tileSize;
        bool busy, refreshing;
        Bitmap previewSrc;
        string previewSrcKey;
        Bitmap previewView;
        readonly string[] startupFiles;

        int S(int v) { return (int)Math.Round(v * scale); }

        public MainForm(string[] args)
        {
            startupFiles = args;
            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
            tileSize = S(128);

            Text = "Gambar & PDF";
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(S(1000), S(640));
            MinimumSize = new Size(S(760), S(480));
            StartPosition = FormStartPosition.CenterScreen;
            AllowDrop = true;
            KeyPreview = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildUi();

            DragEnter += OnFileDragEnter;
            DragDrop += OnFileDrop;
            KeyDown += OnFormKeyDown;
            Shown += delegate
            {
                try
                {
                    split.Panel1MinSize = S(320);
                    split.Panel2MinSize = S(220);
                    split.SplitterDistance = (int)(split.Width * 0.58);
                }
                catch { }
                if (startupFiles != null && startupFiles.Length > 0) AddFiles(startupFiles, -1);
            };
            FormClosed += delegate { DisposeAll(); };
            UpdateState();
        }

        // ------------------------------------------------------------------ UI

        ToolStripButton MakeButton(string text, string tip, EventHandler click)
        {
            ToolStripButton b = new ToolStripButton(text);
            b.DisplayStyle = ToolStripItemDisplayStyle.Text;
            b.ToolTipText = tip;
            b.Padding = new Padding(S(6), S(5), S(6), S(5));
            b.Click += click;
            return b;
        }

        void BuildUi()
        {
            // ---- area utama
            split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.FixedPanel = FixedPanel.None;

            il = new ImageList();
            il.ColorDepth = ColorDepth.Depth32Bit;
            il.ImageSize = new Size(tileSize, tileSize);

            lv = new ListView();
            lv.Dock = DockStyle.Fill;
            lv.View = View.LargeIcon;
            lv.LargeImageList = il;
            lv.MultiSelect = true;
            lv.HideSelection = false;
            lv.AllowDrop = true;
            lv.BorderStyle = BorderStyle.None;
            lv.BackColor = Color.White;
            lv.SelectedIndexChanged += delegate { if (!refreshing) { UpdatePreview(); UpdateState(); } };
            lv.DoubleClick += delegate
            {
                if (busy || lv.SelectedIndices.Count == 0) return;
                Item it = items[lv.SelectedIndices[0]];
                if (it.IsPdf) { try { Process.Start(it.Path); } catch { } }
            };
            lv.ItemDrag += OnItemDrag;
            lv.DragEnter += OnFileDragEnter;
            lv.DragOver += OnListDragOver;
            lv.DragLeave += delegate { lv.InsertionMark.Index = -1; };
            lv.DragDrop += OnFileDrop;
            lv.HandleCreated += delegate
            {
                try
                {
                    int w = tileSize + S(26), h = tileSize + S(48);
                    SendMessage(lv.Handle, 0x1035, IntPtr.Zero, (IntPtr)((h << 16) | (w & 0xFFFF)));
                }
                catch { }
            };

            hint = new Label();
            hint.Dock = DockStyle.Fill;
            hint.BackColor = Color.White;
            hint.ForeColor = Color.FromArgb(120, 120, 120);
            hint.Font = new Font("Segoe UI", 12f);
            hint.TextAlign = ContentAlignment.MiddleCenter;
            hint.Text = "Seret gambar atau file PDF ke sini\r\natau klik \"Tambah File\"\r\n\r\nPDF, JPG, JPEG, PNG, BMP, GIF, TIFF";
            hint.AllowDrop = true;
            hint.DragEnter += OnFileDragEnter;
            hint.DragDrop += OnFileDrop;

            split.Panel1.Controls.Add(hint);
            split.Panel1.Controls.Add(lv);
            hint.BringToFront();

            pic = new PictureBox();
            pic.Dock = DockStyle.Fill;
            pic.SizeMode = PictureBoxSizeMode.Zoom;
            pic.BackColor = Color.FromArgb(240, 240, 240);

            info = new Label();
            info.Dock = DockStyle.Bottom;
            info.Height = S(30);
            info.TextAlign = ContentAlignment.MiddleCenter;
            info.ForeColor = Color.FromArgb(70, 70, 70);
            info.AutoEllipsis = true;

            split.Panel2.Controls.Add(pic);
            split.Panel2.Controls.Add(info);

            // ---- bilah bawah (opsi + simpan)
            bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = S(62);
            bottom.Padding = new Padding(S(12), S(10), S(12), S(10));

            btnSave = new Button();
            btnSave.Dock = DockStyle.Right;
            btnSave.Width = S(200);
            btnSave.Text = "Simpan sebagai PDF...";
            btnSave.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            btnSave.FlatStyle = FlatStyle.Flat;
            btnSave.FlatAppearance.BorderSize = 0;
            btnSave.BackColor = Color.FromArgb(0, 103, 192);
            btnSave.ForeColor = Color.White;
            btnSave.Cursor = Cursors.Hand;
            btnSave.Click += delegate { SavePdf(); };

            FlowLayoutPanel opts = new FlowLayoutPanel();
            opts.Dock = DockStyle.Fill;
            opts.WrapContents = false;
            opts.FlowDirection = FlowDirection.LeftToRight;

            cbPage = MakeCombo(new string[] { "A4 (potret/lanskap otomatis)", "Letter", "Sesuai ukuran gambar" }, 0, S(190));
            cbMargin = MakeCombo(new string[] { "Tanpa margin", "Kecil (5 mm)", "Sedang (10 mm)", "Besar (20 mm)" }, 2, S(130));
            cbQuality = MakeCombo(new string[] { "Tinggi", "Sedang", "Kecil (hemat ukuran)" }, 0, S(140));
            cbPage.SelectedIndexChanged += delegate { cbMargin.Enabled = cbPage.SelectedIndex != 2; };

            opts.Controls.Add(MakeLabel("Ukuran halaman:"));
            opts.Controls.Add(cbPage);
            opts.Controls.Add(MakeLabel("Margin:"));
            opts.Controls.Add(cbMargin);
            opts.Controls.Add(MakeLabel("Kualitas:"));
            opts.Controls.Add(cbQuality);

            bottom.Controls.Add(opts);
            bottom.Controls.Add(btnSave);

            // ---- toolbar
            tools = new ToolStrip();
            tools.GripStyle = ToolStripGripStyle.Hidden;
            tools.RenderMode = ToolStripRenderMode.System;
            tools.Padding = new Padding(S(6), S(3), S(6), S(3));
            tools.Items.Add(MakeButton("Tambah File", "Tambah gambar atau file PDF (Ctrl+O)", delegate { AddDialog(); }));
            tools.Items.Add(new ToolStripSeparator());
            tools.Items.Add(MakeButton("Putar Kiri", "Putar 90° berlawanan arah jarum jam (Ctrl+Kiri)", delegate { RotateSelected(-90); }));
            tools.Items.Add(MakeButton("Putar Kanan", "Putar 90° searah jarum jam (Ctrl+Kanan)", delegate { RotateSelected(90); }));
            tools.Items.Add(MakeButton("Potong...", "Potong tepi halaman terpilih (Crop)", delegate { CropSelected(); }));
            tools.Items.Add(new ToolStripSeparator());
            tools.Items.Add(MakeButton("Naik", "Pindah ke halaman sebelumnya (Ctrl+Atas)", delegate { MoveSelected(-1); }));
            tools.Items.Add(MakeButton("Turun", "Pindah ke halaman berikutnya (Ctrl+Bawah)", delegate { MoveSelected(1); }));
            tools.Items.Add(MakeButton("Duplikat", "Duplikat halaman terpilih (Ctrl+D)", delegate { DuplicateSelected(); }));
            tools.Items.Add(new ToolStripSeparator());
            tools.Items.Add(MakeButton("Hapus", "Hapus halaman terpilih dari daftar (Delete). File asli tidak dihapus.", delegate { DeleteSelected(); }));
            tools.Items.Add(MakeButton("Kosongkan", "Hapus semua halaman dari daftar", delegate { ClearAll(); }));
            tools.Items.Add(new ToolStripSeparator());
            tools.Items.Add(MakeButton("Pisah PDF...", "Pisah daftar halaman menjadi beberapa file PDF terpisah", delegate { SplitPdf(); }));
            tools.Items.Add(MakeButton("Ekspor Gambar...", "Ekspor halaman menjadi file gambar PNG atau JPG", delegate { ExportImages(); }));
            btnExtractImg = MakeButton("Ekstrak Gambar...", "Ekstrak gambar asli (/Subtype /Image) yang tertanam di dalam PDF", delegate { ExtractEmbeddedImages(); });
            tools.Items.Add(btnExtractImg);
            btnPageNum = MakeButton("No. Halaman...", "Atur penomoran halaman saat menyimpan PDF", delegate { ConfigurePageNumbers(); });
            tools.Items.Add(btnPageNum);
            btnWatermark = MakeButton("Watermark...", "Atur watermark teks atau gambar saat menyimpan PDF", delegate { ConfigureWatermark(); });
            tools.Items.Add(btnWatermark);
            btnMetadata = MakeButton("Metadata...", "Baca dan ubah metadata /Info PDF (Judul, Penulis, Subjek, Kata Kunci)", delegate { ConfigureMetadata(); });
            tools.Items.Add(btnMetadata);
            btnNup = MakeButton("Tata Letak N-up...", "Gabungkan beberapa halaman menjadi 1 lembar (2-up, 4-up, 6-up, 9-up, 16-up)", delegate { ConfigureMultiPageLayout(); });
            tools.Items.Add(btnNup);
            btnCompress = MakeButton("Kompresi...", "Atur kompresi lanjutan (kualitas JPEG, resolusi maks) dan mode abu-abu (Grayscale)", delegate { ConfigureCompression(); });
            tools.Items.Add(btnCompress);
            btnFlatten = MakeButton("Ratakan PDF...", "Ratakan form dan anotasi PDF menjadi konten statis atau raster (Flatten)", delegate { ConfigureFlatten(); });
            tools.Items.Add(btnFlatten);
            btnSecurity = MakeButton("Keamanan...", "Atur kata sandi buka, kata sandi izin, dan enkripsi PDF (RC4 / AES)", delegate { ConfigureSecurity(); });
            tools.Items.Add(btnSecurity);
            btnRedact = MakeButton("Redaksi...", "Tutup permanen area sensitif pada halaman terpilih (Area Redaction)", delegate { RedactSelected(); });
            tools.Items.Add(btnRedact);

            // ---- status
            status = new StatusStrip();
            lblStatus = new ToolStripStatusLabel();
            lblStatus.Spring = true;
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            prog = new ToolStripProgressBar();
            prog.Visible = false;
            prog.Width = S(180);
            status.Items.Add(lblStatus);
            status.Items.Add(prog);

            // Urutan penambahan penting untuk docking: Fill dulu.
            Controls.Add(split);
            Controls.Add(bottom);
            Controls.Add(status);
            Controls.Add(tools);
        }

        ComboBox MakeCombo(string[] entries, int selected, int width)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.Items.AddRange(entries);
            c.SelectedIndex = selected;
            c.Width = width;
            c.Margin = new Padding(0, S(3), S(14), 0);
            return c;
        }

        Label MakeLabel(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Margin = new Padding(0, S(7), S(5), 0);
            return l;
        }

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        // ------------------------------------------------------------------ keadaan

        void SetBusy(bool b)
        {
            busy = b;
            tools.Enabled = !b;
            lv.Enabled = !b;
            bottom.Enabled = !b;
            prog.Visible = b;
            UseWaitCursor = b;
            if (!b) UpdateState();
        }

        void UpdateState()
        {
            hint.Visible = items.Count == 0;
            if (items.Count == 0) lblStatus.Text = "Belum ada gambar atau PDF.";
            else
            {
                int pdfCount = 0;
                foreach (Item it in items) if (it.IsPdf) pdfCount++;
                int imgCount = items.Count - pdfCount;
                lblStatus.Text = items.Count + " halaman (" + pdfCount + " PDF, " + imgCount + " gambar).   " +
                                 "Seret item untuk mengubah urutan halaman.";
            }
            bool has = items.Count > 0;
            bool hasPdf = false;
            foreach (Item it in items) if (it.IsPdf) { hasPdf = true; break; }
            bool sel = lv.SelectedIndices.Count > 0;
            if (btnPageNum != null)
                btnPageNum.Text = pageNumbers.Enabled ? "No. Halaman (Aktif)..." : "No. Halaman...";
            if (btnWatermark != null)
                btnWatermark.Text = watermark.Enabled ? "Watermark (Aktif)..." : "Watermark...";
            if (btnMetadata != null)
                btnMetadata.Text = metadata.Enabled ? "Metadata (Aktif)..." : "Metadata...";
            if (btnNup != null)
                btnNup.Text = multiPage.Enabled ? "N-up (" + multiPage.PagesPerSheet + ")..." : "Tata Letak N-up...";
            if (btnCompress != null)
                btnCompress.Text = advCompActive ? (advGrayscale ? "Kompresi + Abu-abu..." : "Kompresi (Aktif)...") : "Kompresi...";
            if (btnFlatten != null)
                btnFlatten.Text = flattenPdf ? "Ratakan PDF (Aktif)..." : "Ratakan PDF...";
            if (btnSecurity != null)
                btnSecurity.Text = security.Enabled ? "Keamanan (Aktif)..." : "Keamanan...";
            foreach (ToolStripItem t in tools.Items)
            {
                ToolStripButton b = t as ToolStripButton;
                if (b == null || b.Text == "Tambah File") continue;
                if (b == btnExtractImg || b == btnFlatten) { b.Enabled = hasPdf; continue; }
                b.Enabled = (b.Text == "Kosongkan" || b.Text == "Pisah PDF..." || b.Text == "Ekspor Gambar..." || b == btnPageNum || b == btnWatermark || b == btnMetadata || b == btnNup || b == btnCompress || b == btnSecurity) ? has : sel;
            }
            btnSave.Enabled = has;
            btnSave.BackColor = has ? Color.FromArgb(0, 103, 192) : Color.FromArgb(160, 175, 190);
        }

        List<int> SelectedIdx()
        {
            List<int> r = new List<int>();
            foreach (int i in lv.SelectedIndices) r.Add(i);
            r.Sort();
            return r;
        }

        void RefreshList(IEnumerable<int> select)
        {
            refreshing = true;
            lv.BeginUpdate();
            try
            {
                lv.Items.Clear();
                il.Images.Clear();
                for (int i = 0; i < items.Count; i++)
                {
                    Item it = items[i];
                    if (it.Tile == null) it.Tile = MakeTile(it);
                    il.Images.Add(it.Tile);
                    string label = it.IsPdf
                        ? (i + 1) + ". " + Path.GetFileName(it.Path) + " [Hal. " + (it.PdfPageIndex + 1) + "]"
                        : (i + 1) + ". " + Path.GetFileName(it.Path);
                    ListViewItem lvi = new ListViewItem(label, i);
                    lvi.ToolTipText = it.IsPdf
                        ? it.Path + " (Halaman " + (it.PdfPageIndex + 1) + " dari " + it.PdfPageCount + ")"
                        : it.Path;
                    lv.Items.Add(lvi);
                }
                int first = -1;
                if (select != null)
                    foreach (int i in select)
                        if (i >= 0 && i < lv.Items.Count)
                        {
                            lv.Items[i].Selected = true;
                            if (first < 0) first = i;
                        }
                if (first >= 0) { lv.Items[first].Focused = true; lv.EnsureVisible(first); }
            }
            finally
            {
                lv.EndUpdate();
                refreshing = false;
            }
            UpdatePreview();
            UpdateState();
        }

        Bitmap MakeTile(Item it)
        {
            if (it.IsPdf) return MakePdfTile(it);
            using (Bitmap rot = ImageUtil.Rotate(it.Thumb, it.Rotation))
            using (Bitmap cropped = it.HasCrop ? ImageUtil.CropNormalized(rot, it.CropL, it.CropT, it.CropR, it.CropB) : null)
            {
                Bitmap src = cropped ?? rot;
                Bitmap tile = new Bitmap(tileSize, tileSize);
                using (Graphics g = Graphics.FromImage(tile))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    int pad = S(6);
                    double sc = Math.Min((tileSize - 2.0 * pad) / src.Width, (tileSize - 2.0 * pad) / src.Height);
                    int w = Math.Max(1, (int)(src.Width * sc)), h = Math.Max(1, (int)(src.Height * sc));
                    Rectangle r = new Rectangle((tileSize - w) / 2, (tileSize - h) / 2, w, h);
                    g.DrawImage(src, r);
                    using (Pen p = new Pen(Color.FromArgb(190, 190, 190)))
                        g.DrawRectangle(p, r.X, r.Y, r.Width - 1, r.Height - 1);
                }
                return tile;
            }
        }

        Bitmap MakePdfTile(Item it)
        {
            Bitmap tile = new Bitmap(tileSize, tileSize);
            double pw = it.WidthPt > 0 ? it.WidthPt : 595.28;
            double ph = it.HeightPt > 0 ? it.HeightPt : 841.89;
            if (it.Rotation == 90 || it.Rotation == 270) { double t = pw; pw = ph; ph = t; }
            if (it.HasCrop)
            {
                pw = Math.Max(10, pw * (1.0 - it.CropL - it.CropR));
                ph = Math.Max(10, ph * (1.0 - it.CropT - it.CropB));
            }

            using (Graphics g = Graphics.FromImage(tile))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int pad = S(8);
                double sc = Math.Min((tileSize - 2.0 * pad) / pw, (tileSize - 2.0 * pad) / ph);
                int w = Math.Max(S(28), (int)(pw * sc)), h = Math.Max(S(28), (int)(ph * sc));
                Rectangle r = new Rectangle((tileSize - w) / 2, (tileSize - h) / 2, w, h);

                using (SolidBrush shadow = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
                    g.FillRectangle(shadow, r.X + S(2), r.Y + S(2), r.Width, r.Height);
                g.FillRectangle(Brushes.White, r);
                using (Pen border = new Pen(Color.FromArgb(175, 175, 175)))
                    g.DrawRectangle(border, r.X, r.Y, r.Width - 1, r.Height - 1);

                int barH = Math.Min(S(20), Math.Max(S(14), r.Height / 4));
                using (SolidBrush red = new SolidBrush(Color.FromArgb(200, 45, 45)))
                    g.FillRectangle(red, r.X, r.Y, r.Width, barH);
                using (Font bf = new Font("Segoe UI", 7.5f, FontStyle.Bold))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("PDF", bf, Brushes.White, new RectangleF(r.X, r.Y, r.Width, barH), sf);

                using (Pen linePen = new Pen(Color.FromArgb(225, 228, 232), Math.Max(1, S(2))))
                {
                    int lx = r.X + S(8), rx = r.Right - S(8);
                    if (rx > lx + S(10))
                    {
                        for (int k = 0; k < 3; k++)
                        {
                            int ly = r.Y + barH + S(10) + k * S(9);
                            if (ly < r.Bottom - S(22)) g.DrawLine(linePen, lx, ly, k == 2 ? (lx + rx) / 2 : rx, ly);
                        }
                    }
                }

                using (Font pf = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                using (SolidBrush txt = new SolidBrush(Color.FromArgb(60, 65, 75)))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Far })
                    g.DrawString("Hal. " + (it.PdfPageIndex + 1), pf, txt,
                        new RectangleF(r.X + 2, r.Y + barH, r.Width - 4, r.Height - barH - S(5)), sf);
            }
            return tile;
        }

        void UpdatePreview()
        {
            if (previewView != null) { pic.Image = null; previewView.Dispose(); previewView = null; }
            if (lv.SelectedIndices.Count == 0)
            {
                info.Text = items.Count == 0 ? "" : "Pilih halaman untuk melihat pratinjau.";
                return;
            }
            int idx = lv.SelectedIndices[0];
            if (idx >= items.Count) return;
            Item it = items[idx];
            string key = it.IsPdf ? it.Path + "|" + it.PdfPageIndex : it.Path;

            try
            {
                if (previewSrc == null || previewSrcKey != key)
                {
                    if (previewSrc != null) { previewSrc.Dispose(); previewSrc = null; }
                    previewSrcKey = key;
                    if (it.IsPdf)
                    {
                        double pw0 = it.WidthPt > 0 ? it.WidthPt : 595.28;
                        double ph0 = it.HeightPt > 0 ? it.HeightPt : 841.89;
                        try { previewSrc = PdfRasterizer.TryRenderPage(it.Path, it.PdfPageIndex, pw0, ph0, 1200, true); }
                        catch { previewSrc = null; }
                    }
                    else
                    {
                        int w, h;
                        previewSrc = ImageUtil.Load(it.Path, 1400, out w, out h);
                    }
                }

                if (it.IsPdf)
                {
                    double pw = it.WidthPt > 0 ? it.WidthPt : 595.28;
                    double ph = it.HeightPt > 0 ? it.HeightPt : 841.89;
                    double rotPw = (it.Rotation == 90 || it.Rotation == 270) ? ph : pw;
                    double rotPh = (it.Rotation == 90 || it.Rotation == 270) ? pw : ph;
                    double wMm = rotPw * (1.0 - it.CropL - it.CropR) * 25.4 / 72.0;
                    double hMm = rotPh * (1.0 - it.CropT - it.CropB) * 25.4 / 72.0;
                    if (previewSrc != null)
                    {
                        using (Bitmap rot = ImageUtil.Rotate(previewSrc, it.Rotation))
                            previewView = ImageUtil.CropNormalized(rot, it.CropL, it.CropT, it.CropR, it.CropB);
                        if (it.Redactions.Count > 0) ImageUtil.ApplyRedactions(previewView, it.Redactions);
                    }
                    else
                    {
                        previewView = RenderPdfPreview(it, rotPw, rotPh, wMm, hMm);
                    }
                    pic.Image = previewView;
                    info.Text = string.Format("Halaman {0}  |  {1} (Hal. {2}/{3})  |  {4:0} x {5:0} mm  |  rotasi {6}°{7}{8}",
                        idx + 1, Path.GetFileName(it.Path), it.PdfPageIndex + 1, it.PdfPageCount, wMm, hMm, it.Rotation,
                        it.HasCrop ? "  |  crop" : "",
                        it.Redactions.Count > 0 ? "  |  redaksi (" + it.Redactions.Count + ")" : "");
                }
                else
                {
                    using (Bitmap rot = ImageUtil.Rotate(previewSrc, it.Rotation))
                        previewView = ImageUtil.CropNormalized(rot, it.CropL, it.CropT, it.CropR, it.CropB);
                    if (it.Redactions.Count > 0) ImageUtil.ApplyRedactions(previewView, it.Redactions);
                    pic.Image = previewView;
                    info.Text = string.Format("Halaman {0}  |  {1}  |  {2} x {3} px  |  rotasi {4}°{5}{6}",
                        idx + 1, Path.GetFileName(it.Path), it.W, it.H, it.Rotation,
                        it.HasCrop ? "  |  crop" : "",
                        it.Redactions.Count > 0 ? "  |  redaksi (" + it.Redactions.Count + ")" : "");
                }
            }
            catch (Exception ex)
            {
                info.Text = "Pratinjau gagal: " + ex.Message;
            }
        }

        Bitmap RenderPdfPreview(Item it, double pw, double ph, double wMm, double hMm)
        {
            int cw = Math.Max(420, pic.ClientSize.Width > 0 ? pic.ClientSize.Width : 460);
            int ch = Math.Max(420, pic.ClientSize.Height > 0 ? pic.ClientSize.Height : 520);
            Bitmap bmp = new Bitmap(cw, ch);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.FromArgb(240, 240, 240));
                int pad = S(28);
                double sc = Math.Min((cw - 2.0 * pad) / pw, (ch - 2.0 * pad) / ph);
                int w = Math.Max(120, (int)(pw * sc));
                int h = Math.Max(120, (int)(ph * sc));
                Rectangle r = new Rectangle((cw - w) / 2, (ch - h) / 2, w, h);

                using (SolidBrush sh = new SolidBrush(Color.FromArgb(35, 0, 0, 0)))
                    g.FillRectangle(sh, r.X + S(5), r.Y + S(5), r.Width, r.Height);
                g.FillRectangle(Brushes.White, r);
                using (Pen bd = new Pen(Color.FromArgb(180, 180, 180)))
                    g.DrawRectangle(bd, r.X, r.Y, r.Width - 1, r.Height - 1);

                int hdrH = S(36);
                using (SolidBrush red = new SolidBrush(Color.FromArgb(200, 45, 45)))
                    g.FillRectangle(red, r.X, r.Y, r.Width, hdrH);
                using (Font fHdr = new Font("Segoe UI", 11f, FontStyle.Bold))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("DOKUMEN PDF", fHdr, Brushes.White, new RectangleF(r.X, r.Y, r.Width, hdrH), sf);

                using (Font fBig = new Font("Segoe UI", 18f, FontStyle.Bold))
                using (Font fSub = new Font("Segoe UI", 10f))
                using (Font fTip = new Font("Segoe UI", 8.5f))
                using (SolidBrush dark = new SolidBrush(Color.FromArgb(45, 50, 60)))
                using (SolidBrush muted = new SolidBrush(Color.FromArgb(110, 115, 125)))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    int cy = r.Y + hdrH + (r.Height - hdrH) / 2;
                    g.DrawString("Halaman " + (it.PdfPageIndex + 1) + " dari " + it.PdfPageCount, fBig, dark,
                        new RectangleF(r.X + S(12), cy - S(46), r.Width - S(24), S(36)), sf);
                    g.DrawString(Path.GetFileName(it.Path), fSub, muted,
                        new RectangleF(r.X + S(12), cy - S(8), r.Width - S(24), S(26)), sf);
                    g.DrawString(string.Format("{0:0} × {1:0} mm  •  Rotasi {2}°", wMm, hMm, it.Rotation), fSub, muted,
                        new RectangleF(r.X + S(12), cy + S(22), r.Width - S(24), S(24)), sf);
                    g.DrawString("Klik ganda pada item untuk membuka PDF asli", fTip, muted,
                        new RectangleF(r.X + S(12), r.Bottom - S(34), r.Width - S(24), S(24)), sf);
                }
            }
            return bmp;
        }

        // ------------------------------------------------------------------ aksi

        void AddDialog()
        {
            if (busy) return;
            using (OpenFileDialog ofd = new OpenFileDialog())
            {
                ofd.Title = "Pilih gambar atau file PDF";
                ofd.Multiselect = true;
                ofd.Filter = "Gambar & PDF|*.pdf;*.jpg;*.jpeg;*.jpe;*.jfif;*.png;*.bmp;*.gif;*.tif;*.tiff;*.ico|File PDF (*.pdf)|*.pdf|Gambar|*.jpg;*.jpeg;*.jpe;*.jfif;*.png;*.bmp;*.gif;*.tif;*.tiff;*.ico|Semua file|*.*";
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                int at = -1;
                List<int> sel = SelectedIdx();
                if (sel.Count > 0) at = sel[sel.Count - 1] + 1; // sisipkan setelah item terpilih
                AddFiles(ofd.FileNames, at);
            }
        }

        IEnumerable<string> Expand(IEnumerable<string> paths)
        {
            foreach (string p in paths)
            {
                if (Directory.Exists(p))
                {
                    string[] files;
                    try { files = Directory.GetFiles(p); } catch { continue; }
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (string f in files) if (ImageUtil.IsSupported(f) || PdfUtil.IsPdf(f)) yield return f;
                }
                else yield return p;
            }
        }

        void RunAsync(int max, string startMsg, Func<int, string> progMsg, string errTitle,
            Func<BackgroundWorker, object> work, Action<object> done)
        {
            SetBusy(true);
            prog.Style = ProgressBarStyle.Continuous;
            prog.Minimum = 0;
            prog.Maximum = max;
            prog.Value = 0;
            lblStatus.Text = startMsg;

            BackgroundWorker bw = new BackgroundWorker();
            bw.WorkerReportsProgress = true;
            bw.DoWork += delegate(object s, DoWorkEventArgs e) { e.Result = work(bw); };
            bw.ProgressChanged += delegate(object s, ProgressChangedEventArgs e)
            {
                prog.Value = Math.Min(prog.Maximum, e.ProgressPercentage);
                lblStatus.Text = progMsg(e.ProgressPercentage);
            };
            bw.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
            {
                SetBusy(false);
                if (e.Error != null)
                {
                    MessageBox.Show(this, errTitle + ":\n" + e.Error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                done(e.Result);
            };
            bw.RunWorkerAsync();
        }

        void AddFiles(IEnumerable<string> paths, int insertAt)
        {
            if (busy) return;
            List<string> list = new List<string>(Expand(paths));
            if (list.Count == 0) return;

            int thumbMax = tileSize * 2;
            RunAsync(
                list.Count,
                "Memuat file...",
                delegate(int p) { return "Memuat file " + p + " / " + list.Count + "..."; },
                "Gagal memuat file",
                delegate(BackgroundWorker bw)
                {
                    LoadResult res = new LoadResult();
                    res.InsertAt = insertAt;
                    for (int i = 0; i < list.Count; i++)
                    {
                        string p = list[i];
                        try
                        {
                            if (PdfUtil.IsPdf(p))
                            {
                                string usedPwd = null;
                                PdfDocInfo doc = null;
                                while (true)
                                {
                                    try
                                    {
                                        doc = PdfReader.ReadInfo(p, usedPwd);
                                        break;
                                    }
                                    catch (PdfPasswordException)
                                    {
                                        bool retry = usedPwd != null;
                                        string entered = null;
                                        Invoke((MethodInvoker)delegate { entered = PromptPdfPassword(p, retry); });
                                        if (entered == null) throw new InvalidOperationException("PDF dilindungi kata sandi.");
                                        usedPwd = entered;
                                    }
                                }
                                if (doc.PageCount == 0) throw new InvalidOperationException("PDF kosong.");
                                for (int pi = 0; pi < doc.Pages.Count; pi++)
                                {
                                    PdfPageInfo pinfo = doc.Pages[pi];
                                    Item it = new Item();
                                    it.Path = p;
                                    it.IsPdf = true;
                                    it.PdfPageIndex = pinfo.PageIndex;
                                    it.PdfPageCount = doc.PageCount;
                                    it.WidthPt = pinfo.WidthPt;
                                    it.HeightPt = pinfo.HeightPt;
                                    it.PdfPassword = usedPwd;
                                    res.Items.Add(it);
                                }
                            }
                            else
                            {
                                if (!ImageUtil.IsSupported(p) && !File.Exists(p)) throw new FileNotFoundException();
                                int ow, oh;
                                Item it = new Item();
                                it.Path = p;
                                it.Thumb = ImageUtil.Load(p, thumbMax, out ow, out oh);
                                it.W = ow; it.H = oh;
                                res.Items.Add(it);
                            }
                        }
                        catch (Exception ex)
                        {
                            res.Failed.Add(Path.GetFileName(p) + " (" + ex.Message + ")");
                        }
                        bw.ReportProgress(i + 1);
                    }
                    return res;
                },
                delegate(object result)
                {
                    LoadResult res = (LoadResult)result;
                    int at = res.InsertAt < 0 || res.InsertAt > items.Count ? items.Count : res.InsertAt;
                    items.InsertRange(at, res.Items);
                    List<int> sel = new List<int>();
                    for (int i = 0; i < res.Items.Count; i++) sel.Add(at + i);
                    RefreshList(sel);
                    if (res.Failed.Count > 0)
                    {
                        StringBuilder sb = new StringBuilder("File berikut tidak dapat dibaca dan dilewati:\n\n");
                        int shown = 0;
                        foreach (string f in res.Failed)
                        {
                            if (shown++ >= 10) { sb.Append("... dan " + (res.Failed.Count - 10) + " lainnya"); break; }
                            sb.Append("• ").Append(f).Append("\n");
                        }
                        sb.Append("\nFormat yang didukung: PDF, JPG, JPEG, PNG, BMP, GIF, TIFF, ICO.");
                        MessageBox.Show(this, sb.ToString(), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                });
        }

        void RotateSelected(int delta)
        {
            if (busy) return;
            List<int> sel = SelectedIdx();
            if (sel.Count == 0) return;
            foreach (int i in sel)
            {
                Item it = items[i];
                it.Rotation = ImageUtil.NormRot(it.Rotation + delta);
                if (it.Tile != null) { it.Tile.Dispose(); it.Tile = null; }
            }
            RefreshList(sel);
        }

        void CropSelected()
        {
            if (busy) return;
            List<int> sel = SelectedIdx();
            if (sel.Count == 0) return;

            Item first = items[sel[0]];
            Bitmap baseBmp = null;
            try
            {
                if (first.IsPdf)
                {
                    double pw0 = first.WidthPt > 0 ? first.WidthPt : 595.28;
                    double ph0 = first.HeightPt > 0 ? first.HeightPt : 841.89;
                    using (Bitmap raw = PdfRasterizer.TryRenderPage(first.Path, first.PdfPageIndex, pw0, ph0, 900, false))
                    {
                        if (raw != null) baseBmp = ImageUtil.Rotate(raw, first.Rotation);
                    }
                }
                else
                {
                    int w, h;
                    using (Bitmap raw = ImageUtil.Load(first.Path, 900, out w, out h))
                        baseBmp = ImageUtil.Rotate(raw, first.Rotation);
                }

                if (baseBmp == null)
                {
                    MessageBox.Show(this, "Tidak dapat memuat pratinjau halaman untuk crop.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                double cL = first.CropL, cT = first.CropT, cR = first.CropR, cB = first.CropB;
                bool applyAll;
                if (!PromptCropOptions(baseBmp, sel.Count, items.Count, ref cL, ref cT, ref cR, ref cB, out applyAll))
                    return;

                IEnumerable<int> targets = applyAll ? AllIndices() : (IEnumerable<int>)sel;
                foreach (int i in targets)
                {
                    items[i].CropL = cL;
                    items[i].CropT = cT;
                    items[i].CropR = cR;
                    items[i].CropB = cB;
                    if (items[i].Tile != null) { items[i].Tile.Dispose(); items[i].Tile = null; }
                }
                RefreshList(sel);
            }
            finally
            {
                if (baseBmp != null) baseBmp.Dispose();
            }
        }

        IEnumerable<int> AllIndices()
        {
            for (int i = 0; i < items.Count; i++) yield return i;
        }

        bool PromptCropOptions(Bitmap baseBmp, int selCount, int totalCount,
            ref double cropL, ref double cropT, ref double cropR, ref double cropB, out bool applyAll)
        {
            applyAll = false;
            using (Form dlg = new Form())
            {
                dlg.Text = "Potong Halaman (Crop)";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(640), S(430));

                PictureBox preview = new PictureBox();
                preview.Location = new Point(S(14), S(14));
                preview.Size = new Size(S(340), S(402));
                preview.SizeMode = PictureBoxSizeMode.Zoom;
                preview.BackColor = Color.FromArgb(235, 235, 235);
                preview.BorderStyle = BorderStyle.FixedSingle;

                int rx = S(370);
                Label lblHint = new Label();
                lblHint.Text = "Potong tepi halaman (% dari sisi):";
                lblHint.Location = new Point(rx, S(16));
                lblHint.AutoSize = true;

                Func<string, int, double, NumericUpDown> makePct = delegate(string label, int y, double val)
                {
                    Label l = new Label();
                    l.Text = label;
                    l.Location = new Point(rx, y + S(3));
                    l.AutoSize = true;
                    dlg.Controls.Add(l);

                    NumericUpDown n = new NumericUpDown();
                    n.Location = new Point(rx + S(95), y);
                    n.Width = S(80);
                    n.DecimalPlaces = 1;
                    n.Increment = 1m;
                    n.Minimum = 0m;
                    n.Maximum = 45m;
                    n.Value = Math.Max(0m, Math.Min(45m, (decimal)Math.Round(val * 100.0, 1)));
                    dlg.Controls.Add(n);
                    return n;
                };

                NumericUpDown numL = makePct("Kiri (%):", S(46), cropL);
                NumericUpDown numT = makePct("Atas (%):", S(78), cropT);
                NumericUpDown numR = makePct("Kanan (%):", S(110), cropR);
                NumericUpDown numB = makePct("Bawah (%):", S(142), cropB);

                Button btnAuto = new Button();
                btnAuto.Text = "Auto-Crop Margin Putih";
                btnAuto.Location = new Point(rx, S(182));
                btnAuto.Size = new Size(S(250), S(28));

                Button btnReset = new Button();
                btnReset.Text = "Reset (0%)";
                btnReset.Location = new Point(rx, S(216));
                btnReset.Size = new Size(S(250), S(28));

                RadioButton rbSel = new RadioButton();
                rbSel.Text = "Halaman terpilih (" + selCount + ")";
                rbSel.Location = new Point(rx, S(262));
                rbSel.AutoSize = true;
                rbSel.Checked = true;

                RadioButton rbAll = new RadioButton();
                rbAll.Text = "Semua halaman (" + totalCount + ")";
                rbAll.Location = new Point(rx, S(288));
                rbAll.AutoSize = true;
                rbAll.Enabled = totalCount > 1;

                Button btnOk = new Button();
                btnOk.Text = "Terapkan";
                btnOk.Location = new Point(rx + S(82), S(384));
                btnOk.Size = new Size(S(82), S(30));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(rx + S(170), S(384));
                btnCancel.Size = new Size(S(80), S(30));

                Bitmap overlayBmp = null;
                Action redraw = delegate
                {
                    double l = (double)numL.Value / 100.0;
                    double t = (double)numT.Value / 100.0;
                    double r = (double)numR.Value / 100.0;
                    double b = (double)numB.Value / 100.0;

                    Bitmap next = new Bitmap(baseBmp);
                    using (Graphics g = Graphics.FromImage(next))
                    using (SolidBrush dim = new SolidBrush(Color.FromArgb(140, 20, 20, 20)))
                    using (Pen frame = new Pen(Color.FromArgb(0, 120, 215), Math.Max(2f, baseBmp.Width / 200f)))
                    {
                        int x1 = (int)Math.Round(l * next.Width);
                        int y1 = (int)Math.Round(t * next.Height);
                        int x2 = next.Width - (int)Math.Round(r * next.Width);
                        int y2 = next.Height - (int)Math.Round(b * next.Height);
                        if (x2 < x1 + 4) x2 = Math.Min(next.Width, x1 + 4);
                        if (y2 < y1 + 4) y2 = Math.Min(next.Height, y1 + 4);

                        if (y1 > 0) g.FillRectangle(dim, 0, 0, next.Width, y1);
                        if (y2 < next.Height) g.FillRectangle(dim, 0, y2, next.Width, next.Height - y2);
                        if (x1 > 0) g.FillRectangle(dim, 0, y1, x1, y2 - y1);
                        if (x2 < next.Width) g.FillRectangle(dim, x2, y1, next.Width - x2, y2 - y1);
                        g.DrawRectangle(frame, x1, y1, Math.Max(1, x2 - x1 - 1), Math.Max(1, y2 - y1 - 1));
                    }
                    preview.Image = next;
                    if (overlayBmp != null) overlayBmp.Dispose();
                    overlayBmp = next;
                };

                EventHandler onChanged = delegate { redraw(); };
                numL.ValueChanged += onChanged;
                numT.ValueChanged += onChanged;
                numR.ValueChanged += onChanged;
                numB.ValueChanged += onChanged;

                btnAuto.Click += delegate
                {
                    double l, t, r, b;
                    ImageUtil.DetectContentBounds(baseBmp, out l, out t, out r, out b);
                    numL.Value = Math.Max(0m, Math.Min(45m, (decimal)Math.Round(l * 100.0, 1)));
                    numT.Value = Math.Max(0m, Math.Min(45m, (decimal)Math.Round(t * 100.0, 1)));
                    numR.Value = Math.Max(0m, Math.Min(45m, (decimal)Math.Round(r * 100.0, 1)));
                    numB.Value = Math.Max(0m, Math.Min(45m, (decimal)Math.Round(b * 100.0, 1)));
                };

                btnReset.Click += delegate
                {
                    numL.Value = 0m; numT.Value = 0m; numR.Value = 0m; numB.Value = 0m;
                };

                btnOk.Click += delegate
                {
                    if ((double)(numL.Value + numR.Value) >= 90.0 || (double)(numT.Value + numB.Value) >= 90.0)
                    {
                        MessageBox.Show(dlg, "Total potongan Kiri+Kanan atau Atas+Bawah tidak boleh melebihi 90%.",
                            Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[]
                {
                    preview, lblHint, btnAuto, btnReset, rbSel, rbAll, btnOk, btnCancel
                });
                dlg.FormClosed += delegate
                {
                    preview.Image = null;
                    if (overlayBmp != null) { overlayBmp.Dispose(); overlayBmp = null; }
                };

                redraw();
                if (dlg.ShowDialog(this) != DialogResult.OK) return false;

                cropL = (double)numL.Value / 100.0;
                cropT = (double)numT.Value / 100.0;
                cropR = (double)numR.Value / 100.0;
                cropB = (double)numB.Value / 100.0;
                applyAll = rbAll.Checked;
                return true;
            }
        }

        void MoveSelected(int dir)
        {
            if (busy) return;
            List<int> sel = SelectedIdx();
            if (sel.Count == 0) return;
            int n = items.Count;
            bool[] flag = new bool[n];
            foreach (int i in sel) flag[i] = true;
            if (dir < 0)
            {
                for (int i = 1; i < n; i++)
                    if (flag[i] && !flag[i - 1]) { Swap(i, i - 1, flag); }
            }
            else
            {
                for (int i = n - 2; i >= 0; i--)
                    if (flag[i] && !flag[i + 1]) { Swap(i, i + 1, flag); }
            }
            List<int> newSel = new List<int>();
            for (int i = 0; i < n; i++) if (flag[i]) newSel.Add(i);
            RefreshList(newSel);
        }

        void Swap(int a, int b, bool[] flag)
        {
            Item t = items[a]; items[a] = items[b]; items[b] = t;
            bool f = flag[a]; flag[a] = flag[b]; flag[b] = f;
        }

        void DuplicateSelected()
        {
            if (busy) return;
            List<int> sel = SelectedIdx();
            if (sel.Count == 0) return;
            int at = sel[sel.Count - 1] + 1;
            List<Item> copies = new List<Item>();
            foreach (int i in sel) copies.Add(items[i].Clone());
            items.InsertRange(at, copies);
            List<int> newSel = new List<int>();
            for (int i = 0; i < copies.Count; i++) newSel.Add(at + i);
            RefreshList(newSel);
        }

        void DeleteSelected()
        {
            if (busy) return;
            List<int> sel = SelectedIdx();
            if (sel.Count == 0) return;
            for (int k = sel.Count - 1; k >= 0; k--)
            {
                items[sel[k]].Dispose();
                items.RemoveAt(sel[k]);
            }
            int next = Math.Min(sel[0], items.Count - 1);
            RefreshList(next >= 0 ? new int[] { next } : new int[0]);
        }

        void ClearAll()
        {
            if (busy || items.Count == 0) return;
            if (MessageBox.Show(this, "Hapus semua " + items.Count + " gambar dari daftar?\n(File asli tidak dihapus.)",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (Item it in items) it.Dispose();
            items.Clear();
            RefreshList(null);
        }

        static PageSpec PageSpecFromItem(Item it)
        {
            PageSpec ps = new PageSpec();
            ps.Path = it.Path;
            ps.Rotation = it.Rotation;
            ps.IsPdf = it.IsPdf;
            ps.PdfPageIndex = it.PdfPageIndex;
            ps.WidthPt = it.WidthPt;
            ps.HeightPt = it.HeightPt;
            ps.CropLeft = it.CropL;
            ps.CropTop = it.CropT;
            ps.CropRight = it.CropR;
            ps.CropBottom = it.CropB;
            ps.Password = it.PdfPassword;
            if (it.Redactions != null && it.Redactions.Count > 0)
            {
                ps.Redactions = new List<RedactionRect>(it.Redactions.Count);
                foreach (RedactionRect r in it.Redactions) ps.Redactions.Add(r.Clone());
            }
            return ps;
        }

        void BuildPageSpecsAndSettings(out List<PageSpec> pages, out PdfSettings st)
        {
            pages = new List<PageSpec>(items.Count);
            foreach (Item it in items) pages.Add(PageSpecFromItem(it));
            st = new PdfSettings();
            st.PageMode = cbPage.SelectedIndex;
            st.MarginMm = new int[] { 0, 5, 10, 20 }[cbMargin.SelectedIndex];
            int q = cbQuality.SelectedIndex;
            if (advCompActive)
            {
                st.JpegQuality = advJpegQuality;
                st.MaxPixels = advMaxPixels;
                st.CompressPdf = advCompressPdf;
                st.Grayscale = advGrayscale;
            }
            else
            {
                st.JpegQuality = q == 0 ? 90 : (q == 1 ? 75 : 55);
                st.MaxPixels = q == 0 ? 3200 : (q == 1 ? 1800 : 1200);
                st.CompressPdf = q > 0;
            }
            st.PageNumbers = pageNumbers.Enabled ? pageNumbers : null;
            st.Watermark = watermark.Enabled ? watermark : null;
            st.Metadata = metadata.Enabled ? metadata : null;
            st.MultiPageLayout = multiPage.Enabled ? multiPage : null;
            st.FlattenPdf = flattenPdf;
            st.FlattenRaster = flattenRaster;
            st.Security = security.Enabled ? security : null;
        }

        void ConfigurePageNumbers()
        {
            if (busy) return;
            using (Form dlg = new Form())
            {
                dlg.Text = "Nomor Halaman PDF";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(410), S(320));

                CheckBox chkEnable = new CheckBox();
                chkEnable.Text = "Tambahkan nomor halaman saat menyimpan PDF";
                chkEnable.Location = new Point(S(16), S(16));
                chkEnable.AutoSize = true;
                chkEnable.Checked = pageNumbers.Enabled;

                Func<string, int, Label> addLbl = delegate(string txt, int y)
                {
                    Label l = new Label();
                    l.Text = txt;
                    l.Location = new Point(S(16), y + S(3));
                    l.AutoSize = true;
                    dlg.Controls.Add(l);
                    return l;
                };

                addLbl("Posisi:", S(50));
                ComboBox cbPos = new ComboBox();
                cbPos.DropDownStyle = ComboBoxStyle.DropDownList;
                cbPos.Items.AddRange(new string[] {
                    "Kiri Atas", "Tengah Atas", "Kanan Atas",
                    "Tengah Kiri", "Tengah Halaman", "Tengah Kanan",
                    "Kiri Bawah", "Tengah Bawah", "Kanan Bawah"
                });
                cbPos.SelectedIndex = Math.Max(0, Math.Min(8, pageNumbers.Position - 1));
                cbPos.Location = new Point(S(145), S(47));
                cbPos.Width = S(245);

                addLbl("Format teks:", S(84));
                ComboBox cbFmt = new ComboBox();
                cbFmt.DropDownStyle = ComboBoxStyle.DropDown;
                cbFmt.Items.AddRange(new string[] { "{n}", "Hal. {n}", "{n} / {total}", "Halaman {n} dari {total}" });
                cbFmt.Text = string.IsNullOrEmpty(pageNumbers.Format) ? "{n}" : pageNumbers.Format;
                cbFmt.Location = new Point(S(145), S(81));
                cbFmt.Width = S(245);

                addLbl("Mulai nomor:", S(118));
                NumericUpDown numStart = new NumericUpDown();
                numStart.Location = new Point(S(145), S(116));
                numStart.Width = S(85);
                numStart.Minimum = 1;
                numStart.Maximum = 9999;
                numStart.Value = Math.Max(1, Math.Min(9999, pageNumbers.StartNumber));

                addLbl("Font & Ukuran:", S(152));
                ComboBox cbFont = new ComboBox();
                cbFont.DropDownStyle = ComboBoxStyle.DropDownList;
                cbFont.Items.AddRange(new string[] { "Helvetica", "Times-Roman", "Courier" });
                cbFont.SelectedIndex = Math.Max(0, Math.Min(2, pageNumbers.FontKind));
                cbFont.Location = new Point(S(145), S(149));
                cbFont.Width = S(160);

                NumericUpDown numSize = new NumericUpDown();
                numSize.Location = new Point(S(312), S(149));
                numSize.Width = S(78);
                numSize.Minimum = 6;
                numSize.Maximum = 72;
                numSize.Value = Math.Max(6, Math.Min(72, (decimal)pageNumbers.FontSize));

                addLbl("Margin tepi:", S(186));
                ComboBox cbMgn = new ComboBox();
                cbMgn.DropDownStyle = ComboBoxStyle.DropDownList;
                cbMgn.Items.AddRange(new string[] { "Kecil", "Sedang", "Besar" });
                cbMgn.SelectedIndex = pageNumbers.MarginFactor <= 0.025 ? 0 : (pageNumbers.MarginFactor >= 0.045 ? 2 : 1);
                cbMgn.Location = new Point(S(145), S(183));
                cbMgn.Width = S(120);

                addLbl("Warna teks:", S(220));
                Color pickedColor = pageNumbers.TextColor;
                Button btnColor = new Button();
                btnColor.Text = "Pilih Warna...";
                btnColor.Location = new Point(S(145), S(217));
                btnColor.Size = new Size(S(110), S(26));
                Panel pnlColor = new Panel();
                pnlColor.Location = new Point(S(262), S(218));
                pnlColor.Size = new Size(S(24), S(24));
                pnlColor.BorderStyle = BorderStyle.FixedSingle;
                pnlColor.BackColor = pickedColor;
                btnColor.Click += delegate
                {
                    using (ColorDialog cd = new ColorDialog())
                    {
                        cd.Color = pickedColor;
                        if (cd.ShowDialog(dlg) == DialogResult.OK)
                        {
                            pickedColor = cd.Color;
                            pnlColor.BackColor = pickedColor;
                        }
                    }
                };

                Button btnOk = new Button();
                btnOk.Text = "Simpan";
                btnOk.DialogResult = DialogResult.OK;
                btnOk.Location = new Point(S(224), S(274));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(310), S(274));
                btnCancel.Size = new Size(S(80), S(28));

                Action syncEnabled = delegate
                {
                    bool on = chkEnable.Checked;
                    cbPos.Enabled = on; cbFmt.Enabled = on; numStart.Enabled = on;
                    cbFont.Enabled = on; numSize.Enabled = on; cbMgn.Enabled = on;
                    btnColor.Enabled = on;
                };
                chkEnable.CheckedChanged += delegate { syncEnabled(); };
                syncEnabled();

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[]
                {
                    chkEnable, cbPos, cbFmt, numStart, cbFont, numSize, cbMgn,
                    btnColor, pnlColor, btnOk, btnCancel
                });

                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                pageNumbers.Enabled = chkEnable.Checked;
                pageNumbers.Position = cbPos.SelectedIndex + 1;
                pageNumbers.Format = string.IsNullOrWhiteSpace(cbFmt.Text) ? "{n}" : cbFmt.Text;
                pageNumbers.StartNumber = (int)numStart.Value;
                pageNumbers.FontKind = cbFont.SelectedIndex;
                pageNumbers.FontSize = (double)numSize.Value;
                pageNumbers.MarginFactor = new double[] { 0.02, 0.035, 0.05 }[cbMgn.SelectedIndex];
                pageNumbers.TextColor = pickedColor;
                UpdateState();
            }
        }

        void ConfigureWatermark()
        {
            if (busy) return;
            using (Form dlg = new Form())
            {
                dlg.Text = "Watermark PDF";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(435), S(380));

                CheckBox chkEnable = new CheckBox();
                chkEnable.Text = "Tambahkan watermark saat menyimpan PDF";
                chkEnable.Location = new Point(S(16), S(16));
                chkEnable.AutoSize = true;
                chkEnable.Checked = watermark.Enabled;

                RadioButton rbText = new RadioButton();
                rbText.Text = "Teks";
                rbText.Location = new Point(S(16), S(46));
                rbText.AutoSize = true;
                rbText.Checked = !watermark.IsImage;

                RadioButton rbImage = new RadioButton();
                rbImage.Text = "Gambar";
                rbImage.Location = new Point(S(95), S(46));
                rbImage.AutoSize = true;
                rbImage.Checked = watermark.IsImage;

                Func<string, int, Label> addLbl = delegate(string txt, int y)
                {
                    Label l = new Label();
                    l.Text = txt;
                    l.Location = new Point(S(16), y + S(3));
                    l.AutoSize = true;
                    dlg.Controls.Add(l);
                    return l;
                };

                addLbl("Teks watermark:", S(78));
                TextBox txtWm = new TextBox();
                txtWm.Location = new Point(S(145), S(75));
                txtWm.Width = S(270);
                txtWm.Text = string.IsNullOrEmpty(watermark.Text) ? "RAHASIA" : watermark.Text;

                addLbl("Font & Ukuran:", S(112));
                ComboBox cbFont = new ComboBox();
                cbFont.DropDownStyle = ComboBoxStyle.DropDownList;
                cbFont.Items.AddRange(new string[] { "Helvetica", "Times-Roman", "Courier" });
                cbFont.SelectedIndex = Math.Max(0, Math.Min(2, watermark.FontKind));
                cbFont.Location = new Point(S(145), S(109));
                cbFont.Width = S(180);

                NumericUpDown numSize = new NumericUpDown();
                numSize.Location = new Point(S(332), S(109));
                numSize.Width = S(83);
                numSize.Minimum = 8;
                numSize.Maximum = 200;
                numSize.Value = Math.Max(8, Math.Min(200, (decimal)watermark.FontSize));

                addLbl("File gambar:", S(146));
                TextBox txtImg = new TextBox();
                txtImg.Location = new Point(S(145), S(143));
                txtImg.Width = S(180);
                txtImg.ReadOnly = true;
                txtImg.Text = watermark.ImagePath ?? "";

                Button btnBrowseImg = new Button();
                btnBrowseImg.Text = "Pilih...";
                btnBrowseImg.Location = new Point(S(332), S(142));
                btnBrowseImg.Size = new Size(S(83), S(24));
                btnBrowseImg.Click += delegate
                {
                    using (OpenFileDialog ofd = new OpenFileDialog())
                    {
                        ofd.Title = "Pilih Gambar Watermark";
                        ofd.Filter = "Gambar|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|Semua file|*.*";
                        if (ofd.ShowDialog(dlg) == DialogResult.OK) txtImg.Text = ofd.FileName;
                    }
                };

                addLbl("Skala gambar (%):", S(180));
                NumericUpDown numScale = new NumericUpDown();
                numScale.Location = new Point(S(145), S(178));
                numScale.Width = S(85);
                numScale.Minimum = 5;
                numScale.Maximum = 100;
                numScale.Value = Math.Max(5, Math.Min(100, (decimal)Math.Round(watermark.ImageScale * 100.0)));

                addLbl("Rotasi & Opasitas:", S(214));
                NumericUpDown numRot = new NumericUpDown();
                numRot.Location = new Point(S(145), S(212));
                numRot.Width = S(75);
                numRot.Minimum = -180;
                numRot.Maximum = 180;
                numRot.Value = Math.Max(-180, Math.Min(180, (decimal)Math.Round(watermark.Rotation)));

                Label lblDeg = new Label();
                lblDeg.Text = "°   Opasitas (%):";
                lblDeg.Location = new Point(S(224), S(215));
                lblDeg.AutoSize = true;

                NumericUpDown numOp = new NumericUpDown();
                numOp.Location = new Point(S(332), S(212));
                numOp.Width = S(83);
                numOp.Minimum = 5;
                numOp.Maximum = 100;
                numOp.Value = Math.Max(5, Math.Min(100, (decimal)Math.Round(watermark.Opacity * 100.0)));

                CheckBox chkTile = new CheckBox();
                chkTile.Text = "Ulangi (Grid)  —  Jarak (pt):";
                chkTile.Location = new Point(S(16), S(250));
                chkTile.AutoSize = true;
                chkTile.Checked = watermark.Tiled;

                NumericUpDown numSpacer = new NumericUpDown();
                numSpacer.Location = new Point(S(215), S(248));
                numSpacer.Width = S(80);
                numSpacer.Minimum = 10;
                numSpacer.Maximum = 400;
                numSpacer.Value = Math.Max(10, Math.Min(400, watermark.Spacer));

                addLbl("Warna teks:", S(286));
                Color pickedColor = watermark.TextColor;
                Button btnColor = new Button();
                btnColor.Text = "Pilih Warna...";
                btnColor.Location = new Point(S(145), S(283));
                btnColor.Size = new Size(S(110), S(26));
                Panel pnlColor = new Panel();
                pnlColor.Location = new Point(S(262), S(284));
                pnlColor.Size = new Size(S(24), S(24));
                pnlColor.BorderStyle = BorderStyle.FixedSingle;
                pnlColor.BackColor = pickedColor;
                btnColor.Click += delegate
                {
                    using (ColorDialog cd = new ColorDialog())
                    {
                        cd.Color = pickedColor;
                        if (cd.ShowDialog(dlg) == DialogResult.OK)
                        {
                            pickedColor = cd.Color;
                            pnlColor.BackColor = pickedColor;
                        }
                    }
                };

                Button btnOk = new Button();
                btnOk.Text = "Simpan";
                btnOk.Location = new Point(S(249), S(334));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(335), S(334));
                btnCancel.Size = new Size(S(80), S(28));

                Action syncEnabled = delegate
                {
                    bool on = chkEnable.Checked;
                    bool isImg = rbImage.Checked;
                    rbText.Enabled = on; rbImage.Enabled = on;
                    txtWm.Enabled = on && !isImg;
                    cbFont.Enabled = on && !isImg;
                    numSize.Enabled = on && !isImg;
                    btnColor.Enabled = on && !isImg;
                    txtImg.Enabled = on && isImg;
                    btnBrowseImg.Enabled = on && isImg;
                    numScale.Enabled = on && isImg;
                    numRot.Enabled = on;
                    numOp.Enabled = on;
                    chkTile.Enabled = on;
                    numSpacer.Enabled = on && chkTile.Checked;
                };
                chkEnable.CheckedChanged += delegate { syncEnabled(); };
                rbText.CheckedChanged += delegate { syncEnabled(); };
                rbImage.CheckedChanged += delegate { syncEnabled(); };
                chkTile.CheckedChanged += delegate { syncEnabled(); };
                syncEnabled();

                btnOk.Click += delegate
                {
                    if (chkEnable.Checked)
                    {
                        if (rbImage.Checked && (string.IsNullOrWhiteSpace(txtImg.Text) || !File.Exists(txtImg.Text)))
                        {
                            MessageBox.Show(dlg, "Pilih file gambar watermark yang valid.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                        if (!rbImage.Checked && string.IsNullOrWhiteSpace(txtWm.Text))
                        {
                            MessageBox.Show(dlg, "Masukkan teks watermark.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                    }
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[]
                {
                    chkEnable, rbText, rbImage, txtWm, cbFont, numSize,
                    txtImg, btnBrowseImg, numScale, numRot, lblDeg, numOp,
                    chkTile, numSpacer, btnColor, pnlColor, btnOk, btnCancel
                });

                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                watermark.Enabled = chkEnable.Checked;
                watermark.IsImage = rbImage.Checked;
                watermark.Text = txtWm.Text;
                watermark.FontKind = cbFont.SelectedIndex;
                watermark.FontSize = (double)numSize.Value;
                watermark.ImagePath = txtImg.Text;
                watermark.ImageScale = (double)numScale.Value / 100.0;
                watermark.Rotation = (double)numRot.Value;
                watermark.Opacity = (double)numOp.Value / 100.0;
                watermark.Tiled = chkTile.Checked;
                watermark.Spacer = (int)numSpacer.Value;
                watermark.TextColor = pickedColor;
                UpdateState();
            }
        }

        string FindTargetPdfPath()
        {
            foreach (int idx in SelectedIdx())
                if (items[idx].IsPdf) return items[idx].Path;
            foreach (Item it in items)
                if (it.IsPdf) return it.Path;
            return null;
        }

        void ConfigureMetadata()
        {
            if (busy) return;
            using (Form dlg = new Form())
            {
                dlg.Text = "Metadata & Info PDF";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(435), S(305));

                CheckBox chkEnable = new CheckBox();
                chkEnable.Text = "Sertakan metadata /Info saat menyimpan PDF";
                chkEnable.Location = new Point(S(16), S(16));
                chkEnable.AutoSize = true;
                chkEnable.Checked = metadata.Enabled;

                Func<string, int, Label> addLbl = delegate(string txt, int y)
                {
                    Label l = new Label();
                    l.Text = txt;
                    l.Location = new Point(S(16), y + S(3));
                    l.AutoSize = true;
                    dlg.Controls.Add(l);
                    return l;
                };

                addLbl("Judul (Title):", S(50));
                TextBox txtTitle = new TextBox();
                txtTitle.Location = new Point(S(145), S(47));
                txtTitle.Width = S(270);
                txtTitle.Text = metadata.Title ?? "";

                addLbl("Penulis (Author):", S(84));
                TextBox txtAuthor = new TextBox();
                txtAuthor.Location = new Point(S(145), S(81));
                txtAuthor.Width = S(270);
                txtAuthor.Text = metadata.Author ?? "";

                addLbl("Subjek (Subject):", S(118));
                TextBox txtSubject = new TextBox();
                txtSubject.Location = new Point(S(145), S(115));
                txtSubject.Width = S(270);
                txtSubject.Text = metadata.Subject ?? "";

                addLbl("Kata Kunci (Keywords):", S(152));
                TextBox txtKeywords = new TextBox();
                txtKeywords.Location = new Point(S(145), S(149));
                txtKeywords.Width = S(270);
                txtKeywords.Text = metadata.Keywords ?? "";

                Label lblInfo = new Label();
                lblInfo.Location = new Point(S(16), S(188));
                lblInfo.Size = new Size(S(399), S(48));
                lblInfo.ForeColor = Color.DimGray;

                string pdfPath = FindTargetPdfPath();
                lblInfo.Text = pdfPath != null
                    ? "PDF sumber: " + Path.GetFileName(pdfPath) + " (klik \"Baca dari PDF\" untuk memuat info)"
                    : "Tidak ada file PDF di daftar. Isi field di atas untuk menulis metadata baru.";

                Button btnRead = new Button();
                btnRead.Text = "Baca dari PDF";
                btnRead.Location = new Point(S(16), S(252));
                btnRead.Size = new Size(S(105), S(28));
                btnRead.Enabled = pdfPath != null;
                btnRead.Click += delegate
                {
                    if (pdfPath == null) return;
                    try
                    {
                        PdfDocInfo info = PdfReader.ReadInfo(pdfPath);
                        txtTitle.Text = info.Title ?? "";
                        txtAuthor.Text = info.Author ?? "";
                        txtSubject.Text = info.Subject ?? "";
                        txtKeywords.Text = info.Keywords ?? "";
                        chkEnable.Checked = true;
                        lblInfo.Text = "Halaman: " + info.PageCount +
                            (string.IsNullOrEmpty(info.Creator) ? "" : "  |  Creator: " + info.Creator) +
                            (string.IsNullOrEmpty(info.Producer) ? "" : "\nProducer: " + info.Producer);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(dlg, "Gagal membaca metadata PDF:\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                };

                Button btnClear = new Button();
                btnClear.Text = "Bersihkan";
                btnClear.Location = new Point(S(127), S(252));
                btnClear.Size = new Size(S(80), S(28));
                btnClear.Click += delegate
                {
                    txtTitle.Text = "";
                    txtAuthor.Text = "";
                    txtSubject.Text = "";
                    txtKeywords.Text = "";
                };

                Button btnOk = new Button();
                btnOk.Text = "Simpan";
                btnOk.DialogResult = DialogResult.OK;
                btnOk.Location = new Point(S(249), S(252));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(335), S(252));
                btnCancel.Size = new Size(S(80), S(28));

                Action syncEnabled = delegate
                {
                    bool on = chkEnable.Checked;
                    txtTitle.Enabled = on;
                    txtAuthor.Enabled = on;
                    txtSubject.Enabled = on;
                    txtKeywords.Enabled = on;
                    btnClear.Enabled = on;
                };
                chkEnable.CheckedChanged += delegate { syncEnabled(); };
                syncEnabled();

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[]
                {
                    chkEnable, txtTitle, txtAuthor, txtSubject, txtKeywords,
                    lblInfo, btnRead, btnClear, btnOk, btnCancel
                });

                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                metadata.Enabled = chkEnable.Checked;
                metadata.Title = txtTitle.Text.Trim();
                metadata.Author = txtAuthor.Text.Trim();
                metadata.Subject = txtSubject.Text.Trim();
                metadata.Keywords = txtKeywords.Text.Trim();
                UpdateState();
            }
        }

        void ConfigureMultiPageLayout()
        {
            if (busy) return;
            using (Form dlg = new Form())
            {
                dlg.Text = "Tata Letak Multi-Halaman (N-up)";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(410), S(230));

                CheckBox chkEnable = new CheckBox();
                chkEnable.Text = "Gabungkan beberapa halaman menjadi 1 lembar (N-up)";
                chkEnable.Location = new Point(S(16), S(16));
                chkEnable.AutoSize = true;
                chkEnable.Checked = multiPage.Enabled;

                Func<string, int, Label> addLbl = delegate(string txt, int y)
                {
                    Label l = new Label();
                    l.Text = txt;
                    l.Location = new Point(S(16), y + S(3));
                    l.AutoSize = true;
                    dlg.Controls.Add(l);
                    return l;
                };

                addLbl("Halaman per lembar:", S(52));
                int[] counts = new int[] { 2, 4, 6, 9, 16 };
                ComboBox cbCount = new ComboBox();
                cbCount.DropDownStyle = ComboBoxStyle.DropDownList;
                cbCount.Items.AddRange(new string[]
                {
                    "2 halaman / lembar",
                    "4 halaman / lembar (2x2)",
                    "6 halaman / lembar",
                    "9 halaman / lembar (3x3)",
                    "16 halaman / lembar (4x4)"
                });
                int selIdx = Array.IndexOf(counts, multiPage.PagesPerSheet);
                cbCount.SelectedIndex = selIdx >= 0 ? selIdx : 0;
                cbCount.Location = new Point(S(165), S(49));
                cbCount.Width = S(225);

                addLbl("Orientasi lembar:", S(88));
                ComboBox cbOrient = new ComboBox();
                cbOrient.DropDownStyle = ComboBoxStyle.DropDownList;
                cbOrient.Items.AddRange(new string[]
                {
                    "Otomatis (Landscape untuk 2 & 6)",
                    "Portrait",
                    "Landscape"
                });
                cbOrient.SelectedIndex = Math.Max(0, Math.Min(2, multiPage.Orientation));
                cbOrient.Location = new Point(S(165), S(85));
                cbOrient.Width = S(225);

                CheckBox chkBorder = new CheckBox();
                chkBorder.Text = "Gambar garis batas tipis di sekitar tiap halaman";
                chkBorder.Location = new Point(S(16), S(126));
                chkBorder.AutoSize = true;
                chkBorder.Checked = multiPage.AddBorder;

                Button btnOk = new Button();
                btnOk.Text = "Simpan";
                btnOk.DialogResult = DialogResult.OK;
                btnOk.Location = new Point(S(224), S(178));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(310), S(178));
                btnCancel.Size = new Size(S(80), S(28));

                Action syncEnabled = delegate
                {
                    bool on = chkEnable.Checked;
                    cbCount.Enabled = on;
                    cbOrient.Enabled = on;
                    chkBorder.Enabled = on;
                };
                chkEnable.CheckedChanged += delegate { syncEnabled(); };
                syncEnabled();

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[]
                {
                    chkEnable, cbCount, cbOrient, chkBorder, btnOk, btnCancel
                });

                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                multiPage.Enabled = chkEnable.Checked;
                multiPage.PagesPerSheet = counts[cbCount.SelectedIndex];
                multiPage.Orientation = cbOrient.SelectedIndex;
                multiPage.AddBorder = chkBorder.Checked;
                UpdateState();
            }
        }

        void ConfigureCompression()
        {
            if (busy) return;
            using (Form dlg = new Form())
            {
                dlg.Text = "Kompresi Lanjutan & Abu-abu (Grayscale)";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(410), S(245));

                CheckBox chkActive = new CheckBox();
                chkActive.Text = "Aktifkan kompresi lanjutan / mode abu-abu saat menyimpan";
                chkActive.Location = new Point(S(16), S(16));
                chkActive.AutoSize = true;
                chkActive.Checked = advCompActive;

                Func<string, int, Label> addLbl = delegate(string txt, int y)
                {
                    Label l = new Label();
                    l.Text = txt;
                    l.Location = new Point(S(16), y + S(3));
                    l.AutoSize = true;
                    dlg.Controls.Add(l);
                    return l;
                };

                addLbl("Kualitas JPEG (10–100%):", S(52));
                NumericUpDown numQual = new NumericUpDown();
                numQual.Location = new Point(S(210), S(49));
                numQual.Width = S(90);
                numQual.Minimum = 10;
                numQual.Maximum = 100;
                numQual.Value = Math.Max(10, Math.Min(100, advJpegQuality));

                addLbl("Resolusi maksimum (px):", S(88));
                NumericUpDown numMaxPx = new NumericUpDown();
                numMaxPx.Location = new Point(S(210), S(85));
                numMaxPx.Width = S(90);
                numMaxPx.Minimum = 400;
                numMaxPx.Maximum = 4000;
                numMaxPx.Increment = 100;
                numMaxPx.Value = Math.Max(400, Math.Min(4000, advMaxPixels));

                CheckBox chkCompPdf = new CheckBox();
                chkCompPdf.Text = "Kompres ulang halaman PDF (rasterisasi sesuai kualitas)";
                chkCompPdf.Location = new Point(S(16), S(122));
                chkCompPdf.AutoSize = true;
                chkCompPdf.Checked = advCompressPdf;

                CheckBox chkGray = new CheckBox();
                chkGray.Text = "Konversi warna ke abu-abu (Grayscale)";
                chkGray.Location = new Point(S(16), S(150));
                chkGray.AutoSize = true;
                chkGray.Checked = advGrayscale;

                Button btnOk = new Button();
                btnOk.Text = "Simpan";
                btnOk.DialogResult = DialogResult.OK;
                btnOk.Location = new Point(S(224), S(195));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(310), S(195));
                btnCancel.Size = new Size(S(80), S(28));

                Action syncEnabled = delegate
                {
                    bool on = chkActive.Checked;
                    numQual.Enabled = on;
                    numMaxPx.Enabled = on;
                    chkCompPdf.Enabled = on;
                    chkGray.Enabled = on;
                };
                chkActive.CheckedChanged += delegate { syncEnabled(); };
                syncEnabled();

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[]
                {
                    chkActive, numQual, numMaxPx, chkCompPdf, chkGray, btnOk, btnCancel
                });

                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                advCompActive = chkActive.Checked;
                advJpegQuality = (int)numQual.Value;
                advMaxPixels = (int)numMaxPx.Value;
                advCompressPdf = chkCompPdf.Checked;
                advGrayscale = chkGray.Checked;
                UpdateState();
            }
        }

        void ConfigureFlatten()
        {
            if (busy) return;
            using (Form dlg = new Form())
            {
                dlg.Text = "Ratakan PDF (Flatten Form & Anotasi)";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(430), S(180));

                CheckBox chkEnable = new CheckBox();
                chkEnable.Text = "Ratakan form & anotasi (Flatten) saat menyimpan PDF";
                chkEnable.Location = new Point(S(16), S(16));
                chkEnable.AutoSize = true;
                chkEnable.Checked = flattenPdf;

                RadioButton rbRaster = new RadioButton();
                rbRaster.Text = "Mode Raster (paling akurat untuk semua form, tanda tangan & komentar)";
                rbRaster.Location = new Point(S(24), S(50));
                rbRaster.AutoSize = true;
                rbRaster.Checked = flattenRaster;

                RadioButton rbVector = new RadioButton();
                rbVector.Text = "Mode Vektor (pertahankan teks; panggang appearance /AP anotasi)";
                rbVector.Location = new Point(S(24), S(78));
                rbVector.AutoSize = true;
                rbVector.Checked = !flattenRaster;

                Button btnOk = new Button();
                btnOk.Text = "Simpan";
                btnOk.DialogResult = DialogResult.OK;
                btnOk.Location = new Point(S(244), S(128));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(330), S(128));
                btnCancel.Size = new Size(S(80), S(28));

                Action syncEnabled = delegate
                {
                    bool on = chkEnable.Checked;
                    rbRaster.Enabled = on;
                    rbVector.Enabled = on;
                };
                chkEnable.CheckedChanged += delegate { syncEnabled(); };
                syncEnabled();

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[] { chkEnable, rbRaster, rbVector, btnOk, btnCancel });

                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                flattenPdf = chkEnable.Checked;
                flattenRaster = rbRaster.Checked;
                UpdateState();
            }
        }

        string PromptPdfPassword(string path, bool wrongRetry)
        {
            using (Form dlg = new Form())
            {
                dlg.Text = "Kata Sandi PDF";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(380), S(155));

                Label lbl = new Label();
                lbl.Text = (wrongRetry ? "Kata sandi salah. Coba lagi untuk:\r\n" : "Masukkan kata sandi untuk membuka:\r\n") + Path.GetFileName(path);
                lbl.Location = new Point(S(16), S(14));
                lbl.Size = new Size(S(348), S(38));
                lbl.AutoEllipsis = true;
                if (wrongRetry) lbl.ForeColor = Color.Firebrick;

                TextBox txt = new TextBox();
                txt.Location = new Point(S(16), S(58));
                txt.Width = S(348);
                txt.UseSystemPasswordChar = true;

                CheckBox chkShow = new CheckBox();
                chkShow.Text = "Tampilkan kata sandi";
                chkShow.Location = new Point(S(16), S(86));
                chkShow.AutoSize = true;
                chkShow.CheckedChanged += delegate { txt.UseSystemPasswordChar = !chkShow.Checked; };

                Button btnOk = new Button();
                btnOk.Text = "Buka";
                btnOk.DialogResult = DialogResult.OK;
                btnOk.Location = new Point(S(198), S(114));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(284), S(114));
                btnCancel.Size = new Size(S(80), S(28));

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[] { lbl, txt, chkShow, btnOk, btnCancel });
                return dlg.ShowDialog(this) == DialogResult.OK ? txt.Text : null;
            }
        }

        void ConfigureSecurity()
        {
            if (busy) return;
            using (Form dlg = new Form())
            {
                dlg.Text = "Keamanan & Enkripsi PDF";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(460), S(380));

                CheckBox chkEnable = new CheckBox();
                chkEnable.Text = "Aktifkan perlindungan kata sandi & enkripsi saat menyimpan PDF";
                chkEnable.Location = new Point(S(16), S(16));
                chkEnable.AutoSize = true;
                chkEnable.Checked = security.Enabled;

                Label lblUser = new Label();
                lblUser.Text = "Kata sandi buka (User):";
                lblUser.Location = new Point(S(16), S(50));
                lblUser.AutoSize = true;
                TextBox txtUser = new TextBox();
                txtUser.Location = new Point(S(190), S(47));
                txtUser.Width = S(250);
                txtUser.UseSystemPasswordChar = true;
                txtUser.Text = security.UserPassword ?? "";

                Label lblOwner = new Label();
                lblOwner.Text = "Kata sandi izin (Owner, opsional):";
                lblOwner.Location = new Point(S(16), S(82));
                lblOwner.AutoSize = true;
                TextBox txtOwner = new TextBox();
                txtOwner.Location = new Point(S(190), S(79));
                txtOwner.Width = S(250);
                txtOwner.UseSystemPasswordChar = true;
                txtOwner.Text = security.OwnerPassword ?? "";

                CheckBox chkShow = new CheckBox();
                chkShow.Text = "Tampilkan kata sandi";
                chkShow.Location = new Point(S(190), S(108));
                chkShow.AutoSize = true;
                chkShow.CheckedChanged += delegate
                {
                    bool mask = !chkShow.Checked;
                    txtUser.UseSystemPasswordChar = mask;
                    txtOwner.UseSystemPasswordChar = mask;
                };

                Label lblAlgo = new Label();
                lblAlgo.Text = "Algoritma enkripsi:";
                lblAlgo.Location = new Point(S(16), S(140));
                lblAlgo.AutoSize = true;
                ComboBox cbAlgo = new ComboBox();
                cbAlgo.DropDownStyle = ComboBoxStyle.DropDownList;
                cbAlgo.Location = new Point(S(190), S(137));
                cbAlgo.Width = S(250);
                cbAlgo.Items.AddRange(new object[]
                {
                    "AES-128 (PDF 1.6 — kompatibel luas)",
                    "AES-256 (PDF 2.0 — paling aman)",
                    "RC4-128 (PDF 1.4 — kompatibilitas lama)"
                });
                cbAlgo.SelectedIndex = Math.Max(0, Math.Min(2, security.EncryptionLevel));

                GroupBox grpPerm = new GroupBox();
                grpPerm.Text = "Izin Dokumen";
                grpPerm.Location = new Point(S(16), S(174));
                grpPerm.Size = new Size(S(424), S(142));

                CheckBox chkPrint = new CheckBox { Text = "Izinkan cetak (Print)", Location = new Point(S(14), S(24)), AutoSize = true, Checked = security.AllowPrint };
                CheckBox chkModify = new CheckBox { Text = "Izinkan ubah dokumen", Location = new Point(S(14), S(50)), AutoSize = true, Checked = security.AllowModify };
                CheckBox chkCopy = new CheckBox { Text = "Izinkan salin teks/gambar", Location = new Point(S(14), S(76)), AutoSize = true, Checked = security.AllowCopy };
                CheckBox chkAnnot = new CheckBox { Text = "Izinkan komentar/anotasi", Location = new Point(S(216), S(24)), AutoSize = true, Checked = security.AllowAnnotations };
                CheckBox chkForm = new CheckBox { Text = "Izinkan isi formulir", Location = new Point(S(216), S(50)), AutoSize = true, Checked = security.AllowFillForms };
                CheckBox chkAsm = new CheckBox { Text = "Izinkan susun halaman", Location = new Point(S(216), S(76)), AutoSize = true, Checked = security.AllowAssemble };
                grpPerm.Controls.AddRange(new Control[] { chkPrint, chkModify, chkCopy, chkAnnot, chkForm, chkAsm });

                Label lblHint = new Label();
                lblHint.Text = "Catatan: membuka PDF terenkripsi lalu menyimpannya tanpa mengaktifkan\r\nkeamanan akan menghapus kata sandi (dekripsi).";
                lblHint.Location = new Point(S(14), S(104));
                lblHint.AutoSize = true;
                lblHint.ForeColor = Color.FromArgb(90, 90, 90);
                grpPerm.Controls.Add(lblHint);

                Button btnOk = new Button();
                btnOk.Text = "Simpan";
                btnOk.Location = new Point(S(274), S(332));
                btnOk.Size = new Size(S(80), S(28));
                btnOk.Click += delegate
                {
                    if (chkEnable.Checked && string.IsNullOrEmpty(txtUser.Text) && string.IsNullOrEmpty(txtOwner.Text) &&
                        chkPrint.Checked && chkModify.Checked && chkCopy.Checked && chkAnnot.Checked && chkForm.Checked && chkAsm.Checked)
                    {
                        MessageBox.Show(dlg, "Masukkan minimal satu kata sandi (buka atau izin), atau batasi salah satu izin dokumen.",
                            Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(360), S(332));
                btnCancel.Size = new Size(S(80), S(28));

                Action syncEnabled = delegate
                {
                    bool on = chkEnable.Checked;
                    txtUser.Enabled = on;
                    txtOwner.Enabled = on;
                    chkShow.Enabled = on;
                    cbAlgo.Enabled = on;
                    grpPerm.Enabled = on;
                };
                chkEnable.CheckedChanged += delegate { syncEnabled(); };
                syncEnabled();

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[] { chkEnable, lblUser, txtUser, lblOwner, txtOwner, chkShow, lblAlgo, cbAlgo, grpPerm, btnOk, btnCancel });

                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                security.Enabled = chkEnable.Checked;
                security.UserPassword = txtUser.Text;
                security.OwnerPassword = txtOwner.Text;
                security.EncryptionLevel = cbAlgo.SelectedIndex;
                security.AllowPrint = chkPrint.Checked;
                security.AllowModify = chkModify.Checked;
                security.AllowCopy = chkCopy.Checked;
                security.AllowAnnotations = chkAnnot.Checked;
                security.AllowFillForms = chkForm.Checked;
                security.AllowAssemble = chkAsm.Checked;
                UpdateState();
            }
        }

        void RedactSelected()
        {
            if (busy) return;
            List<int> sel = SelectedIdx();
            if (sel.Count == 0) return;

            Item first = items[sel[0]];
            Bitmap baseBmp = null;
            try
            {
                if (first.IsPdf)
                {
                    double pw0 = first.WidthPt > 0 ? first.WidthPt : 595.28;
                    double ph0 = first.HeightPt > 0 ? first.HeightPt : 841.89;
                    using (Bitmap raw = PdfRasterizer.TryRenderPage(first.Path, first.PdfPageIndex, pw0, ph0, 1000, false))
                    {
                        if (raw != null)
                            using (Bitmap rot = ImageUtil.Rotate(raw, first.Rotation))
                                baseBmp = ImageUtil.CropNormalized(rot, first.CropL, first.CropT, first.CropR, first.CropB);
                    }
                }
                else
                {
                    int w, h;
                    using (Bitmap raw = ImageUtil.Load(first.Path, 1000, out w, out h))
                    using (Bitmap rot = ImageUtil.Rotate(raw, first.Rotation))
                        baseBmp = ImageUtil.CropNormalized(rot, first.CropL, first.CropT, first.CropR, first.CropB);
                }

                if (baseBmp == null)
                {
                    MessageBox.Show(this, "Tidak dapat memuat pratinjau halaman untuk redaksi.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                List<RedactionRect> working = new List<RedactionRect>();
                foreach (RedactionRect r in first.Redactions) working.Add(r.Clone());
                bool applyAll;
                if (!PromptRedactOptions(baseBmp, sel.Count, items.Count, working, out applyAll))
                    return;

                IEnumerable<int> targets = applyAll ? AllIndices() : (IEnumerable<int>)sel;
                foreach (int i in targets)
                {
                    items[i].Redactions.Clear();
                    foreach (RedactionRect r in working) items[i].Redactions.Add(r.Clone());
                    if (items[i].Tile != null) { items[i].Tile.Dispose(); items[i].Tile = null; }
                }
                RefreshList(sel);
            }
            finally
            {
                if (baseBmp != null) baseBmp.Dispose();
            }
        }

        bool PromptRedactOptions(Bitmap baseBmp, int selCount, int totalCount,
            List<RedactionRect> rects, out bool applyAll)
        {
            applyAll = false;
            using (Form dlg = new Form())
            {
                dlg.Text = "Redaksi Area Sensitif (Permanen)";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(680), S(470));

                PictureBox preview = new PictureBox();
                preview.Location = new Point(S(14), S(14));
                preview.Size = new Size(S(360), S(442));
                preview.SizeMode = PictureBoxSizeMode.Zoom;
                preview.BackColor = Color.FromArgb(235, 235, 235);
                preview.BorderStyle = BorderStyle.FixedSingle;
                preview.Cursor = Cursors.Cross;

                int rx = S(390);
                Label lblHint = new Label();
                lblHint.Text = "Seret pada pratinjau untuk menambah area redaksi:";
                lblHint.Location = new Point(rx, S(14));
                lblHint.AutoSize = true;

                ListBox lstAreas = new ListBox();
                lstAreas.Location = new Point(rx, S(38));
                lstAreas.Size = new Size(S(274), S(170));

                Button btnDel = new Button();
                btnDel.Text = "Hapus Area";
                btnDel.Location = new Point(rx, S(216));
                btnDel.Size = new Size(S(132), S(26));

                Button btnClear = new Button();
                btnClear.Text = "Hapus Semua";
                btnClear.Location = new Point(rx + S(142), S(216));
                btnClear.Size = new Size(S(132), S(26));

                Label lblColor = new Label();
                lblColor.Text = "Warna blok redaksi:";
                lblColor.Location = new Point(rx, S(258));
                lblColor.AutoSize = true;

                ComboBox cbColor = new ComboBox();
                cbColor.DropDownStyle = ComboBoxStyle.DropDownList;
                cbColor.Location = new Point(rx + S(124), S(254));
                cbColor.Width = S(150);
                cbColor.Items.AddRange(new object[] { "Hitam (Standar)", "Putih", "Abu-abu Gelap", "Merah Gelap" });
                cbColor.SelectedIndex = 0;

                CheckBox chkApplyAll = new CheckBox();
                chkApplyAll.Location = new Point(rx, S(292));
                chkApplyAll.AutoSize = true;
                chkApplyAll.Text = selCount > 1
                    ? "Terapkan ke semua halaman (" + totalCount + ") alih-alih " + selCount + " terpilih"
                    : "Terapkan ke semua halaman (" + totalCount + ")";
                chkApplyAll.Visible = totalCount > 1;

                Label lblWarn = new Label();
                lblWarn.Text = "Area yang diredaksi akan dibakar permanen (rasterisasi)\r\nsaat PDF disimpan sehingga teks atau gambar di bawahnya\r\ntidak dapat dipulihkan.";
                lblWarn.Location = new Point(rx, S(326));
                lblWarn.Size = new Size(S(274), S(60));
                lblWarn.ForeColor = Color.FromArgb(90, 90, 90);

                Button btnOk = new Button();
                btnOk.Text = "Simpan";
                btnOk.DialogResult = DialogResult.OK;
                btnOk.Location = new Point(S(498), S(426));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(584), S(426));
                btnCancel.Size = new Size(S(80), S(28));

                Color[] palette = new Color[] { Color.Black, Color.White, Color.FromArgb(64, 64, 64), Color.DarkRed };
                bool dragging = false;
                Point dragStart = Point.Empty;
                RedactionRect activeDraft = null;

                Func<RectangleF> getImgRect = delegate
                {
                    int cw = preview.ClientSize.Width, ch = preview.ClientSize.Height;
                    double sc = Math.Min((double)cw / baseBmp.Width, (double)ch / baseBmp.Height);
                    float iw = (float)(baseBmp.Width * sc);
                    float ih = (float)(baseBmp.Height * sc);
                    return new RectangleF((cw - iw) / 2f, (ch - ih) / 2f, iw, ih);
                };

                Action refreshPreview = delegate
                {
                    Bitmap view = (Bitmap)baseBmp.Clone();
                    ImageUtil.ApplyRedactions(view, rects);
                    if (activeDraft != null && activeDraft.W > 0 && activeDraft.H > 0)
                    {
                        using (Graphics g = Graphics.FromImage(view))
                        {
                            int dx = (int)Math.Round(activeDraft.X * view.Width);
                            int dy = (int)Math.Round(activeDraft.Y * view.Height);
                            int dw = Math.Max(1, (int)Math.Round(activeDraft.W * view.Width));
                            int dh = Math.Max(1, (int)Math.Round(activeDraft.H * view.Height));
                            using (SolidBrush br = new SolidBrush(Color.FromArgb(140, activeDraft.FillColor)))
                                g.FillRectangle(br, dx, dy, dw, dh);
                            using (Pen p = new Pen(Color.Red, 2f) { DashStyle = DashStyle.Dash })
                                g.DrawRectangle(p, dx, dy, Math.Max(1, dw - 1), Math.Max(1, dh - 1));
                        }
                    }
                    Image old = preview.Image;
                    preview.Image = view;
                    if (old != null) old.Dispose();
                };

                Action refreshList = delegate
                {
                    int selIdx = lstAreas.SelectedIndex;
                    lstAreas.Items.Clear();
                    for (int i = 0; i < rects.Count; i++)
                    {
                        RedactionRect r = rects[i];
                        lstAreas.Items.Add(string.Format("#{0}  X:{1:0}% Y:{2:0}%  ({3:0}% x {4:0}%)",
                            i + 1, r.X * 100.0, r.Y * 100.0, r.W * 100.0, r.H * 100.0));
                    }
                    if (selIdx >= 0 && selIdx < lstAreas.Items.Count) lstAreas.SelectedIndex = selIdx;
                    btnDel.Enabled = lstAreas.SelectedIndex >= 0;
                    btnClear.Enabled = rects.Count > 0;
                };

                lstAreas.SelectedIndexChanged += delegate { btnDel.Enabled = lstAreas.SelectedIndex >= 0; };

                btnDel.Click += delegate
                {
                    int i = lstAreas.SelectedIndex;
                    if (i >= 0 && i < rects.Count)
                    {
                        rects.RemoveAt(i);
                        refreshList();
                        refreshPreview();
                    }
                };

                btnClear.Click += delegate
                {
                    rects.Clear();
                    refreshList();
                    refreshPreview();
                };

                preview.MouseDown += delegate(object s, MouseEventArgs e)
                {
                    if (e.Button != MouseButtons.Left) return;
                    dragging = true;
                    dragStart = e.Location;
                    activeDraft = new RedactionRect { FillColor = palette[Math.Max(0, cbColor.SelectedIndex)] };
                };

                preview.MouseMove += delegate(object s, MouseEventArgs e)
                {
                    if (!dragging || activeDraft == null) return;
                    RectangleF ir = getImgRect();
                    float x1 = Math.Max(ir.Left, Math.Min(ir.Right, Math.Min(dragStart.X, e.X)));
                    float y1 = Math.Max(ir.Top, Math.Min(ir.Bottom, Math.Min(dragStart.Y, e.Y)));
                    float x2 = Math.Max(ir.Left, Math.Min(ir.Right, Math.Max(dragStart.X, e.X)));
                    float y2 = Math.Max(ir.Top, Math.Min(ir.Bottom, Math.Max(dragStart.Y, e.Y)));
                    activeDraft.X = (x1 - ir.Left) / ir.Width;
                    activeDraft.Y = (y1 - ir.Top) / ir.Height;
                    activeDraft.W = (x2 - x1) / ir.Width;
                    activeDraft.H = (y2 - y1) / ir.Height;
                    refreshPreview();
                };

                preview.MouseUp += delegate(object s, MouseEventArgs e)
                {
                    if (!dragging) return;
                    dragging = false;
                    if (activeDraft != null && activeDraft.W >= 0.005 && activeDraft.H >= 0.005)
                        rects.Add(activeDraft);
                    activeDraft = null;
                    refreshList();
                    refreshPreview();
                };

                refreshList();
                refreshPreview();

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[]
                {
                    preview, lblHint, lstAreas, btnDel, btnClear, lblColor, cbColor, chkApplyAll, lblWarn, btnOk, btnCancel
                });
                dlg.FormClosed += delegate
                {
                    if (preview.Image != null) { preview.Image.Dispose(); preview.Image = null; }
                };

                if (dlg.ShowDialog(this) != DialogResult.OK) return false;
                applyAll = chkApplyAll.Visible && chkApplyAll.Checked;
                return true;
            }
        }

        void SavePdf()
        {
            if (busy) return;
            if (items.Count == 0)
            {
                MessageBox.Show(this, "Tambahkan gambar terlebih dahulu.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string outPath;
            using (SaveFileDialog sfd = new SaveFileDialog())
            {
                sfd.Title = "Simpan PDF";
                sfd.Filter = "Dokumen PDF (*.pdf)|*.pdf";
                sfd.DefaultExt = "pdf";
                sfd.OverwritePrompt = true;
                sfd.FileName = "Gambar.pdf";
                try { sfd.InitialDirectory = Path.GetDirectoryName(items[0].Path); } catch { }
                if (sfd.ShowDialog(this) != DialogResult.OK) return;
                outPath = sfd.FileName;
            }

            List<PageSpec> pages;
            PdfSettings st;
            BuildPageSpecsAndSettings(out pages, out st);

            RunAsync(
                pages.Count,
                "Membuat PDF...",
                delegate(int p) { return "Membuat PDF: halaman " + p + " / " + pages.Count + "..."; },
                "PDF gagal dibuat",
                delegate(BackgroundWorker bw)
                {
                    PdfBuilder.Build(outPath, pages, st, delegate(int done) { bw.ReportProgress(done); });
                    return null;
                },
                delegate
                {
                    string size = "";
                    try { size = string.Format(" ({0:0.0} MB)", new FileInfo(outPath).Length / 1048576.0); } catch { }
                    lblStatus.Text = "PDF tersimpan: " + outPath;
                    if (MessageBox.Show(this, "PDF berhasil dibuat: " + pages.Count + " halaman" + size + ".\n\nBuka sekarang?",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    {
                        try { Process.Start(outPath); } catch { }
                    }
                });
        }

        void SplitPdf()
        {
            if (busy) return;
            if (items.Count == 0)
            {
                MessageBox.Show(this, "Tambahkan gambar atau PDF terlebih dahulu.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string defaultBase = "Split";
            try
            {
                string n = Path.GetFileNameWithoutExtension(items[0].Path);
                if (!string.IsNullOrEmpty(n)) defaultBase = n;
            }
            catch { }

            List<List<int>> groups;
            string baseName;
            if (!PromptSplitOptions(items.Count, defaultBase, out groups, out baseName)) return;

            string outDir;
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "Pilih folder tujuan untuk menyimpan " + groups.Count + " file PDF hasil pisah:";
                try { fbd.SelectedPath = Path.GetDirectoryName(items[0].Path); } catch { }
                if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(fbd.SelectedPath)) return;
                outDir = fbd.SelectedPath;
            }

            List<PageSpec> pages;
            PdfSettings st;
            BuildPageSpecsAndSettings(out pages, out st);

            RunAsync(
                groups.Count,
                "Memisah PDF...",
                delegate(int p) { return "Memisah PDF: file " + p + " / " + groups.Count + "..."; },
                "Gagal memisah PDF",
                delegate(BackgroundWorker bw)
                {
                    return PdfSplitter.SplitToFiles(outDir, baseName, pages, groups, st,
                        delegate(int done) { bw.ReportProgress(done); });
                },
                delegate(object result)
                {
                    List<string> created = result as List<string>;
                    int count = created != null ? created.Count : groups.Count;
                    lblStatus.Text = count + " file PDF tersimpan di: " + outDir;
                    if (MessageBox.Show(this, "Berhasil memisah menjadi " + count + " file PDF di:\n" + outDir + "\n\nBuka folder tujuan?",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    {
                        try { Process.Start("explorer.exe", "\"" + outDir + "\""); } catch { }
                    }
                });
        }

        bool PromptSplitOptions(int totalPages, string defaultBase, out List<List<int>> groups, out string baseName)
        {
            groups = null;
            baseName = defaultBase;

            using (Form dlg = new Form())
            {
                dlg.Text = "Pisah PDF (" + totalPages + " halaman)";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(410), S(245));

                RadioButton rbAll = new RadioButton();
                rbAll.Text = "Setiap halaman (1 file per halaman)";
                rbAll.Location = new Point(S(16), S(16));
                rbAll.AutoSize = true;
                rbAll.Checked = true;

                RadioButton rbEvery = new RadioButton();
                rbEvery.Text = "Setiap N halaman:";
                rbEvery.Location = new Point(S(16), S(46));
                rbEvery.AutoSize = true;

                NumericUpDown numEvery = new NumericUpDown();
                numEvery.Location = new Point(S(165), S(44));
                numEvery.Width = S(70);
                numEvery.Minimum = 1;
                numEvery.Maximum = Math.Max(1, totalPages);
                numEvery.Value = Math.Min(2, Math.Max(1, totalPages));
                numEvery.Enabled = false;

                RadioButton rbRange = new RadioButton();
                rbRange.Text = "Rentang kustom (contoh: 1-3, 4-5, 6):";
                rbRange.Location = new Point(S(16), S(78));
                rbRange.AutoSize = true;

                TextBox txtRange = new TextBox();
                txtRange.Location = new Point(S(34), S(104));
                txtRange.Width = S(356);
                txtRange.Text = totalPages > 1 ? ("1-" + (totalPages / 2) + ", " + ((totalPages / 2) + 1) + "-" + totalPages) : "1";
                txtRange.Enabled = false;

                Label lblBase = new Label();
                lblBase.Text = "Nama dasar file output:";
                lblBase.Location = new Point(S(16), S(144));
                lblBase.AutoSize = true;

                TextBox txtBase = new TextBox();
                txtBase.Location = new Point(S(165), S(141));
                txtBase.Width = S(225);
                txtBase.Text = defaultBase;

                Label lblNote = new Label();
                lblNote.Text = "Output: <nama>_1.pdf, <nama>_2.pdf, ...";
                lblNote.ForeColor = Color.FromArgb(100, 100, 100);
                lblNote.Location = new Point(S(165), S(168));
                lblNote.AutoSize = true;

                Button btnOk = new Button();
                btnOk.Text = "Pisah...";
                btnOk.Location = new Point(S(224), S(202));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(310), S(202));
                btnCancel.Size = new Size(S(80), S(28));

                EventHandler toggle = delegate
                {
                    numEvery.Enabled = rbEvery.Checked;
                    txtRange.Enabled = rbRange.Checked;
                };
                rbAll.CheckedChanged += toggle;
                rbEvery.CheckedChanged += toggle;
                rbRange.CheckedChanged += toggle;

                List<List<int>> parsed = null;
                btnOk.Click += delegate
                {
                    try
                    {
                        if (rbAll.Checked) parsed = PdfSplitter.SplitEveryN(totalPages, 1);
                        else if (rbEvery.Checked) parsed = PdfSplitter.SplitEveryN(totalPages, (int)numEvery.Value);
                        else parsed = PdfSplitter.ParseRanges(txtRange.Text, totalPages);
                        dlg.DialogResult = DialogResult.OK;
                        dlg.Close();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(dlg, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                };

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[]
                {
                    rbAll, rbEvery, numEvery, rbRange, txtRange,
                    lblBase, txtBase, lblNote, btnOk, btnCancel
                });

                if (dlg.ShowDialog(this) != DialogResult.OK || parsed == null) return false;
                groups = parsed;
                baseName = txtBase.Text;
                return true;
            }
        }

        void ExportImages()
        {
            if (busy) return;
            if (items.Count == 0)
            {
                MessageBox.Show(this, "Tambahkan gambar atau PDF terlebih dahulu.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string defaultBase = "Halaman";
            try
            {
                string n = Path.GetFileNameWithoutExtension(items[0].Path);
                if (!string.IsNullOrEmpty(n)) defaultBase = n;
            }
            catch { }

            List<int> selIdx = SelectedIdx();
            bool useJpg, onlySelected;
            int dpi, jpgQuality;
            string baseName;
            if (!PromptExportImageOptions(items.Count, selIdx.Count, defaultBase,
                out useJpg, out dpi, out jpgQuality, out onlySelected, out baseName)) return;

            List<PageSpec> targetPages = new List<PageSpec>();
            if (onlySelected && selIdx.Count > 0)
            {
                foreach (int idx in selIdx) targetPages.Add(PageSpecFromItem(items[idx]));
            }
            else
            {
                foreach (Item it in items) targetPages.Add(PageSpecFromItem(it));
            }

            string outDir;
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "Pilih folder tujuan untuk menyimpan " + targetPages.Count + " file gambar:";
                try { fbd.SelectedPath = Path.GetDirectoryName(items[0].Path); } catch { }
                if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(fbd.SelectedPath)) return;
                outDir = fbd.SelectedPath;
            }

            SetBusy(true);
            prog.Style = ProgressBarStyle.Continuous;
            prog.Minimum = 0;
            prog.Maximum = targetPages.Count;
            prog.Value = 0;
            lblStatus.Text = "Mengekspor gambar...";

            List<string> created = null;
            BackgroundWorker bw = new BackgroundWorker();
            bw.WorkerReportsProgress = true;
            bw.DoWork += delegate(object s, DoWorkEventArgs e)
            {
                created = PdfImageExporter.ExportToFiles(outDir, baseName, targetPages, useJpg, dpi, jpgQuality,
                    delegate(int done) { bw.ReportProgress(done); });
            };
            bw.ProgressChanged += delegate(object s, ProgressChangedEventArgs e)
            {
                prog.Value = Math.Min(prog.Maximum, e.ProgressPercentage);
                lblStatus.Text = "Mengekspor gambar: halaman " + e.ProgressPercentage + " / " + targetPages.Count + "...";
            };
            bw.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
            {
                SetBusy(false);
                if (e.Error != null)
                {
                    MessageBox.Show(this, "Gagal mengekspor gambar:\n" + e.Error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                int count = created != null ? created.Count : targetPages.Count;
                lblStatus.Text = count + " gambar tersimpan di: " + outDir;
                if (MessageBox.Show(this, "Berhasil mengekspor " + count + " gambar ke:\n" + outDir + "\n\nBuka folder tujuan?",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    try { Process.Start("explorer.exe", "\"" + outDir + "\""); } catch { }
                }
            };
            bw.RunWorkerAsync();
        }

        void ExtractEmbeddedImages()
        {
            if (busy) return;
            Dictionary<string, List<int>> grouped = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            List<string> order = new List<string>();
            List<int> sel = SelectedIdx();
            bool useSel = false;
            foreach (int idx in sel) if (items[idx].IsPdf) { useSel = true; break; }

            IEnumerable<int> sourceIdxs = useSel ? (IEnumerable<int>)sel : EnumerableIndices(items.Count);
            int totalPages = 0;
            foreach (int idx in sourceIdxs)
            {
                Item it = items[idx];
                if (!it.IsPdf) continue;
                List<int> list;
                if (!grouped.TryGetValue(it.Path, out list))
                {
                    list = new List<int>();
                    grouped[it.Path] = list;
                    order.Add(it.Path);
                }
                if (!list.Contains(it.PdfPageIndex))
                {
                    list.Add(it.PdfPageIndex);
                    totalPages++;
                }
            }

            if (order.Count == 0)
            {
                MessageBox.Show(this, "Tambahkan file PDF terlebih dahulu untuk mengekstrak gambar.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string outDir;
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "Pilih folder tujuan untuk menyimpan gambar yang diekstrak dari PDF";
                try { fbd.SelectedPath = Path.GetDirectoryName(order[0]); } catch { }
                if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(fbd.SelectedPath)) return;
                outDir = fbd.SelectedPath;
            }

            List<KeyValuePair<string, List<int>>> targets = new List<KeyValuePair<string, List<int>>>(order.Count);
            foreach (string p in order) targets.Add(new KeyValuePair<string, List<int>>(p, grouped[p]));

            RunAsync(
                totalPages,
                "Mengekstrak gambar dari PDF...",
                delegate(int p) { return "Memindai gambar: halaman " + p + " / " + totalPages + "..."; },
                "Ekstrak gambar gagal",
                delegate(BackgroundWorker bw)
                {
                    return PdfImageExtractor.ExtractFromPdfs(targets, outDir, delegate(int done) { bw.ReportProgress(done); });
                },
                delegate(object resObj)
                {
                    ExtractImagesResult res = (ExtractImagesResult)resObj;
                    lblStatus.Text = res.Files.Count + " gambar diekstrak ke: " + outDir;
                    string skipNote = res.Skipped > 0 ? "\n(" + res.Skipped + " gambar dengan format belum didukung dilewati.)" : "";
                    if (res.Files.Count == 0)
                    {
                        MessageBox.Show(this, "Tidak ada gambar yang dapat diekstrak." + skipNote, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    if (MessageBox.Show(this, "Berhasil mengekstrak " + res.Files.Count + " gambar ke:\n" + outDir + skipNote + "\n\nBuka folder tujuan?",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    {
                        try { Process.Start("explorer.exe", "\"" + outDir + "\""); } catch { }
                    }
                });
        }

        static IEnumerable<int> EnumerableIndices(int count)
        {
            for (int i = 0; i < count; i++) yield return i;
        }

        bool PromptExportImageOptions(int totalPages, int selectedCount, string defaultBase,
            out bool useJpg, out int dpi, out int jpgQuality, out bool onlySelected, out string baseName)
        {
            useJpg = false;
            dpi = 150;
            jpgQuality = 90;
            onlySelected = false;
            baseName = defaultBase;

            using (Form dlg = new Form())
            {
                dlg.Text = "Ekspor ke Gambar (" + totalPages + " halaman)";
                dlg.Font = Font;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(S(410), S(265));

                Label lblFmt = new Label();
                lblFmt.Text = "Format gambar:";
                lblFmt.Location = new Point(S(16), S(18));
                lblFmt.AutoSize = true;

                ComboBox cbFmt = new ComboBox();
                cbFmt.DropDownStyle = ComboBoxStyle.DropDownList;
                cbFmt.Items.AddRange(new string[] { "PNG (tajam, lossless)", "JPG (ukuran lebih kecil)" });
                cbFmt.SelectedIndex = 0;
                cbFmt.Location = new Point(S(165), S(15));
                cbFmt.Width = S(225);

                Label lblDpi = new Label();
                lblDpi.Text = "Resolusi (DPI):";
                lblDpi.Location = new Point(S(16), S(52));
                lblDpi.AutoSize = true;

                ComboBox cbDpi = new ComboBox();
                cbDpi.DropDownStyle = ComboBoxStyle.DropDownList;
                cbDpi.Items.AddRange(new string[] { "72 DPI (ringan)", "150 DPI (standar)", "200 DPI (tajam)", "300 DPI (cetak)" });
                cbDpi.SelectedIndex = 1;
                cbDpi.Location = new Point(S(165), S(49));
                cbDpi.Width = S(225);

                Label lblQ = new Label();
                lblQ.Text = "Kualitas JPG (1-100):";
                lblQ.Location = new Point(S(16), S(86));
                lblQ.AutoSize = true;

                NumericUpDown numQ = new NumericUpDown();
                numQ.Location = new Point(S(165), S(84));
                numQ.Width = S(75);
                numQ.Minimum = 10;
                numQ.Maximum = 100;
                numQ.Value = 90;
                numQ.Enabled = false;

                cbFmt.SelectedIndexChanged += delegate { numQ.Enabled = cbFmt.SelectedIndex == 1; };

                RadioButton rbAll = new RadioButton();
                rbAll.Text = "Semua halaman (" + totalPages + ")";
                rbAll.Location = new Point(S(16), S(120));
                rbAll.AutoSize = true;
                rbAll.Checked = true;

                RadioButton rbSel = new RadioButton();
                rbSel.Text = "Halaman terpilih saja (" + selectedCount + ")";
                rbSel.Location = new Point(S(190), S(120));
                rbSel.AutoSize = true;
                rbSel.Enabled = selectedCount > 0;

                Label lblBase = new Label();
                lblBase.Text = "Nama dasar file output:";
                lblBase.Location = new Point(S(16), S(156));
                lblBase.AutoSize = true;

                TextBox txtBase = new TextBox();
                txtBase.Location = new Point(S(165), S(153));
                txtBase.Width = S(225);
                txtBase.Text = defaultBase;

                Label lblNote = new Label();
                lblNote.Text = "Output: <nama>_1.png / .jpg, <nama>_2.png / .jpg, ...";
                lblNote.ForeColor = Color.FromArgb(100, 100, 100);
                lblNote.Location = new Point(S(165), S(180));
                lblNote.AutoSize = true;

                Button btnOk = new Button();
                btnOk.Text = "Ekspor...";
                btnOk.DialogResult = DialogResult.OK;
                btnOk.Location = new Point(S(224), S(218));
                btnOk.Size = new Size(S(80), S(28));

                Button btnCancel = new Button();
                btnCancel.Text = "Batal";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.Location = new Point(S(310), S(218));
                btnCancel.Size = new Size(S(80), S(28));

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[]
                {
                    lblFmt, cbFmt, lblDpi, cbDpi, lblQ, numQ,
                    rbAll, rbSel, lblBase, txtBase, lblNote, btnOk, btnCancel
                });

                if (dlg.ShowDialog(this) != DialogResult.OK) return false;
                useJpg = cbFmt.SelectedIndex == 1;
                dpi = new int[] { 72, 150, 200, 300 }[cbDpi.SelectedIndex];
                jpgQuality = (int)numQ.Value;
                onlySelected = rbSel.Checked;
                baseName = txtBase.Text;
                return true;
            }
        }

        // ------------------------------------------------------------------ drag & drop, keyboard

        void OnItemDrag(object sender, ItemDragEventArgs e)
        {
            if (busy) return;
            DataObject d = new DataObject();
            d.SetData(ReorderFormat, "x");
            lv.DoDragDrop(d, DragDropEffects.Move);
        }

        void OnFileDragEnter(object sender, DragEventArgs e)
        {
            if (busy) { e.Effect = DragDropEffects.None; return; }
            if (e.Data.GetDataPresent(ReorderFormat)) e.Effect = DragDropEffects.Move;
            else if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            else e.Effect = DragDropEffects.None;
        }

        int DropIndex(DragEventArgs e)
        {
            Point p = lv.PointToClient(new Point(e.X, e.Y));
            int near = -1;
            try { near = lv.InsertionMark.NearestIndex(p); } catch { }
            if (near < 0 || near >= lv.Items.Count) return items.Count;
            Rectangle b = lv.GetItemRect(near);
            return near + (p.X > b.Left + b.Width / 2 ? 1 : 0);
        }

        void OnListDragOver(object sender, DragEventArgs e)
        {
            OnFileDragEnter(sender, e);
            if (e.Effect == DragDropEffects.None) return;
            try
            {
                Point p = lv.PointToClient(new Point(e.X, e.Y));
                int near = lv.InsertionMark.NearestIndex(p);
                if (near >= 0)
                {
                    Rectangle b = lv.GetItemRect(near);
                    lv.InsertionMark.AppearsAfterItem = p.X > b.Left + b.Width / 2;
                    lv.InsertionMark.Index = near;
                }
                else lv.InsertionMark.Index = -1;
            }
            catch { }
        }

        void OnFileDrop(object sender, DragEventArgs e)
        {
            if (busy) return;
            bool fromList = sender == lv;
            int target = fromList ? DropIndex(e) : items.Count;
            try { lv.InsertionMark.Index = -1; } catch { }

            if (e.Data.GetDataPresent(ReorderFormat))
            {
                List<int> sel = SelectedIdx();
                if (sel.Count == 0) return;
                List<Item> moving = new List<Item>();
                int before = 0;
                foreach (int i in sel) { moving.Add(items[i]); if (i < target) before++; }
                for (int k = sel.Count - 1; k >= 0; k--) items.RemoveAt(sel[k]);
                target = Math.Max(0, Math.Min(items.Count, target - before));
                items.InsertRange(target, moving);
                List<int> ns = new List<int>();
                for (int i = 0; i < moving.Count; i++) ns.Add(target + i);
                RefreshList(ns);
            }
            else if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
                AddFiles(files, target);
            }
        }

        void OnFormKeyDown(object sender, KeyEventArgs e)
        {
            if (busy) return;
            if (e.Control && e.KeyCode == Keys.O) { AddDialog(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.S) { SavePdf(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.D) { DuplicateSelected(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.A && lv.Focused)
            {
                foreach (ListViewItem i in lv.Items) i.Selected = true;
                e.Handled = true;
            }
            else if (e.Control && e.KeyCode == Keys.Left) { RotateSelected(-90); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.Right) { RotateSelected(90); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.Up) { MoveSelected(-1); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.Down) { MoveSelected(1); e.Handled = true; }
            else if (e.KeyCode == Keys.Delete && lv.Focused) { DeleteSelected(); e.Handled = true; }
        }

        void DisposeAll()
        {
            foreach (Item it in items) it.Dispose();
            items.Clear();
            if (previewView != null) previewView.Dispose();
            if (previewSrc != null) previewSrc.Dispose();
            PdfRasterizer.ClearCache();
        }
    }
}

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
        public Bitmap Thumb;   // thumbnail berorientasi benar, tanpa rotasi pengguna (null untuk PDF)
        public Bitmap Tile;    // ubin untuk ListView (sudah dirotasi); null = perlu dibuat ulang
        public int W, H;       // ukuran asli (px) untuk gambar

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
        ComboBox cbPage, cbMargin, cbQuality;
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
            tools.Items.Add(new ToolStripSeparator());
            tools.Items.Add(MakeButton("Naik", "Pindah ke halaman sebelumnya (Ctrl+Atas)", delegate { MoveSelected(-1); }));
            tools.Items.Add(MakeButton("Turun", "Pindah ke halaman berikutnya (Ctrl+Bawah)", delegate { MoveSelected(1); }));
            tools.Items.Add(MakeButton("Duplikat", "Duplikat halaman terpilih (Ctrl+D)", delegate { DuplicateSelected(); }));
            tools.Items.Add(new ToolStripSeparator());
            tools.Items.Add(MakeButton("Hapus", "Hapus halaman terpilih dari daftar (Delete). File asli tidak dihapus.", delegate { DeleteSelected(); }));
            tools.Items.Add(MakeButton("Kosongkan", "Hapus semua halaman dari daftar", delegate { ClearAll(); }));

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
            bool sel = lv.SelectedIndices.Count > 0;
            foreach (ToolStripItem t in tools.Items)
            {
                ToolStripButton b = t as ToolStripButton;
                if (b == null || b.Text == "Tambah File") continue;
                b.Enabled = b.Text == "Kosongkan" ? has : sel;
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
            Bitmap rot = ImageUtil.Rotate(it.Thumb, it.Rotation);
            Bitmap tile = new Bitmap(tileSize, tileSize);
            using (Graphics g = Graphics.FromImage(tile))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                int pad = S(6);
                double sc = Math.Min((tileSize - 2.0 * pad) / rot.Width, (tileSize - 2.0 * pad) / rot.Height);
                int w = Math.Max(1, (int)(rot.Width * sc)), h = Math.Max(1, (int)(rot.Height * sc));
                Rectangle r = new Rectangle((tileSize - w) / 2, (tileSize - h) / 2, w, h);
                g.DrawImage(rot, r);
                using (Pen p = new Pen(Color.FromArgb(190, 190, 190)))
                    g.DrawRectangle(p, r.X, r.Y, r.Width - 1, r.Height - 1);
            }
            rot.Dispose();
            return tile;
        }

        Bitmap MakePdfTile(Item it)
        {
            Bitmap tile = new Bitmap(tileSize, tileSize);
            double pw = it.WidthPt > 0 ? it.WidthPt : 595.28;
            double ph = it.HeightPt > 0 ? it.HeightPt : 841.89;
            if (it.Rotation == 90 || it.Rotation == 270) { double t = pw; pw = ph; ph = t; }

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
            if (it.IsPdf)
            {
                double pw = it.WidthPt > 0 ? it.WidthPt : 595.28;
                double ph = it.HeightPt > 0 ? it.HeightPt : 841.89;
                double rotPw = (it.Rotation == 90 || it.Rotation == 270) ? ph : pw;
                double rotPh = (it.Rotation == 90 || it.Rotation == 270) ? pw : ph;
                double wMm = rotPw * 25.4 / 72.0;
                double hMm = rotPh * 25.4 / 72.0;

                string key = it.Path + "|" + it.PdfPageIndex;
                if (previewSrc == null || previewSrcKey != key)
                {
                    if (previewSrc != null) { previewSrc.Dispose(); previewSrc = null; }
                    previewSrcKey = key;
                    try { previewSrc = PdfRasterizer.TryRenderPage(it.Path, it.PdfPageIndex, pw, ph, 1200, true); }
                    catch { previewSrc = null; }
                }

                if (previewSrc != null)
                {
                    previewView = ImageUtil.Rotate(previewSrc, it.Rotation);
                    pic.Image = previewView;
                }
                else
                {
                    previewView = RenderPdfPreview(it, rotPw, rotPh, wMm, hMm);
                    pic.Image = previewView;
                }
                info.Text = string.Format("Halaman {0}  |  {1} (Hal. {2}/{3})  |  {4:0} x {5:0} mm  |  rotasi {6}°",
                    idx + 1, Path.GetFileName(it.Path), it.PdfPageIndex + 1, it.PdfPageCount, wMm, hMm, it.Rotation);
                return;
            }
            try
            {
                if (previewSrc == null || previewSrcKey != it.Path)
                {
                    if (previewSrc != null) previewSrc.Dispose();
                    previewSrc = null;
                    int w, h;
                    previewSrc = ImageUtil.Load(it.Path, 1400, out w, out h);
                    previewSrcKey = it.Path;
                }
                previewView = ImageUtil.Rotate(previewSrc, it.Rotation);
                pic.Image = previewView;
                info.Text = string.Format("Halaman {0}  |  {1}  |  {2} x {3} px  |  rotasi {4}°",
                    idx + 1, Path.GetFileName(it.Path), it.W, it.H, it.Rotation);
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

        void AddFiles(IEnumerable<string> paths, int insertAt)
        {
            if (busy) return;
            List<string> list = new List<string>(Expand(paths));
            if (list.Count == 0) return;
            SetBusy(true);
            prog.Style = ProgressBarStyle.Continuous;
            prog.Minimum = 0;
            prog.Maximum = list.Count;
            prog.Value = 0;
            lblStatus.Text = "Memuat file...";

            int thumbMax = tileSize * 2;
            BackgroundWorker bw = new BackgroundWorker();
            bw.WorkerReportsProgress = true;
            bw.DoWork += delegate(object s, DoWorkEventArgs e)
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
                            PdfDocInfo doc = PdfReader.ReadInfo(p);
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
                e.Result = res;
            };
            bw.ProgressChanged += delegate(object s, ProgressChangedEventArgs e)
            {
                prog.Value = Math.Min(prog.Maximum, e.ProgressPercentage);
                lblStatus.Text = "Memuat file " + e.ProgressPercentage + " / " + list.Count + "...";
            };
            bw.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
            {
                SetBusy(false);
                if (e.Error != null)
                {
                    MessageBox.Show(this, "Gagal memuat file:\n" + e.Error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                LoadResult res = (LoadResult)e.Result;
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
            };
            bw.RunWorkerAsync();
        }

        void RotateSelected(int delta)
        {
            if (busy) return;
            List<int> sel = SelectedIdx();
            if (sel.Count == 0) return;
            foreach (int i in sel)
            {
                Item it = items[i];
                it.Rotation = (((it.Rotation + delta) % 360) + 360) % 360;
                if (it.Tile != null) { it.Tile.Dispose(); it.Tile = null; }
            }
            RefreshList(sel);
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
            foreach (int i in sel)
            {
                Item src = items[i];
                Item cp = new Item();
                cp.Path = src.Path;
                cp.Rotation = src.Rotation;
                cp.IsPdf = src.IsPdf;
                cp.PdfPageIndex = src.PdfPageIndex;
                cp.PdfPageCount = src.PdfPageCount;
                cp.WidthPt = src.WidthPt;
                cp.HeightPt = src.HeightPt;
                cp.W = src.W;
                cp.H = src.H;
                if (src.Thumb != null) cp.Thumb = (Bitmap)src.Thumb.Clone();
                copies.Add(cp);
            }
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

            List<PageSpec> pages = new List<PageSpec>();
            foreach (Item it in items)
            {
                PageSpec ps = new PageSpec();
                ps.Path = it.Path;
                ps.Rotation = it.Rotation;
                ps.IsPdf = it.IsPdf;
                ps.PdfPageIndex = it.PdfPageIndex;
                ps.WidthPt = it.WidthPt;
                ps.HeightPt = it.HeightPt;
                pages.Add(ps);
            }
            PdfSettings st = new PdfSettings();
            st.PageMode = cbPage.SelectedIndex;
            st.MarginMm = new int[] { 0, 5, 10, 20 }[cbMargin.SelectedIndex];
            int q = cbQuality.SelectedIndex;
            st.JpegQuality = q == 0 ? 90 : (q == 1 ? 75 : 55);
            st.MaxPixels = q == 0 ? 3200 : (q == 1 ? 1800 : 1200);
            st.CompressPdf = q > 0;

            SetBusy(true);
            prog.Style = ProgressBarStyle.Continuous;
            prog.Minimum = 0;
            prog.Maximum = pages.Count;
            prog.Value = 0;
            lblStatus.Text = "Membuat PDF...";

            BackgroundWorker bw = new BackgroundWorker();
            bw.WorkerReportsProgress = true;
            bw.DoWork += delegate(object s, DoWorkEventArgs e)
            {
                PdfBuilder.Build(outPath, pages, st, delegate(int done) { bw.ReportProgress(done); });
            };
            bw.ProgressChanged += delegate(object s, ProgressChangedEventArgs e)
            {
                prog.Value = Math.Min(prog.Maximum, e.ProgressPercentage);
                lblStatus.Text = "Membuat PDF: halaman " + e.ProgressPercentage + " / " + pages.Count + "...";
            };
            bw.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
            {
                SetBusy(false);
                if (e.Error != null)
                {
                    MessageBox.Show(this, "PDF gagal dibuat:\n" + e.Error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                string size = "";
                try { size = string.Format(" ({0:0.0} MB)", new FileInfo(outPath).Length / 1048576.0); } catch { }
                lblStatus.Text = "PDF tersimpan: " + outPath;
                if (MessageBox.Show(this, "PDF berhasil dibuat: " + pages.Count + " halaman" + size + ".\n\nBuka sekarang?",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    try { Process.Start(outPath); } catch { }
                }
            };
            bw.RunWorkerAsync();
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

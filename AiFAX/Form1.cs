using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Security.Cryptography;
using System.Text;

namespace AiFAX;

public partial class Form1 : Form
{
    record Item(string Path, string Key, Fax Data);
    Settings settings = new();
    readonly ListView inbox = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
    readonly ToolStrip bar = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6) };
    readonly ToolStripLabel counter = new(), status = new();
    readonly ToolStripTextBox search = new() { AutoSize = false, Width = 145 };
    readonly ToolStripButton pen = new("赤ペン") { CheckOnClick = true };
    readonly PictureBox canvas = new() { SizeMode = PictureBoxSizeMode.StretchImage };
    readonly Panel viewer = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.FromArgb(215, 222, 230) };
    readonly TextBox body = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.White };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 15000 };
    List<Item> items = [];
    Item? current;
    MemoryStream? stream;
    Image? source;
    int page;
    float zoom = 1;
    List<Point>? stroke;
    CancellationTokenSource? cancel;

    public Form1()
    {
        InitializeComponent();
        Text = "AiFAX   /   受信トレイ";
        Size = new(1280, 840);
        MinimumSize = new(960, 600);
        var split = new SplitContainer { Dock = DockStyle.Fill, Size = ClientSize, SplitterDistance = 510 };
        var left = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Size = split.Panel1.Size, SplitterDistance = 400 };
        split.Panel1.Controls.Add(left);
        left.Panel1.Controls.Add(inbox);
        left.Panel2.Controls.Add(body);
        split.Panel2.Controls.Add(viewer);
        viewer.Controls.Add(canvas);
        Controls.Add(split);
        Controls.Add(bar);
        var footer = new ToolStrip { Dock = DockStyle.Bottom, GripStyle = ToolStripGripStyle.Hidden };
        footer.Items.Add(status);
        Controls.Add(footer);
        foreach (var (title, width) in new[] { ("受信日時", 130), ("重要度", 62), ("送信元", 120), ("件名 / ファイル名", 260) })
            inbox.Columns.Add(title, width);
        void Button(string label, Action action) => bar.Items.Add(label, null, (_, _) => Guard(action));
        Button("設定", Configure);
        Button("更新", () => Scan(true));
        bar.Items.Add(new ToolStripLabel("検索"));
        bar.Items.Add(search);
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add("AI 解析", null, async (_, _) => await Analyze());
        Button("中止", () => cancel?.Cancel());
        Button("PDF 保存", Export);
        Button("印刷", PrintFax);
        bar.Items.Add(new ToolStripSeparator());
        Button("◀", () => ShowPage(page - 1));
        bar.Items.Add(counter);
        Button("▶", () => ShowPage(page + 1));
        Button("－", () => ResizePage(.8f));
        Button("＋", () => ResizePage(1.25f));
        bar.Items.Add(pen);
        Button("元に戻す", () =>
        {
            if (current == null) return;
            var lines = current.Data.Lines(page);
            if (lines.Count > 0) lines.RemoveAt(lines.Count - 1);
            Persist();
            canvas.Invalidate();
        });
        search.TextChanged += (_, _) => Populate();
        inbox.SelectedIndexChanged += (_, _) =>
        {
            if (inbox.SelectedItems.Count == 1) Guard(() => Open((Item)inbox.SelectedItems[0].Tag!));
        };
        viewer.Resize += (_, _) => ResizePage(1);
        canvas.Paint += (_, e) =>
        {
            if (canvas.Image is not Image img || current == null) return;
            e.Graphics.ScaleTransform((float)canvas.Width / img.Width, (float)canvas.Height / img.Height);
            current.Data.Draw(e.Graphics, page);
        };
        Point Pixel(Point p) => new(p.X * canvas.Image!.Width / canvas.Width, p.Y * canvas.Image.Height / canvas.Height);
        canvas.MouseDown += (_, e) =>
        {
            if (!pen.Checked || current == null || e.Button != MouseButtons.Left) return;
            stroke = [Pixel(e.Location)];
            current.Data.Lines(page).Add(stroke);
        };
        canvas.MouseMove += (_, e) =>
        {
            if (stroke == null) return;
            stroke.Add(Pixel(e.Location));
            canvas.Invalidate();
        };
        canvas.MouseUp += (_, _) => { if (stroke != null) { stroke = null; Guard(Persist); } };
        Shown += (_, _) => Guard(() =>
        {
            settings = Fax.Load<Settings>("settings.json");
            Scan(true);
            timer.Start();
        });
        timer.Tick += (_, _) => { if (!Enabled || cancel != null) return; try { Scan(false); } catch (Exception ex) { status.Text = ex.Message; } };
        FormClosed += (_, _) => { timer.Dispose(); cancel?.Cancel(); ClearPage(); };
    }

    void Guard(Action action)
    {
        try { action(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "AiFAX", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    void Scan(bool force)
    {
        if (settings.Folder == "") { status.Text = "「設定」で FAX フォルダを選んでください。"; return; }
        var files = new DirectoryInfo(settings.Folder).EnumerateFiles()
            .Where(f => f.Extension.ToLowerInvariant() is ".tif" or ".tiff")
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name).ToList();
        var old = items.ToDictionary(i => i.Key);
        var updated = files.Select(f =>
        {
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}"))) + ".json";
            return old.TryGetValue(key, out var item) ? item : new Item(f.FullName, key, Fax.Load<Fax>(key));
        }).ToList();
        if (!force && updated.SequenceEqual(items)) return;
        items = updated;
        Populate();
        if (cancel == null) status.Text = $"{items.Count} 件   |   {settings.Folder}";
    }

    void Populate()
    {
        inbox.BeginUpdate();
        try
        {
            inbox.Items.Clear();
            bool found = false;
            foreach (var item in items)
            {
                var a = item.Data.Analysis;
                string file = Path.GetFileName(item.Path);
                if (!$"{file} {a?.Sender} {a?.Subject} {a?.Priority} {a?.Text}".Contains(search.Text, StringComparison.OrdinalIgnoreCase)) continue;
                var row = new ListViewItem(new[] { File.GetLastWriteTime(item.Path).ToString("yy/MM/dd HH:mm"), a?.Priority ?? "未解析", a?.Sender ?? "—", a?.Subject ?? file }) { Tag = item };
                if (!item.Data.Read) row.BackColor = Color.AliceBlue;
                if (a?.Priority == "高") row.ForeColor = Color.Firebrick;
                inbox.Items.Add(row);
                if (item == current) { found = true; row.Selected = true; }
            }
            if (!found) ClearPage();
        }
        finally { inbox.EndUpdate(); }
    }

    void ClearPage()
    {
        current = null;
        stroke = null;
        canvas.Image?.Dispose();
        canvas.Image = null;
        source?.Dispose();
        source = null;
        stream?.Dispose();
        stream = null;
        counter.Text = body.Text = "";
    }

    void Open(Item item)
    {
        if (current == item) return;
        ClearPage();
        try
        {
            using var file = File.Open(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            stream = new();
            file.CopyTo(stream);
            stream.Position = 0;
            source = Image.FromStream(stream);
            current = item;
            zoom = 1;
            ShowPage(0);
            ShowText();
            item.Data.Read = true;
            inbox.SelectedItems[0].BackColor = Color.White;
            Persist();
        }
        catch { ClearPage(); throw; }
    }

    void ShowText()
    {
        if (current == null) return;
        var a = current.Data.Analysis;
        body.Text = Path.GetFileName(current.Path) + "\r\n\r\n" + (a == null ? "「AI 解析」で文字起こしと分類を実行できます。" : $"{a.Sender}　重要度 {a.Priority}\r\n{a.Subject}\r\n\r\n{a.Text}");
    }

    void Persist() { if (current != null) Fax.Save(current.Key, current.Data); }
    int Count => source?.GetFrameCount(FrameDimension.Page) ?? 0;
    void ShowPage(int index)
    {
        if (index < 0 || index >= Count) return;
        var next = Fax.Page(source!, index);
        canvas.Image?.Dispose();
        canvas.Image = next;
        page = index;
        counter.Text = $"{page + 1} / {Count}";
        viewer.AutoScrollPosition = Point.Empty;
        ResizePage(1);
    }

    void ResizePage(float factor)
    {
        if (canvas.Image is not Image img) return;
        zoom = Math.Clamp(zoom * factor, 1, 5);
        float scale = zoom * Math.Max(.01f, Math.Min((viewer.Width - 22f) / img.Width, (viewer.Height - 22f) / img.Height));
        canvas.Size = new((int)(img.Width * scale), (int)(img.Height * scale));
        canvas.Location = new(Math.Max(0, (viewer.ClientSize.Width - canvas.Width) / 2) + viewer.AutoScrollPosition.X, viewer.AutoScrollPosition.Y);
    }

    async Task Analyze()
    {
        if (cancel != null || current is not Item target) return;
        var config = settings;
        if (MessageBox.Show(this, $"{Path.GetFileName(target.Path)} の原本全 {Count} ページを Amazon Bedrock に送信します。料金が発生し、既存の解析結果を更新します。\n{config.Region}\n{config.Model}\n続行しますか？", "AI 解析", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (current != target) return;
        using var cts = new CancellationTokenSource();
        cancel = cts;
        try
        {
            var bytes = stream!.ToArray();
            var progress = new Progress<string>(s => { if (cancel == cts) status.Text = s; });
            var result = await Task.Run(() => Fax.Analyze(bytes, config, progress, cts.Token));
            if (IsDisposed) return;
            cts.Token.ThrowIfCancellationRequested();
            target.Data.Analysis = result;
            Fax.Save(target.Key, target.Data);
            Populate();
            ShowText();
            status.Text = "解析完了。重要な情報は原本と照合してください。";
        }
        catch (OperationCanceledException) { status.Text = "解析中止"; }
        catch (Exception ex) { if (!IsDisposed) { status.Text = "解析失敗"; MessageBox.Show(this, ex.Message, "解析エラー"); } }
        finally { cancel = null; }
    }

    void Export()
    {
        if (current == null) return;
        using var dialog = new SaveFileDialog { Filter = "PDF|*.pdf", FileName = Path.GetFileNameWithoutExtension(current.Path) + ".pdf" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (!dialog.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("拡張子は .pdf を指定してください。");
        current.Data.Export(source!, dialog.FileName);
        status.Text = "保存しました  " + dialog.FileName;
    }

    void PrintFax()
    {
        if (current == null) return;
        int i = 0;
        using var doc = new PrintDocument();
        doc.PrintPage += (_, e) =>
        {
            using var bmp = current.Data.Marked(source!, i++);
            var b = e.MarginBounds;
            float s = Math.Min((float)b.Width / bmp.Width, (float)b.Height / bmp.Height);
            e.Graphics!.DrawImage(bmp, b.X, b.Y, bmp.Width * s, bmp.Height * s);
            e.HasMorePages = i < Count;
        };
        using var dialog = new PrintDialog { Document = doc, UseEXDialog = true };
        if (dialog.ShowDialog(this) == DialogResult.OK) doc.Print();
    }

    void Configure()
    {
        if (cancel != null) { MessageBox.Show(this, "解析終了後に設定を変更してください。"); return; }
        using var dialog = new Form { Text = "AiFAX 設定", ClientSize = new(620, 320), StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false };
        var folder = new TextBox { Text = settings.Folder, Width = 355 };
        var region = new TextBox { Text = settings.Region, Width = 430 };
        var profile = new TextBox { Text = settings.Profile, Width = 430 };
        var model = new ComboBox { Width = 430 };
        model.Items.AddRange([new Settings().Model, "jp.anthropic.claude-sonnet-4-6"]);
        model.Text = settings.Model;
        void Row(string name, Control input, int y)
        {
            dialog.Controls.Add(new Label { Text = name, AutoSize = true, Location = new(14, y + 4) });
            input.Location = new(165, y);
            dialog.Controls.Add(input);
        }
        Row("FAX フォルダ", folder, 24);
        Row("AWS リージョン", region, 76);
        Row("AWS プロファイル", profile, 128);
        Row("モデル ID", model, 180);
        var browse = new Button { Text = "参照", Bounds = new(528, 22, 68, 30) };
        browse.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog { SelectedPath = folder.Text };
            if (picker.ShowDialog(dialog) == DialogResult.OK) folder.Text = picker.SelectedPath;
        };
        var save = new Button { Text = "保存", Bounds = new(490, 263, 105, 36) };
        save.Click += (_, _) => Guard(() =>
        {
            if (!Directory.Exists(folder.Text.Trim()) || region.Text.Trim() == "" || model.Text.Trim() == "") throw new InvalidOperationException("フォルダ、リージョン、モデルを確認してください。");
            var next = new Settings { Folder = Path.GetFullPath(folder.Text.Trim()), Region = region.Text.Trim(), Profile = profile.Text.Trim(), Model = model.Text.Trim() };
            Fax.Save("settings.json", next);
            settings = next;
            dialog.DialogResult = DialogResult.OK;
        });
        dialog.Controls.AddRange([browse, save, new Label { Text = "プロファイルが空欄の場合は AWS SDK の既定の認証情報を使用します。", AutoSize = true, Location = new(15, 230) }]);
        if (dialog.ShowDialog(this) == DialogResult.OK) { ClearPage(); items.Clear(); inbox.Items.Clear(); Scan(true); }
    }
}


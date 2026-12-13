namespace AiFAX;

sealed class Editor : Form
{
    readonly PictureBox paper = new() { SizeMode = PictureBoxSizeMode.StretchImage, Cursor = Cursors.Cross };
    readonly Panel area = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.FromArgb(209, 220, 232) };
    readonly ToolStripButton draw = new("ペン"), type = new("文字");
    readonly ToolStripTextBox words = new() { AutoSize = false, Width = 180 };
    readonly NumericUpDown width = new() { Minimum = 1, Maximum = 100, Value = 5, Width = 60 };
    readonly ToolStripButton color = new("色") { ForeColor = Color.Crimson, Font = Theme.Bold };
    Font face = new("Yu Gothic UI", 14);
    float zoom = 1;
    List<Point>? path;
    public List<Mark> Marks { get; }

    public Editor(Image image, int page, List<Mark> original)
    {
        Marks = [.. original];
        Text = $"編集   /   {page + 1} ページ";
        StartPosition = FormStartPosition.CenterParent;
        Size = new(1150, 850);
        MinimumSize = new(750, 500);
        paper.Image = image;
        area.Controls.Add(paper);
        Controls.Add(area);
        var bar = Theme.Strip();
        var tools = Theme.Strip();
        tools.BackColor = Theme.Mist;
        Controls.Add(tools);
        Controls.Add(bar);
        var hint = new ToolStripLabel();
        var fontButton = new ToolStripButton();
        void FontName() => fontButton.Text = $"{face.Name}  {face.SizeInPoints:0.#} pt ▾";
        FontName();
        void Mode(bool text)
        {
            draw.Checked = !text;
            type.Checked = text;
            width.Enabled = !text;
            words.Enabled = fontButton.Enabled = text;
            hint.Text = text ? "文字を入力し、用紙をクリックして配置" : "用紙の上をドラッグして描画";
            if (text) words.Focus();
        }
        type.Click += (_, _) => Mode(true);
        draw.Click += (_, _) => Mode(false);
        color.Click += (_, _) =>
        {
            using var dialog = new ColorDialog { Color = color.ForeColor, FullOpen = true };
            if (dialog.ShowDialog(this) == DialogResult.OK) color.ForeColor = dialog.Color;
        };
        fontButton.Click += (_, _) =>
        {
            using var dialog = new FontDialog { Font = face, MinSize = 4, MaxSize = 200, FontMustExist = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            face.Dispose();
            face = (Font)dialog.Font.Clone();
            FontName();
        };
        var save = Theme.ActionButton("保存", (_, _) => DialogResult = DialogResult.OK, true);
        save.Alignment = ToolStripItemAlignment.Right;
        var close = Theme.ActionButton("キャンセル", (_, _) => DialogResult = DialogResult.Cancel);
        close.Alignment = ToolStripItemAlignment.Right;
        bar.Items.AddRange(new ToolStripItem[] { draw, type, new ToolStripSeparator(), color, new ToolStripLabel("太さ"), new ToolStripControlHost(width) { AutoSize = false, Size = new(65, 28) }, new ToolStripSeparator(), words, fontButton, save, close });
        tools.Items.Add(Theme.ActionButton("元に戻す", (_, _) =>
        {
            if (Marks.Count > 0) Marks.RemoveAt(Marks.Count - 1);
            paper.Invalidate();
        }));
        tools.Items.Add(Theme.ActionButton("－", (_, _) => ScalePage(.8f)));
        tools.Items.Add(Theme.ActionButton("＋", (_, _) => ScalePage(1.25f)));
        tools.Items.Add(hint);
        Mode(false);
        area.Resize += (_, _) => ScalePage(1);
        Shown += (_, _) => ScalePage(1);
        Point Pixel(Point p) => new(p.X * image.Width / paper.Width, p.Y * image.Height / paper.Height);
        paper.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            var p = Pixel(e.Location);
            if (type.Checked)
            {
                if (string.IsNullOrWhiteSpace(words.Text)) { words.Focus(); return; }
                // Convert point size to pixels on the fitted A4 page.
                float pixels = face.SizeInPoints * Math.Max(Math.Min(image.Width, image.Height) / 595f, Math.Max(image.Width, image.Height) / 842f);
                Marks.Add(new(color.ForeColor.ToArgb(), pixels, [p], words.Text, face.Name, face.Style));
            }
            else
            {
                path = [p];
                Marks.Add(new(color.ForeColor.ToArgb(), (float)width.Value, path));
            }
            paper.Invalidate();
        };
        paper.MouseMove += (_, e) =>
        {
            if (path == null || e.Button != MouseButtons.Left) return;
            path.Add(Pixel(e.Location));
            paper.Invalidate();
        };
        paper.MouseUp += (_, _) => path = null;
        paper.Paint += (_, e) =>
        {
            e.Graphics.ScaleTransform((float)paper.Width / image.Width, (float)paper.Height / image.Height);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            foreach (var mark in Marks) mark.Paint(e.Graphics);
        };
        FormClosed += (_, _) => { paper.Image = null; face.Dispose(); };
    }

    void ScalePage(float factor)
    {
        if (paper.Image is not Image image) return;
        zoom = Math.Clamp(zoom * factor, 1, 6);
        float scale = zoom * Math.Max(.01f, Math.Min((area.Width - 24f) / image.Width, (area.Height - 24f) / image.Height));
        paper.Size = new((int)(image.Width * scale), (int)(image.Height * scale));
        paper.Location = new(Math.Max(0, (area.ClientSize.Width - paper.Width) / 2) + area.AutoScrollPosition.X, area.AutoScrollPosition.Y);
    }
}

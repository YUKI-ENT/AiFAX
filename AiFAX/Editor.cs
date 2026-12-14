namespace AiFAX;

sealed class Editor : Form
{
    readonly PictureBox paper = new() { SizeMode = PictureBoxSizeMode.StretchImage, Cursor = Cursors.Cross };
    readonly Panel area = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.FromArgb(209, 220, 232) };
    readonly ToolStripButton draw = new("ペン"), type = new("文字");
    readonly TextBox box = new() { Visible = false, Multiline = true, AcceptsReturn = true, BorderStyle = BorderStyle.None };
    readonly Stack<List<Mark>> history = new();
    List<Mark>? beforeEdit;
    Font? scaledFont;
    int active = -1, drag = -1;
    Point start, origin;
    bool moved;
    float Sx => (float)paper.Width / paper.Image!.Width;
    float Sy => (float)paper.Height / paper.Image!.Height;
    readonly float pixelsPerPoint;
    readonly NumericUpDown width = new() { Minimum = 1, Maximum = 100, Value = 5, Width = 60 };
    readonly ToolStripButton color = new("色") { ForeColor = Color.Crimson, Font = Theme.Bold };
    Font face = new("Yu Gothic UI", 14);
    float zoom = 1;
    List<Point>? path;
    public List<Mark> Marks { get; }
    public event Action<Graphics>? DrawInk;

    public Editor(Image image, int page, List<Mark> original)
    {
        Marks = [.. original];
        Text = $"編集   /   {page + 1} ページ";
        StartPosition = FormStartPosition.CenterParent;
        Size = new(1150, 850);
        MinimumSize = new(750, 500);
        paper.Image = image;
        pixelsPerPoint = Math.Max(Math.Min(image.Width, image.Height) / 595f, Math.Max(image.Width, image.Height) / 842f);
        paper.Controls.Add(box);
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
            Finish();
            draw.Checked = !text;
            type.Checked = text;
            width.Enabled = !text;
            fontButton.Enabled = text;
            hint.Text = text ? "クリックで入力・再編集 ／ 枠をドラッグして移動 ／ Esc で確定" : "用紙の上をドラッグして描画";
            paper.Invalidate();
        }
        type.Click += (_, _) => Mode(true);
        draw.Click += (_, _) => Mode(false);
        color.Click += (_, _) =>
        {
            using var dialog = new ColorDialog { Color = color.ForeColor, FullOpen = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            color.ForeColor = dialog.Color;
            if (active >= 0)
            {
                Marks[active] = Marks[active] with { Argb = dialog.Color.ToArgb() };
                box.ForeColor = dialog.Color;
                box.Focus();
            }
        };
        fontButton.Click += (_, _) =>
        {
            using var dialog = new FontDialog { Font = face, MinSize = 4, MaxSize = 200, FontMustExist = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            face.Dispose();
            face = (Font)dialog.Font.Clone();
            FontName();
            if (active >= 0)
            {
                Marks[active] = Marks[active] with { Face = face.Name, Style = face.Style, Width = face.SizeInPoints * pixelsPerPoint };
                LayoutBox();
                box.Focus();
            }
        };
        var save = Theme.ActionButton("保存", (_, _) => { Finish(); DialogResult = DialogResult.OK; }, true);
        save.Alignment = ToolStripItemAlignment.Right;
        var close = Theme.ActionButton("キャンセル", (_, _) => DialogResult = DialogResult.Cancel);
        close.Alignment = ToolStripItemAlignment.Right;
        bar.Items.AddRange(new ToolStripItem[] { draw, type, new ToolStripSeparator(), color, new ToolStripLabel("太さ"), new ToolStripControlHost(width) { AutoSize = false, Size = new(65, 28) }, new ToolStripSeparator(), fontButton, save, close });
        tools.Items.Add(Theme.ActionButton("元に戻す", (_, _) =>
        {
            Finish();
            if (history.TryPop(out var previous))
            {
                Marks.Clear();
                Marks.AddRange(previous);
            }
            else if (Marks.Count > 0) Marks.RemoveAt(Marks.Count - 1);
            paper.Invalidate();
        }));
        tools.Items.Add(Theme.ActionButton("－", (_, _) => ScalePage(.8f)));
        tools.Items.Add(Theme.ActionButton("＋", (_, _) => ScalePage(1.25f)));
        tools.Items.Add(hint);
        Mode(false);
        area.Resize += (_, _) => ScalePage(1);
        Shown += (_, _) => ScalePage(1);
        box.TextChanged += (_, _) =>
        {
            if (active < 0) return;
            Marks[active] = Marks[active] with { Text = box.Text };
            LayoutBox();
        };
        box.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape) return;
            Finish();
            e.SuppressKeyPress = true;
        };
        area.MouseDown += (_, _) => Finish();
        Point Pixel(Point p) => new((int)(p.X / Sx), (int)(p.Y / Sy));
        paper.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            var p = Pixel(e.Location);
            if (!type.Checked)
            {
                history.Push([.. Marks]);
                path = [p];
                Marks.Add(new(color.ForeColor.ToArgb(), (float)width.Value, path));
            }
            else
            {
                bool onBorder = active >= 0 && Rectangle.Inflate(box.Bounds, 6, 6).Contains(e.Location);
                int selected = active;
                if (onBorder && string.IsNullOrWhiteSpace(box.Text)) return;
                Finish();
                drag = onBorder ? selected : Hit(e.Location);
                if (drag >= 0)
                {
                    start = e.Location;
                    origin = Marks[drag].Points[0];
                    moved = false;
                }
                else
                {
                    beforeEdit = [.. Marks];
                    float size = face.SizeInPoints * pixelsPerPoint;
                    p.X = Math.Clamp(p.X, 0, Math.Max(0, image.Width - (int)(size * 2)));
                    p.Y = Math.Max(0, p.Y - (int)(size * .7f));
                    int w = Math.Min(image.Width - p.X, (int)(240 * pixelsPerPoint));
                    Marks.Add(new(color.ForeColor.ToArgb(), size, [p], "", face.Name, face.Style, w));
                    BeginEdit(Marks.Count - 1);
                }
            }
            paper.Invalidate();
        };
        paper.MouseMove += (_, e) =>
        {
            if (path != null) path.Add(Pixel(e.Location));
            else if (drag >= 0)
            {
                if (!moved)
                {
                    if (Math.Abs(e.X - start.X) < 3 && Math.Abs(e.Y - start.Y) < 3) return;
                    history.Push([.. Marks]);
                    moved = true;
                }
                var mark = Marks[drag];
                using var g = paper.CreateGraphics();
                var r = mark.TextBounds(g);
                int dx = mark.Points[0].X - r.X, dy = mark.Points[0].Y - r.Y;
                int x = dx + Math.Clamp(origin.X - dx + (int)((e.X - start.X) / Sx), 0, Math.Max(0, image.Width - r.Width));
                int y = dy + Math.Clamp(origin.Y - dy + (int)((e.Y - start.Y) / Sy), 0, Math.Max(0, image.Height - r.Height));
                Marks[drag] = mark with { Points = [new(x, y)] };
            }
            else
            {
                paper.Cursor = type.Checked && (active >= 0 && Rectangle.Inflate(box.Bounds, 6, 6).Contains(e.Location)
                    || Hit(e.Location) >= 0) ? Cursors.SizeAll : Cursors.Cross;
                return;
            }
            paper.Invalidate();
        };
        paper.MouseUp += (_, e) =>
        {
            path = null;
            int index = drag;
            drag = -1;
            if (index < 0 || moved) return;
            var mark = Marks[index];
            face.Dispose();
            face = new(mark.Face, mark.Width / pixelsPerPoint, mark.Style);
            FontName();
            color.ForeColor = Color.FromArgb(mark.Argb);
            beforeEdit = [.. Marks];
            BeginEdit(index);
        };
        paper.MouseCaptureChanged += (_, _) => { path = null; drag = -1; };
        paper.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.ScaleTransform(Sx, Sy);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            for (int i = 0; i < Marks.Count; i++)
                if (i != active) Marks[i].Paint(g);
            DrawInk?.Invoke(g);
            g.ResetTransform();
            if (!type.Checked) return;
            using var outline = new Pen(Color.LightSteelBlue) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            for (int i = 0; i < Marks.Count; i++)
                if (i != active && Marks[i].Text != null) g.DrawRectangle(outline, Frame(Marks[i], g));
            if (active >= 0)
            {
                using var border = new Pen(Color.RoyalBlue, 2);
                g.DrawRectangle(border, Rectangle.Inflate(box.Bounds, 3, 3));
            }
        };
        FormClosed += (_, _) => { paper.Image = null; face.Dispose(); scaledFont?.Dispose(); };
    }

    Rectangle Frame(Mark mark, Graphics g)
    {
        var r = mark.TextBounds(g);
        return Rectangle.Inflate(Rectangle.Ceiling(new RectangleF(r.X * Sx, r.Y * Sy, r.Width * Sx, r.Height * Sy)), 3, 3);
    }

    int Hit(Point p)
    {
        using var g = paper.CreateGraphics();
        for (int i = Marks.Count - 1; i >= 0; i--)
            if (i != active && Marks[i].Text != null && Rectangle.Inflate(Frame(Marks[i], g), 3, 3).Contains(p)) return i;
        return -1;
    }

    void BeginEdit(int index)
    {
        var mark = Marks[index];
        box.Text = mark.Text!.ReplaceLineEndings();
        active = index;
        box.ForeColor = Color.FromArgb(mark.Argb);
        LayoutBox();
        box.Show();
        box.Focus();
        box.Select(box.TextLength, 0);
        paper.Invalidate();
    }

    void LayoutBox()
    {
        if (active < 0) return;
        var mark = Marks[active];
        using var g = paper.CreateGraphics();
        var r = mark.TextBounds(g);
        float pixels = Math.Max(1, mark.Width * Sy);
        if (scaledFont == null || scaledFont.Size != pixels || scaledFont.Name != mark.Face || scaledFont.Style != mark.Style)
        {
            var old = scaledFont;
            box.Font = scaledFont = new(mark.Face, pixels, mark.Style, GraphicsUnit.Pixel);
            old?.Dispose();
        }
        box.WordWrap = mark.FrameWidth > 0;
        // The native input control stays horizontal while editing rotated text.
        if (mark.LeftTurns != 0)
        {
            var anchor = mark.Points[0];
            int x = Math.Clamp(r.X, 0, Math.Max(0, paper.Image!.Width - r.Width));
            int topY = Math.Clamp(r.Y, 0, Math.Max(0, paper.Image.Height - r.Height));
            if (x != r.X || topY != r.Y)
                Marks[active] = mark with { Points = [new(anchor.X + x - r.X, anchor.Y + topY - r.Y)] };
            if (mark.LeftTurns % 2 == 1) r.Size = new(r.Height, r.Width);
            r.Location = new(Math.Min(x, Math.Max(0, paper.Image.Width - r.Width)), topY);
        }
        box.Width = Math.Max(1, (int)(r.Width * Sx));
        if (!box.WordWrap) box.Width = Math.Max(box.Width, Math.Min(paper.Width - (int)(r.X * Sx), 200));
        int lines = box.GetLineFromCharIndex(box.TextLength) + 1;
        int height = Math.Max((int)Math.Ceiling(r.Height * Sy), lines * box.Font.Height + 2);
        // Keep saved coordinates independent of screen font rounding and zoom.
        int y = Math.Min(r.Y, Math.Max(0, paper.Image!.Height - r.Height));
        if (mark.LeftTurns == 0 && y != r.Y) Marks[active] = mark with { Points = [new(r.X, y)] };
        int top = Math.Clamp((int)(y * Sy), 0, Math.Max(0, paper.Height - height));
        box.Bounds = new((int)(r.X * Sx), top, box.Width, Math.Min(height, paper.Height));
        paper.Invalidate();
    }

    void Finish()
    {
        if (active < 0) return;
        if (string.IsNullOrWhiteSpace(Marks[active].Text)) Marks.RemoveAt(active);
        if (!Marks.SequenceEqual(beforeEdit!)) history.Push(beforeEdit!);
        beforeEdit = null;
        active = -1;
        box.Hide();
        paper.Invalidate();
    }

    void ScalePage(float factor)
    {
        if (paper.Image is not Image image) return;
        zoom = Math.Clamp(zoom * factor, 1, 6);
        float scale = zoom * Math.Max(.01f, Math.Min((area.Width - 24f) / image.Width, (area.Height - 24f) / image.Height));
        paper.Size = new((int)(image.Width * scale), (int)(image.Height * scale));
        paper.Location = new(Math.Max(0, (area.ClientSize.Width - paper.Width) / 2) + area.AutoScrollPosition.X, area.AutoScrollPosition.Y);
        LayoutBox();
    }
}

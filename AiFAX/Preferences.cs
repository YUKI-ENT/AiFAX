namespace AiFAX;

sealed class HeaderRenderer : ToolStripProfessionalRenderer
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(Theme.Navy);
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }
    protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
    {
        var bounds = new Rectangle(Point.Empty, e.Item.Size);
        var fill = e.Item.Pressed ? Theme.Blue : e.Item.Selected ? Color.FromArgb(48, 79, 114) : e.Item.BackColor;
        using var brush = new SolidBrush(fill);
        e.Graphics.FillRoundedRectangle(brush, bounds, new Size(6, 6));
    }
}

static class Theme
{
    public static readonly Color Navy = Color.FromArgb(23, 42, 66), Blue = Color.FromArgb(22, 99, 193), Mist = Color.FromArgb(239, 244, 250);
    public static readonly Font Normal = new("Yu Gothic UI", 10), Bold = new("Yu Gothic UI", 10, FontStyle.Bold);
    public static readonly Font Backup = new(Normal, FontStyle.Strikeout), UnreadBackup = new(Normal, FontStyle.Bold | FontStyle.Strikeout);
    public static ToolStrip Strip() => new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(8, 6, 8, 6), Font = Normal, BackColor = Color.White, ForeColor = Navy, RenderMode = ToolStripRenderMode.System };
    public static ToolStripButton ActionButton(string title, EventHandler handler, bool primary = false)
    {
        var b = new ToolStripButton(title, null, handler) { Padding = new Padding(9, 5, 9, 5), Margin = new Padding(2), Font = Bold };
        if (primary) { b.BackColor = Blue; b.ForeColor = Color.White; }
        string glyph = title switch
        {
            "編集" => "\uE70F",
            "アーカイブ" => "\uE8B7",
            "印刷" => "\uE749",
            "削除" => "\uE74D",
            "設定" => "\uE713",
            "PDF 保存" => "\uE74E",
            "更新" => "\uE72C",
            "AI 送信" => "\uE724",
            _ => ""
        };
        if (glyph.Length > 0)
        {
            using var font = new Font("Segoe MDL2 Assets", 15, GraphicsUnit.Pixel);
            var icon = new Bitmap(20, 20);
            using var g = Graphics.FromImage(icon);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(glyph, font, Brushes.White, new RectangleF(0, 0, 20, 20), format);
            b.Image = icon;
            b.Disposed += (_, _) => icon.Dispose();
        }
        return b;
    }
}

sealed class Preferences : Form
{
    readonly TextBox archive = new(), data = new(), folder = new(), server = new(), key = new() { UseSystemPasswordChar = true };
    readonly NumericUpDown port = new() { Minimum = 1, Maximum = 65535 };
    readonly ComboBox delivery = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly ComboBox thinking = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly ComboBox senderModel = new();
    readonly ComboBox senderThinking = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly CheckBox senderAuto = new() { Text = "自動（先頭のみ）", AutoSize = true };
    readonly CheckBox automatic = new() { Text = "自動（全ページ）", AutoSize = true };
    readonly NumericUpDown minutes = new() { Minimum = 1, Maximum = 60 };
    readonly ComboBox model = new();
    readonly Button fetch = new() { Text = "一覧を取得" };
    readonly Label note = new() { AutoSize = true, ForeColor = Theme.Blue };
    readonly CancellationTokenSource lifetime = new();
    public Settings Value { get; private set; }

    readonly string settingsDirectory;

    public Preferences(Settings initial) : this(initial, Fax.Root) { }

    public Preferences(Settings initial, string settingsDirectory)
    {
        this.settingsDirectory = settingsDirectory;
        Value = initial;
        Font = Theme.Normal;
        Text = "AiFAX   /   設定";
        BackColor = Color.White;
        ForeColor = Theme.Navy;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        AutoScroll = true;
        ClientSize = new(650, Math.Min(714, Screen.FromControl(this).WorkingArea.Height - 70));
        thinking.Items.AddRange(["モデルの既定値", "無効化  /  LiteLLM → Ollama（think: false）", "無効化  /  OpenAI 互換（reasoning_effort: none）"]);
        senderThinking.Items.AddRange(thinking.Items.Cast<object>().ToArray());
        senderThinking.SelectedIndex = (int)initial.SenderThinking;
        senderModel.Text = initial.SenderModel;
        senderAuto.Checked = initial.SenderSession != "";
        thinking.SelectedIndex = (int)initial.Thinking;
        minutes.Value = initial.TimeoutMinutes;
        automatic.Checked = initial.AutoSession != "";
        folder.Text = initial.Folder;
        archive.Text = initial.ArchiveFolder;
        data.Text = initial.DataFolder;
        server.Text = initial.Server;
        port.Value = initial.Port;
        try { key.Text = initial.GetKey(); } catch (System.Security.Cryptography.CryptographicException) { note.Text = "API キーを再入力してください。"; }
        string initialKey = key.Text;
        model.Text = initial.Model;
        void LabelAt(string title, int y) => Controls.Add(new Label { Text = title, Location = new(24, y), Font = Theme.Bold, AutoSize = true });
        void Row(string title, Control input, int y, Button? action = null)
        {
            LabelAt(title, y + 3);
            input.Bounds = new(148, y, action == null ? 456 : 340, 30);
            Controls.Add(input);
            if (action != null) { action.Bounds = new(498, y - 3, 106, 34); Controls.Add(action); }
        }
        void FolderRow(string title, TextBox field, int y)
        {
            var browse = new Button { Text = "参照…" };
            browse.Click += (_, _) =>
            {
                using var picker = new FolderBrowserDialog { SelectedPath = field.Text };
                if (picker.ShowDialog(this) == DialogResult.OK) field.Text = picker.SelectedPath;
            };
            Row(title, field, y, browse);
        }
        FolderRow("受信フォルダ", folder, 26);
        FolderRow("アーカイブ", archive, 72);
        FolderRow("控え・解析DB", data, 118);
        LabelAt("LiteLLM    /    OpenAI 互換 API", 164);
        Row("サーバー", server, 198);
        Row("ポート", port, 240);
        Row("API キー", key, 282, fetch);
        note.Location = new(148, 319);
        if (note.Text == "") note.Text = "「一覧を取得」で両方のモデル候補を更新できます。";
        void ModelRow(string label, ComboBox field, CheckBox auto, ComboBox mode, int y)
        {
            Row(label, field, y);
            field.Width = 296;
            auto.Location = new(456, y + 3);
            Controls.Add(auto);
            Row("Thinking", mode, y + 40);
            field.TextChanged += (_, _) => mode.SelectedIndex = 0;
        }
        ModelRow("送信元特定用", senderModel, senderAuto, senderThinking, 357);
        ModelRow("詳細 OCR 用", model, automatic, thinking, 455);
        delivery.Items.AddRange(["分割送信（1 ページずつ順番に送信）", "一括送信（全ページを 1 回で送信）"]);
        delivery.SelectedIndex = initial.SendTogether ? 1 : 0;
        Row("複数ページ", delivery, 537);
        Row("制限時間（分）", minutes, 579);
        minutes.Width = 85;
        Controls.Add(new Label { Text = "送信 1 回あたり", AutoSize = true, Location = new(248, 583) });
        var save = new Button { Text = "保存", Bounds = new(492, 645, 112, 40), FlatStyle = FlatStyle.Flat, BackColor = Theme.Blue, ForeColor = Color.White };
        var close = new Button { Text = "キャンセル", Bounds = new(366, 645, 112, 40), DialogResult = DialogResult.Cancel };
        Controls.AddRange([note, save, close]);
        CancelButton = close;
        LoadModels();
        server.Leave += (_, _) => LoadModels();
        port.Leave += (_, _) => LoadModels();
        key.Leave += (_, _) => LoadModels();
        fetch.Click += Fetch;
        save.Click += (_, _) =>
        {
            try
            {
                var next = Read();
                Storage.Validate(next);
                string Session(bool enabled, string scope, string selected, string previous, string purpose)
                {
                    if (!enabled) return "";
                    if (selected.Length == 0) throw new ArgumentException($"{purpose}のモデルを選択してください。");
                    if (scope != "" && selected == previous && initial.Endpoint() == next.Endpoint()
                        && initialKey == key.Text.Trim() && Storage.Same(initial.Folder, next.Folder)
                        && Storage.Same(initial.DataFolder, next.DataFolder)) return scope;
                    if (MessageBox.Show(this, $"これから受信する FAX を確認なしで自動送信します。\n{purpose}\n{next.Endpoint()}\n{selected}\n共通FAX番号の場合、その番号の候補名も送信します。\n転送先・料金・機密情報の扱いを確認してください。続行しますか？",
                        "自動 AI 送信", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return "";
                    return FaxStore.NewSession();
                }
                next.SenderSession = Session(senderAuto.Checked, initial.SenderSession, next.SenderModel, initial.SenderModel, "送信元特定（先頭 1 ページ）");
                if (senderAuto.Checked && next.SenderSession == "") return;
                next.AutoSession = Session(automatic.Checked, initial.AutoSession, next.Model, initial.Model, "詳細 OCR（全ページ）");
                if (automatic.Checked && next.AutoSession == "") return;
                if (!Storage.Same(initial.DataFolder, next.DataFolder))
                {
                    var answer = MessageBox.Show(this,
                        $"既存の受信 TIFF 控え・解析結果・既読状態・書き込み・住所録・自施設情報をコピーしますか？\n{initial.DataFolder}\n→ {next.DataFolder}\n\n元データは残し、同一のデータは上書きしません。\n「いいえ」で接続せずに保存先だけ変更します。",
                        "解析データの引き継ぎ", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                    if (answer == DialogResult.Cancel) return;
                    if (answer == DialogResult.Yes)
                    {
                        using var previous = new FaxStore(initial.DataFolder);
                        int skipped = previous.CopyTo(next.DataFolder);
                        if (skipped > 0) MessageBox.Show(this, $"重複データ {skipped} 件はコピーを省略しました。");
                    }
                }
                Fax.Save("settings.json", next, settingsDirectory);
                Value = next;
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "設定"); }
        };
        FormClosed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
    }

    Settings Read()
    {
        var config = new Settings { Thinking = (ThinkingMode)thinking.SelectedIndex, TimeoutMinutes = (int)minutes.Value, Folder = folder.Text.Trim(), DataFolder = data.Text.Trim(), ArchiveFolder = archive.Text.Trim(), Server = server.Text.Trim(), Port = (int)port.Value, Model = model.Text.Trim() };
        config.SenderModel = senderModel.Text.Trim();
        config.SenderThinking = (ThinkingMode)senderThinking.SelectedIndex;
        config.SendTogether = delivery.SelectedIndex == 1;
        config.Endpoint();
        config.SetKey(key.Text.Trim());
        return config;
    }

    void LoadModels()
    {
        try
        {
            var names = Gateway.LoadModels(Read(), settingsDirectory);
            RefreshModels(names);
            if (names.Length > 0) note.Text = $"保存済みのモデル {names.Length} 件。「一覧を取得」で更新できます。";
            else if (note.Text != "API キーを再入力してください。") note.Text = "「一覧を取得」で両方のモデル候補を更新できます。";
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            RefreshModels([]);
            note.Text = "モデル一覧を読み込めません。接続設定を確認して再取得してください。";
        }
    }

    void RefreshModels(string[] names)
    {
        void RefreshNames(ComboBox field, ComboBox mode)
        {
            string previous = field.Text;
            int selected = mode.SelectedIndex;
            field.Items.Clear();
            field.Items.AddRange(names);
            field.Text = previous;
            mode.SelectedIndex = selected;
        }
        RefreshNames(model, thinking);
        RefreshNames(senderModel, senderThinking);
    }

    async void Fetch(object? sender, EventArgs e)
    {
        fetch.Enabled = false;
        note.Text = "取得中…";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var config = Read();
            using var client = config.Connect();
            var names = await Gateway.Models(client, timeout.Token);
            if (IsDisposed || !Visible) return;
            if (config.Endpoint() != Read().Endpoint() || config.GetKey() != key.Text.Trim()) { note.Text = "設定が変わりました。再取得してください。"; return; }
            RefreshModels(names);
            try { Gateway.SaveModels(config, names, settingsDirectory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                note.Text = "一覧を取得しましたが、キャッシュを保存できませんでした。";
                return;
            }
            note.Text = names.Length + " 件取得しました。画像対応モデルを選択してください。";
        }
        catch (Exception ex) { if (!IsDisposed && Visible) { note.Text = "取得できませんでした。"; MessageBox.Show(this, ex.GetBaseException().Message, "モデル一覧"); } }
        finally { if (!IsDisposed) fetch.Enabled = true; }
    }
}

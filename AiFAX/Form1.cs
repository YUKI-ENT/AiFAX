using System.Drawing.Imaging;
using System.Drawing.Printing;

namespace AiFAX;

public partial class Form1 : Form
{
    record Item(Entry Entry, Fax Data)
    {
        public FaxOrigin Origin { get; } = FaxOrigin.Parse(Entry.Path);
        public string Key => Entry.Key;
        public string Path => Entry.Path;
    }
    AddressBook book = new([], new());
    CancellationTokenSource capture = new();
    ReceiptDelay receiptDelay = new(TimeProvider.System);
    bool capturing;
    string? sending;
    Dictionary<string,string> queue = [], senderQueue = [];
    readonly ToolStripButton autoState = new() { CheckOnClick = true, ForeColor = Theme.Blue, Font = Theme.Bold };
    HashSet<string>? shared;
    HashSet<string> unread = [], openedDuringScan = [];
    readonly TaskbarBadge badge = new();

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == TaskbarBadge.ButtonCreated)
            badge.Attach(Handle, unread.Count);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        badge.Detach();
        base.OnHandleDestroyed(e);
    }
    bool retrying;
    FileSystemWatcher? watcher;
    bool connectingWatcher;
    DateTime nextArchiveRefresh;
    readonly ToolStripComboBox mailbox = new() { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 135, Font = Theme.Bold };
    bool Archived => mailbox.SelectedIndex == 1;
    Settings settings = new();
    readonly ListView inbox = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
    readonly ToolStrip bar = Theme.Strip();
    readonly ToolStripLabel total = new(), title = new("FAX を選択してください");
    readonly Label empty = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Navy, Text = "左の一覧から FAX を選択してください" };
    readonly ToolStripButton transcript = new("解析テキスト") { CheckOnClick = true };
    bool refreshing;
    readonly ToolStripLabel counter = new(), status = new();
    readonly ToolStripTextBox search = new() { AutoSize = false, Width = 145 };
    readonly PictureBox canvas = new() { SizeMode = PictureBoxSizeMode.StretchImage };
    readonly Panel viewer = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.FromArgb(215, 222, 230) };
    readonly TextBox body = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.White };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 3000 };
    List<Item> items = [];
    Item? current;
    MemoryStream? stream;
    Image? source;
    int page;
    float zoom = 1;
    CancellationTokenSource? cancel;

    static string WindowTitle(string folder)
    {
        var version = typeof(Form1).Assembly.GetName().Version!;
        return $"AiFAX  v{version.ToString(version.Revision > 0 ? 4 : 3)}   /   {folder}";
    }

    public Form1()
    {
        InitializeComponent();
        Icon = new Icon(typeof(Form1), "AiFAX.ico");
        Text = WindowTitle("受信トレイ");
        Size = new(1280, 840);
        MinimumSize = new(960, 600);
        var split = new SplitContainer { Dock = DockStyle.Fill, Size = ClientSize, SplitterDistance = 510 };
        Font = Theme.Normal;
        split.BackColor = Color.FromArgb(212, 223, 235);
        split.SplitterWidth = 5;
        split.Panel1MinSize = 340;
        split.Panel2MinSize = 340;
        inbox.BorderStyle = BorderStyle.None;
        inbox.ShowItemToolTips = true;
        inbox.ForeColor = Theme.Navy;
        inbox.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        inbox.SmallImageList = new ImageList(components!) { ImageSize = new Size(1, 37) };
        var listBar = Theme.Strip();
        mailbox.Items.AddRange(["受信トレイ", "アーカイブ"]);
        mailbox.SelectedIndex = 0;
        listBar.Items.Add(mailbox);
        listBar.Items.Add(total);
        total.ForeColor = Theme.Blue;
        search.Alignment = ToolStripItemAlignment.Right;
        search.TextBox.PlaceholderText = "送信元・件名・本文を検索";
        search.Width = 185;
        listBar.Items.Add(search);
        split.Panel1.Controls.Add(inbox);
        split.Panel1.Controls.Add(listBar);
        var previewBar = Theme.Strip();
        previewBar.Items.Add(title);
        title.AutoSize = false;
        title.Font = Theme.Bold;
        title.TextAlign = ContentAlignment.MiddleLeft;
        previewBar.Resize += (_, _) => title.Size = new(Math.Clamp(previewBar.Width - 340, 45, 430), 30);
        previewBar.Items.Add(Theme.ActionButton("◀", (_, _) => Guard(() => ShowPage(page - 1))));
        previewBar.Items.Add(counter);
        previewBar.Items.Add(Theme.ActionButton("▶", (_, _) => Guard(() => ShowPage(page + 1))));
        previewBar.Items.Add(Theme.ActionButton("－", (_, _) => ResizePage(.8f)));
        previewBar.Items.Add(Theme.ActionButton("＋", (_, _) => ResizePage(1.25f)));
        previewBar.Items.Add(transcript);
        transcript.CheckedChanged += (_, _) => { body.Visible = transcript.Checked; viewer.Visible = !body.Visible; };
        viewer.Controls.Add(canvas);
        viewer.Controls.Add(empty);
        body.Visible = false;
        body.BorderStyle = BorderStyle.None;
        split.Panel2.Controls.Add(viewer);
        split.Panel2.Controls.Add(body);
        split.Panel2.Controls.Add(previewBar);
        Controls.Add(split);
        Controls.Add(bar);
        var footer = Theme.Strip();
        footer.Dock = DockStyle.Bottom;
        footer.BackColor = Theme.Mist;
        autoState.CheckedChanged += (_, _) => autoState.Text = autoState.Checked ? "自動送信 一時停止中（再開）" : "自動送信 ON（一時停止）";
        autoState.Text = "自動送信 ON（一時停止）";
        autoState.Alignment = ToolStripItemAlignment.Right;
        footer.Items.Add(autoState);
        var log = new ToolStripButton("AI エラーログ", null, (_, _) => Guard(() =>
        {
            if (!File.Exists(AiDiagnostics.LogPath))
            {
                MessageBox.Show(this, "AI 送信のエラーログはまだありません。", "AiFAX");
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AiDiagnostics.LogPath) { UseShellExecute = true });
        })) { Alignment = ToolStripItemAlignment.Right, Overflow = ToolStripItemOverflow.Never };
        footer.Items.Add(log);
        footer.Items.Add(status);
        Controls.Add(footer);
        foreach (var (label, w) in new[] { ("受信日時", 132), ("重要度", 65), ("送信元", 115), ("件名 / ファイル名", 175) })
            inbox.Columns.Add(label, w);
        inbox.Resize += (_, _) => inbox.Columns[3].Width = Math.Max(140, inbox.ClientSize.Width - 316);
        bar.Renderer = new HeaderRenderer();
        bar.BackColor = Theme.Navy;
        bar.ForeColor = Color.White;
        bar.Items.Add(new ToolStripLabel("  AiFAX   ") { Font = new Font("Segoe UI", 15, FontStyle.Bold) });
        bar.Items.Add(Theme.ActionButton("更新", (_, _) => Guard(() => Scan(true))));
        bar.Items.Add(new ToolStripSeparator());
        var menu = new ContextMenuStrip(components!) { Font = Theme.Normal };
        inbox.ContextMenuStrip = menu;
        void Both(string label, EventHandler handler, bool primary = false)
        {
            bar.Items.Add(Theme.ActionButton(label, handler, primary));
            menu.Items.Add(label, null, handler);
        }
        Both("AI 送信", async (_, _) => await Analyze(), true);
        menu.Items.Add("送信元を特定", null, async (_, _) => await AnalyzeFirstPage(AnalysisKind.Sender));
        menu.Items.Add("住所録で登録・編集", null, (_, _) => Guard(() => EditAddressBook(current)));
        var titleMenu = menu.Items.Add("AIタイトル取得", null, async (_, _) => await AnalyzeFirstPage(AnalysisKind.Title));
        bar.Items.Add(Theme.ActionButton("中止", (_, _) => cancel?.Cancel()));
        Both("編集", (_, _) => Guard(Edit));
        const string rotate = "左に90度回転";
        Both(rotate, (_, _) => Guard(RotateLeft));
        canvas.ContextMenuStrip = new ContextMenuStrip(components!) { Font = Theme.Normal };
        canvas.ContextMenuStrip.Items.Add(rotate, null, (_, _) => Guard(RotateLeft));
        Both("PDF 保存", (_, _) => Guard(Export));
        Both("印刷", (_, _) => Guard(PrintFax));
        Both("アーカイブ", (_, _) => Guard(MoveSelected));
        var moveButton = bar.Items[bar.Items.Count - 1];
        var moveMenu = menu.Items[menu.Items.Count - 1];
        mailbox.SelectedIndexChanged += (_, _) => Guard(() =>
        {
            Text = WindowTitle(mailbox.Text);
            titleMenu.Available = !Archived;
            moveButton.Text = moveMenu.Text = Archived ? "受信に戻す" : "アーカイブ";
            ClearPage();
            items.Clear();
            search.Clear();
            Populate();
            Scan(true);
        });
        menu.Items.Add(new ToolStripSeparator());
        Both("削除", (_, _) => Guard(DeleteSelected));
        bar.Items[bar.Items.Count - 1].ForeColor = Color.LightPink;
        menu.Items[menu.Items.Count - 1].ForeColor = Color.Firebrick;
        menu.Opening += (_, e) => e.Cancel = current == null || inbox.SelectedItems.Count != 1;
        inbox.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var row = inbox.GetItemAt(e.X, e.Y);
            if (row == null) inbox.SelectedItems.Clear();
            else { row.Selected = true; row.Focused = true; }
        };
        var preferences = Theme.ActionButton("設定", (_, _) => Guard(Configure));
        preferences.Alignment = ToolStripItemAlignment.Right;
        preferences.Overflow = ToolStripItemOverflow.Never;
        bar.Items.Add(preferences);
        var contacts = Theme.ActionButton("住所録", (_, _) => Guard(() => EditAddressBook(null)));
        contacts.Alignment = ToolStripItemAlignment.Right;
        contacts.Overflow = ToolStripItemOverflow.Never;
        bar.Items.Add(contacts);
        search.TextChanged += (_, _) => Populate();
        inbox.SelectedIndexChanged += (_, _) =>
        {
            if (refreshing) return;
            if (inbox.SelectedItems.Count == 0) ClearPage();
            if (inbox.SelectedItems.Count == 1) Guard(() => Open((Item)inbox.SelectedItems[0].Tag!));
        };
        viewer.Resize += (_, _) => ResizePage(1);
        canvas.Paint += (_, e) =>
        {
            if (canvas.Image is not Image img || current == null) return;
            e.Graphics.ScaleTransform((float)canvas.Width / img.Width, (float)canvas.Height / img.Height);
            current.Data.Draw(e.Graphics, page);
        };
        Shown += (_, _) => Guard(() =>
        {
            settings = Fax.Load<Settings>("settings.json");
            timer.Start();
            StartMonitoring();
            if (!settings.DataFolder.StartsWith(@"\\")) Scan(true);
        });
        timer.Tick += (_, _) => Import();
        FormClosed += (_, _) => { timer.Dispose(); watcher?.Dispose(); capture.Cancel(); capture.Dispose(); cancel?.Cancel(); ClearPage(); };
    }

    void StartMonitoring()
    {
        watcher?.Dispose();
        watcher = null;
        capture.Cancel();
        capture.Dispose();
        capture = new();
        receiptDelay = new(TimeProvider.System);
        capturing = false;
        autoState.Visible = settings.HasAutomaticSend();
        autoState.Checked = false;
        queue.Clear();
        senderQueue.Clear();
        shared = null;
        unread.Clear();
        badge.Update(0);
        nextArchiveRefresh = DateTime.MinValue;
        connectingWatcher = false;
        Import();
    }

    // Connecting to a sleeping UNC server must not block the UI or the polling fallback.
    async void EnsureWatcher(CancellationToken token)
    {
        if (watcher != null || connectingWatcher || token.IsCancellationRequested) return;
        connectingWatcher = true;
        var folder = settings.Folder;
        FileSystemWatcher? pending = null;
        try
        {
            pending = await Task.Run(() => new FileSystemWatcher(folder), token);
            if (token.IsCancellationRequested || IsDisposed) return;
            pending.SynchronizingObject = this;
            pending.Created += (_, _) => Import();
            pending.Deleted += (_, _) => Import();
            pending.Renamed += (_, _) => Import();
            pending.Error += (sender, _) =>
            {
                if (sender != watcher) return;
                watcher?.Dispose();
                watcher = null;
            };
            await Task.Run(() => pending.EnableRaisingEvents = true, token);
            if (token.IsCancellationRequested || IsDisposed || !pending.EnableRaisingEvents) return;
            watcher = pending;
            pending = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && !IsDisposed)
                status.Text = "定期確認で監視中  " + ex.Message;
        }
        finally
        {
            pending?.Dispose();
            if (!token.IsCancellationRequested) connectingWatcher = false;
        }
    }

    async void Import()
    {
        if (capturing || IsDisposed || settings.Folder == "") return;
        var token = capture.Token;
        var config = settings;
        var delay = receiptDelay;
        capturing = true;
        openedDuringScan.Clear();
        bool storeReady = false;
        try
        {
            var present = new HashSet<string>();
            bool reconcile = shared == null || retrying;
            var (warning, pendingUnread) = await Task.Run(() =>
            {
                using var store = new FaxStore(config.DataFolder);
                storeReady = true;
                var error = store.Capture(config.Folder, token, present, config.AutoSession, reconcile, config.SenderSession, delay);
                return (error, store.UnreadInbox(config.Folder, present));
            }, token);
            if (token.IsCancellationRequested || IsDisposed || !Enabled) return;
            EnsureWatcher(token);
            bool shareChanged = shared == null || !shared.SetEquals(present);
            shared = present;
            pendingUnread.ExceptWith(openedDuringScan);
            unread = pendingUnread;
            badge.Update(unread.Count);
            if (!Archived || DateTime.UtcNow >= nextArchiveRefresh)
            {
                Scan((shareChanged && !Archived) || retrying);
                if (Archived) nextArchiveRefresh = DateTime.UtcNow.AddSeconds(15);
            }
            retrying = warning != null;
            if (warning != null) status.Text = warning;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && !IsDisposed)
            {
                retrying = true;
                receiptDelay = new(TimeProvider.System);
                watcher?.Dispose();
                watcher = null;
                if (shared != null)
                {
                    shared = null;
                    if (!Archived && Enabled) Populate();
                }
                status.Text = "取り込み再試行待ち  " + ex.Message;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                capturing = false;
                if (storeReady && !IsDisposed && Enabled && cancel == null && !autoState.Checked && config.HasAutomaticSend())
                    await SendNext(config);
            }
        }
    }

    void Guard(Action action)
    {
        try { action(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "AiFAX", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    void Scan(bool force)
    {
        if (settings.Folder == "") { status.Text = "「設定」で FAX フォルダを選んでください。"; return; }
        var folder = Archived ? settings.ArchiveFolder : settings.Folder;
        if (Archived && !Directory.Exists(folder)) Directory.CreateDirectory(folder);
        using var store = new FaxStore(settings.DataFolder);
        var files = Archived ? Mailbox.Files(folder).ToList() : store.Entries(folder);
        if (force && !capturing) Import();
        var old = items.ToDictionary(i => i.Key);
        var updated = files.Select(f =>
        {
            string key = f.Key;
            return old.TryGetValue(key, out var item) ? item : new Item(f, store.Load(key));
        }).ToList();
        if (!force && updated.SequenceEqual(items)) return;
        book = store.LoadBook();
        items = updated;
        senderQueue = settings.SenderSession == "" ? [] : store.States(settings.SenderSession);
        queue = settings.AutoSession == "" ? [] : store.States(settings.AutoSession);
        Populate();
        if (cancel == null) status.Text = $"{items.Count} 件   |   {folder}";
    }

    bool BackupOnly(Item item) => !Archived && shared != null && !shared.Contains(item.Key);

    static void ApplyReadStyle(ListViewItem row, bool read, bool backupOnly)
    {
        row.Font = (read, backupOnly) switch
        {
            (false, true) => Theme.UnreadBackup,
            (true, true) => Theme.Backup,
            (false, false) => Theme.Bold,
            _ => Theme.Normal
        };
        row.BackColor = read ? Color.White : Color.AliceBlue;
    }

    void Populate()
    {
        refreshing = true;
        inbox.BeginUpdate();
        try
        {
            inbox.Items.Clear();
            bool found = false;
            foreach (var item in items)
            {
                var a = item.Data.Analysis;
                string? senderName = book.Display(item.Origin, item.Data.Sender);
                string? category = book.Match(item.Origin, item.Data.Sender)?.Category;
                string file = Path.GetFileName(item.Path);
                if (!$"{file} {senderName} {item.Origin.Number} {category} {item.Data.Subject} {a?.Priority} {a?.Text}".Contains(search.Text, StringComparison.OrdinalIgnoreCase)) continue;
                bool backupOnly = BackupOnly(item);
                string prefix = backupOnly ? "【控えのみ】" : "";
                if (sending == item.Key) prefix += "【送信中】";
                else if (a == null)
                {
                    if (item.Data.Sender == null && book.Known(item.Origin) == null && senderQueue.TryGetValue(item.Key, out var senderState))
                        prefix += senderState == "queued" ? "【送信元判定待ち】" : "【送信元要再送】";
                    if (queue.TryGetValue(item.Key, out var state))
                        prefix += state == "queued" ? "【OCR待ち】" : "【OCR要再送】";
                }
                var row = new ListViewItem(new[] { new DateTime(item.Entry.Ticks, DateTimeKind.Utc).ToLocalTime().ToString("yy/MM/dd HH:mm"), a?.Priority ?? "未解析", senderName ?? "—", prefix + (item.Data.Subject ?? file) }) { Tag = item };
                ApplyReadStyle(row, item.Data.Read, backupOnly);
                if (item.Origin.Name != null) row.ToolTipText = "ファイル名の登録名　" + item.Origin.Name;
                else if (item.Origin.Number != null)
                    row.ToolTipText = $"FAX　{item.Origin.Number}　{category ?? (book.Shared(item.Origin) ? "共通番号・要確認" : "住所録未登録")}";
                if (a?.Priority == "高") row.ForeColor = Color.Firebrick;
                inbox.Items.Add(row);
                if (item == current) { found = true; row.Selected = true; }
            }
            if (!found) ClearPage();
        }
        finally { inbox.EndUpdate(); refreshing = false; total.Text = $"  {inbox.Items.Count} 件"; }
    }

    void ClearPage()
    {
        current = null;
        empty.Visible = true;
        title.Text = "プレビュー";
        transcript.Checked = false;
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
            if (Archived) stream = new MemoryStream(File.ReadAllBytes(item.Path));
            else
            {
                using var store = new FaxStore(settings.DataFolder);
                stream = new MemoryStream(store.Bytes(item.Key));
            }
            source = Image.FromStream(stream);
            current = item;
            zoom = 1;
            empty.Visible = false;
            title.Text = title.ToolTipText = Path.GetFileName(item.Path);
            ShowPage(0);
            ShowText();
            item.Data.Read = true;
            ApplyReadStyle(inbox.SelectedItems[0], item.Data.Read, BackupOnly(item));
            Persist();
            if (!Archived)
            {
                if (capturing) openedDuringScan.Add(item.Key);
                if (unread.Remove(item.Key)) badge.Update(unread.Count);
            }
        }
        catch { ClearPage(); throw; }
    }

    void ShowText()
    {
        if (current == null) return;
        var a = current.Data.Analysis;
        string senderName = book.Display(current.Origin, current.Data.Sender) ?? "—";
        string subject = current.Data.IdentifiedTitle is string value ? $"件名　{value}\r\n" : "";
        body.Text = Path.GetFileName(current.Path) + "\r\n\r\n" + (a == null ? $"送信元　{senderName}\r\n{subject}「AI 送信」で詳細 OCR を実行できます。" : $"{senderName}　重要度 {a.Priority}\r\n{a.Subject}\r\n\r\n{a.Text}");
    }

    void Persist()
    {
        if (current == null) return;
        using var store = new FaxStore(settings.DataFolder);
        store.Save(current.Key, current.Data);
    }
    int Count => source?.GetFrameCount(FrameDimension.Page) ?? 0;
    void ShowPage(int index)
    {
        if (index < 0 || index >= Count) return;
        var next = current!.Data.OrientedPage(source!, index);
        canvas.Image?.Dispose();
        canvas.Image = next;
        page = index;
        counter.Text = $"{page + 1} / {Count}";
        viewer.AutoScrollPosition = Point.Empty;
        ResizePage(1);
    }

    void RotateLeft()
    {
        if (current == null || canvas.Image == null || source == null) return;
        var data = current.Data;
        var rotated = data.RotatedLeft(page, canvas.Image.Width);
        var next = rotated.OrientedPage(source, page);
        try
        {
            using var store = new FaxStore(settings.DataFolder);
            store.Save(current.Key, rotated);
        }
        catch { next.Dispose(); throw; }
        data.LeftTurns = rotated.LeftTurns;
        data.Marks = rotated.Marks;
        data.Ink = rotated.Ink;
        var old = canvas.Image;
        canvas.Image = next;
        old.Dispose();
        transcript.Checked = false;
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

    async Task AnalyzeFirstPage(AnalysisKind kind)
    {
        if (cancel != null || current is not Item target || stream == null) return;
        var config = settings;
        if (kind == AnalysisKind.Sender && book.Known(target.Origin) is string known)
        {
            MessageBox.Show(this, $"送信元は「{known}」です。ファイル名または住所録から判定できたため AI 送信は省略しました。", "送信元");
            return;
        }
        if (kind == AnalysisKind.Sender && target.Data.Analysis != null && !book.Shared(target.Origin))
        {
            MessageBox.Show(this, "詳細 OCR 済みです。送信元の更新には「AI 送信」を使用してください。");
            return;
        }
        if (string.IsNullOrWhiteSpace(config.SenderModel)) { MessageBox.Show(this, "設定で送信元特定用のモデルを選択してください。"); return; }
        Uri endpoint;
        try { endpoint = config.Endpoint(); } catch (Exception ex) { MessageBox.Show(this, ex.Message); return; }
        string action = kind == AnalysisKind.Title ? "AIタイトル取得" : "送信元を特定";
        string candidates = kind == AnalysisKind.Sender && book.Shared(target.Origin) ? "同じ番号の候補名も送信します。\n" : "";
        string purpose = kind == AnalysisKind.Title ? "件名を更新" : "送信元を特定";
        if (MessageBox.Show(this, $"{Path.GetFileName(target.Path)} の先頭 1 ページを送信して{purpose}します。\n{candidates}{endpoint}\n{config.SenderModel}\n利用料金が発生する場合があります。続行しますか？",
            action, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (current == target && cancel == null && stream != null)
            await RunAnalysis(target.Key, target.Origin, stream.ToArray(), config, false, kind);
    }

    async Task Analyze()
    {
        if (cancel != null || current is not Item target) return;
        var config = settings;
        if (string.IsNullOrWhiteSpace(config.Model)) { MessageBox.Show(this, "設定で詳細 OCR 用のモデルを選択してください。"); return; }
        Uri endpoint;
        try { endpoint = config.Endpoint(); } catch (Exception ex) { MessageBox.Show(this, ex.Message); return; }
        string candidates = book.Shared(target.Origin) ? "同じ番号の候補名も送信します。\n" : "";
        string mode = Count == 1 ? "1 回" : config.SendTogether ? "一括送信（1 回）" : $"分割送信（{Count} 回）";
        if (MessageBox.Show(this, $"{Path.GetFileName(target.Path)} の原本全 {Count} ページを LiteLLM に送信します。利用料金が発生する場合があります。既存の解析結果を更新します。\n送信方法　{mode}\n{candidates}{endpoint}\n{config.Model}\n続行しますか？", "AI 解析", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (current != target || cancel != null) return;
        await RunAnalysis(target.Key, target.Origin, stream!.ToArray(), config, false);
    }

    async Task SendNext(Settings config)
    {
        bool senderOnly = false;
        try
        {
            string? id;
            byte[] bytes;
            FaxOrigin origin;
            using (var store = new FaxStore(config.DataFolder))
            {
                id = store.Claim(config.SenderSession, senderOnly: true);
                senderOnly = id != null;
                id ??= store.Claim(config.AutoSession);
                if (id == null) return;
                origin = FaxOrigin.Parse(store.InboxPath(id));
                book = store.LoadBook();
                bytes = store.Bytes(id);
            }
            (senderOnly ? senderQueue : queue)[id] = "attempted";
            await RunAnalysis(id, origin, bytes, config, true, senderOnly ? AnalysisKind.Sender : AnalysisKind.Detail);
        }
        catch (Exception ex)
        {
            var diagnostics = new AiDiagnostics { Stage = "自動送信の準備" };
            bool saved = AiDiagnostics.TrySave(diagnostics.Report(config, true, ex, senderOnly ? AnalysisKind.Sender : AnalysisKind.Detail));
            if (!IsDisposed) status.Text = "自動送信エラー  " + ex.Message + (saved ? "" : "（ログ保存失敗）");
        }
    }

    async Task RunAnalysis(string id, FaxOrigin origin, byte[] bytes, Settings config, bool automatic, AnalysisKind kind = AnalysisKind.Detail)
    {
        using var cts = new CancellationTokenSource();
        var diagnostics = new AiDiagnostics();
        mailbox.Enabled = false;
        cancel = cts;
        try
        {
            sending = id;
            if (automatic) Populate();
            var progress = new Progress<string>(s => { if (cancel == cts) status.Text = (automatic ? "自動 AI 送信  " : "") + s; });
            Result? result = null;
            string? name = null;
            if (kind != AnalysisKind.Detail)
            {
                status.Text = kind == AnalysisKind.Title ? "AIタイトル取得中（先頭 1 ページ）" : "送信元を特定中（先頭 1 ページ）";
                name = await Task.Run(async () =>
                {
                    using var client = config.Connect();
                    return await Fax.ReadFirstPage(client, bytes, config, cts.Token, diagnostics, kind, book, origin);
                });
            }
            else result = await Task.Run(() => Fax.Analyze(bytes, config, progress, cts.Token, diagnostics, book, origin));
            if (IsDisposed) return;
            cts.Token.ThrowIfCancellationRequested();
            diagnostics.Stage = "解析結果の保存";
            var target = items.FirstOrDefault(item => item.Key == id);
            using (var store = new FaxStore(config.DataFolder))
            {
                var data = store.Load(id);
                if (result != null)
                {
                    data.ApplyAnalysis(result);
                    // Conflicting or inconclusive OCR must not inherit an earlier guess on a shared line.
                    if (book.Shared(origin) && result.Sender == "不明") data.Analysis = result;
                }
                else if (kind == AnalysisKind.Title) data.ApplyTitle(name!);
                else if (book.Shared(origin))
                {
                    if (data.Analysis != null) data.Analysis = data.Analysis with { Sender = name! };
                    else data.IdentifiedSender = name;
                }
                else if (data.Analysis == null && (name != "不明" || data.Sender == null)) data.IdentifiedSender = name;
                if (kind == AnalysisKind.Title) store.Save(id, data);
                else book = store.SaveWithSender(id, data, origin, result?.Sender ?? name);
                if (target != null)
                {
                    target.Data.Analysis = data.Analysis;
                    target.Data.IdentifiedTitle = data.IdentifiedTitle;
                    target.Data.IdentifiedSender = data.IdentifiedSender;
                }
            }
            ShowText();
            status.Text = kind == AnalysisKind.Title ? "件名を更新しました。" : kind == AnalysisKind.Sender ? "送信元の判定が完了しました。" : "解析完了。重要な情報は原本と照合してください。";
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            bool stopped = cts.IsCancellationRequested;
            var detail = stopped ? "解析中止" : ex is OperationCanceledException
                ? $"タイムアウト（送信 1 回 {config.TimeoutMinutes} 分）" : ex.Message;
            status.Text = (automatic ? "自動 AI 送信  " : "") + detail;
            if (automatic && stopped) autoState.Checked = true;
            if (!stopped)
            {
                string report = diagnostics.Report(config, automatic, ex, kind);
                bool saved = AiDiagnostics.TrySave(report);
                if (!saved) status.Text += "（ログ保存失敗）";
                if (!automatic)
                    MessageBox.Show(this, $"{detail}\n\n{report}\n\n{(saved ? AiDiagnostics.LogPath : "ログを保存できませんでした。")}",
                        "解析エラー", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        finally
        {
            sending = null;
            cancel = null;
            if (!IsDisposed) { mailbox.Enabled = true; Populate(); }
        }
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

    void EditAddressBook(Item? item)
    {
        if (cancel != null) { MessageBox.Show(this, "解析終了後に住所録を開いてください。"); return; }
        using (var store = new FaxStore(settings.DataFolder)) book = store.LoadBook();
        using var dialog = new AddressBookForm(settings.DataFolder, book, item?.Origin, item?.Data.Sender);
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            using var store = new FaxStore(settings.DataFolder);
            book = store.LoadBook();
            status.Text = $"住所録を保存しました　{book.Contacts.Count} 件";
        }
        Populate();
        ShowText();
    }

    void Configure()
    {
        if (cancel != null) { MessageBox.Show(this, "解析終了後に設定を変更してください。"); return; }
        using var dialog = new Preferences(settings);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        settings = dialog.Value;
        ClearPage();
        items.Clear();
        Populate();
        status.Text = "設定を保存しました。受信フォルダに接続中…";
        StartMonitoring();
        // Show local backups immediately even when the incoming share is offline.
        if (!Archived && !settings.DataFolder.StartsWith(@"\\")) Scan(true);
    }

    void Edit()
    {
        if (current is not Item item || canvas.Image == null) return;
        var original = item.Data.Marks.GetValueOrDefault(page) ?? [];
        using var editor = new Editor(canvas.Image, page, original);
        editor.DrawInk += g => item.Data.DrawInk(g, page);
        if (editor.ShowDialog(this) != DialogResult.OK) return;
        item.Data.Marks[page] = editor.Marks;
        try { Persist(); } catch { item.Data.Marks[page] = original; throw; }
        transcript.Checked = false;
        canvas.Invalidate();
    }

    void MoveSelected()
    {
        if (current is not Item item || stream == null) return;
        if (cancel != null) { MessageBox.Show(this, "AI 送信の終了後に移動してください。"); return; }
        Persist();
        string target = Mailbox.Move(item.Entry, stream.ToArray(), Archived ? settings.Folder : settings.ArchiveFolder, settings.DataFolder, Archived);
        ClearPage();
        items.Remove(item);
        Populate();
        status.Text = "移動しました  " + target;
    }

    void DeleteSelected()
    {
        if (current is not Item item || stream == null) return;
        if (cancel != null) { MessageBox.Show(this, "AI 送信の終了後に削除してください。"); return; }
        if (MessageBox.Show(this, $"対象の原本（存在する場合）と控え・解析結果・書き込みを完全に削除します。ごみ箱には残りません。\n\n{item.Path}\n\n削除しますか？", "FAX の完全削除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        using var store = new FaxStore(settings.DataFolder);
        if (Mailbox.OriginalPresent(store, item.Entry))
        {
            using var file = Mailbox.OpenVerified(store, item.Path, item.Key, stream.ToArray());
            File.Delete(item.Path);
        }
        store.Remove(item.Key);
        ClearPage();
        items.Remove(item);
        Populate();
        status.Text = "削除しました";
    }
}

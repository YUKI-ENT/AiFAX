namespace AiFAX;

sealed class AddressBookForm : Form
{
    readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackgroundColor = Color.White,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2, ColumnHeadersHeight = 34
    };
    readonly TextBox[] fields = Enumerable.Range(0, 5).Select(_ => new TextBox
    {
        Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill
    }).ToArray();
    readonly AddressBook original;
    readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    readonly DataGridViewComboBoxColumn category = new()
    {
        HeaderText = "分類", FillWeight = 21, SortMode = DataGridViewColumnSortMode.Automatic,
        DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox, FlatStyle = FlatStyle.Standard,
        AutoComplete = false
    };

    public AddressBookForm(string folder, AddressBook book, FaxOrigin? selected = null, string? suggested = null)
    {
        original = book;
        Text = "AiFAX   /   住所録";
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Normal;
        ForeColor = Theme.Navy;
        BackColor = Color.White;
        ClientSize = new(820, 590);
        MinimumSize = new(680, 500);
        Padding = new(14);
        var contacts = new TabPage("  住所録  ") { Padding = new(10), BackColor = Color.White };
        var own = new TabPage("  自施設情報  ") { Padding = new(12), BackColor = Color.White };
        tabs.TabPages.AddRange([contacts, own]);
        Controls.Add(tabs);

        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 57, Padding = new(0, 10, 0, 0), FlowDirection = FlowDirection.RightToLeft };
        var save = new Button { Text = "保存", Width = 120, Height = 36, FlatStyle = FlatStyle.Flat, BackColor = Theme.Blue, ForeColor = Color.White };
        var close = new Button { Text = "キャンセル", Width = 120, Height = 36, DialogResult = DialogResult.Cancel };
        footer.Controls.AddRange([save, close]);
        Controls.Add(footer);
        CancelButton = close;
        save.Click += (_, _) =>
        {
            try
            {
                if (!grid.EndEdit()) return;
                var edited = EditedBook();
                using var store = new FaxStore(folder);
                store.SaveBook(original, edited);
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "住所録", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };

        grid.RowTemplate.Height = 32;
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.AliceBlue;
        grid.DefaultCellStyle.SelectionBackColor = Theme.Blue;
        category.Items.AddRange(book.Contacts.Select(c => c.Category).Append("未分類").Distinct().Order().ToArray());
        grid.Columns.AddRange(
            new DataGridViewTextBoxColumn { HeaderText = "FAX番号", FillWeight = 25 },
            new DataGridViewTextBoxColumn { HeaderText = "名前", FillWeight = 40 },
            category,
            new DataGridViewTextBoxColumn { HeaderText = "登録", FillWeight = 14, ReadOnly = true });
        grid.EditingControlShowing += (_, e) =>
        {
            if (e.Control is not ComboBox combo) return;
            combo.DropDownStyle = ComboBoxStyle.DropDown;
            combo.TextUpdate -= CategoryTyped;
            combo.TextUpdate += CategoryTyped;
        };
        grid.CellClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == category.Index && !grid.IsCurrentCellInEditMode)
                grid.BeginEdit(true);
        };
        grid.CellParsing += (_, e) =>
        {
            if (e.ColumnIndex != category.Index || !grid.IsCurrentCellInEditMode) return;
            string value = e.Value?.ToString()?.Trim() ?? "";
            if (value.Length == 0) value = "未分類";
            if (!category.Items.Contains(value)) category.Items.Add(value);
            e.Value = value;
            e.ParsingApplied = true;
        };
        foreach (var contact in book.Contacts)
            grid.Rows.Add(contact.Number, contact.Name, contact.Category, contact.Automatic ? "AI登録" : "手動");
        var tools = Theme.Strip();
        var search = new ToolStripTextBox { AutoSize = false, Width = 210 };
        search.TextBox.PlaceholderText = "番号・名前・分類を検索";
        tools.Items.Add(search);
        tools.Items.Add(Theme.ActionButton("次を検索", (_, _) => FindNext(search.Text)));
        search.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            FindNext(search.Text);
        };
        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add(Theme.ActionButton("追加", (_, _) => Add("", "")));
        tools.Items.Add(Theme.ActionButton("同じ番号で追加", (_, _) =>
        {
            if (grid.CurrentRow?.Cells[0].Value is string number) Add(number, "");
        }));
        tools.Items.Add(Theme.ActionButton("削除", (_, _) =>
        {
            if (grid.CurrentRow is not DataGridViewRow row) return;
            if (MessageBox.Show(this, $"{row.Cells[0].Value}　{row.Cells[1].Value}\n住所録から削除しますか？",
                "住所録", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                grid.Rows.Remove(row);
        }));
        contacts.Controls.Add(grid);
        contacts.Controls.Add(tools);
        contacts.Controls.Add(new Label { Dock = DockStyle.Bottom, Height = 40, TextAlign = ContentAlignment.MiddleLeft,
            Text = "分類はリストから選択、または直接入力できます。共通番号は施設ごとに行を追加してください。" });

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6 };
        layout.ColumnStyles.Add(new(SizeType.Absolute, 130));
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Absolute, 58));
        var help = new Label { Dock = DockStyle.Fill, Text = "1行に1件ずつ入力してください。該当する送信元候補は自施設として扱い、AIによる住所録登録から除外します。短い名前や一般的な単語は誤判定の原因になります。", ForeColor = Theme.Blue };
        layout.Controls.Add(help, 0, 0);
        layout.SetColumnSpan(help, 2);
        string[] labels = ["施設名・別名", "氏名", "電話番号", "FAX番号", "その他の語句"];
        string[] values = [book.Own.Names, book.Own.People, book.Own.Phones, book.Own.Faxes, book.Own.Other];
        for (int i = 0; i < fields.Length; i++)
        {
            layout.RowStyles.Add(new(SizeType.Percent, 20));
            layout.Controls.Add(new Label { Text = labels[i], Font = Theme.Bold, AutoSize = true }, 0, i + 1);
            fields[i].Text = values[i];
            layout.Controls.Add(fields[i], 1, i + 1);
        }
        own.Controls.Add(layout);
        Shown += (_, _) =>
        {
            if (selected?.Number is not string number) return;
            if (book.ForNumber(number).Count > 0)
            {
                search.Text = number;
                var matched = book.Match(selected, suggested);
                if (matched != null)
                    grid.CurrentCell = grid.Rows.Cast<DataGridViewRow>().First(r =>
                        (string)r.Cells[0].Value! == number && (string)r.Cells[1].Value! == matched.Name).Cells[1];
                else FindNext(number);
            }
            else Add(number, book.Usable(suggested) ? suggested! : "");
        };
    }

    void CategoryTyped(object? sender, EventArgs e) => grid.NotifyCurrentCellDirty(true);

    void Add(string number, string name)
    {
        int row = grid.Rows.Add(number, name, "未分類", "新規");
        grid.CurrentCell = grid.Rows[row].Cells[number == "" ? 0 : 1];
        grid.Focus();
        grid.BeginEdit(true);
    }

    void FindNext(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return;
        var number = FaxOrigin.NormalizeNumber(query);
        for (int i = 1; i <= grid.Rows.Count; i++)
        {
            var row = grid.Rows[((grid.CurrentRow?.Index ?? -1) + i) % grid.Rows.Count];
            if (number != null ? number != row.Cells[0].Value?.ToString() :
                !row.Cells.Cast<DataGridViewCell>().Any(c => c.Value?.ToString()?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) == true)) continue;
            grid.CurrentCell = row.Cells[1];
            return;
        }
        MessageBox.Show(this, "該当する登録はありません。", "住所録");
    }

    AddressBook EditedBook()
    {
        Dictionary<(string Number, string Name),Contact> entries = [];
        foreach (DataGridViewRow row in grid.Rows)
        {
            string Cell(int i) => row.Cells[i].Value?.ToString()?.Trim() ?? "";
            if (Cell(0) == "" && Cell(1) == "" && Cell(3) == "新規") continue;
            var number = FaxOrigin.NormalizeNumber(Cell(0));
            if (number == null || Cell(1) == "" || entries.ContainsKey((number, Cell(1))))
            {
                tabs.SelectedIndex = 0;
                grid.CurrentCell = row.Cells[number != null && Cell(1) == "" ? 1 : 0];
                throw new ArgumentException(number == null ? "FAX番号を確認してください。" :
                    Cell(1) == "" ? "名前を入力してください。" : $"FAX番号 {number} と名前「{Cell(1)}」の組み合わせが重複しています。");
            }
            var entry = new Contact(number, Cell(1), Cell(2) == "" ? "未分類" : Cell(2));
            var old = original.ForNumber(number).FirstOrDefault(c => c.Name == entry.Name);
            entries.Add((number, entry.Name), old != null && old.Category == entry.Category ? old : entry);
        }
        try
        {
            return new(entries.Values, new(fields[0].Text, fields[1].Text, fields[2].Text, fields[3].Text, fields[4].Text));
        }
        catch (ArgumentException) { tabs.SelectedIndex = 1; throw; }
    }
}

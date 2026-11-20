namespace ImapMcp.Desktop;

internal sealed class SettingsForm : Form
{
    private readonly SettingsStore settings;
    private readonly MailBroker broker;
    private readonly Action settingsChanged;
    private readonly ListBox accountList = new() { Dock = DockStyle.Fill, DisplayMember = nameof(MailAccount.Name) };
    private readonly TextBox name = new() { MaxLength = 80 };
    private readonly TextBox host = new() { MaxLength = 253 };
    private readonly NumericUpDown port = new() { Minimum = 1, Maximum = 65535, Value = 993 };
    private readonly TextBox userName = new() { MaxLength = 512 };
    private readonly TextBox password = PasswordBox();
    private readonly TextBox executable = new();
    private readonly TextBox tunnelId = new() { MaxLength = 44 };
    private readonly TextBox runtimeKey = PasswordBox();
    private readonly Label accountStatus = Ui.Label("");
    private readonly Label tunnelStatus = Ui.Label("");
    private readonly Button remove;
    private Guid editingId;
    private bool loadingList;

    public SettingsForm(SettingsStore settings, MailBroker broker, Action settingsChanged)
    {
        this.settings = settings;
        this.broker = broker;
        this.settingsChanged = settingsChanged;
        Text = "ImapMcp — 設定";
        ClientSize = new Size(690, 425);
        MinimumSize = new Size(610, 414);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;

        remove = Ui.Button("削除", (_, _) => RemoveAccount());
        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildAccountTab());
        tabs.TabPages.Add(BuildTunnelTab());
        Controls.Add(tabs);

        accountList.SelectedIndexChanged += (_, _) =>
        {
            if (!loadingList && accountList.SelectedItem is MailAccount selected)
                EditAccount(selected);
        };
        LoadAccounts(settings.Current.Accounts.FirstOrDefault()?.Id);
        executable.Text = settings.Current.Tunnel.Executable;
        tunnelId.Text = settings.Current.Tunnel.Id;
        UpdateTunnelKeyStatus();
    }

    private TabPage BuildAccountTab()
    {
        var tab = new TabPage("IMAPアカウント") { Padding = new Padding(12) };
        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 166));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var listPanel = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, Dock = DockStyle.Fill };
        listPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        listPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        listPanel.Controls.Add(accountList, 0, 0);
        listPanel.Controls.Add(Ui.Buttons(Ui.Button("新規", (_, _) => LoadAccounts(null)), remove), 0, 1);
        split.Controls.Add(listPanel, 0, 0);

        var fields = Fields();
        AddField(fields, "表示名", name);
        AddField(fields, "IMAPホスト", host);
        AddField(fields, "ポート（TLS）", port);
        AddField(fields, "ユーザー名", userName);
        AddField(fields, "パスワード", password);
        AddFullRow(fields, Ui.Buttons(Ui.Button("接続テスト", async (_, _) => await TestAccountAsync()),
            Ui.Button("アカウントを保存", (_, _) => SaveAccount())));
        AddFullRow(fields, accountStatus);
        var scroll = new Panel { AutoScroll = true, Dock = DockStyle.Fill };
        scroll.Controls.Add(fields);
        split.Controls.Add(scroll, 1, 0);
        tab.Controls.Add(split);
        return tab;
    }

    private TabPage BuildTunnelTab()
    {
        var tab = new TabPage("Secure MCP Tunnel") { Padding = new Padding(12), AutoScroll = true };
        var fields = Fields();
        var executableRow = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        executableRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        executableRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        executable.Dock = DockStyle.Fill;
        executableRow.Controls.Add(executable, 0, 0);
        executableRow.Controls.Add(Ui.Button("参照…", (_, _) =>
        {
            using var picker = new OpenFileDialog { Filter = "実行ファイル (*.exe)|*.exe", CheckFileExists = true };
            if (picker.ShowDialog(this) == DialogResult.OK)
                executable.Text = picker.FileName;
        }), 1, 0);
        AddField(fields, "tunnel-client.exe", executableRow);
        AddField(fields, "トンネルID", tunnelId);
        AddField(fields, "実行用APIキー", runtimeKey);
        AddFullRow(fields, Ui.Buttons(Ui.Button("トンネル設定を保存", (_, _) => SaveTunnel())));
        AddFullRow(fields, tunnelStatus);
        AddFullRow(fields, Ui.Label("実行中のトンネルには、停止して次に開始したときに設定が反映されます。"));
        tab.Controls.Add(fields);
        return tab;
    }

    private void LoadAccounts(Guid? selectedId)
    {
        loadingList = true;
        try
        {
            accountList.Items.Clear();
            foreach (var account in settings.Current.Accounts.OrderBy(account => account.Name))
            {
                var index = accountList.Items.Add(account);
                if (account.Id == selectedId)
                    accountList.SelectedIndex = index;
            }
        }
        finally
        {
            loadingList = false;
        }
        EditAccount(accountList.SelectedItem as MailAccount);
    }

    private void EditAccount(MailAccount? account)
    {
        editingId = account?.Id ?? Guid.NewGuid();
        name.Text = account?.Name ?? "";
        host.Text = account?.Host ?? "";
        port.Value = account?.Port ?? 993;
        userName.Text = account?.UserName ?? "";
        password.Clear();
        password.PlaceholderText = account is null ? "" : "空欄で既存のパスワードを使用";
        accountStatus.Text = "";
        remove.Enabled = account is not null;
    }

    private MailAccount ReadAccount()
    {
        var label = name.Text.Trim();
        var server = host.Text.Trim();
        var user = userName.Text.Trim();
        if (label.Length == 0 || Uri.CheckHostName(server) == UriHostNameType.Unknown || user.Length == 0)
            throw new ArgumentException("表示名、IMAPホスト名、ユーザー名を入力してください。");
        var revision = settings.Current.Accounts.FirstOrDefault(account => account.Id == editingId)?.Revision ?? Guid.Empty;
        return new MailAccount(editingId, revision, label, server, (int)port.Value, user);
    }

    private void SaveAccount()
    {
        try
        {
            var account = ReadAccount();
            settings.SaveAccount(account, NullIfEmpty(password.Text));
            LoadAccounts(account.Id);
            accountStatus.Text = "保存しました。";
            settingsChanged();
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex.Message);
        }
    }

    private async Task TestAccountAsync()
    {
        Enabled = false;
        accountStatus.Text = "接続テスト中…";
        try
        {
            await broker.TestAsync(SettingsStore.LoginForTest(ReadAccount(), NullIfEmpty(password.Text)));
            if (!IsDisposed)
                accountStatus.Text = "TLS接続とIMAP認証に成功しました。";
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                accountStatus.Text = ex.Message;
        }
        finally
        {
            if (!IsDisposed)
            {
                Enabled = true;
                settingsChanged();
            }
        }
    }

    private void RemoveAccount()
    {
        if (accountList.SelectedItem is not MailAccount account ||
            MessageBox.Show(this, $"{account.Name} の接続設定と保存済みパスワードを削除しますか？",
                "アカウントの削除", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        try
        {
            settings.RemoveAccount(account.Id);
            LoadAccounts(settings.Current.Accounts.FirstOrDefault()?.Id);
            settingsChanged();
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex.Message);
        }
    }

    private void SaveTunnel()
    {
        try
        {
            var path = executable.Text.Trim();
            var id = tunnelId.Text.Trim();
            if ((path.Length > 0 || id.Length > 0) &&
                (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !TunnelClient.IsTunnelId(id)))
                throw new ArgumentException("有効な実行ファイルとトンネルIDを指定してください。");
            settings.SaveTunnel(new TunnelSettings(path, id), NullIfEmpty(runtimeKey.Text.Trim()));
            runtimeKey.Clear();
            UpdateTunnelKeyStatus();
            tunnelStatus.Text = $"設定を保存しました。{tunnelStatus.Text}";
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex.Message);
        }
    }

    private void UpdateTunnelKeyStatus()
    {
        try
        {
            var saved = !string.IsNullOrEmpty(CredentialStore.Read(CredentialStore.TunnelKey));
            tunnelStatus.Text = saved ? "実行用APIキーはWindows資格情報マネージャーに登録済みです。" : "実行用APIキーは未登録です。";
            runtimeKey.PlaceholderText = saved ? "空欄で既存のキーを使用" : "";
        }
        catch (Exception ex)
        {
            tunnelStatus.Text = $"保存済みキーを確認できません。{ex.Message}";
        }
    }

    private static TableLayoutPanel Fields()
    {
        var table = new TableLayoutPanel { Padding = new Padding(8), AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2 };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return table;
    }

    private static void AddField(TableLayoutPanel fields, string label, Control input)
    {
        var row = fields.RowCount++;
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.Controls.Add(Ui.Label(label), 0, row);
        input.Dock = DockStyle.Fill;
        fields.Controls.Add(input, 1, row);
    }

    private static void AddFullRow(TableLayoutPanel fields, Control control)
    {
        var row = fields.RowCount++;
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.Controls.Add(control, 0, row);
        fields.SetColumnSpan(control, 2);
    }

    private static TextBox PasswordBox() => new() { UseSystemPasswordChar = true, MaxLength = 1280 };
    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;
}

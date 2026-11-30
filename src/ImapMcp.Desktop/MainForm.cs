using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace ImapMcp.Desktop;

internal sealed class MainForm : Form
{
    private readonly SettingsStore settings;
    private readonly bool startInTray;
    private readonly CancellationTokenSource shutdown = new();
    private readonly MailBroker broker;
    private readonly PipeListener listener;
    private readonly TunnelClient tunnel = new();
    private readonly Label status = Ui.Label("ローカルMCPを準備しています");
    private readonly ListView accounts = CreateList(("IMAPアカウント", 190), ("最終接続結果", 240), ("書き込み権限", 200));
    private readonly ListView pending = CreateList(("アカウント", 140), ("フォルダー", 170), ("操作", 210), ("UID", 95));
    private readonly NotifyIcon tray;
    private readonly ContextMenuStrip trayMenu = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private readonly Button tunnelButton;
    private readonly Button revokeButton;
    private readonly Button reviewButton;
    private SettingsForm? settingsWindow;
    private ApprovalForm? approval;
    private bool notificationsAvailable;
    private bool checking;
    private bool closing;
    private bool disposed;

    public MainForm(SettingsStore settings, bool startInTray)
    {
        this.settings = settings;
        this.startInTray = startInTray;
        broker = new MailBroker(settings, shutdown.Token);
        listener = new PipeListener(broker, shutdown.Token);
        Text = "ImapMcp";
        Icon = SystemIcons.Application;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(740, 510);
        MinimumSize = new Size(650, 440);
        AutoScaleMode = AutoScaleMode.Dpi;
        if (startInTray)
        {
            ShowInTaskbar = false;
            WindowState = FormWindowState.Minimized;
        }

        tunnelButton = Ui.Button("トンネル開始", (_, _) => ToggleTunnel());
        revokeButton = Ui.Button("書き込み許可を解除", (_, _) =>
        {
            if (SelectedId(accounts) is { } id)
                broker.Revoke(id);
            RefreshLists();
        });
        reviewButton = Ui.Button("要求を確認", (_, _) => OpenSelectedRequest());
        var layout = new TableLayoutPanel
        {
            Padding = new Padding(16), ColumnCount = 1, RowCount = 8,
            Dock = DockStyle.Fill
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 52));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(status, 0, 0);
        layout.Controls.Add(Ui.Buttons(tunnelButton, Ui.Button("設定…", (_, _) => OpenSettings())), 0, 1);
        layout.Controls.Add(Ui.Label("IMAPアカウント", heading: true), 0, 2);
        layout.Controls.Add(accounts, 0, 3);
        layout.Controls.Add(Ui.Buttons(revokeButton), 0, 4);
        layout.Controls.Add(Ui.Label("承認待ちの書き込み要求", heading: true), 0, 5);
        layout.Controls.Add(pending, 0, 6);
        layout.Controls.Add(Ui.Buttons(reviewButton), 0, 7);
        Controls.Add(layout);

        accounts.SelectedIndexChanged += (_, _) => UpdateSelection();
        pending.SelectedIndexChanged += (_, _) => UpdateSelection();
        pending.DoubleClick += (_, _) => OpenSelectedRequest();
        trayMenu.Items.Add("メイン画面を開く", null, (_, _) => RestoreWindow());
        trayMenu.Items.Add("設定…", null, (_, _) => OpenSettings());
        trayMenu.Items.Add("終了", null, (_, _) => { closing = true; Close(); });
        tray = new NotifyIcon { Text = "ImapMcp", Icon = Icon, ContextMenuStrip = trayMenu, Visible = true };
        tray.DoubleClick += (_, _) => RestoreWindow();
        tray.BalloonTipClicked += (_, _) => OpenSelectedRequest();
        timer.Tick += async (_, _) => await RefreshStatusAsync();
        FormClosing += (_, args) =>
        {
            if (!closing && args.CloseReason == CloseReason.UserClosing)
            {
                args.Cancel = true;
                Hide();
            }
        };
        UpdateSelection();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        broker.ApprovalRequested += OnApprovalRequested;
        try
        {
            AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
            AppNotificationManager.Default.Register();
            notificationsAvailable = true;
        }
        catch (Exception)
        {
            // The tray can still present a clickable notification if registration is unavailable.
        }
        listener.Start();
        timer.Start();
        if (startInTray)
        {
            Hide();
            try { tunnel.Start(settings.Current.Tunnel); }
            catch (Exception ex)
            {
                tray.ShowBalloonTip(5000, "ImapMcpのトンネルを開始できません", ex.Message, ToolTipIcon.Error);
            }
        }
        RefreshLists();
        _ = RefreshStatusAsync();
    }

    private async Task RefreshStatusAsync()
    {
        if (checking || disposed)
            return;
        checking = true;
        try
        {
            var tunnelStatus = await tunnel.CheckAsync();
            if (disposed)
                return;
            status.Text = $"ローカルMCP  {(listener.IsRunning ? "受付中" : "停止")}    |    トンネル  {tunnelStatus}";
            tunnelButton.Text = tunnel.IsRunning ? "トンネル停止" : "トンネル開始";
            RefreshLists();
        }
        finally
        {
            checking = false;
        }
    }

    private void RefreshLists()
    {
        UpdateList(accounts, settings.Current.Accounts.Select(account =>
        {
            var remaining = broker.RemainingPermission(account);
            var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
            var permission = seconds > 0
                ? $"移動を許可  残り {seconds / 60:D2}:{seconds % 60:D2}"
                : "読み取り専用";
            return (account.Id, new[] { account.Name, broker.ConnectionStatus(account), permission });
        }));
        UpdateList(pending, broker.PendingWrites().Select(request => (request.RequestId, new[]
        {
            request.Account, request.Source,
            request.IsMove ? $"移動先  {request.Destination}" : request.ActionText,
            request.Uid.ToString()
        })));
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var account = settings.Current.Accounts.FirstOrDefault(item => item.Id == SelectedId(accounts));
        revokeButton.Enabled = account is not null && broker.RemainingPermission(account) > TimeSpan.Zero;
        reviewButton.Enabled = pending.SelectedItems.Count > 0;
    }

    private void ToggleTunnel()
    {
        try
        {
            if (tunnel.IsRunning)
                tunnel.Stop();
            else
                tunnel.Start(settings.Current.Tunnel);
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex.Message);
        }
        _ = RefreshStatusAsync();
    }

    private void OpenSettings()
    {
        RestoreWindow();
        if (settingsWindow is not null)
        {
            settingsWindow.Activate();
            return;
        }
        settingsWindow = new SettingsForm(settings, broker, RefreshLists);
        settingsWindow.FormClosed += (_, _) => settingsWindow = null;
        settingsWindow.Show(this);
    }

    private void OnApprovalRequested(WriteView request) => PostToUi(() =>
    {
        RefreshLists();
        var text = request.IsMove
            ? "メール移動の要求があります。クリックして確認してください。"
            : $"「{request.ActionText}」要求があります。クリックして確認してください。";
        if (notificationsAvailable)
        {
            try
            {
                var notification = new AppNotificationBuilder()
                    .AddText("ImapMcpの書き込み承認")
                    .AddText(text)
                    .AddArgument("request", request.RequestId.ToString("D"))
                    .BuildNotification();
                AppNotificationManager.Default.Show(notification);
            }
            catch (Exception)
            {
                NotifyViaTray(text);
            }
        }
        else
        {
            NotifyViaTray(text);
        }
        if (approval is null)
            OpenApproval(request.RequestId);
    });

    private void NotifyViaTray(string text) => tray.ShowBalloonTip(5000, "ImapMcpの書き込み承認", text, ToolTipIcon.Info);

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        const string prefix = "request=";
        if (args.Argument.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParse(args.Argument[prefix.Length..], out var id))
            PostToUi(() => OpenApproval(id));
    }

    private void PostToUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        try { BeginInvoke(() => { if (!disposed) action(); }); }
        catch (InvalidOperationException) { }
    }

    private void OpenSelectedRequest()
    {
        if ((SelectedId(pending) ?? broker.PendingWrites().FirstOrDefault()?.RequestId) is { } id)
            OpenApproval(id);
    }

    private void OpenApproval(Guid id)
    {
        if (approval is { } existing)
        {
            if (existing.RequestId == id)
            {
                existing.Activate();
                return;
            }
            existing.Close();
        }
        var request = broker.PendingWrites().FirstOrDefault(candidate => candidate.RequestId == id);
        if (request is null)
        {
            RestoreWindow();
            return;
        }

        approval = new ApprovalForm(request, choice =>
        {
            if (!broker.Resolve(id, choice))
                Ui.Error(this, "この要求はすでに失効したか、処理されています。");
            RefreshLists();
        });
        approval.FormClosed += (_, _) => approval = null;
        if (Visible)
            approval.Show(this);
        else
            approval.Show();
        approval.Activate();
    }

    private void RestoreWindow()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
    }

    private static Guid? SelectedId(ListView list) =>
        list.SelectedItems.Count > 0 && list.SelectedItems[0].Tag is Guid id ? id : null;

    private static ListView CreateList(params (string Text, int Width)[] columns)
    {
        var list = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
            MultiSelect = false, HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable
        };
        foreach (var column in columns)
            list.Columns.Add(column.Text, column.Width);
        return list;
    }

    private static void UpdateList(ListView list, IEnumerable<(Guid Id, string[] Text)> rows)
    {
        var data = rows.ToArray();
        if (list.Items.Count == data.Length && list.Items.Cast<ListViewItem>().Zip(data).All(pair =>
                Equals(pair.First.Tag, pair.Second.Id) &&
                pair.First.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(item => item.Text).SequenceEqual(pair.Second.Text)))
            return;
        var selected = SelectedId(list);
        list.BeginUpdate();
        try
        {
            list.Items.Clear();
            foreach (var (id, text) in data)
            {
                var item = new ListViewItem(text) { Tag = id };
                list.Items.Add(item);
                item.Selected = id == selected;
            }
        }
        finally { list.EndUpdate(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            timer.Dispose();
            shutdown.Cancel();
            tray.Visible = false;
            tray.Dispose();
            trayMenu.Dispose();
            approval?.Dispose();
            settingsWindow?.Dispose();
            if (notificationsAvailable)
            {
                AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
                AppNotificationManager.Default.Unregister();
            }
            try { tunnel.Dispose(); }
            finally { shutdown.Dispose(); }
        }
        base.Dispose(disposing);
    }
}

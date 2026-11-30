namespace ImapMcp.Desktop;

internal sealed class ApprovalForm : Form
{
    public Guid RequestId { get; }

    public ApprovalForm(WriteView request, Action<WriteApproval> decide)
    {
        RequestId = request.RequestId;
        Text = request.IsMove ? "ImapMcp — メール移動の承認" : "ImapMcp — メールの状態変更の承認";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 244);
        MinimumSize = new Size(500, 278);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Ui.Label("この操作を許可しますか？", heading: true));
        layout.Controls.Add(new TextBox
        {
            ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
            Text = request.IsMove
                ? $"アカウント  {request.Account}\r\n移動元  {request.Source}\r\n移動先  {request.Destination}\r\nメールUID  {request.Uid}"
                : $"アカウント  {request.Account}\r\nフォルダー  {request.Source}\r\n操作  {request.ActionText}\r\nメールUID  {request.Uid}"
        });
        var allow = Ui.Button("今回だけ許可", (_, _) => Resolve(WriteApproval.Once));
        var deny = Ui.Button("拒否", (_, _) => Resolve(WriteApproval.Deny));
        layout.Controls.Add(request.IsMove ? Ui.Buttons(allow,
            Ui.Button("このアカウントで移動を1時間許可", (_, _) => Resolve(WriteApproval.OneHour)),
            deny) : Ui.Buttons(allow, deny));
        Controls.Add(layout);
        ActiveControl = deny;
        AcceptButton = deny;

        void Resolve(WriteApproval choice)
        {
            decide(choice);
            Close();
        }
    }
}

namespace ImapMcp.Desktop;

internal sealed class ApprovalForm : Form
{
    public Guid RequestId { get; }

    public ApprovalForm(MoveView move, Action<MoveApproval> decide)
    {
        RequestId = move.RequestId;
        Text = "ImapMcp — メール移動の承認";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 244);
        MinimumSize = new Size(500, 278);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Ui.Label("このメールの移動を許可しますか？", heading: true));
        layout.Controls.Add(new TextBox
        {
            ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
            Text = $"アカウント  {move.Account}\r\n移動元  {move.Source}\r\n移動先  {move.Destination}\r\nメールUID  {move.Uid}"
        });
        var deny = Ui.Button("拒否", (_, _) => Resolve(MoveApproval.Deny));
        layout.Controls.Add(Ui.Buttons(
            Ui.Button("今回だけ許可", (_, _) => Resolve(MoveApproval.Once)),
            Ui.Button("このアカウントで移動を1時間許可", (_, _) => Resolve(MoveApproval.OneHour)),
            deny));
        Controls.Add(layout);
        ActiveControl = deny;
        AcceptButton = deny;

        void Resolve(MoveApproval choice)
        {
            decide(choice);
            Close();
        }
    }
}

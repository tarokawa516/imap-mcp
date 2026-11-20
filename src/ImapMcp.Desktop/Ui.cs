namespace ImapMcp.Desktop;

internal static class Ui
{
    public static Label Label(string text, bool heading = false) => new()
    {
        Text = text,
        AutoSize = true,
        Font = heading ? new Font(SystemFonts.MessageBoxFont!.FontFamily, 13, FontStyle.Bold) : SystemFonts.MessageBoxFont
    };

    public static Button Button(string text, EventHandler clicked)
    {
        var button = new Button { Text = text, AutoSize = true, MinimumSize = new Size(82, 30) };
        button.Click += clicked;
        return button;
    }

    public static FlowLayoutPanel Buttons(params Control[] controls)
    {
        var flow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
        flow.Controls.AddRange(controls);
        return flow;
    }

    public static void Error(IWin32Window owner, string message) =>
        MessageBox.Show(owner, message, "ImapMcp", MessageBoxButtons.OK, MessageBoxIcon.Error);
}

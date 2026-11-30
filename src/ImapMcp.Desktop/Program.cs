using ImapMcp.Protocol;

namespace ImapMcp.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var startInTray = args.Contains("--startup", StringComparer.Ordinal);
        ApplicationConfiguration.Initialize();
        using var instance = new Mutex(true, $@"Local\{PipeProtocol.Name}.Desktop", out var acquired);
        if (!acquired)
        {
            if (!startInTray)
                MessageBox.Show("ImapMcpは起動済みです。タスクトレイから開いてください。", "ImapMcp");
            return;
        }

        try
        {
            using var window = new MainForm(new SettingsStore(), startInTray);
            Application.Run(window);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "ImapMcpを起動できません", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

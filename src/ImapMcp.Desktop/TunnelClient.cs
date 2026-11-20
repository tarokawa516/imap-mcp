using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;

namespace ImapMcp.Desktop;

internal sealed class TunnelClient : IDisposable
{
    private readonly HttpClient health = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(2)
    };
    private Process? process;
    private string? healthUrlFile;
    private string status = "停止";

    public static string ServerExecutable => Path.Combine(AppContext.BaseDirectory, "mcp", "ImapMcp.Server.exe");
    public bool IsRunning => process is { HasExited: false };
    public static bool IsTunnelId(string value) => Regex.IsMatch(value, @"\Atunnel_(?:[a-z0-9]{4}_)?[a-z0-9]{32}\z");

    public void Start(TunnelSettings settings)
    {
        if (IsRunning)
            return;
        CleanUp();
        status = "停止";

        if (!Path.IsPathFullyQualified(settings.Executable) || !File.Exists(settings.Executable) ||
            !IsTunnelId(settings.Id))
            throw new InvalidOperationException("設定画面で tunnel-client.exe とトンネルIDを登録してください。");
        if (!File.Exists(ServerExecutable))
            throw new InvalidOperationException("同梱のMCPサーバーが見つかりません。アプリをビルドし直してください。");
        var key = CredentialStore.Read(CredentialStore.TunnelKey);
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException("設定画面でトンネル実行用APIキーを登録してください。");

        Directory.CreateDirectory(SettingsStore.DirectoryPath);
        healthUrlFile = Path.Combine(SettingsStore.DirectoryPath, $"tunnel-{Guid.NewGuid():N}.url");
        var info = new ProcessStartInfo(settings.Executable)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
        {
            "run", "--control-plane.tunnel-id", settings.Id,
            "--control-plane.api-key", "env:CONTROL_PLANE_API_KEY",
            "--mcp.command", $"\"{ServerExecutable.Replace('\\', '/')}\"",
            "--health.listen-addr", "127.0.0.1:0",
            "--health.url-file", healthUrlFile
        })
            info.ArgumentList.Add(argument);
        info.Environment["CONTROL_PLANE_API_KEY"] = key;
        var child = new Process { StartInfo = info };
        var started = false;
        // Drain the streams without persisting logs that may include request metadata.
        child.OutputDataReceived += (_, _) => { };
        child.ErrorDataReceived += (_, _) => { };
        try
        {
            started = child.Start();
            if (!started)
                throw new InvalidOperationException("tunnel-clientを起動できませんでした。");
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
            process = child;
            status = "起動中";
        }
        catch
        {
            try
            {
                if (started && !child.HasExited)
                    child.Kill(entireProcessTree: true);
            }
            finally
            {
                child.Dispose();
                CleanUp();
            }
            throw;
        }
        finally
        {
            info.Environment.Remove("CONTROL_PLANE_API_KEY");
        }
    }

    public async Task<string> CheckAsync()
    {
        var child = process;
        if (child is null)
            return status;
        if (child.HasExited)
        {
            status = $"停止（tunnel-client 終了コード {child.ExitCode}）";
            CleanUp();
            return status;
        }

        var urlFile = healthUrlFile;
        if (urlFile is null || !File.Exists(urlFile))
            return "起動中（ヘルスチェック待ち）";
        try
        {
            var address = (await File.ReadAllTextAsync(urlFile)).Trim();
            if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttp ||
                !IPAddress.TryParse(endpoint.Host, out var ip) || !IPAddress.IsLoopback(ip) || endpoint.UserInfo.Length > 0)
                return "接続状態を確認できません";
            using var response = await health.GetAsync(new Uri(endpoint, "/readyz"));
            return ReferenceEquals(process, child)
                ? (response.IsSuccessStatusCode ? "接続準備完了" : "接続準備中（トンネル未準備）")
                : status;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException)
        {
            return ReferenceEquals(process, child) ? "ヘルスチェックに応答がありません" : status;
        }
    }

    public void Stop()
    {
        if (process is { HasExited: false } child)
        {
            child.Kill(entireProcessTree: true);
            if (!child.WaitForExit(1500))
                throw new InvalidOperationException("tunnel-clientが停止を完了していません。");
        }
        status = "停止";
        CleanUp();
    }

    public void Dispose()
    {
        try { Stop(); }
        finally { health.Dispose(); }
    }

    private void CleanUp()
    {
        process?.Dispose();
        process = null;
        if (healthUrlFile is not null)
        {
            try { File.Delete(healthUrlFile); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            healthUrlFile = null;
        }
    }
}

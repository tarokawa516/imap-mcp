using System.ComponentModel;
using System.Text.Json;
using ImapMcp.Protocol;

namespace ImapMcp.Desktop;

internal sealed record MailAccount(Guid Id, Guid Revision, string Name, string Host, int Port, string UserName);
internal sealed record TunnelSettings(string Executable, string Id);
internal sealed record AppSettings(MailAccount[] Accounts, TunnelSettings Tunnel);
internal sealed record AccountLogin(MailAccount Account, string Password);

internal sealed class SettingsStore
{
    public static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImapMcp");
    private readonly string path;
    private readonly object sync = new();
    private AppSettings current;

    public SettingsStore(string? directory = null)
    {
        path = Path.Combine(directory ?? DirectoryPath, "settings.json");
        current = File.Exists(path)
            ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), PipeProtocol.Json)
                ?? throw new InvalidDataException("設定ファイルを読み込めません。")
            : new AppSettings([], new TunnelSettings("", ""));
        if (current.Accounts is null || current.Tunnel is null)
            throw new InvalidDataException("設定ファイルの形式が正しくありません。");
    }

    public AppSettings Current => Volatile.Read(ref current);

    public MailAccount Find(Guid id) => Current.Accounts.FirstOrDefault(account => account.Id == id)
        ?? throw new InvalidOperationException("指定されたIMAPアカウントが見つかりません。");

    public AccountLogin Login(Guid id)
    {
        lock (sync)
        {
            var account = Find(id);
            return new AccountLogin(account, RequireCredential(CredentialStore.ForAccount(id)));
        }
    }

    public T WithCurrentAccount<T>(MailAccount account, Func<T> action)
    {
        lock (sync)
        {
            if (!Current.Accounts.Contains(account))
                throw new InvalidOperationException("アカウント設定が変更されました。読み取りからやり直してください。");
            return action();
        }
    }

    public static AccountLogin LoginForTest(MailAccount account, string? newPassword) =>
        new(account, newPassword ?? RequireCredential(CredentialStore.ForAccount(account.Id)));

    public void SaveAccount(MailAccount account, string? newPassword)
    {
        lock (sync)
        {
            var target = CredentialStore.ForAccount(account.Id);
            if (newPassword is null)
                _ = RequireCredential(target);
            var accounts = Current.Accounts.Where(old => old.Id != account.Id)
                .Append(account with { Revision = Guid.NewGuid() }).ToArray();
            SaveWithCredential(Current with { Accounts = accounts }, target, newPassword, account.UserName);
        }
    }

    public void RemoveAccount(Guid id)
    {
        lock (sync)
        {
            var target = CredentialStore.ForAccount(id);
            var account = Find(id);
            var password = CredentialStore.Read(target);
            CredentialStore.Delete(target);
            try
            {
                Save(Current with { Accounts = Current.Accounts.Where(old => old.Id != id).ToArray() });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RestoreCredential(target, password, account.UserName, ex);
                throw;
            }
        }
    }

    public void SaveTunnel(TunnelSettings tunnel, string? newKey)
    {
        lock (sync)
            SaveWithCredential(Current with { Tunnel = tunnel }, CredentialStore.TunnelKey, newKey, "OpenAI");
    }

    private static string RequireCredential(string target) =>
        CredentialStore.Read(target) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException("Windows資格情報マネージャーにパスワードがありません。設定画面から登録してください。");

    private void SaveWithCredential(AppSettings next, string target, string? newValue, string userName)
    {
        var previous = newValue is null ? null : CredentialStore.Read(target);
        if (newValue is not null)
            CredentialStore.Save(target, newValue, userName);
        try
        {
            Save(next);
        }
        catch (Exception ex) when (newValue is not null && (ex is IOException or UnauthorizedAccessException))
        {
            RestoreCredential(target, previous, userName, ex);
            throw;
        }
    }

    private static void RestoreCredential(string target, string? previous, string userName, Exception saveError)
    {
        try
        {
            if (previous is null)
                CredentialStore.Delete(target);
            else
                CredentialStore.Save(target, previous, userName);
        }
        catch (Win32Exception rollbackError)
        {
            throw new InvalidOperationException("設定の保存と資格情報の復元に失敗しました。資格情報を再登録してください。",
                new AggregateException(saveError, rollbackError));
        }
    }

    private void Save(AppSettings next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(next,
                new JsonSerializerOptions(PipeProtocol.Json) { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
            Volatile.Write(ref current, next);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}

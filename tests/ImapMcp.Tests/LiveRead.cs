using System.Text.Json;
using ImapMcp.Desktop;
using ImapMcp.Protocol;
using MailKit;

internal static class LiveRead
{
    public static async Task RunAsync(string[] args)
    {
        if (args.Length < 5 || args[0] != "--live" ||
            !uint.TryParse(args[3], out var uid) || !uint.TryParse(args[4], out var uidValidity) || uid == 0 || uidValidity == 0)
            throw new ArgumentException("Usage: --live <account display name> <folder> <UID> <UIDVALIDITY> [HTML-only text markers...]");

        var settings = new SettingsStore();
        var account = settings.Current.Accounts.Single(account => account.Name == args[1]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var client = await ImapMail.ConnectAsync(settings.Login(account.Id), token);
        var folder = await client.GetFolderAsync(args[2], token);
        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        var request = new MailRequest("get_message", account.Id, args[2], Uid: uid, UidValidity: uidValidity);
        var messageUid = ImapMail.ValidateIdentity(folder, request);

        var before = await ReadSeenAsync(folder, messageUid, token);
        var message = JsonSerializer.SerializeToElement(await ImapMail.ReadFolderAsync(folder, request, token), PipeProtocol.Json);
        var after = await ReadSeenAsync(folder, messageUid, token);
        Check(before == after, "\\Seen changed during the read");
        Console.WriteLine($"PASS UID {uid}: \\Seen before={before}, after={after}, folder={folder.Access}");

        var plain = message.GetProperty("bodyText").GetString();
        var html = message.GetProperty("bodyHtml").GetString();
        var text = message.GetProperty("body").GetString()!;
        Check(!string.IsNullOrWhiteSpace(html) && !string.IsNullOrWhiteSpace(text), "missing HTML or readable body");
        var decodedHtml = System.Net.WebUtility.HtmlDecode(html);
        foreach (var marker in args.Skip(5))
            Check(decodedHtml!.Contains(marker, StringComparison.Ordinal) && text.Contains(marker, StringComparison.Ordinal) &&
                !(plain?.Contains(marker, StringComparison.Ordinal) ?? false), "an expected marker was not recovered from the HTML alternative");
        Console.WriteLine($"PASS UID {uid}: {message.GetProperty("bodyType").GetString()}, plain={plain?.Length ?? 0}, " +
            $"HTML={html!.Length}, readable={text.Length}, truncated={message.GetProperty("truncated").GetBoolean()}");

        var search = request with { Operation = "search_messages", Limit = 50 };
        var result = JsonSerializer.SerializeToElement(await ImapMail.ReadFolderAsync(folder, search, token), PipeProtocol.Json);
        var rows = result.GetProperty("messages");
        var broken = rows.EnumerateArray().Where(row =>
            row.GetProperty("subject").GetString()!.Contains('\u001b') || row.GetProperty("from").GetString()!.Contains('\u001b'))
            .Select(row => row.GetProperty("uid").GetUInt32()).ToArray();
        Check(broken.Length == 0, $"JIS escape remains in Subject or From: UID {string.Join(", ", broken)}");
        Console.WriteLine($"PASS Subject and From contain no ESC in {rows.GetArrayLength()} messages");
    }

    private static async Task<bool> ReadSeenAsync(IMailFolder folder, UniqueId uid, CancellationToken cancellationToken)
    {
        var summaries = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, cancellationToken);
        var flags = summaries.Single(summary => summary.UniqueId == uid).Flags
            ?? throw new InvalidOperationException("IMAP did not return message flags.");
        return flags.HasFlag(MessageFlags.Seen);
    }

    private static void Check(bool condition, string error)
    {
        if (!condition)
            throw new InvalidOperationException(error);
    }
}

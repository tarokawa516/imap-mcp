using ImapMcp.Protocol;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using System.Text;

namespace ImapMcp.Desktop;

internal sealed class ImapMail
{
    private static readonly HeaderId[] DisplayHeaders = [HeaderId.Subject, HeaderId.From];

    static ImapMail() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public async Task TestAsync(AccountLogin login, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(login, cancellationToken);
        await client.Inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
    }

    public async Task<object> ReadAsync(AccountLogin login, MailRequest request, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(login, cancellationToken);
        if (request.Operation == "list_mailboxes")
        {
            var folders = new List<string>();
            foreach (var ns in client.PersonalNamespaces)
            {
                var names = await client.GetFoldersAsync(ns, StatusItems.None, false, cancellationToken);
                folders.AddRange(names.Where(folder => !folder.Attributes.HasFlag(FolderAttributes.NoSelect))
                    .Select(folder => folder.FullName));
            }
            var ordered = folders.Append(client.Inbox.FullName).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            return new { mailboxes = ordered.Take(500).ToArray(), truncated = ordered.Length > 500 };
        }

        var folder = await client.GetFolderAsync(ValidateFolder(request.Folder), cancellationToken);
        return await ReadFolderAsync(folder, request, cancellationToken);
    }

    internal static async Task<object> ReadFolderAsync(IMailFolder folder, MailRequest request, CancellationToken cancellationToken)
    {
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        return request.Operation == "search_messages"
            ? await SearchAsync(folder, request, cancellationToken)
            : await GetMessageAsync(folder, request, cancellationToken);
    }

    public async Task<object> MoveAsync(AccountLogin login, MailRequest request,
        Func<Func<Task<object>>, Task<object>> authorizeAndExecute, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(login, cancellationToken);
        var source = await client.GetFolderAsync(ValidateFolder(request.Folder), cancellationToken);
        var destination = await client.GetFolderAsync(ValidateFolder(request.Destination), cancellationToken);
        return await MoveFolderMessageAsync(source, destination, client.Capabilities, request, authorizeAndExecute, cancellationToken);
    }

    internal static async Task<object> MoveFolderMessageAsync(IMailFolder source, IMailFolder destination,
        ImapCapabilities capabilities, MailRequest request, Func<Func<Task<object>>, Task<object>> authorizeAndExecute,
        CancellationToken cancellationToken)
    {
        if (ReferenceEquals(source, destination) || source.FullName == destination.FullName)
            throw new InvalidOperationException("移動元と移動先に別のフォルダーを指定してください。");

        if (!capabilities.Contains(ImapCapability.Move) && !capabilities.Contains(ImapCapability.UidPlus))
            throw new InvalidOperationException("このIMAPサーバーはMOVEまたはUIDPLUSに対応していないため、メールを安全に移動できません。");
        if (await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken) != FolderAccess.ReadWrite)
            throw new InvalidOperationException("移動元のフォルダーには書き込めません。");

        var uid = ValidateIdentity(source, request);
        var summaries = await source.FetchAsync([uid], MessageSummaryItems.UniqueId, cancellationToken);
        if (!summaries.Any(summary => summary.UniqueId == uid))
            throw new InvalidOperationException("移動元でメールが見つかりません。フォルダーを再検索してください。");

        return await authorizeAndExecute(async () =>
        {
            var destinationUid = await source.MoveToAsync(uid, destination, cancellationToken);
            return new { destination = destination.FullName, destinationUid = destinationUid?.Id };
        });
    }

    public async Task<object> SetFlagAsync(AccountLogin login, MailRequest request,
        Func<Func<Task<object>>, Task<object>> authorizeAndExecute, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(login, cancellationToken);
        var folder = await client.GetFolderAsync(ValidateFolder(request.Folder), cancellationToken);
        return await SetFolderFlagAsync(folder, request, authorizeAndExecute, cancellationToken);
    }

    internal static async Task<object> SetFolderFlagAsync(IMailFolder folder, MailRequest request,
        Func<Func<Task<object>>, Task<object>> authorizeAndExecute, CancellationToken cancellationToken)
    {
        var (flag, enabled) = request switch
        {
            { Operation: "set_message_read", IsRead: { } value } => (MessageFlags.Seen, value),
            { Operation: "set_message_flagged", IsFlagged: { } value } => (MessageFlags.Flagged, value),
            _ => throw new ArgumentException("変更後のフラグの状態を指定してください。")
        };
        if (await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken) != FolderAccess.ReadWrite)
            throw new InvalidOperationException("このフォルダーには書き込めません。");
        var uid = ValidateIdentity(folder, request);

        return await authorizeAndExecute(async () =>
        {
            var change = new StoreFlagsRequest(enabled ? StoreAction.Add : StoreAction.Remove, flag) { Silent = true };
            if (!await folder.StoreAsync(uid, change, cancellationToken))
                throw new InvalidOperationException("IMAPサーバーがフラグの変更を受け付けませんでした。");

            var summaries = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, cancellationToken);
            ValidateIdentity(folder, request);
            var summary = summaries.FirstOrDefault(message => message.UniqueId == uid)
                ?? throw new InvalidOperationException("メールが見つかりません。フォルダーを再検索してください。");
            var flags = RequireFlags(summary);
            if (flags.HasFlag(flag) != enabled)
                throw new InvalidOperationException("IMAPサーバーで指定したフラグの状態を確認できませんでした。");
            return new
            {
                folder = folder.FullName, uid = uid.Id, uidValidity = request.UidValidity,
                isRead = flags.HasFlag(MessageFlags.Seen),
                isFlagged = flags.HasFlag(MessageFlags.Flagged)
            };
        });
    }

    private static async Task<object> SearchAsync(IMailFolder folder, MailRequest request, CancellationToken cancellationToken)
    {
        var query = request.Query?.Trim();
        if (query?.Length > 256)
            throw new ArgumentException("検索語は256文字以内で指定してください。");
        var limit = Math.Clamp(request.Limit, 1, 50);
        var filter = string.IsNullOrEmpty(query) ? SearchQuery.All :
            SearchQuery.SubjectContains(query).Or(SearchQuery.FromContains(query)).Or(SearchQuery.BodyContains(query));
        if (request.IsRead is { } isRead)
            filter = filter.And(isRead ? SearchQuery.Seen : SearchQuery.NotSeen);
        if (request.IsFlagged is { } isFlagged)
            filter = filter.And(isFlagged ? SearchQuery.Flagged : SearchQuery.NotFlagged);
        var matches = await folder.SearchAsync(filter, cancellationToken);
        // Some IMAP servers silently ignore descending UID ranges in FETCH.
        var selected = matches.OrderByDescending(uid => uid.Id).Take(limit).OrderBy(uid => uid.Id).ToArray();
        if (selected.Length == 0)
            return new { folder = folder.FullName, uidValidity = folder.UidValidity, matched = 0, messages = Array.Empty<object>() };

        var summaries = await folder.FetchAsync(selected, new FetchRequest(
            MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate | MessageSummaryItems.Envelope | MessageSummaryItems.Flags,
            DisplayHeaders), cancellationToken);
        var messages = summaries.Where(message => selected.Contains(message.UniqueId))
            .OrderByDescending(message => message.UniqueId.Id).Select(message =>
            {
                var flags = RequireFlags(message);
                return new
                {
                    uid = message.UniqueId.Id,
                    subject = MailContent.Subject(message),
                    from = MailContent.From(message),
                    date = message.Envelope?.Date ?? message.InternalDate,
                    isRead = flags.HasFlag(MessageFlags.Seen),
                    isFlagged = flags.HasFlag(MessageFlags.Flagged)
                };
            }).ToArray();
        return new { folder = folder.FullName, uidValidity = folder.UidValidity, matched = matches.Count, messages };
    }

    private static async Task<object> GetMessageAsync(IMailFolder folder, MailRequest request, CancellationToken cancellationToken)
    {
        var uid = ValidateIdentity(folder, request);
        var summaries = await folder.FetchAsync([uid], new FetchRequest(
            MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.BodyStructure | MessageSummaryItems.Flags,
            DisplayHeaders), cancellationToken);
        var summary = summaries.FirstOrDefault(message => message.UniqueId == uid)
            ?? throw new InvalidOperationException("メールが見つかりません。フォルダーを再検索してください。");
        var flags = RequireFlags(summary);
        var plain = await MailContent.ReadPartAsync(folder, uid, summary.TextBody, cancellationToken);
        var html = await MailContent.ReadPartAsync(folder, uid, summary.HtmlBody, cancellationToken);
        var body = MailContent.FormatBody(plain, html);

        return new
        {
            folder = folder.FullName, uid = uid.Id, uidValidity = folder.UidValidity,
            subject = MailContent.Subject(summary),
            from = MailContent.From(summary),
            date = summary.Envelope?.Date,
            isRead = flags.HasFlag(MessageFlags.Seen),
            isFlagged = flags.HasFlag(MessageFlags.Flagged),
            body = body.Text,
            bodyText = body.Plain,
            bodyHtml = body.Html,
            bodyType = summary.Body?.ContentType.MimeType,
            body.Truncated
        };
    }

    internal static UniqueId ValidateIdentity(IMailFolder folder, MailRequest request)
    {
        if (request.Uid == 0 || request.UidValidity == 0 || folder.UidValidity != request.UidValidity)
            throw new InvalidOperationException("メールのUIDまたはUIDVALIDITYが無効です。フォルダーを再検索してください。");
        return new UniqueId(request.UidValidity, request.Uid);
    }

    private static MessageFlags RequireFlags(IMessageSummary summary) => summary.Flags
        ?? throw new InvalidOperationException("IMAPサーバーからメールのフラグを取得できませんでした。");

    internal static string ValidateFolder(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 512 && !name.Any(char.IsControl)
            ? name
            : throw new ArgumentException("有効なIMAPフォルダー名を指定してください。");

    internal static async Task<ImapClient> ConnectAsync(AccountLogin login, CancellationToken cancellationToken)
    {
        var client = new ImapClient { Timeout = 15_000 };
        try
        {
            await client.ConnectAsync(login.Account.Host, login.Account.Port, SecureSocketOptions.SslOnConnect, cancellationToken);
            await client.AuthenticateAsync(login.Account.UserName, login.Password, cancellationToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public static string DescribeFailure(Exception exception) => exception switch
    {
        OperationCanceledException => "IMAP接続または操作がタイムアウトしました。",
        SslHandshakeException => "IMAPのTLS接続に失敗しました。ホスト、ポート、サーバー証明書を確認してください。",
        MailKit.Security.AuthenticationException => "IMAP認証に失敗しました。ユーザー名とパスワードを確認してください。",
        FolderNotFoundException => "IMAPフォルダーが見つかりません。フォルダー一覧を取得し直してください。",
        ImapCommandException or ImapProtocolException => "IMAPサーバーが操作を拒否したか、応答を解釈できませんでした。",
        System.Net.Sockets.SocketException or IOException => "IMAPサーバーとの通信に失敗しました。",
        ArgumentException or InvalidOperationException => exception.Message,
        _ => "IMAP操作を完了できませんでした。"
    };
}

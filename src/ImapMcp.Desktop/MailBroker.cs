using System.Text.Json.Serialization;
using ImapMcp.Protocol;

namespace ImapMcp.Desktop;

internal enum WriteApproval { Once, OneHour, Deny }

internal sealed record WriteView(Guid RequestId, Guid AccountId, string Account, string Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Destination,
    uint Uid, string Status, string? Message, object? Result,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsRead,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsFlagged)
{
    [JsonIgnore] public bool IsMove => Destination is not null;
    [JsonIgnore] public string ActionText => (IsRead, IsFlagged) switch
    {
        (true, _) => "既読にする",
        (false, _) => "未読にする",
        (_, true) => "スターを付ける",
        (_, false) => "スターを外す",
        _ => "メールを移動する"
    };
}

internal sealed class MailBroker(SettingsStore settings, CancellationToken shutdown)
{
    private static readonly TimeSpan ImapTimeout = TimeSpan.FromSeconds(30);
    private const long RequestLifetime = 5 * 60 * 1000;
    private const long GrantLifetime = 60 * 60 * 1000;
    private const long ResultLifetime = 20 * 60 * 1000;
    private readonly ImapMail mail = new();
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly object sync = new();
    private readonly Dictionary<Guid, WriteEntry> requests = [];
    private readonly Dictionary<Guid, Grant> grants = [];
    private readonly Dictionary<Guid, ConnectionResult> connections = [];

    public event Action<WriteView>? ApprovalRequested;

    public async Task<MailReply> DispatchAsync(MailRequest request, CancellationToken cancellationToken)
    {
        try
        {
            switch (request.Operation)
            {
                case "list_accounts":
                    return new MailReply("ok", settings.Current.Accounts.Select(account => new
                    {
                        id = account.Id,
                        name = account.Name
                    }).ToArray());
                case "get_write_request":
                    return GetWrite(request.RequestId);
                case "move_message" or "set_message_read" or "set_message_flagged":
                    return SubmitWrite(request);
                case "list_mailboxes" or "search_messages" or "get_message":
                    return await ReadAsync(request, cancellationToken);
                default:
                    return new MailReply("error", Message: "サポートされていない操作です。");
            }
        }
        catch (Exception ex)
        {
            return new MailReply("error", Message: ImapMail.DescribeFailure(ex));
        }
    }

    public WriteView[] PendingWrites()
    {
        lock (sync)
        {
            Prune();
            return requests.Values.Where(entry => entry.Status == "pending").Select(entry => entry.View()).ToArray();
        }
    }

    public TimeSpan RemainingPermission(MailAccount account)
    {
        lock (sync)
        {
            Prune();
            return grants.TryGetValue(account.Id, out var grant) && grant.Revision == account.Revision
                ? TimeSpan.FromMilliseconds(Math.Max(0, grant.Until - Environment.TickCount64))
                : TimeSpan.Zero;
        }
    }

    public void Revoke(Guid accountId)
    {
        lock (sync)
            grants.Remove(accountId);
    }

    public string ConnectionStatus(MailAccount account)
    {
        lock (sync)
        {
            return connections.TryGetValue(account.Id, out var status) && status.Revision == account.Revision
                ? $"{status.When:HH:mm:ss} {status.Text}"
                : "未確認";
        }
    }

    public async Task TestAsync(AccountLogin login)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        timeout.CancelAfter(ImapTimeout);
        try
        {
            await mail.TestAsync(login, timeout.Token);
            RecordConnection(login.Account, "接続成功");
        }
        catch (Exception ex)
        {
            var failure = ImapMail.DescribeFailure(ex);
            RecordConnection(login.Account, failure);
            throw new InvalidOperationException(failure, ex);
        }
    }

    public bool Resolve(Guid requestId, WriteApproval approval)
    {
        WriteEntry entry;
        lock (sync)
        {
            Prune();
            if (!requests.TryGetValue(requestId, out var pending) || pending.Status != "pending")
                return false;
            entry = pending;
            if (approval == WriteApproval.Deny)
            {
                Complete(entry, "denied", "Windowsで拒否されました。");
                return true;
            }
            if (approval == WriteApproval.OneHour)
            {
                if (!entry.IsMove)
                    return false;
                grants[entry.Account.Id] = new Grant(entry.Account.Revision, Environment.TickCount64 + GrantLifetime);
            }
            Queue(entry, approval == WriteApproval.OneHour);
        }

        _ = ExecuteWriteAsync(entry);
        return true;
    }

    private async Task<MailReply> ReadAsync(MailRequest request, CancellationToken cancellationToken)
    {
        var login = settings.Login(request.AccountId);
        try
        {
            var data = await mail.ReadAsync(login, request, cancellationToken);
            RecordConnection(login.Account, "接続成功");
            return new MailReply("ok", data);
        }
        catch (Exception ex)
        {
            RecordConnection(login.Account, ImapMail.DescribeFailure(ex));
            throw;
        }
    }

    private MailReply SubmitWrite(MailRequest request)
    {
        var account = settings.Find(request.AccountId);
        var source = ImapMail.ValidateFolder(request.Folder);
        if (request.Operation == "move_message")
        {
            var destination = ImapMail.ValidateFolder(request.Destination);
            if (source == destination || request.Uid == 0 || request.UidValidity == 0)
                return new MailReply("error", Message: "別の移動先フォルダーと、有効なUID・UIDVALIDITYを指定してください。");
        }
        else if (request.Uid == 0 || request.UidValidity == 0 ||
                 (request.Operation == "set_message_read" ? request.IsRead : request.IsFlagged) is null)
        {
            return new MailReply("error", Message: "有効なUID・UIDVALIDITYと、変更後のフラグの状態を指定してください。");
        }

        WriteEntry entry;
        WriteView snapshot;
        lock (sync)
        {
            Prune();
            var duplicate = requests.Values.FirstOrDefault(entry => entry.Request == request && entry.Account == account &&
                entry.Status is "pending" or "queued" or "executing" or "moved");
            if (duplicate is not null)
                return Reply(duplicate.View());
            if (requests.Values.Count(entry => entry.Status is "pending" or "queued" or "executing") >= 24 || requests.Count >= 512)
                return new MailReply("error", Message: "現在、書き込み要求が多すぎます。保留中の要求を確認してください。");

            entry = new WriteEntry(Guid.NewGuid(), account, request, Environment.TickCount64 + RequestLifetime);
            requests.Add(entry.Id, entry);
            if (entry.IsMove && HasGrant(account))
                Queue(entry, requireGrant: true);
            snapshot = entry.View();
        }

        if (snapshot.Status == "pending")
            ApprovalRequested?.Invoke(snapshot);
        else
            _ = ExecuteWriteAsync(entry);
        return Reply(snapshot);
    }

    private MailReply GetWrite(Guid id)
    {
        lock (sync)
        {
            Prune();
            return requests.TryGetValue(id, out var entry)
                ? Reply(entry.View())
                : new MailReply("error", Message: "書き込み要求が見つかりません。");
        }
    }

    private async Task ExecuteWriteAsync(WriteEntry entry)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        timeout.CancelAfter(ImapTimeout);
        var acquired = false;
        var issued = false;
        try
        {
            await writes.WaitAsync(timeout.Token);
            acquired = true;
            lock (sync)
            {
                VerifyApproval(entry, timeout.Token);
                entry.Status = "executing";
            }

            var login = settings.Login(entry.Account.Id);
            if (login.Account != entry.Account)
                throw new InvalidOperationException("アカウント設定が変更されました。");
            var result = entry.IsMove
                ? await mail.MoveAsync(login, entry.Request, AuthorizeAndExecute, timeout.Token)
                : await mail.SetFlagAsync(login, entry.Request, AuthorizeAndExecute, timeout.Token);

            lock (sync)
            {
                entry.Result = result;
                Complete(entry, entry.IsMove ? "moved" : "updated", null);
            }
            RecordConnection(entry.Account, "接続成功");

            Task<object> AuthorizeAndExecute(Func<Task<object>> execute)
            {
                lock (sync)
                {
                    VerifyApproval(entry, timeout.Token);
                    return settings.WithCurrentAccount(entry.Account, () =>
                    {
                        issued = true;
                        return execute();
                    });
                }
            }
        }
        catch (Exception ex)
        {
            var failure = ImapMail.DescribeFailure(ex);
            if (issued)
                failure += entry.IsMove
                    ? " 再試行する前に移動元と移動先を確認してください。"
                    : " 再試行する前にメールの現在のフラグを確認してください。";
            lock (sync)
                Complete(entry, "failed", failure);
        }
        finally
        {
            if (acquired)
                writes.Release();
        }
    }

    private void VerifyApproval(WriteEntry entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!settings.Current.Accounts.Contains(entry.Account))
            throw new InvalidOperationException("アカウント設定が変更されました。");
        if (Environment.TickCount64 >= entry.Until || (entry.RequiresGrant && !HasGrant(entry.Account)))
            throw new InvalidOperationException("書き込み許可が失効または解除されました。");
    }

    private bool HasGrant(MailAccount account) =>
        grants.TryGetValue(account.Id, out var grant) && grant.Revision == account.Revision && grant.Until > Environment.TickCount64;

    private void RecordConnection(MailAccount account, string text)
    {
        lock (sync)
        {
            if (settings.Current.Accounts.Contains(account))
                connections[account.Id] = new ConnectionResult(account.Revision, DateTimeOffset.Now, text);
        }
    }

    private void Prune()
    {
        var now = Environment.TickCount64;
        var accounts = settings.Current.Accounts;
        foreach (var entry in requests.Values)
        {
            if (entry.Status == "pending" && (entry.Until <= now || !accounts.Contains(entry.Account)))
                Complete(entry, "expired", "要求が失効しました。必要に応じて再検索してください。");
        }
        foreach (var id in requests.Where(pair => pair.Value.Completed > 0 && pair.Value.Completed + ResultLifetime <= now)
                     .Select(pair => pair.Key).ToArray())
            requests.Remove(id);
        foreach (var id in grants.Where(pair => pair.Value.Until <= now ||
                     !accounts.Any(account => account.Id == pair.Key && account.Revision == pair.Value.Revision))
                     .Select(pair => pair.Key).ToArray())
            grants.Remove(id);
    }

    private static void Queue(WriteEntry entry, bool requireGrant)
    {
        entry.Status = "queued";
        entry.RequiresGrant = requireGrant;
        entry.Until = Environment.TickCount64 + RequestLifetime;
    }

    private static void Complete(WriteEntry entry, string status, string? message)
    {
        entry.Status = status;
        entry.Message = message;
        entry.Completed = Environment.TickCount64;
    }

    private static MailReply Reply(WriteView view) => new(view.Status, view, view.Message);
    private sealed record Grant(Guid Revision, long Until);
    private sealed record ConnectionResult(Guid Revision, DateTimeOffset When, string Text);

    private sealed class WriteEntry(Guid id, MailAccount account, MailRequest request, long until)
    {
        public Guid Id { get; } = id;
        public MailAccount Account { get; } = account;
        public MailRequest Request { get; } = request;
        public long Until { get; set; } = until;
        public long Completed { get; set; }
        public string Status { get; set; } = "pending";
        public string? Message { get; set; }
        public object? Result { get; set; }
        public bool RequiresGrant { get; set; }
        public bool IsMove => Request.Operation == "move_message";

        public WriteView View() => new(Id, Account.Id, Account.Name, Request.Folder!, IsMove ? Request.Destination : null,
            Request.Uid, Status, Message, Result,
            Request.Operation == "set_message_read" ? Request.IsRead : null,
            Request.Operation == "set_message_flagged" ? Request.IsFlagged : null);
    }
}

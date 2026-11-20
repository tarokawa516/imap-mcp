using ImapMcp.Protocol;
using MailKit;

namespace ImapMcp.Desktop;

internal enum MoveApproval { Once, OneHour, Deny }

internal sealed record MoveView(Guid RequestId, Guid AccountId, string Account, string Source,
    string Destination, uint Uid, string Status, string? Message, object? Result);

internal sealed class MailBroker(SettingsStore settings, CancellationToken shutdown)
{
    private static readonly TimeSpan ImapTimeout = TimeSpan.FromSeconds(30);
    private const long RequestLifetime = 5 * 60 * 1000;
    private const long GrantLifetime = 60 * 60 * 1000;
    private const long ResultLifetime = 20 * 60 * 1000;
    private readonly ImapMail mail = new();
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly object sync = new();
    private readonly Dictionary<Guid, MoveEntry> moves = [];
    private readonly Dictionary<Guid, Grant> grants = [];
    private readonly Dictionary<Guid, ConnectionResult> connections = [];

    public event Action<MoveView>? ApprovalRequested;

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
                    return GetMove(request.RequestId);
                case "move_message":
                    return SubmitMove(request);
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

    public MoveView[] PendingMoves()
    {
        lock (sync)
        {
            Prune();
            return moves.Values.Where(move => move.Status == "pending").Select(move => move.View()).ToArray();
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

    public bool Resolve(Guid requestId, MoveApproval approval)
    {
        MoveEntry entry;
        lock (sync)
        {
            Prune();
            if (!moves.TryGetValue(requestId, out var pending) || pending.Status != "pending")
                return false;
            entry = pending;
            if (approval == MoveApproval.Deny)
            {
                Complete(entry, "denied", "Windowsで拒否されました。");
                return true;
            }
            if (approval == MoveApproval.OneHour)
                grants[entry.Account.Id] = new Grant(entry.Account.Revision, Environment.TickCount64 + GrantLifetime);
            Queue(entry, approval == MoveApproval.OneHour);
        }

        _ = ExecuteMoveAsync(entry);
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

    private MailReply SubmitMove(MailRequest request)
    {
        var account = settings.Find(request.AccountId);
        var source = ImapMail.ValidateFolder(request.Folder);
        var destination = ImapMail.ValidateFolder(request.Destination);
        if (source == destination || request.Uid == 0 || request.UidValidity == 0)
            return new MailReply("error", Message: "別の移動先フォルダーと、有効なUID・UIDVALIDITYを指定してください。");

        MoveEntry entry;
        MoveView snapshot;
        lock (sync)
        {
            Prune();
            var duplicate = moves.Values.FirstOrDefault(move => move.Request == request && move.Account == account &&
                move.Status is "pending" or "queued" or "executing" or "moved");
            if (duplicate is not null)
                return Reply(duplicate.View());
            if (moves.Values.Count(move => move.Status is "pending" or "queued" or "executing") >= 24 || moves.Count >= 512)
                return new MailReply("error", Message: "現在、移動要求が多すぎます。保留中の要求を確認してください。");

            entry = new MoveEntry(Guid.NewGuid(), account, request, Environment.TickCount64 + RequestLifetime);
            moves.Add(entry.Id, entry);
            if (HasGrant(account))
                Queue(entry, requireGrant: true);
            snapshot = entry.View();
        }

        if (snapshot.Status == "pending")
            ApprovalRequested?.Invoke(snapshot);
        else
            _ = ExecuteMoveAsync(entry);
        return Reply(snapshot);
    }

    private MailReply GetMove(Guid id)
    {
        lock (sync)
        {
            Prune();
            return moves.TryGetValue(id, out var entry)
                ? Reply(entry.View())
                : new MailReply("error", Message: "移動要求が見つかりません。");
        }
    }

    private async Task ExecuteMoveAsync(MoveEntry entry)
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
            var result = await mail.MoveAsync(login, entry.Request, execute =>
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
            }, timeout.Token);

            lock (sync)
            {
                entry.Result = result;
                Complete(entry, "moved", null);
            }
            RecordConnection(entry.Account, "接続成功");
        }
        catch (Exception ex)
        {
            var failure = ImapMail.DescribeFailure(ex);
            lock (sync)
                Complete(entry, "failed", issued ? failure + " 再試行する前に移動元と移動先を確認してください。" : failure);
        }
        finally
        {
            if (acquired)
                writes.Release();
        }
    }

    private void VerifyApproval(MoveEntry entry, CancellationToken cancellationToken)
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
        foreach (var move in moves.Values)
        {
            if (move.Status == "pending" && (move.Until <= now || !accounts.Contains(move.Account)))
                Complete(move, "expired", "要求が失効しました。必要に応じて再検索してください。");
        }
        foreach (var id in moves.Where(pair => pair.Value.Completed > 0 && pair.Value.Completed + ResultLifetime <= now)
                     .Select(pair => pair.Key).ToArray())
            moves.Remove(id);
        foreach (var id in grants.Where(pair => pair.Value.Until <= now ||
                     !accounts.Any(account => account.Id == pair.Key && account.Revision == pair.Value.Revision))
                     .Select(pair => pair.Key).ToArray())
            grants.Remove(id);
    }

    private static void Queue(MoveEntry entry, bool requireGrant)
    {
        entry.Status = "queued";
        entry.RequiresGrant = requireGrant;
        entry.Until = Environment.TickCount64 + RequestLifetime;
    }

    private static void Complete(MoveEntry entry, string status, string? message)
    {
        entry.Status = status;
        entry.Message = message;
        entry.Completed = Environment.TickCount64;
    }

    private static MailReply Reply(MoveView view) => new(view.Status, view, view.Message);
    private sealed record Grant(Guid Revision, long Until);
    private sealed record ConnectionResult(Guid Revision, DateTimeOffset When, string Text);

    private sealed class MoveEntry(Guid id, MailAccount account, MailRequest request, long until)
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

        public MoveView View() => new(Id, Account.Id, Account.Name, Request.Folder!, Request.Destination!,
            Request.Uid, Status, Message, Result);
    }
}

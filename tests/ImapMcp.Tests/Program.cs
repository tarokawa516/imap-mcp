using System.Reflection;
using System.Text;
using System.Text.Json;
using ImapMcp.Desktop;
using ImapMcp.Protocol;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;

if (args.Length > 0)
{
    await LiveRead.RunAsync(args);
    return;
}

_ = new ImapMail();
var jis = Encoding.GetEncoding("iso-2022-jp");
var uid = new UniqueId(37);
var request = new MailRequest("get_message", Folder: "News", Uid: uid.Id, UidValidity: 42);
var (folder, fixture) = TestFolder.Create(uid);
fixture.Summary.Headers = LoadHeaders(
    $"Subject: {Word(jis, "日本経済")}\r\n\t{Word(jis, "新聞")} {Word(Encoding.UTF8, "速報")}\r\n" +
    $"From: {Word(jis, "千葉")}\r\n\t{Word(jis, "日報")} <news@example.test>\r\n\r\n");

var plain = TextPart("1", "plain");
var html = TextPart("2.2", "html");
var image = new BodyPartBasic(new("image", "png"), "2.1") { ContentId = "photo@example.test" };
var related = Multipart("related", image, html);
related.ContentType.Parameters["start"] = "<article@example.test>";
html.ContentId = "article@example.test";
fixture.Summary.Body = Multipart("alternative", plain, related);
fixture.Parts[plain.PartSpecifier] = "Content-Type: text/plain; charset=utf-8\r\n" +
    "Content-Transfer-Encoding: quoted-printable\r\n\r\n=42rowser fallback\r\n";
fixture.Parts[html.PartSpecifier] = "Content-Type: text/html; charset=iso-2022-jp\r\n" +
    "Content-Transfer-Encoding: base64\r\n\r\n" +
    Convert.ToBase64String(jis.GetBytes("<html><h1>夕方のニュース</h1><p>記事本文</p><img src=\"cid:photo@example.test\"></html>"));

var list = await ReadAsync(request with { Operation = "search_messages" });
var row = list.GetProperty("messages")[0];
Check(row.GetProperty("subject").GetString() == "日本経済新聞速報", "folded mixed-charset RFC 2047 Subject in search");
Check(row.GetProperty("from").GetString()!.Contains("千葉日報", StringComparison.Ordinal), "folded RFC 2047 From in search");
Check(!row.GetProperty("isRead").GetBoolean() && row.GetProperty("isFlagged").GetBoolean(), "search reports an unread starred message");
var body = await ReadAsync(request);
Check(body.GetProperty("subject").GetString() == row.GetProperty("subject").GetString(), "same decoded Subject in get_message");
Check(body.GetProperty("from").GetString() == row.GetProperty("from").GetString(), "same decoded From in get_message");
Check(body.GetProperty("bodyType").GetString() == "multipart/alternative", "top-level MIME type");
Check(body.GetProperty("bodyText").GetString()!.StartsWith("Browser fallback", StringComparison.Ordinal), "quoted-printable text/plain");
Check(body.GetProperty("bodyHtml").GetString()!.Contains("<h1>夕方のニュース</h1>", StringComparison.Ordinal), "base64 ISO-2022-JP HTML");
Check(body.GetProperty("body").GetString()!.Contains("記事本文", StringComparison.Ordinal) &&
    !body.GetProperty("body").GetString()!.Contains("Browser fallback", StringComparison.Ordinal), "body prefers readable HTML");
Check(fixture.Downloads.SequenceEqual([plain.PartSpecifier, html.PartSpecifier]), "only the related root and the plain alternative are fetched");
Check(!body.GetProperty("truncated").GetBoolean(), "both parts fit within the limits");
Check(!body.GetProperty("isRead").GetBoolean() && body.GetProperty("isFlagged").GetBoolean() &&
    fixture.Summary.Flags == MessageFlags.Flagged, "get_message reports both flags without marking the message as read");

fixture.Summary.Body = Multipart("mixed", fixture.Summary.Body!, new BodyPartText(new("text", "plain"), "3")
{
    ContentDisposition = new("attachment")
});
fixture.Downloads.Clear();
body = await ReadAsync(request);
Check(body.GetProperty("bodyType").GetString() == "multipart/mixed" &&
    fixture.Downloads.SequenceEqual([plain.PartSpecifier, html.PartSpecifier]), "nested alternatives in mixed without fetching attachments");

fixture.Summary.Headers = LoadHeaders($"Subject: {EncodedWord(Encoding.ASCII, jis.GetBytes("日本語件名"))}\r\n" +
    $"From: {EncodedWord(Encoding.ASCII, jis.GetBytes("旧式の差出人"))} <legacy@example.test>\r\n\r\n");
list = await ReadAsync(request with { Operation = "search_messages" });
row = list.GetProperty("messages")[0];
Check(row.GetProperty("subject").GetString() == "日本語件名", "JIS escapes in an incorrectly labelled Subject");
Check(row.GetProperty("from").GetString()!.Contains("旧式の差出人", StringComparison.Ordinal), "JIS escapes in an incorrectly labelled From");

fixture.Summary.Body = plain;
body = await ReadAsync(request);
Check(body.GetProperty("body").GetString() == body.GetProperty("bodyText").GetString() &&
    body.GetProperty("bodyHtml").ValueKind == JsonValueKind.Null, "compatibility for plain-only mail");
fixture.Summary.Body = html;
body = await ReadAsync(request);
Check(body.GetProperty("bodyText").ValueKind == JsonValueKind.Null &&
    body.GetProperty("body").GetString()!.Contains("記事本文", StringComparison.Ordinal), "HTML-only mail");

html.Octets = 512_001;
fixture.Summary.Body = Multipart("alternative", plain, html);
fixture.Downloads.Clear();
body = await ReadAsync(request);
Check(body.GetProperty("truncated").GetBoolean() && body.GetProperty("bodyHtml").ValueKind == JsonValueKind.Null &&
    fixture.Downloads.SequenceEqual([plain.PartSpecifier]), "oversized HTML reports truncation and preserves plain fallback");

var longHtml = MailContent.FormatBody(default, new("<p>記事本文</p><!--" + new string('日', 100_000) + "-->", false));
Check(longHtml.Truncated && longHtml.Html!.Length == 96_000 && longHtml.Text.Contains("記事本文", StringComparison.Ordinal),
    "HTML length bound preserves readable text from the whole fetched part");
Check(fixture.ReadOnlyOpens == 7, "every search and get_message opens the folder read-only");

list = await ReadAsync(request with { Operation = "search_messages", Query = "news", Limit = 1, IsRead = false, IsFlagged = true });
Check(fixture.Search is BinarySearchQuery
    {
        Term: SearchTerm.And, Right.Term: SearchTerm.Flagged,
        Left: BinarySearchQuery { Term: SearchTerm.And, Left.Term: SearchTerm.Or, Right.Term: SearchTerm.NotSeen }
    } && list.GetProperty("matched").GetInt32() == 1, "unread and starred filters combine with text in IMAP search");

var (batchFolder, batchFixture) = TestFolder.Create(new UniqueId(37));
batchFixture.SearchSummaries =
[
    new MessageSummary(1) { UniqueId = new UniqueId(39), Flags = MessageFlags.None },
    batchFixture.Summary,
    new MessageSummary(2) { UniqueId = new UniqueId(38), Flags = MessageFlags.None }
];
var batch = JsonSerializer.SerializeToElement(await ImapMail.ReadFolderAsync(batchFolder,
    request with { Operation = "search_messages", Limit = 2 }, CancellationToken.None), PipeProtocol.Json);
Check(batchFixture.FetchUids.SequenceEqual([new UniqueId(38), new UniqueId(39)]) &&
    batch.GetProperty("matched").GetInt32() == 3 &&
    batch.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("uid").GetUInt32()).SequenceEqual([39u, 38u]),
    "search fetches the newest UIDs in ascending order and returns them newest first");

var markRead = request with { Operation = "set_message_read", IsRead = true };
var unstar = request with { Operation = "set_message_flagged", IsFlagged = false };
var approved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var pending = ImapMail.SetFolderFlagAsync(folder, markRead, async execute =>
{
    await approved.Task;
    return await execute();
}, CancellationToken.None);
Check(fixture.FlagStores == 0 && !pending.IsCompleted, "flag store waits for authorization");
approved.SetResult();
var result = JsonSerializer.SerializeToElement(await pending, PipeProtocol.Json);
Check(result.GetProperty("isRead").GetBoolean() && result.GetProperty("isFlagged").GetBoolean() &&
    fixture.LastStore is { Action: StoreAction.Add, Flags: MessageFlags.Seen }, "mark as read and verify flags without removing the star");

result = await SetFlagAsync(unstar);
Check(result.GetProperty("isRead").GetBoolean() && !result.GetProperty("isFlagged").GetBoolean() &&
    fixture.LastStore is { Action: StoreAction.Remove, Flags: MessageFlags.Flagged }, "remove the star without marking as unread");
result = await SetFlagAsync(markRead with { IsRead = false });
Check(!result.GetProperty("isRead").GetBoolean() && !result.GetProperty("isFlagged").GetBoolean(), "mark as unread");
result = await SetFlagAsync(unstar with { IsFlagged = true });
Check(!result.GetProperty("isRead").GetBoolean() && result.GetProperty("isFlagged").GetBoolean(), "star an unread message");

await CheckRejectedAsync(markRead with { UidValidity = 41 }, "UIDVALIDITY");
Check(fixture.FlagStores == 4, "stale UIDVALIDITY prevents any STORE");
fixture.ApplyStore = false;
await CheckRejectedAsync(markRead, "指定したフラグの状態を確認できませんでした");
Check(fixture.FlagStores == 5, "a successful STORE response alone does not confirm a flag change");

var moveRequest = request with { Operation = "move_message", Destination = "Archive" };
var (source, sourceFixture) = TestFolder.Create(uid);
var (destination, _) = TestFolder.Create(new UniqueId(90), "Archive");
var moveCapability = new ImapCapabilities([ImapCapability.Move], ["MOVE"]);
var uidPlusCapability = new ImapCapabilities([ImapCapability.UidPlus], ["UIDPLUS"]);
var moveApproved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var pendingMove = ImapMail.MoveFolderMessageAsync(source, destination, moveCapability, moveRequest, async execute =>
{
    await moveApproved.Task;
    return await execute();
}, CancellationToken.None);
Check(sourceFixture.Moves == 0 && !pendingMove.IsCompleted, "MOVE waits for authorization");
moveApproved.SetResult();
result = JsonSerializer.SerializeToElement(await pendingMove, PipeProtocol.Json);
Check(sourceFixture.Moves == 1 && sourceFixture.MoveDestination == destination &&
    result.GetProperty("destination").GetString() == "Archive" && result.GetProperty("destinationUid").GetUInt32() == 91,
    "MOVE uses the validated UID and reports the destination UID");

sourceFixture.MovedUid = null;
result = JsonSerializer.SerializeToElement(await ImapMail.MoveFolderMessageAsync(source, destination, uidPlusCapability,
    moveRequest, execute => execute(), CancellationToken.None), PipeProtocol.Json);
Check(sourceFixture.Moves == 2 && result.GetProperty("destinationUid").ValueKind == JsonValueKind.Null,
    "UIDPLUS fallback permits a move with no destination UID returned");

await CheckMoveRejectedAsync(source, destination, moveCapability, moveRequest with { UidValidity = 41 }, "UIDVALIDITY");
await CheckMoveRejectedAsync(source, source, moveCapability, moveRequest, "別のフォルダー");
await CheckMoveRejectedAsync(source, destination, new ImapCapabilities([], []), moveRequest, "MOVEまたはUIDPLUS");
sourceFixture.MessageExists = false;
await CheckMoveRejectedAsync(source, destination, moveCapability, moveRequest, "メールが見つかりません");
Check(sourceFixture.Moves == 2, "invalid or missing messages and unsafe capabilities never invoke MOVE");

var settingsDirectory = Directory.CreateTempSubdirectory();
var settingsPath = Path.Combine(settingsDirectory.FullName, "settings.json");
try
{
    var account = new MailAccount(Guid.NewGuid(), Guid.NewGuid(), "Test", "imap.example.test", 993, "test");
    await File.WriteAllTextAsync(settingsPath,
        JsonSerializer.Serialize(new AppSettings([account], new TunnelSettings("", "")), PipeProtocol.Json));
    var broker = new MailBroker(new SettingsStore(settingsDirectory.FullName), new CancellationToken(canceled: true));
    var move = await broker.DispatchAsync(request with { Operation = "move_message", AccountId = account.Id, Destination = "Archive" },
        CancellationToken.None);
    Check(move is { Status: "pending", Data: WriteView moveView } && broker.Resolve(moveView.RequestId, WriteApproval.OneHour) &&
        broker.RemainingPermission(account) > TimeSpan.Zero, "moves still support an account-scoped one-hour grant");

    var write = unstar with { AccountId = account.Id };
    var reply = await broker.DispatchAsync(write, CancellationToken.None);
    var writeView = (WriteView)reply.Data!;
    var repeated = await broker.DispatchAsync(write, CancellationToken.None);
    Check(reply.Status == "pending" && writeView.IsFlagged == false && repeated.Data is WriteView repeatView &&
        repeatView.RequestId == writeView.RequestId, "a move grant still requires approval for flag writes and pending retries reuse the request");
    Check(broker.Resolve(writeView.RequestId, WriteApproval.Deny), "Windows can deny a pending flag write");
    var status = await broker.DispatchAsync(new MailRequest("get_write_request", RequestId: writeView.RequestId), CancellationToken.None);
    Check(status.Status == "denied", "get_write_request reports the denied flag write");

    broker.Revoke(account.Id);
    var moveAfterRevoke = await broker.DispatchAsync(moveRequest with { AccountId = account.Id, Uid = 38 }, CancellationToken.None);
    Check(broker.RemainingPermission(account) == TimeSpan.Zero && moveAfterRevoke is { Status: "pending", Data: WriteView revokedView } &&
        broker.Resolve(revokedView.RequestId, WriteApproval.Deny), "revoking a move grant restores approval for the next move");
}
finally
{
    File.Delete(settingsPath);
    settingsDirectory.Delete();
}

async Task<JsonElement> ReadAsync(MailRequest mailRequest) => JsonSerializer.SerializeToElement(
    await ImapMail.ReadFolderAsync(folder, mailRequest, CancellationToken.None), PipeProtocol.Json);

async Task<JsonElement> SetFlagAsync(MailRequest mailRequest) => JsonSerializer.SerializeToElement(
    await ImapMail.SetFolderFlagAsync(folder, mailRequest, execute => execute(), CancellationToken.None), PipeProtocol.Json);

async Task CheckRejectedAsync(MailRequest mailRequest, string expected)
{
    try
    {
        await SetFlagAsync(mailRequest);
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains(expected, StringComparison.Ordinal))
    {
        return;
    }
    throw new InvalidOperationException($"Expected flag update to fail: {expected}");
}

static async Task CheckMoveRejectedAsync(IMailFolder source, IMailFolder destination, ImapCapabilities capabilities,
    MailRequest mailRequest, string expected)
{
    try
    {
        await ImapMail.MoveFolderMessageAsync(source, destination, capabilities, mailRequest,
            _ => throw new Exception("Invalid move reached authorization."), CancellationToken.None);
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains(expected, StringComparison.Ordinal))
    {
        return;
    }
    throw new InvalidOperationException($"Expected move to fail: {expected}");
}

static HeaderList LoadHeaders(string raw)
{
    using var input = new MemoryStream(Encoding.UTF8.GetBytes(raw));
    return HeaderList.Load(input);
}

static BodyPartText TextPart(string specifier, string subtype) =>
    new(new("text", subtype), specifier) { Octets = 256 };

static BodyPartMultipart Multipart(string subtype, params BodyPart[] parts)
{
    var multipart = new BodyPartMultipart(new("multipart", subtype), "");
    foreach (var part in parts)
        multipart.BodyParts.Add(part);
    return multipart;
}

static string Word(Encoding encoding, string value) => EncodedWord(encoding, encoding.GetBytes(value));
static string EncodedWord(Encoding encoding, byte[] bytes) =>
    $"=?{encoding.WebName}?B?{Convert.ToBase64String(bytes)}?=";

static void Check(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException($"FAIL {description}");
    Console.WriteLine($"PASS {description}");
}

public class TestFolder : DispatchProxy
{
    public MessageSummary Summary { get; private set; } = null!;
    public Dictionary<string, string> Parts { get; } = [];
    public List<string> Downloads { get; } = [];
    public int ReadOnlyOpens { get; private set; }
    public SearchQuery? Search { get; private set; }
    public MessageSummary[] SearchSummaries { get; set; } = [];
    public IList<UniqueId> FetchUids { get; private set; } = [];
    public bool ApplyStore { get; set; } = true;
    public int FlagStores { get; private set; }
    public IStoreFlagsRequest? LastStore { get; private set; }
    public string FullName { get; private set; } = "News";
    public bool MessageExists { get; set; } = true;
    public int Moves { get; private set; }
    public IMailFolder? MoveDestination { get; private set; }
    public UniqueId? MovedUid { get; set; } = new UniqueId(91);

    public static (IMailFolder Folder, TestFolder Fixture) Create(UniqueId uid, string fullName = "News")
    {
        var folder = Create<IMailFolder, TestFolder>();
        var fixture = (TestFolder)folder;
        fixture.Summary = new MessageSummary(0) { UniqueId = uid, Flags = MessageFlags.Flagged };
        fixture.FullName = fullName;
        return (folder, fixture);
    }

    protected override object Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "get_FullName":
                return FullName;
            case "get_UidValidity":
                return 42u;
            case "OpenAsync" when (args?[0]) is FolderAccess.ReadOnly:
                ReadOnlyOpens++;
                return Task.FromResult(FolderAccess.ReadOnly);
            case "OpenAsync" when (args?[0]) is FolderAccess.ReadWrite:
                return Task.FromResult(FolderAccess.ReadWrite);
            case "SearchAsync" when (args?[0]) is SearchQuery query:
                Search = query;
                return Task.FromResult<IList<UniqueId>>(
                    SearchSummaries.Length == 0 ? [Summary.UniqueId] : SearchSummaries.Select(message => message.UniqueId).ToArray());
            case "FetchAsync" when (args?[0]) is IList<UniqueId> requested && args[1] is IFetchRequest fetch &&
                                   fetch.Items.HasFlag(MessageSummaryItems.Flags) &&
                                   fetch.Headers is { } headers && headers.Contains("SUBJECT") && headers.Contains("FROM"):
                FetchUids = requested;
                return Task.FromResult<IList<IMessageSummary>>(SearchSummaries.Length == 0
                    ? [Summary]
                    : requested.Select(uid => SearchSummaries.Single(message => message.UniqueId == uid)).ToArray());
            case "FetchAsync" when (args?[0]) is IList<UniqueId> uids && uids.SequenceEqual([Summary.UniqueId]) &&
                                   args[1] is IFetchRequest flagsFetch && flagsFetch.Items == (MessageSummaryItems.UniqueId | MessageSummaryItems.Flags):
                return Task.FromResult<IList<IMessageSummary>>([Summary]);
            case "FetchAsync" when (args?[0]) is IList<UniqueId> moveUids && moveUids.SequenceEqual([Summary.UniqueId]) &&
                                   args[1] is IFetchRequest moveFetch && moveFetch.Items == MessageSummaryItems.UniqueId:
                return Task.FromResult<IList<IMessageSummary>>(MessageExists ? [Summary] : []);
            case "MoveToAsync" when (args?[0]) is IList<UniqueId> moveTargets && moveTargets.SequenceEqual([Summary.UniqueId]) &&
                                    moveTargets[0].Validity == 42u && args[1] is IMoveRequest move:
                Moves++;
                MoveDestination = move.Destination;
                return Task.FromResult(MovedUid is { } movedUid ? new UniqueIdMap(moveTargets, [movedUid]) : UniqueIdMap.Empty);
            case "StoreAsync" when (args?[0]) is UniqueId target && target == Summary.UniqueId && target.Validity == 42u &&
                                    (args[1]) is IStoreFlagsRequest change:
                FlagStores++;
                LastStore = change;
                if (ApplyStore)
                    Summary.Flags = change.Action switch
                    {
                        StoreAction.Add => Summary.Flags | change.Flags,
                        StoreAction.Remove => Summary.Flags & ~change.Flags,
                        _ => throw new InvalidOperationException("Expected a single flag to be added or removed.")
                    };
                return Task.FromResult(true);
            case "GetBodyPartAsync" when (args?[1]) is BodyPartText part:
                Downloads.Add(part.PartSpecifier);
                using (var input = new MemoryStream(Encoding.ASCII.GetBytes(Parts[part.PartSpecifier])))
                    return Task.FromResult(MimeEntity.Load(input));
            default:
                throw new InvalidOperationException($"Unexpected IMAP folder call: {method?.Name}");
        }
    }
}

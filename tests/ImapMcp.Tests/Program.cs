using System.Reflection;
using System.Text;
using System.Text.Json;
using ImapMcp.Desktop;
using ImapMcp.Protocol;
using MailKit;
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

async Task<JsonElement> ReadAsync(MailRequest mailRequest) => JsonSerializer.SerializeToElement(
    await ImapMail.ReadFolderAsync(folder, mailRequest, CancellationToken.None), PipeProtocol.Json);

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

    public static (IMailFolder Folder, TestFolder Fixture) Create(UniqueId uid)
    {
        var folder = Create<IMailFolder, TestFolder>();
        var fixture = (TestFolder)folder;
        fixture.Summary = new MessageSummary(0) { UniqueId = uid };
        return (folder, fixture);
    }

    protected override object Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "get_FullName":
                return "News";
            case "get_UidValidity":
                return 42u;
            case "OpenAsync" when (args?[0]) is FolderAccess.ReadOnly:
                ReadOnlyOpens++;
                return Task.FromResult(FolderAccess.ReadOnly);
            case "SearchAsync":
                return Task.FromResult<IList<UniqueId>>([Summary.UniqueId]);
            case "FetchAsync" when (args?[1]) is IFetchRequest fetch &&
                                   fetch.Headers!.Contains("SUBJECT") && fetch.Headers.Contains("FROM"):
                return Task.FromResult<IList<IMessageSummary>>([Summary]);
            case "GetBodyPartAsync" when (args?[1]) is BodyPartText part:
                Downloads.Add(part.PartSpecifier);
                using (var input = new MemoryStream(Encoding.ASCII.GetBytes(Parts[part.PartSpecifier])))
                    return Task.FromResult(MimeEntity.Load(input));
            default:
                throw new InvalidOperationException($"Unexpected IMAP folder call: {method?.Name}");
        }
    }
}

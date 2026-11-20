using System.Text;
using System.Text.RegularExpressions;
using MailKit;
using MimeKit;
using MimeKit.Text;

namespace ImapMcp.Desktop;

internal static partial class MailContent
{
    private const int MaxTextCharacters = 16_000;
    // Keep both text fields and escaped HTML within the pipe's 1 MiB JSON frame.
    private const int MaxHtmlCharacters = 96_000;
    private const long MaxPartBytes = 512_000;

    public static string Subject(IMessageSummary message) =>
        Clip(DecodeLegacyJapanese(message.Headers?[HeaderId.Subject] ?? message.Envelope?.Subject ?? ""), 512);

    public static string From(IMessageSummary message)
    {
        var addresses = message.Envelope?.From;
        var header = message.Headers?.FirstOrDefault(candidate => candidate.Id == HeaderId.From);
        if (header is not null && InternetAddressList.TryParse(header.RawValue, out var parsed))
            addresses = parsed;
        if (addresses is null)
            return "";

        DecodeDisplayNames(addresses);
        return Clip(addresses.ToString(encode: false), 512);
    }

    private static void DecodeDisplayNames(InternetAddressList addresses)
    {
        foreach (var address in addresses)
        {
            if (address.Name is { } name)
                address.Name = DecodeLegacyJapanese(name);
            if (address is GroupAddress group)
                DecodeDisplayNames(group.Members);
        }
    }

    private static string DecodeLegacyJapanese(string value)
    {
        if (!value.Contains('\u001b'))
            return value;

        // Some legacy headers carry raw JIS escapes, even after RFC 2047 decoding.
        // Convert ASCII runs independently so any already-decoded Unicode stays intact.
        return AsciiRuns().Replace(value, run =>
        {
            if (!run.Value.Contains("\u001b$", StringComparison.Ordinal) &&
                !run.Value.Contains("\u001b(I", StringComparison.Ordinal))
                return run.Value;
            try
            {
                var jis = Encoding.GetEncoding(50221, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                return jis.GetString(Encoding.ASCII.GetBytes(run.Value));
            }
            catch (DecoderFallbackException)
            {
                return run.Value;
            }
        });
    }

    [GeneratedRegex(@"[\x00-\x7f]+")]
    private static partial Regex AsciiRuns();

    public static async Task<BodyPartValue> ReadPartAsync(IMailFolder folder, UniqueId uid, BodyPartText? part,
        CancellationToken cancellationToken)
    {
        if (part is null || part.IsAttachment)
            return default;
        if (part.Octets > MaxPartBytes)
            return new(null, true);

        // MailKit fetches the MIME headers and content with BODY.PEEK.
        using var entity = await folder.GetBodyPartAsync(uid, part, cancellationToken);
        return entity is TextPart text ? new(text.Text, false) : default;
    }

    public static MessageBody FormatBody(BodyPartValue plain, BodyPartValue html)
    {
        var text = plain.Content ?? "";
        var conversionTruncated = false;
        if (!string.IsNullOrWhiteSpace(html.Content))
        {
            try
            {
                var converted = new HtmlToText().Convert(html.Content);
                if (!string.IsNullOrWhiteSpace(converted))
                    text = converted;
            }
            catch (FormatException)
            {
                conversionTruncated = true;
            }
        }

        return new(Clip(text, MaxTextCharacters),
            plain.Content is null ? null : Clip(plain.Content, MaxTextCharacters),
            html.Content is null ? null : Clip(html.Content, MaxHtmlCharacters),
            plain.Skipped || html.Skipped || conversionTruncated ||
            text.Length > MaxTextCharacters || plain.Content?.Length > MaxTextCharacters || html.Content?.Length > MaxHtmlCharacters);
    }

    private static string Clip(string text, int limit) =>
        text.Length <= limit ? text : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];

    internal readonly record struct BodyPartValue(string? Content, bool Skipped);
    internal sealed record MessageBody(string Text, string? Plain, string? Html, bool Truncated);
}

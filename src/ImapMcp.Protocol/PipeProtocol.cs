using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace ImapMcp.Protocol;

public sealed record MailRequest(
    string Operation, Guid AccountId = default, string? Folder = null,
    string? Destination = null, string? Query = null, int Limit = 20,
    uint Uid = 0, uint UidValidity = 0, Guid RequestId = default,
    bool? IsRead = null, bool? IsFlagged = null);

public sealed record MailReply(string Status, object? Data = null, string? Message = null);

public static class PipeProtocol
{
    private const int MaximumFrameLength = 1_048_576;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Name
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return $"ImapMcp.{identity.User?.Value ?? throw new InvalidOperationException("Windows user unavailable.")}.{GetSessionId()}";
        }
    }

    private static int GetSessionId()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.SessionId;
    }

    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaximumFrameLength)
            throw new IOException("The request or response is too large.");
        var size = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
        await stream.WriteAsync(size, cancellationToken);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        var size = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(size, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length is <= 0 or > MaximumFrameLength)
            throw new IOException("Invalid pipe frame size.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new JsonException("Missing pipe payload.");
    }

    public static NamedPipeClientStream CreateClient() =>
        new(".", Name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
}

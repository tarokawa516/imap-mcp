using System.ComponentModel;
using System.Text.Json;
using ImapMcp.Protocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ImapMcp.Server;

[McpServerToolType]
public static class MailTools
{
    [McpServerTool(Name = "list_accounts", ReadOnly = true)]
    [Description("List the locally configured IMAP accounts and their IDs.")]
    public static Task<CallToolResult> ListAccounts(CancellationToken cancellationToken) =>
        CallAsync(new MailRequest("list_accounts"), cancellationToken);

    [McpServerTool(Name = "list_mailboxes", ReadOnly = true)]
    [Description("List mailbox folder names for one configured IMAP account.")]
    public static Task<CallToolResult> ListMailboxes(Guid accountId, CancellationToken cancellationToken) =>
        CallAsync(new MailRequest("list_mailboxes", accountId), cancellationToken);

    [McpServerTool(Name = "search_messages", ReadOnly = true)]
    [Description("Search a folder by sender, subject or body text. Empty query lists recent messages by UID. Use the returned UID and UID validity for subsequent requests.")]
    public static Task<CallToolResult> SearchMessages(Guid accountId, string folder, string? query = null, int limit = 20,
        CancellationToken cancellationToken = default) =>
        CallAsync(new MailRequest("search_messages", accountId, Folder: folder, Query: query, Limit: limit), cancellationToken);

    [McpServerTool(Name = "get_message", ReadOnly = true)]
    [Description("Read a message without marking it as seen. Body is readable text, preferably extracted from HTML. BodyText and BodyHtml contain the available MIME alternatives. Use the folder, UID and UID validity returned by search_messages.")]
    public static Task<CallToolResult> GetMessage(Guid accountId, string folder, uint uid, uint uidValidity,
        CancellationToken cancellationToken) =>
        CallAsync(new MailRequest("get_message", accountId, Folder: folder, Uid: uid, UidValidity: uidValidity), cancellationToken);

    [McpServerTool(Name = "move_message", Destructive = true, OpenWorld = true)]
    [Description("Move one message between folders of the same IMAP account. If pending, the original move will execute only after approval on Windows. Use get_write_request to check it.")]
    public static Task<CallToolResult> MoveMessage(Guid accountId, string folder, string destination, uint uid, uint uidValidity,
        CancellationToken cancellationToken) =>
        CallAsync(new MailRequest("move_message", accountId, Folder: folder, Destination: destination,
            Uid: uid, UidValidity: uidValidity), cancellationToken);

    [McpServerTool(Name = "get_write_request", ReadOnly = true)]
    [Description("Check a previously submitted move by request ID. Do not resubmit a pending move.")]
    public static Task<CallToolResult> GetWriteRequest(Guid requestId, CancellationToken cancellationToken) =>
        CallAsync(new MailRequest("get_write_request", RequestId: requestId), cancellationToken);

    private static async Task<CallToolResult> CallAsync(MailRequest request, CancellationToken cancellationToken)
    {
        using var pipe = PipeProtocol.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            await pipe.ConnectAsync(2000, timeout.Token);
            await PipeProtocol.WriteAsync(pipe, request, timeout.Token);
            var reply = await PipeProtocol.ReadAsync<MailReply>(pipe, timeout.Token);
            return Result(reply);
        }
        catch (TimeoutException)
        {
            return Error("Start the ImapMcp Windows application and try again.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error("The Windows application did not respond in time.");
        }
        catch (IOException)
        {
            return Error("Communication with the ImapMcp Windows application was interrupted.");
        }
        catch (UnauthorizedAccessException)
        {
            return Error("Run the Windows application and the MCP client in the same Windows user session and at the same privilege level.");
        }
    }

    private static CallToolResult Error(string message) => Result(new MailReply("error", Message: message));

    private static CallToolResult Result(MailReply reply) => new()
    {
        IsError = reply.Status == "error",
        StructuredContent = JsonSerializer.SerializeToElement(reply, PipeProtocol.Json),
        Content = [new TextContentBlock { Text = JsonSerializer.Serialize(reply, PipeProtocol.Json) }]
    };
}

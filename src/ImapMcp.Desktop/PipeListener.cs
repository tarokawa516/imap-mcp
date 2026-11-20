using System.IO.Pipes;
using System.Text.Json;
using ImapMcp.Protocol;

namespace ImapMcp.Desktop;

internal sealed class PipeListener(MailBroker broker, CancellationToken shutdown)
{
    private const int Concurrency = 8;
    private int listening;
    public bool IsRunning => Volatile.Read(ref listening) > 0;

    public void Start()
    {
        for (var i = 0; i < Concurrency; i++)
            _ = ListenAsync();
    }

    private async Task ListenAsync()
    {
        var name = PipeProtocol.Name;
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, Concurrency,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                Interlocked.Increment(ref listening);
                try
                {
                    await pipe.WaitForConnectionAsync(shutdown).ConfigureAwait(false);
                    using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                    requestTimeout.CancelAfter(TimeSpan.FromSeconds(35));
                    var request = await PipeProtocol.ReadAsync<MailRequest>(pipe, requestTimeout.Token);
                    var reply = await broker.DispatchAsync(request, requestTimeout.Token);
                    await PipeProtocol.WriteAsync(pipe, reply, requestTimeout.Token);
                }
                finally
                {
                    Interlocked.Decrement(ref listening);
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or UnauthorizedAccessException)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }
}

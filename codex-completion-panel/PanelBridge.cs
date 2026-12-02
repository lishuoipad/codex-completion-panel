using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CompletionPanel;

internal sealed record PanelRequest(string Method, string? Id, bool? Selected, double? Value, bool? Enabled);
internal sealed record PanelResponse(PanelSnapshot? Snapshot, string? Error = null);
internal sealed record PanelSnapshot(
    bool Ready, string MonitorStatus, bool Monitoring, bool Starting, bool CanStart,
    string MusicName, string AudioStatus, bool HasMusic, bool PickingMusic, bool Playing, double Volume, bool Loop,
    DateTimeOffset? CatalogUpdatedAt, string SourceError, PanelChat[] Chats, PanelActivity[] Activity);
internal sealed record PanelChat(string Id, string Title, string ProjectLine, string Status, bool Running, bool Selected, bool IsSideChat);
internal sealed record PanelActivity(string Title, string Detail);

internal static class PanelBridge
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Name { get; } = "CodexCompletionPanel." + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes((Environment.UserName + "|" + Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
            .ToLowerInvariant())))[..20].ToLowerInvariant();

    public static async Task Listen(MainWindow panel, CancellationToken lifetime)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(lifetime).ConfigureAwait(false);
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
                _ = Serve(pipe, panel, lifetime);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // An unavailable bridge leaves the standalone window usable.
        }
    }

    private static async Task Serve(NamedPipeServerStream pipe, MainWindow panel, CancellationToken lifetime)
    {
        using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                readDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                var line = await reader.ReadLineAsync(readDeadline.Token).ConfigureAwait(false);
                if (line is null)
                    return;
                var request = line.Length <= 4096 ? JsonSerializer.Deserialize<PanelRequest>(line, Json) : null;
                var response = request is null ? new PanelResponse(null, "请求格式无效。") :
                    await panel.Dispatcher.InvokeAsync(() => panel.HandlePanelRequest(request)).Task.Unwrap().ConfigureAwait(false);
                await writer.WriteLineAsync(JsonSerializer.Serialize(response, Json)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or JsonException or OperationCanceledException or InvalidOperationException)
            {
                // Clients can close the pane or reconnect while a native dialog is open.
            }
        }
    }

    public static async Task<bool> ShowExisting()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", Name, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(deadline.Token);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync("{\"method\":\"show\"}");
            return await reader.ReadLineAsync(deadline.Token) is not null;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            return false;
        }
    }
}

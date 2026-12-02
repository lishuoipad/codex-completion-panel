using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace CompletionPanel;

internal sealed class CodexProcesses : IDisposable
{
    private readonly Dictionary<int, long> started = new();
    private readonly ReadOnlySqlite? database;
    private readonly ReadOnlySqlite.Statement? evidence;
    private readonly ReadOnlySqlite.Statement? activity;

    public CodexProcesses(string logPath)
    {
        foreach (var process in Process.GetProcessesByName("codex"))
        {
            using (process)
            {
                try
                {
                    started[process.Id] = new DateTimeOffset(process.StartTime).ToUnixTimeSeconds();
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception)
                {
                    // The process may have exited during enumeration.
                }
            }
        }

        if (!File.Exists(logPath) || started.Count == 0)
            return;

        try
        {
            database = new ReadOnlySqlite(logPath);
            evidence = database.Prepare("""
                SELECT process_uuid, ts FROM logs
                WHERE thread_id = ?1 AND ts >= ?2 AND instr(feedback_log_body, ?3) > 0
                ORDER BY ts DESC LIMIT 16
                """);
            activity = database.Prepare("""
                SELECT process_uuid, ts FROM logs
                WHERE thread_id = ?1
                ORDER BY ts DESC LIMIT 16
                """);
        }
        catch (IOException)
        {
            evidence?.Dispose();
            database?.Dispose();
        }
    }

    public bool IsRunning(string chatId, Turn? turn) =>
        turn is { Status: "inProgress" } && HasLiveProcess(evidence, chatId, turn);

    public bool HasActivity(string chatId) => HasLiveProcess(activity, chatId);

    private bool HasLiveProcess(ReadOnlySqlite.Statement? query, string chatId, Turn? turn = null)
    {
        if (query is null || query.IsClosed)
            return false;

        var startSecond = turn?.StartedAt / 1000;
        try
        {
            query.Bind(1, chatId);
            if (turn is not null)
            {
                query.Bind(2, startSecond!.Value);
                query.Bind(3, turn.Id);
            }
            while (query.Next())
            {
                var identity = query.Text(0).AsSpan();
                if (!identity.StartsWith("pid:", StringComparison.Ordinal))
                    continue;
                var pid = identity[4..];
                var separator = pid.IndexOf(':');
                var observedAt = query.Integer(1);
                if (separator > 0 && int.TryParse(pid[..separator], out var id) &&
                    started.TryGetValue(id, out var processStart) && processStart <= (startSecond ?? observedAt))
                    return true;
            }
        }
        catch (IOException)
        {
            return false;
        }
        finally
        {
            try { query.Reset(); }
            catch (IOException) { }
        }
        return false;
    }

    public void Dispose()
    {
        activity?.Dispose();
        evidence?.Dispose();
        database?.Dispose();
    }
}

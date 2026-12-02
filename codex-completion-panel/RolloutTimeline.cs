using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace CompletionPanel;

internal sealed class RolloutTimeline(long? watchSince = null)
{
    private const int InitialTail = 2 * 1024 * 1024;
    private const int ReadBudget = 16 * 1024 * 1024;
    private readonly byte[] lineHead = new byte[8 * 1024];
    private readonly Dictionary<string, Turn> completions = new(StringComparer.Ordinal);
    private string path = "";
    private DateTime creationTime;
    private long offset;
    private int headLength;
    private bool skipLine;
    private bool failed;
    private bool readFromBeginning;

    public Turn? Latest { get; private set; }
    public bool StatusKnown => Latest is not null || readFromBeginning;
    public IReadOnlyList<Turn> Completions() => completions.Values.ToArray();

    public RolloutTimeline Follow(long since)
    {
        var follower = new RolloutTimeline(since)
        {
            path = path,
            creationTime = creationTime,
            offset = offset,
            headLength = headLength,
            skipLine = skipLine,
            failed = failed,
            readFromBeginning = readFromBeginning,
            Latest = Latest
        };
        lineHead.AsSpan(0, headLength).CopyTo(follower.lineHead);
        return follower;
    }

    public bool Update(string file, Func<bool> hasProcessActivity)
    {
        if (string.IsNullOrEmpty(file))
            return false;

        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var created = File.GetCreationTimeUtc(file);
            if (!string.Equals(file, path, StringComparison.OrdinalIgnoreCase) || created != creationTime ||
                length < offset)
            {
                path = file;
                creationTime = created;
                Reset(stream, Math.Max(0, length - InitialTail));
                ReadPending(stream, length);
                if (!StatusKnown)
                {
                    var tailStart = Math.Max(0, length - ReadBudget);
                    Reset(stream, tailStart);
                    ReadPending(stream, length);
                    if (!StatusKnown && hasProcessActivity())
                        ReadEarlier(stream, tailStart, length);
                }
                return true;
            }

            ReadPending(stream, length);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ReadEarlier(FileStream stream, long end, long length)
    {
        // Walk back only for threads seen by a live Codex process, then replay the matching suffix.
        while (end > 0 && !StatusKnown)
        {
            var start = Math.Max(0, end - ReadBudget);
            Reset(stream, start);
            ReadPending(stream, end);
            end = start;
        }

        while (offset < length)
        {
            var before = offset;
            ReadPending(stream, length);
            if (offset == before)
                break;
        }
    }

    private void Reset(FileStream stream, long start)
    {
        offset = start;
        stream.Position = Math.Max(0, offset - 1);
        skipLine = offset > 0 && stream.ReadByte() != (byte)'\n';
        readFromBeginning = offset == 0;
        headLength = 0;
        Latest = null;
        failed = false;
    }

    private void ReadPending(FileStream stream, long length)
    {
        var remaining = Math.Min(length - offset, ReadBudget);
        if (remaining == 0)
            return;

        stream.Position = offset;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (remaining > 0)
            {
                var count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (count == 0)
                    break;
                Consume(buffer.AsSpan(0, count));
                offset += count;
                remaining -= count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private void Consume(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var newline = bytes.IndexOf((byte)'\n');
            var part = newline < 0 ? bytes : bytes[..newline];
            if (!skipLine)
            {
                var copyLength = Math.Min(part.Length, lineHead.Length - headLength);
                part[..copyLength].CopyTo(lineHead.AsSpan(headLength));
                headLength += copyLength;
            }

            if (newline < 0)
                return;
            if (!skipLine && Parse(lineHead.AsSpan(0, headLength)) is { } marker)
                Apply(marker);
            headLength = 0;
            skipLine = false;
            bytes = bytes[(newline + 1)..];
        }
    }

    private void Apply(Marker marker)
    {
        var id = marker.TurnId ?? Latest?.Id;
        switch (marker.Kind)
        {
            case "task_started" when marker.TurnId is not null:
                Latest = new Turn(marker.TurnId, "inProgress", marker.Time, 0);
                failed = false;
                break;
            case "error" when !marker.WillRetry && Latest is { Status: "inProgress" } && Latest.Id == id:
                failed = true;
                break;
            case "thread_rolled_back":
                Latest = null;
                failed = false;
                break;
            case "turn_aborted" when id is not null:
            case "task_complete" when id is not null:
                var sameTurn = Latest?.Id == id;
                var status = marker.Kind == "turn_aborted" || (sameTurn && Latest?.Status == "interrupted")
                    ? "interrupted"
                    : sameTurn && (failed || Latest?.Status == "failed") ? "failed" : "completed";
                var turn = new Turn(id, status, sameTurn ? Latest!.StartedAt : marker.StartedAt, marker.Time);
                Latest = turn;
                failed = false;
                if (status == "completed" && watchSince is { } since && marker.Time >= since)
                    completions[id] = turn;
                else if (status is "interrupted" or "failed")
                    completions.Remove(id);
                break;
        }
    }

    private static Marker? Parse(ReadOnlySpan<byte> line)
    {
        if (line.IndexOf("\"event_msg\""u8) < 0 ||
            (line.IndexOf("\"task_started\""u8) < 0 && line.IndexOf("\"task_complete\""u8) < 0 &&
             line.IndexOf("\"turn_aborted\""u8) < 0 && line.IndexOf("\"error\""u8) < 0 &&
             line.IndexOf("\"thread_rolled_back\""u8) < 0))
            return null;

        // Lifecycle metadata comes before large response bodies in a rollout line.
        var reader = new Utf8JsonReader(line, isFinalBlock: false, state: default);
        string? kind = null;
        string? id = null;
        long timestamp = 0;
        long startedAt = 0;
        var isEvent = false;
        var willRetry = false;
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth is not (1 or 2))
                    continue;
                var depth = reader.CurrentDepth;
                if (depth == 1)
                {
                    if (reader.ValueTextEquals("timestamp"u8) && reader.Read() &&
                        reader.TokenType == JsonTokenType.String &&
                        DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out var date))
                        timestamp = date.ToUnixTimeMilliseconds();
                    else if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("type"u8) &&
                             reader.Read() && reader.TokenType == JsonTokenType.String)
                        isEvent = reader.ValueTextEquals("event_msg"u8);
                    continue;
                }

                if (reader.ValueTextEquals("type"u8) && reader.Read() && reader.TokenType == JsonTokenType.String)
                    kind = reader.GetString();
                else if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("turn_id"u8) &&
                         reader.Read() && reader.TokenType == JsonTokenType.String)
                    id = reader.GetString();
                else if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("started_at"u8) &&
                         reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var seconds))
                    startedAt = seconds * 1000;
                else if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("will_retry"u8) &&
                         reader.Read())
                    willRetry = reader.TokenType == JsonTokenType.True;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        return isEvent && kind is not null && timestamp > 0
            ? new Marker(kind, id, timestamp, startedAt, willRetry)
            : null;
    }

    private sealed record Marker(string Kind, string? TurnId, long Time, long StartedAt, bool WillRetry);
}

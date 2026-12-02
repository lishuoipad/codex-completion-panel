using System.IO;

namespace CompletionPanel;

internal sealed record Chat(string Id, string Title, string Project, string Folder, long UpdatedAt, string Status, string? ParentTitle)
{
    public string Updated => DateTimeOffset.FromUnixTimeMilliseconds(UpdatedAt).ToLocalTime().ToString("MM-dd HH:mm");
}

internal sealed record Turn(string Id, string Status, long StartedAt, long CompletedAt);

internal sealed record Goal(string Id, string Status, long CreatedAt, long UpdatedAt)
{
    public bool Complete => Status is "complete" or "completed";
}

internal sealed record WatchEntry(RolloutTimeline Timeline, long Since);
internal sealed record ChatProgress(string Id, Turn? Latest, Goal? Goal, IReadOnlyList<Turn> Completed, string Status, WatchEntry Entry);

internal sealed class CodexStore(string home)
{
    private const string ThreadScope = """
        chat.archived = 0
          AND (chat.source NOT LIKE '{"subagent"%' OR chat.source LIKE '%"thread_spawn"%')
        """;
    private readonly Dictionary<string, RolloutTimeline> catalog = new(StringComparer.Ordinal);

    public static string DefaultHome => Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } value
        ? value
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    public IReadOnlyList<Chat> Chats()
    {
        lock (catalog)
            return ReadCatalog();
    }

    private IReadOnlyList<Chat> ReadCatalog()
    {
        using var state = Open("state_5");
        using var goals = OpenGoals();
        using var processes = new CodexProcesses(Path.Combine(home, "logs_2.sqlite"));
        using var goalQuery = goals?.Prepare(GoalSql);
        using var query = state.Prepare($"""
            SELECT chat.id, COALESCE(NULLIF(TRIM(chat.name), ''), NULLIF(TRIM(chat.title), ''), '未命名对话'),
                   chat.cwd, COALESCE(chat.recency_at_ms, chat.updated_at_ms, chat.updated_at * 1000), chat.rollout_path,
                   chat.attached_thread_parent_id,
                   COALESCE(NULLIF(TRIM(parent.name), ''), NULLIF(TRIM(parent.title), ''), '')
            FROM threads AS chat
            LEFT JOIN threads AS parent ON parent.id = chat.attached_thread_parent_id
            WHERE {ThreadScope}
            ORDER BY COALESCE(chat.recency_at_ms, chat.updated_at_ms, chat.updated_at * 1000) DESC, chat.id
            """);

        var chats = new List<Chat>();
        var currentIds = new HashSet<string>(StringComparer.Ordinal);
        while (query.Next())
        {
            var id = query.Text(0);
            currentIds.Add(id);
            var folder = query.Text(2);
            var project = Path.GetFileName(folder.TrimEnd('/', '\\'));
            var title = string.Join(" ", query.Text(1).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (!catalog.TryGetValue(id, out var timeline))
                catalog.Add(id, timeline = new RolloutTimeline());
            var available = timeline.Update(query.Text(4), () => processes.HasActivity(id));
            var status = StatusLabel(id, timeline, ReadGoal(goalQuery, id), available, processes);
            var parentTitle = query.Text(5).Length == 0 ? null : query.Text(6);
            chats.Add(new Chat(id, title, string.IsNullOrEmpty(project) ? "Codex" : project, folder, query.Integer(3), status, parentTitle));
        }

        foreach (var id in catalog.Keys.Where(id => !currentIds.Contains(id)).ToArray())
            catalog.Remove(id);
        return chats;
    }

    public Watch StartWatch(IReadOnlyList<string> ids, DateTimeOffset since, bool replay = false)
    {
        var start = since.ToUnixTimeMilliseconds();
        lock (catalog)
        {
            var entries = ids.ToDictionary(id => id, id => new WatchEntry(
                !replay && catalog.TryGetValue(id, out var timeline) ? timeline.Follow(start) : new RolloutTimeline(start),
                start), StringComparer.Ordinal);
            return new Watch(this, entries);
        }
    }

    internal sealed class Watch(CodexStore store, Dictionary<string, WatchEntry> entries)
    {
        public int Count
        {
            get
            {
                lock (entries)
                    return entries.Count;
            }
        }

        public void Add(string id, DateTimeOffset since)
        {
            var start = since.ToUnixTimeMilliseconds();
            lock (entries)
                entries.TryAdd(id, new WatchEntry(new RolloutTimeline(start), start));
        }

        public void Remove(string id)
        {
            lock (entries)
                entries.Remove(id);
        }

        public bool IsCurrent(ChatProgress progress)
        {
            lock (entries)
                return entries.TryGetValue(progress.Id, out var entry) && ReferenceEquals(entry, progress.Entry);
        }

        public IReadOnlyList<ChatProgress> Progress()
        {
            KeyValuePair<string, WatchEntry>[] snapshot;
            lock (entries)
                snapshot = entries.ToArray();

            using var state = store.Open("state_5");
            using var goals = store.OpenGoals();
            using var processes = new CodexProcesses(Path.Combine(store.Home, "logs_2.sqlite"));
            using var pathQuery = state.Prepare($"SELECT chat.rollout_path FROM threads AS chat WHERE chat.id = ?1 AND {ThreadScope}");
            using var goalQuery = goals?.Prepare(GoalSql);
            var result = new List<ChatProgress>(snapshot.Length);
            foreach (var (id, entry) in snapshot)
            {
                var timeline = entry.Timeline;
                pathQuery.Bind(1, id);
                var allowed = pathQuery.Next();
                var path = allowed ? pathQuery.Text(0) : "";
                pathQuery.Reset();
                if (!allowed)
                    continue;
                var goal = ReadGoal(goalQuery, id);
                var available = timeline.Update(path, () => processes.HasActivity(id));
                var latest = available ? timeline.Latest : null;
                var status = StatusLabel(id, timeline, goal, available, processes);
                result.Add(new ChatProgress(id, latest, goal, timeline.Completions(), status, entry));
            }
            return result;
        }
    }

    private static string StatusLabel(string id, RolloutTimeline timeline, Goal? goal, bool available, CodexProcesses processes)
    {
        if (!available)
            return "会话记录不可用";
        if (!timeline.StatusKnown)
            return "状态未确认";

        var turn = timeline.Latest;
        if (turn?.Status == "inProgress")
        {
            if (!processes.IsRunning(id, turn))
                return "状态未确认";
            return goal?.Status == "active" ? "目标执行中" : "回合进行中";
        }

        if (goal is not null && !goal.Complete)
        {
            return goal.Status switch
            {
                "active" => "目标待继续",
                "paused" => "目标已暂停",
                "blocked" => "目标受阻",
                _ => "目标已停止"
            };
        }

        return turn?.Status switch
        {
            "completed" when goal?.Complete == true && turn.StartedAt <= goal.UpdatedAt => "目标已完成",
            "completed" => "回合已完成",
            "interrupted" => "回合已中断",
            "failed" => "回合失败",
            _ when goal?.Complete == true => "目标已完成",
            _ => "空闲"
        };
    }

    private const string GoalSql = """
        SELECT goal_id, status, created_at_ms, updated_at_ms
        FROM thread_goals WHERE thread_id = ?1
        """;

    private string Home => home;

    private ReadOnlySqlite Open(string stem) => new(Path.Combine(Home, stem + ".sqlite"));

    private ReadOnlySqlite? OpenGoals() =>
        File.Exists(Path.Combine(home, "goals_1.sqlite")) ? Open("goals_1") : null;

    private static Goal? ReadGoal(ReadOnlySqlite.Statement? query, string id)
    {
        if (query is null)
            return null;

        query.Bind(1, id);
        var goal = query.Next() ? new Goal(query.Text(0), query.Text(1), query.Integer(2), query.Integer(3)) : null;
        query.Reset();
        return goal;
    }
}

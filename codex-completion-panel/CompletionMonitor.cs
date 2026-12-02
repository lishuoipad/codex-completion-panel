namespace CompletionPanel;

internal sealed record Completion(string ChatId, string Kind, DateTimeOffset Time);

internal sealed class CompletionMonitor(DateTimeOffset startedAt, IReadOnlyList<ChatProgress> baseline)
{
    private readonly HashSet<(string Chat, string Turn)> seenTurns = baseline
        .SelectMany(chat => chat.Completed.Select(turn => (chat.Id, turn.Id))).ToHashSet();
    private readonly HashSet<(string Chat, string Goal)> seenGoals = baseline
        .Where(chat => chat.Goal?.Complete == true).Select(chat => (chat.Id, chat.Goal!.Id)).ToHashSet();

    public IReadOnlyList<Completion> Observe(IReadOnlyList<ChatProgress> snapshot)
    {
        var completions = new List<Completion>();
        foreach (var chat in snapshot)
        {
            var goal = chat.Goal;
            if (goal?.Complete == true &&
                goal.UpdatedAt >= startedAt.ToUnixTimeMilliseconds() &&
                !(chat.Latest is { Status: "inProgress" } latest &&
                    latest.StartedAt >= goal.CreatedAt && latest.StartedAt <= goal.UpdatedAt) &&
                seenGoals.Add((chat.Id, goal.Id)))
            {
                completions.Add(new(chat.Id, "目标完成", DateTimeOffset.FromUnixTimeMilliseconds(goal.UpdatedAt)));
            }

            foreach (var turn in chat.Completed)
            {
                if (!seenTurns.Add((chat.Id, turn.Id)))
                    continue;

                var belongsToGoal = goal is not null && turn.CompletedAt >= goal.CreatedAt &&
                    (!goal.Complete || turn.StartedAt <= goal.UpdatedAt);
                if (!belongsToGoal && turn.CompletedAt >= startedAt.ToUnixTimeMilliseconds())
                    completions.Add(new(chat.Id, "回合完成", DateTimeOffset.FromUnixTimeMilliseconds(turn.CompletedAt)));
            }
        }

        return completions.OrderBy(completion => completion.Time).ToArray();
    }
}

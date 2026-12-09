using System.Text.Json;

namespace T3Watcher;

internal readonly record struct SessionAgent(string Name, string Key)
{
    public static SessionAgent Unknown { get; } = new("未知 Agent", "unknown");
}

internal sealed record SessionRun(
    string Id,
    DateTimeOffset? RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string Agent,
    string AgentKey,
    string Status);

internal static class SessionRunData
{
    public static async Task<SessionRun?> ReadAsync(McpConnection client, ThreadRow row, CancellationToken token)
    {
        if (row.RunKey is not { Length: > 0 } runId) return null;

        var response = await client.CallAsync("t3_thread_read", new
        {
            threadId = row.Id,
            view = "activity",
            beforePosition = 0,
            limit = 1,
            runLimit = 3,
            maxCharsPerItem = 1,
        }, token).ConfigureAwait(false);

        if (!response.TryGetProperty("thread", out var thread) ||
            McpConnection.Text(thread, "threadId") != row.Id ||
            McpConnection.Text(thread, "latestRunId") != runId ||
            !response.TryGetProperty("recentRuns", out var runs) || runs.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var run in runs.EnumerateArray())
        {
            if (McpConnection.Text(run, "runId") != runId || McpConnection.Text(run, "status") is not { } status)
                continue;

            var providerId = McpConnection.Text(run, "providerInstanceId");
            var agent = providerId is not null && row.KnownAgents?.TryGetValue(providerId, out var resolved) == true
                ? resolved
                : providerId is not null && providerId == row.ProviderInstanceId
                    ? new(row.Agent, row.AgentKey)
                    : SessionAgent.Unknown;

            return new SessionRun(runId, Timestamp(run, "requestedAt"), Timestamp(run, "startedAt"),
                Timestamp(run, "completedAt"), agent.Name, agent.Key, status);
        }

        return null;
    }

    private static DateTimeOffset? Timestamp(JsonElement value, string name) =>
        value.TryGetProperty(name, out var timestamp) && timestamp.ValueKind == JsonValueKind.String &&
        timestamp.TryGetDateTimeOffset(out var result) ? result : null;
}

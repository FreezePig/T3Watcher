using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace T3Watcher;

internal enum SessionActivity { None, Compacting, Timing, TimingCompleted }

internal sealed record SessionActivities(
    IReadOnlyDictionary<string, SessionActivity> Labels, IReadOnlyList<JsonElement> ExtraThreads);

internal sealed class SessionActivityMonitor(Func<string, object, CancellationToken, Task<JsonElement>> read)
{
    private const string ScheduledMessagePrefix = "scheduled-task-message:";
    private static readonly TimeSpan PlanRefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DetailRefreshInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DetailBudget = TimeSpan.FromSeconds(3);
    private const int ReadsPerRefresh = 8;

    private sealed record Plan(bool Enabled, string? ThreadId);
    private sealed record Occurrence(string TaskId, long FiredAt, bool Completed);
    private sealed record Detail(JsonElement Thread, bool Compacting, Occurrence? Timing, long ReadAt);

    private Dictionary<string, Plan>? plans;
    private long lastPlanAttempt;
    private long plansReadAt;
    private readonly HashSet<string> watchedThreads = new(StringComparer.Ordinal);
    private readonly HashSet<string> confirmClosure = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Detail> details = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> attempts = new(StringComparer.Ordinal);

    internal async Task<SessionActivities> ReadAsync(IReadOnlyList<JsonElement> source, bool force, CancellationToken token)
    {
        var listed = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var thread in source)
            if (Text(thread, "threadId") is { } id) listed.TryAdd(id, thread);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(DetailBudget);
        try
        {
            await RefreshPlansAsync(force, budget.Token).ConfigureAwait(false);
            var configured = (plans?.Values ?? Enumerable.Empty<Plan>())
                .Select(plan => plan.ThreadId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var candidates = listed.Where(pair => IsActive(pair.Value) || watchedThreads.Contains(pair.Key)).Select(pair => pair.Key)
                .Concat(configured)
                .Concat(watchedThreads.Where(id => details.TryGetValue(id, out var detail) && IsActive(detail.Thread)))
                .Concat(confirmClosure);
            // A new-thread schedule can start and finish between two list snapshots.
            if (plans is not null)
                candidates = candidates.Concat(listed.Where(pair => Text(pair.Value, "status") == "completed")
                    .OrderByDescending(pair => Text(pair.Value, "updatedAt"), StringComparer.Ordinal).Take(24).Select(pair => pair.Key));

            foreach (var id in candidates.Distinct(StringComparer.Ordinal)
                         .Where(id => NeedsDetail(id, listed.GetValueOrDefault(id), configured.Contains(id), force))
                         .OrderBy(id => attempts.GetValueOrDefault(id)).Take(ReadsPerRefresh).ToArray())
            {
                attempts[id] = Stopwatch.GetTimestamp();
                await ReadDetailAsync(id, listed.GetValueOrDefault(id), budget.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();

        foreach (var id in attempts.Keys.Where(id => !listed.ContainsKey(id) && !watchedThreads.Contains(id)).ToArray())
        {
            details.Remove(id);
            attempts.Remove(id);
        }
        return Classify(listed);
    }

    private async Task RefreshPlansAsync(bool force, CancellationToken token)
    {
        if (!force && lastPlanAttempt != 0 && Stopwatch.GetElapsedTime(lastPlanAttempt) < PlanRefreshInterval) return;
        lastPlanAttempt = Stopwatch.GetTimestamp();
        if (await TryReadAsync("list_scheduled_tasks", new { }, token).ConfigureAwait(false) is not { } data ||
            Property(data, "tasks") is not { ValueKind: JsonValueKind.Array } items) return;

        var snapshot = new Dictionary<string, Plan>(StringComparer.Ordinal);
        foreach (var task in items.EnumerateArray())
        {
            var enabled = Property(task, "enabled");
            if (Text(task, "scheduledTaskId") is not { Length: > 0 } id ||
                enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                Text(Property(task, "schedule"), "type") is not { } kind)
                return;
            if (kind is "interval" or "fixed_time" or "once")
                snapshot[id] = new(enabled.GetBoolean(), Text(task, "boundThreadId"));
        }
        if (plans is not null)
        {
            foreach (var (id, previous) in plans)
            {
                if (!previous.Enabled || snapshot.GetValueOrDefault(id)?.Enabled == true) continue;
                // Closing a plan can precede the final run's terminal update.
                if (previous.ThreadId is { } threadId) confirmClosure.Add(threadId);
                else
                {
                    var latest = details.Where(pair => pair.Value.Timing?.TaskId == id)
                        .OrderByDescending(pair => pair.Value.Timing!.FiredAt).FirstOrDefault();
                    if (latest.Key is { } observedId) confirmClosure.Add(observedId);
                }
            }
        }
        plans = snapshot;
        plansReadAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var id in snapshot.Values.Select(plan => plan.ThreadId).OfType<string>()) watchedThreads.Add(id);
    }

    private bool NeedsDetail(string id, JsonElement thread, bool configured, bool force)
    {
        if (!details.TryGetValue(id, out var previous) || confirmClosure.Contains(id)) return true;
        if (thread.ValueKind == JsonValueKind.Object)
        {
            if (!SameRun(previous.Thread, thread)) return true;
            bool completionPending = Text(thread, "status") == "completed" && previous.Timing is { Completed: false };
            if (!force && !IsActive(thread) && !completionPending) return false;
        }
        else if (!configured && !IsActive(previous.Thread)) return false;
        return force || Stopwatch.GetElapsedTime(attempts[id]) >= DetailRefreshInterval;
    }

    private async Task ReadDetailAsync(string id, JsonElement listed, CancellationToken token)
    {
        bool activity = listed.ValueKind == JsonValueKind.Undefined || IsActive(listed);
        var response = await ReadThreadAsync(id, activity ? "activity" : "messages", token).ConfigureAwait(false);
        var thread = Property(response, "thread");
        if (Text(thread, "threadId") != id) return;

        var old = details.GetValueOrDefault(id);
        bool compacting = activity && Text(thread, "activeRunId") is { } activeRun &&
            Items(response, "items").Any(item => Text(item, "type") == "compaction" &&
                Text(item, "status") == "running" && Text(item, "runId") == activeRun &&
                Text(item, "sourceThreadId") == id);
        var occurrence = ReadOccurrence(response, id, Text(thread, "latestRunId"));
        if (activity && occurrence is null && (!IsActive(thread) || old is null || !SameRun(old.Thread, thread)) &&
            (watchedThreads.Contains(id) || plans?.Values.Any(plan => plan.Enabled && plan.ThreadId is null) == true))
        {
            var messages = await ReadThreadAsync(id, "messages", token).ConfigureAwait(false);
            if (SameRun(Property(messages, "thread"), thread))
                occurrence = ReadOccurrence(messages, id, Text(thread, "latestRunId"));
        }
        if (occurrence is null && old is not null && SameRun(old.Thread, thread)) occurrence = old.Timing;
        if (occurrence is not null) watchedThreads.Add(id);
        details[id] = new(thread, compacting, occurrence, Stopwatch.GetTimestamp());
        if (listed.ValueKind == JsonValueKind.Undefined || SameRun(listed, thread)) confirmClosure.Remove(id);
    }

    private async Task<JsonElement> ReadThreadAsync(string id, string view, CancellationToken token) =>
        await TryReadAsync("t3_thread_read", new { threadId = id, view, limit = 40, runLimit = 3, maxCharsPerItem = 1 }, token)
            .ConfigureAwait(false) ?? default;

    private SessionActivities Classify(Dictionary<string, JsonElement> listed)
    {
        var phases = new Dictionary<string, SessionActivity>(StringComparer.Ordinal);
        var extra = new List<JsonElement>();
        var openBound = (plans?.Values ?? Enumerable.Empty<Plan>()).Where(plan => plan.Enabled)
            .Select(plan => plan.ThreadId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var latestByPlan = new Dictionary<string, (string ThreadId, long FiredAt)>(StringComparer.Ordinal);
        foreach (var (id, detail) in details)
        {
            if (detail.Timing is not { } occurrence) continue;
            if (!latestByPlan.TryGetValue(occurrence.TaskId, out var latest) || occurrence.FiredAt > latest.FiredAt)
                latestByPlan[occurrence.TaskId] = (id, occurrence.FiredAt);
        }

        foreach (var id in listed.Keys.Concat(watchedThreads).Distinct(StringComparer.Ordinal))
        {
            var detail = details.GetValueOrDefault(id);
            bool visible = listed.TryGetValue(id, out var thread);
            if (!visible)
            {
                if (detail is null) continue;
                thread = detail.Thread;
            }
            bool comparable = detail is not null && SameRun(detail.Thread, thread);
            var occurrence = comparable ? detail!.Timing : null;
            var plan = occurrence is null ? null : plans?.GetValueOrDefault(occurrence.TaskId);
            bool latestOccurrence = occurrence is not null &&
                latestByPlan.TryGetValue(occurrence.TaskId, out var latest) && latest.ThreadId == id;

            var phase = SessionActivity.None;
            if (comparable && IsActive(thread) && detail!.Compacting &&
                Stopwatch.GetElapsedTime(detail.ReadAt) <= PlanRefreshInterval)
                phase = SessionActivity.Compacting;
            else if (openBound.Contains(id) || confirmClosure.Contains(id) ||
                (latestOccurrence && plan is { ThreadId: null, Enabled: true }) ||
                (occurrence is not null && IsActive(thread)))
                phase = SessionActivity.Timing;
            else if (plans is not null && latestOccurrence && occurrence is { Completed: true } && Text(thread, "status") == "completed" &&
                (plan is { Enabled: false } ||
                 (plan is null && occurrence.FiredAt <= plansReadAt)))
                phase = SessionActivity.TimingCompleted;

            if (phase == SessionActivity.None) continue;
            phases[id] = phase;
            if (!visible) extra.Add(thread);
        }
        return new(phases, extra);
    }

    private static Occurrence? ReadOccurrence(JsonElement response, string threadId, string? runId)
    {
        if (runId is null) return null;
        const StringComparison comparison = StringComparison.Ordinal;
        foreach (var item in Items(response, "items"))
        {
            if (Text(item, "type") != "user_message" || Text(item, "sourceThreadId") != threadId ||
                Text(item, "visibility") != "local" || Text(item, "runId") != runId ||
                Text(item, "messageId") is not { } messageId || !messageId.StartsWith(ScheduledMessagePrefix, comparison))
                continue;
            int triggerStart = messageId.LastIndexOf(':');
            if (messageId[(triggerStart + 1)..] is not ("scheduled" or "manual")) continue;
            int timeStart = messageId.LastIndexOf(':', triggerStart - 1);
            if (timeStart <= ScheduledMessagePrefix.Length ||
                !long.TryParse(messageId.AsSpan(timeStart + 1, triggerStart - timeStart - 1),
                    NumberStyles.None, CultureInfo.InvariantCulture, out long firedAt)) continue;

            bool completed = Items(response, "recentRuns").Any(run => Text(run, "runId") == runId &&
                Text(run, "status") == "completed" && Text(run, "completedAt") is { Length: > 0 });
            return new(messageId[ScheduledMessagePrefix.Length..timeStart], firedAt, completed);
        }
        return null;
    }

    private async Task<JsonElement?> TryReadAsync(string tool, object args, CancellationToken token)
    {
        try { return await read(tool, args, token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or HttpRequestException or JsonException) { return null; }
    }

    private static bool IsActive(JsonElement thread) => ThreadRow.IsActiveStatus(Text(thread, "status"));
    private static bool SameRun(JsonElement first, JsonElement second) =>
        Text(first, "threadId") == Text(second, "threadId") && Text(first, "latestRunId") == Text(second, "latestRunId") &&
        Text(first, "status") == Text(second, "status");
    private static string? Text(JsonElement json, string key) => McpConnection.Text(json, key);
    private static JsonElement Property(JsonElement json, string key) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) ? value : default;
    private static IEnumerable<JsonElement> Items(JsonElement json, string key) =>
        Property(json, key) is { ValueKind: JsonValueKind.Array } values ? values.EnumerateArray() : [];
}

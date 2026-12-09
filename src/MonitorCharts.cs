using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;

namespace T3Watcher;

internal enum MonitorView { Sessions, Details, Todo }

internal sealed partial class MonitorViewModel
{
    private sealed record CachedRun(string RunKey, string ThreadStatus, SessionRun? Run, DateTimeOffset RetryAt);

    private static readonly TimeSpan HostHistoryLength = TimeSpan.FromMinutes(15);
    private readonly DispatcherTimer hostTimer = new() { Interval = HostLoadSource.SamplingInterval };
    private readonly Dictionary<string, List<HostLoadSample>> hostHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedRun> sessionRuns = new(StringComparer.Ordinal);
    private McpConnection? hostConnection;
    private McpConnection? samplingConnection;
    private McpConnection? detailsConnection;
    private CancellationTokenSource? detailsRequest;
    private Uri? chartEndpoint;
    private string? hostEnvironmentId;
    private MonitorView view;
    private bool panelVisible;
    private IReadOnlyList<string>? sessionViewport;
    private IReadOnlyList<HostLoadSample> hostSamples = [];
    private IReadOnlyList<SessionFlowItem> sessionFlow = [];

    public IReadOnlyList<HostLoadSample> HostSamples => hostSamples;
    public IReadOnlyList<SessionFlowItem> SessionFlow => sessionFlow;
    public bool SessionListVisible => view == MonitorView.Sessions;
    public bool SessionDetailsOpen => view == MonitorView.Details;
    public bool TodoVisible => view == MonitorView.Todo;
    public bool MonitorViewsVisible => !TodoVisible;

    internal void SelectView(MonitorView next)
    {
        if (view == next) return;
        view = next;
        Notify(nameof(SessionListVisible));
        Notify(nameof(SessionDetailsOpen));
        Notify(nameof(TodoVisible));
        Notify(nameof(MonitorViewsVisible));
        Notify(nameof(TagResultsEmpty));
        if (SessionDetailsOpen)
        {
            UpdateSessionFlow();
            _ = RefreshSessionRunsAsync();
        }
        else
        {
            sessionViewport = null;
            detailsRequest?.Cancel();
        }
    }

    internal void SetPanelVisible(bool value)
    {
        if (panelVisible == value) return;
        panelVisible = value;
        if (value) _ = RefreshSessionRunsAsync();
        else detailsRequest?.Cancel();
    }

    internal void SetSessionViewport(IReadOnlyList<string> ids)
    {
        if (sessionViewport is not null && sessionViewport.SequenceEqual(ids)) return;
        sessionViewport = ids;
        _ = RefreshSessionRunsAsync();
    }

    private void AttachCharts(Uri endpoint, OAuthGrant grant)
    {
        DetachCharts();
        if (chartEndpoint != endpoint)
        {
            hostEnvironmentId = null;
            sessionRuns.Clear();
            sessionViewport = null;
            Set(ref hostSamples, [], nameof(HostSamples));
        }

        chartEndpoint = endpoint;
        hostConnection = new McpConnection(endpoint, grant);
        detailsConnection = new McpConnection(endpoint, grant);
        _ = SampleHostAsync();
    }

    private void DetachCharts()
    {
        detailsRequest?.Cancel();
        var previousHost = hostConnection;
        var previousDetails = detailsConnection;
        hostConnection = detailsConnection = null;
        previousHost?.Dispose();
        previousDetails?.Dispose();
    }

    private async Task SampleHostAsync()
    {
        if (disposed) return;
        var now = DateTimeOffset.UtcNow;
        var sample = new HostLoadSample(now, hostEnvironmentId, null, null, null);
        if (hostConnection is not { } client || chartEndpoint is not { } endpoint || ReferenceEquals(samplingConnection, client))
        {
            if (hostEnvironmentId is not null) RecordHostSample(sample);
            return;
        }

        samplingConnection = client;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(HostLoadSource.SamplingInterval - TimeSpan.FromSeconds(1));
            var result = await Task.Run(() => HostLoadSource.ReadAsync(client, endpoint, timeout.Token), timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            sample = result with { SampledAt = now };
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or
                                   OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            if (ReferenceEquals(samplingConnection, client)) samplingConnection = null;
        }
        if (!disposed && ReferenceEquals(hostConnection, client) &&
            (hostSamples.Count == 0 || hostSamples[^1].SampledAt <= now))
            RecordHostSample(sample);
    }

    private void RecordHostSample(HostLoadSample sample)
    {
        bool learnedEnvironment = hostEnvironmentId is null && sample.EnvironmentId is not null;
        hostEnvironmentId = sample.EnvironmentId ?? hostEnvironmentId;
        if (hostEnvironmentId is not { } environment) return;

        var cutoff = sample.SampledAt - HostHistoryLength;
        foreach (var (key, history) in hostHistory.ToArray())
        {
            history.RemoveAll(item => item.SampledAt < cutoff);
            if (history.Count == 0) hostHistory.Remove(key);
        }
        if (!hostHistory.TryGetValue(environment, out var samples))
            hostHistory[environment] = samples = [];
        samples.Add(sample);
        Set(ref hostSamples, samples.ToArray(), nameof(HostSamples));
        if (learnedEnvironment)
        {
            threads = threads.Select(IdentifyTagRow).ToArray();
            UpdateLists();
        }
    }

    private void UpdateSessionFlow()
    {
        var rows = running.Concat(processing).ToArray();
        var activeIds = threads.Where(row => reviewState.GroupFor(row) is ThreadGroup.Running or ThreadGroup.Processing)
            .Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var key in sessionRuns.Keys.Where(key => !activeIds.Contains(key)).ToArray())
            sessionRuns.Remove(key);
        if (!SessionDetailsOpen)
        {
            // Reuse current visuals when the view reopens, without retaining obsolete rows.
            if (sessionFlow.Any(item => !activeIds.Contains(item.Id)))
                Set(ref sessionFlow, sessionFlow.Where(item => activeIds.Contains(item.Id)).ToArray(), nameof(SessionFlow));
            return;
        }

        var items = rows.Select(row =>
        {
            var run = sessionRuns.TryGetValue(row.Id, out var cached) && cached.RunKey == row.RunKey ? cached.Run : null;
            var runningNow = row.Group == ThreadGroup.Running && run is { StartedAt: not null, CompletedAt: null };
            var status = row.Group == ThreadGroup.Processing ? $"处理中 · {row.StatusLabel}" : row.StatusLabel;
            return new SessionFlowItem(row.Id, row.ProjectId, row.Project, row.Title, run?.Agent ?? row.Agent,
                run?.AgentKey ?? row.AgentKey, status, runningNow, run?.RequestedAt, run?.StartedAt, run?.CompletedAt)
            {
                ProjectBadgeBackground = row.IconBackground,
                ProjectBadgeForeground = row.IconForeground,
                ProjectBadgeText = row.IconText,
                TagNames = row.TagNames
            };
        }).ToArray();
        if (!sessionFlow.SequenceEqual(items)) Set(ref sessionFlow, items, nameof(SessionFlow));
    }

    private async Task RefreshSessionRunsAsync()
    {
        if (disposed || !panelVisible || !SessionDetailsOpen || detailsRequest is not null || detailsConnection is not { } client)
            return;

        var rows = running.Concat(processing).ToArray();
        var rowById = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var viewport = sessionViewport ?? rows.Take(8).Select(row => row.Id).ToArray();
        var now = DateTimeOffset.UtcNow;
        var pending = viewport.Where(rowById.ContainsKey).Select(id => rowById[id])
            .Where(row => row.RunKey is not null && NeedsRunDetails(row, now)).Take(6).ToArray();
        if (pending.Length == 0) return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        detailsRequest = request;
        try
        {
            foreach (var row in pending)
            {
                if (request.IsCancellationRequested || !ReferenceEquals(detailsConnection, client)) break;
                if (!IsChartRowCurrent(row)) continue;

                SessionRun? result = null;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(6));
                    result = await SessionRunData.ReadAsync(client, row, timeout.Token);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or
                                           OperationCanceledException or ObjectDisposedException) { }

                if (request.IsCancellationRequested || !ReferenceEquals(detailsConnection, client)) break;
                if (!IsChartRowCurrent(row)) continue;
                if (result is null && sessionRuns.TryGetValue(row.Id, out var existing) && existing.RunKey == row.RunKey)
                    result = existing.Run;
                var timingIsUsable = result?.StartedAt is not null && (row.IsActive || result.CompletedAt is not null);
                sessionRuns[row.Id] = new(row.RunKey!, row.Status, result,
                    timingIsUsable ? DateTimeOffset.MaxValue : DateTimeOffset.UtcNow.AddSeconds(10));
                UpdateSessionFlow();
            }
        }
        finally { detailsRequest = null; }
    }

    private bool NeedsRunDetails(ThreadRow row, DateTimeOffset now) =>
        !sessionRuns.TryGetValue(row.Id, out var cached) || cached.RunKey != row.RunKey ||
        cached.ThreadStatus != row.Status || cached.RetryAt <= now;

    private bool IsChartRowCurrent(ThreadRow row) =>
        running.Concat(processing).Any(current => current.Id == row.Id && current.RunKey == row.RunKey && current.Status == row.Status);
}

namespace T3Watcher;

internal sealed partial class MonitorViewModel
{
    private IReadOnlyList<MonitorProject> projects = [];
    public IEnumerable<string> ProjectNames => projects.Select(p => p.Name).Distinct().Order();

    internal static TodoSessionReference Reference(ThreadRow row)
    {
        var key = row.SessionKey ?? throw new ArgumentException("会话没有环境标识。", nameof(row));
        TodoProjectReference? project = string.IsNullOrWhiteSpace(row.ProjectId) ? null :
            new(new TodoProjectKey(key.EnvironmentId, row.ProjectId), row.Project);
        return new(key, row.Title, project, row.Link?.AbsoluteUri);
    }

    internal bool OpenTodoSession(TodoSessionReference reference)
    {
        var key = reference.Key;
        var row = threads.FirstOrDefault(thread => thread.SessionKey == key);
        var (desktop, link) = MonitorData.ThreadLinks(row?.Link?.AbsoluteUri, key.ThreadId, key.EnvironmentId);
        if (desktop is null) (desktop, link) = MonitorData.ThreadLinks(reference.Link, key.ThreadId, key.EnvironmentId);
        if (desktop is null || !TryOpenSessionRoute(desktop, link)) return false;
        if (row is not null && reviewState.MarkViewed(row)) UpdateLists();
        return true;
    }
}

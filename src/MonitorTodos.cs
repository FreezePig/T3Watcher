namespace T3Watcher;

internal sealed record TodoCatalog(IReadOnlyList<TodoProjectReference> Projects,
    IReadOnlyList<TodoSessionDisplay> Sessions, IReadOnlyList<string> Environments, bool Online);

internal sealed partial class MonitorViewModel
{
    private IReadOnlyList<MonitorProject> todoProjectDirectory = [];

    internal TodoCatalog TodoCatalog { get; private set; } = new([], [], [], false);
    internal event EventHandler? TodoCatalogChanged;

    private void UpdateTodoCatalog(IReadOnlyList<ThreadRow> visible, bool online)
    {
        // Use the full snapshot before the view's tag filter, with its own stable ordering.
        var sessions = visible.Where(row => row.TagKey is not null)
            .OrderByDescending(row => row.UpdatedAt).ThenBy(row => row.Id, StringComparer.Ordinal)
            .Select(ToTodoSession).ToArray();
        var environments = sessions.Select(session => session.Reference.Key.EnvironmentId).ToHashSet(StringComparer.Ordinal);
        if (hostEnvironmentId is { Length: > 0 } host) environments.Add(host);
        var catalogEnvironment = hostEnvironmentId ?? (environments.Count == 1 ? environments.Single() : null);
        var projects = new Dictionary<TodoProjectKey, TodoProjectReference>();
        foreach (var project in todoProjectDirectory)
        {
            var environment = project.EnvironmentId ?? catalogEnvironment;
            if (string.IsNullOrWhiteSpace(environment)) continue;
            var key = new TodoProjectKey(environment, project.Id);
            projects.TryAdd(key, new TodoProjectReference(key, project.Name));
            environments.Add(environment);
        }
        foreach (var session in sessions)
            if (session.Reference.Project is { } project) projects.TryAdd(project.Key, project);

        var next = new TodoCatalog(projects.Values.OrderBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(project => project.Key.EnvironmentId, StringComparer.Ordinal)
                .ThenBy(project => project.Key.ProjectId, StringComparer.Ordinal).ToArray(),
            sessions, environments.Order(StringComparer.Ordinal).ToArray(), online);
        if (TodoCatalog.Online == next.Online && TodoCatalog.Projects.SequenceEqual(next.Projects) &&
            TodoCatalog.Sessions.SequenceEqual(next.Sessions) && TodoCatalog.Environments.SequenceEqual(next.Environments)) return;

        TodoCatalog = next;
        TodoCatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    private static TodoSessionDisplay ToTodoSession(ThreadRow row)
    {
        var tagKey = row.TagKey!.Value;
        var key = new TodoSessionKey(tagKey.EnvironmentId, tagKey.ThreadId);
        TodoProjectReference? project = string.IsNullOrWhiteSpace(row.ProjectId) ? null :
            new(new TodoProjectKey(key.EnvironmentId, row.ProjectId), row.Project);
        return new(new TodoSessionReference(key, row.Title, project, row.Link?.AbsoluteUri), null, row.Group, row.CanOpen);
    }

    private void SetTodoCatalogOffline()
    {
        if (!TodoCatalog.Online) return;
        TodoCatalog = TodoCatalog with { Online = false };
        TodoCatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    internal bool OpenTodoSession(TodoSessionReference reference)
    {
        var key = reference.Key;
        var row = threads.FirstOrDefault(thread => thread.TagKey is { } identity &&
            identity.EnvironmentId == key.EnvironmentId && identity.ThreadId == key.ThreadId);
        var (desktop, link) = MonitorData.ThreadLinks(row?.Link?.AbsoluteUri, key.ThreadId, key.EnvironmentId);
        if (desktop is null) (desktop, link) = MonitorData.ThreadLinks(reference.Link, key.ThreadId, key.EnvironmentId);
        if (desktop is null || !TryOpenSessionRoute(desktop, link)) return false;
        if (row is not null && reviewState.MarkViewed(row)) UpdateLists();
        return true;
    }
}

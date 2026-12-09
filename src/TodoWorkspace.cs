using System.ComponentModel;
using System.IO;
using System.Windows;

namespace T3Watcher;

internal sealed class TodoWorkspace : IDisposable
{
    private readonly MonitorViewModel model;
    private readonly TodoBoard board;
    private readonly TodoCompanion companion;
    private readonly TodoStore store;
    private readonly SemaphoreSlim database = new(1);
    private IReadOnlyList<TodoItem> items = [];
    private IReadOnlyDictionary<TodoProjectKey, TodoProjectReference> projects = new Dictionary<TodoProjectKey, TodoProjectReference>();
    private IReadOnlyDictionary<TodoSessionKey, TodoSessionDisplay> sessions = new Dictionary<TodoSessionKey, TodoSessionDisplay>();
    private Guid? selectedId;
    private bool loaded;
    private bool savingReferences;
    private bool disposed;

    internal TodoWorkspace(Window owner, MonitorViewModel model, TodoBoard board, TodoStore? store = null)
    {
        this.model = model;
        this.board = board;
        this.store = store ?? new TodoStore();
        companion = new TodoCompanion(owner, board.InlineHost);
        board.CreateRequested = title => SaveAsync(() => this.store.Create(title));
        board.EditRequested = (item, title) => SaveAsync(() => this.store.Rename(item.Id, item.Revision, title));
        board.CompleteRequested = (item, completed) => SaveAsync(() => this.store.SetCompleted(item.Id, item.Revision, completed));
        board.DeleteRequested = DeleteAsync;
        board.SelectRequested = id =>
        {
            selectedId = selectedId == id ? null : id;
            Refresh();
        };
        board.ReloadRequested = () => _ = ReloadAsync();
        companion.LinkRequested = (item, session) => SaveAsync(() => this.store.Link(item.Id, item.Revision, session));
        companion.UnlinkRequested = (item, key) => SaveAsync(() => this.store.Unlink(item.Id, item.Revision, key));
        companion.OpenRequested = OpenSession;
        companion.CloseRequested = CloseAssociations;
        model.PropertyChanged += OnViewChanged;
        model.TodoCatalogChanged += OnCatalogChanged;
        OnCatalogChanged(model, EventArgs.Empty);
    }

    internal async Task LoadAsync()
    {
        if (loaded) return;
        await ReloadAsync(acceptDraftRevision: false);
    }

    private async Task ReloadAsync(bool acceptDraftRevision = true)
    {
        bool success = await RunDatabaseAsync(store.Load, result =>
        {
            items = result;
            loaded = true;
            if (selectedId is { } id && items.All(item => item.Id != id)) selectedId = null;
            Refresh();
            if (acceptDraftRevision) board.AcceptReload();
        });
        if (success) _ = SaveReferencesAsync();
    }

    private async Task<bool> SaveAsync(Func<TodoItem> write)
    {
        if (!loaded) await LoadAsync();
        if (!loaded) return false;
        bool success = await RunDatabaseAsync(write, item =>
        {
            items = items.Where(previous => previous.Id != item.Id).Append(item).ToArray();
            Refresh();
        });
        if (success) _ = SaveReferencesAsync();
        return success;
    }

    private Task<bool> DeleteAsync(TodoItem item) => RunDatabaseAsync(() =>
    {
        store.Delete(item.Id, item.Revision);
        return item.Id;
    }, id =>
    {
        items = items.Where(previous => previous.Id != id).ToArray();
        if (selectedId == id) selectedId = null;
        Refresh();
    });

    private async Task<bool> RunDatabaseAsync<T>(Func<T> operation, Action<T> apply)
    {
        if (disposed) return false;
        await database.WaitAsync();
        try
        {
            if (disposed) return false;
            var result = await Task.Run(operation);
            if (disposed) return false;
            SetNotice(null);
            apply(result);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!disposed) SetNotice(exception.Message);
            return false;
        }
        finally { database.Release(); }
    }

    private async Task SaveReferencesAsync()
    {
        if (disposed || !loaded || savingReferences || items.Count == 0) return;
        savingReferences = true;
        TodoCatalog? catalog = null;
        await database.WaitAsync();
        try
        {
            if (disposed) return;
            catalog = model.TodoCatalog;
            var updated = items.Select(RefreshReferences).ToArray();
            if (items.SequenceEqual(updated)) return;

            var projectUpdates = updated.SelectMany(item => item.Projects.Concat(
                    item.Sessions.Select(session => session.Project).OfType<TodoProjectReference>()))
                .Where(project => projects.ContainsKey(project.Key))
                .DistinctBy(project => project.Key).ToArray();
            var sessionUpdates = updated.SelectMany(item => item.Sessions).Where(session => sessions.ContainsKey(session.Key))
                .DistinctBy(session => session.Key).Select(session => sessions[session.Key].Reference)
                .Select(session => session with { Project = RefreshProject(session.Project) }).ToArray();
            if (projectUpdates.Length == 0 && sessionUpdates.Length == 0) return;

            await Task.Run(() => store.RememberReferences(projectUpdates, sessionUpdates));
            if (!disposed) items = updated;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!disposed) SetNotice(exception.Message);
        }
        finally
        {
            database.Release();
            savingReferences = false;
            if (!disposed && catalog is not null && !ReferenceEquals(catalog, model.TodoCatalog)) _ = SaveReferencesAsync();
        }
    }

    private void OnCatalogChanged(object? sender, EventArgs args)
    {
        var catalog = model.TodoCatalog;
        projects = catalog.Projects.ToDictionary(project => project.Key);
        sessions = catalog.Sessions.ToDictionary(session => session.Reference.Key);
        Refresh();
        _ = SaveReferencesAsync();
    }

    private void OnViewChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MonitorViewModel.TodoVisible)) Refresh();
    }

    private TodoItem RefreshReferences(TodoItem item)
    {
        var currentProjects = item.Projects.Select(project => projects.GetValueOrDefault(project.Key) ?? project).ToArray();
        var currentSessions = item.Sessions.Select(RefreshSession).ToArray();
        if (item.Projects.SequenceEqual(currentProjects) && item.Sessions.SequenceEqual(currentSessions)) return item;
        return item with { Projects = currentProjects, Sessions = currentSessions };
    }

    private TodoProjectReference? RefreshProject(TodoProjectReference? project) =>
        project is not null && projects.TryGetValue(project.Key, out var fresh) ? fresh : project;

    private TodoSessionReference RefreshSession(TodoSessionReference cached)
    {
        var current = sessions.TryGetValue(cached.Key, out var live) ? live.Reference : cached;
        return current with { Project = RefreshProject(current.Project), Link = current.Link ?? cached.Link };
    }

    private void Refresh()
    {
        if (disposed) return;
        var updated = items.Select(RefreshReferences).ToArray();
        var catalog = model.TodoCatalog;
        board.SetData(updated, selectedId, catalog.Projects);
        var selected = model.TodoVisible ? updated.FirstOrDefault(item => item.Id == selectedId) : null;
        if (selected is null)
        {
            companion.SetData(null, [], []);
            return;
        }

        var linked = selected.Sessions.Select(reference => Display(reference, catalog)).ToArray();
        var linkedKeys = selected.Sessions.Select(session => session.Key).ToHashSet();
        var candidates = catalog.Sessions.Where(session => !linkedKeys.Contains(session.Reference.Key)).ToArray();
        companion.SetData(selected, linked, candidates);
    }

    private TodoSessionDisplay Display(TodoSessionReference reference, TodoCatalog catalog)
    {
        sessions.TryGetValue(reference.Key, out var live);
        var key = reference.Key;
        bool online = catalog.Online && catalog.Environments.Contains(key.EnvironmentId, StringComparer.Ordinal);
        bool canOpen = MonitorData.ThreadLinks(reference.Link, key.ThreadId, key.EnvironmentId).Desktop is not null;
        string? status = !online ? "环境离线" : live is null ? "暂不在会话列表" : live.Status;
        return new(reference, status, online ? live?.Group : null, canOpen, canOpen ? null : "暂无可用的 T3 Code 会话链接");
    }

    private void OpenSession(TodoSessionKey key)
    {
        var reference = items.FirstOrDefault(item => item.Id == selectedId)?.Sessions.FirstOrDefault(session => session.Key == key);
        if (reference is not null && !model.OpenTodoSession(RefreshSession(reference)))
            SetNotice("无法打开 T3 Code 会话，请检查会话链接或桌面协议注册。");
    }

    private void SetNotice(string? message)
    {
        board.SetNotice(message);
        companion.SetNotice(message);
    }

    internal bool HandleEscape()
    {
        if (companion.ClosePicker() || board.CancelEdit()) return true;
        if (selectedId is null) return false;
        CloseAssociations();
        return true;
    }

    private void CloseAssociations()
    {
        var lastSelection = selectedId;
        selectedId = null;
        Refresh();
        board.FocusTask(lastSelection);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model.PropertyChanged -= OnViewChanged;
        model.TodoCatalogChanged -= OnCatalogChanged;
        companion.Dispose();
    }
}

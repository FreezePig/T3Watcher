using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace T3Watcher;

// Only the host resolves these opaque keys to validated T3 routes. A list
// position would silently relink tasks whenever the next MCP poll reorders it.
internal sealed class SessionDirectory
{
    private readonly Dictionary<string, TodoSessionReference> references = new();
    public IEnumerable<KeyValuePair<string, TodoSessionReference>> Entries => references;

    public string Remember(TodoSessionReference session)
    {
        string key = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(session.Key));
        if (session.Link is null && references.TryGetValue(key, out var old))
            session = session with { Link = old.Link };
        references[key] = session;
        return key;
    }

    public bool TryResolve(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TodoSessionReference? session) =>
        references.TryGetValue(key, out session);

    public TodoSessionReference Resolve(string key) => references.TryGetValue(key, out var reference)
        ? reference : throw new TodoStoreException("会话标识已失效，请重新选择。");
}

internal sealed record CalendarTask(Guid Id, string Name, string Project, string Description, int Color,
    bool Done, string[] Links);
internal sealed record CalendarBlock(Guid Id, Guid T, DateOnly Date, int Start, int End, bool All,
    string Title, bool Done);
internal sealed record WidgetSettings(int Alpha, bool Hidden, bool Pin, bool Locked, double[]? Box, double[]? Viewport = null);
internal sealed record CalendarState(CalendarTask[] Tasks, CalendarBlock[] Blocks, int View,
    Dictionary<string, WidgetSettings> Widgets);

internal sealed partial class TodoStore
{
    // Additive tables keep the original IDs, completion times, project references
    // and task links usable by existing installations. The old sessions column
    // stays empty so older builds can still read the calendar.
    private const string CalendarSchema = """
        CREATE TABLE IF NOT EXISTS calendar_details (
            todo_id TEXT PRIMARY KEY REFERENCES todo_items(id) ON DELETE CASCADE,
            project TEXT NOT NULL, description TEXT NOT NULL,
            color INTEGER NOT NULL CHECK(color BETWEEN 0 AND 5)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS calendar_blocks (
            id TEXT PRIMARY KEY,
            todo_id TEXT NOT NULL REFERENCES todo_items(id) ON DELETE CASCADE,
            day TEXT NOT NULL, start_min INTEGER NOT NULL, end_min INTEGER NOT NULL,
            all_day INTEGER NOT NULL, title TEXT NOT NULL, done INTEGER NOT NULL,
            sessions TEXT NOT NULL DEFAULT '[]',
            CHECK(start_min >= 0 AND end_min <= 1440 AND end_min > start_min)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS calendar_parent ON calendar_blocks(todo_id);
        CREATE TABLE IF NOT EXISTS desktop_layout (
            id INTEGER PRIMARY KEY CHECK(id = 1), view INTEGER NOT NULL, widgets TEXT NOT NULL
        ) STRICT;
        CREATE TABLE IF NOT EXISTS desktop_display (
            id INTEGER PRIMARY KEY CHECK(id = 1), device TEXT NOT NULL
        ) STRICT;
        """;

    public string? PreferredDisplay { get; private set; }

    public void SaveDisplay(string device)
    {
        Write(tx => Execute(tx, "INSERT OR REPLACE INTO desktop_display VALUES(1,$device)", ("$device", device)));
        PreferredDisplay = device;
    }

    private CalendarState? baseline;
    private Dictionary<Guid, long> revisions = [];
    private Dictionary<Guid, TodoItem> deleted = [];
    private sealed record Details(string Project, string Description, int Color);

    // Run inside the same transaction as the load. An older build can still
    // write a block link, so migrate non-empty rows instead of a version flag.
    private static void MigrateBlockSessions(SqliteTransaction tx)
    {
        List<(string Id, TodoSessionReference[] Sessions)> legacy = [];
        using (var command = Command(tx, """
            SELECT todo_id, sessions FROM calendar_blocks WHERE sessions <> '[]' ORDER BY day, start_min, id
            """))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var sessions = JsonSerializer.Deserialize<TodoSessionReference[]>(reader.GetString(1));
                if (sessions is null || sessions.Any(s => s?.Key is null || s.Title is null ||
                    string.IsNullOrWhiteSpace(s.Key.EnvironmentId) || string.IsNullOrWhiteSpace(s.Key.ThreadId) ||
                    s.Project is { Key: null }))
                    throw new TodoStoreException("无法读取旧版时段关联，原数据已保留。");
                legacy.Add((reader.GetString(0), sessions));
            }
        if (legacy.Count == 0) return;

        foreach (var (id, sessions) in legacy)
            foreach (var session in sessions)
                Execute(tx, """
                    INSERT INTO todo_sessions (todo_id,environment_id,thread_id,title,project_environment_id,project_id,project_name,link)
                    VALUES ($id,$environment,$thread,$title,$projectEnvironment,$project,$projectName,$link)
                    ON CONFLICT(todo_id,environment_id,thread_id) DO UPDATE SET link=excluded.link
                    WHERE todo_sessions.link IS NULL AND excluded.link IS NOT NULL
                    """, SessionValues(session).Append(("$id", id)).ToArray());
        Execute(tx, """
            UPDATE todo_items SET revision=revision+1
            WHERE id IN (SELECT todo_id FROM calendar_blocks WHERE sessions <> '[]');
            UPDATE calendar_blocks SET sessions='[]' WHERE sessions <> '[]';
            """);
    }

    public CalendarState LoadCalendar(SessionDirectory directory)
    {
        var (state, versions, display) = Write(tx =>
        {
            Execute(tx, CalendarSchema);
            MigrateBlockSessions(tx);
            var items = ReadItems(tx);
            var details = new Dictionary<Guid, Details>();
            using (var command = Command(tx, "SELECT todo_id, project, description, color FROM calendar_details"))
            using (var r = command.ExecuteReader())
                while (r.Read()) details.Add(r.GetGuid(0), new(r.GetString(1), r.GetString(2), r.GetInt32(3)));

            var tasks = items.Select(item =>
            {
                var extra = details.GetValueOrDefault(item.Id);
                return new CalendarTask(item.Id, item.Title,
                    extra?.Project ?? item.Projects.FirstOrDefault()?.Name ??
                    item.Sessions.FirstOrDefault()?.Project?.Name ?? "个人", extra?.Description ?? "", extra?.Color ?? 0,
                    item.CompletedAt != null, item.Sessions.Select(directory.Remember).ToArray());
            }).ToArray();

            List<CalendarBlock> blocks = [];
            using (var command = Command(tx, """
                SELECT id, todo_id, day, start_min, end_min, all_day, title, done FROM calendar_blocks
                ORDER BY day, start_min, id
                """))
            using (var r = command.ExecuteReader())
                while (r.Read())
                    blocks.Add(new(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<DateOnly>(2), r.GetInt32(3),
                        r.GetInt32(4), r.GetBoolean(5), r.GetString(6), r.GetBoolean(7)));

            int view = 3;
            var widgets = new[] { "todo", "cal", "mon" }.ToDictionary(k => k, _ => new WidgetSettings(75, false, false, false, null));
            using (var command = Command(tx, "SELECT view, widgets FROM desktop_layout WHERE id=1"))
            using (var r = command.ExecuteReader())
                if (r.Read())
                {
                    view = r.GetInt32(0);
                    widgets = JsonSerializer.Deserialize<Dictionary<string, WidgetSettings>>(r.GetString(1))
                        ?? throw new TodoStoreException("无法读取桌面布局。");
                }
            var loaded = new CalendarState(tasks, blocks.ToArray(), view, widgets);
            Validate(loaded);
            using var screen = Command(tx, "SELECT device FROM desktop_display WHERE id=1");
            return (loaded, items.ToDictionary(t => t.Id, t => t.Revision), screen.ExecuteScalar() as string);
        });
        baseline = state;
        revisions = versions;
        PreferredDisplay = display;
        return state;
    }

    private static void Validate(CalendarState state)
    {
        if (state.View is not (3 or 7 or 30) || state.Widgets is null || state.Widgets.Count != 3 ||
            new[] { "todo", "cal", "mon" }.Any(k => !state.Widgets.TryGetValue(k, out var w) ||
                w is null || w.Alpha is < 0 or > 100 || w.Box is not (null or { Length: 4 }) ||
                w.Viewport is not (null or [> 0, > 0])) ||
            state.Tasks is null || state.Blocks is null)
            throw new TodoStoreException("日历布局无效。");
        HashSet<Guid> ids = [];
        foreach (var task in state.Tasks)
        {
            if (task is null || task.Id == Guid.Empty || !ids.Add(task.Id) || task.Project is null ||
                task.Description is null || task.Color is < 0 or > 5 || task.Links is null ||
                task.Links.Distinct().Count() != task.Links.Length)
                throw new TodoStoreException("待办格式无效。");
            ValidateTitle(task.Name ?? "");
        }
        HashSet<Guid> slots = [];
        foreach (var b in state.Blocks)
            if (b is null || !ids.Contains(b.T) || b.Id == Guid.Empty || !slots.Add(b.Id) || b.Title is null ||
                b.Start < 0 || b.End > 1440 || b.End - b.Start < 15)
                throw new TodoStoreException("时间块无效，请检查日期、起止时间和所属待办。");
    }

    private static bool Same(CalendarTask a, CalendarTask b) =>
        a with { Links = b.Links } == b && a.Links.SequenceEqual(b.Links);

    public void SaveCalendar(CalendarState next, SessionDirectory directory)
    {
        var old = baseline ?? throw new TodoStoreException("待办尚未读取。");
        Validate(next);
        var tasks = next.Tasks.ToDictionary(t => t.Id);
        var oldTasks = old.Tasks.ToDictionary(t => t.Id);
        var oldBlocks = old.Blocks.ToDictionary(b => b.Id);
        var removed = oldTasks.Keys.Except(tasks.Keys).ToArray();
        var changed = next.Tasks.Where(t => !oldTasks.TryGetValue(t.Id, out var item) || !Same(t, item)).ToArray();
        var slots = next.Blocks.Where(b => !oldBlocks.TryGetValue(b.Id, out var slot) || b != slot).ToArray();
        var removedSlots = oldBlocks.Keys.Except(next.Blocks.Select(b => b.Id)).ToArray();
        var versions = new Dictionary<Guid, long>(revisions);
        var undo = new Dictionary<Guid, TodoItem>();

        Write(tx =>
        {
            Execute(tx, "INSERT OR REPLACE INTO desktop_layout VALUES(1,$view,$widgets)",
                ("$view", next.View), ("$widgets", JsonSerializer.Serialize(next.Widgets)));
            if (removed.Length + changed.Length + slots.Length + removedSlots.Length == 0) return true;

            // Check under the same write lock as the edits. Never delete an
            // unobserved task or overwrite edits made by an older instance.
            using (var command = Command(tx, "SELECT id, revision FROM todo_items"))
            using (var r = command.ExecuteReader())
            {
                int count = 0;
                while (r.Read())
                {
                    if (versions.GetValueOrDefault(r.GetGuid(0)) != r.GetInt64(1)) throw new TodoConflictException();
                    count++;
                }
                if (count != versions.Count) throw new TodoConflictException();
            }
            foreach (var id in removed)
            {
                undo[id] = ReadItem(tx, id);
                Execute(tx, "DELETE FROM todo_items WHERE id=$id", ("$id", IdText(id)));
                versions.Remove(id);
            }
            foreach (var item in changed.Reverse())
            {
                string id = IdText(item.Id);
                var restored = deleted.GetValueOrDefault(item.Id);
                long now = DateTimeOffset.UtcNow.UtcTicks;
                Execute(tx, """
                    INSERT INTO todo_items (id,title,created_at,completed_at,revision)
                    VALUES ($id,$title,$created,$done,1)
                    ON CONFLICT(id) DO UPDATE SET title=excluded.title,
                        completed_at=CASE WHEN excluded.completed_at IS NULL THEN NULL
                            ELSE coalesce(todo_items.completed_at,excluded.completed_at) END
                    """, ("$id", id), ("$title", item.Name.Trim()), ("$created", restored?.CreatedAt.UtcTicks ?? now),
                    ("$done", item.Done ? restored?.CompletedAt?.UtcTicks ?? now : null));
                if (restored != null)
                    foreach (var project in restored.Projects)
                        Execute(tx, "INSERT OR IGNORE INTO todo_projects VALUES($id,$env,$project,$name)",
                            ("$id", id), ("$env", project.Key.EnvironmentId), ("$project", project.Key.ProjectId), ("$name", project.Name));
                Execute(tx, "INSERT OR REPLACE INTO calendar_details VALUES($id,$project,$description,$color)",
                    ("$id", id), ("$project", item.Project), ("$description", item.Description), ("$color", item.Color));
                Execute(tx, "DELETE FROM todo_sessions WHERE todo_id=$id", ("$id", id));
                foreach (string key in item.Links)
                    Execute(tx, """
                        INSERT INTO todo_sessions (todo_id,environment_id,thread_id,title,project_environment_id,project_id,project_name,link)
                        VALUES ($id,$environment,$thread,$title,$projectEnvironment,$project,$projectName,$link)
                        """, SessionValues(directory.Resolve(key)).Append(("$id", id)).ToArray());
            }
            foreach (var id in removedSlots)
                Execute(tx, "DELETE FROM calendar_blocks WHERE id=$id", ("$id", IdText(id)));
            foreach (var b in slots)
                Execute(tx, """
                    INSERT OR REPLACE INTO calendar_blocks
                    (id,todo_id,day,start_min,end_min,all_day,title,done,sessions)
                    VALUES ($id,$parent,$day,$start,$end,$all,$title,$done,'[]')
                    """, ("$id", IdText(b.Id)), ("$parent", IdText(b.T)), ("$day", b.Date),
                    ("$start", b.Start), ("$end", b.End), ("$all", b.All), ("$title", b.Title),
                    ("$done", b.Done));
            var affected = changed.Select(t => t.Id).Concat(slots.Select(b => b.T))
                .Concat(removedSlots.Select(id => oldBlocks[id].T)).Distinct().Where(tasks.ContainsKey);
            foreach (var id in affected)
            {
                if (versions.TryGetValue(id, out long version))
                {
                    Execute(tx, "UPDATE todo_items SET revision=revision+1 WHERE id=$id", ("$id", IdText(id)));
                    versions[id] = version + 1;
                }
                else versions[id] = 1;
            }
            return true;
        });
        if (removed.Length + changed.Length + slots.Length + removedSlots.Length > 0) deleted = undo;
        revisions = versions;
        baseline = next;
    }
}

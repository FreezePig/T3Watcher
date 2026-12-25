using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace T3Watcher;

internal class TodoStoreException(string message, Exception? inner = null) : IOException(message, inner);

internal sealed class TodoConflictException() : TodoStoreException("此待办已被另一实例更改。请重新读取待办后重试。");

internal sealed partial class TodoStore
{
    private const int SchemaVersion = 1;
    private const int ApplicationId = 0x54335444;
    private const int MaxTitleLength = 120;
    private readonly string path;
    private readonly string connectionString;

    public TodoStore(string? path = null)
    {
        this.path = Path.GetFullPath(path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "T3Watcher", "todos.sqlite3"));
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = this.path,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 3,
        }.ToString();
    }

    public static string ValidateTitle(string title)
    {
        string value = title.Trim();
        if (new StringInfo(value).LengthInTextElements is < 1 or > MaxTitleLength)
            throw new ArgumentException("待办标题须包含 1–120 个可见字符。", nameof(title));
        return value;
    }

    public IReadOnlyList<TodoItem> Load() => WithConnection(connection =>
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        var items = ReadItems(transaction);
        transaction.Commit();
        return items;
    });

    public TodoItem Create(string title)
    {
        title = ValidateTitle(title);
        return Write(transaction =>
        {
            var id = Guid.NewGuid();
            Execute(transaction, """
                INSERT INTO todo_items (id, title, created_at, revision)
                VALUES ($id, $title, $created, 1)
                """, ("$id", IdText(id)), ("$title", title), ("$created", DateTimeOffset.UtcNow.UtcTicks));
            return ReadItem(transaction, id);
        });
    }

    public TodoItem Rename(Guid id, long revision, string title)
    {
        title = ValidateTitle(title);
        return Write(transaction =>
        {
            var item = ReadExpectedItem(transaction, id, revision);
            if (item.Title == title) return item;
            Execute(transaction, "UPDATE todo_items SET title = $title WHERE id = $id",
                ("$title", title), ("$id", IdText(id)));
            return RevisedItem(transaction, item);
        });
    }

    public TodoItem SetCompleted(Guid id, long revision, bool completed) => Write(transaction =>
    {
        var item = ReadExpectedItem(transaction, id, revision);
        if (item.CompletedAt.HasValue == completed) return item;
        Execute(transaction, "UPDATE todo_items SET completed_at = $completed WHERE id = $id",
            ("$completed", completed ? DateTimeOffset.UtcNow.UtcTicks : null), ("$id", IdText(id)));
        return RevisedItem(transaction, item);
    });

    public void Delete(Guid id, long revision) => Write(transaction =>
    {
        var removed = Execute(transaction, "DELETE FROM todo_items WHERE id = $id AND revision = $revision",
            ("$id", IdText(id)), ("$revision", revision));
        if (removed != 1) throw new TodoConflictException();
        return true;
    });

    public TodoItem Link(Guid id, long revision, TodoSessionReference session) => Write(transaction =>
    {
        var item = ReadExpectedItem(transaction, id, revision);
        if (item.Sessions.Any(existing => existing.Key == session.Key)) return item;
        Execute(transaction, """
            INSERT INTO todo_sessions (todo_id, environment_id, thread_id, title,
                project_environment_id, project_id, project_name, link)
            VALUES ($id, $environment, $thread, $title, $projectEnvironment, $project, $projectName, $link)
            """, SessionValues(session).Append(("$id", IdText(id))).ToArray());
        return RevisedItem(transaction, item);
    });

    public TodoItem Unlink(Guid id, long revision, TodoSessionKey key) => Write(transaction =>
    {
        var item = ReadExpectedItem(transaction, id, revision);
        var removed = Execute(transaction, """
            DELETE FROM todo_sessions
            WHERE todo_id = $id AND environment_id = $environment AND thread_id = $thread
            """, ("$id", IdText(id)), ("$environment", key.EnvironmentId), ("$thread", key.ThreadId));
        return removed == 0 ? item : RevisedItem(transaction, item);
    });

    public void RememberReferences(IReadOnlyList<TodoProjectReference> projects, IReadOnlyList<TodoSessionReference> sessions)
    {
        if (projects.Count == 0 && sessions.Count == 0) return;
        Write(transaction =>
        {
            var knownProjects = ReferenceKeys(transaction, """
                SELECT environment_id, project_id FROM todo_projects
                UNION SELECT project_environment_id, project_id FROM todo_sessions WHERE project_id IS NOT NULL
                """, (environment, project) => new TodoProjectKey(environment, project));
            var knownSessions = ReferenceKeys(transaction, "SELECT DISTINCT environment_id, thread_id FROM todo_sessions",
                (environment, thread) => new TodoSessionKey(environment, thread));
            foreach (var project in projects.Where(project => knownProjects.Contains(project.Key)))
            {
                var values = new (string, object?)[]
                {
                    ("$environment", project.Key.EnvironmentId), ("$project", project.Key.ProjectId), ("$name", project.Name),
                };
                Execute(transaction, """
                    UPDATE todo_projects SET name = $name
                    WHERE environment_id = $environment AND project_id = $project AND name IS NOT $name
                    """, values);
                Execute(transaction, """
                    UPDATE todo_sessions SET project_name = $name
                    WHERE project_environment_id = $environment AND project_id = $project AND project_name IS NOT $name
                    """, values);
            }
            foreach (var session in sessions.Where(session => knownSessions.Contains(session.Key)))
            {
                Execute(transaction, """
                    UPDATE todo_sessions
                    SET title = $title, project_environment_id = $projectEnvironment,
                        project_id = $project, project_name = $projectName, link = coalesce($link, link)
                    WHERE environment_id = $environment AND thread_id = $thread
                      AND (title IS NOT $title OR project_environment_id IS NOT $projectEnvironment
                           OR project_id IS NOT $project OR project_name IS NOT $projectName
                           OR ($link IS NOT NULL AND link IS NOT $link))
                    """, SessionValues(session));
            }
            return true;
        });
    }

    private T Write<T>(Func<SqliteTransaction, T> operation) => WithConnection(connection =>
    {
        using var transaction = connection.BeginTransaction();
        var result = operation(transaction);
        transaction.Commit();
        return result;
    });

    private T WithConnection<T>(Func<SqliteConnection, T> operation)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            EnsureSchema(connection);
            return operation(connection);
        }
        catch (Exception error) when (error is not TodoStoreException
            && error is (SqliteException or UnauthorizedAccessException or IOException or FormatException or ArgumentOutOfRangeException))
        {
            throw new TodoStoreException("无法读取或保存待办数据库。请检查文件权限或稍后重试。", error);
        }
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        using var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version";
        var version = (long)versionCommand.ExecuteScalar()!;
        if (version == 0)
        {
            // Check again under the write lock in case another instance just created the schema.
            using var transaction = connection.BeginTransaction();
            versionCommand.Transaction = transaction;
            version = (long)versionCommand.ExecuteScalar()!;
            if (version == 0)
            {
                using var entries = Command(transaction, "SELECT count(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%'");
                if ((long)entries.ExecuteScalar()! != 0)
                    throw new TodoStoreException("无法识别现有待办数据库，已保留原文件。");

                Execute(transaction, """
                    CREATE TABLE todo_items (
                        id TEXT PRIMARY KEY,
                        title TEXT NOT NULL,
                        created_at INTEGER NOT NULL,
                        completed_at INTEGER,
                        revision INTEGER NOT NULL CHECK (revision > 0)
                    ) STRICT;
                    CREATE TABLE todo_projects (
                        todo_id TEXT NOT NULL REFERENCES todo_items(id) ON DELETE CASCADE,
                        environment_id TEXT NOT NULL CHECK (length(environment_id) > 0),
                        project_id TEXT NOT NULL CHECK (length(project_id) > 0),
                        name TEXT NOT NULL,
                        PRIMARY KEY (todo_id, environment_id, project_id)
                    ) STRICT, WITHOUT ROWID;
                    CREATE TABLE todo_sessions (
                        todo_id TEXT NOT NULL REFERENCES todo_items(id) ON DELETE CASCADE,
                        environment_id TEXT NOT NULL CHECK (length(environment_id) > 0),
                        thread_id TEXT NOT NULL CHECK (length(thread_id) > 0),
                        title TEXT NOT NULL,
                        project_environment_id TEXT,
                        project_id TEXT,
                        project_name TEXT,
                        link TEXT,
                        CHECK ((project_environment_id IS NULL AND project_id IS NULL AND project_name IS NULL)
                            OR (project_environment_id IS NOT NULL AND project_id IS NOT NULL AND project_name IS NOT NULL)),
                        PRIMARY KEY (todo_id, environment_id, thread_id)
                    ) STRICT, WITHOUT ROWID;
                    """);
                Execute(transaction, $"PRAGMA application_id = {ApplicationId}; PRAGMA user_version = {SchemaVersion}");
                version = SchemaVersion;
            }
            transaction.Commit();
        }

        using var identifier = connection.CreateCommand();
        identifier.CommandText = "PRAGMA application_id";
        if ((long)identifier.ExecuteScalar()! != ApplicationId)
            throw new TodoStoreException("无法识别现有待办数据库，已保留原文件。");
        if (version != SchemaVersion)
            throw new TodoStoreException("待办数据库版本与当前 T3Watcher 不兼容，已保留原文件。");
    }

    private static TodoItem RevisedItem(SqliteTransaction transaction, TodoItem item)
    {
        Execute(transaction, "UPDATE todo_items SET revision = revision + 1 WHERE id = $id", ("$id", IdText(item.Id)));
        return ReadItem(transaction, item.Id);
    }

    private static TodoItem ReadExpectedItem(SqliteTransaction transaction, Guid id, long revision)
    {
        var current = ReadItem(transaction, id);
        if (current.Revision != revision) throw new TodoConflictException();
        return current;
    }

    private static TodoItem ReadItem(SqliteTransaction transaction, Guid id) =>
        ReadItems(transaction, id).SingleOrDefault() ?? throw new TodoConflictException();

    private static IReadOnlyList<TodoItem> ReadItems(SqliteTransaction transaction, Guid? id = null)
    {
        var items = new List<TodoItem>();
        var projects = new Dictionary<Guid, List<TodoProjectReference>>();
        var sessions = new Dictionary<Guid, List<TodoSessionReference>>();
        var parameters = new (string, object?)[] { ("$id", id is { } key ? IdText(key) : null) };
        using (var command = Command(transaction, """
            SELECT id, title, created_at, completed_at, revision FROM todo_items
            WHERE $id IS NULL OR id = $id
            ORDER BY created_at DESC, id
            """, parameters))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var itemId = Guid.Parse(reader.GetString(0));
                List<TodoProjectReference> itemProjects = [];
                List<TodoSessionReference> itemSessions = [];
                projects.Add(itemId, itemProjects);
                sessions.Add(itemId, itemSessions);
                items.Add(new TodoItem(itemId, reader.GetString(1), new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero),
                    reader.IsDBNull(3) ? null : new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero), reader.GetInt64(4),
                    itemProjects.AsReadOnly(), itemSessions.AsReadOnly()));
            }
        }
        using (var command = Command(transaction, """
            SELECT todo_id, environment_id, project_id, name FROM todo_projects
            WHERE $id IS NULL OR todo_id = $id
            ORDER BY name COLLATE NOCASE, environment_id, project_id
            """, parameters))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                projects[Guid.Parse(reader.GetString(0))].Add(new TodoProjectReference(
                    new TodoProjectKey(reader.GetString(1), reader.GetString(2)), reader.GetString(3)));
        }
        using (var command = Command(transaction, """
            SELECT todo_id, environment_id, thread_id, title, project_environment_id, project_id, project_name, link
            FROM todo_sessions WHERE $id IS NULL OR todo_id = $id
            ORDER BY project_name COLLATE NOCASE, title COLLATE NOCASE, environment_id, thread_id
            """, parameters))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var project = reader.IsDBNull(4) ? null : new TodoProjectReference(
                    new TodoProjectKey(reader.GetString(4), reader.GetString(5)), reader.GetString(6));
                sessions[Guid.Parse(reader.GetString(0))].Add(new TodoSessionReference(
                    new TodoSessionKey(reader.GetString(1), reader.GetString(2)), reader.GetString(3), project,
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
        }
        return items.AsReadOnly();
    }

    private static HashSet<T> ReferenceKeys<T>(SqliteTransaction transaction, string sql, Func<string, string, T> key)
    {
        using var command = Command(transaction, sql);
        using var reader = command.ExecuteReader();
        HashSet<T> keys = [];
        while (reader.Read()) keys.Add(key(reader.GetString(0), reader.GetString(1)));
        return keys;
    }

    private static (string, object?)[] SessionValues(TodoSessionReference session) =>
    [
        ("$environment", session.Key.EnvironmentId), ("$thread", session.Key.ThreadId), ("$title", session.Title),
        ("$projectEnvironment", session.Project?.Key.EnvironmentId), ("$project", session.Project?.Key.ProjectId),
        ("$projectName", session.Project?.Name), ("$link", session.Link),
    ];

    private static string IdText(Guid id) => id.ToString("D");

    private static int Execute(SqliteTransaction transaction, string sql, params (string, object?)[] parameters)
    {
        using var command = Command(transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}

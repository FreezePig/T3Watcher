namespace T3Watcher;

internal sealed record TodoProjectKey(string EnvironmentId, string ProjectId);

internal sealed record TodoSessionKey(string EnvironmentId, string ThreadId);

internal sealed record TodoProjectReference(TodoProjectKey Key, string Name);

internal sealed record TodoSessionReference(
    TodoSessionKey Key,
    string Title,
    TodoProjectReference? Project,
    string? Link);

internal sealed record TodoItem(
    Guid Id,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    long Revision,
    IReadOnlyList<TodoProjectReference> Projects,
    IReadOnlyList<TodoSessionReference> Sessions);

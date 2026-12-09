using System.IO;
using System.Text.Json;
using System.Windows.Input;

namespace T3Watcher;

internal static class TagPalette
{
    public static string Hex(string? key, bool dark) => key switch
    {
        "blue" => dark ? "#8DD0FF" : "#2263A0",
        "purple" => dark ? "#C6ACFF" : "#7048A7",
        "green" => dark ? "#8AD9A2" : "#267348",
        "orange" => dark ? "#FFC17D" : "#9D521C",
        "pink" => dark ? "#FFACCF" : "#A33D70",
        "teal" => dark ? "#75D9D0" : "#1E746C",
        "gray" => dark ? "#B6BFCF" : "#52616E",
        string color when TagStore.IsCustomColor(color) => color,
        _ => dark ? "#8697AC" : "#65778A",
    };
}

internal sealed partial class MonitorViewModel
{
    private readonly TagStore tagStore = new();
    private readonly SemaphoreSlim tagIo = new(1, 1);
    private readonly HashSet<Guid> selectedTags = [];
    private TagSnapshot tags = TagSnapshot.Empty;
    private Dictionary<Guid, int> tagCounts = [];

    public event EventHandler? TagsChanged;
    public TagSnapshot Tags => tags;
    public IReadOnlySet<Guid> SelectedTags => selectedTags;
    public string? TagLoadError { get; private set; }
    public int TagFilterCount => selectedTags.Count;
    public bool HasTagFilter => TagFilterCount != 0;
    public bool TagResultsEmpty => !TodoVisible && HasTagFilter &&
        RunningCount + ProcessingCount + (SessionDetailsOpen ? 0 : CompletedCount) == 0;
    public ICommand ClearTagFilterCommand { get; }

    public int CountTagMatches(Guid id) => tagCounts.GetValueOrDefault(id);
    public SessionTagKey? GetSessionTagKey(ThreadRow row) => row.TagKey;
    public bool MatchesTags(SessionTagKey key) => MatchesTagFilter(key);

    public void SetTagFilter(IEnumerable<Guid> ids)
    {
        var available = tags.Definitions.Select(tag => tag.Id);
        var requested = ids.ToHashSet();
        requested.IntersectWith(available);
        if (selectedTags.SetEquals(requested)) return;
        selectedTags.Clear();
        selectedTags.UnionWith(requested);
        NotifyTagFilter();
        UpdateLists(tagViewChanged: true);
    }

    public void ClearTagFilter() => SetTagFilter([]);

    public async Task RefreshTagsAsync()
    {
        await tagIo.WaitAsync();
        try
        {
            if (disposed) return;
            var latest = await Task.Run(tagStore.Load);
            if (!disposed) PublishTags(latest);
        }
        catch (Exception ex) when (IsTagFileError(ex))
        {
            if (!disposed)
            {
                TagLoadError = "无法读取标签文件，请检查文件和访问权限";
                TagsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        finally { tagIo.Release(); }
    }

    public Task<string?> CreateTagAsync(string name, string? color) =>
        SaveTagAsync(() => tagStore.Create(name, color));

    public Task<string?> RenameTagAsync(Guid id, string name, Guid? mergeTarget = null) =>
        SaveTagAsync(() => tagStore.Rename(id, name, mergeTarget), id, mergeTarget);

    public Task<string?> RecolorTagAsync(Guid id, string? color) =>
        SaveTagAsync(() => tagStore.Recolor(id, color));

    public Task<string?> DeleteTagAsync(Guid id, int affected) =>
        SaveTagAsync(() => tagStore.Delete(id, affected));

    public Task<string?> SetSessionTagSlotAsync(SessionTagKey key, int slotIndex, Guid? expected, Guid? replacement) =>
        SaveTagAsync(() => tagStore.SetSlot(key, slotIndex, expected, replacement));

    private async Task<string?> SaveTagAsync(Func<TagSnapshot> write, Guid? source = null, Guid? target = null)
    {
        await tagIo.WaitAsync();
        try
        {
            if (disposed) return "窗口已关闭";
            var latest = await Task.Run(write);
            if (!disposed) PublishTags(latest, source, target);
            return null;
        }
        catch (TagStoreException ex) { return ex.Message; }
        catch (Exception ex) when (IsTagFileError(ex)) { return "无法保存标签，请检查文件和访问权限"; }
        finally { tagIo.Release(); }
    }

    private static bool IsTagFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or TimeoutException or System.Security.SecurityException or TagStoreException;

    private void PublishTags(TagSnapshot latest, Guid? source = null, Guid? target = null)
    {
        var defined = latest.Definitions.Select(tag => tag.Id).ToHashSet();
        if (source is { } from && target is { } to && !defined.Contains(from) && defined.Contains(to) && selectedTags.Remove(from))
            selectedTags.Add(to);

        selectedTags.IntersectWith(defined);
        tags = latest;
        TagLoadError = null;
        NotifyTagFilter();
        UpdateLists(tagViewChanged: true);
    }

    private void NotifyTagFilter()
    {
        Notify(nameof(TagFilterCount));
        Notify(nameof(HasTagFilter));
    }

    private bool MatchesTagFilter(SessionTagKey? key) =>
        selectedTags.Count == 0 || key is { } stable && selectedTags.Overlaps(tags.TagsFor(stable));

    private ThreadRow IdentifyTagRow(ThreadRow row)
    {
        if (row.TagKey.HasValue) return row;
        string? environment = hostEnvironmentId;
        if (row.DesktopUri is { } link)
        {
            // MonitorData has already validated the route and matched its suffix to row.Id.
            string path = link.AbsolutePath;
            int separator = path.IndexOf('/', 1);
            if (separator > 1) environment = path[1..separator];
        }
        return string.IsNullOrWhiteSpace(environment) || string.IsNullOrWhiteSpace(row.Id)
            ? row : row with { TagKey = new SessionTagKey(environment, row.Id) };
    }

    private ThreadRow DecorateTags(ThreadRow row)
    {
        if (row.TagKey is not { } key || tags.TagsFor(key).Count == 0) return row;
        TagDefinition? At(int slot) => tags.TagAt(key, slot) is Guid id
            ? tags.Definitions.FirstOrDefault(tag => tag.Id == id) : null;
        string? Color(TagDefinition? tag) => tag is null ? null : TagPalette.Hex(tag.Color, IsDarkTheme);

        var first = At(0);
        var second = At(1);
        var third = At(2);
        return row with
        {
            TagNames = string.Join("、", new[] { first?.Name, second?.Name, third?.Name }.OfType<string>()),
            TagName1 = first?.Name,
            TagName2 = second?.Name,
            TagName3 = third?.Name,
            TagColor1 = Color(first),
            TagColor2 = Color(second),
            TagColor3 = Color(third),
        };
    }

    private bool UpdateTagCounts(IEnumerable<ThreadRow> matching)
    {
        if (tags.Definitions.Count == 0 && tagCounts.Count == 0) return false;
        Dictionary<Guid, int> counts = [];
        foreach (var row in matching)
        {
            if (row.TagKey is not { } key) continue;
            foreach (Guid id in tags.TagsFor(key)) counts[id] = counts.GetValueOrDefault(id) + 1;
        }
        if (tagCounts.Count == counts.Count && counts.All(pair => tagCounts.GetValueOrDefault(pair.Key) == pair.Value))
            return false;
        tagCounts = counts;
        return true;
    }
}

using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace T3Watcher;

internal readonly record struct SessionTagKey(string EnvironmentId, string ThreadId)
{
    internal bool IsValid => !string.IsNullOrWhiteSpace(EnvironmentId) && !string.IsNullOrWhiteSpace(ThreadId);
}

internal sealed record TagDefinition(Guid Id, string Name, string? Color);

internal sealed class TagSnapshot
{
    public static TagSnapshot Empty { get; } = new([], new Dictionary<SessionTagKey, IReadOnlyList<Guid?>>());
    private readonly IReadOnlyDictionary<SessionTagKey, IReadOnlyList<Guid?>> slots;
    private readonly Dictionary<SessionTagKey, IReadOnlyList<Guid>> bindings = [];
    private readonly Dictionary<Guid, int> usage = [];
    private readonly Dictionary<string, TagDefinition> byName = new(StringComparer.OrdinalIgnoreCase);

    internal TagSnapshot(IEnumerable<TagDefinition> definitions, IReadOnlyDictionary<SessionTagKey, IReadOnlyList<Guid?>> slots)
    {
        Definitions = Array.AsReadOnly(definitions.ToArray());
        this.slots = slots;
        foreach (var tag in Definitions)
            byName.Add(TagStore.NameKey(tag.Name)!, tag);
        foreach (var (key, positions) in slots)
        {
            var tags = positions.OfType<Guid>().ToArray();
            bindings.Add(key, Array.AsReadOnly(tags));
            foreach (Guid tag in tags)
                usage[tag] = usage.GetValueOrDefault(tag) + 1;
        }
    }

    public IReadOnlyList<TagDefinition> Definitions { get; }
    public IReadOnlyList<Guid> TagsFor(SessionTagKey key) => bindings.TryGetValue(key, out var tags) ? tags : [];
    public Guid? TagAt(SessionTagKey key, int slotIndex) => slots.GetValueOrDefault(key)?.ElementAtOrDefault(slotIndex);
    public int Usage(Guid id) => usage.GetValueOrDefault(id);
    public TagDefinition? FindByName(string name) =>
        TagStore.NameKey(name) is { } key ? byName.GetValueOrDefault(key) : null;
}

internal sealed class TagStoreException(string message) : Exception(message);

internal sealed class TagStore
{
    public const int MaxNameLength = 12;
    public const int MaxTags = 32;
    public const int MaxSessionTags = 3;

    private const int CompactVersion = 1;
    private const int SlottedVersion = 2;
    private const int PreviousMaxSessionTags = 5;
    private static readonly HashSet<string> Colors = new(StringComparer.Ordinal)
    {
        "blue", "purple", "green", "orange", "pink", "teal", "gray"
    };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly string path;
    private readonly string lockName;

    public TagStore(string? filePath = null)
    {
        path = Path.GetFullPath(filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "T3Watcher", "tags.json"));
        string pathKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        lockName = $@"Global\T3Watcher.Tags.{pathKey}";
    }

    public static int NameLength(string name) => new StringInfo(name.Trim()).LengthInTextElements;

    internal static string? NameKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try { return name.Trim().Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return null; }
    }

    public TagSnapshot Load() => Update(static _ => false);

    public TagSnapshot Create(string name, string? color) => Update(document =>
    {
        name = ValidateName(name);
        color = NormalizeColor(color);
        if (FindByName(document, name) is not null)
            throw new TagStoreException("已存在同名标签。");
        if (document.Tags.Count >= MaxTags)
            throw new TagStoreException($"最多可定义 {MaxTags} 个标签，请先删除或合并一个标签。");
        document.Tags.Add(new(Guid.NewGuid(), name, color));
        return true;
    });

    public TagSnapshot Rename(Guid id, string name, Guid? confirmedMergeTarget = null) => Update(document =>
    {
        var current = GetTag(document, id);
        name = ValidateName(name);
        var collision = FindByName(document, name);
        if (collision?.Id == id) collision = null;
        if (confirmedMergeTarget is Guid target && collision?.Id != target)
            throw new TagStoreException("合并目标已变化，请重新选择。");
        if (collision is null)
        {
            if (name == current.Name) return false;
            document.Tags[document.Tags.IndexOf(current)] = current with { Name = name };
            return true;
        }
        if (confirmedMergeTarget is null)
            throw new TagStoreException("已存在同名标签，请确认是否合并。");

        foreach (var binding in document.Bindings)
        {
            int index = binding.Tags.IndexOf(id);
            if (index < 0) continue;
            if (binding.Tags.Contains(collision.Id)) ClearSlot(binding, index);
            else binding.Tags[index] = collision.Id;
        }
        document.Tags.Remove(current);
        return true;
    });

    public TagSnapshot Recolor(Guid id, string? color) => Update(document =>
    {
        var current = GetTag(document, id);
        color = NormalizeColor(color);
        if (current.Color == color) return false;
        document.Tags[document.Tags.IndexOf(current)] = current with { Color = color };
        return true;
    });

    public TagSnapshot Delete(Guid id, int confirmedUsage) => Update(document =>
    {
        var current = GetTag(document, id);
        if (document.Bindings.Count(binding => binding.Tags.Contains(id)) != confirmedUsage)
            throw new TagStoreException("关联会话数量已变化，请重新确认删除。");
        foreach (var binding in document.Bindings)
        {
            int index = binding.Tags.IndexOf(id);
            if (index >= 0) ClearSlot(binding, index);
        }
        document.Bindings.RemoveAll(binding => binding.Tags.Count == 0);
        document.Tags.Remove(current);
        return true;
    });

    public TagSnapshot SetSlot(SessionTagKey key, int slotIndex, Guid? expected, Guid? replacement) => Update(document =>
    {
        if (!key.IsValid) throw new TagStoreException("会话标识尚未确认。");
        if (slotIndex is < 0 or >= MaxSessionTags) throw new TagStoreException("标签位置无效。");

        var binding = document.Bindings.Find(item => item.Session == key);
        Guid? current = binding?.Tags.ElementAtOrDefault(slotIndex);
        if (current != expected) throw new TagStoreException("这个标签位已更新，请重新选择。");
        if (current == replacement) return false;

        if (replacement is Guid id)
        {
            _ = GetTag(document, id);
            if (binding?.Tags.Contains(id) == true)
                throw new TagStoreException("该会话已在另一个位置使用这个标签。");
            if (binding is null)
            {
                binding = new(key, []);
                document.Bindings.Add(binding);
            }
            while (binding.Tags.Count <= slotIndex) binding.Tags.Add(null);
            binding.Tags[slotIndex] = id;
        }
        else if (binding is not null)
        {
            ClearSlot(binding, slotIndex);
            if (binding.Tags.Count == 0) document.Bindings.Remove(binding);
        }
        return true;
    });

    private static void ClearSlot(TagBinding binding, int index)
    {
        binding.Tags[index] = null;
        while (binding.Tags.Count > 0 && binding.Tags[^1] is null)
            binding.Tags.RemoveAt(binding.Tags.Count - 1);
    }

    private TagSnapshot Update(Func<TagDocument, bool> apply)
    {
        using var mutex = new Mutex(false, lockName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new TagStoreException("另一实例正在保存标签，请稍后重试。");
        }
        catch (AbandonedMutexException)
        {
            // The previous writer exited. The mutex is now owned and the committed file is checked below.
        }

        try
        {
            var document = Read();
            if (document.Bindings.Any(binding => binding.Tags.Count > MaxSessionTags))
            {
                File.Copy(path, path + ".before-three-" + Guid.NewGuid().ToString("N") + ".bak");
                foreach (var binding in document.Bindings.Where(binding => binding.Tags.Count > MaxSessionTags))
                    binding.Tags.RemoveRange(MaxSessionTags, binding.Tags.Count - MaxSessionTags);
                Write(document);
            }
            if (apply(document)) Write(document);
            return MakeSnapshot(document);
        }
        finally { mutex.ReleaseMutex(); }
    }

    private TagDocument Read()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var document = JsonSerializer.Deserialize<TagDocument>(stream, JsonOptions);
            if (document is null || !IsValid(document))
                throw new JsonException("标签文件格式不正确或版本不受支持。");
            return document;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(CompactVersion, [], []);
        }
    }

    private void Write(TagDocument document)
    {
        // Keep compact data readable by older builds. Only skipped slots require v2.
        int version = document.Bindings.Any(binding => binding.Tags.Contains(null)) ? SlottedVersion : CompactVersion;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string pending = path + ".pending-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, document with { Version = version }, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(pending); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool IsValid(TagDocument document)
    {
        if (document.Version is not (CompactVersion or SlottedVersion) || document.Tags is null ||
            document.Bindings is null || document.Tags.Count > MaxTags)
            return false;

        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in document.Tags)
        {
            if (item is null || item.Id == Guid.Empty || !ids.Add(item.Id) ||
                !IsValidName(item.Name) || !names.Add(NameKey(item.Name)!) ||
                item.Color is not null && !Colors.Contains(item.Color) && !IsCustomColor(item.Color))
                return false;
        }

        var sessions = new HashSet<SessionTagKey>();
        int maxSlots = document.Version == CompactVersion ? PreviousMaxSessionTags : MaxSessionTags;
        foreach (var binding in document.Bindings)
        {
            if (binding is null || !binding.Session.IsValid || !sessions.Add(binding.Session) ||
                binding.Tags is not { Count: > 0 } || binding.Tags.Count > maxSlots || binding.Tags[^1] is null ||
                document.Version == CompactVersion && binding.Tags.Contains(null))
                return false;
            var assigned = binding.Tags.OfType<Guid>().ToArray();
            if (assigned.Distinct().Count() != assigned.Length || !assigned.All(ids.Contains))
                return false;
        }
        return true;
    }

    private static TagSnapshot MakeSnapshot(TagDocument document) =>
        new(document.Tags, document.Bindings.ToDictionary(binding => binding.Session,
            binding => (IReadOnlyList<Guid?>)Array.AsReadOnly(binding.Tags.ToArray())));

    private static TagDefinition GetTag(TagDocument document, Guid id) =>
        document.Tags.Find(tag => tag.Id == id) ?? throw new TagStoreException("标签已被删除，请刷新后重试。");

    private static TagDefinition? FindByName(TagDocument document, string name)
    {
        string? key = NameKey(name);
        return document.Tags.Find(tag => StringComparer.OrdinalIgnoreCase.Equals(NameKey(tag.Name), key));
    }

    private static bool IsValidName(string? name) =>
        name is not null && NameKey(name) is not null && !name.Any(char.IsControl) && NameLength(name) <= MaxNameLength;

    private static string ValidateName(string name)
    {
        if (NameKey(name) is null)
            throw new TagStoreException("请输入有效的标签名称。");
        name = name.Trim();
        if (name.Any(char.IsControl))
            throw new TagStoreException("请输入有效的标签名称。");
        if (NameLength(name) > MaxNameLength)
            throw new TagStoreException($"标签名称最多可包含 {MaxNameLength} 个字符。");
        return name;
    }

    internal static bool IsCustomColor(string? color) => color is { Length: 7 } && color[0] == '#' &&
        color.AsSpan(1).IndexOfAnyExcept("0123456789ABCDEFabcdef") < 0;

    private static string? NormalizeColor(string? color)
    {
        if (color is null || Colors.Contains(color)) return color;
        if (IsCustomColor(color)) return color.ToUpperInvariant();
        throw new TagStoreException("请选择预设颜色或输入 #RRGGBB 格式的颜色。");
    }

    private sealed record TagDocument(int Version, List<TagDefinition> Tags, List<TagBinding> Bindings);
    private sealed record TagBinding(SessionTagKey Session, List<Guid?> Tags);
}

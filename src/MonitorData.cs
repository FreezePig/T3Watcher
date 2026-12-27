using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace T3Watcher;

internal readonly record struct SessionAgent(string Name, string Key)
{
    public static SessionAgent Unknown { get; } = new("未知 Agent", "unknown");
}

internal sealed record ThreadRow(
    string Id,
    string Status,
    string? RunKey,
    string Project,
    string Title,
    string Agent,
    DateTimeOffset UpdatedAt,
    string IconText,
    ImageSource? IconImage,
    Brush IconForeground,
    Brush IconBackground,
    Uri? DesktopUri,
    Uri? Link)
{
    public string UpdatedLabel => UpdatedAt == DateTimeOffset.MinValue
        ? "—"
        : UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);

    public bool CanOpen => DesktopUri is not null;
    internal TodoSessionKey? SessionKey { get; init; }
    public bool IsActive => IsActiveStatus(Status);
    internal static bool IsActiveStatus(string? status) => status is "preparing" or "queued" or "starting" or "running" or "waiting";
    internal SessionActivity Activity { get; init; }
    public bool TimingCompleted => Activity == SessionActivity.TimingCompleted;
    public string ActivityLabel => Activity switch
    {
        SessionActivity.Compacting => "压缩中",
        SessionActivity.Timing => "计时任务",
        SessionActivity.TimingCompleted => "完成计时任务",
        _ => "",
    };
    public string ProjectId { get; init; } = "";
    internal bool CanBind { get; init; }
    public string AgentKey { get; init; } = "unknown";
    public DateTimeOffset? CreatedAt { get; init; }
    public ThreadGroup Group { get; init; }
    public bool IsUnread { get; init; }
    public bool HasReviewAction => Group is ThreadGroup.Processing or ThreadGroup.Completed;
    public string? ReviewActionGlyph => Group switch
    {
        ThreadGroup.Processing => "↓",
        ThreadGroup.Completed => "↑",
        _ => null,
    };

    public string? ReviewActionLabel => Group switch
    {
        ThreadGroup.Processing => "完成",
        ThreadGroup.Completed => "恢复",
        _ => null,
    };

    public string StatusLabel => Activity != SessionActivity.None ? ActivityLabel : Status switch
    {
        "preparing" or "queued" or "starting" => "等待运行",
        "running" => "运行中",
        "waiting" => "等待响应",
        "failed" => "运行失败",
        "interrupted" => "运行中断",
        "cancelled" => "运行取消",
        "rolled_back" => "运行已回退",
        _ => "运行结束",
    };
}

internal sealed record MonitorProject(string Id, string Name, string? EnvironmentId);
internal sealed record MonitorSnapshot(IReadOnlyList<ThreadRow> Threads, IReadOnlyList<MonitorProject> Projects);

internal sealed class MonitorData(McpConnection connection)
{
    private const int PageSize = 100;
    private static readonly TimeSpan MetadataLifetime = TimeSpan.FromSeconds(30);
    private const string HostedPrefix = "https://app.t3.codes/threads/";
    private const string DesktopPrefix = "t3code://threads/";
    private const string InternalPrefix = "t3-thread://v2/";
    private static readonly string[] Statuses =
        ["preparing", "queued", "starting", "running", "waiting", "completed", "failed", "interrupted", "cancelled", "rolled_back"];
    private static readonly Regex MarkdownLink = new(@"\A\[[^[\]\r\n]*\]\(([^()\r\n]+)\)\z", RegexOptions.CultureInvariant);
    private static readonly Regex ThreadRoute = new(@"\A[A-Za-z0-9_-]{1,128}/[A-Za-z0-9_-]+(?::[A-Za-z0-9_-]+)*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly (string Name, Brush Foreground, Brush Background)[] IconColors =
        new (string Name, string Foreground, string Background)[]
        {
            ("gray", "#BAC3D2", "#343C4C"), ("red", "#FCA5A5", "#4A3137"),
            ("orange", "#FDBA74", "#4C3530"), ("amber", "#FCD34D", "#4A3B28"),
            ("yellow", "#FDE047", "#474025"), ("lime", "#BEF264", "#3A452D"),
            ("green", "#86EFAC", "#2B4536"), ("emerald", "#6EE7B7", "#29433E"),
            ("teal", "#5EEAD4", "#294444"), ("cyan", "#67E8F9", "#29404A"),
            ("sky", "#7DD3FC", "#293D50"), ("blue", "#93C5FD", "#2C3B55"),
            ("indigo", "#A5B4FC", "#333958"), ("violet", "#C4B5FD", "#3B3555"),
            ("purple", "#D8B4FE", "#413353"), ("fuchsia", "#F0ABFC", "#46334E"),
            ("pink", "#FF69AA", "#3D3448"), ("rose", "#FDA4AF", "#4B3340"),
        }.Select(color => (color.Name, FrozenBrush(color.Foreground), FrozenBrush(color.Background))).ToArray();

    private sealed record ProjectBadge(string Name, string Text, ImageSource? Image, Brush Foreground, Brush Background);

    private sealed record Metadata(
        long RefreshedAt,
        Dictionary<string, JsonElement> Projects,
        IReadOnlyDictionary<string, SessionAgent> Agents,
        Dictionary<string, ProjectBadge> Badges,
        IReadOnlyList<MonitorProject> ProjectDirectory);

    private Metadata? cachedMetadata;
    private readonly SessionActivityMonitor activities = new(connection.CallAsync);

    public async Task<MonitorSnapshot> LoadAsync(CancellationToken ct, bool refreshMetadata = false)
    {
        var threads = await ReadPagesAsync("t3_thread_list", "threads", new Dictionary<string, object>
        {
            ["allProjects"] = true,
            ["settled"] = false,
            ["statuses"] = Statuses,
            ["includeSubagents"] = true,
        }, ct).ConfigureAwait(false);

        var metadata = await GetMetadataAsync(refreshMetadata, ct).ConfigureAwait(false);
        var activity = await activities.ReadAsync(threads, refreshMetadata, ct).ConfigureAwait(false);
        var rowsById = new Dictionary<string, ThreadRow>(StringComparer.Ordinal);

        // Scheduled activity can keep a cached detail visible after it leaves the
        // unsettled list. Only the current list can authorize a new binding.
        foreach (var (thread, listed) in threads.Select(t => (t, true))
                     .Concat(activity.ExtraThreads.Select(t => (t, false))))
        {
            ct.ThrowIfCancellationRequested();
            var id = ReadText(thread, "threadId");
            var status = ReadText(thread, "status");
            if (id is null || status is null) continue;
            var phase = activity.Labels.GetValueOrDefault(id);
            var available = IsUnsettledCandidate(thread, listed);
            if (phase == SessionActivity.None && (!Statuses.Contains(status) || !available)) continue;

            var updated = Property(thread, "updatedAt");
            var updatedAt = updated.ValueKind == JsonValueKind.String && updated.TryGetDateTimeOffset(out var timestamp)
                ? timestamp
                : DateTimeOffset.MinValue;
            if (rowsById.TryGetValue(id, out var earlier) && earlier.UpdatedAt >= updatedAt) continue;

            var projectId = ReadText(thread, "projectId") ?? "";
            if (!metadata.Badges.TryGetValue(projectId, out var badge))
            {
                metadata.Projects.TryGetValue(projectId, out var project);
                badge = ReadProjectBadge(project, projectId.Length == 0 ? "无项目" : "未知项目");
                metadata.Badges.Add(projectId, badge);
            }

            var providerId = ReadText(thread, "providerInstanceId");
            var agent = providerId is not null && metadata.Agents.TryGetValue(providerId, out var knownAgent)
                ? knownAgent : SessionAgent.Unknown;
            var (desktop, link) = ThreadLinks(ReadText(thread, "link"), id);
            // The validated route is authoritative. Older hosts may supply the
            // environment only on the thread or its parent project.
            var environment = desktop?.Segments[1].TrimEnd('/') ?? ReadText(thread, "environmentId")
                ?? metadata.ProjectDirectory.FirstOrDefault(p => p.Id == projectId)?.EnvironmentId;
            var runKey = ReadText(thread, "latestRunId");
            var created = Property(thread, "createdAt");
            rowsById[id] = new ThreadRow(id, status, runKey, badge.Name, ReadText(thread, "title") ?? "未命名会话",
                agent.Name, updatedAt, badge.Text, badge.Image, badge.Foreground, badge.Background, desktop, link)
            {
                ProjectId = projectId,
                CanBind = available && !string.IsNullOrWhiteSpace(environment),
                SessionKey = string.IsNullOrWhiteSpace(environment) ? null : new TodoSessionKey(environment, id),
                AgentKey = agent.Key,
                Activity = phase,
                CreatedAt = created.ValueKind == JsonValueKind.String && created.TryGetDateTimeOffset(out var time) ? time : null,
            };
        }

        return new MonitorSnapshot(rowsById.Values.ToArray(), metadata.ProjectDirectory);
    }

    internal static bool IsUnsettledCandidate(JsonElement thread, bool listed)
    {
        if (!listed) return false;
        // Some T3 versions omit false flags but still return a null settledAt.
        var time = Property(thread, "settledAt").ValueKind;
        return Property(thread, "settled").ValueKind switch
        {
            JsonValueKind.False => time is JsonValueKind.Null or JsonValueKind.Undefined,
            JsonValueKind.Undefined or JsonValueKind.Null => time == JsonValueKind.Null,
            _ => false,
        };
    }

    private async Task<Metadata> GetMetadataAsync(bool refresh, CancellationToken ct)
    {
        if (!refresh && cachedMetadata is { } current &&
            Stopwatch.GetElapsedTime(current.RefreshedAt) < MetadataLifetime)
            return current;

        var projects = await ReadPagesAsync("t3_project_list", "projects", [], ct).ConfigureAwait(false);
        var capabilities = await connection.CallAsync("orchestrator_capabilities", new { }, ct).ConfigureAwait(false);
        var projectIndex = IndexById(projects, "id");
        var directory = projectIndex.Select(pair => new MonitorProject(pair.Key,
            ReadText(pair.Value, "title")?.Trim() ?? "未命名项目", ReadText(pair.Value, "environmentId"))).ToArray();
        return cachedMetadata = new Metadata(Stopwatch.GetTimestamp(), projectIndex,
            IndexAgents(RequiredArray(capabilities, "providers")), new(StringComparer.Ordinal), directory);
    }

    private async Task<List<JsonElement>> ReadPagesAsync(
        string tool, string field, Dictionary<string, object> arguments, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        arguments["limit"] = PageSize;
        var cursor = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await connection.CallAsync(tool, arguments, ct).ConfigureAwait(false);
            items.AddRange(RequiredArray(page, field).EnumerateArray());
            var next = Property(page, "nextCursor");
            if (next.ValueKind == JsonValueKind.Null) return items;
            if (next.ValueKind != JsonValueKind.Number || !next.TryGetInt32(out var offset) || offset <= cursor)
                throw new IOException("T3 Code 返回了无效的分页游标。");

            cursor = offset;
            arguments["cursor"] = cursor;
        }
    }

    private static Dictionary<string, JsonElement> IndexById(IEnumerable<JsonElement> items, string field)
    {
        var index = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (ReadText(item, field) is { } id) index.TryAdd(id, item);
        }
        return index;
    }

    private static IReadOnlyDictionary<string, SessionAgent> IndexAgents(JsonElement providers)
    {
        var index = new Dictionary<string, SessionAgent>(StringComparer.Ordinal);
        foreach (var provider in providers.EnumerateArray())
        {
            if (ReadText(provider, "providerInstanceId") is not { } id) continue;
            var driver = ReadText(provider, "driverKind");
            var key = driver switch
            {
                "claudeCode" => "claude-code",
                "github-copilot" => "copilot",
                "gemini-cli" => "gemini",
                null => id,
                _ => driver,
            };
            index.TryAdd(id, new SessionAgent(ReadText(provider, "displayName") ?? DriverName(driver), key));
        }
        return index;
    }

    private static string DriverName(string? driver) => driver switch
    {
        "codex" => "Codex",
        "claude-code" or "claudeCode" => "Claude Code",
        "opencode" => "OpenCode",
        "copilot" or "github-copilot" => "GitHub Copilot",
        "gemini" or "gemini-cli" => "Gemini CLI",
        null => "未知 Agent",
        _ => driver,
    };

    internal static (Uri? Desktop, Uri? Link) ThreadLinks(string? link, string id, string? environmentId = null)
    {
        if (link is null) return (null, null);
        var markdown = MarkdownLink.Match(link);
        if (markdown.Success) link = markdown.Groups[1].Value;
        if (link.StartsWith('<') && link.EndsWith('>')) link = link[1..^1];

        var route = link.StartsWith(HostedPrefix, StringComparison.Ordinal) ? link[HostedPrefix.Length..]
            : link.StartsWith(DesktopPrefix, StringComparison.Ordinal) ? link[DesktopPrefix.Length..]
            : link.StartsWith(InternalPrefix, StringComparison.Ordinal) ? link[InternalPrefix.Length..]
            : "";

        // Subagent IDs contain colons. Accept their escaped form only, never
        // decode a path separator, query, fragment or extra encoding layer.
        route = route.Replace("%3A", ":", StringComparison.OrdinalIgnoreCase);
        if (id.Length > 512 || !ThreadRoute.IsMatch(route)) return (null, null);

        int separator = route.IndexOf('/');
        if (!route.AsSpan(separator + 1).SequenceEqual(id.AsSpan()) ||
            (environmentId is not null && !route.AsSpan(0, separator).SequenceEqual(environmentId.AsSpan())))
            return (null, null);

        string canonical = route[..(separator + 1)] + Uri.EscapeDataString(id);
        return (new Uri(DesktopPrefix + canonical), new Uri(HostedPrefix + canonical));
    }

    private static ProjectBadge ReadProjectBadge(JsonElement project, string fallbackName)
    {
        var name = ReadText(project, "title")?.Trim() ?? fallbackName;
        var icon = Property(project, "projectIcon");
        var kind = ReadText(icon, "kind");
        var color = ReadText(icon, "color") ?? (kind == "emoji" ? "gray" : null);
        var colorIndex = Array.FindIndex(IconColors, entry => entry.Name == color);
        if (colorIndex < 0)
        {
            // Match the desktop client's stable color selection for project-name monograms.
            colorIndex = 0;
            foreach (var rune in name.Normalize(NormalizationForm.FormKC).ToLower(CultureInfo.GetCultureInfo("en-US")).EnumerateRunes())
                colorIndex = (colorIndex * 31 + rune.Value) % IconColors.Length;
        }
        var (_, foreground, background) = IconColors[colorIndex];
        var configuredText = kind switch
        {
            "emoji" => ReadText(icon, "emoji"),
            "monogram" => ReadText(icon, "text"),
            _ => null,
        };
        var image = kind == "lucide" ? ReadLucideIcon(ReadText(icon, "name"), foreground) : null;
        if (configuredText is null && image is null)
            image = ReadFavicon(ReadText(project, "workspaceRoot"), ReadText(project, "faviconPath"));

        var initials = StringInfo.ParseCombiningCharacters(name);
        var monogram = initials.Length == 1 ? name : name[..initials[1]] + name[initials[^1]..];
        return new ProjectBadge(name, configuredText ?? monogram.ToUpperInvariant(), image, foreground, background);
    }

    private static ImageSource? ReadLucideIcon(string? name, Brush foreground)
    {
        if (name is null || name.Length > 80 || !name.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            return null;

        using var stream = typeof(MonitorData).Assembly.GetManifestResourceStream("T3Watcher.Icons.Lucide.zip");
        if (stream is null) return null;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = archive.GetEntry(name + ".svg");
        if (entry is null)
        {
            // The React picker and the SVG package can place hyphens before digits differently.
            var normalized = name.Replace("-", "", StringComparison.Ordinal) + ".svg";
            entry = archive.Entries.FirstOrDefault(item => item.Name.Replace("-", "", StringComparison.Ordinal) == normalized);
        }
        if (entry is null) return null;

        using var svg = entry.Open();
        var root = XElement.Load(svg);
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
        var pen = new Pen(foreground, 2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };

        foreach (var element in root.Elements())
        {
            var geometry = element.Name.LocalName switch
            {
                "path" => Geometry.Parse((string?)element.Attribute("d") ?? ""),
                "line" => new LineGeometry(ReadPoint(element, "x1", "y1"), ReadPoint(element, "x2", "y2")),
                "circle" => new EllipseGeometry(ReadPoint(element, "cx", "cy"), Number(element, "r"), Number(element, "r")),
                "ellipse" => new EllipseGeometry(ReadPoint(element, "cx", "cy"), Number(element, "rx"), Number(element, "ry")),
                "rect" => new RectangleGeometry(new Rect(ReadPoint(element, "x", "y"),
                    new Size(Number(element, "width"), Number(element, "height"))), Number(element, "rx"),
                    element.Attribute("ry") is null ? Number(element, "rx") : Number(element, "ry")),
                "polyline" => Geometry.Parse("M " + (string?)element.Attribute("points")),
                "polygon" => Geometry.Parse("M " + (string?)element.Attribute("points") + " Z"),
                _ => Geometry.Empty,
            };
            var fill = (string?)element.Attribute("fill") == "currentColor" ? foreground : null;
            drawing.Children.Add(new GeometryDrawing(fill, pen, geometry));
        }

        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private static ImageSource? ReadFavicon(string? workspaceRoot, string? faviconPath)
    {
        if (workspaceRoot is null || faviconPath is null || !Path.IsPathFullyQualified(workspaceRoot)) return null;

        try
        {
            var root = Path.GetFullPath(workspaceRoot);
            // Resolve only an explicitly configured raster asset inside the reported local workspace.
            var path = Path.GetFullPath(faviconPath, root);
            var volume = Path.GetPathRoot(path);
            var workspacePrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            if (volume is not { Length: 3 } || volume[1] != ':' || path.AsSpan(2).Contains(':') ||
                new DriveInfo(volume).DriveType is not (DriveType.Fixed or DriveType.Removable) ||
                !path.StartsWith(workspacePrefix, StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".ico" or ".jpg" or ".jpeg" or ".gif" or ".bmp"))
                return null;

            for (var entry = path; entry.Length > volume.Length; entry = Path.GetDirectoryName(entry)!)
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) return null;
            }

            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > 4 * 1024 * 1024) return null;
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
            if (decoder.Frames.Count == 0 || decoder.Frames[0].PixelWidth > 2048 || decoder.Frames[0].PixelHeight > 2048)
                return null;

            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.DecodePixelWidth = 64;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FileFormatException)
        {
            return null;
        }
    }

    private static Point ReadPoint(XElement element, string x, string y) => new(Number(element, x), Number(element, y));

    private static double Number(XElement element, string name) => (double?)element.Attribute(name) ?? 0;

    private static Brush FrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static JsonElement Property(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static JsonElement RequiredArray(JsonElement item, string key)
    {
        var value = Property(item, key);
        return value.ValueKind == JsonValueKind.Array ? value : throw new IOException($"T3 Code 返回的数据缺少 {key} 列表。");
    }

    private static string? ReadText(JsonElement item, string key)
    {
        var value = Property(item, key);
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}

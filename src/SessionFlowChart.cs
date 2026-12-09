using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RibbonPath = System.Windows.Shapes.Path;

namespace T3Watcher;

internal sealed record SessionFlowItem(
    string Id, string ProjectId, string Project, string Title, string Agent, string AgentKey, string StatusLabel,
    bool IsRunning, DateTimeOffset? RequestedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt)
{
    public string? ProjectBadgeText { get; init; }
    public Brush? ProjectBadgeBackground { get; init; }
    public Brush? ProjectBadgeForeground { get; init; }
    public string? TagNames { get; init; }
}

public sealed class SessionFlowChart : Grid
{
    private const double RowSpacing = 52;
    private const double ProjectBadgeSize = 28;
    private const double ProjectBadgeGap = 8;
    private const double ProjectGap = 14;
    private const double WidestRibbon = 32;
    private const double DotSpacing = 28;
    private const int MaximumDots = 12;
    private static readonly (Color Dark, Color Light)[] OtherAgentColors =
    [
        (Color.FromRgb(190, 175, 245), Color.FromRgb(108, 77, 170)),
        (Color.FromRgb(164, 219, 188), Color.FromRgb(43, 115, 76)),
        (Color.FromRgb(244, 165, 195), Color.FromRgb(163, 67, 112)),
        (Color.FromRgb(237, 221, 149), Color.FromRgb(126, 103, 31)),
        (Color.FromRgb(117, 217, 219), Color.FromRgb(29, 117, 120)),
        (Color.FromRgb(247, 167, 164), Color.FromRgb(171, 72, 64)),
    ];

    private readonly Grid header = new() { Margin = new Thickness(0, 0, 0, 5) };
    private readonly WrapPanel legend = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Canvas surface = new() { ClipToBounds = true };
    private readonly MarkerLayer markers = new() { IsHitTestVisible = false };
    private readonly TextBlock empty = MakeLabel("暂无运行中或处理中的会话", 12, muted: true);
    private readonly DispatcherTimer durationTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer animationTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly long animationStart = Stopwatch.GetTimestamp();
    private readonly Dictionary<string, RowVisual> rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Border> projectCards = new(StringComparer.Ordinal);
    private IReadOnlyList<SessionFlowItem> items = [];
    private ScrollViewer? scrollViewer;
    private Window? hostWindow;
    private Rect visibleArea = Rect.Empty;
    private string? hoveredId;
    private string? focusedId;

    public SessionFlowChart()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var sourceLabel = MakeLabel("会话", 12, muted: true);
        var targetLabel = MakeLabel("项目", 12, muted: true);
        targetLabel.Width = ProjectBadgeSize;
        targetLabel.TextAlignment = TextAlignment.Center;
        legend.Margin = new Thickness(8, 0, 8, 0);
        SetColumn(legend, 1);
        SetColumn(targetLabel, 2);
        header.Children.Add(sourceLabel);
        header.Children.Add(legend);
        header.Children.Add(targetLabel);
        Children.Add(header);
        SetRow(surface, 1);
        Children.Add(surface);
        SetRow(empty, 1);
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.Margin = new Thickness(0, 14, 0, 14);
        Children.Add(empty);
        header.Visibility = surface.Visibility = Visibility.Collapsed;
        Panel.SetZIndex(markers, 1);
        surface.Children.Add(markers);

        surface.SizeChanged += (_, _) => LayoutFlow();
        durationTimer.Tick += (_, _) => LayoutFlow();
        animationTimer.Tick += (_, _) => DrawMarkers();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateActivity();
    }

    internal void SetItems(IReadOnlyList<SessionFlowItem> value)
    {
        var ordered = value.OrderByDescending(item => item.StartedAt).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        if (items.SequenceEqual(ordered)) return;
        items = ordered;
        var ids = ordered.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var key in rows.Keys.Where(key => !ids.Contains(key)).ToArray())
        {
            var row = rows[key];
            surface.Children.Remove(row.Ribbon);
            surface.Children.Remove(row.Source);
            rows.Remove(key);
        }
        for (int index = 0; index < ordered.Length; index++)
        {
            var item = ordered[index];
            if (!rows.TryGetValue(item.Id, out var row))
                rows.Add(item.Id, row = CreateRow(item));
            row.Item = item;
            ((TextBlock)row.Source.Child).Text = item.Title;
            AutomationProperties.SetName(row.Source, item.Title);
            KeyboardNavigation.SetTabIndex(row.Source, index);
        }
        if (hoveredId is not null && !ids.Contains(hoveredId)) hoveredId = null;
        if (focusedId is not null && !ids.Contains(focusedId)) focusedId = null;

        bool hasItems = ordered.Length != 0;
        header.Visibility = surface.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        empty.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        surface.Height = ordered.Length * RowSpacing;
        RefreshTheme();
        LayoutFlow();
    }

    internal IReadOnlyList<string> VisibleIds(double verticalOffset, double viewportHeight)
    {
        if (items.Count == 0 || !double.IsFinite(verticalOffset) || !double.IsFinite(viewportHeight) || viewportHeight <= 0)
            return [];
        double offset = verticalOffset - header.ActualHeight - header.Margin.Bottom;
        int first = (int)Math.Clamp(Math.Floor(offset / RowSpacing), 0, items.Count);
        int last = (int)Math.Clamp(Math.Ceiling((offset + viewportHeight) / RowSpacing), first, items.Count);
        return items.Skip(first).Take(last - first).Select(item => item.Id).ToArray();
    }

    internal IReadOnlyList<string> VisibleViewportIds()
    {
        RecalculateViewport();
        return visibleArea.IsEmpty ? [] : VisibleIds(
            visibleArea.Top + header.ActualHeight + header.Margin.Bottom, visibleArea.Height);
    }

    internal void RefreshTheme()
    {
        bool dark = TryFindResource("CanvasBrush") is not SolidColorBrush background ||
            (background.Color.R * 299 + background.Color.G * 587 + background.Color.B * 114) < 128_000;
        foreach (var row in rows.Values)
        {
            var color = AgentColor(row.Item, dark);
            row.Ribbon.Fill = FreezeBrush(color);
            row.Dots = FreezeBrush(Mix(color, dark ? Colors.White : Colors.Black, .35));
        }
        legend.Children.Clear();
        foreach (var item in items.DistinctBy(item => item.AgentKey, StringComparer.OrdinalIgnoreCase))
        {
            var key = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 2, 4, 2) };
            key.Children.Add(new Border
            {
                Width = 7, Height = 7, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center, Background = FreezeBrush(AgentColor(item, dark))
            });
            var label = MakeLabel(item.Agent, 11, muted: true);
            label.MaxWidth = 100;
            label.ToolTip = item.Agent;
            key.Children.Add(label);
            legend.Children.Add(key);
        }
        DrawMarkers();
    }

    private RowVisual CreateRow(SessionFlowItem item)
    {
        var source = MakeCard(item.Title, focusable: true);
        source.Focusable = true;
        KeyboardNavigation.SetIsTabStop(source, true);
        Panel.SetZIndex(source, 2);
        var sourceTip = MakeTip();
        var ribbonTip = MakeTip();
        source.ToolTip = sourceTip;
        ToolTipService.SetShowsToolTipOnKeyboardFocus(source, true);
        var ribbon = new RibbonPath { ToolTip = ribbonTip };
        var row = new RowVisual(item, source, ribbon, sourceTip, ribbonTip);
        source.MouseEnter += (_, _) => SetHover(row.Item.Id);
        source.MouseLeave += (_, _) => SetHover(null);
        ribbon.MouseEnter += (_, _) => SetHover(row.Item.Id);
        ribbon.MouseLeave += (_, _) => SetHover(null);
        source.GotKeyboardFocus += (_, _) =>
        {
            focusedId = row.Item.Id;
            source.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            UpdateHighlight();
        };
        source.LostKeyboardFocus += (_, _) =>
        {
            focusedId = null;
            source.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            UpdateHighlight();
        };
        surface.Children.Add(ribbon);
        surface.Children.Add(source);
        return row;
    }

    private void LayoutFlow()
    {
        double width = surface.ActualWidth;
        if (width <= 0 || items.Count == 0)
        {
            foreach (var card in projectCards.Values) surface.Children.Remove(card);
            projectCards.Clear();
            UpdateActivity();
            return;
        }
        bool compact = width < 420;
        double start = width * (compact ? .26 : .18);
        double end = Math.Max(start, width - ProjectBadgeSize - ProjectBadgeGap);
        double height = surface.Height;
        var now = DateTimeOffset.UtcNow;
        markers.Width = width;
        markers.Height = height;
        double longest = items.Max(item => Duration(item, now)?.TotalSeconds ?? 0);
        for (int index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var row = rows[item.Id];
            double center = (index + .5) * RowSpacing;
            PlaceCard(row.Source, 0, center, Math.Max(0, start - 8), 38);
            var duration = Duration(item, now);
            row.Thickness = longest > 0 ? (duration?.TotalSeconds ?? 0) * WidestRibbon / longest : 0;
            row.StartY = center;
            row.Ribbon.Visibility = row.Thickness > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (row.Thickness == 0) row.Ribbon.Data = null;
            UpdateDetails(row, duration);
        }

        var projects = items.Select(item => rows[item.Id]).Where(row => row.Thickness > 0)
            .GroupBy(row => ProjectKey(row.Item), StringComparer.Ordinal)
            .Select(group => new ProjectFlow(group.Key, group.First().Item.Project, group.ToArray(), group.Sum(row => row.Thickness)))
            .ToArray();
        var keys = projects.Select(project => project.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var key in projectCards.Keys.Where(key => !keys.Contains(key)).ToArray())
        {
            surface.Children.Remove(projectCards[key]);
            projectCards.Remove(key);
        }
        double totalHeight = projects.Sum(project => project.SlotHeight) + Math.Max(0, projects.Length - 1) * ProjectGap;
        double offset = (height - totalHeight) / 2;
        foreach (var project in projects)
        {
            double center = offset + project.SlotHeight / 2;
            double bandTop = center - project.Thickness / 2;
            foreach (var row in project.Rows)
            {
                double targetY = bandTop + row.Thickness / 2;
                row.EndY = targetY;
                row.StartX = start;
                row.EndX = end;
                row.Ribbon.Data = MakeRibbon(start, end, row.StartY, targetY, row.Thickness);
                bandTop += row.Thickness;
            }
            if (!projectCards.TryGetValue(project.Key, out var card))
            {
                projectCards.Add(project.Key, card = MakeCard(""));
                card.BorderThickness = new Thickness(0);
                card.Padding = new Thickness(2, 0, 2, 0);
                card.ToolTip = MakeTip();
                var badge = (TextBlock)card.Child;
                badge.FontWeight = FontWeights.SemiBold;
                badge.TextAlignment = TextAlignment.Center;
                Panel.SetZIndex(card, 2);
                surface.Children.Add(card);
            }
            var item = project.Rows[0].Item;
            var label = (TextBlock)card.Child;
            label.Text = item.ProjectBadgeText ?? project.Name;
            ((TextBlock)((ToolTip)card.ToolTip).Content).Text = project.Name;
            ApplyProjectBadge(card, label, item);
            PlaceCard(card, end + ProjectBadgeGap, center, ProjectBadgeSize, ProjectBadgeSize);
            offset += project.SlotHeight + ProjectGap;
        }
        UpdateHighlight();
        UpdateActivity();
    }

    private static void PlaceCard(Border card, double x, double center, double width, double height)
    {
        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, center - height / 2);
        card.Width = width;
        card.Height = height;
    }

    private static void ApplyProjectBadge(Border card, TextBlock label, SessionFlowItem item)
    {
        if (item.ProjectBadgeBackground is { } background)
            card.Background = background;
        else if (card.ReadLocalValue(Border.BackgroundProperty) is Brush)
            card.SetResourceReference(Border.BackgroundProperty, "PanelBrush");

        if (item.ProjectBadgeForeground is { } foreground)
            label.Foreground = foreground;
        else if (label.ReadLocalValue(TextBlock.ForegroundProperty) is Brush)
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
    }

    private static StreamGeometry MakeRibbon(double start, double end, double sourceY, double targetY, double thickness)
    {
        double center = (start + end) / 2;
        double half = thickness / 2;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(start, sourceY - half), isFilled: true, isClosed: true);
            context.BezierTo(new Point(center, sourceY - half), new Point(center, targetY - half),
                new Point(end, targetY - half), isStroked: true, isSmoothJoin: false);
            context.LineTo(new Point(end, targetY + half), isStroked: true, isSmoothJoin: false);
            context.BezierTo(new Point(center, targetY + half), new Point(center, sourceY + half),
                new Point(start, sourceY + half), isStroked: true, isSmoothJoin: false);
        }
        geometry.Freeze();
        return geometry;
    }

    private void UpdateActivity()
    {
        RecalculateViewport();
        bool visible = !visibleArea.IsEmpty && visibleArea.Width > 0 && visibleArea.Height > 0;
        bool active = visible && rows.Values.Any(row => row.Item.IsRunning && row.Item.StartedAt.HasValue);
        if (active) durationTimer.Start();
        else durationTimer.Stop();
        if (active && rows.Values.Any(row =>
                row.Item.IsRunning && row.Ribbon.Data?.Bounds.IntersectsWith(visibleArea) == true))
            animationTimer.Start();
        else
            animationTimer.Stop();
        DrawMarkers();
    }

    private void DrawMarkers()
    {
        using var drawing = markers.OpenDrawing();
        if (visibleArea.IsEmpty) return;
        double offset = Stopwatch.GetElapsedTime(animationStart).TotalSeconds / 5.2;
        foreach (var row in rows.Values)
        {
            if (!row.Item.IsRunning || row.Ribbon.Data is not { } band || !band.Bounds.IntersectsWith(visibleArea)) continue;
            double radius = Math.Min(5.5, row.Thickness * .18);
            double length = row.EndX - row.StartX;
            int dotCount = Math.Clamp((int)(length / DotSpacing), 1, MaximumDots);
            drawing.PushClip(band);
            for (int i = 0; i < dotCount; i++)
            {
                double fraction = (offset + (i + .5) / dotCount) % 1;
                double inverse = 1 - fraction;
                double eased = fraction * fraction * (3 - 2 * fraction);
                double x = row.StartX + length * (1 - inverse * inverse * inverse + fraction * fraction * fraction) / 2;
                double y = row.StartY + (row.EndY - row.StartY) * eased;
                drawing.DrawEllipse(row.Dots, null, new Point(x, y), radius, radius);
            }
            drawing.Pop();
        }
    }

    private void RecalculateViewport()
    {
        visibleArea = Rect.Empty;
        if (!IsVisible || surface.Visibility != Visibility.Visible || !surface.IsLoaded ||
            hostWindow is { IsVisible: false } or { WindowState: WindowState.Minimized }) return;
        visibleArea = new Rect(surface.RenderSize);
        for (var parent = VisualTreeHelper.GetParent(surface); parent is FrameworkElement element;
             parent = VisualTreeHelper.GetParent(element))
        {
            if (element is not (ScrollContentPresenter or Window)) continue;
            visibleArea.Intersect(element.TransformToVisual(surface).TransformBounds(new Rect(element.RenderSize)));
            if (visibleArea.IsEmpty) break;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        hostWindow = Window.GetWindow(this);
        if (hostWindow is not null) hostWindow.StateChanged += OnWindowStateChanged;
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer scroll) continue;
            scrollViewer = scroll;
            scroll.ScrollChanged += OnScrollChanged;
            break;
        }
        LayoutFlow();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateActivity));
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (hostWindow is not null) hostWindow.StateChanged -= OnWindowStateChanged;
        hostWindow = null;
        if (scrollViewer is not null) scrollViewer.ScrollChanged -= OnScrollChanged;
        scrollViewer = null;
        durationTimer.Stop();
        animationTimer.Stop();
        visibleArea = Rect.Empty;
        using var drawing = markers.OpenDrawing();
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs args) => UpdateActivity();

    private void OnWindowStateChanged(object? sender, EventArgs args) => UpdateActivity();

    private void SetHover(string? id)
    {
        if (hoveredId == id) return;
        hoveredId = id;
        UpdateHighlight();
    }

    private void UpdateHighlight()
    {
        string? current = hoveredId ?? focusedId;
        foreach (var row in rows.Values)
            row.Ribbon.Opacity = current is null ? .62 : row.Item.Id == current ? .89 : .24;
    }

    private static TimeSpan? Duration(SessionFlowItem item, DateTimeOffset now)
    {
        if (item.StartedAt is not { } start || (item.IsRunning ? now : item.CompletedAt) is not { } end) return null;
        return end >= start ? end - start : TimeSpan.Zero;
    }

    private static void UpdateDetails(RowVisual row, TimeSpan? duration)
    {
        var item = row.Item;
        string time = item.StartedAt is { } start
            ? $"{start.ToLocalTime():MM-dd HH:mm:ss} → {(item.IsRunning ? "现在" : item.CompletedAt?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? "—")}"
            : "开始时间待同步";
        TimeSpan? wait = (item.RequestedAt, item.StartedAt) is ({ } requested, { } started) && started >= requested
            ? started - requested : null;
        string detail = $"{item.Title}\n{item.Project} · {item.Agent} · {item.StatusLabel}\n{time}\n本轮历时 {FormatDuration(duration)} · 启动前等待 {FormatDuration(wait)}";
        if (item.TagNames is { Length: > 0 }) detail += $"\n标签  {item.TagNames}";
        if (Equals(((TextBlock)row.SourceTip.Content).Text, detail)) return;
        ((TextBlock)row.SourceTip.Content).Text = detail;
        ((TextBlock)row.RibbonTip.Content).Text = detail;
        AutomationProperties.SetHelpText(row.Source, detail);
    }

    private static string FormatDuration(TimeSpan? duration) => duration is { } value
        ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}" : "—";

    private static string ProjectKey(SessionFlowItem item) => item.ProjectId.Length == 0 ? $"name:{item.Project}" : $"id:{item.ProjectId}";

    private static Border MakeCard(string name, bool focusable = false)
    {
        Border card = focusable ? new SessionCard() : new Border();
        card.BorderThickness = new Thickness(1);
        card.CornerRadius = new CornerRadius(7);
        card.Padding = new Thickness(6, 2, 5, 2);
        card.Child = MakeLabel(name, 12);
        card.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return card;
    }

    private static TextBlock MakeLabel(string label, double size, bool muted = false)
    {
        var text = new TextBlock
        {
            Text = label, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, muted ? "MutedBrush" : "TextBrush");
        return text;
    }

    private static ToolTip MakeTip()
    {
        var text = MakeLabel("", 12);
        text.TextWrapping = TextWrapping.Wrap;
        text.MaxWidth = 270;
        var tip = new ToolTip { Content = text, Padding = new Thickness(10, 8, 10, 8), BorderThickness = new Thickness(1) };
        tip.SetResourceReference(Control.BackgroundProperty, "PanelBrush");
        tip.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
        return tip;
    }

    private static Color AgentColor(SessionFlowItem item, bool dark)
    {
        string key = string.IsNullOrWhiteSpace(item.AgentKey) ? item.Agent : item.AgentKey;
        if (key.Equals("codex", StringComparison.OrdinalIgnoreCase))
            return dark ? Color.FromRgb(119, 200, 245) : Color.FromRgb(37, 109, 153);
        if (key.Equals("claude-code", StringComparison.OrdinalIgnoreCase) || key.Equals("claudeCode", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Claude Code", StringComparison.OrdinalIgnoreCase))
            return dark ? Color.FromRgb(243, 191, 144) : Color.FromRgb(157, 93, 46);
        uint hash = 2166136261;
        foreach (char character in key) hash = unchecked((hash ^ char.ToUpperInvariant(character)) * 16777619);
        var color = OtherAgentColors[hash % (uint)OtherAgentColors.Length];
        return dark ? color.Dark : color.Light;
    }

    private static Color Mix(Color source, Color target, double share) => Color.FromRgb(
        (byte)Math.Round(source.R + (target.R - source.R) * share),
        (byte)Math.Round(source.G + (target.G - source.G) * share),
        (byte)Math.Round(source.B + (target.B - source.B) * share));

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private sealed record ProjectFlow(string Key, string Name, RowVisual[] Rows, double Thickness)
    {
        public double SlotHeight => Math.Max(ProjectBadgeSize, Thickness);
    }

    private sealed class SessionCard : Border
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
    }

    private sealed class RowVisual(SessionFlowItem item, Border source, RibbonPath ribbon, ToolTip sourceTip, ToolTip ribbonTip)
    {
        public SessionFlowItem Item { get; set; } = item;
        public Border Source { get; } = source;
        public RibbonPath Ribbon { get; } = ribbon;
        public ToolTip SourceTip { get; } = sourceTip;
        public ToolTip RibbonTip { get; } = ribbonTip;
        public Brush Dots { get; set; } = Brushes.White;
        public double Thickness { get; set; }
        public double StartX { get; set; }
        public double EndX { get; set; }
        public double StartY { get; set; }
        public double EndY { get; set; }
    }

    private sealed class MarkerLayer : FrameworkElement
    {
        private readonly DrawingVisual drawing = new();

        public MarkerLayer() => AddVisualChild(drawing);

        public DrawingContext OpenDrawing() => drawing.RenderOpen();

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) => index == 0 ? drawing : throw new ArgumentOutOfRangeException(nameof(index));
    }
}

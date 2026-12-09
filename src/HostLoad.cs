using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace T3Watcher;

public sealed record HostLoadSample(
    DateTimeOffset SampledAt, string? EnvironmentId, double? Cpu, double? Memory, double? Disk);

internal static class HostLoadSource
{
    public static readonly TimeSpan SamplingInterval = TimeSpan.FromSeconds(5);

    public static async Task<HostLoadSample> ReadAsync(
        McpConnection client, Uri endpoint, CancellationToken cancellationToken)
    {
        var result = await client.CallAsync("t3_environment_read", new { }, cancellationToken).ConfigureAwait(false);
        var machine = Field(result, "machine");
        var cpu = Number(machine, "cpuUsedPercent");
        var total = Number(machine, "memoryTotalGb");
        var available = Number(machine, "memoryAvailableGb");
        double? memory = total is double capacity && capacity > 0 &&
            available is double free && free >= 0 && free <= capacity
            ? (1 - free / capacity) * 100 : null;
        var disk = ReadLocalDataVolume(endpoint);
        return new HostLoadSample(
            DateTimeOffset.UtcNow, McpConnection.Text(result, "environmentId"),
            cpu is >= 0 and <= 100 ? cpu : null, memory, disk);
    }

    private static double? ReadLocalDataVolume(Uri endpoint)
    {
        if (!endpoint.IsLoopback) return null;
        var home = Environment.GetEnvironmentVariable("T3CODE_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3");
        try
        {
            var data = Path.GetFullPath(Path.Combine(home, "userdata"));
            using var runtime = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "server-runtime.json")));
            var origin = McpConnection.Text(runtime.RootElement, "origin");
            if (origin is null || !Uri.TryCreate(origin.TrimEnd('/') + "/mcp", UriKind.Absolute, out var address) ||
                address != endpoint)
                return null;

            // Query the directory itself so a Windows mount point uses the underlying volume.
            if (!GetDiskFreeSpaceEx(data, out var available, out var total, out var free) ||
                total == 0 || available != free || free > total)
                return null;
            return (1 - (double)free / total) * 100;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);

    private static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    private static double? Number(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.Number } number &&
        number.TryGetDouble(out var result) && double.IsFinite(result) ? result : null;
}

public sealed class HostLoadChart : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IReadOnlyList<HostLoadSample>), typeof(HostLoadChart),
        new FrameworkPropertyMetadata(Array.Empty<HostLoadSample>(), FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty LabelsProperty = RegisterBrush("Labels", Brushes.LightSlateGray);
    private static readonly DependencyProperty GridProperty = RegisterBrush("Grid", Brushes.DarkSlateGray);
    private static readonly DependencyProperty CpuProperty = RegisterBrush("Cpu", Brushes.SkyBlue);
    private static readonly DependencyProperty DiskProperty = RegisterBrush("Disk", Brushes.MediumAquamarine);
    private static readonly DependencyProperty CanvasProperty = RegisterBrush("ChartCanvas", Brushes.Black);
    private static readonly Brush DarkMemory = Paint(190, 175, 245);
    private static readonly Brush LightMemory = Paint(116, 72, 165);
    private static readonly Typeface ChartTypeface = new("Segoe UI");
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaximumSpacing = HostLoadSource.SamplingInterval * 1.5;

    public HostLoadChart()
    {
        SetResourceReference(LabelsProperty, "MutedBrush");
        SetResourceReference(GridProperty, "BorderBrush");
        SetResourceReference(CpuProperty, "AccentBrush");
        SetResourceReference(DiskProperty, "SuccessBrush");
        SetResourceReference(CanvasProperty, "CanvasBrush");
    }

    public IReadOnlyList<HostLoadSample> Samples
    {
        get => (IReadOnlyList<HostLoadSample>?)GetValue(SamplesProperty) ?? [];
        set => SetValue(SamplesProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, Math.Min(158, availableSize.Height));

    protected override AutomationPeer OnCreateAutomationPeer() => new HostLoadChartPeer(this);

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (RenderSize.Width < 75 || RenderSize.Height < 76) return;
        var labels = (Brush)GetValue(LabelsProperty);
        var gridPen = new Pen((Brush)GetValue(GridProperty), 1);
        var cpuPen = new Pen((Brush)GetValue(CpuProperty), 1.8);
        var memoryPen = new Pen(GetValue(CanvasProperty) is SolidColorBrush canvas && canvas.Color.ScR > .3 &&
            canvas.Color.ScG > .3 && canvas.Color.ScB > .3 ? LightMemory : DarkMemory, 1.8) { DashStyle = DashStyles.Dash };
        var diskPen = new Pen((Brush)GetValue(DiskProperty), 1.8) { DashStyle = DashStyles.Dot, DashCap = PenLineCap.Round };
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Label(string value) => new(value, CultureInfo.CurrentCulture, FlowDirection,
            ChartTypeface, 11, labels, dpi);

        double legendX = 0, legendY = 0;
        foreach (var (name, pen) in new[] { ("CPU", cpuPen), ("已用内存", memoryPen), ("磁盘已用", diskPen) })
        {
            var label = Label(name);
            if (legendX > 0 && legendX + 18 + label.Width > RenderSize.Width)
            {
                legendX = 0;
                legendY += 16;
            }
            context.DrawLine(pen, new Point(legendX, legendY + 7), new Point(legendX + 13, legendY + 7));
            context.DrawText(label, new Point(legendX + 18, legendY));
            legendX += label.Width + 32;
        }

        double top = legendY + 24, bottom = RenderSize.Height - 20;
        if (bottom <= top) return;
        var plot = new Rect(37, top, RenderSize.Width - 41, bottom - top);
        var now = DateTimeOffset.UtcNow;
        var first = now - Window;
        var samples = Samples.Where(sample => sample.SampledAt >= first - MaximumSpacing && sample.SampledAt <= now)
            .OrderBy(sample => sample.SampledAt).ToArray();
        double X(DateTimeOffset time) => plot.Left + plot.Width * ((time - first).TotalSeconds / Window.TotalSeconds);
        double Y(double value) => plot.Bottom - plot.Height * value / 100;

        context.PushClip(new RectangleGeometry(plot));
        var shade = ((Brush)GetValue(GridProperty)).CloneCurrentValue();
        shade.Opacity = .35;
        DrawGaps(context, samples, now, plot, X, shade);
        context.Pop();
        foreach (int tick in new[] { 0, 50, 100 })
        {
            double y = Y(tick);
            var label = Label($"{tick}%");
            context.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            context.DrawText(label, new Point(0, y - label.Height / 2));
        }

        context.PushClip(new RectangleGeometry(plot));
        DrawSeries(context, samples, sample => sample.Cpu, cpuPen, X, Y);
        DrawSeries(context, samples, sample => sample.Memory, memoryPen, X, Y);
        DrawSeries(context, samples, sample => sample.Disk, diskPen, X, Y);
        context.Pop();
        int intervals = Math.Clamp((int)(plot.Width / 60), 1, 5);
        for (int i = 0; i <= intervals; i++)
        {
            var tick = first + Window * ((double)i / intervals);
            var label = Label(tick.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture));
            double x = Math.Clamp(X(tick) - label.Width / 2, 0, Math.Max(0, RenderSize.Width - label.Width));
            context.DrawText(label, new Point(x, plot.Bottom + 5));
        }
    }

    private static void DrawGaps(
        DrawingContext context, HostLoadSample[] samples, DateTimeOffset now, Rect plot,
        Func<DateTimeOffset, double> x, Brush shade)
    {
        DateTimeOffset? previous = null;
        DateTimeOffset? gap = null;
        void Draw(DateTimeOffset start, DateTimeOffset end)
        {
            double left = Math.Max(plot.Left, x(start)), right = Math.Min(plot.Right, x(end));
            if (right > left)
                context.DrawRectangle(shade, null, new Rect(left, plot.Top, right - left, plot.Height));
        }

        foreach (var sample in samples)
        {
            if (previous is { } last && sample.SampledAt - last > MaximumSpacing)
                gap ??= last;
            if (sample.Cpu is null && sample.Memory is null && sample.Disk is null)
                gap ??= previous ?? sample.SampledAt;
            else if (gap is { } start)
            {
                Draw(start, sample.SampledAt);
                gap = null;
            }
            previous = sample.SampledAt;
        }

        if (previous is { } latest && now - latest > MaximumSpacing) gap ??= latest;
        if (gap is { } remaining) Draw(remaining, now);
    }

    private static void DrawSeries(
        DrawingContext context, HostLoadSample[] samples, Func<HostLoadSample, double?> value, Pen pen,
        Func<DateTimeOffset, double> x, Func<double, double> y)
    {
        var geometry = new StreamGeometry();
        using (var figures = geometry.Open())
        {
            Point? isolated = null;
            DateTimeOffset? previous = null;
            foreach (var sample in samples)
            {
                var measurement = value(sample);
                if (measurement is not (>= 0 and <= 100) ||
                    previous is { } last && sample.SampledAt - last > MaximumSpacing)
                {
                    if (isolated is { } point) context.DrawEllipse(pen.Brush, null, point, 1.5, 1.5);
                    previous = null;
                    isolated = null;
                }
                if (measurement is not (>= 0 and <= 100)) continue;

                var next = new Point(x(sample.SampledAt), y(measurement.Value));
                if (previous is null)
                {
                    figures.BeginFigure(next, false, false);
                    isolated = next;
                }
                else
                {
                    figures.LineTo(next, true, false);
                    isolated = null;
                }
                previous = sample.SampledAt;
            }
            if (isolated is { } lastPoint) context.DrawEllipse(pen.Brush, null, lastPoint, 1.5, 1.5);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    private static DependencyProperty RegisterBrush(string name, Brush fallback) => DependencyProperty.Register(
        name, typeof(Brush), typeof(HostLoadChart),
        new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    private static Brush Paint(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private sealed class HostLoadChartPeer(HostLoadChart chart) : FrameworkElementAutomationPeer(chart)
    {
        protected override string GetClassNameCore() => nameof(HostLoadChart);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetNameCore() => "最近 15 分钟的 CPU、已用内存和磁盘已用率";
    }
}

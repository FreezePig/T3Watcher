using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace T3Watcher;

internal sealed partial class TodoCompanionView : UserControl
{
    private readonly bool isPicker;
    private TodoSessionDisplay[] links = [];
    private TodoSessionDisplay[] candidates = [];
    private TodoPickerEntry[] candidateRows = [];

    internal TodoCompanionView(Window owner, bool isPicker)
    {
        this.isPicker = isPicker;
        InitializeComponent();
        if (owner.TryFindResource("ThreadListScroll") is Style scroll)
            Resources.Add("CompanionScrollStyle", scroll);
        Rows.ItemTemplate = (DataTemplate)Resources[isPicker ? "CandidateTemplate" : "LinkedTemplate"];
        Search.Visibility = isPicker ? Visibility.Visible : Visibility.Collapsed;
        PickerButton.Visibility = isPicker ? Visibility.Collapsed : Visibility.Visible;
        CloseButton.ToolTip = isPicker ? "返回已关联会话" : "关闭已关联会话";
        System.Windows.Automation.AutomationProperties.SetName(CloseButton, (string)CloseButton.ToolTip);
        if (isPicker) Heading.Text = "关联会话";
    }

    internal Action? PickerRequested { get; set; }
    internal Action? CloseRequested { get; set; }
    internal Action<TodoSessionKey>? OpenRequested { get; set; }
    internal Action<TodoSessionKey>? UnlinkRequested { get; set; }
    internal Action<TodoSessionReference>? LinkRequested { get; set; }
    internal Control PickerTrigger => PickerButton;
    internal Control SearchInput => Search;
    internal void BeginSearch()
    {
        if (Search.Text.Length == 0) RenderCandidates();
        else Search.Clear();
    }

    internal void SetLinks(string title, IReadOnlyList<TodoSessionDisplay> linked)
    {
        Heading.Text = title;
        Heading.ToolTip = title;
        CountLabel.Text = $"{linked.Count} 条";
        CountLabel.Visibility = linked.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(CountLabel, $"已关联 {linked.Count} 条会话");
        if (Rows.ItemsSource is not null && links.SequenceEqual(linked)) return;
        var focused = FocusedRow();
        links = linked.ToArray();
        Rows.ItemsSource = links;
        SetEmpty(links.Length == 0 ? "暂无关联会话" : null);
        if (focused is { } row) RestoreRow(row.Key, row.Index, row.Unlink);
    }

    internal void SetCandidates(IReadOnlyList<TodoSessionDisplay> source)
    {
        if (candidates.SequenceEqual(source)) return;
        candidates = source.ToArray();
        RenderCandidates();
    }

    internal void SetNotice(string? message)
    {
        Notice.Text = message ?? string.Empty;
        Notice.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private TodoSessionKey[] SessionKeys() => isPicker
        ? candidateRows.Where(row => row.Session is not null).Select(row => row.Session!.Key).ToArray()
        : links.Select(row => row.Reference.Key).ToArray();

    private void RenderCandidates()
    {
        // The picker keeps one flat item source with interleaved headers so WPF can virtualize all sessions.
        var query = Search.Text.Trim();
        var groups = candidates.GroupBy(row => (row.Reference.Key.EnvironmentId, Project: row.Reference.Project?.Key));
        var projects = groups.Select(group => (Group: group, Title: group.First().ProjectName)).ToArray();
        var duplicateTitles = projects.GroupBy(project => project.Title, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var rows = new List<TodoPickerEntry>();
        foreach (var project in projects.OrderBy(project => project.Title, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(project => project.Group.Key.EnvironmentId, StringComparer.Ordinal)
                     .ThenBy(project => project.Group.Key.Project?.ProjectId, StringComparer.Ordinal))
        {
            var matches = project.Group.Where(row => Matches(row.Reference.Title) || Matches(project.Title) ||
                Matches(row.Reference.Key.EnvironmentId)).ToArray();
            if (matches.Length == 0) continue;
            string title = duplicateTitles.Contains(project.Title)
                ? $"{project.Title} · {project.Group.Key.EnvironmentId}" : project.Title;
            rows.Add(new(title, null));
            rows.AddRange(matches.Select(row => new TodoPickerEntry(title, row.Reference)));
        }

        SetEmpty(rows.Count > 0 ? null : candidates.Length == 0 ? "暂无可关联会话" : "没有匹配的会话");
        if (Rows.ItemsSource is not null && candidateRows.SequenceEqual(rows)) return;
        var focused = FocusedRow();
        candidateRows = [.. rows];
        Rows.ItemsSource = candidateRows;
        if (focused is { } row) RestoreRow(row.Key, row.Index, false);

        bool Matches(string value) => value.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }

    private void SetEmpty(string? message)
    {
        EmptyState.Text = message ?? string.Empty;
        EmptyState.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private (TodoSessionKey Key, int Index, bool Unlink)? FocusedRow()
    {
        if (!Rows.IsKeyboardFocusWithin || Keyboard.FocusedElement is not Button button) return null;
        var key = button.DataContext switch
        {
            TodoSessionDisplay linked => linked.Reference.Key,
            TodoPickerEntry { Session: { } candidate } => candidate.Key,
            _ => null
        };
        return key is null ? null : (key, Array.IndexOf(SessionKeys(), key), button.Name == "UnlinkAction");
    }

    private void RestoreRow(TodoSessionKey? key, int fallback, bool unlink = false)
    {
        if (!IsVisible) return;
        var available = SessionKeys();
        if (available.Length == 0)
        {
            Keyboard.Focus(isPicker ? Search : PickerButton);
            return;
        }
        int index = key is null ? -1 : Array.IndexOf(available, key);
        var selected = index < 0 ? available[Math.Clamp(fallback, 0, available.Length - 1)] : available[index];
        object item = isPicker ? candidateRows.First(row => row.Session?.Key == selected)
            : links.First(row => row.Reference.Key == selected);
        Rows.ScrollIntoView(item);
        Rows.UpdateLayout();
        if (Rows.ItemContainerGenerator.ContainerFromItem(item) is DependencyObject container &&
            FindButton(container, unlink) is { } target)
            Keyboard.Focus(target);
    }

    private static Button? FindButton(DependencyObject parent, bool unlink)
    {
        if (parent is Button { IsEnabled: true, IsVisible: true } button && (!unlink || button.Name == "UnlinkAction"))
            return button;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            if (FindButton(VisualTreeHelper.GetChild(parent, index), unlink) is { } child) return child;
        }
        return null;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs args)
    {
        if (isPicker && Rows is not null) RenderCandidates();
    }

    private void OnOpenPicker(object sender, RoutedEventArgs args) => PickerRequested?.Invoke();
    private void OnClose(object sender, RoutedEventArgs args) => CloseRequested?.Invoke();

    private void OnOpenSession(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: TodoSessionDisplay { CanOpen: true } row })
            OpenRequested?.Invoke(row.Reference.Key);
    }

    private void OnUnlinkSession(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: TodoSessionDisplay row }) UnlinkRequested?.Invoke(row.Reference.Key);
    }

    private void OnLinkSession(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: TodoPickerEntry { Session: { } session } }) LinkRequested?.Invoke(session);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            args.Handled = true;
            CloseRequested?.Invoke();
        }
        else if (args.Key is Key.Up or Key.Down && FocusedRow() is { } row)
        {
            args.Handled = true;
            RestoreRow(null, row.Index + (args.Key == Key.Down ? 1 : -1), row.Unlink);
        }
    }
}

internal sealed record TodoPickerEntry(string ProjectHeading, TodoSessionReference? Session)
{
    public bool IsHeading => Session is null;
    public string AddHint => $"关联会话 · {ProjectHeading} · {Session?.Title}";
}

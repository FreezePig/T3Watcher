using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Glyph = System.Windows.Shapes.Path;

namespace T3Watcher;

internal sealed partial class TodoBoard : UserControl
{
    private static readonly Geometry Checkmark = FrozenGeometry("M3,8 L6.5,11.5 L13,5");
    private static readonly Geometry OpenCircle = FrozenGeometry("M8,2 A6,6 0 1 1 7.99,2 Z");
    private static readonly Geometry Trash = FrozenGeometry("M2,4 H14 M6,4 V2 H10 V4 M4,4 L5,14 H11 L12,4 M7,7 V11 M9,7 V11");
    private readonly Dictionary<Guid, Card> cards = [];
    private readonly TextBox editField = new();
    private readonly Border editor;
    private IReadOnlyDictionary<TodoProjectKey, TodoProjectReference> directory = new Dictionary<TodoProjectKey, TodoProjectReference>();
    private TodoItem? editBase;
    private bool mutationPending;
    private string? storeNotice;
    private string? inputNotice;

    internal Func<string, Task<bool>>? CreateRequested { get; set; }
    internal Func<TodoItem, string, Task<bool>>? EditRequested { get; set; }
    internal Func<TodoItem, bool, Task<bool>>? CompleteRequested { get; set; }
    internal Func<TodoItem, Task<bool>>? DeleteRequested { get; set; }
    internal Action<Guid>? SelectRequested { get; set; }
    internal Action? ReloadRequested { get; set; }
    internal ContentControl InlineHost => InlinePane;

    public TodoBoard()
    {
        InitializeComponent();
        editor = BuildEditor();
        CreateButton.Click += async (_, _) => await CreateAsync();
        ReloadButton.Click += (_, _) => ReloadRequested?.Invoke();
        CreateField.TextChanged += (_, _) => SetInputNotice(null);
        editField.TextChanged += (_, _) => SetInputNotice(null);
        SubmitOnEnter(CreateField, CreateAsync);
        SubmitOnEnter(editField, SaveEditAsync);
        SetData([], null, []);
    }

    internal void SetNotice(string? message)
    {
        storeNotice = message;
        UpdateNotice();
    }

    internal void SetData(IReadOnlyList<TodoItem> items, Guid? selectedId, IReadOnlyList<TodoProjectReference> projects)
    {
        directory = projects.DistinctBy(project => project.Key).ToDictionary(project => project.Key);
        var pending = new List<Border>();
        var completed = new List<Border>();
        var currentIds = new HashSet<Guid>();
        foreach (var item in items.OrderBy(item => item.CompletedAt.HasValue)
                     .ThenByDescending(item => item.CompletedAt ?? item.CreatedAt)
                     .ThenByDescending(item => item.CreatedAt).ThenBy(item => item.Id))
        {
            currentIds.Add(item.Id);
            if (!cards.TryGetValue(item.Id, out var card)) cards.Add(item.Id, card = BuildCard(item.Id));
            UpdateCard(card, item, item.Id == selectedId);
            (item.CompletedAt.HasValue ? completed : pending).Add(card.Surface);
        }

        SyncCards(PendingCards, pending);
        SyncCards(CompletedCards, completed);
        foreach (var removed in cards.Keys.Where(id => !currentIds.Contains(id)).ToArray())
        {
            if (editBase?.Id == removed) CloseEditor(restoreFocus: false);
            cards.Remove(removed);
        }
        PendingCount.Text = pending.Count.ToString(CultureInfo.CurrentCulture);
        CompletedCount.Text = completed.Count.ToString(CultureInfo.CurrentCulture);
        PendingEmpty.Visibility = pending.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CompletedGroup.Visibility = completed.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        if (editBase is { } original && cards.TryGetValue(original.Id, out var edited) && edited.Item.Title == original.Title)
            editBase = edited.Item;
    }

    // Acknowledge concurrent edits only after the user reloads, retaining the draft text.
    internal void AcceptReload()
    {
        if (editBase is { } original && cards.TryGetValue(original.Id, out var card))
            editBase = card.Item;
    }

    internal void FocusTask(Guid? id)
    {
        if (!IsVisible) return;
        if (id is { } key && cards.TryGetValue(key, out var card) && card.TitleButton.IsVisible)
        {
            card.TitleButton.BringIntoView();
            card.TitleButton.Focus();
        }
        else CreateField.Focus();
    }

    internal bool CancelEdit()
    {
        if (editBase is null) return false;
        if (!mutationPending) CloseEditor(restoreFocus: true);
        return true;
    }

    private Card BuildCard(Guid id)
    {
        var frame = new Border { Margin = new Thickness(0, 0, 0, 7), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        var layer = new Grid();
        var fill = new Border { CornerRadius = new CornerRadius(8), Opacity = .78, IsHitTestVisible = false };
        fill.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
        layer.Children.Add(fill);

        var selection = new Border
        {
            Width = 2, CornerRadius = new CornerRadius(1), HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(2, 9, 0, 9), IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        };
        selection.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        layer.Children.Add(selection);

        var body = new Grid { Margin = new Thickness(7, 1, 7, 1), MinHeight = 43 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(27) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        layer.Children.Add(body);
        frame.Child = layer;

        var circle = new Ellipse { Width = 16, Height = 16, StrokeThickness = 1.2 };
        var check = Icon(Checkmark, "CanvasBrush");
        check.Width = check.Height = 9;
        var completionGlyph = new Grid { Width = 16, Height = 16 };
        completionGlyph.Children.Add(circle);
        completionGlyph.Children.Add(check);
        var complete = ActionButton(completionGlyph);
        CompactCardAction(complete);
        complete.Click += async (_, _) => await CompleteAsync(id);
        body.Children.Add(complete);

        var titleStyle = new Style(typeof(TextBlock));
        var hoverTitle = new DataTrigger { Binding = new Binding(nameof(IsMouseOver)) { Source = frame }, Value = true };
        hoverTitle.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("AccentBrush")));
        titleStyle.Triggers.Add(hoverTitle);
        var title = new TextBlock
        {
            Style = titleStyle,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var select = new Button { Content = title, Style = (Style)Resources["TodoTitle"] };
        select.MinHeight = 25;
        select.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        select.Padding = new Thickness(7, 3, 5, 3);
        select.Click += (_, _) => SelectRequested?.Invoke(id);

        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        var heading = new Grid();
        heading.Children.Add(select);
        heading.Children.Add(host);
        var projects = new WrapPanel { Margin = new Thickness(7, 1, 4, 0) };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 5, 0, 4) };
        text.Children.Add(heading);
        text.Children.Add(projects);
        Grid.SetColumn(text, 1);
        body.Children.Add(text);

        select.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount != 2 || editBase?.Id == id) return;
            args.Handled = true;
            BeginEdit(id);
        };
        // Buttons handle their own clicks. The frame handles presses on labels and empty space.
        frame.MouseLeftButtonDown += (_, args) =>
        {
            if (editBase?.Id == id || args.ClickCount != 1 || !frame.CaptureMouse()) return;
            args.Handled = true;
        };
        frame.MouseLeftButtonUp += (_, args) =>
        {
            if (!frame.IsMouseCaptured) return;
            bool activate = editBase?.Id != id && new Rect(frame.RenderSize).Contains(args.GetPosition(frame));
            frame.ReleaseMouseCapture();
            args.Handled = true;
            if (!activate) return;
            select.Focus();
            SelectRequested?.Invoke(id);
        };
        body.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.F2) return;
            args.Handled = true;
            BeginEdit(id);
        };

        frame.ContextMenu = BuildTaskMenu(id);
        return new Card(frame, fill, selection, complete, circle, check, select, title, projects, host);
    }

    private void UpdateCard(Card card, TodoItem item, bool selected)
    {
        bool completed = item.CompletedAt.HasValue;
        if (card.Item is null || card.Item.Title != item.Title || card.Item.CompletedAt.HasValue != completed)
        {
            card.Title.Text = item.Title;
            card.Title.TextDecorations = completed ? TextDecorations.Strikethrough : null;
            card.TitleButton.SetResourceReference(Control.ForegroundProperty, completed ? "MutedBrush" : "TextBrush");
            Describe(card.TitleButton, item.Title);
            AutomationProperties.SetHelpText(card.TitleButton, "双击或按 F2 修改名称");
            Describe(card.Complete, $"{(completed ? "恢复待办" : "完成待办")} {item.Title}");
            card.Circle.SetResourceReference(Shape.StrokeProperty, completed ? "AccentBrush" : "MutedBrush");
            if (completed) card.Circle.SetResourceReference(Shape.FillProperty, "AccentBrush");
            else card.Circle.Fill = Brushes.Transparent;
            card.Check.Visibility = completed ? Visibility.Visible : Visibility.Collapsed;
        }

        if (card.Selected != selected)
        {
            card.Selected = selected;
            card.Fill.SetResourceReference(Border.BackgroundProperty, selected ? "AccentSurfaceBrush" : "PanelBrush");
            card.Fill.Opacity = selected ? .9 : .78;
            card.Selection.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }

        var projects = ResolveProjects(item.Projects.Concat(SessionProjects(item)));
        if (!card.ProjectLabels.SequenceEqual(projects))
        {
            card.ProjectLabels = projects;
            card.Projects.Children.Clear();
            foreach (var project in projects)
            {
                var text = Text(project.Name, "MutedBrush", 11);
                text.MaxWidth = 130;
                text.Margin = new Thickness(0, 0, 10, 2);
                text.ToolTip = $"{project.Name} · {project.Key.EnvironmentId}";
                card.Projects.Children.Add(text);
            }
        }
        card.Projects.Visibility = projects.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        card.Item = item;
    }

    private static void SyncCards(Panel target, IReadOnlyList<Border> desired)
    {
        var keep = desired.ToHashSet();
        for (int index = target.Children.Count - 1; index >= 0; index--)
            if (target.Children[index] is Border border && !keep.Contains(border)) target.Children.RemoveAt(index);

        for (int index = 0; index < desired.Count; index++)
        {
            var card = desired[index];
            if (index < target.Children.Count && ReferenceEquals(target.Children[index], card)) continue;
            if (VisualTreeHelper.GetParent(card) is Panel oldParent) oldParent.Children.Remove(card);
            target.Children.Insert(index, card);
        }
    }

    private Border BuildEditor()
    {
        editField.Style = (Style)Resources["TodoField"];
        editField.Padding = new Thickness(2, 3, 4, 3);
        AutomationProperties.SetName(editField, "编辑待办标题");
        var save = ActionButton(Icon(Checkmark, "AccentBrush"));
        CompactCardAction(save);
        Describe(save, "保存名称");
        save.Click += async (_, _) => await SaveEditAsync();
        var input = new DockPanel();
        DockPanel.SetDock(save, Dock.Right);
        input.Children.Add(save);
        input.Children.Add(editField);
        return new Border
        {
            Style = (Style)Resources["TodoFieldFrame"],
            Background = Brushes.Transparent,
            Child = input,
            Margin = new Thickness(2, 0, 0, 2),
        };
    }

    private void BeginEdit(Guid id)
    {
        if (mutationPending || !cards.TryGetValue(id, out var card)) return;
        if (editBase?.Id != id)
        {
            CloseEditor(restoreFocus: false);
            editBase = card.Item;
            editField.Text = card.Item.Title;
            card.TitleButton.Visibility = Visibility.Collapsed;
            card.EditorHost.Content = editor;
            card.EditorHost.Visibility = Visibility.Visible;
        }
        editField.BringIntoView();
        editField.Focus();
        editField.SelectAll();
    }

    private void CloseEditor(bool restoreFocus)
    {
        if (editBase is not { } current) return;
        editBase = null;
        if (cards.TryGetValue(current.Id, out var card))
        {
            card.EditorHost.Content = null;
            card.EditorHost.Visibility = Visibility.Collapsed;
            card.TitleButton.Visibility = Visibility.Visible;
        }
        SetInputNotice(null);
        if (restoreFocus) FocusTask(current.Id);
    }

    private ContextMenu BuildTaskMenu(Guid id)
    {
        var menu = new ContextMenu { MinWidth = 142, FontSize = 13 };
        menu.SetResourceReference(StyleProperty, "ReviewContextMenu");
        var complete = MenuAction("已完成", Checkmark, "AccentBrush");
        var restore = MenuAction("未完成", OpenCircle, "MutedBrush");
        var delete = MenuAction("删除", Trash, "FailureBrush");
        delete.SetResourceReference(Control.ForegroundProperty, "FailureBrush");
        delete.Margin = new Thickness(0, 3, 0, 0);
        complete.Click += async (_, _) => await CompleteAsync(id, true);
        restore.Click += async (_, _) => await CompleteAsync(id, false);
        delete.Click += async (_, _) => await DeleteAsync(id);
        menu.Items.Add(complete);
        menu.Items.Add(restore);
        menu.Items.Add(delete);
        menu.Opened += (_, _) =>
        {
            bool available = cards.ContainsKey(id) && !mutationPending;
            bool completed = cards.GetValueOrDefault(id)?.Item.CompletedAt is not null;
            complete.IsEnabled = available && CompleteRequested is not null && !completed;
            restore.IsEnabled = available && CompleteRequested is not null && completed;
            delete.IsEnabled = available && DeleteRequested is not null;
        };
        return menu;
    }

    private static MenuItem MenuAction(string title, Geometry geometry, string brush)
    {
        var item = new MenuItem { Header = title, Icon = Icon(geometry, brush) };
        item.SetResourceReference(StyleProperty, "ReviewMenuItem");
        return item;
    }

    private static IEnumerable<TodoProjectReference> SessionProjects(TodoItem item) =>
        item.Sessions.Select(session => session.Project).OfType<TodoProjectReference>();

    private IReadOnlyList<TodoProjectReference> ResolveProjects(IEnumerable<TodoProjectReference> projects) =>
        projects.DistinctBy(project => project.Key).Select(project => directory.GetValueOrDefault(project.Key) ?? project)
            .OrderBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(project => project.Key.EnvironmentId, StringComparer.Ordinal)
            .ThenBy(project => project.Key.ProjectId, StringComparer.Ordinal).ToArray();

    private async Task CreateAsync()
    {
        if (mutationPending || CreateRequested is not { } create || Validate(CreateField) is not { } title) return;
        var input = CreateField.Text;
        if (await Mutate(() => create(title)) && CreateField.Text == input) CreateField.Clear();
        if (IsVisible && (CreateButton.IsKeyboardFocusWithin || CreateField.IsKeyboardFocusWithin)) CreateField.Focus();
    }

    private async Task SaveEditAsync()
    {
        if (mutationPending || editBase is not { } original || EditRequested is not { } edit || Validate(editField) is not { } title) return;
        bool saved;
        editor.IsEnabled = false;
        try { saved = await Mutate(() => edit(original, title)); }
        finally { editor.IsEnabled = true; }
        if (saved && editBase?.Id == original.Id) CloseEditor(restoreFocus: true);
    }

    private async Task CompleteAsync(Guid id, bool? requested = null)
    {
        if (mutationPending || CompleteRequested is not { } complete || !cards.TryGetValue(id, out var card)) return;
        var item = card.Item;
        var addingCompletion = requested ?? !item.CompletedAt.HasValue;
        if (item.CompletedAt.HasValue == addingCompletion) return;
        var previous = VisualTreeHelper.GetParent(card.Surface) as Panel;
        int index = previous?.Children.IndexOf(card.Surface) ?? -1;
        bool wasFocused = card.Complete.IsKeyboardFocused;
        if (!await Mutate(() => complete(item, addingCompletion)) || !IsVisible)
            return;
        if (requested.HasValue)
        {
            if (card.TitleButton.IsVisible) FocusTask(id);
            else FocusNearby(previous, index);
            return;
        }
        if (!wasFocused) return;
        if (Keyboard.FocusedElement is UIElement { IsVisible: true } targetElement &&
            !ReferenceEquals(targetElement, card.Complete) && !ReferenceEquals(targetElement, Window.GetWindow(this)))
            return;
        if (card.Complete.IsVisible) { card.Complete.Focus(); return; }
        FocusNearby(previous, index);
    }

    private async Task DeleteAsync(Guid id)
    {
        if (mutationPending || DeleteRequested is not { } delete || !cards.TryGetValue(id, out var card)) return;
        var panel = VisualTreeHelper.GetParent(card.Surface) as Panel;
        int index = panel?.Children.IndexOf(card.Surface) ?? -1;
        if (await Mutate(() => delete(card.Item))) FocusNearby(panel, index);
    }

    private void FocusNearby(Panel? panel, int index)
    {
        var nearby = panel is { IsVisible: true } && index >= 0 && panel.Children.Count > 0
            ? panel.Children[Math.Min(index, panel.Children.Count - 1)] : null;
        FocusTask(cards.Values.FirstOrDefault(card => ReferenceEquals(card.Surface, nearby))?.Item.Id);
    }

    private async Task<bool> Mutate(Func<Task<bool>> action)
    {
        mutationPending = true;
        try { return await action(); }
        finally { mutationPending = false; }
    }

    private string? Validate(TextBox field)
    {
        try
        {
            var title = TodoStore.ValidateTitle(field.Text);
            SetInputNotice(null);
            return title;
        }
        catch (ArgumentException error)
        {
            SetInputNotice(error.Message);
            field.Focus();
            return null;
        }
    }

    private void SetInputNotice(string? message)
    {
        if (inputNotice == message) return;
        inputNotice = message;
        UpdateNotice();
    }

    private void UpdateNotice()
    {
        var message = inputNotice ?? storeNotice;
        if (NoticeText.Text != message && message is not null)
        {
            NoticeText.Text = message;
            if (System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(NoticeText) is { } peer)
                peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }
        NoticeRow.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        ReloadButton.Visibility = storeNotice is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private Button ActionButton(object content) => new() { Content = content, Style = (Style)Resources["TodoAction"] };

    private static void CompactCardAction(Button button)
    {
        button.Width = button.Height = 27;
        button.MinHeight = 0;
        button.Padding = new Thickness(0);
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.VerticalAlignment = VerticalAlignment.Center;
    }

    private static TextBlock Text(string value, string brush, int size)
    {
        var text = new TextBlock { Text = value, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
        text.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return text;
    }

    private static void Describe(Button button, string name)
    {
        button.ToolTip = name;
        AutomationProperties.SetName(button, name);
    }

    private static Glyph Icon(Geometry geometry, string brush)
    {
        var glyph = new Glyph
        {
            Data = geometry, Width = 14, Height = 14, Stretch = Stretch.Uniform,
            StrokeThickness = 1.35, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        glyph.SetResourceReference(Shape.StrokeProperty, brush);
        return glyph;
    }

    private static Geometry FrozenGeometry(string path)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }

    private static void SubmitOnEnter(TextBox field, Func<Task> submit)
    {
        bool composing = false;
        TextCompositionManager.AddPreviewTextInputStartHandler(field, (_, _) => composing = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(field, (_, _) => composing = true);
        TextCompositionManager.AddPreviewTextInputHandler(field, (_, _) => composing = false);
        field.LostKeyboardFocus += (_, _) => composing = false;
        field.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || composing) return;
            args.Handled = true;
            await submit();
        };
    }

    private sealed record Card(Border Surface, Border Fill, Border Selection, Button Complete, Ellipse Circle,
        Glyph Check, Button TitleButton, TextBlock Title, WrapPanel Projects, ContentControl EditorHost)
    {
        public TodoItem Item { get; set; } = null!;
        public bool Selected { get; set; }
        public IReadOnlyList<TodoProjectReference> ProjectLabels { get; set; } = [];
    }
}

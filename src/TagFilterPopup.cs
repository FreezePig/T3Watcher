using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace T3Watcher;

internal sealed class TagFilterPopup(MainWindow owner, MonitorViewModel model)
{
    private Popup? popup;
    private Pane? pane;

    public void Toggle(FrameworkElement anchor)
    {
        if (popup is not null)
        {
            Close();
            return;
        }

        var current = pane = CreatePane();
        var menu = popup = new Popup
        {
            Child = current.Card,
            PlacementTarget = anchor,
            Placement = PlacementMode.Custom,
            CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
            {
                var toolbar = owner.SessionToolbar;
                var right = toolbar.TranslatePoint(new Point(toolbar.ActualWidth, 0), anchor).X;
                var left = right - popupSize.Width;
                return
                [
                    new(new Point(left, targetSize.Height + 6), PopupPrimaryAxis.Horizontal),
                    new(new Point(left, -popupSize.Height - 6), PopupPrimaryAxis.Horizontal),
                ];
            },
            AllowsTransparency = true,
            StaysOpen = false,
        };
        menu.Closed += OnClosed;
        model.TagsChanged += Refresh;
        model.ThemeChanged += Refresh;
        Refresh();
        menu.IsOpen = true;
        owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (ReferenceEquals(popup, menu)) Keyboard.Focus(current.Search);
        }));
        _ = model.RefreshTagsAsync();
    }

    public void Close()
    {
        if (popup is not { } menu) return;
        RestoreFocus(menu);
        Release(menu);
        menu.IsOpen = false;
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        if (sender is not Popup menu) return;
        menu.Closed -= OnClosed;
        RestoreFocus(menu);
        Release(menu);
        menu.Child = null;
        menu.PlacementTarget = null;
    }

    private static void RestoreFocus(Popup menu)
    {
        if (menu.Child is not UIElement { IsKeyboardFocusWithin: true }) return;
        if (menu.PlacementTarget is { IsEnabled: true, IsVisible: true, Focusable: true } target)
            Keyboard.Focus(target);
        else
            Keyboard.ClearFocus();
    }

    private void Release(Popup menu)
    {
        if (!ReferenceEquals(popup, menu)) return;
        model.TagsChanged -= Refresh;
        model.ThemeChanged -= Refresh;
        popup = null;
        pane = null;
    }

    private void Dismiss()
    {
        var target = popup?.PlacementTarget;
        Close();
        if (target is { IsEnabled: true, IsVisible: true }) Keyboard.Focus(target);
    }

    private void Apply()
    {
        if (pane is { } current) model.SetTagFilter(current.Draft);
        Dismiss();
    }

    private Pane CreatePane()
    {
        var card = new Border
        {
            Width = 294,
            Padding = new Thickness(12),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };
        card.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);
        var body = new StackPanel();
        card.Child = body;

        var title = Text("按标签筛选", "TextBrush", 14);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(1, 0, 0, 9);
        body.Children.Add(title);

        var search = new TextBox { MinHeight = 30, Margin = new Thickness(0, 0, 0, 6) };
        search.Style = (Style)owner.FindResource("EndpointField");
        AutomationProperties.SetName(search, "搜索标签");
        TagSearchField.SetPlaceholder(search, "搜索标签");
        body.Children.Add(search);

        var choices = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = choices, MaxHeight = 165,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        scroll.Style = (Style)owner.FindResource("ThreadListScroll");
        body.Children.Add(scroll);
        var empty = Text("", "MutedBrush");
        empty.Margin = new Thickness(5, 8, 0, 8);
        body.Children.Add(empty);

        var error = Text("", "FailureBrush", 11);
        error.TextWrapping = TextWrapping.Wrap;
        error.Margin = new Thickness(1, 5, 0, 0);
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        body.Children.Add(error);

        var summary = Text("", "MutedBrush", 11);
        summary.Margin = new Thickness(1, 0, 0, 0);
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 9, 0, 0) };
        var clear = ActionButton("清空", "清空已勾选的标签");
        var cancel = ActionButton("取消", "取消标签筛选");
        var apply = ActionButton("应用", "应用标签筛选");
        apply.SetResourceReference(Control.BackgroundProperty, "AccentSurfaceBrush");
        clear.Margin = new Thickness(0, 0, 5, 0);
        cancel.Margin = new Thickness(0, 0, 5, 0);
        DockPanel.SetDock(apply, Dock.Right);
        DockPanel.SetDock(cancel, Dock.Right);
        footer.Children.Add(clear);
        footer.Children.Add(apply);
        footer.Children.Add(cancel);
        footer.Children.Add(summary);
        body.Children.Add(footer);

        var state = new Pane(card, search, choices, empty, error, summary, clear, model.SelectedTags.ToHashSet());
        search.TextChanged += (_, _) => Refresh();
        clear.Click += (_, _) =>
        {
            state.Draft.Clear();
            foreach (var choice in choices.Children.OfType<CheckBox>()) choice.IsChecked = false;
            UpdateSummary(state);
        };
        apply.Click += (_, _) => Apply();
        cancel.Click += (_, _) => Dismiss();
        card.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) Dismiss();
            else if (args.Key == Key.Enter && search.IsKeyboardFocused) Apply();
            else return;
            args.Handled = true;
        };
        return state;
    }

    private void Refresh(object? sender = null, EventArgs? args = null)
    {
        if (pane is not { } state) return;
        var tags = model.Tags.Definitions;
        state.Draft.IntersectWith(tags.Select(tag => tag.Id));
        string query = state.Search.Text.Trim();
        var results = tags.Where(tag => tag.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(tag => tag.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(tag => new Choice(tag, TagPalette.Hex(tag.Color, model.IsDarkTheme), model.CountTagMatches(tag.Id)))
            .ToArray();
        if (!state.VisibleChoices.SequenceEqual(results))
        {
            state.VisibleChoices = results;
            state.Choices.Children.Clear();
            foreach (var choice in results) state.Choices.Children.Add(CheckBoxFor(state, choice));
        }

        state.Empty.Visibility = results.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        state.Empty.Text = tags.Count == 0 ? "还没有标签" : "没有匹配的标签";
        state.Error.Text = model.TagLoadError ?? "";
        state.Error.Visibility = model.TagLoadError is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateSummary(state);
    }

    private CheckBox CheckBoxFor(Pane state, Choice choice)
    {
        var label = new DockPanel();
        var count = Text(choice.Matches.ToString(), "MutedBrush", 11);
        count.Margin = new Thickness(6, 0, 2, 0);
        DockPanel.SetDock(count, Dock.Right);
        label.Children.Add(count);
        var swatch = new Ellipse
        {
            Width = 9, Height = 9, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(choice.Color)),
        };
        label.Children.Add(swatch);
        var name = Text(choice.Tag.Name, "TextBrush");
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        label.Children.Add(name);
        var checkBox = new CheckBox
        {
            Style = (Style)owner.FindResource("TagFilterChoice"),
            Content = label,
            IsChecked = state.Draft.Contains(choice.Tag.Id),
        };
        AutomationProperties.SetName(checkBox, choice.Tag.Name);
        AutomationProperties.SetHelpText(checkBox, $"{choice.Matches} 条会话");
        checkBox.Checked += (_, _) =>
        {
            state.Draft.Add(choice.Tag.Id);
            UpdateSummary(state);
        };
        checkBox.Unchecked += (_, _) =>
        {
            state.Draft.Remove(choice.Tag.Id);
            UpdateSummary(state);
        };
        return checkBox;
    }

    private static void UpdateSummary(Pane state)
    {
        state.Summary.Text = state.Draft.Count == 0 ? "显示全部会话" : $"已勾选 {state.Draft.Count} 项";
        state.Clear.IsEnabled = state.Draft.Count != 0;
    }

    private Button ActionButton(string text, string accessible)
    {
        var button = new Button
        {
            Content = text,
            Style = (Style)owner.FindResource("ToolbarControl"),
            Padding = new Thickness(8, 3, 8, 3),
            MinHeight = 26,
            FontSize = 12,
        };
        AutomationProperties.SetName(button, accessible);
        return button;
    }

    private static TextBlock Text(string text, string brush, double size = 12)
    {
        var block = new TextBlock { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center };
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }

    private sealed record Choice(TagDefinition Tag, string Color, int Matches);

    private sealed record Pane(Border Card, TextBox Search, StackPanel Choices, TextBlock Empty,
        TextBlock Error, TextBlock Summary, Button Clear, HashSet<Guid> Draft)
    {
        public Choice[] VisibleChoices { get; set; } = [];
    }
}

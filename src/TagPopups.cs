using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace T3Watcher;

internal sealed class TagPopups(MainWindow owner, MonitorViewModel model)
{
    private const double Width = 350;
    private const double Height = 344;
    private static readonly (string? Key, string Name)[] Colors =
        [(null, "无色"), ("blue", "蓝色"), ("purple", "紫色"), ("green", "绿色"), ("orange", "橙色"),
         ("pink", "粉色"), ("teal", "青色"), ("gray", "灰色")];

    private Popup? popup;
    private Border? card;
    private FrameworkElement? anchor;
    private Point anchorCenter;
    private Point anchorBottom;
    private Pane? pane;

    internal void OpenManager(FrameworkElement target) => Open(target, null, null);

    internal void OpenSession(FrameworkElement target, ThreadRow row, int slotIndex)
    {
        if (slotIndex is >= 0 and < TagStore.MaxSessionTags && model.GetSessionTagKey(row) is { } key)
            Open(target, key, row.Title, slotIndex);
    }

    internal void Close()
    {
        if (popup is not { } surface) return;
        Release(surface);
        surface.IsOpen = false;
    }

    private void Open(FrameworkElement target, SessionTagKey? key, string? title, int slotIndex = 0)
    {
        Close();
        anchor = target;
        anchorCenter = target.TranslatePoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2), owner);
        anchorBottom = target.TranslatePoint(new Point(target.ActualWidth, target.ActualHeight), owner);
        var shell = new Border
        {
            Padding = new Thickness(12),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        shell.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
        shell.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        KeyboardNavigation.SetTabNavigation(shell, KeyboardNavigationMode.Cycle);
        shell.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            if (pane is { Editor.Visibility: Visibility.Visible } current && !current.Busy)
                HideEditor(current);
            else Dismiss();
        };
        card = shell;

        var surface = new Popup
        {
            Child = shell,
            AllowsTransparency = true,
            Placement = PlacementMode.RelativePoint,
            PlacementTarget = owner,
            StaysOpen = false
        };
        surface.Closed += (_, _) => Release(surface);
        popup = surface;
        model.TagsChanged += TagsChanged;
        owner.SizeChanged += Reposition;
        owner.LocationChanged += Reposition;
        model.ThemeChanged += OnThemeChanged;
        Display(key, title, slotIndex);
        Reposition();
        surface.IsOpen = true;
        if (pane is { } current) Focus(current, (Control?)current.Search ?? current.StartFocus);
        _ = model.RefreshTagsAsync();
    }

    private void Release(Popup surface)
    {
        if (!ReferenceEquals(popup, surface)) return;
        model.TagsChanged -= TagsChanged;
        owner.SizeChanged -= Reposition;
        owner.LocationChanged -= Reposition;
        model.ThemeChanged -= OnThemeChanged;
        popup = null;
        card = null;
        pane = null;
        anchor = null;
    }

    private void Dismiss()
    {
        var target = anchor;
        Close();
        if (target is { IsVisible: true, IsEnabled: true, Focusable: true })
            Keyboard.Focus(target);
    }

    private void Reposition(object? sender = null, EventArgs? args = null)
    {
        if (popup is null || card is null) return;
        card.Width = Math.Min(Width, Math.Max(240, owner.ActualWidth - 16));
        card.Height = Math.Min(Height, Math.Max(200, owner.ActualHeight - 52));
        popup.HorizontalOffset = Math.Clamp(anchorBottom.X - card.Width, 8, Math.Max(8, owner.ActualWidth - card.Width - 8));
        double below = anchorBottom.Y + 5;
        double above = anchorCenter.Y - card.Height - 18;
        double top = below + card.Height <= owner.ActualHeight - 8 ? below : above;
        popup.VerticalOffset = Math.Clamp(top, 38, Math.Max(38, owner.ActualHeight - card.Height - 8));
    }

    private void Display(SessionTagKey? key, string? title, int slotIndex)
    {
        if (card is null) return;
        var layout = new DockPanel();
        var heading = Heading("标签管理", 15);
        var close = Button("×", Dismiss, "关闭标签");
        close.Width = 27;
        close.FontSize = 16;
        close.Padding = new Thickness(0);
        close.SetResourceReference(Control.ForegroundProperty, "MutedBrush");
        AddDocked(layout, SideBySide(heading, close, margin: new Thickness(0, 0, 0, 8)), Dock.Top);

        var status = Text("", muted: true, wrap: true);
        status.Margin = new Thickness(2, 7, 2, 0);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AddDocked(layout, status, Dock.Bottom);

        var body = new Grid();
        layout.Children.Add(body);
        var count = Text("", size: 11, muted: true);
        var rows = new StackPanel();
        var editor = new ContentControl
        {
            Visibility = Visibility.Collapsed,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var state = new Pane(key, slotIndex, body, rows, editor, status, count, heading) { StartFocus = close };
        pane = state;
        card.Child = layout;

        var browser = state.Browser;
        body.Children.Add(browser);
        body.Children.Add(editor);
        if (!state.IsSession)
        {
            var create = Button("＋ 新建标签", () => EditTag(state, null), "新建标签", "AccentSurfaceBrush");
            state.StartFocus = create;
            state.Create = create;
            AddDocked(browser, SideBySide(count, create, margin: new Thickness(6, 0, 0, 5)), Dock.Top);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(title))
            {
                var session = Text(title, muted: true);
                session.ToolTip = title;
                session.Margin = new Thickness(2, 0, 2, 6);
                AddDocked(browser, session, Dock.Top);
            }
            var clear = Button("清除筛选", () => { model.ClearTagFilter(); Refresh(state); });
            state.Clear = clear;
            AddDocked(browser, SideBySide(count, clear, margin: new Thickness(2, 0, 0, 5)), Dock.Top);
            var currentSlot = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            state.CurrentSlot = currentSlot;
            AddDocked(browser, currentSlot, Dock.Top);
            var search = Search(state, "搜索已有标签");
            search.Margin = new Thickness(0, 0, 0, 3);
            AddDocked(browser, search, Dock.Top);
        }

        browser.Children.Add(Scroll(rows));
        Refresh(state, force: true);
    }

    private void TagsChanged(object? sender, EventArgs args)
    {
        if (pane is { } state) Refresh(state);
    }

    private void OnThemeChanged(object? sender, EventArgs args)
    {
        if (pane is not { } state) return;
        Refresh(state, force: true);
        var editorContents = LogicalDescendants(state.Editor).ToArray();
        foreach (var swatch in editorContents.OfType<Ellipse>())
            PaintSwatch(swatch, swatch.Tag as string);
        foreach (var picker in editorContents.OfType<ColorPicker>())
            picker.RefreshTheme();
    }

    private void Refresh(Pane state, bool force = false)
    {
        if (!ReferenceEquals(pane, state)) return;
        var catalog = model.Tags;
        var query = state.Search?.Text.Trim() ?? "";
        var assigned = state.Key is { } key ? catalog.TagsFor(key).ToHashSet() : [];
        if (state.Key is { } session)
        {
            var current = catalog.TagAt(session, state.SlotIndex) is Guid id
                ? catalog.Definitions.FirstOrDefault(tag => tag.Id == id) : null;
            state.Heading.Text = current is null ? "添加标签" : "更换标签";
            state.Count.Text = $"标签位 {state.SlotIndex + 1} / {TagStore.MaxSessionTags}";
            state.Clear!.Visibility = !model.MatchesTags(session) ? Visibility.Visible : Visibility.Collapsed;
            if (force || current != state.SlotTag)
            {
                state.SlotTag = current;
                var slot = state.CurrentSlot!;
                slot.Visibility = current is null ? Visibility.Collapsed : Visibility.Visible;
                Rebuild(slot, () =>
                {
                    if (current is null) return;
                    var remove = Button("移除", async () => await SetSlot(state, null), $"移除标签 {current.Name}");
                    remove.MinHeight = 25;
                    remove.Tag = (current.Id, "remove");
                    var row = new Border
                    {
                        Child = SideBySide(TagText(current), remove), CornerRadius = new CornerRadius(7),
                        Padding = new Thickness(8, 3, 4, 3)
                    };
                    row.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
                    slot.Children.Add(row);
                });
            }
        }
        else
        {
            state.Count.Text = $"已定义 {catalog.Definitions.Count} / {TagStore.MaxTags}";
            state.Create!.IsEnabled = catalog.Definitions.Count < TagStore.MaxTags;
        }

        var options = catalog.Definitions
            .Where(tag => !state.IsSession ||
                !assigned.Contains(tag.Id) && tag.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(tag => tag.Color is not null)
            .ThenBy(tag => tag.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(tag => new RowOption(tag, catalog.Usage(tag.Id), state.Expanded == tag.Id, state.SlotTag is not null))
            .ToArray();

        if (force || !options.SequenceEqual(state.Options))
        {
            state.Options = options;
            Rebuild(state.Rows, () =>
            {
                if (options.Length == 0)
                {
                    string empty = catalog.Definitions.Count == 0
                        ? state.IsSession ? "请先在标题栏的标签管理中新建标签" : "还没有标签"
                        : state.IsSession && assigned.Count == catalog.Definitions.Count
                            ? "没有其他可用的标签" : "没有匹配的标签";
                    var message = Text(empty, muted: true, wrap: true);
                    message.Margin = new Thickness(7, 8, 7, 1);
                    state.Rows.Children.Add(message);
                }
                foreach (var option in options) state.Rows.Children.Add(OptionRow(state, option));
            });
        }
        var status = state.Feedback ?? model.TagLoadError ?? (!state.IsSession && state.Create!.IsEnabled == false
            ? "已达到标签总数上限" : null);
        state.Status.Text = status ?? "";
        state.Status.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        state.Status.SetResourceReference(TextBlock.ForegroundProperty,
            (state.Feedback is not null ? state.FeedbackIsError : model.TagLoadError is not null)
                ? "FailureBrush" : "MutedBrush");
    }

    private FrameworkElement OptionRow(Pane state, RowOption option)
    {
        var tag = option.Tag;
        if (state.IsSession)
        {
            var tail = Text(option.ReplacesSlot ? "↔" : "+", size: 15, muted: true);
            tail.TextAlignment = TextAlignment.Right;
            tail.MinWidth = 22;
            var content = SideBySide(TagText(tag), tail);
            var button = Button(content, async () => await SetSlot(state, tag.Id),
                option.ReplacesSlot ? $"更换为标签 {tag.Name}" : $"添加标签 {tag.Name}");
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Tag = (tag.Id, "choose");
            button.ToolTip = tag.Name;
            return button;
        }

        var details = Text($"{option.Matches} 条   {(option.Expanded ? "⌃" : "⋯")}", 11, muted: true);
        var more = Button(SideBySide(TagText(tag), details), () =>
        {
            state.Expanded = state.Expanded == tag.Id ? null : tag.Id;
            Refresh(state);
        }, $"管理标签 {tag.Name}");
        more.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetHelpText(more, $"已用于 {option.Matches} 条会话");
        more.Tag = (tag.Id, "more");
        more.ToolTip = $"{tag.Name} · {option.Matches} 条会话";
        if (!option.Expanded) return more;
        more.SetResourceReference(Control.BackgroundProperty, "AccentSurfaceBrush");
        var row = new StackPanel();
        row.Children.Add(more);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(5, 3, 3, 3) };
        var rename = Button("重命名", () => EditTag(state, tag));
        rename.Tag = (tag.Id, "rename");
        var recolor = Button("更改颜色", () => EditTag(state, tag, recolor: true));
        recolor.Tag = (tag.Id, "recolor");
        var delete = Button("删除", () => ConfirmDelete(state, tag));
        delete.Tag = (tag.Id, "delete");
        delete.SetResourceReference(Control.ForegroundProperty, "FailureBrush");
        foreach (var command in new[] { rename, recolor, delete })
        {
            command.Margin = new Thickness(0, 0, 4, 0);
            commands.Children.Add(command);
        }
        row.Children.Add(commands);
        var surface = new Border { Child = row, CornerRadius = new CornerRadius(8) };
        surface.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        return surface;
    }

    private void EditTag(Pane state, TagDefinition? tag, bool recolor = false)
    {
        var panel = EditorPage(tag is null ? "新建标签" : recolor ? "更改颜色" : "重命名");
        var name = Input("标签名称");
        var nameCount = Text("", size: 11, muted: true);
        name.Text = tag?.Name ?? "";
        var preview = Swatch(tag?.Color, 12);
        if (recolor)
        {
            var tagPreview = DotAndLabel(preview, Text(tag!.Name));
            tagPreview.Margin = new Thickness(6, 0, 6, 12);
            panel.Children.Add(tagPreview);
        }
        else
        {
            panel.Children.Add(SideBySide(Text("标签名称"), nameCount, margin: new Thickness(0, 0, 0, 5)));
            var field = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            name.Padding = new Thickness(25, 3, 7, 3);
            preview.HorizontalAlignment = HorizontalAlignment.Left;
            preview.Margin = new Thickness(8, 0, 0, 0);
            preview.IsHitTestVisible = false;
            field.Children.Add(name);
            field.Children.Add(preview);
            panel.Children.Add(field);
        }
        var picker = tag is null || recolor ? new ColorPicker(this, tag?.Color, preview) : null;
        if (picker is not null) panel.Children.Add(picker);
        var confirm = new ContentControl { Visibility = Visibility.Collapsed };
        panel.Children.Add(confirm);
        var save = Button("保存", background: "AccentSurfaceBrush");
        var buttons = Actions(Button("取消", () => HideEditor(state)), save);
        save.Click += async (_, _) =>
        {
            if (tag is null)
                await Save(state, () => model.CreateTagAsync(name.Text, picker!.Value), () => HideEditor(state));
            else if (recolor)
                await Save(state, () => model.RecolorTagAsync(tag.Id, picker!.Value), () => HideEditor(state));
            else if (model.Tags.FindByName(name.Text) is { } other && other.Id != tag.Id)
            {
                string target = name.Text;
                confirm.Content = Confirmation($"「{other.Name}」已存在。合并后，会话将使用这个标签。",
                    "合并标签", async () => await Save(state,
                        () => model.RenameTagAsync(tag.Id, target, other.Id), () => HideEditor(state)),
                    () =>
                    {
                        confirm.Visibility = Visibility.Collapsed;
                        confirm.Content = null;
                        buttons.Visibility = Visibility.Visible;
                        name.IsEnabled = true;
                        UpdateSave();
                        Focus(state, name);
                    }, out var keepEditing);
                confirm.Visibility = Visibility.Visible;
                buttons.Visibility = Visibility.Collapsed;
                name.IsEnabled = false;
                Focus(state, keepEditing);
                UpdateSave();
            }
            else await Save(state, () => model.RenameTagAsync(tag.Id, name.Text), () => HideEditor(state));
        };
        panel.Children.Add(buttons);
        name.TextChanged += (_, _) => UpdateSave();
        if (picker is not null) picker.SelectionChanged += UpdateSave;
        panel.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || args.OriginalSource is not TextBox || !save.IsEnabled) return;
            args.Handled = true;
            save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        };
        UpdateSave();
        ShowEditor(state, panel);
        Focus(state, recolor ? picker!.HexField : name);

        void UpdateSave()
        {
            int length = TagStore.NameLength(name.Text.Trim());
            nameCount.Text = $"{length} / {TagStore.MaxNameLength} 字";
            nameCount.SetResourceReference(TextBlock.ForegroundProperty,
                length > TagStore.MaxNameLength ? "FailureBrush" : "MutedBrush");
            save.IsEnabled = (picker?.IsValid ?? true) &&
                (recolor || length is > 0 and <= TagStore.MaxNameLength && confirm.Visibility != Visibility.Visible);
        }
    }

    private sealed class ColorPicker : StackPanel
    {
        private readonly TagPopups host;
        private readonly Ellipse preview;
        private readonly (string? Key, Button Control)[] presets;
        private readonly Slider[] channels = new Slider[3];
        private readonly TextBlock[] amounts = new TextBlock[3];
        private bool updating;

        internal ColorPicker(TagPopups host, string? color, Ellipse preview)
        {
            this.host = host;
            this.preview = preview;
            Margin = new Thickness(0, 0, 0, 9);
            HexField = host.Input("自选颜色，格式 #RRGGBB");
            HexField.FontFamily = new FontFamily("Consolas");
            HexField.Width = 97;
            HexField.MinHeight = 26;
            HexField.CharacterCasing = CharacterCasing.Upper;
            HexField.ToolTip = "输入十六进制颜色，如 #4DA0FF";
            Children.Add(SideBySide(Text("颜色"), HexField, margin: new Thickness(0, 0, 0, 5)));

            var swatches = new UniformGrid { Columns = Colors.Length, Margin = new Thickness(0, 0, 0, 5) };
            presets = Colors.Select(option =>
            {
                var choice = host.Button(host.Swatch(option.Key, 13), () => Select(option.Key), option.Name);
                choice.Margin = new Thickness(1, 0, 1, 0);
                choice.MinHeight = 28;
                choice.ToolTip = option.Name;
                swatches.Children.Add(choice);
                return (option.Key, choice);
            }).ToArray();
            Children.Add(swatches);

            string[] names = ["红", "绿", "蓝"];
            for (int index = 0; index < channels.Length; index++)
            {
                var slider = new Slider
                {
                    Maximum = 255, TickFrequency = 1, IsSnapToTickEnabled = true,
                    IsMoveToPointEnabled = true, SmallChange = 1, LargeChange = 16, Margin = new Thickness(8, 0, 0, 0)
                };
                slider.SetResourceReference(FrameworkElement.StyleProperty, "TagRgbSlider");
                AutomationProperties.SetName(slider, names[index] + "色分量");
                channels[index] = slider;
                amounts[index] = Text("0", size: 11, muted: true);
                amounts[index].Width = 28;
                amounts[index].TextAlignment = TextAlignment.Right;
                var row = SideBySide(slider, amounts[index]);
                var label = Text(names[index], size: 11, muted: true);
                label.Width = 20;
                row.Children.Insert(0, label);
                row.MinHeight = 20;
                Children.Add(row);
                slider.ValueChanged += (_, _) =>
                {
                    if (!updating) Select($"#{(byte)channels[0].Value:X2}{(byte)channels[1].Value:X2}{(byte)channels[2].Value:X2}");
                };
            }

            HexField.TextChanged += (_, _) =>
            {
                if (updating) return;
                if (IsValid) Select(HexField.Text, updateField: false);
                else UpdateValidation();
            };
            Select(color);
        }

        internal TextBox HexField { get; }
        internal string? Value { get; private set; }
        internal bool IsValid => TagStore.IsCustomColor(HexField.Text);
        internal event Action? SelectionChanged;

        internal void RefreshTheme()
        {
            if (IsValid) Select(Value);
        }

        private void Select(string? color, bool updateField = true)
        {
            Value = color;
            string rgb = host.ColorHex(color);
            updating = true;
            if (updateField) HexField.Text = rgb;
            var value = (Color)ColorConverter.ConvertFromString(rgb);
            SetChannel(0, value.R, Color.FromRgb(0, value.G, value.B), Color.FromRgb(255, value.G, value.B));
            SetChannel(1, value.G, Color.FromRgb(value.R, 0, value.B), Color.FromRgb(value.R, 255, value.B));
            SetChannel(2, value.B, Color.FromRgb(value.R, value.G, 0), Color.FromRgb(value.R, value.G, 255));
            updating = false;

            preview.Tag = color;
            host.PaintSwatch(preview, color);
            foreach (var (key, control) in presets)
            {
                control.SetResourceReference(Control.BackgroundProperty, key == color ? "AccentSurfaceBrush" : "CanvasBrush");
                control.SetResourceReference(Control.BorderBrushProperty, key == color ? "AccentBrush" : "BorderBrush");
                AutomationProperties.SetHelpText(control, key == color ? "已选颜色" : "");
            }
            UpdateValidation();
        }

        private void SetChannel(int channel, byte value, Color start, Color end)
        {
            channels[channel].Value = value;
            var gradient = new LinearGradientBrush(start, end, 0);
            gradient.Freeze();
            channels[channel].Background = gradient;
            amounts[channel].Text = value.ToString();
        }

        private void UpdateValidation()
        {
            HexField.SetResourceReference(Control.BorderBrushProperty, IsValid ? "BorderBrush" : "FailureBrush");
            AutomationProperties.SetHelpText(HexField, IsValid ? "" : "请输入 #RRGGBB 格式的颜色。");
            SelectionChanged?.Invoke();
        }
    }

    private void ConfirmDelete(Pane state, TagDefinition tag)
    {
        int affected = model.Tags.Usage(tag.Id);
        var page = EditorPage("删除标签");
        page.Children.Add(Confirmation($"删除「{tag.Name}」会解除 {affected} 条会话的标签绑定。",
            "确认删除", async () => await Save(state, () => model.DeleteTagAsync(tag.Id, affected),
                () => HideEditor(state)), () => HideEditor(state), out var cancel, destructive: true));
        ShowEditor(state, page);
        Focus(state, cancel);
    }

    private FrameworkElement Confirmation(string message, string label, Action accept, Action cancel,
        out Button cancelButton, bool destructive = false)
    {
        var block = new StackPanel();
        var text = Text(message, wrap: true);
        text.Margin = new Thickness(0, 0, 0, 10);
        block.Children.Add(text);
        cancelButton = Button("取消", cancel);
        var confirm = Button(label, accept, background: destructive ? "CanvasBrush" : "AccentSurfaceBrush");
        if (destructive) confirm.SetResourceReference(Control.ForegroundProperty, "FailureBrush");
        block.Children.Add(Actions(cancelButton, confirm));
        return block;
    }

    private static StackPanel EditorPage(string title)
    {
        var page = new StackPanel { Margin = new Thickness(2, 4, 2, 0) };
        var heading = Heading(title, 13);
        heading.Margin = new Thickness(0, 0, 0, 12);
        page.Children.Add(heading);
        return page;
    }

    private static StackPanel Actions(Button cancel, Button accept)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        cancel.Margin = new Thickness(0, 0, 6, 0);
        accept.MinWidth = 56;
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        return actions;
    }

    private void ShowEditor(Pane state, FrameworkElement element)
    {
        state.Feedback = null;
        state.Browser.Visibility = Visibility.Collapsed;
        state.Editor.Content = Scroll(element);
        state.Editor.Visibility = Visibility.Visible;
        Refresh(state);
    }

    private void HideEditor(Pane state)
    {
        state.Editor.Content = null;
        state.Editor.Visibility = Visibility.Collapsed;
        state.Browser.Visibility = Visibility.Visible;
        state.Feedback = null;
        Refresh(state);
        var more = state.Expanded is { } id ? LogicalDescendants(state.Rows).OfType<Button>()
            .FirstOrDefault(button => Equals(button.Tag, (id, "more"))) : null;
        Focus(state, more ?? state.StartFocus);
    }

    private async Task SetSlot(Pane state, Guid? replacement)
    {
        if (state.Key is not { } key) return;
        Guid? expected = state.SlotTag?.Id;
        await Save(state, async () =>
        {
            string? error = await model.SetSessionTagSlotAsync(key, state.SlotIndex, expected, replacement);
            if (error is not null) await model.RefreshTagsAsync();
            return error;
        }, () =>
        {
            if (model.MatchesTags(key)) Dismiss();
            else state.Feedback = "标签已保存。该会话已退出当前筛选结果。";
        });
    }

    private async Task Save(Pane state, Func<Task<string?>> operation, Action done)
    {
        if (!ReferenceEquals(pane, state) || state.Busy) return;
        state.Busy = true;
        state.FeedbackIsError = false;
        state.Feedback = "正在保存…";
        state.Body.IsEnabled = false;
        Refresh(state);
        try
        {
            string? error = await operation();
            if (!ReferenceEquals(pane, state)) return;
            state.FeedbackIsError = error is not null;
            state.Feedback = error;
            if (error is null) done();
        }
        finally
        {
            state.Busy = false;
            state.Body.IsEnabled = true;
            Refresh(state);
        }
    }

    private TextBox Search(Pane state, string hint)
    {
        var box = Input(hint);
        state.Search = box;
        TagSearchField.SetPlaceholder(box, hint);
        box.TextChanged += (_, _) => Refresh(state);
        box.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key == Key.Down && state.Rows.Children.OfType<Button>().FirstOrDefault(button => button.IsEnabled) is { } first)
            {
                args.Handled = true;
                Keyboard.Focus(first);
            }
            else if (args.Key == Key.Enter && state.IsSession && state.Options.Length > 0 && box.Text.Trim().Length > 0)
            {
                var match = state.Options.FirstOrDefault(option =>
                    string.Equals(option.Tag.Name, box.Text.Trim(), StringComparison.OrdinalIgnoreCase));
                match ??= state.Options.Length == 1 ? state.Options[0] : null;
                if (match is null) return;
                args.Handled = true;
                await SetSlot(state, match.Tag.Id);
            }
        };
        return box;
    }

    private TextBox Input(string accessible)
    {
        var field = new TextBox { MinHeight = 30, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
        if (owner.TryFindResource("EndpointField") is Style style) field.Style = style;
        AutomationProperties.SetName(field, accessible);
        return field;
    }

    private Button Button(object content, Action? action = null, string? accessible = null, string? background = null)
    {
        var button = new Button
        {
            Content = content, FontSize = 12, MinHeight = 29, Padding = new Thickness(8, 3, 8, 3),
            Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
            FocusVisualStyle = null
        };
        if (owner.TryFindResource("ToolbarControl") is Style style) button.Style = style;
        if (background is not null) button.SetResourceReference(Control.BackgroundProperty, background);
        AutomationProperties.SetName(button, accessible ?? (content as string ?? "标签操作"));
        if (action is not null) button.Click += (_, _) => action();
        return button;
    }

    private ScrollViewer Scroll(FrameworkElement content)
    {
        var scroll = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        };
        if (owner.TryFindResource("ThreadListScroll") is Style style) scroll.Style = style;
        return scroll;
    }

    private static TextBlock Text(string text, double size = 12, bool muted = false, bool wrap = false)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, muted ? "MutedBrush" : "TextBrush");
        return label;
    }

    private static TextBlock Heading(string title, double size)
    {
        var titleBlock = Text(title, size);
        titleBlock.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(titleBlock, AutomationHeadingLevel.Level1);
        return titleBlock;
    }

    private DockPanel TagText(TagDefinition tag) => DotAndLabel(Swatch(tag.Color, 9), Text(tag.Name));

    private static DockPanel DotAndLabel(Ellipse dot, TextBlock label)
    {
        var content = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        dot.Margin = new Thickness(0, 0, 8, 0);
        AddDocked(content, dot, Dock.Left);
        content.Children.Add(label);
        return content;
    }

    private Ellipse Swatch(string? key, double size)
    {
        var dot = new Ellipse
        {
            Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false, Tag = key
        };
        PaintSwatch(dot, key);
        return dot;
    }

    private void PaintSwatch(Ellipse dot, string? key)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ColorHex(key)));
        brush.Freeze();
        dot.Fill = brush;
    }

    private string ColorHex(string? key) => TagPalette.Hex(key, model.IsDarkTheme);

    private static DockPanel SideBySide(FrameworkElement left, FrameworkElement right, Thickness margin = default)
    {
        var row = new DockPanel { Margin = margin };
        right.Margin = new Thickness(6, 0, 0, 0);
        AddDocked(row, right, Dock.Right);
        row.Children.Add(left);
        return row;
    }

    private static void AddDocked(DockPanel panel, UIElement child, Dock side)
    {
        DockPanel.SetDock(child, side);
        panel.Children.Add(child);
    }

    private void Focus(Pane state, Control? control)
    {
        if (control is null) return;
        owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (ReferenceEquals(pane, state) && popup?.IsOpen == true && control.IsVisible && control.IsEnabled)
                Keyboard.Focus(control);
        }));
    }

    private static void Rebuild(Panel panel, Action build)
    {
        object? focusedTag = Keyboard.FocusedElement is FrameworkElement focused && panel.IsAncestorOf(focused)
            ? focused.Tag : null;
        panel.Children.Clear();
        build();
        if (focusedTag is null) return;
        var replacement = LogicalDescendants(panel).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, focusedTag));
        if (replacement is not null)
            panel.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => Keyboard.Focus(replacement)));
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject node)
    {
        foreach (var item in LogicalTreeHelper.GetChildren(node))
        {
            if (item is not DependencyObject child) continue;
            yield return child;
            foreach (var descendant in LogicalDescendants(child)) yield return descendant;
        }
    }

    private sealed record RowOption(TagDefinition Tag, int Matches, bool Expanded, bool ReplacesSlot);

    private sealed class Pane(SessionTagKey? key, int slotIndex, Grid body, StackPanel rows, ContentControl editor,
        TextBlock status, TextBlock count, TextBlock heading)
    {
        internal bool IsSession => Key is not null;
        internal SessionTagKey? Key { get; } = key;
        internal int SlotIndex { get; } = slotIndex;
        internal Grid Body { get; } = body;
        internal DockPanel Browser { get; } = new();
        internal StackPanel Rows { get; } = rows;
        internal ContentControl Editor { get; } = editor;
        internal TextBlock Status { get; } = status;
        internal TextBlock Count { get; } = count;
        internal TextBlock Heading { get; } = heading;
        internal TextBox? Search { get; set; }
        internal Button? Clear { get; set; }
        internal Button? Create { get; set; }
        internal Control? StartFocus { get; set; }
        internal StackPanel? CurrentSlot { get; set; }
        internal TagDefinition? SlotTag { get; set; }
        internal Guid? Expanded { get; set; }
        internal string? Feedback { get; set; }
        internal bool FeedbackIsError { get; set; }
        internal bool Busy { get; set; }
        internal RowOption[] Options { get; set; } = [];
    }
}

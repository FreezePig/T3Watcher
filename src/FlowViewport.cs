using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace T3Watcher;

public sealed class FlowViewport : ScrollViewer
{
    private const double FitMargin = 6;
    private readonly Border workspace = new() { Background = Brushes.Transparent };
    private Point? mouseOrigin;
    private Vector scrollOrigin;
    private bool panning;
    private bool movedByUser;
    private bool fitQueued;
    private double zoom = 1;
    private double fitZoom = 1;

    public FlowViewport()
    {
        Content = workspace;
        Unloaded += (_, _) => EndPan();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) EndPan();
            else QueueFit();
        };
    }

    public SessionFlowChart? Chart
    {
        get => workspace.Child as SessionFlowChart;
        set
        {
            if (ReferenceEquals(workspace.Child, value)) return;
            workspace.Child = value;
            zoom = fitZoom = 1;
            if (value is not null) value.LayoutTransform = Transform.Identity;
            UpdateWorkspaceSize();
            FitToViewport();
        }
    }

    protected override void OnScrollChanged(ScrollChangedEventArgs args)
    {
        if (args.ViewportWidthChange != 0 || args.ViewportHeightChange != 0)
        {
            UpdateWorkspaceSize();
            FitToViewport();
        }
        else if (args.ExtentWidthChange != 0 || args.ExtentHeightChange != 0)
        {
            QueueFit();
        }
        base.OnScrollChanged(args);
    }

    internal void FitToViewport()
    {
        EndPan();
        movedByUser = false;
        QueueFit();
    }

    private void UpdateWorkspaceSize()
    {
        if (Chart is not { } chart || ViewportWidth <= 0 || ViewportHeight <= 0) return;
        chart.Width = Math.Clamp(ViewportWidth - 2 * FitMargin, chart.MinWidth, chart.MaxWidth);
        workspace.Padding = new Thickness(ViewportWidth * .75, ViewportHeight * .75,
            ViewportWidth * .75, ViewportHeight * .75);
    }

    private void QueueFit()
    {
        if (fitQueued || movedByUser || !IsVisible) return;
        fitQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            try
            {
                if (movedByUser || !IsVisible || Chart is not { IsArrangeValid: true } chart ||
                    ViewportWidth <= 0 || ViewportHeight <= 0 || chart.RenderSize.Width <= 0 || chart.RenderSize.Height <= 0)
                    return;

                var size = chart.RenderSize;
                double width = Math.Max(1, ViewportWidth - 2 * FitMargin);
                double height = Math.Max(1, ViewportHeight - 2 * FitMargin);
                fitZoom = Math.Min(1, Math.Min(width / size.Width, height / size.Height));
                if (zoom != fitZoom)
                {
                    zoom = fitZoom;
                    chart.LayoutTransform = zoom == 1 ? Transform.Identity : new ScaleTransform(zoom, zoom);
                    UpdateLayout();
                }

                var bounds = chart.TransformToVisual(workspace).TransformBounds(new Rect(chart.RenderSize));
                ScrollToHorizontalOffset(bounds.Left + (bounds.Width - ViewportWidth) / 2);
                ScrollToVerticalOffset(bounds.Top + (bounds.Height - ViewportHeight) / 2);
            }
            finally { fitQueued = false; }
        }));
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs args)
    {
        if (GetTemplateChild("PART_ScrollContentPresenter") is ScrollContentPresenter presenter &&
            args.OriginalSource is Visual source && (source == presenter || presenter.IsAncestorOf(source)))
        {
            ZoomAt(args.GetPosition(presenter), args.Delta);
            args.Handled = true;
            return;
        }
        base.OnPreviewMouseWheel(args);
    }

    internal void ZoomAt(Point pointer, int wheelDelta)
    {
        if (Chart is not { IsArrangeValid: true } chart ||
            GetTemplateChild("PART_ScrollContentPresenter") is not ScrollContentPresenter presenter)
            return;
        double next = Math.Clamp(zoom * Math.Pow(1.15, wheelDelta / 120d), Math.Min(.5, fitZoom), 2.5);
        if (next == zoom) return;

        EndPan();
        movedByUser = true;
        var anchor = presenter.TranslatePoint(pointer, chart);
        zoom = next;
        chart.LayoutTransform = new ScaleTransform(zoom, zoom);
        UpdateLayout();
        var displacement = chart.TranslatePoint(anchor, presenter) - pointer;
        ScrollToHorizontalOffset(Math.Clamp(HorizontalOffset + displacement.X, 0, ScrollableWidth));
        ScrollToVerticalOffset(Math.Clamp(VerticalOffset + displacement.Y, 0, ScrollableHeight));
        UpdateLayout();
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        base.OnPreviewMouseLeftButtonDown(args);
        if (args.StylusDevice is not null || ScrollableWidth <= 0 && ScrollableHeight <= 0 ||
            args.OriginalSource is not Visual source ||
            GetTemplateChild("PART_ScrollContentPresenter") is not ScrollContentPresenter presenter ||
            (source != presenter && !presenter.IsAncestorOf(source)))
            return;

        mouseOrigin = args.GetPosition(this);
        scrollOrigin = new Vector(HorizontalOffset, VerticalOffset);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs args)
    {
        base.OnPreviewMouseMove(args);
        if (mouseOrigin is not { } origin) return;
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            EndPan();
            return;
        }

        var delta = args.GetPosition(this) - origin;
        if (!panning)
        {
            var horizontalDrag = ScrollableWidth > 0 && Math.Abs(delta.X) >= SystemParameters.MinimumHorizontalDragDistance;
            var verticalDrag = ScrollableHeight > 0 && Math.Abs(delta.Y) >= SystemParameters.MinimumVerticalDragDistance;
            if (!horizontalDrag && !verticalDrag) return;
            if (!CaptureMouse())
            {
                EndPan();
                return;
            }
            panning = true;
            movedByUser = true;
            Mouse.UpdateCursor();
        }

        if (ScrollableWidth > 0) ScrollToHorizontalOffset(Math.Clamp(scrollOrigin.X - delta.X, 0, ScrollableWidth));
        if (ScrollableHeight > 0) ScrollToVerticalOffset(Math.Clamp(scrollOrigin.Y - delta.Y, 0, ScrollableHeight));
        args.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        if (panning) args.Handled = true;
        EndPan();
        base.OnPreviewMouseLeftButtonUp(args);
    }

    protected override void OnMouseLeave(MouseEventArgs args)
    {
        if (!panning) mouseOrigin = null;
        base.OnMouseLeave(args);
    }

    protected override void OnLostMouseCapture(MouseEventArgs args)
    {
        if (args.OriginalSource == this) EndPan();
        base.OnLostMouseCapture(args);
    }

    protected override void OnQueryCursor(QueryCursorEventArgs args)
    {
        base.OnQueryCursor(args);
        if (!panning) return;
        args.Cursor = Cursors.SizeAll;
        args.Handled = true;
    }

    private void EndPan()
    {
        mouseOrigin = null;
        if (!panning) return;
        panning = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        Mouse.UpdateCursor();
    }
}

using System.Windows;
using System.Windows.Controls;

namespace T3Watcher;

public partial class MainWindow
{
    private TagPopups? tagPopups;
    private TagFilterPopup? tagFilterPopup;

    private void InitializeTagUi(MonitorViewModel model)
    {
        var popups = tagPopups = new TagPopups(this, model);
        var filter = tagFilterPopup = new TagFilterPopup(this, model);
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) ClosePopups();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) ClosePopups();
        };
        LocationChanged += (_, _) => filter.Close();
        Closed += (_, _) => ClosePopups();

        void ClosePopups()
        {
            popups.Close();
            filter.Close();
        }
    }

    private void OpenTagManager(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement anchor) return;
        tagFilterPopup?.Close();
        tagPopups?.OpenManager(anchor);
    }

    private void OpenTagFilter(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement anchor) return;
        tagPopups?.Close();
        tagFilterPopup?.Toggle(anchor);
    }

    private void OpenSessionTags(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ThreadRow row, Tag: string value } anchor ||
            !int.TryParse(value, out int slotIndex)) return;
        args.Handled = true;
        tagFilterPopup?.Close();
        tagPopups?.OpenSession(anchor, row, slotIndex);
    }
}

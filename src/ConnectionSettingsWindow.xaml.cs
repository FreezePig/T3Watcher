using System.Windows;
using System.Windows.Input;

namespace T3Watcher;

internal partial class ConnectionSettingsWindow : Window
{
    public ConnectionSettingsWindow(MainWindow panel)
    {
        InitializeComponent();
        Resources["EndpointField"] = panel.FindResource("EndpointField");
        Resources["ToolbarControl"] = panel.FindResource("ToolbarControl");

        var model = (MonitorViewModel)panel.DataContext;
        DataContext = model;
        void ApplyTitleBar(object? sender, EventArgs args) => MainWindow.ApplyTitleBar(this, model.IsDarkTheme);
        SourceInitialized += ApplyTitleBar;
        model.ThemeChanged += ApplyTitleBar;
        Closed += (_, _) => model.ThemeChanged -= ApplyTitleBar;
        Loaded += (_, _) => EndpointBox.Focus();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            Close();
        };
    }

    private void CloseSettings(object sender, RoutedEventArgs args) => Close();
}

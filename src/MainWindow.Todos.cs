using System.Windows;
using System.Windows.Input;

namespace T3Watcher;

public partial class MainWindow
{
    private void InitializeTodoUi(MonitorViewModel model)
    {
        var board = new TodoBoard();
        TodoContent.Content = board;
        var workspace = new TodoWorkspace(this, model, board);
        Loaded += async (_, _) => await workspace.LoadAsync();
        Closed += (_, _) => workspace.Dispose();
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && model.TodoVisible && workspace.HandleEscape()) args.Handled = true;
        };
    }
}

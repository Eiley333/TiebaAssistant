using System.Windows;
using System.Windows.Controls;

namespace TiebaAssistant.App;

public partial class WindowButtons : UserControl
{
    public WindowButtons() => InitializeComponent();

    private void Minimize(object sender, RoutedEventArgs e) =>
        SystemCommands.MinimizeWindow(Window.GetWindow(this));

    private void ToggleMaximize(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
        else SystemCommands.MaximizeWindow(window);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Window.GetWindow(this).Close();
}

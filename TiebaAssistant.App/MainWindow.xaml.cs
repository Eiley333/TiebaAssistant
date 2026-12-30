using System.Windows;

namespace TiebaAssistant.App;
public partial class MainWindow : Window
{
    public MainWindow(ShellViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        PreviewMouseDown += (_, _) => vm.DeferSync();
        PreviewKeyDown += (_, _) => vm.DeferSync();
        vm.SettingsChanged += ApplyTray;
        ApplyTray();
    }
}

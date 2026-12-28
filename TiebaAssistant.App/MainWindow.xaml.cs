using System.Windows;

namespace TiebaAssistant.App;
public partial class MainWindow : Window
{
    public MainWindow(ShellViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.SettingsChanged += ApplyTray;
        ApplyTray();
    }
}

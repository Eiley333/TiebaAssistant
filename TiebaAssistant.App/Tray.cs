using System.ComponentModel;
using System.Windows;
using Forms = System.Windows.Forms;

namespace TiebaAssistant.App;

public partial class MainWindow
{
    private Forms.NotifyIcon? icon;
    private bool closing, exit, finished;
    private ShellViewModel Model => (ShellViewModel)DataContext;

    private void ApplyTray()
    {
        if (!Model.InTray)
        {
            icon?.Dispose();
            icon = null;
            return;
        }
        if (icon != null) return;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("显示贴吧助手", null, (_,_) => RestoreWindow());
        menu.Items.Add("彻底退出", null, (_,_) => { exit = true; Close(); });
        icon = new Forms.NotifyIcon
        {
            Text = "贴吧助手", Visible = true, ContextMenuStrip = menu,
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application
        };
        icon.DoubleClick += (_,_) => RestoreWindow();
    }

    private void RestoreWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (finished) return;
        e.Cancel = true;
        if (closing) return;
        if (Model.InTray && !exit) { Hide(); return; }
        closing = true;
        IsEnabled = false;
        await Task.Yield();
        try
        {
            await Model.StopAsync();
            icon?.Dispose();
            Browser.Dispose();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("窗口退出清理异常 {Type}", ex.GetType().Name);
        }
        finally
        {
            finished = true;
            Close();
        }
    }
}

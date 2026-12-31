using Microsoft.Extensions.DependencyInjection;
using Serilog;
using System.Windows;
using TiebaAssistant.Infrastructure;

namespace TiebaAssistant.App;

public partial class App : Application
{
    private ServiceProvider? provider;
    private Mutex? instance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        instance = new Mutex(true, @"Local\TiebaAssistant.Single", out var first);
        if (!first) { MessageBox.Show("贴吧助手已在运行，请检查任务栏和系统托盘。"); Shutdown(); return; }
        try
        {
            var store = new JsonStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TiebaAssistant"));
            await Task.Run(() =>
            {
                Directory.CreateDirectory(store.Logs);
                Log.Logger = new LoggerConfiguration().WriteTo.Async(sink => sink.File(Path.Combine(store.Logs, "app-.log"),
                    rollingInterval: RollingInterval.Day, retainedFileCountLimit: null, buffered: true,
                    flushToDiskInterval: TimeSpan.FromSeconds(2))).CreateLogger();
                Log.Information("应用启动");
            });
            provider = new ServiceCollection().AddSingleton(store)
                .AddSingleton<IPreview, PreviewService>()
                .AddSingleton<TiebaAssistant.Core.TaskSchedulerService>().AddSingleton<IStartup, WindowsStartup>()
                .AddSingleton<TiebaAssistant.Core.IStore>(store)
                .AddSingleton<TiebaAssistant.Core.TaskJournal>().AddSingleton<TiebaAssistant.Core.Operations>()
                .AddSingleton<BrowserService>().AddSingleton<TiebaAssistant.Core.IBrowser>(p => p.GetRequiredService<BrowserService>())
                .AddSingleton<TiebaAssistant.Core.ITiebaService, TiebaService>()
                .AddSingleton<ShellViewModel>().AddSingleton<MainWindow>().BuildServiceProvider();
            var vm = provider.GetRequiredService<ShellViewModel>();
            await vm.InitializeAsync();
            MainWindow = provider.GetRequiredService<MainWindow>();
            MainWindow.Show();
            var browser = provider.GetRequiredService<BrowserService>();
            try
            {
                browser.ConfirmLeave = () => MessageBox.Show(MainWindow,
                    "贴吧网页中可能还有未发出的内容。离开会丢弃网页里的编辑，帖子助手已保存的草稿会保留。是否离开当前网页？",
                    "离开贴吧网页", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
                await browser.AttachAsync(((MainWindow)MainWindow).Browser, vm.Token);
                browser.Changed += vm.PageChanged;
                vm.BrowserReady();
                await vm.RestoreSessionAsync();
                vm.StartClock();
            }
            catch (OperationCanceledException) when (vm.Token.IsCancellationRequested)
            {
                Log.Information("已取消浏览器初始化");
            }
            catch (Exception error)
            {
                Log.Error("浏览器初始化失败 {Type}", error.GetType().Name);
                vm.BrowserFailed();
                if (MessageBox.Show("WebView2 运行时缺失或初始化失败。可安装或修复微软 Evergreen 常青版运行时，然后重新启动。是否打开官方下载页？",
                    "网页组件不可用", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        "https://developer.microsoft.com/zh-cn/microsoft-edge/webview2/") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            Log.Error("启动失败 {Type}", ex.GetType().Name);
            MessageBox.Show("启动失败，请检查本地配置和目录权限。错误类型为 " + ex.GetType().Name, "贴吧助手");
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        provider?.Dispose();
        instance?.Dispose();
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}

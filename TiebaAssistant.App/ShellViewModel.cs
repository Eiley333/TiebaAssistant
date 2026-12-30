using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using TiebaAssistant.Core;
using TiebaAssistant.Infrastructure;

namespace TiebaAssistant.App;

public record Section(string Icon, string Title, string Caption);
public record Update(string Time, string Text);

public partial class ShellViewModel(JsonStore store, ITiebaService site, TaskJournal journal, Operations operations,
    IPreview preview, TaskSchedulerService scheduler, IStartup startupService) : ObservableObject
{
    public string VersionLabel => $"v{typeof(ShellViewModel).Assembly.GetName().Version!.ToString(2)}";
    public Section[] Navigation { get; } =
    [
        new("\uE80F", "运行概览", DateTime.Today.ToString("yyyy 年 M 月 d 日  dddd", new System.Globalization.CultureInfo("zh-CN"))),
        new("\uE77B", "账号管理", "在百度官方网页中登录，验证操作由你完成。"),
        new("\uE8D1", "贴吧签到", "逐个处理已关注的贴吧，自动跳过今日已签项。"),
        new("\uE8F2", "帖子助手", "每个账号独立保存贴吧和固定帖子。选择贴吧后可绑定多个帖子。"),
        new("\uE81C", "任务记录", "查看本地保存的签到和回复结果。"),
        new("\uE713", "软件设置", "管理定时签到、外观和本机偏好。")
    ];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Caption))]
    private int page;
    public string Title => Navigation[Math.Clamp(Page, 0, 5)].Title;
    public string Caption => Page == 0 ? DateTime.Today.ToString("yyyy 年 M 月 d 日  dddd",
        new System.Globalization.CultureInfo("zh-CN")) : Navigation[Math.Clamp(Page, 0, 5)].Caption;
    [ObservableProperty] private string account = "登录未检测";
    [ObservableProperty] private string indicator = "#98A3B6";
    [ObservableProperty] private string notice = "正在启动…";
    [ObservableProperty] private string actionTitle = "前往登录";
    [ObservableProperty] private string count = "—", completed = "—", remaining = "—";
    [ObservableProperty] private double progress;
    [ObservableProperty] private string progressLabel = "等待同步";
    [ObservableProperty] private string nextRun = "定时签到未开启";
    public ObservableCollection<Update> Messages { get; } = [];
    private Settings settings = new();
    private readonly CancellationTokenSource lifetime = new();

    [RelayCommand] private void HistoryPage() => Page = 4;
    [RelayCommand] private void Overview() => Page = owner.Length > 0 ? 2 : 1;

    public async Task InitializeAsync()
    {
        await store.MigrateAsync(lifetime.Token);
        settings = await store.ReadAsync("config", new Settings(), lifetime.Token);
        if (!settings.IsValid) throw new InvalidDataException();
        ApplyTheme(settings.Dark);
        await store.WriteAsync("config", settings, lifetime.Token);
        await store.PruneLogsAsync(settings.LogDays, lifetime.Token);
        ConfigureForums();
        Configure();
        Inform("贴吧助手已启动，请在账号管理中确认登录状态。");
    }

    private static void ApplyTheme(bool dark)
    {
        string[] keys = ["Canvas","Surface","Ink","Muted","Line","Tint","Blue"];
        string[] colors = dark
            ? ["#111827","#1C2639","#F1F5FF","#AAB9D1","#303F57","#263D66","#8EB5FF"]
            : ["#F4F6FB","#FFFFFF","#172340","#61708A","#E2E7F0","#EAF1FF","#245FDF"];
        for (int i = 0; i < keys.Length; i++)
            Application.Current.Resources[keys[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
    }

    private void Inform(string message)
    {
        Notice = message;
        Messages.Insert(0, new(DateTime.Now.ToString("HH:mm:ss"), message));
        if (Messages.Count > 40) Messages.RemoveAt(40);
    }

    private async Task Guard(Func<CancellationToken, Task> action)
    {
        try { await action(lifetime.Token); }
        catch (Exception e)
        {
            var (code, hint) = Labels.Describe(e);
            if (code == Problem.Login) SetAccount(new(LoginState.LoggedOut));
            if (code == Problem.Restricted) SetAccount(new(LoginState.Challenge));
            if (code is Problem.Layout or Problem.MissingElement or Problem.Network or Problem.Timeout)
            {
                needsReview = true;
                lastState = LoginState.Unknown;
            }
            Log.Warning("操作停止 {Code} {Type}", code, e.GetType().Name);
            Inform(hint);
        }
    }
}

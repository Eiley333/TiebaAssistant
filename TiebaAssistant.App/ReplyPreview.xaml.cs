using System.Windows;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public partial class ReplyPreview : Window
{
    public ReplyPreview() => InitializeComponent();
    private void Approve(object sender, RoutedEventArgs e) => DialogResult = true;
}
public sealed class PreviewService : IPreview
{
    public bool Confirm(string account, Post post, bool checkOnly, int number, int total, string? previous, CancellationToken token)
    {
        var dialog = new ReplyPreview { Owner = Application.Current.MainWindow, DataContext = post };
        dialog.Who.Text = $"当前账号　{account}　·　{post.Forum}吧";
        if (total != 1)
        {
            dialog.Heading.Text = total == 0 ? $"循环回复　第 {number} 条" : $"循环回复　{number} / {total}";
            dialog.BackButton.Content = "停止并返回";
            dialog.LastResult.Text = previous ?? (checkOnly ? "此前提交的结果未知，只核对网页，不重复发送。" :
                "活跃经验按多种行为累计，逐条回复不保证每条加分。");
            dialog.LastResult.Visibility = Visibility.Visible;
        }
        if (checkOnly) dialog.ConfirmButton.Content = "仅核对已有结果";
        using var stop = token.Register(() => dialog.Dispatcher.InvokeAsync(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        }));
        token.ThrowIfCancellationRequested();
        return dialog.ShowDialog() == true;
    }
}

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
    public bool Confirm(string account, Post post, bool checkOnly)
    {
        var dialog = new ReplyPreview { Owner = Application.Current.MainWindow, DataContext = post };
        dialog.Who.Text = $"当前账号　{account}　·　{post.Forum}吧";
        if (checkOnly) dialog.ConfirmButton.Content = "仅核对已有结果";
        return dialog.ShowDialog() == true;
    }
}

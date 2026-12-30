using System.Windows;

namespace TiebaAssistant.App;

// DataGridColumn 不在可视树中，通过 Freezable 继承窗口的数据上下文。
public sealed class BindingProxy : Freezable
{
    public static readonly DependencyProperty DataContextProperty =
        DependencyProperty.Register(nameof(DataContext), typeof(object), typeof(BindingProxy));

    public object DataContext
    {
        get => GetValue(DataContextProperty);
        set => SetValue(DataContextProperty, value);
    }
    protected override Freezable CreateInstanceCore() => new BindingProxy();
}

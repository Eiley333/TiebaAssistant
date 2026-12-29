using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TiebaAssistant.App;

public partial class ForumPicker : UserControl
{
    public ForumPicker() => InitializeComponent();

    private void Open(bool all)
    {
        Choices.SetBinding(ItemsControl.ItemsSourceProperty,
            all ? nameof(ShellViewModel.ForumChoices) : nameof(ShellViewModel.ForumSuggestions));
        Choices.SelectedIndex = -1;
        DropDown.IsOpen = true;
    }

    private void ShowAll(object sender, RoutedEventArgs e)
    {
        Editor.Focus();
        Open(true);
    }

    private void Edited(object sender, TextChangedEventArgs e)
    {
        if (Editor.IsKeyboardFocused) Open(false);
    }

    private void Choose(ForumChoice item)
    {
        Editor.SetCurrentValue(TextBox.TextProperty, item.Name);
        Editor.CaretIndex = Editor.Text.Length;
        DropDown.IsOpen = false;
    }

    private void Pick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(Choices, source) is ListBoxItem { DataContext: ForumChoice item })
        {
            Choose(item);
            e.Handled = true;
        }
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up)
        {
            if (!DropDown.IsOpen) Open(true);
            int count = Choices.Items.Count;
            if (count > 0)
            {
                int index = Choices.SelectedIndex;
                Choices.SelectedIndex = e.Key == Key.Down ? (index + 1) % count : index <= 0 ? count - 1 : index - 1;
                Choices.ScrollIntoView(Choices.SelectedItem);
            }
        }
        else if (DropDown.IsOpen && e.Key is Key.Enter or Key.Escape)
        {
            if (e.Key == Key.Enter && Choices.SelectedItem is ForumChoice item) Choose(item);
            else DropDown.IsOpen = false;
        }
        else return;
        e.Handled = true;
    }

    private void LeaveEditor(object sender, KeyboardFocusChangedEventArgs e) => DropDown.IsOpen = false;

    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible) DropDown.IsOpen = false;
    }
}

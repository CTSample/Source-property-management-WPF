using System.Windows;
using System.Windows.Controls;

namespace PropertyInsurance.Wpf;

internal sealed record PromptField(string Label, string Value = "", bool IsPassword = false);

internal static class PromptDialog
{
    public static string[]? Show(Window owner, string title, params PromptField[] fields)
    {
        var window = new Window
        {
            Title = title,
            Owner = owner,
            Width = 470,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };
        var layout = new StackPanel { Margin = new Thickness(20) };
        var controls = new List<Control>();
        foreach (var field in fields)
        {
            layout.Children.Add(new TextBlock
            {
                Text = field.Label,
                Margin = new Thickness(2, 8, 2, 1),
                TextWrapping = TextWrapping.Wrap
            });
            Control input;
            if (field.IsPassword)
            {
                input = new PasswordBox { Padding = new Thickness(7, 5, 7, 5), Margin = new Thickness(2) };
            }
            else
            {
                input = new TextBox
                {
                    Text = field.Value,
                    Padding = new Thickness(7, 5, 7, 5),
                    Margin = new Thickness(2),
                    MinWidth = 380
                };
            }

            controls.Add(input);
            layout.Children.Add(input);
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var accept = new Button
        {
            Content = "Continue",
            IsDefault = true,
            MinWidth = 100
        };
        var cancel = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            MinWidth = 100
        };
        accept.Click += (_, _) => window.DialogResult = true;
        buttons.Children.Add(accept);
        buttons.Children.Add(cancel);
        layout.Children.Add(buttons);
        window.Content = layout;

        if (window.ShowDialog() != true)
        {
            return null;
        }

        return controls.Select(control => control switch
        {
            PasswordBox passwordBox => passwordBox.Password,
            TextBox textBox => textBox.Text,
            _ => string.Empty
        }).ToArray();
    }
}

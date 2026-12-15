using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace RealTimeTranslator.UI.Services;

/// <summary>
/// メッセージボックス表示サービス
/// </summary>
public static class MessageBoxService
{
    public static async Task ShowAsync(string title, string message)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var window = CreateMessageWindow(title, message);
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                && desktop.MainWindow != null)
            {
                await window.ShowDialog(desktop.MainWindow);
            }
            else
            {
                window.Show();
            }
        });
    }

    private static Window CreateMessageWindow(string title, string message)
    {
        var window = new Window
        {
            Title = title,
            Width = 450,
            Height = 150,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 20,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    new Button { Content = "OK", Width = 80, HorizontalAlignment = HorizontalAlignment.Right }
                }
            }
        };
        var okButton = (Button)((StackPanel)window.Content!).Children[1];
        okButton.Click += (_, _) => window.Close();
        return window;
    }
}

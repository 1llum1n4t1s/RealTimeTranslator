using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using RealTimeTranslator.UI.Views;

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
            var window = new MessageDialog(title, message);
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
}

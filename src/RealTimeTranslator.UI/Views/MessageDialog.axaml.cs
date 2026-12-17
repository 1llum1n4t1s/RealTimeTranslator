using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace RealTimeTranslator.UI.Views;

/// <summary>
/// OK だけを持つメッセージダイアログ
/// </summary>
public partial class MessageDialog : Window
{
    public MessageDialog()
    {
        InitializeComponent();
        AcrylicFallbackHelper.Attach(this);
    }

    public MessageDialog(string title, string message) : this()
    {
        Title = title;
        Caption.Text = title;
        MessageText.Text = message;
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    // 角丸の外へ本文がはみ出さないように切り抜く。
    private void Surface_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is Border surface)
        {
            surface.Clip = new RectangleGeometry(new Rect(surface.Bounds.Size), 14, 14);
        }
    }
}

using System;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Microsoft.Win32;

namespace RealTimeTranslator.UI.Views;

/// <summary>
/// アクリルが効かない環境（透過効果 OFF・リモートデスクトップ・非対応）で、
/// ExperimentalAcrylicBorder の代わりにテーマ色の不透明背景を表示する。
/// Windows は透過効果 OFF でも AcrylicBlur を適用済みと報告するため、OS 側の状態も確認する。
/// </summary>
internal static partial class AcrylicFallbackHelper
{
    private const string FallbackBorderName = "AcrylicOpaqueFallback";
    private const int SmRemoteSession = 0x1000;

    /// <summary>root Panel の直下に ExperimentalAcrylicBorder を持つ窓へ、フォールバック判定を取り付ける。</summary>
    public static void Attach(Window window)
    {
        window.Opened += (_, _) => Apply(window);
        window.Activated += (_, _) => Apply(window);
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == TopLevel.ActualTransparencyLevelProperty)
            {
                Apply(window);
            }
        };
    }

    private static void Apply(Window window)
    {
        if (window.Content is not Panel rootPanel)
        {
            return;
        }

        var acrylic = rootPanel.Children.OfType<ExperimentalAcrylicBorder>().FirstOrDefault();
        if (acrylic is null)
        {
            return;
        }

        var useFallback = ShouldUseOpaqueBackground(window);
        var fallback = rootPanel.Children.OfType<Border>().FirstOrDefault(b => b.Name == FallbackBorderName);
        if (fallback is null)
        {
            if (!useFallback)
            {
                return;
            }

            fallback = new Border { Name = FallbackBorderName, IsHitTestVisible = false };
            fallback.Bind(Border.BackgroundProperty, window.GetResourceObservable("Brush.Window"));
            rootPanel.Children.Insert(rootPanel.Children.IndexOf(acrylic), fallback);
        }

        acrylic.IsVisible = !useFallback;
        fallback.IsVisible = useFallback;
    }

    private static bool ShouldUseOpaqueBackground(Window window) =>
        window.ActualTransparencyLevel != WindowTransparencyLevel.AcrylicBlur
        || GetSystemMetrics(SmRemoteSession) != 0
        || !IsTransparencyEnabled();

    private static bool IsTransparencyEnabled()
    {
        try
        {
            var value = Registry.GetValue(
                @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "EnableTransparency",
                1);
            // 値が無い・想定外の型なら透過有効とみなす。
            return value is not int enabled || enabled != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "GetSystemMetrics")]
    private static partial int GetSystemMetrics(int nIndex);
}

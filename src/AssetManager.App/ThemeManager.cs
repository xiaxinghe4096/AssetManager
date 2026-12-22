using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace AssetManager.App;

public enum AppThemeMode
{
    System,
    Light,
    Dark
}

/// <summary>负责明亮 / 深色主题资源的切换，并在“跟随系统”时响应 Windows 主题变化。</summary>
public static class ThemeManager
{
    private static ResourceDictionary? _currentDictionary;
    private static bool _initialized;

    public static AppThemeMode CurrentMode { get; private set; } = AppThemeMode.System;
    public static bool IsDark { get; private set; }

    public static AppThemeMode Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "light" => AppThemeMode.Light,
        "dark" => AppThemeMode.Dark,
        _ => AppThemeMode.System
    };

    public static string ToConfigValue(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Light => "light",
        AppThemeMode.Dark => "dark",
        _ => "system"
    };

    public static void Initialize(AppThemeMode mode)
    {
        CurrentMode = mode;
        if (!_initialized)
        {
            _initialized = true;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        Apply();
    }

    public static void ApplyMode(AppThemeMode mode)
    {
        CurrentMode = mode;
        Apply();
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (CurrentMode != AppThemeMode.System) return;
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
            return;

        var app = Application.Current;
        app?.Dispatcher.BeginInvoke(new Action(Apply));
    }

    private static void Apply()
    {
        var app = Application.Current;
        if (app is null) return;

        var dark = CurrentMode == AppThemeMode.Dark
                   || (CurrentMode == AppThemeMode.System && IsSystemDark());
        IsDark = dark;

        var name = dark ? "Dark" : "Light";
        var dictionary = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/AssetManager.App;component/Themes/{name}.xaml", UriKind.Absolute)
        };

        var merged = app.Resources.MergedDictionaries;
        if (_currentDictionary is not null) merged.Remove(_currentDictionary);
        merged.Insert(0, dictionary);
        _currentDictionary = dictionary;

        foreach (Window window in app.Windows)
        {
            SetWindowDarkTitleBar(window);
        }
    }

    /// <summary>读取 Windows 当前是否处于深色应用模式。</summary>
    public static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            if (value is int i) return i == 0;
        }
        catch
        {
            // 读取失败时按明亮处理
        }
        return false;
    }

    /// <summary>让系统标题栏跟随深色模式（Windows 10 2004+ / Windows 11）。</summary>
    public static void SetWindowDarkTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            var useDark = IsDark ? 1 : 0;
            var hr = DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
            if (hr != 0)
            {
                // 旧版本 Windows 使用属性 19
                DwmSetWindowAttribute(hwnd, 19, ref useDark, sizeof(int));
            }
        }
        catch
        {
            // 非 Windows 或调用失败时忽略
        }
    }

    public static void Shutdown()
    {
        if (!_initialized) return;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _initialized = false;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

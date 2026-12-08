using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using NewApiManager.Models;

namespace NewApiManager.Infrastructure;

internal static class ThemeManager
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string PalettePrefix = "Themes/Palette.";

    private static ThemePreference _currentPreference = ThemePreference.System;
    private static bool _subscribed;

    public static bool IsDarkActive { get; private set; }

    public static event Action<bool>? ThemeChanged;

    public static void Initialize(ThemePreference preference)
    {
        _currentPreference = preference;
        if (!_subscribed)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _subscribed = true;
        }

        ApplyCurrent();
    }

    public static void SetPreference(ThemePreference preference)
    {
        _currentPreference = preference;
        ApplyCurrent();
    }

    public static void Shutdown()
    {
        if (_subscribed)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _subscribed = false;
        }
    }

    public static bool IsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath);
            if (key?.GetValue("AppsUseLightTheme") is int value)
            {
                return value == 0;
            }
        }
        catch
        {
            // Fall back to light theme when registry is inaccessible.
        }

        return false;
    }

    public static void ApplyToWindow(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            WindowsShellInterop.ApplyWindowAttributes(hwnd, IsDarkActive);
        }
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_currentPreference != ThemePreference.System ||
            e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color))
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        dispatcher.BeginInvoke(ApplyCurrent);
    }

    private static void ApplyCurrent()
    {
        var isDark = _currentPreference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => IsSystemDarkMode()
        };

        IsDarkActive = isDark;

        var app = Application.Current;
        if (app is not null)
        {
            var merged = app.Resources.MergedDictionaries;
            var targetUri = new Uri(
                isDark
                    ? "pack://application:,,,/NewApiManager;component/Themes/Palette.Dark.xaml"
                    : "pack://application:,,,/NewApiManager;component/Themes/Palette.Light.xaml",
                UriKind.Absolute);
            var existingIndex = -1;
            for (var i = 0; i < merged.Count; i++)
            {
                var source = merged[i].Source?.OriginalString;
                if (source is not null && source.Contains(PalettePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    existingIndex = i;
                    break;
                }
            }

            var nextPalette = new ResourceDictionary { Source = targetUri };
            if (existingIndex >= 0)
            {
                merged[existingIndex] = nextPalette;
            }
            else
            {
                merged.Insert(0, nextPalette);
            }

            foreach (Window window in app.Windows)
            {
                ApplyToWindow(window);
            }
        }

        ThemeChanged?.Invoke(isDark);
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using CommunityToolkit.Mvvm.Input;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Cmd+` switches between the app's open windows — a live workbench and an opened <c>.alcifra</c> sit side by side,
/// and macOS supplies no such shortcut because the app declares no Window menu (owner's report, 2026-12-07).
/// Attached to every top-level window; a no-op where the OS owns window switching already.
/// </summary>
public static class WindowCycling
{
    /// <summary>Gives this window the cycle shortcut. Called by each top-level window's constructor, so a window
    /// created later — the archive window — carries it without any central list to keep in step.</summary>
    public static void Attach(Window window)
    {
        if (!OperatingSystem.IsMacOS())
        {
            // Windows and Linux switch between an application's windows at the OS level (Alt+Tab, the window manager),
            // which is where people look for it; inventing a second convention there would surprise more than help.
            return;
        }

        window.KeyBindings.Add(new KeyBinding
        {
            Gesture = new KeyGesture(Key.OemTilde, KeyModifiers.Meta),
            Command = new RelayCommand(() => Next(window)),
        });
    }

    private static void Next(Window current)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        var windows = desktop.Windows.Where(window => window.IsVisible).ToList();
        if (windows.Count < 2)
        {
            return;
        }

        var index = windows.IndexOf(current);
        windows[(index + 1) % windows.Count].Activate();
    }
}

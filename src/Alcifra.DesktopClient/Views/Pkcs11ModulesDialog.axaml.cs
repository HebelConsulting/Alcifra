using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Alcifra.DesktopClient.Services;
using Alcifra.HardwareKeys;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

// The saved PKCS#11 module list (#2818, ADR 1172), opened from "Enrol a certificate" → "Modules…".
//
// One entry is a NAME the user recognises and the LIBRARY FILE of a PKCS#11 driver (OpenSC, YubiKey's own, a card
// vendor's). The card dialog ("Certificate on a card or token") no longer probes a single module: it loads every
// entry here, each in its own guarded attempt, and lists the cards and tokens of all that loaded. Copy duplicates an
// entry under a new name; nothing else is stored — no token, no PIN.
public partial class Pkcs11ModulesDialog : Window
{
    private readonly List<Pkcs11Module> _modules;
    private int _editingIndex = -1;

    // Parameterless ctor for the XAML designer/loader only.
    public Pkcs11ModulesDialog()
    {
        InitializeComponent();
        _modules = [.. Pkcs11ModuleStore.Load()];
        Opened += (_, _) => Refresh(selected: null);
    }

    /// <summary>Synthetic rows for the headless screenshot hook (#2818): rendering, never the saved list.</summary>
    internal void FillForShot()
    {
        _modules.Clear();
        _modules.AddRange(
        [
            new Pkcs11Module("YubiKey", "/opt/homebrew/lib/libykcs11.dylib"),
            new Pkcs11Module("D-TRUST card", "/Library/cv cryptovision/libcvP11.dylib"),
        ]);
        Refresh(_modules[0]);
    }

    private void Refresh(Pkcs11Module? selected)
    {
        ModuleList.ItemsSource = null;
        ModuleList.ItemsSource = _modules;
        ModuleList.SelectedItem = selected is null ? null : _modules.FirstOrDefault(m => ReferenceEquals(m, selected));
        EmptyText.IsVisible = _modules.Count == 0;
        if (selected is null || ModuleList.SelectedItem is null)
        {
            EditButton.IsEnabled = CopyButton.IsEnabled = DeleteButton.IsEnabled = false;
        }
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var has = ModuleList.SelectedItem is Pkcs11Module;
        EditButton.IsEnabled = CopyButton.IsEnabled = DeleteButton.IsEnabled = has;
    }

    private void OnNew(object? sender, RoutedEventArgs e)
    {
        _editingIndex = -1;
        ShowEdit(new Pkcs11Module(string.Empty, string.Empty));
    }

    private void OnEdit(object? sender, RoutedEventArgs e)
    {
        if (ModuleList.SelectedItem is Pkcs11Module { } module)
        {
            _editingIndex = _modules.IndexOf(module);
            ShowEdit(module);
        }
    }

    private void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (ModuleList.SelectedItem is not Pkcs11Module { } module)
        {
            return;
        }

        var copy = module with { Name = UniqueCopyName(module.Name) };
        _modules.Insert(_modules.IndexOf(module) + 1, copy);
        SaveAndRefresh(copy);
    }

    private void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (ModuleList.SelectedItem is not Pkcs11Module { } module)
        {
            return;
        }

        _modules.Remove(module);
        HideEdit();
        SaveAndRefresh(null);
    }

    private void OnBrowse(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Strings.Get("CardModulesLibrary"),
            AllowMultiple = false,
        });
        if (files.Count == 1 && files[0].TryGetLocalPath() is { Length: > 0 } path)
        {
            PathBox.Text = path;
            if (string.IsNullOrWhiteSpace(NameBox.Text))
            {
                NameBox.Text = Path.GetFileNameWithoutExtension(path);
            }
        }
    });

    private void OnApply(object? sender, RoutedEventArgs e)
    {
        var name = NameBox.Text?.Trim() ?? string.Empty;
        var path = PathBox.Text?.Trim() ?? string.Empty;
        if (name.Length == 0 || path.Length == 0)
        {
            EditStatusText.Text = Strings.Get("CardModulesPathMissing");
            return;
        }

        if (!File.Exists(path))
        {
            EditStatusText.Text = Strings.Get("CardModulesPathMissing");
            return;
        }

        var edited = new Pkcs11Module(name, path);
        if (_editingIndex >= 0 && _editingIndex < _modules.Count)
        {
            _modules[_editingIndex] = edited;
        }
        else
        {
            _modules.Add(edited);
        }

        HideEdit();
        SaveAndRefresh(edited);
    }

    private void OnCancelEdit(object? sender, RoutedEventArgs e) => HideEdit();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void SaveAndRefresh(Pkcs11Module? selected)
    {
        Pkcs11ModuleStore.Save(_modules);
        Refresh(selected);
    }

    private void ShowEdit(Pkcs11Module module)
    {
        NameBox.Text = module.Name;
        PathBox.Text = module.LibraryPath;
        EditStatusText.Text = string.Empty;
        EditPanel.IsVisible = true;
    }

    private void HideEdit()
    {
        _editingIndex = -1;
        EditPanel.IsVisible = false;
        EditStatusText.Text = string.Empty;
    }

    private string UniqueCopyName(string name)
    {
        var candidate = string.Format(Strings.Get("CardModulesCopyName"), name);
        var stem = candidate;
        for (var i = 2; _modules.Any(m => string.Equals(m.Name, candidate, StringComparison.OrdinalIgnoreCase)); i++)
        {
            candidate = $"{stem} {i}";
        }

        return candidate;
    }
}

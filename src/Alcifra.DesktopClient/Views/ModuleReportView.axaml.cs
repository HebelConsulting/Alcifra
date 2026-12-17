using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Alcifra.ApiClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

/// <summary>
/// Renders a <see cref="ModuleReportViewModel"/>'s live table (#2826, ADR 1175): filters as ComboBoxes, the module's
/// download buttons, sum rows under the header and at the bottom, and each row's Go-to target as a button gated by the
/// caller's right. Built in code because the columns are the MODULE's, not known at compile time.
/// </summary>
public partial class ModuleReportView : UserControl
{
    private ModuleReportViewModel? _viewModel;
    private bool _building;
    // The built controls whose enabled state follows IsBusy: toggled in place, NEVER by rebuilding the tree — a
    // rebuild happens inside the clicked button's Click handler and destroys that button mid-gesture (#2866).
    private readonly List<Action<bool>> _busyStates = [];

    public ModuleReportView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
    }

    private void Attach()
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelChanged;
        }

        _viewModel = DataContext as ModuleReportViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelChanged;
        }

        Build();
        UpdateDownloadError();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModuleReportViewModel.IsBusy))
        {
            UpdateBusyState();
        }
        else if (e.PropertyName == nameof(ModuleReportViewModel.DownloadError))
        {
            UpdateDownloadError();
        }
        else if (e.PropertyName is nameof(ModuleReportViewModel.Report) or nameof(ModuleReportViewModel.IsLoading) or nameof(ModuleReportViewModel.Failed))
        {
            Build();
        }
    }

    private void UpdateBusyState()
    {
        var busy = _viewModel?.IsBusy ?? false;
        foreach (var apply in _busyStates)
        {
            apply(busy);
        }
    }

    private void UpdateDownloadError()
    {
        var error = _viewModel?.DownloadError;
        DownloadErrorText.Text = error ?? string.Empty;
        DownloadErrorText.IsVisible = !string.IsNullOrEmpty(error);
    }

    // Registers a button whose enabled state is false while a download is in flight and, when idle, is
    // idleEnabled() — so busy changes only touch IsEnabled and never rebuild the control tree.
    private void BusyAware(Button button, Func<bool> idleEnabled)
    {
        _busyStates.Add(busy => button.IsEnabled = !busy && idleEnabled());
        button.IsEnabled = !(_viewModel?.IsBusy ?? false) && idleEnabled();
    }

    private void Build()
    {
        if (_building)
        {
            return;
        }

        _building = true;
        try
        {
            _busyStates.Clear();
            Root.Children.Clear();
            if (_viewModel is null)
            {
                return;
            }

            if (_viewModel.IsLoading)
            {
                Root.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3 });
            }

            if (_viewModel.Failed)
            {
                Root.Children.Add(new TextBlock { Text = Strings.Get("ReportLoadFailed"), TextWrapping = TextWrapping.Wrap });
                return;
            }

            if (_viewModel.Report is not { } report)
            {
                return;
            }

            var controls = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var filter in report.Filters)
            {
                controls.Children.Add(BuildFilter(filter));
            }

            if (!string.IsNullOrEmpty(report.SearchLabel))
            {
                controls.Children.Add(BuildSearch(report));
            }

            if (report.Downloads.Count > 0)
            {
                var downloads = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 0) };
                foreach (var download in report.Downloads)
                {
                    var button = new Button
                    {
                        Content = download.Label,
                        Padding = new Thickness(8, 3),
                    };
                    BusyAware(button, () => download.IsEnabled);
                    var chosen = download;
                    if (download.IsEnabled)
                    {
                        button.Click += (_, _) => Safe.Fire(() => DownloadAsync(chosen));
                        downloads.Children.Add(button);
                    }
                    else
                    {
                        // The reason is shown VISIBLY beside the disabled button, not only in a tooltip — a disabled
                        // control shows no tooltip reliably and touch has no hover at all (ABI 2.10, ADR 1200).
                        ToolTip.SetTip(button, download.DisabledReason);
                        var reason = new TextBlock
                        {
                            Text = download.DisabledReason,
                            FontSize = 11,
                            TextWrapping = TextWrapping.Wrap,
                            MaxWidth = 320,
                        };
                        if (Brush("WbMuted") is { } muted)
                        {
                            reason.Foreground = muted;
                        }

                        var stack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 8, 0) };
                        stack.Children.Add(button);
                        stack.Children.Add(reason);
                        downloads.Children.Add(stack);
                    }
                }

                controls.Children.Add(downloads);
            }

            Root.Children.Add(controls);
            Root.Children.Add(BuildTable(report));
            if (BuildPager(report) is { } pager)
            {
                Root.Children.Add(pager);
            }
        }
        finally
        {
            _building = false;
        }
    }

    private Control BuildSearch(ModuleReportInfo report)
    {
        var label = new TextBlock { Text = report.SearchLabel, FontSize = 11, Margin = new Thickness(0, 0, 0, 2) };
        if (Brush("WbMuted") is { } muted)
        {
            label.Foreground = muted;
        }

        var box = new TextBox { Text = report.Search ?? string.Empty, MinWidth = 180 };
        var apply = () => Safe.Fire(() => _viewModel?.SearchAsync(box.Text ?? string.Empty) ?? Task.CompletedTask);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                apply();
            }
        };
        box.LostFocus += (_, _) => apply();

        var stack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 6) };
        stack.Children.Add(label);
        stack.Children.Add(box);
        return stack;
    }

    private Control? BuildPager(ModuleReportInfo report)
    {
        var pageSize = Math.Max(1, report.PageSize);
        var pages = Math.Max(1, (Math.Max(0, report.TotalRows) + pageSize - 1) / pageSize);
        if (pages <= 1)
        {
            return null;
        }

        var page = Math.Clamp(report.Page, 1, pages);
        var previous = new Button
        {
            Content = "‹",
            Padding = new Thickness(8, 2),
        };
        BusyAware(previous, () => page > 1);
        ToolTip.SetTip(previous, Strings.Get("ReportPreviousPage"));
        previous.Click += (_, _) => Safe.Fire(() => _viewModel!.GoToPageAsync(page - 1));

        var next = new Button
        {
            Content = "›",
            Padding = new Thickness(8, 2),
        };
        BusyAware(next, () => page < pages);
        ToolTip.SetTip(next, Strings.Get("ReportNextPage"));
        next.Click += (_, _) => Safe.Fire(() => _viewModel!.GoToPageAsync(page + 1));

        var info = new TextBlock
        {
            Text = string.Format(Strings.Get("ReportPage"), page, pages),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        stack.Children.Add(previous);
        stack.Children.Add(info);
        stack.Children.Add(next);
        return stack;
    }

    private Control BuildFilter(ModuleReportFilterInfo filter)
    {
        var box = new ComboBox { MinWidth = 130, SelectedIndex = -1 };
        var selectedIndex = 0;
        for (var i = 0; i < filter.Options.Count; i++)
        {
            var option = filter.Options[i];
            box.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Value });
            if (string.Equals(option.Value, filter.SelectedValue, StringComparison.Ordinal))
            {
                selectedIndex = i;
            }
        }

        box.SelectedIndex = filter.Options.Count > 0 ? selectedIndex : -1;
        box.SelectionChanged += (_, _) =>
        {
            if (_building || box.SelectedItem is not ComboBoxItem { Tag: string value } || value == filter.SelectedValue)
            {
                return;
            }

            Safe.Fire(() => _viewModel?.SelectFilterAsync(filter.Key, value) ?? Task.CompletedTask);
        };

        var label = new TextBlock
        {
            Text = filter.Label,
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 2),
        };
        if (Brush("WbMuted") is { } muted)
        {
            label.Foreground = muted;
        }
        var stack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 6) };
        stack.Children.Add(label);
        stack.Children.Add(box);
        return stack;
    }

    private Control BuildTable(ModuleReportInfo report)
    {
        var columns = report.Columns;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", columns.Select(_ => "Auto"))) };
        var rows = new List<RowSpec>
        {
            new(null, false, true, null),
        };
        rows.AddRange(report.SumRows.Select(s => new RowSpec(s, true, false, null)));
        rows.AddRange(report.Rows.Select(r => new RowSpec(r, false, false, null)));
        foreach (var section in report.Sections)
        {
            rows.Add(new RowSpec(null, false, false, section.Title));
            rows.AddRange(section.Rows.Select(r => new RowSpec(r, false, false, null)));
        }

        rows.AddRange(report.SumRows.Select(s => new RowSpec(s, true, false, null)));

        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }

        for (var r = 0; r < rows.Count; r++)
        {
            var (row, isSum, isHeader, sectionTitle) = rows[r];
            if (sectionTitle is not null)
            {
                var title = new TextBlock
                {
                    Text = sectionTitle,
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(8, 10, 8, 2),
                    TextWrapping = TextWrapping.Wrap,
                };
                Grid.SetRow(title, r);
                Grid.SetColumn(title, 0);
                Grid.SetColumnSpan(title, Math.Max(1, columns.Count));
                grid.Children.Add(title);
                continue;
            }

            for (var c = 0; c < columns.Count; c++)
            {
                var column = columns[c];
                var text = row is not null && c < row.Cells.Count ? row.Cells[c] ?? string.Empty : column.Label;
                var isNumeric = column.Kind is "decimal" or "integer";
                Control cell;
                if (isHeader && column.IsSortable)
                {
                    var indicator = string.Equals(report.SortKey, column.Key, StringComparison.Ordinal)
                        ? report.SortDescending ? " ▼" : " ▲"
                        : string.Empty;
                    var label = new TextBlock
                    {
                        Text = text + indicator,
                        FontWeight = FontWeight.SemiBold,
                        TextAlignment = isNumeric ? TextAlignment.Right : TextAlignment.Left,
                        HorizontalAlignment = isNumeric ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                    };
                    if (Brush("WbMuted") is { } muted)
                    {
                        label.Foreground = muted;
                    }

                    var button = new Button
                    {
                        Content = label,
                        Padding = new Thickness(8, 4, 8, 6),
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        HorizontalAlignment = isNumeric ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                        HorizontalContentAlignment = isNumeric ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                    };
                    BusyAware(button, () => true);
                    var sortColumn = column;
                    button.Click += (_, _) => Safe.Fire(() => _viewModel!.ToggleSortAsync(sortColumn));
                    cell = button;
                }
                else if (isHeader)
                {
                    var header = new TextBlock
                    {
                        Text = text,
                        FontWeight = FontWeight.SemiBold,
                        Margin = new Thickness(8, 4, 8, 6),
                        TextAlignment = isNumeric ? TextAlignment.Right : TextAlignment.Left,
                    };
                    if (Brush("WbMuted") is { } muted)
                    {
                        header.Foreground = muted;
                    }

                    cell = header;
                }
                else if (column.IsRowTarget && row?.TargetDocumentId is not null)
                {
                    var targetRow = row;
                    var button = new Button
                    {
                        Content = text,
                        Padding = new Thickness(6, 2),
                        Margin = new Thickness(4, 2),
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        HorizontalAlignment = HorizontalAlignment.Left,
                    };
                    BusyAware(button, () => targetRow.CanOpenTarget);
                    ToolTip.SetTip(button, targetRow.CanOpenTarget ? Strings.Get("ReportGoTo") : Strings.Get("ReportGoToDenied"));
                    button.Click += (_, _) => Safe.Fire(() => _viewModel!.GoToAsync(targetRow));
                    cell = button;
                }
                else
                {
                    cell = new TextBlock
                    {
                        Text = text,
                        Margin = new Thickness(8, 4),
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 260,
                        FontWeight = isSum ? FontWeight.SemiBold : FontWeight.Normal,
                        TextAlignment = isNumeric ? TextAlignment.Right : TextAlignment.Left,
                    };
                }

                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        return grid;
    }

    private async Task DownloadAsync(ModuleReportDownloadInfo download)
    {
        if (_viewModel is null || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        using var opened = await _viewModel.OpenDownloadAsync(download);
        if (opened is null)
        {
            return;
        }

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = download.Label,
            SuggestedFileName = opened.FileName,
        });
        if (file is null)
        {
            return;
        }

        await using var target = await file.OpenWriteAsync();
        await opened.Content.CopyToAsync(target);
    }

    private sealed record RowSpec(ModuleReportRowInfo? Row, bool IsSum, bool IsHeader, string? SectionTitle);

    private static IBrush? Brush(string resource) =>
        Application.Current?.TryFindResource(resource, out var value) == true ? value as IBrush : null;
}

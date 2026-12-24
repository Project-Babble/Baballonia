using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Baballonia.Services;
using System;
using System.Collections.Specialized;
using System.IO;

namespace Baballonia.Views;

public partial class OutputPageView : UserControl
{
    private static readonly string[] FileOptions = ["*.txt"];

    private readonly DispatcherTimer _scrollTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private Window? _window;

    public OutputPageView()
    {
        InitializeComponent();

        PropertyChanged += OnVisibilityChanged;
        _scrollTimer.Tick += (_, _) =>
        {
            _scrollTimer.Stop();
            if (LogItems.ItemCount > 0)
                LogItems.ScrollIntoView(LogItems.ItemCount - 1);
        };
        Loaded += (_, _) =>
        {
            _window = TopLevel.GetTopLevel(this) as Window;
            if (_window != null) _window.PropertyChanged += OnVisibilityChanged;
            UpdateLogVisibility();
        };
        Unloaded += (_, _) =>
        {
            if (_window != null) _window.PropertyChanged -= OnVisibilityChanged;
            _window = null;
            DisconnectLog();
        };
    }

    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == IsVisibleProperty)
            UpdateLogVisibility();
    }

    private void UpdateLogVisibility()
    {
        if (!IsLoaded || !IsVisible || _window is { IsVisible: false } or { WindowState: WindowState.Minimized })
        {
            DisconnectLog();
            return;
        }

        if (LogItems.ItemsSource != null) return;
        LogItems.ItemsSource = OutputPageLogger.FilteredLogs;
        OutputPageLogger.FilteredLogs.CollectionChanged += OnLogChanged;
        _scrollTimer.Start();
    }

    private void DisconnectLog()
    {
        OutputPageLogger.FilteredLogs.CollectionChanged -= OnLogChanged;
        _scrollTimer.Stop();
        LogItems.ItemsSource = null;
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Wait for layout and collapse bursts into one scroll per display frame.
        if (!_scrollTimer.IsEnabled) _scrollTimer.Start();
    }

    private void CopyRequested(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await clipboard.SetTextAsync(OutputPageLogger.GetLogText());
        });
    }

    private void SaveRequested(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var file = await TopLevel.GetTopLevel(this)?.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save Log File",
                SuggestedFileName = "log.txt",
                DefaultExtension = "txt",
                FileTypeChoices =
                [
                    new FilePickerFileType("Text File")
                    {
                        Patterns = FileOptions
                    }
                ]
            })!;

            if (file is not null)
            {
                await using var stream = await file.OpenWriteAsync();
                await using var streamWriter = new StreamWriter(stream);
                await streamWriter.WriteLineAsync(OutputPageLogger.GetLogText());
            }
        });
    }

    private void OpenLogDirectory(object? sender, RoutedEventArgs e)
    {
        Utils.OpenUrl(Utils.UserAccessibleDataDirectory);
    }
}

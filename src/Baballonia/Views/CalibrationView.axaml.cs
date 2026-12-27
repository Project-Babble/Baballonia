using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Baballonia.ViewModels.SplitViewPane;

namespace Baballonia.Views;

public partial class CalibrationView : ViewBase
{
    private Window? _window;
    private CalibrationViewModel? _preview;

    public CalibrationView()
    {
        InitializeComponent();

        PropertyChanged += OnVisibilityChanged;
        foreach (var group in new[] { EyeGroup, CheekGroup, JawGroup, NoseGroup, MouthGroup, TongueGroup })
            group.PropertyChanged += OnVisibilityChanged;
        Loaded += (_, _) =>
        {
            _window = TopLevel.GetTopLevel(this) as Window;
            if (_window != null) _window.PropertyChanged += OnVisibilityChanged;
            UpdatePreview();
        };
        DataContextChanged += (_, _) =>
        {
            if (IsLoaded) UpdatePreview();
        };
        Unloaded += (_, _) =>
        {
            if (_window != null) _window.PropertyChanged -= OnVisibilityChanged;
            _window = null;
            _preview?.SetPreviewGroups(PreviewGroup.None);
            _preview = null;
        };

        if (!Utils.IsSupportedDesktopOS)
        {
            SizeChanged += (_, _) =>
            {
                if (this.GetVisualRoot() is not Window window) return;

                var desktopLayout = this.FindControl<StackPanel>("ResetDesktopStackPanel");
                var mobileLayout = this.FindControl<StackPanel>("ResetMobileStackPanel");
                if (window.ClientSize.Width < Utils.MobileWidth)
                {
                    desktopLayout!.IsVisible = false;
                    mobileLayout!.IsVisible = true;
                }
                else
                {
                    desktopLayout!.IsVisible = true;
                    mobileLayout!.IsVisible = false;
                }
            };
        }
    }

    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Expander.IsExpandedProperty || e.Property == Window.WindowStateProperty ||
            e.Property == IsVisibleProperty)
            UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (!IsLoaded) return;
        if (_preview != DataContext)
        {
            _preview?.SetPreviewGroups(PreviewGroup.None);
            _preview = DataContext as CalibrationViewModel;
        }

        var groups = PreviewGroup.None;
        if (IsVisible && (_window == null || (_window.IsVisible && _window.WindowState != WindowState.Minimized)))
        {
            if (EyeGroup.IsExpanded) groups |= PreviewGroup.Eye;
            if (CheekGroup.IsExpanded) groups |= PreviewGroup.Cheek;
            if (JawGroup.IsExpanded) groups |= PreviewGroup.Jaw;
            if (NoseGroup.IsExpanded) groups |= PreviewGroup.Nose;
            if (MouthGroup.IsExpanded) groups |= PreviewGroup.Mouth;
            if (TongueGroup.IsExpanded) groups |= PreviewGroup.Tongue;
        }
        _preview?.SetPreviewGroups(groups);
    }

    private async void OnBrowseEyeModelClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not CalibrationViewModel vm || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        await vm.BrowseEyeModelAsync(topLevel.StorageProvider);
    }

    private void OnProfileNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not CalibrationViewModel vm)
            return;

        if (e.Key == Key.Enter)
        {
            vm.ConfirmProfileNameCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.CancelProfileNameCommand.Execute(null);
            e.Handled = true;
        }
    }
}


using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Rifflo.Obs;
using Rifflo.Overlay;
using Forms = System.Windows.Forms;

namespace Rifflo.Settings;

internal partial class SettingsWindow : Window
{
    private const int EnterSizeMove = 0x0231;
    private const int ExitSizeMove = 0x0232;
    private const int SetWorkArea = 0x002F;
    private const double MinimumPinnedLayoutHeight = 220;

    private readonly double _minimumWidth;
    private readonly double _minimumHeight;
    private AppSettings _settings = AppSettings.Defaults;
    private string[] _sources = [];
    private bool _sourceRefreshPending;
    private bool _synchronizing = true;
    private bool _closingForExit;
    private nint _handle;
    private nint _workAreaMonitor;
    private bool _sizeMoveActive;
    private bool _fitAfterSizeMove;
    private bool _workAreaFitQueued;

    public SettingsWindow()
    {
        InitializeComponent();
        ObsBrowserSourceUrl.Text = ObsBrowserSource.Url;
        _minimumWidth = MinWidth;
        _minimumHeight = MinHeight;
        var targetArea = DesktopWindow.GetCursorPos(out var cursor) ? DesktopWindow.FindWorkArea(cursor) : null;
        if ((targetArea ?? DesktopWindow.FindPrimaryWorkArea()) is { } workArea && HasSize(workArea))
        {
            SetSizeLimits(workArea);
            Width = Math.Min(Width, workArea.WidthDip);
            Height = Math.Min(Height, WorkAreaHeightDip(workArea));
        }
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(_handle).AddHook(WindowMessage);
            QueueWorkAreaFit();
        };
        Closed += (_, _) => _handle = 0;
        IsVisibleChanged += (_, _) => QueueWorkAreaFit();
        StateChanged += (_, _) => QueueWorkAreaFit();
        DpiChanged += (_, _) => QueueWorkAreaFit();
        LocationChanged += (_, _) =>
        {
            if (_handle != 0 && DesktopWindow.MonitorForWindow(_handle) != _workAreaMonitor)
                QueueWorkAreaFit();
        };
        _synchronizing = false;
    }

    public event Action<AppSettings>? OptionsUpdated;
    public event Action? ResetPosition;
    public event Action? ResetAll;

    public void SetSettings(AppSettings settings)
    {
        var rebuildSources = PreferredSource.Items.Count == 0 || _settings.PreferredSource != settings.PreferredSource;
        _synchronizing = true;
        _settings = settings;
        LayoutOption.SelectedValue = settings.Layout;
        TextWidthSlider.Value = settings.TextWidth;
        ScrollModeOption.SelectedValue = settings.ScrollMode;
        Animation60Fps.IsChecked = settings.AnimationFrameRate == AppSettings.HighAnimationFrameRate;
        PositionLockedOption.IsChecked = settings.PositionLocked;
        ShowArtist.IsChecked = settings.ShowArtist;
        FontSizeSlider.Value = settings.FontSize;
        OpacitySlider.Value = settings.Opacity * 100;
        BarCountSlider.Value = settings.BarCount;
        SpectrumEnabled.IsChecked = settings.SpectrumEnabled;
        LiveCaptureEnabled.IsChecked = settings.LiveCaptureEnabled;
        BroadcastCaptureOption.IsChecked = settings.BroadcastCaptureEnabled;
        BroadcastBackgroundOption.SelectedValue = settings.BroadcastBackground;
        ObsBrowserSourceOption.IsChecked = settings.ObsBrowserSourceEnabled;
        SensitivitySlider.Value = settings.Sensitivity;
        TopmostOption.IsChecked = settings.Topmost;
        SetColorButton(TextColorButton, settings.TextColor);
        SetColorButton(BarColorButton, settings.BarColor);
        if (rebuildSources)
            PopulateSources();
        UpdateLabels(settings);
        _synchronizing = false;
    }

    public void SetSources(IReadOnlyList<string> sources)
    {
        if (_sources.SequenceEqual(sources, StringComparer.OrdinalIgnoreCase))
            return;
        _sources = sources.ToArray();
        PopulateSources();
    }

    public void SetStatus(string text) => PlaybackStatus.Text = text;
    public void SetSaveStatus(bool saved) => SaveStatus.Text = saved ? "" : "设置未保存";

    public void SetObsBrowserSourceStatus(bool running, string? failure = null)
    {
        CopyObsBrowserSourceUrl.IsEnabled = running;
        ObsBrowserSourceStatus.Text = running ? "运行中" : failure ?? "已关闭";
    }

    public void CloseForExit()
    {
        _closingForExit = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs args)
    {
        if (!_closingForExit)
        {
            args.Cancel = true;
            Hide();
        }
        base.OnClosing(args);
    }

    private nint WindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case EnterSizeMove:
                _sizeMoveActive = true;
                break;
            case ExitSizeMove:
                _sizeMoveActive = false;
                if (_fitAfterSizeMove)
                {
                    _fitAfterSizeMove = false;
                    QueueWorkAreaFit();
                }
                break;
            case DesktopWindow.DisplayChange:
            case DesktopWindow.SettingChange when wParam == SetWorkArea:
                QueueWorkAreaFit();
                break;
        }
        return 0;
    }

    private void QueueWorkAreaFit()
    {
        if (_sizeMoveActive)
        {
            _fitAfterSizeMove = true;
            return;
        }
        if (_workAreaFitQueued || Dispatcher.HasShutdownStarted)
            return;
        _workAreaFitQueued = true;
        // Wait for WPF to apply the native move and DPI changes before reading the HWND rectangle.
        Dispatcher.InvokeAsync(FitToCurrentWorkArea, DispatcherPriority.Loaded);
    }

    private void FitToCurrentWorkArea()
    {
        _workAreaFitQueued = false;
        if (_sizeMoveActive)
        {
            _fitAfterSizeMove = true;
            return;
        }
        if (_handle == 0 || !IsVisible || WindowState != WindowState.Normal)
            return;

        var monitor = DesktopWindow.MonitorForWindow(_handle);
        if ((DesktopWindow.GetWorkArea(monitor) ?? DesktopWindow.FindPrimaryWorkArea()) is not { } area
            || !HasSize(area))
            return;

        _workAreaMonitor = monitor;
        SetSizeLimits(area);
        // WPF can enlarge the native window immediately when its minimum dimensions increase.
        if (!DesktopWindow.GetWindowRect(_handle, out var bounds))
            return;

        var width = Math.Min(bounds.Width, area.Right - area.Left);
        var height = Math.Min(bounds.Height, area.Bottom - area.Top);
        var left = Math.Clamp(bounds.Left, area.Left, area.Right - width);
        var top = Math.Clamp(bounds.Top, area.Top, area.Bottom - height);
        if (left != bounds.Left || top != bounds.Top || width != bounds.Width || height != bounds.Height)
            DesktopWindow.MoveAndResize(_handle, left, top, width, height);
    }

    private static bool HasSize(WorkArea area) => area.Right > area.Left && area.Bottom > area.Top;

    private static double WorkAreaHeightDip(WorkArea area) => (area.Bottom - area.Top) * 96d / area.Dpi;

    private void SetSizeLimits(WorkArea area)
    {
        MinWidth = Math.Min(_minimumWidth, area.WidthDip);
        MinHeight = Math.Min(_minimumHeight, WorkAreaHeightDip(area));
    }

    private void SettingsLayoutSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var useScrollableHeaderAndFooter = args.NewSize.Height < MinimumPinnedLayoutHeight;
        if (useScrollableHeaderAndFooter == (SettingsHeader.Parent == SettingsContents))
            return;

        var resetWasFocused = ResetDefaults.IsKeyboardFocused;
        if (useScrollableHeaderAndFooter)
        {
            SettingsLayout.Children.Remove(SettingsHeader);
            SettingsLayout.Children.Remove(SettingsFooter);
            SettingsContents.Children.Insert(0, SettingsHeader);
            SettingsContents.Children.Add(SettingsFooter);
        }
        else
        {
            SettingsContents.Children.Remove(SettingsHeader);
            SettingsContents.Children.Remove(SettingsFooter);
            SettingsLayout.Children.Insert(0, SettingsHeader);
            SettingsLayout.Children.Insert(1, SettingsFooter);
        }

        if (resetWasFocused)
            ResetDefaults.Focus();
    }

    private void PopulateSources()
    {
        if (PreferredSource.IsDropDownOpen)
        {
            _sourceRefreshPending = true;
            return;
        }

        _sourceRefreshPending = false;
        var options = SourceOption.Create(_sources, _settings.PreferredSource);
        var wasSynchronizing = _synchronizing;
        _synchronizing = true;
        PreferredSource.ItemsSource = options;
        PreferredSource.SelectedItem = options.First(option => string.Equals(option.Id, _settings.PreferredSource, StringComparison.OrdinalIgnoreCase));
        _synchronizing = wasSynchronizing;
    }

    private void PreferredSourceDropDownClosed(object? sender, EventArgs args)
    {
        if (_sourceRefreshPending)
            PopulateSources();
    }

    public static string FormatSource(string source) => SourceOption.ShortName(source);

    private void OptionsChanged(object sender, RoutedEventArgs args)
    {
        if (_synchronizing || sender is not FrameworkElement control)
            return;

        var changed = control.Name switch
        {
            nameof(LayoutOption) when LayoutOption.SelectedValue is OverlayLayout layout =>
                _settings with { Layout = layout },
            nameof(TextWidthSlider) => _settings with { TextWidth = TextWidthSlider.Value },
            nameof(ScrollModeOption) when ScrollModeOption.SelectedValue is CaptionScrollMode scrollMode =>
                _settings with { ScrollMode = scrollMode },
            nameof(Animation60Fps) => _settings with
            {
                AnimationFrameRate = Animation60Fps.IsChecked == true ? AppSettings.HighAnimationFrameRate : AppSettings.DefaultAnimationFrameRate
            },
            nameof(PositionLockedOption) => _settings with { PositionLocked = PositionLockedOption.IsChecked == true },
            nameof(ShowArtist) => _settings with { ShowArtist = ShowArtist.IsChecked == true },
            nameof(FontSizeSlider) => _settings with { FontSize = FontSizeSlider.Value },
            nameof(OpacitySlider) => _settings with { Opacity = OpacitySlider.Value / 100 },
            nameof(BarCountSlider) => _settings with { BarCount = (int)BarCountSlider.Value },
            nameof(SpectrumEnabled) => _settings with { SpectrumEnabled = SpectrumEnabled.IsChecked == true },
            nameof(LiveCaptureEnabled) => _settings with { LiveCaptureEnabled = LiveCaptureEnabled.IsChecked == true },
            nameof(BroadcastCaptureOption) => _settings with { BroadcastCaptureEnabled = BroadcastCaptureOption.IsChecked == true },
            nameof(BroadcastBackgroundOption) when BroadcastBackgroundOption.SelectedValue is BroadcastBackground background =>
                _settings with { BroadcastBackground = background },
            nameof(ObsBrowserSourceOption) => _settings with { ObsBrowserSourceEnabled = ObsBrowserSourceOption.IsChecked == true },
            nameof(SensitivitySlider) => _settings with { Sensitivity = SensitivitySlider.Value },
            nameof(TopmostOption) => _settings with { Topmost = TopmostOption.IsChecked == true },
            nameof(PreferredSource) when PreferredSource.SelectedValue is string source =>
                _settings with { PreferredSource = source },
            _ => null
        };
        if (changed is not null)
            OptionsUpdated?.Invoke(changed);
    }

    private void CopyObsBrowserSourceUrl_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            Clipboard.SetText(ObsBrowserSourceUrl.Text);
            ObsBrowserSourceStatus.Text = "运行中，地址已复制";
        }
        catch (ExternalException)
        {
            ObsBrowserSourceStatus.Text = "运行中。剪贴板忙，请重试或手动复制地址。";
        }
    }

    private void UpdateLabels(AppSettings settings)
    {
        TextWidthValue.Text = $"{settings.TextWidth:0.##} DIP";
        FontSizeValue.Text = $"{settings.FontSize:0} DIP";
        OpacityValue.Text = $"{settings.Opacity:P0}";
        BarCountValue.Text = $"{settings.BarCount}";
        SensitivityValue.Text = $"{settings.Sensitivity:0.00}×";
        SpectrumOptions.IsEnabled = settings.SpectrumEnabled;
    }

    private void ChooseTextColor(object sender, RoutedEventArgs args) => ChooseColor(_settings.TextColor, color => _settings with { TextColor = color });
    private void ChooseBarColor(object sender, RoutedEventArgs args) => ChooseColor(_settings.BarColor, color => _settings with { BarColor = color });

    private void ChooseColor(string color, Func<string, AppSettings> changed)
    {
        var parsed = (Color)ColorConverter.ConvertFromString(color);
        using var dialog = new Forms.ColorDialog
        {
            AllowFullOpen = true,
            FullOpen = true,
            Color = System.Drawing.Color.FromArgb(parsed.R, parsed.G, parsed.B)
        };
        if (dialog.ShowDialog(new DialogOwner(new WindowInteropHelper(this).Handle)) == Forms.DialogResult.OK)
            OptionsUpdated?.Invoke(changed($"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}"));
    }

    private static void SetColorButton(Button button, string color)
    {
        if (button.Tag is string previous && previous == color)
            return;
        button.Tag = color;
        var swatch = new Border
        {
            Width = 16,
            Height = 16,
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.SlateGray,
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)),
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 8, 0)
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(swatch);
        content.Children.Add(new TextBlock { Text = color });
        button.Content = content;
    }

    private void DefaultPosition_Click(object sender, RoutedEventArgs args) => ResetPosition?.Invoke();
    private void ResetDefaults_Click(object sender, RoutedEventArgs args) => ResetAll?.Invoke();

    private sealed record DialogOwner(nint Handle) : Forms.IWin32Window;
}

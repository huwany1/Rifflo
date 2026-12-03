using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    // The save status and reset button need room to sit beside each other, including footer padding.
    private const double MinimumPinnedFooterWidth = 210;

    private readonly double _minimumWidth;
    private readonly double _minimumHeight;
    private readonly SliderValueEditor[] _sliderValueEditors;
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
        _sliderValueEditors =
        [
            new(TextWidthSlider, TextWidthValue, "0.##"),
            new(FontSizeSlider, FontSizeValue, "0"),
            new(OpacitySlider, OpacityValue, "0"),
            new(BarCountSlider, BarCountValue, "0"),
            new(SensitivitySlider, SensitivityValue, "0.00")
        ];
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
        SpectrumOptions.IsEnabled = settings.SpectrumEnabled;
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
        var scrollHeader = args.NewSize.Height < MinimumPinnedLayoutHeight;
        if (scrollHeader != (SettingsHeader.Parent == SettingsContents))
        {
            if (scrollHeader)
            {
                SettingsLayout.Children.Remove(SettingsHeader);
                SettingsContents.Children.Insert(0, SettingsHeader);
            }
            else
            {
                SettingsContents.Children.Remove(SettingsHeader);
                SettingsLayout.Children.Insert(0, SettingsHeader);
            }
        }

        var scrollFooter = scrollHeader || args.NewSize.Width < MinimumPinnedFooterWidth;
        if (scrollFooter == (SettingsFooter.Parent == SettingsContents))
            return;

        var resetWasFocused = ResetDefaults.IsKeyboardFocused;
        if (scrollFooter)
        {
            SettingsLayout.Children.Remove(SettingsFooter);
            SettingsContents.Children.Add(SettingsFooter);
        }
        else
        {
            SettingsContents.Children.Remove(SettingsFooter);
            SettingsLayout.Children.Insert(SettingsLayout.Children.IndexOf(SettingsOptions), SettingsFooter);
        }

        if (resetWasFocused)
            ResetDefaults.Focus();
    }

    private void ComboBoxPreviewMouseWheel(object sender, MouseWheelEventArgs args)
    {
        if (sender is not ComboBox { IsDropDownOpen: false, IsKeyboardFocusWithin: true })
            return;

        args.Handled = true;
        SettingsOptions.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
        {
            RoutedEvent = MouseWheelEvent
        });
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

    private void ResetDefaults_Click(object sender, RoutedEventArgs args)
    {
        ResetAll?.Invoke();
        foreach (var editor in _sliderValueEditors)
            editor.ShowSliderValue();
    }

    private sealed class SliderValueEditor
    {
        private readonly Slider _slider;
        private readonly TextBox _input;
        private readonly string _format;
        private bool _showingSliderValue;
        private bool _applyingInput;

        public SliderValueEditor(Slider slider, TextBox input, string format)
        {
            _slider = slider;
            _input = input;
            _format = format;
            _slider.ValueChanged += (_, _) =>
            {
                if (!_applyingInput)
                    ShowSliderValue();
            };
            _input.TextChanged += ApplyInput;
            _input.PreviewMouseLeftButtonDown += (_, args) =>
            {
                if (!_input.IsKeyboardFocusWithin && _input.Focus())
                    args.Handled = true;
            };
            _input.GotKeyboardFocus += (_, _) => _input.SelectAll();
            _input.LostKeyboardFocus += (_, _) => ShowSliderValue();
            ShowSliderValue();
        }

        public void ShowSliderValue()
        {
            var formatted = _slider.Value.ToString(_format, CultureInfo.InvariantCulture);
            if (_input.Text == formatted)
                return;

            _showingSliderValue = true;
            try
            {
                _input.Text = formatted;
            }
            finally
            {
                _showingSliderValue = false;
            }
        }

        private void ApplyInput(object sender, TextChangedEventArgs args)
        {
            if (_showingSliderValue || !_input.IsEnabled || !TryReadInput(out var value))
                return;

            // The slider applies and saves the change through OptionsChanged. Keep the typed text during that round trip.
            _applyingInput = true;
            try
            {
                _slider.Value = value;
            }
            finally
            {
                _applyingInput = false;
            }
        }

        private bool TryReadInput(out double value)
        {
            value = default;
            var text = _input.Text.AsSpan();
            if (text.IsEmpty || !char.IsAsciiDigit(text[^1]))
                return false;

            var minimum = (decimal)_slider.Minimum;
            var step = (decimal)_slider.TickFrequency;
            var point = text.IndexOf('.');
            // Reject extra fractional digits before parsing can round them to a valid tick.
            if ((point >= 0 && text[(point + 1)..].TrimEnd('0').Length > Math.Max(minimum.Scale, step.Scale)) ||
                !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ||
                number < minimum || number > (decimal)_slider.Maximum || (number - minimum) % step != 0)
                return false;

            value = (double)number;
            return true;
        }
    }

    private sealed record DialogOwner(nint Handle) : Forms.IWin32Window;
}

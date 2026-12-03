using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Rifflo.Overlay;
using Rifflo.Settings;

internal static class SettingsWindowChecks
{
    internal static void Run()
    {
        var window = new SettingsWindow();
        try
        {
            CheckOptions(window);
            CheckNumericValues(window);
            CheckAutomaticPlayerName(window);
            CheckWorkArea(window);
            CheckShortWorkArea(window);
            CheckNarrowFooter(window);
            CheckPlayerMenu(window);
        }
        finally
        {
            window.CloseForExit();
        }
        CheckMinimumSizeExpansion();
    }

    private static void CheckOptions(SettingsWindow window)
    {
        var original = AppSettings.Defaults with
        {
            TextWidth = 199.4,
            FontSize = 20.25,
            Opacity = 0.20001,
            BarCount = 19,
            Sensitivity = 1.23,
            PreferredSource = "CONTOSO!APP"
        };
        var settings = original;
        window.SetSettings(settings);
        window.OptionsUpdated += Apply;
        window.SetSources(["Contoso!App"]);

        window.ShowArtist.IsChecked = false;
        Require(settings == (original with { ShowArtist = false }),
            "A display toggle must preserve exact unrelated settings loaded from disk.");

        window.PreferredSource.SelectedIndex = 0;
        window.OpacitySlider.Value = 70;
        window.LayoutOption.SelectedValue = OverlayLayout.CaptionLeft;
        window.Animation60Fps.IsChecked = true;
        window.BroadcastCaptureOption.IsChecked = true;
        window.ObsBrowserSourceOption.IsChecked = true;
        Require(settings == (original with
        {
            ShowArtist = false,
            Opacity = 0.7,
            PreferredSource = "",
            Layout = OverlayLayout.CaptionLeft,
            AnimationFrameRate = 60,
            BroadcastCaptureEnabled = true,
            ObsBrowserSourceEnabled = true
        }), "The automatic player choice, slider, layout and feature toggles must update their individual fields.");
        window.OptionsUpdated -= Apply;
        Console.WriteLine("PASS  Settings edits preserve exact unrelated preferences");

        void Apply(AppSettings changed)
        {
            settings = changed;
            window.SetSettings(settings);
        }
    }

    private static void CheckNumericValues(SettingsWindow window)
    {
        var settings = AppSettings.Defaults with { TextWidth = 199, Sensitivity = 2 };
        window.SetSettings(settings);
        window.OptionsUpdated += Apply;
        try
        {
            window.TextWidthValue.Text = "3";
            window.TextWidthValue.Text = "32";
            Require(window.TextWidthValue.Text == "32" && window.TextWidthSlider.Value == 199 && settings.TextWidth == 199,
                "An incomplete width stays editable without changing the slider or the setting.");
            window.TextWidthValue.Text = "320";
            Require(window.TextWidthSlider.Value == 320 && settings.TextWidth == 320,
                "Completing the width immediately updates the slider and the setting.");

            window.FontSizeValue.Text = "24";
            window.OpacityValue.Text = "75";
            window.BarCountValue.Text = "25";
            Require(window.FontSizeSlider.Value == 24 && settings.FontSize == 24 &&
                window.OpacitySlider.Value == 75 && settings.Opacity == 0.75 &&
                window.BarCountSlider.Value == 25 && settings.BarCount == 25,
                "Font size, percentage opacity and bar count update their matching sliders and settings.");

            window.SensitivityValue.Text = "1";
            window.SensitivityValue.Text = "1.";
            Require(window.SensitivityValue.Text == "1." && window.SensitivitySlider.Value == 1 && settings.Sensitivity == 1,
                "A partial sensitivity value keeps its trailing decimal separator in the editor.");
            window.SensitivityValue.Text = "1.2";
            Require(window.SensitivityValue.Text == "1.2" && Math.Abs(window.SensitivitySlider.Value - 1.2) < 1e-9 &&
                Math.Abs(settings.Sensitivity - 1.2) < 1e-9,
                "A valid sensitivity value applies without padding the editor while typing.");
            window.SensitivityValue.Text = "1.23";
            Require(window.SensitivityValue.Text == "1.23" && Math.Abs(settings.Sensitivity - 1.2) < 1e-9,
                "An off-step sensitivity value remains editable without changing the setting.");
            window.SensitivityValue.Text = "1.25";
            Require(window.SensitivitySlider.Value == 1.25 && settings.Sensitivity == 1.25,
                "Correcting sensitivity to a legal step immediately updates the slider and the setting.");
        }
        finally
        {
            window.OptionsUpdated -= Apply;
        }
        Console.WriteLine("PASS  Numeric settings update their sliders immediately and allow partial or off-step text to be corrected");

        void Apply(AppSettings updated)
        {
            settings = updated;
            window.SetSettings(settings);
        }
    }

    private static void CheckAutomaticPlayerName(SettingsWindow window)
    {
        const string automaticLabel = "自动选择";
        const string executable = @"C:\Players\自动选择.exe";
        const string overlappingLabel = "自动选择（播放器）";
        var temporary = System.IO.Directory.CreateTempSubdirectory("RiffloPlayerChoice-");
        try
        {
            var store = new SettingsStore(System.IO.Path.Join(temporary.FullName, "settings.json"));
            window.SetSettings(store.Load());
            window.SetSources([automaticLabel, overlappingLabel, executable]);
            var choices = window.PreferredSource.Items.Cast<SourceOption>().ToArray();
            Require(choices[0] == new SourceOption("", automaticLabel) &&
                choices.Single(choice => choice.Id == executable).Name == executable &&
                choices.Select(choice => choice.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == choices.Length,
                "Automatic selection and the real players must have distinct labels, including a player with the fallback label as its ID.");

            window.OptionsUpdated += Persist;
            try
            {
                foreach (var id in new[] { executable, automaticLabel, overlappingLabel, "" })
                {
                    window.PreferredSource.SelectedValue = id;
                    Require(store.Load().PreferredSource == id, $"Choosing player [{id}] must persist exactly that choice.");
                }
            }
            finally
            {
                window.OptionsUpdated -= Persist;
            }

            Console.WriteLine("PASS  Automatic selection and similarly named real players stay distinct and save their own IDs");

            void Persist(AppSettings changed)
            {
                Require(store.Save(changed), "Could not save the temporary player preference.");
                window.SetSettings(changed);
            }
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static void CheckWorkArea(SettingsWindow window)
    {
        MeasureSettings(window, 375, 300);
        Require(window.SettingsOptions.ComputedHorizontalScrollBarVisibility == Visibility.Collapsed,
            "The standard minimum-width settings layout should fit without horizontal scrolling.");

        MeasureSettings(window, 240, 300);
        Require(window.SettingsOptions.ComputedHorizontalScrollBarVisibility == Visibility.Visible &&
            window.SettingsOptions.ScrollableWidth > 0 && window.TextWidthSlider.ActualWidth >= 80,
            "A narrow work area must allow scrolling to a usable text-width slider.");
        window.SettingsOptions.ScrollToRightEnd();
        PumpLayout();
        Require(window.SettingsOptions.HorizontalOffset > 0, "The right side of the narrow settings area must be reachable.");
        Console.WriteLine("PASS  A narrow settings window keeps slider controls reachable");

        var status = "正在播放 · " + new string('W', 128) + "\n暂时无法确定哪个音频属于当前播放器，正在播放预制动画。恢复后会自动切回。";
        window.SetStatus(status);
        MeasureSettings(window, 210, 300);
        Require(window.PlaybackStatus.Text == status && window.SettingsOptions.ViewportHeight >= 100 &&
            window.SettingsOptions.ScrollableHeight > 0, "A long player status must leave room to operate the settings.");
        Console.WriteLine("PASS  A long player status keeps the settings area scrollable");
    }

    private static void CheckShortWorkArea(SettingsWindow window)
    {
        // 1920×1080 at 500%, after a 48 DIP taskbar and 56×167 px of window chrome.
        var originalDpi = VisualTreeHelper.GetDpi(window.SettingsLayout);
        VisualTreeHelper.SetRootDpi(window.SettingsLayout, new DpiScale(5, 5));
        MeasureSettings(window, 372.8, 134.6);

        var scroll = window.SettingsOptions;
        Require(window.SettingsHeader.Parent == window.SettingsContents && window.SettingsFooter.Parent == window.SettingsContents &&
            scroll.ViewportHeight >= 90 && scroll.ScrollableHeight > 0,
            "A high-DPI short work area needs room to scroll past the status and reach every setting.");

        scroll.ScrollToBottom();
        PumpLayout();
        var reset = window.ResetDefaults;
        var resetBounds = reset.TransformToAncestor(scroll).TransformBounds(new Rect(reset.RenderSize));
        Require(resetBounds.Top >= 0 && resetBounds.Bottom <= scroll.ActualHeight + 1,
            "Scrolling to the end of the short window must bring the full reset button into view.");

        VisualTreeHelper.SetRootDpi(window.SettingsLayout, originalDpi);
        MeasureSettings(window, 375, 300);
        Require(window.SettingsHeader.Parent == window.SettingsLayout && window.SettingsFooter.Parent == window.SettingsLayout,
            "The header and footer should return to their pinned positions when the window has room.");
        Console.WriteLine("PASS  A 500% scaled short work area can reach every setting and the reset button");
    }

    private static void CheckNarrowFooter(SettingsWindow window)
    {
        // A portrait 900×1600 display at 500% leaves about 169×239 DIP after taskbar and window chrome.
        var originalDpi = VisualTreeHelper.GetDpi(window.SettingsLayout);
        VisualTreeHelper.SetRootDpi(window.SettingsLayout, new DpiScale(5, 5));
        window.SetSaveStatus(false);
        MeasureSettings(window, 168.8, 238.6);

        var scroll = window.SettingsOptions;
        var status = window.SaveStatus;
        var reset = window.ResetDefaults;
        Require(window.SettingsFooter.Parent == window.SettingsContents && scroll.ScrollableWidth > 0,
            "The footer must be reachable by horizontal scrolling when its controls cannot fit side by side.");
        scroll.ScrollToBottom();
        scroll.ScrollToLeftEnd();
        PumpLayout();
        var statusBounds = status.TransformToAncestor(scroll).TransformBounds(new Rect(status.RenderSize));
        Require(status.Text.Length > 0 && statusBounds.Left >= 0 && statusBounds.Right <= scroll.ActualWidth &&
            statusBounds.Top >= 0 && statusBounds.Bottom <= scroll.ActualHeight,
            "The full save failure message must be visible at the left of the footer.");

        scroll.ScrollToRightEnd();
        PumpLayout();
        var resetBounds = reset.TransformToAncestor(scroll).TransformBounds(new Rect(reset.RenderSize));
        Require(resetBounds.Left >= 0 && resetBounds.Right <= scroll.ActualWidth &&
            resetBounds.Top >= 0 && resetBounds.Bottom <= scroll.ActualHeight,
            "The full reset button must be visible at the right of the footer.");

        window.SetSaveStatus(true);
        VisualTreeHelper.SetRootDpi(window.SettingsLayout, originalDpi);
        MeasureSettings(window, 375, 300);
        Require(window.SettingsFooter.Parent == window.SettingsLayout,
            "The footer should return to its pinned position at the standard minimum width.");
        Console.WriteLine("PASS  A narrow high-DPI work area can reach the full save status and reset button");
    }

    private static void CheckPlayerMenu(SettingsWindow window)
    {
        const int popupWindowStyle = unchecked((int)0x80000000);
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        using var host = new HwndSource(new HwndSourceParameters("Settings combination fixture")
        {
            Width = 375,
            Height = 300,
            PositionX = -30000,
            PositionY = -30000,
            WindowStyle = popupWindowStyle
        });
        host.RootVisual = content;

        const string first = "Contoso!App";
        const string highlighted = "Second_vendor!App";
        const string replacement = "Second_other!App";
        window.SetSettings(AppSettings.Defaults with { PreferredSource = first });
        window.SetSources([first, highlighted]);
        window.OptionsUpdated += window.SetSettings;
        var players = window.PreferredSource;
        PumpLayout();
        Require(players.Focus() && players.IsKeyboardFocusWithin, "The player picker must be focused for the closed-dropdown wheel check.");
        var scroll = window.SettingsOptions;
        scroll.ScrollToBottom();
        PumpLayout();
        var previousOffset = scroll.VerticalOffset;
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
        {
            RoutedEvent = Mouse.PreviewMouseWheelEvent
        };
        players.RaiseEvent(wheel);
        if (!wheel.Handled)
        {
            wheel.RoutedEvent = Mouse.MouseWheelEvent;
            players.RaiseEvent(wheel);
        }
        PumpLayout();
        Require(players.SelectedValue is string selectedSource && selectedSource == first && scroll.VerticalOffset < previousOffset,
            "Wheeling over a focused but closed player picker scrolls the settings and preserves the preferred source.");
        Console.WriteLine("PASS  Mouse wheel scrolling preserves the selected player while its dropdown is closed");

        players.IsDropDownOpen = true;
        PumpLayout();
        PushKey(Key.Down);
        Require(players.ItemContainerGenerator.ContainerFromIndex(2) is ComboBoxItem { IsHighlighted: true },
            "The second real player should be highlighted by keyboard navigation.");

        window.SetSources([first, replacement]);
        PumpLayout();
        Require(players.Items[2] is SourceOption { Id: highlighted } &&
            players.ItemContainerGenerator.ContainerFromIndex(2) is ComboBoxItem { IsHighlighted: true },
            "Updating the player list while open must preserve the highlighted choice.");

        PushKey(Key.Enter);
        PumpLayout();
        Require(!players.IsDropDownOpen && players.SelectedItem is SourceOption selected && selected.Id == highlighted &&
            selected.Name.EndsWith("（未运行）", StringComparison.Ordinal) &&
            players.Items.Cast<SourceOption>().Any(option => option.Id == replacement),
            "Closing the picker must apply the latest player list and mark the chosen inactive source.");
        Console.WriteLine("PASS  Player session changes preserve keyboard selection and appear after closing the list");

        void PushKey(Key key) => players.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, host, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.KeyDownEvent
        });
    }

    private static void CheckMinimumSizeExpansion()
    {
        const int setWorkArea = 0x002F;
        const double narrowWidth = 240;
        var window = new SettingsWindow
        {
            AllowsTransparency = true,
            WindowStyle = WindowStyle.None,
            Opacity = 0,
            ShowActivated = false,
            ShowInTaskbar = false,
            IsHitTestVisible = false
        };
        try
        {
            window.Show();
            PumpLayout();
            var handle = new WindowInteropHelper(window).Handle;
            var monitor = DesktopWindow.MonitorForWindow(handle);
            if (DesktopWindow.GetWorkArea(monitor) is not { } area || window.MinWidth <= narrowWidth)
            {
                Console.WriteLine("SKIP  Checking minimum width expansion requires a wider desktop work area");
                return;
            }

            window.MinWidth = narrowWidth;
            window.Width = narrowWidth;
            PumpLayout();
            Require(DesktopWindow.GetWindowRect(handle, out var narrow), "Could not read the narrow settings window bounds.");
            DesktopWindow.MoveAndResize(handle, area.Right - narrow.Width, area.Top, narrow.Width, narrow.Height);
            PumpLayout();
            Require(DesktopWindow.GetWindowRect(handle, out narrow) && narrow.Right == area.Right &&
                DesktopWindow.MonitorForWindow(handle) == monitor, "The narrow fixture must start against the work area's right edge.");

            SendMessage(handle, DesktopWindow.SettingChange, setWorkArea, 0);
            PumpLayout();
            Require(DesktopWindow.GetWindowRect(handle, out var expanded) && expanded.Width > narrow.Width &&
                expanded.Left >= area.Left && expanded.Right <= area.Right,
                "Increasing the minimum size must clamp the expanded native rectangle to the current work area.");
            Console.WriteLine("PASS  Restoring a wider minimum keeps the expanded settings window within the work area");
        }
        finally
        {
            window.CloseForExit();
        }
    }

    private static void MeasureSettings(SettingsWindow window, double width, double height)
    {
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        PumpLayout();
    }

    private static void PumpLayout() => Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
}

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using StudyCafe.Companion.Core;

namespace StudyCafe.Companion.UI;

public partial class TimerWidgetView : UserControl
{
    private string _currentPhase = "signed_out";
    private string _currentTime = "Sign in";
    private int _participantCount = 0;
    private bool _isPaused = false;
    private bool _isSignedIn = false;
    private bool _isSigningIn = false;
    private int? _preCommitRemainingSeconds;

    public event Action? SignInRequested;
    public event Action? ReopenSignInRequested;
    public event Action? CopySignInLinkRequested;
    public event Action? CancelSignInRequested;
    public event Action? SignOutRequested;
    public event Action<bool>? FocusReminderToggled;
    public event Action? PreCommitRequested;
    public event Action? CancelPreCommitRequested;

    public TimerWidgetView()
    {
        InitializeComponent();
        WidgetToolTip.CustomPopupPlacementCallback = CustomToolTipPlacement;
        Loaded += (_, _) =>
        {
            UpdateAutostartMenuState();
            UpdateFocusReminderMenuState();
            UpdatePreCommitMenuLabel();
        };
    }

    private CustomPopupPlacement[] CustomToolTipPlacement(Size popupSize, Size targetSize, Point offset)
    {
        double x = (targetSize.Width - popupSize.Width) / 2.0;
        double y = -popupSize.Height - 10.0;
        double fallbackY = targetSize.Height + 10.0;

        return new[]
        {
            new CustomPopupPlacement(new Point(x, y), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(x, fallbackY), PopupPrimaryAxis.Horizontal)
        };
    }

    public double ComputeDesiredContentWidth()
    {
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return Math.Ceiling(DesiredSize.Width);
    }

    public void UpdateAuthState(AuthStateSnapshot auth)
    {
        _isSignedIn = auth.IsSignedIn;
        _isSigningIn = auth.IsSigningIn;

        Dispatcher.Invoke(() =>
        {
            if (auth.IsSignedIn)
            {
                MenuSignIn.Visibility = Visibility.Collapsed;
                MenuCopySignInLink.Visibility = Visibility.Collapsed;
                MenuCancelSignIn.Visibility = Visibility.Collapsed;
                MenuSignOut.Visibility = Visibility.Visible;
                MenuAccount.Header = string.IsNullOrWhiteSpace(auth.UserLabel)
                    ? "Signed in"
                    : $"Signed in as {auth.UserLabel}";
                MenuAccount.Visibility = Visibility.Visible;
            }
            else
            {
                MenuSignIn.Header = auth.IsSigningIn ? "Open Sign-in Page Again" : "Sign in with Google";
                MenuSignIn.IsEnabled = true;
                MenuSignIn.Visibility = Visibility.Visible;
                MenuCopySignInLink.Visibility = auth.IsSigningIn ? Visibility.Visible : Visibility.Collapsed;
                MenuCancelSignIn.Visibility = auth.IsSigningIn ? Visibility.Visible : Visibility.Collapsed;
                MenuSignOut.Visibility = Visibility.Collapsed;
                MenuAccount.Visibility = Visibility.Collapsed;
            }
        });
    }

    public void UpdateState(string formattedTime, string phase, int participants, bool isPaused)
    {
        _currentTime = formattedTime;
        _currentPhase = phase;
        _participantCount = participants;
        _isPaused = isPaused;

        Dispatcher.Invoke(() =>
        {
            if (_preCommitRemainingSeconds is > 0)
            {
                return;
            }

            RenderTimerState(formattedTime, phase, participants, isPaused);
        });
    }

    public void UpdatePreCommitCountdown(int? remainingSeconds)
    {
        _preCommitRemainingSeconds = remainingSeconds is > 0 ? remainingSeconds : null;

        Dispatcher.Invoke(() =>
        {
            UpdatePreCommitMenuLabel();

            if (_preCommitRemainingSeconds is { } rem and > 0)
            {
                string formatted = FormatCountdown(rem);
                TimeText.Text = formatted;
                Logo.StrokeBrush = (Brush)FindResource("PhasePreCommitBrush");
                WidgetToolTip.Content = $"Study Cafe • Finishing up ({formatted}) • Opens automatically when done";
                MenuStatus.Header = $"Study Cafe • Finishing up ({formatted})";
            }
            else
            {
                RenderTimerState(_currentTime, _currentPhase, _participantCount, _isPaused);
            }
        });
    }

    public void RefreshSettings()
    {
        Dispatcher.Invoke(UpdatePreCommitMenuLabel);
    }

    private void UpdatePreCommitMenuLabel()
    {
        if (_preCommitRemainingSeconds is > 0)
        {
            MenuPreCommit.Header = "Cancel Auto-open Timer";
        }
        else
        {
            int mins = Math.Max(1, AppSettings.Current.FocusReminderPreCommitMinutes);
            MenuPreCommit.Header = $"Open Study Cafe in {mins} min";
        }
    }

    private static string FormatCountdown(int totalSeconds)
    {
        int safe = Math.Max(0, totalSeconds);
        int mins = safe / 60;
        int secs = safe % 60;
        return $"{mins:D2}:{secs:D2}";
    }

    private void RenderTimerState(string formattedTime, string phase, int participants, bool isPaused)
    {
            TimeText.Text = formattedTime;

            Brush phaseBrush;
            string phaseLabel;

            if (phase == "signed_out")
            {
                phaseBrush = (Brush)FindResource("PhaseIdleBrush");
                phaseLabel = "Signed out";
            }
            else if (phase == "signing_in")
            {
                phaseBrush = (Brush)FindResource("PhaseIdleBrush");
                phaseLabel = "Signing in";
            }
            else if (phase == "work")
            {
                phaseBrush = (Brush)FindResource("PhaseFocusBrush");
                phaseLabel = isPaused ? "Focus (Paused)" : "Focus";
            }
            else if (phase == "work_overtime")
            {
                phaseBrush = (Brush)FindResource("PhaseFocusBrush");
                phaseLabel = "Focus Overtime";
            }
            else if (phase == "break")
            {
                phaseBrush = (Brush)FindResource("PhaseBreakBrush");
                phaseLabel = isPaused ? "Break (Paused)" : "Break";
            }
            else if (phase == "break_ended")
            {
                phaseBrush = (Brush)FindResource("PhaseBreakEndedBrush");
                phaseLabel = isPaused ? "Break Over (Paused)" : "Break Over";
            }
            else if (phase == "left_table")
            {
                phaseBrush = (Brush)FindResource("PhaseBreakEndedBrush");
                phaseLabel = "Not at a table";
            }
            else
            {
                phaseBrush = (Brush)FindResource("PhaseBreakEndedBrush");
                phaseLabel = "Break Over";
            }

            Logo.StrokeBrush = phaseBrush;

            string personWord = participants == 1 ? "person" : "people";
            string tooltipText = phase switch
            {
                "signed_out" => "Study Cafe • Click to sign in with Google",
                "signing_in" => "Study Cafe • Complete sign-in in your browser",
                "work" => isPaused
                    ? $"Study Cafe • Focus (Paused) • {formattedTime} • {participants} {personWord} studying"
                    : $"Study Cafe • Focus ({formattedTime}) • {participants} {personWord} studying",
                "work_overtime" => $"Study Cafe • Focus Overtime ({formattedTime}) • {participants} {personWord} studying",
                "break" => isPaused
                    ? $"Study Cafe • Break (Paused) • {formattedTime} • {participants} {personWord} resting"
                    : $"Study Cafe • Break ({formattedTime}) • {participants} {personWord} resting",
                "left_table" => $"Study Cafe • Not at a table ({formattedTime})",
                _ => participants > 0
                    ? $"Study Cafe • Break Over ({formattedTime}) • {participants} {personWord} at table"
                    : $"Study Cafe • Break Over ({formattedTime}) • Ready to focus",
            };

            WidgetToolTip.Content = tooltipText;
            MenuStatus.Header = phase is "signed_out" or "signing_in"
                ? $"Study Cafe • {phaseLabel}"
                : $"Study Cafe • {phaseLabel} ({formattedTime})";
    }

    private void OnPillMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var anim = new System.Windows.Media.Animation.DoubleAnimation(1.0, TimeSpan.FromMilliseconds(80));
        HoverBorder.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void OnPillMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var anim = new System.Windows.Media.Animation.DoubleAnimation(0.0, TimeSpan.FromMilliseconds(100));
        HoverBorder.BeginAnimation(UIElement.OpacityProperty, anim);
        HoverBorder.SetResourceReference(Border.BackgroundProperty, "WidgetBackgroundHover");
        HoverBorder.SetResourceReference(Border.BorderBrushProperty, "WidgetBorderHover");
    }

    private void OnPillMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton == System.Windows.Input.MouseButton.Left)
        {
            HoverBorder.SetResourceReference(Border.BackgroundProperty, "WidgetBackgroundPressed");
            HoverBorder.SetResourceReference(Border.BorderBrushProperty, "WidgetBorderPressed");
        }
    }

    private void OnPillMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton == System.Windows.Input.MouseButton.Left)
        {
            HoverBorder.SetResourceReference(Border.BackgroundProperty, "WidgetBackgroundHover");
            HoverBorder.SetResourceReference(Border.BorderBrushProperty, "WidgetBorderHover");

            if (!_isSignedIn && _isSigningIn)
            {
                ReopenSignInRequested?.Invoke();
            }
            else if (!_isSignedIn)
            {
                SignInRequested?.Invoke();
            }
            else
            {
                OpenStudyCafeInBrowser();
            }
        }
    }

    private void OnSignInClick(object sender, RoutedEventArgs e)
    {
        if (_isSigningIn)
        {
            ReopenSignInRequested?.Invoke();
        }
        else
        {
            SignInRequested?.Invoke();
        }
    }

    private void OnCopySignInLinkClick(object sender, RoutedEventArgs e)
    {
        CopySignInLinkRequested?.Invoke();
    }

    private void OnCancelSignInClick(object sender, RoutedEventArgs e)
    {
        CancelSignInRequested?.Invoke();
    }

    private void OnSignOutClick(object sender, RoutedEventArgs e)
    {
        SignOutRequested?.Invoke();
    }

    private void OnOpenInBrowserClick(object sender, RoutedEventArgs e)
    {
        OpenStudyCafeInBrowser();
    }

    private void OnPreCommitClick(object sender, RoutedEventArgs e)
    {
        if (_preCommitRemainingSeconds is > 0)
        {
            CancelPreCommitRequested?.Invoke();
        }
        else
        {
            PreCommitRequested?.Invoke();
        }
    }

    private static void OpenStudyCafeInBrowser()
    {
        var url = AppSettings.Current.WebUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            url = AppSettings.DefaultWebUrl;
        }
        BrowserLauncher.OpenUrl(url);
    }

    private void UpdateAutostartMenuState()
    {
        MenuAutostart.IsChecked = AutostartHelper.IsEnabled();
    }

    private void UpdateFocusReminderMenuState()
    {
        MenuFocusReminder.IsChecked = AppSettings.Current.FocusReminderEnabled;
    }

    public void SetFocusReminderChecked(bool isChecked)
    {
        if (MenuFocusReminder.IsChecked != isChecked)
        {
            MenuFocusReminder.IsChecked = isChecked;
        }
    }

    private void OnAutostartClick(object sender, RoutedEventArgs e)
    {
        bool enable = MenuAutostart.IsChecked;
        AutostartHelper.SetEnabled(enable);
    }

    private void OnFocusReminderClick(object sender, RoutedEventArgs e)
    {
        bool enable = MenuFocusReminder.IsChecked;
        AppSettings.Current.FocusReminderEnabled = enable;
        AppSettings.Current.Save();
        FocusReminderToggled?.Invoke(enable);
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        AppSettings.OpenConfigFileInEditor();
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        Application.Current.Shutdown();
    }
}

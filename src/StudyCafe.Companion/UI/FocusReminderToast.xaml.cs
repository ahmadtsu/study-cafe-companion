using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using StudyCafe.Companion.Core;

namespace StudyCafe.Companion.UI;

/// <summary>
/// Non-focus-stealing Windows 11 Fluent floating reminder toast with interactive
/// action buttons, used automatically when Windows Do Not Disturb / fullscreen
/// suppresses native Windows 11 notifications or when WinRT toast delivery fails.
/// </summary>
public partial class FocusReminderToast : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const double MarginDip = 8;

    private static FocusReminderToast? _activeToast;

    private readonly DispatcherTimer _dismissTimer;
    private Action? _onStartWarmup;
    private Action? _onPreCommit;
    private bool _isClosing;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);

    public FocusReminderToast()
    {
        InitializeComponent();

        // Give plenty of time to read the reflective prompt and choose an action; pauses while hovered.
        _dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
        _dismissTimer.Tick += (_, _) =>
        {
            _dismissTimer.Stop();
            FadeOutAndClose();
        };

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _dismissTimer.Stop();
            if (ReferenceEquals(_activeToast, this))
            {
                _activeToast = null;
            }
        };
    }

    public static void ShowReminder(
        FocusReminderPrompt prompt,
        Action onStartWarmup,
        Action onPreCommit)
    {
        var toast = _activeToast;
        if (toast == null || toast._isClosing)
        {
            toast = new FocusReminderToast();
            _activeToast = toast;
            toast.UpdateContent(prompt, onStartWarmup, onPreCommit);
            toast.Show();
        }
        else
        {
            toast.UpdateContent(prompt, onStartWarmup, onPreCommit);
            toast.PositionBottomRight();
            toast._dismissTimer.Stop();
            toast._dismissTimer.Start();
        }
    }

    public static void DismissActive()
    {
        var toast = _activeToast;
        if (toast != null && !toast._isClosing)
        {
            toast.FadeOutAndClose();
        }
    }

    private void UpdateContent(
        FocusReminderPrompt prompt,
        Action onStartWarmup,
        Action onPreCommit)
    {
        TitleText.Text = prompt.Title;
        MessageText.Text = prompt.Message;
        PrimaryButton.Content = prompt.PrimaryButtonText;
        PreCommitButton.Content = prompt.PreCommitButtonText;
        _onStartWarmup = onStartWarmup;
        _onPreCommit = onPreCommit;
        ToastLogo.StrokeBrush = TryFindResource("PhaseFocusBrush") as Brush
            ?? new SolidColorBrush(Color.FromRgb(0xE0, 0x6D, 0x53));
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PositionBottomRight();
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        BeginAnimation(OpacityProperty, fadeIn);
        _dismissTimer.Start();
    }

    private void PositionBottomRight()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - ActualWidth - MarginDip;
        Top = workArea.Bottom - ActualHeight - MarginDip;
    }

    private void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try { _onStartWarmup?.Invoke(); } catch { }
        FadeOutAndClose();
    }

    private void OnPreCommitClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try { _onPreCommit?.Invoke(); } catch { }
        FadeOutAndClose();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        FadeOutAndClose();
    }

    private void OnCardMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _dismissTimer.Stop();
    }

    private void OnCardMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isClosing)
        {
            _dismissTimer.Start();
        }
    }

    private void FadeOutAndClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        _dismissTimer.Stop();

        var fadeOut = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(140));
        fadeOut.Completed += (_, _) =>
        {
            try { Close(); } catch { }
        };
        BeginAnimation(OpacityProperty, fadeOut);
    }
}

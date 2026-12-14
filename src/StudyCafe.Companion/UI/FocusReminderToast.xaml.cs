using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace StudyCafe.Companion.UI;

/// <summary>
/// Non-focus-stealing Windows 11 Fluent floating reminder toast used when Windows
/// Do Not Disturb / Focus Assist suppresses native NotifyIcon balloon notifications.
/// </summary>
public partial class FocusReminderToast : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const double MarginDip = 8;

    private static FocusReminderToast? _activeToast;

    private readonly DispatcherTimer _dismissTimer;
    private Action? _onOpenBrowser;
    private bool _isClosing;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);

    public FocusReminderToast()
    {
        InitializeComponent();

        _dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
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

    public static void ShowReminder(string title, string message, Action onOpenBrowser)
    {
        var toast = _activeToast;
        if (toast == null || toast._isClosing)
        {
            toast = new FocusReminderToast();
            _activeToast = toast;
            toast.UpdateContent(title, message, onOpenBrowser);
            toast.Show();
        }
        else
        {
            toast.UpdateContent(title, message, onOpenBrowser);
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

    private void UpdateContent(string title, string message, Action onOpenBrowser)
    {
        TitleText.Text = title;
        MessageText.Text = message;
        _onOpenBrowser = onOpenBrowser;
        ToastLogo.StrokeBrush = TryFindResource("PhaseBreakEndedBrush") as Brush
            ?? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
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

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsDescendantOf(dep, CloseButton))
        {
            return;
        }

        try { _onOpenBrowser?.Invoke(); } catch { }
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

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }
}

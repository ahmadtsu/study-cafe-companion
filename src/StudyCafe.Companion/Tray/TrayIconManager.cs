using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using StudyCafe.Companion.Core;
using StudyCafe.Companion.UI;
using DrawingColor = System.Drawing.Color;
using DrawingIcon = System.Drawing.Icon;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingPen = System.Drawing.Pen;

namespace StudyCafe.Companion.Tray;

public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _accountItem;
    private readonly ToolStripMenuItem _signInItem;
    private readonly ToolStripMenuItem _copySignInLinkItem;
    private readonly ToolStripMenuItem _cancelSignInItem;
    private readonly ToolStripMenuItem _signOutItem;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly ToolStripMenuItem _focusReminderItem;
    private readonly ToolStripMenuItem _preCommitItem;
    private readonly WindowsToastService _toastService = new();
    private bool _isSigningIn;
    private int? _preCommitRemainingSeconds;
    private string _lastFormattedTime = "Sign in";
    private string _lastPhase = "signed_out";
    private int _lastParticipants;
    private bool _lastIsPaused;
    private bool _disposed;

    public event Action? SignInRequested;
    public event Action? ReopenSignInRequested;
    public event Action? CopySignInLinkRequested;
    public event Action? CancelSignInRequested;
    public event Action? SignOutRequested;
    public event Action<bool>? FocusReminderToggled;
    public event Action? PreCommitRequested;
    public event Action? CancelPreCommitRequested;

    public TrayIconManager()
    {
        _contextMenu = new ContextMenuStrip();

        _statusItem = new ToolStripMenuItem("Study Cafe • Signed out") { Enabled = false };
        _accountItem = new ToolStripMenuItem("") { Enabled = false, Visible = false };
        _contextMenu.Items.Add(_statusItem);
        _contextMenu.Items.Add(_accountItem);
        _contextMenu.Items.Add(new ToolStripSeparator());

        _signInItem = new ToolStripMenuItem("Sign in with Google", null, (_, _) =>
        {
            if (_isSigningIn) ReopenSignInRequested?.Invoke();
            else SignInRequested?.Invoke();
        });
        _copySignInLinkItem = new ToolStripMenuItem("Copy Sign-in Link", null, (_, _) => CopySignInLinkRequested?.Invoke())
        {
            Visible = false,
        };
        _cancelSignInItem = new ToolStripMenuItem("Cancel Sign-in", null, (_, _) => CancelSignInRequested?.Invoke())
        {
            Visible = false,
        };
        _signOutItem = new ToolStripMenuItem("Sign out", null, (_, _) => SignOutRequested?.Invoke())
        {
            Visible = false,
        };
        _contextMenu.Items.Add(_signInItem);
        _contextMenu.Items.Add(_copySignInLinkItem);
        _contextMenu.Items.Add(_cancelSignInItem);
        _contextMenu.Items.Add(_signOutItem);

        var openItem = new ToolStripMenuItem("Open Study Cafe in Browser", null, (_, _) => OpenInBrowser());
        _contextMenu.Items.Add(openItem);

        int preCommitMins = Math.Max(1, AppSettings.Current.FocusReminderPreCommitMinutes);
        _preCommitItem = new ToolStripMenuItem($"Open Study Cafe in {preCommitMins} min", null, (_, _) =>
        {
            if (_preCommitRemainingSeconds is > 0)
            {
                CancelPreCommitRequested?.Invoke();
            }
            else
            {
                PreCommitRequested?.Invoke();
            }
        });
        _contextMenu.Items.Add(_preCommitItem);

        _autostartItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleAutostart())
        {
            Checked = AutostartHelper.IsEnabled(),
        };
        _contextMenu.Items.Add(_autostartItem);

        _focusReminderItem = new ToolStripMenuItem("Focus Reminders", null, (_, _) => ToggleFocusReminder())
        {
            Checked = AppSettings.Current.FocusReminderEnabled,
        };
        _contextMenu.Items.Add(_focusReminderItem);

        var settingsItem = new ToolStripMenuItem("Edit Settings (settings.json)", null, (_, _) => AppSettings.OpenConfigFileInEditor());
        _contextMenu.Items.Add(settingsItem);
        _contextMenu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("Exit", null, (_, _) => Application.Current.Shutdown());
        _contextMenu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Text = "Study Cafe Companion",
            ContextMenuStrip = _contextMenu,
            Visible = true,
            Icon = GetOrCreateIcon(DrawingColor.FromArgb(255, 142, 142, 147)),
        };

        _notifyIcon.DoubleClick += (_, _) => OpenInBrowser();
        _notifyIcon.BalloonTipClicked += (_, _) => OpenInBrowser();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    private readonly Dictionary<int, (DrawingIcon Icon, nint HIcon)> _iconCache = new();
    private DrawingColor? _currentIconColor;

    public void UpdateAuthState(AuthStateSnapshot auth)
    {
        try
        {
            _isSigningIn = auth.IsSigningIn;

            if (auth.IsSignedIn)
            {
                _signInItem.Visible = false;
                _copySignInLinkItem.Visible = false;
                _cancelSignInItem.Visible = false;
                _signOutItem.Visible = true;
                _accountItem.Text = string.IsNullOrWhiteSpace(auth.UserLabel)
                    ? "Signed in"
                    : $"Signed in as {auth.UserLabel}";
                _accountItem.Visible = true;
            }
            else
            {
                _signInItem.Text = auth.IsSigningIn ? "Open Sign-in Page Again" : "Sign in with Google";
                _signInItem.Enabled = true;
                _signInItem.Visible = true;
                _copySignInLinkItem.Visible = auth.IsSigningIn;
                _cancelSignInItem.Visible = auth.IsSigningIn;
                _signOutItem.Visible = false;
                _accountItem.Visible = false;
            }
        }
        catch (Exception ex)
        {
            App.Log($"TrayIconManager.UpdateAuthState error: {ex.Message}");
        }
    }

    public void UpdateStatus(string formattedTime, string phase, int participants, bool isPaused)
    {
        _lastFormattedTime = formattedTime;
        _lastPhase = phase;
        _lastParticipants = participants;
        _lastIsPaused = isPaused;

        if (_preCommitRemainingSeconds is > 0)
        {
            return;
        }

        RenderStatus(formattedTime, phase, participants, isPaused);
    }

    public void UpdatePreCommitCountdown(int? remainingSeconds)
    {
        _preCommitRemainingSeconds = remainingSeconds is > 0 ? remainingSeconds : null;
        UpdatePreCommitMenuLabel();

        try
        {
            if (_preCommitRemainingSeconds is { } rem and > 0)
            {
                string formatted = $"{rem / 60:D2}:{rem % 60:D2}";
                _statusItem.Text = $"Study Cafe • Finishing up ({formatted})";
                _notifyIcon.Text = $"Study Cafe: Finishing up ({formatted})";

                var amberColor = DrawingColor.FromArgb(255, 232, 168, 56);
                if (_currentIconColor != amberColor)
                {
                    _currentIconColor = amberColor;
                    _notifyIcon.Icon = GetOrCreateIcon(amberColor);
                }
            }
            else
            {
                RenderStatus(_lastFormattedTime, _lastPhase, _lastParticipants, _lastIsPaused);
            }
        }
        catch (Exception ex)
        {
            App.Log($"TrayIconManager.UpdatePreCommitCountdown error: {ex.Message}");
        }
    }

    public void RefreshSettings()
    {
        UpdatePreCommitMenuLabel();
    }

    private void UpdatePreCommitMenuLabel()
    {
        if (_preCommitRemainingSeconds is > 0)
        {
            _preCommitItem.Text = "Cancel Auto-open Timer";
        }
        else
        {
            int mins = Math.Max(1, AppSettings.Current.FocusReminderPreCommitMinutes);
            _preCommitItem.Text = $"Open Study Cafe in {mins} min";
        }
    }

    private void RenderStatus(string formattedTime, string phase, int participants, bool isPaused)
    {
        try
        {
            string phaseLabel = phase switch
            {
                "signed_out" => "Signed out",
                "signing_in" => "Signing in",
                "work" => isPaused ? "Focus (Paused)" : "Focus",
                "work_overtime" => "Focus Overtime",
                "break" => isPaused ? "Break (Paused)" : "Break",
                "break_ended" => isPaused ? "Break Over (Paused)" : "Break Over",
                "left_table" => "Not at a table",
                _ => "Break Over",
            };

            DrawingColor iconColor = phase switch
            {
                "signed_out" or "signing_in" => DrawingColor.FromArgb(255, 142, 142, 147),
                "work" or "work_overtime" => DrawingColor.FromArgb(255, 224, 109, 83),
                "break" => DrawingColor.FromArgb(255, 94, 170, 141),
                _ => DrawingColor.FromArgb(255, 239, 68, 68),
            };

            _statusItem.Text = phase is "signed_out" or "signing_in"
                ? $"Study Cafe • {phaseLabel}"
                : $"Study Cafe • {phaseLabel} ({formattedTime})";

            var text = phase is "signed_out" or "signing_in"
                ? $"Study Cafe: {phaseLabel}"
                : $"Study Cafe: {phaseLabel} ({formattedTime})";

            _notifyIcon.Text = text.Length > 63
                ? $"Study Cafe: {formattedTime}"
                : text;

            if (_currentIconColor != iconColor)
            {
                _currentIconColor = iconColor;
                _notifyIcon.Icon = GetOrCreateIcon(iconColor);
            }
        }
        catch (Exception ex)
        {
            App.Log($"TrayIconManager.UpdateStatus error: {ex.Message}");
        }
    }

    private DrawingIcon GetOrCreateIcon(DrawingColor strokeColor)
    {
        int key = strokeColor.ToArgb();
        if (_iconCache.TryGetValue(key, out var cached))
        {
            return cached.Icon;
        }

        using var bmp = new DrawingBitmap(32, 32);
        using var g = DrawingGraphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using var pen = new DrawingPen(strokeColor, 2.5f);
        g.DrawEllipse(pen, 2, 2, 28, 28);
        g.DrawEllipse(pen, 8, 8, 16, 16);
        g.DrawEllipse(pen, 13, 13, 6, 6);

        var hIcon = bmp.GetHicon();
        var icon = DrawingIcon.FromHandle(hIcon);
        _iconCache[key] = (icon, hIcon);
        return icon;
    }

    private static void OpenInBrowser()
    {
        var url = AppSettings.Current.WebUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            url = AppSettings.DefaultWebUrl;
        }
        BrowserLauncher.OpenUrl(url);
    }

    private void ToggleAutostart()
    {
        bool newState = !_autostartItem.Checked;
        _autostartItem.Checked = newState;
        AutostartHelper.SetEnabled(newState);
    }

    private void ToggleFocusReminder()
    {
        bool newState = !_focusReminderItem.Checked;
        _focusReminderItem.Checked = newState;
        AppSettings.Current.FocusReminderEnabled = newState;
        AppSettings.Current.Save();
        FocusReminderToggled?.Invoke(newState);
    }

    public void SetFocusReminderChecked(bool isChecked)
    {
        if (_focusReminderItem.Checked != isChecked)
        {
            _focusReminderItem.Checked = isChecked;
        }
    }

    private const int QunsAcceptsNotifications = 5;
    private const ulong WnfShelQuietHoursActiveProfileChanged = 0x0D83063EA3BF1C75UL;

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryWnfStateData(
        ref ulong stateName,
        nint typeId,
        nint explicitScope,
        out uint changeStamp,
        byte[] buffer,
        ref uint bufferSize);

    internal static bool IsWindowsSuppressingBalloonTips(out string reason)
    {
        try
        {
            using var pushKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\PushNotifications");
            if (pushKey?.GetValue("ToastEnabled") is int toastEnabled && toastEnabled == 0)
            {
                reason = "ToastEnabled=0";
                return true;
            }
        }
        catch { }

        try
        {
            ulong stateName = WnfShelQuietHoursActiveProfileChanged;
            byte[] buf = new byte[16];
            uint size = (uint)buf.Length;
            int status = NtQueryWnfStateData(ref stateName, nint.Zero, nint.Zero, out _, buf, ref size);
            if (status == 0 && size >= 4)
            {
                int profile = BitConverter.ToInt32(buf, 0);
                if (profile != 0)
                {
                    reason = $"DoNotDisturb(profile={profile})";
                    return true;
                }
            }
        }
        catch { }

        try
        {
            if (SHQueryUserNotificationState(out int quns) == 0 && quns != QunsAcceptsNotifications)
            {
                reason = $"QUNS={quns}";
                return true;
            }
        }
        catch { }

        reason = "ok";
        return false;
    }

    public void ShowFocusReminderNotification(
        FocusReminderPrompt prompt,
        Action onStartWarmup,
        Action onPreCommit)
    {
        try
        {
            bool suppressed = IsWindowsSuppressingBalloonTips(out string reason);
            App.Log($"[FocusReminder] Displaying check-in #{prompt.ReminderNumber} ({prompt.ActiveMinutes}m): windowsSuppressed={suppressed} ({reason})");

            if (suppressed)
            {
                FocusReminderToast.ShowReminder(prompt, onStartWarmup, onPreCommit);
                return;
            }

            void ShowFallbackOnUiThread()
            {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                {
                    dispatcher.BeginInvoke(() => FocusReminderToast.ShowReminder(prompt, onStartWarmup, onPreCommit));
                }
                else
                {
                    FocusReminderToast.ShowReminder(prompt, onStartWarmup, onPreCommit);
                }
            }

            bool deliveredNatively = _toastService.TryShowReminder(
                prompt,
                onStartWarmup,
                onPreCommit,
                ShowFallbackOnUiThread);

            if (!deliveredNatively)
            {
                FocusReminderToast.ShowReminder(prompt, onStartWarmup, onPreCommit);
            }
        }
        catch (Exception ex)
        {
            App.Log($"TrayIconManager.ShowFocusReminderNotification error: {ex.Message}");
            try
            {
                FocusReminderToast.ShowReminder(prompt, onStartWarmup, onPreCommit);
            }
            catch { }
        }
    }

    public void DismissActiveReminders()
    {
        _toastService.DismissActive();
        FocusReminderToast.DismissActive();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();

        foreach (var pair in _iconCache.Values)
        {
            try { pair.Icon.Dispose(); } catch { }
            try { DestroyIcon(pair.HIcon); } catch { }
        }
        _iconCache.Clear();
    }
}

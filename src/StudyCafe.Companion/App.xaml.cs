using System.Diagnostics;
using System.IO;
using System.Windows;
using StudyCafe.Companion.Core;
using StudyCafe.Companion.Input;
using StudyCafe.Companion.Taskbar;
using StudyCafe.Companion.Themes;
using StudyCafe.Companion.Tray;
using StudyCafe.Companion.UI;

namespace StudyCafe.Companion;

public partial class App : Application
{
    private const string MutexName = "Global\\StudyCafeCompanionMutex_ahmadtsu";
    private Mutex? _mutex;
    private ThemeWatcher? _themeWatcher;
    private TimerCountdownEngine? _timerEngine;
    private TaskbarWindow? _taskbarWindow;
    private TrayIconManager? _trayManager;
    private SupabaseAuthService? _authService;
    private SupabaseRealtimeService? _supabaseService;
    private FocusReminderEngine? _focusReminderEngine;
    private GlobalInputHook? _inputHook;
    private string _latestPhase = "signed_out";
    private int _latestParticipants;

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StudyCafe.Companion", "companion.log");

    public static void Log(string message)
    {
        try
        {
            var dir = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            Log($"[FATAL] CurrentDomain Unhandled: {args.ExceptionObject}");
        };

        DispatcherUnhandledException += (s, args) =>
        {
            Log($"[FATAL] Dispatcher Unhandled: {args.Exception}");
            args.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            Log($"[ERROR] UnobservedTask: {args.Exception}");
            args.SetObserved();
        };

        Log("App starting...");

        NativeTaskbar.EnsureInteractiveDesktop();
        if (!NativeTaskbar.EnsureRunningOnInteractiveDesktop(e.Args))
        {
            Shutdown();
            return;
        }

        if (e.Args.Contains("--test-toast"))
        {
            base.OnStartup(e);
            using var theme = new ThemeWatcher();
            ApplyTheme(theme.Current.IsLight);

            var prompt = FocusReminderPromptProvider.Build(
                activeMinutes: 5,
                reminderNumber: 1,
                phase: "left_table",
                participants: 0,
                preCommitMinutes: AppSettings.Current.FocusReminderPreCommitMinutes);

            var toastService = new WindowsToastService();
            bool sent = !TrayIconManager.IsWindowsSuppressingBalloonTips(out _) &&
                toastService.TryShowReminder(
                    prompt,
                    onStartWarmup: () => Dispatcher.BeginInvoke(() =>
                    {
                        BrowserLauncher.OpenUrl(AppSettings.Current.WebUrl);
                        Shutdown();
                    }),
                    onPreCommit: () => Dispatcher.BeginInvoke(() => Shutdown()),
                    onFailedFallback: () => Dispatcher.BeginInvoke(() =>
                    {
                        FocusReminderToast.ShowReminder(
                            prompt,
                            () => { BrowserLauncher.OpenUrl(AppSettings.Current.WebUrl); Shutdown(); },
                            Shutdown);
                    }));

            if (!sent)
            {
                FocusReminderToast.ShowReminder(
                    prompt,
                    () => { BrowserLauncher.OpenUrl(AppSettings.Current.WebUrl); Shutdown(); },
                    Shutdown);
            }

            var exitTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            exitTimer.Tick += (_, _) => Shutdown();
            exitTimer.Start();
            return;
        }

        try
        {
            if (e.Args.Contains("--restart") || e.Args.Contains("-r"))
            {
                Log("Restart flag detected, terminating existing companion instances...");
                foreach (var p in Process.GetProcessesByName("StudyCafe.Companion"))
                {
                    if (p.Id != Environment.ProcessId)
                    {
                        try { p.Kill(); p.WaitForExit(1000); } catch { }
                    }
                }
            }

            _mutex = new Mutex(true, MutexName, out bool isNewInstance);
            Log($"Mutex acquired: isNewInstance={isNewInstance}");
            if (!isNewInstance)
            {
                Log("Another instance is already running. Notifying user and shutting down.");
                System.Windows.MessageBox.Show(
                    "Study Cafe Companion is already running in your Windows taskbar (next to the system tray chevron).\n\nTo restart it, right-click its widget or tray icon and choose 'Exit', or run with --restart.",
                    "Study Cafe Companion",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                Shutdown();
                return;
            }
        }
        catch (AbandonedMutexException)
        {
            Log("Mutex was abandoned by previous crashed process. Continuing.");
        }
        catch (Exception ex)
        {
            Log($"Mutex exception: {ex.Message}");
        }

        base.OnStartup(e);

        try
        {
            var settings = AppSettings.Current;
            AppSettings.StartWatching();
            AppSettings.SettingsChanged += newSettings =>
            {
                Dispatcher.Invoke(() =>
                {
                    _focusReminderEngine?.UpdateSettings(newSettings);
                    _taskbarWindow?.SetFocusReminderChecked(newSettings.FocusReminderEnabled);
                    _taskbarWindow?.RefreshSettings();
                    _trayManager?.SetFocusReminderChecked(newSettings.FocusReminderEnabled);
                    _trayManager?.RefreshSettings();
                    Log($"Settings reloaded from settings.json: InitialMins={newSettings.FocusReminderInitialMinutes}, Backoff=[{string.Join(",", newSettings.FocusReminderBackoffMinutes)}], PreCommitMins={newSettings.FocusReminderPreCommitMinutes}, Enabled={newSettings.FocusReminderEnabled}");
                });
            };
            Log("Settings loaded");

            _themeWatcher = new ThemeWatcher();
            ApplyTheme(_themeWatcher.Current.IsLight);
            _themeWatcher.Changed += (_, snapshot) => Dispatcher.Invoke(() =>
            {
                ApplyTheme(snapshot.IsLight);
            });
            Log("ThemeWatcher initialized");

            _timerEngine = new TimerCountdownEngine();
            Log("TimerCountdownEngine initialized");

            _taskbarWindow = new TaskbarWindow();
            _taskbarWindow.Initialize();
            Log("TaskbarWindow initialized and attached");

            _trayManager = new TrayIconManager();
            Log("TrayIconManager initialized");

            void OpenStudyCafeOrSignIn()
            {
                if (_authService?.CurrentSession == null)
                {
                    _ = Task.Run(async () =>
                    {
                        try { if (_authService != null) await _authService.SignInWithGoogleAsync(); }
                        catch (Exception ex) { Log($"Sign-in error: {ex.Message}"); }
                    });
                    return;
                }

                var url = AppSettings.Current.WebUrl;
                if (string.IsNullOrWhiteSpace(url))
                {
                    url = AppSettings.DefaultWebUrl;
                }
                BrowserLauncher.OpenUrl(url);
            }

            _focusReminderEngine = new FocusReminderEngine(settings);
            _focusReminderEngine.ReminderTriggered += trigger =>
            {
                Dispatcher.Invoke(() =>
                {
                    var prompt = FocusReminderPromptProvider.Build(
                        trigger.TotalActiveUnfocusedMinutes,
                        trigger.ReminderNumber,
                        _latestPhase,
                        _latestParticipants,
                        AppSettings.Current.FocusReminderPreCommitMinutes);

                    _trayManager?.ShowFocusReminderNotification(
                        prompt,
                        onStartWarmup: () => Dispatcher.BeginInvoke(() =>
                        {
                            _focusReminderEngine?.AcknowledgeOpeningCafe();
                            _trayManager?.DismissActiveReminders();
                            OpenStudyCafeOrSignIn();
                        }),
                        onPreCommit: () => Dispatcher.BeginInvoke(() =>
                        {
                            _trayManager?.DismissActiveReminders();
                            _focusReminderEngine?.StartPreCommitment();
                        }));
                });
            };
            _focusReminderEngine.PreCommitmentChanged += remainingSec =>
            {
                Dispatcher.Invoke(() =>
                {
                    _taskbarWindow?.UpdatePreCommitCountdown(remainingSec);
                    _trayManager?.UpdatePreCommitCountdown(remainingSec);
                });
            };
            _focusReminderEngine.PreCommitmentCompleted += () =>
            {
                Dispatcher.Invoke(() =>
                {
                    _trayManager?.DismissActiveReminders();
                    OpenStudyCafeOrSignIn();
                });
            };
            _focusReminderEngine.HookRecoveryRequested += () =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _inputHook?.Restart();
                });
            };

            _inputHook = new GlobalInputHook();
            _inputHook.InputActivityDetected += () =>
            {
                _focusReminderEngine.RecordInput(fromLiveHook: true);
            };
            _inputHook.Start();
            Log("GlobalInputHook and FocusReminderEngine initialized");

            _trayManager.FocusReminderToggled += enabled =>
            {
                _taskbarWindow?.SetFocusReminderChecked(enabled);
            };
            _taskbarWindow.FocusReminderToggled += enabled =>
            {
                _trayManager?.SetFocusReminderChecked(enabled);
            };

            _trayManager.PreCommitRequested += () =>
            {
                _trayManager?.DismissActiveReminders();
                _focusReminderEngine?.StartPreCommitment();
            };
            _trayManager.CancelPreCommitRequested += () => _focusReminderEngine?.CancelPreCommitment();
            _taskbarWindow.PreCommitRequested += () =>
            {
                _trayManager?.DismissActiveReminders();
                _focusReminderEngine?.StartPreCommitment();
            };
            _taskbarWindow.CancelPreCommitRequested += () => _focusReminderEngine?.CancelPreCommitment();

            _timerEngine.StateChanged += (formattedTime, phase, participants, isPaused) =>
            {
                _latestPhase = phase;
                _latestParticipants = participants;
                _focusReminderEngine?.UpdateTimerState(phase, isPaused);
                Dispatcher.Invoke(() =>
                {
                    if ((phase == "work" || phase == "work_overtime" || phase == "break") && !isPaused)
                    {
                        _trayManager?.DismissActiveReminders();
                    }
                    _taskbarWindow?.UpdateTimerState(formattedTime, phase, participants, isPaused);
                    _trayManager?.UpdateStatus(formattedTime, phase, participants, isPaused);
                });
            };

            _authService = new SupabaseAuthService(settings);
            _authService.AuthStateChanged += auth =>
            {
                Dispatcher.Invoke(() =>
                {
                    _taskbarWindow.UpdateAuthState(auth);
                    _trayManager.UpdateAuthState(auth);
                });
            };

            void TriggerSignIn()
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _authService.SignInWithGoogleAsync();
                    }
                    catch (Exception ex)
                    {
                        Log($"Sign-in error: {ex.Message}");
                    }
                });
            }

            void ReopenSignIn()
            {
                _authService.ReopenSignInBrowser();
            }

            void CopySignInLink()
            {
                var url = _authService.ActiveAuthorizeUrl;
                if (!string.IsNullOrWhiteSpace(url))
                {
                    try { System.Windows.Clipboard.SetText(url); } catch { }
                }
            }

            void CancelSignIn()
            {
                _authService.CancelSignIn();
            }

            void TriggerSignOut()
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _authService.SignOutAsync();
                    }
                    catch (Exception ex)
                    {
                        Log($"Sign-out error: {ex.Message}");
                    }
                });
            }

            _taskbarWindow.SignInRequested += TriggerSignIn;
            _taskbarWindow.ReopenSignInRequested += ReopenSignIn;
            _taskbarWindow.CopySignInLinkRequested += CopySignInLink;
            _taskbarWindow.CancelSignInRequested += CancelSignIn;
            _taskbarWindow.SignOutRequested += TriggerSignOut;
            _trayManager.SignInRequested += TriggerSignIn;
            _trayManager.ReopenSignInRequested += ReopenSignIn;
            _trayManager.CopySignInLinkRequested += CopySignInLink;
            _trayManager.CancelSignInRequested += CancelSignIn;
            _trayManager.SignOutRequested += TriggerSignOut;

            _supabaseService = new SupabaseRealtimeService(settings, _authService, _timerEngine);
            _ = Task.Run(async () =>
            {
                try
                {
                    await _supabaseService.StartAsync();
                }
                catch (Exception ex)
                {
                    Log($"Failed to start Supabase realtime: {ex.Message}");
                }
            });

            Log("App startup completed successfully");
        }
        catch (Exception ex)
        {
            Log($"Fatal startup error: {ex}");
            System.Windows.MessageBox.Show($"Study Cafe Companion encountered an error during startup:\n{ex.Message}",
                "Study Cafe Companion", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private void ApplyTheme(bool isLight)
    {
        try
        {
            var dictUri = new Uri(isLight ? "Themes/Light.xaml" : "Themes/Dark.xaml", UriKind.Relative);
            var newDict = new ResourceDictionary { Source = dictUri };

            Resources.MergedDictionaries.Clear();
            Resources.MergedDictionaries.Add(newDict);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"ApplyTheme error: {ex.Message}");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayManager?.DismissActiveReminders();
        _inputHook?.Dispose();
        _focusReminderEngine?.Dispose();
        _supabaseService?.Dispose();
        _authService?.Dispose();
        _trayManager?.Dispose();
        _themeWatcher?.Dispose();

        if (_mutex != null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch { }
            _mutex.Dispose();
        }

        base.OnExit(e);
    }
}

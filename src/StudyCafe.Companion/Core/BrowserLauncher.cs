using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using StudyCafe.Companion.Taskbar;

namespace StudyCafe.Companion.Core;

internal static class BrowserLauncher
{
    private const uint AsfwAny = 0xFFFFFFFF;

    private static readonly HashSet<string> ChromiumBrowsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "vivaldi.exe",
        "chrome.exe",
        "msedge.exe",
        "brave.exe",
        "opera.exe",
        "arc.exe",
    };

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    public static bool OpenUrl(string url, bool preferNewWindow = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            App.Log($"[Browser] Refused invalid URL: {url}");
            return false;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            return dispatcher.Invoke(() => OpenUrlOnStaThread(uri.AbsoluteUri, preferNewWindow));
        }

        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            bool ok = false;
            var staThread = new Thread(() => ok = OpenUrlOnStaThread(uri.AbsoluteUri, preferNewWindow));
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();
            staThread.Join();
            return ok;
        }

        return OpenUrlOnStaThread(uri.AbsoluteUri, preferNewWindow);
    }

    private static bool OpenUrlOnStaThread(string url, bool preferNewWindow)
    {
        try
        {
            NativeTaskbar.EnsureInteractiveDesktop();
            AllowSetForegroundWindow(AsfwAny);

            if (preferNewWindow && TryResolveDefaultBrowserExe(out var browserExe))
            {
                string exeName = Path.GetFileName(browserExe);
                if (ChromiumBrowsers.Contains(exeName))
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = browserExe,
                        UseShellExecute = false,
                    };
                    psi.ArgumentList.Add("--new-window");
                    psi.ArgumentList.Add(url);

                    var browserProc = Process.Start(psi);
                    App.Log($"[Browser] Launched {exeName} --new-window (pid={browserProc?.Id.ToString() ?? "null"}) for {GetSafeUrlSummary(url)}");
                    LogProcessExitAsync(browserProc, exeName);
                    return true;
                }
            }

            var proc = Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });

            App.Log($"[Browser] ShellExecute launched ({(proc != null ? $"pid={proc.Id}" : "delegated to shell")}) for {GetSafeUrlSummary(url)}");
            LogProcessExitAsync(proc, "ShellExecute");
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[Browser] Launch failed ({ex.Message}); trying explorer.exe fallback");
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    ArgumentList = { url },
                    UseShellExecute = false,
                });
                return true;
            }
            catch (Exception fallbackEx)
            {
                App.Log($"[Browser] explorer.exe fallback failed: {fallbackEx.Message}");
                return false;
            }
        }
    }

    internal static bool TryResolveDefaultBrowserExe(out string exePath)
    {
        exePath = "";
        try
        {
            string? progId = null;

            using (var latestKey = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoiceLatest\ProgId"))
            {
                progId = latestKey?.GetValue("ProgId") as string;
            }

            if (string.IsNullOrWhiteSpace(progId))
            {
                using var choiceKey = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
                progId = choiceKey?.GetValue("ProgId") as string;
            }

            if (string.IsNullOrWhiteSpace(progId)) return false;

            using var cmdKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            var rawCommand = cmdKey?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(rawCommand)) return false;

            var parsed = ExtractExecutablePath(rawCommand);
            if (!string.IsNullOrWhiteSpace(parsed) && File.Exists(parsed))
            {
                exePath = parsed;
                return true;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Browser] Could not resolve default browser exe: {ex.Message}");
        }

        return false;
    }

    internal static string? ExtractExecutablePath(string command)
    {
        var trimmed = command.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;

        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            return endQuote > 1 ? trimmed[1..endQuote] : null;
        }

        int space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    private static void LogProcessExitAsync(Process? proc, string label)
    {
        if (proc == null) return;
        _ = Task.Run(() =>
        {
            try
            {
                if (proc.WaitForExit(2000))
                {
                    App.Log($"[Browser] {label} (pid={proc.Id}) exited quickly with code {proc.ExitCode}");
                }
            }
            catch { }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        });
    }

    private static string GetSafeUrlSummary(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}"
            : "(invalid)";
    }
}

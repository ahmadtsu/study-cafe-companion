using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using StudyCafe.Companion.Core;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingColor = System.Drawing.Color;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingPen = System.Drawing.Pen;
using DrawingSolidBrush = System.Drawing.SolidBrush;

namespace StudyCafe.Companion.Tray;

/// <summary>
/// Sends interactive native Windows 10/11 toast notifications (with action buttons
/// and persistent reminder scenario) using WinRT ToastNotificationManager.
/// Falls back cleanly when Windows suppresses toasts or AUMID registration is unavailable.
/// </summary>
public sealed class WindowsToastService
{
    public const string AppUserModelId = "StudyCafe.Companion";
    private const string DisplayName = "Study Cafe Companion";
    private const string ToastTag = "focus_reminder";
    private const string ToastGroup = "focus";

    private const string ActionOpenCafe = "action=open_cafe";
    private const string ActionPreCommit = "action=precommit";
    private const string ToastIconFileName = "toast-icon-v2.png";

    private static string? _cachedLogoPath;
    private ToastNotification? _activeToast;
    private bool _registered;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public static void InitializeProcessIdentity()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch (Exception ex)
        {
            App.Log($"[Toast] SetCurrentProcessExplicitAppUserModelID failed: {ex.Message}");
        }
    }

    public void EnsureRegistered()
    {
        if (_registered) return;
        _registered = true;

        try
        {
            string? logoPath = EnsureLogoFileExtracted();

            using (var appKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}"))
            {
                appKey?.SetValue("DisplayName", DisplayName, RegistryValueKind.String);
                if (!string.IsNullOrWhiteSpace(logoPath) && File.Exists(logoPath))
                {
                    appKey?.SetValue("IconUri", logoPath, RegistryValueKind.String);
                }
            }

            using (var settingsKey = Registry.CurrentUser.CreateSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\{AppUserModelId}"))
            {
                settingsKey?.SetValue("ShowInActionCenter", 1, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Toast] AUMID metadata registration error: {ex.Message}");
        }
    }

    public static string BuildReminderToastXml(FocusReminderPrompt prompt)
    {
        string title = SecurityElement.Escape(prompt.Title) ?? "";
        string message = SecurityElement.Escape(prompt.Message) ?? "";
        string primaryBtn = SecurityElement.Escape(prompt.PrimaryButtonText) ?? "Open Study Cafe";
        string preCommitBtn = SecurityElement.Escape(prompt.PreCommitButtonText) ?? "Open in 10 min";

        // Do not add appLogoOverride: Windows 11 already renders our registered AUMID icon
        // in the toast header, so adding appLogoOverride duplicates the logo.
        return $"""
            <toast scenario="reminder" launch="{ActionOpenCafe}">
              <visual>
                <binding template="ToastGeneric">
                  <text>{title}</text>
                  <text>{message}</text>
                </binding>
              </visual>
              <actions>
                <action content="{primaryBtn}" arguments="{ActionOpenCafe}" activationType="foreground" />
                <action content="{preCommitBtn}" arguments="{ActionPreCommit}" activationType="foreground" />
              </actions>
            </toast>
            """;
    }

    public bool TryShowReminder(
        FocusReminderPrompt prompt,
        Action onStartWarmup,
        Action onPreCommit,
        Action onFailedFallback)
    {
        try
        {
            EnsureRegistered();
            string xmlString = BuildReminderToastXml(prompt);

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(xmlString);

            var toast = new ToastNotification(xmlDoc)
            {
                Tag = ToastTag,
                Group = ToastGroup,
            };

            toast.Activated += (_, rawArgs) =>
            {
                string arguments = (rawArgs as ToastActivatedEventArgs)?.Arguments ?? ActionOpenCafe;
                App.Log($"[Toast] Native toast activated: {arguments}");

                if (string.Equals(arguments, ActionPreCommit, StringComparison.OrdinalIgnoreCase))
                {
                    onPreCommit();
                }
                else
                {
                    onStartWarmup();
                }
            };

            toast.Dismissed += (_, args) =>
            {
                App.Log($"[Toast] Native toast dismissed: {args.Reason}");
            };

            toast.Failed += (_, args) =>
            {
                App.Log($"[Toast] Native toast delivery failed ({args.ErrorCode?.Message ?? "unknown"}); using Fluent fallback.");
                onFailedFallback();
            };

            // Keep a strong reference while active so event handlers stay alive.
            _activeToast = toast;

            var notifier = ToastNotificationManager.CreateToastNotifier(AppUserModelId);
            notifier.Show(toast);
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[Toast] Native toast exception ({ex.Message}); falling back to Fluent toast.");
            return false;
        }
    }

    public void DismissActive()
    {
        try
        {
            _activeToast = null;
            ToastNotificationManager.History.Remove(ToastTag, ToastGroup, AppUserModelId);
        }
        catch
        {
        }
    }

    private static string? EnsureLogoFileExtracted()
    {
        if (!string.IsNullOrWhiteSpace(_cachedLogoPath) && File.Exists(_cachedLogoPath))
        {
            return _cachedLogoPath;
        }

        try
        {
            Directory.CreateDirectory(AppSettings.AppDataDirectory);
            string targetPath = Path.Combine(AppSettings.AppDataDirectory, ToastIconFileName);
            if (!File.Exists(targetPath))
            {
                RenderCrispToastIcon(targetPath);
            }

            if (File.Exists(targetPath))
            {
                _cachedLogoPath = targetPath;
                return targetPath;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Toast] Could not generate toast icon: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Renders a sharp 128x128 two-tone badge (terracotta circle with crisp white Study Cafe rings).
    /// Using two contrasting colors prevents Windows 11 from auto-tinting the header icon into
    /// monochrome system accent blue and keeps edges crisp across all DPI scaling factors.
    /// </summary>
    internal static void RenderCrispToastIcon(string outputPath)
    {
        const int size = 128;
        using var bmp = new DrawingBitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = DrawingGraphics.FromImage(bmp);
        g.Clear(DrawingColor.Transparent);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;

        // Clean circular terracotta badge
        using var badgeBrush = new DrawingSolidBrush(DrawingColor.FromArgb(255, 224, 109, 83));
        g.FillEllipse(badgeBrush, 4f, 4f, size - 8f, size - 8f);

        // Crisp white Study Cafe concentric rings + center dot
        using var ringPen = new DrawingPen(DrawingColor.White, 9.5f);
        g.DrawEllipse(ringPen, 24f, 24f, 80f, 80f);
        g.DrawEllipse(ringPen, 42f, 42f, 44f, 44f);

        using var dotBrush = new DrawingSolidBrush(DrawingColor.White);
        g.FillEllipse(dotBrush, 56f, 56f, 16f, 16f);

        bmp.Save(outputPath, ImageFormat.Png);
    }
}

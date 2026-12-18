using System.Security;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Lat3ncyToolbox.Core.SystemInfra;

/// <summary>
/// Native WinRT toast notifications (&lt;50ms, zero PowerShell cold-start, zero temp .ps1 runner files).
/// Replaces `shared/notify/toast.ps1` and `tools/raycast-scripts/_lib/notify.ps1`.
/// </summary>
public static class ToastService
{
    private const string DefaultAppId =
        @"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe";

    public static bool Show(string title, string message, bool silent = true, string? appId = null)
    {
        try
        {
            string safeTitle = SecurityElement.Escape(title ?? string.Empty) ?? string.Empty;
            string safeMessage = SecurityElement.Escape(message ?? string.Empty) ?? string.Empty;
            string audioTag = silent ? "<audio silent=\"true\"/>" : "";
            string xmlText =
                $"<toast duration=\"short\"><visual><binding template=\"ToastGeneric\">" +
                $"<text>{safeTitle}</text><text>{safeMessage}</text>" +
                $"</binding></visual>{audioTag}</toast>";

            var doc = new XmlDocument();
            doc.LoadXml(xmlText);
            var toast = new ToastNotification(doc);
            var notifier = ToastNotificationManager.CreateToastNotifier(appId ?? DefaultAppId);
            notifier.Show(toast);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

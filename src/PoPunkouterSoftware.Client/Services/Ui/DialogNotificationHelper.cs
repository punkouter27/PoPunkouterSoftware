using Radzen;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Standardized Radzen <see cref="NotificationService"/> toasts.
/// </summary>
public sealed class DialogNotificationHelper(NotificationService notifications)
{
    private readonly NotificationService _notifications = notifications;

    public void Success(string summary, string detail) =>
        _notifications.Notify(NotificationSeverity.Success, summary, detail);

    public void Warning(string summary, string detail) =>
        _notifications.Notify(NotificationSeverity.Warning, summary, detail);

    public void Error(string summary, string detail) =>
        _notifications.Notify(NotificationSeverity.Error, summary, detail);
}

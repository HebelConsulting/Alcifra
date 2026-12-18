using CommunityToolkit.Mvvm.ComponentModel;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.ViewModels;

// A row in the notifications bell flyout (ADR "Notification viewer + click-through"). IsRead is observable so a
// click can un-bold it in place; DocumentId/DocumentParentId drive click-through navigation.
public sealed partial class NotificationRowViewModel : ObservableObject
{
    public NotificationRowViewModel(NotificationsClient.NotificationInfo n)
    {
        Notification = n;
        Id = n.Id;
        // System-written text resolves in the reader's language from its closed token (#2472); the literal
        // title/body the server stored remains the fallback for older and module-provided notifications.
        var title = SystemText.ResolveOrFallback(n.Title, n.SystemTitleToken, n.SystemArguments, Strings.Get);
        // Digest suffix "(×N)" when this notification coalesced several events (ADR "Notification digest / coalescing").
        Title = n.EventCount > 1 ? $"{title} (×{n.EventCount})" : title;
        Body = SystemText.ResolveOrFallback(n.Body, n.SystemBodyToken, n.SystemArguments, Strings.Get);
        DocumentId = n.DocumentId;
        DocumentParentId = n.DocumentParentId;
        When = n.CreatedAt.InZone(SessionTimeZone.Current).DateTime.ToString("g");
        _isRead = n.IsRead;
    }

    // The row the server sent — "mark read" follows its own `read` address (ADR 0543/0555).
    public NotificationsClient.NotificationInfo Notification { get; }

    public Guid Id { get; }
    public string Title { get; }
    public string Body { get; }
    public Guid? DocumentId { get; }
    public Guid? DocumentParentId { get; }
    public string When { get; }

    [ObservableProperty] private bool _isRead;
}

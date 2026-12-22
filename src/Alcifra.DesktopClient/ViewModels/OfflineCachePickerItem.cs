using System.Globalization;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Localization;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.ViewModels;

/// <summary>
/// One intact lazy cache as the logon window's offline-copy picker lists it (ADR 1235, ADR 1245): anchor, server,
/// caller, saved-at, size and whether pending offline edits are kept inside.
/// </summary>
public sealed class OfflineCachePickerItem
{
    public OfflineCachePickerItem(OfflineLazyCacheInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!info.IsIntact || info.Identity is not { } identity)
        {
            throw new OfflineLazyCacheException("The offline-copy picker lists intact caches only.");
        }

        Info = info;
        Identity = identity;
    }

    public OfflineLazyCacheInfo Info { get; }

    public OfflineLazyCacheIdentity Identity { get; }

    public string AnchorName => Identity.AnchorName;

    public string ApiRoot => Identity.ApiRoot;

    public string CallerEmail => Identity.CallerEmail;

    public long SizeBytes => Info.SizeBytes;

    public bool HasPendingJournal => Info.HasPendingJournal;

    public string SizeText => HumanFileSize.Format(Info.SizeBytes);

    public string SavedText => Info.SavedAt is { } saved
        ? string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflineCopySavedAt"),
            saved.InZone(SessionTimeZone.Current).DateTime.ToString("g", CultureInfo.CurrentCulture))
        : string.Empty;

    public string PendingText => Info.HasPendingJournal ? Strings.Get("OfflineCopyPendingEdits") : string.Empty;
}

/// <summary>The user-facing wording for lazy-cache fill and bookkeeping reports (ADR 1245), shared by the logon picker and the workbench status.</summary>
public static class OfflineCacheCopyText
{
    /// <summary>The status shown after a Work offline fill: what was saved or refreshed, its size, and what was kept/removed.</summary>
    public static string FillSummary(OfflineLazyCacheFillReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var headline = string.Format(CultureInfo.CurrentCulture,
            Strings.Get(report.Created ? "OfflineCacheFillCreated" : "OfflineCacheFillUpdated"),
            report.Identity.AnchorName, HumanFileSize.Format(report.SizeBytes));
        return $"{headline} {BookkeepingSummary(report.Bookkeeping)}";
    }

    /// <summary>How many caches were kept and removed, with both sizes.</summary>
    public static string BookkeepingSummary(OfflineLazyCacheReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var kept = report.Kept.Count(k => k.Reason != OfflineLazyCacheKeepReason.Damaged);
        var keptBytes = report.Kept.Where(k => k.Reason != OfflineLazyCacheKeepReason.Damaged).Sum(k => k.SizeBytes);
        return string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflineCacheBookkeepingReport"),
            kept, HumanFileSize.Format(keptBytes), report.Removed.Count, HumanFileSize.Format(report.RemovedBytes));
    }

    /// <summary>The picker's status line: the copies still kept, and what bookkeeping removed and why.</summary>
    public static string PickerStatus(int keptCount, long keptBytes, OfflineLazyCacheReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var kept = string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflineCachePickerSummary"),
            keptCount, HumanFileSize.Format(keptBytes));
        return report.Removed.Count == 0 ? kept : $"{kept} {RemovedSummary(report)}";
    }

    /// <summary>The removed summary line, naming the expired and over-size counts.</summary>
    public static string RemovedSummary(OfflineLazyCacheReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var expired = report.Removed.Count(r => r.Reason == OfflineLazyCacheRemovalReason.Expired);
        var overSize = report.Removed.Count(r => r.Reason == OfflineLazyCacheRemovalReason.OverSize);
        var removed = string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflineCachePickerRemoved"),
            report.Removed.Count, HumanFileSize.Format(report.RemovedBytes));
        var reasons = string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflineCacheRemovedReasons"), expired, overSize);
        return $"{removed} {reasons}";
    }
}

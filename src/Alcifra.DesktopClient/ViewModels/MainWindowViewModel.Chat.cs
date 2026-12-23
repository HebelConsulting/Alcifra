using Alcifra.DesktopClient.Services;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

// The document's comment thread (ADR 0222) and the identity card opened from a message in it (ADR 0544):
// loading the thread, replying, posting, and showing who wrote a message.
//
// Named to MATCH the web client's Home.Chat.razor.cs, which holds the same subject. ADR 0511 asks that a
// web/desktop pair be reviewed as a single surface, and that is only possible when both halves can be found
// under one name.
//
// The card belongs WITH the thread rather than beside it: ShowAuthorCardAsync takes a ChatMessageViewModel --
// it answers "who wrote this message", which is a question only the thread raises. It had a heading of its own
// ("Author identity card") that then covered external links and the whole thread as well, so the heading
// described three of its members and none of the eighty after them (#941).
public sealed partial class MainWindowViewModel
{
    // The card currently shown in the author flyout. One at a time, so a single property serves every message.
    [ObservableProperty]
    private UserCardViewModel? _authorCard;

    [ObservableProperty]
    private bool _authorCardFailed;

    // Opens the card for a message's author by FOLLOWING the href the message advertised — the client never
    // builds that URL (ADR 0543). Only reachable from a message that has a card: an automation's name is not
    // a button at all.
    [RelayCommand]
    private async Task ShowAuthorCardAsync(ChatMessageViewModel? message)
    {
        AuthorCard = null;
        AuthorCardFailed = false;

        if (message?.AuthorCardHref is not { } href || _api is null)
        {
            return;
        }

        var loaded = await _api.Profile.GetUserCardAsync(href);
        if (loaded is not { } result)
        {
            AuthorCardFailed = true;
            return;
        }

        AuthorCard = new UserCardViewModel
        {
            DisplayName = result.Card.DisplayName,
            Email = result.Card.Email,
            IsActive = result.Card.IsActive,
            Photo = result.Photo,
        };
    }

    private async Task LoadCommentsAsync(string chatHref)
    {
        var thread = await _api!.Documents.GetChatAsync(chatHref);
        var comments = thread.Messages;
        _mentionableUsersHref = thread.MentionableUsersHref;
        MentionCandidates.Clear();
        HasMentionCandidates = false;
        Comments.Clear();
        foreach (var vm in ChatMessageViewModel.Threaded(comments, c => new ChatMessageViewModel
        {
            Id = c.Id,
            AuthorName = c.AuthorName,
            Body = c.Body,
            CreatedAt = c.CreatedAt,
            EditedAt = c.EditedAt,
            CanEdit = c.CanEdit,
            Etag = c.Etag,
            SelfHref = c.SelfHref,
            RevisionsHref = c.RevisionsHref,
            AuthorCardHref = c.AuthorCardHref,
            Kind = c.Kind,
            VersionNumber = c.VersionNumber,
            VersionComment = c.VersionComment,
            VersionCommentKind = c.VersionCommentKind,
            CanReply = c.ParentMessageId is null,
            Mentions = c.Mentions,
        }))
        {
            Comments.Add(vm);
        }
    }

    // Opens the inline reply box under one message, closing whichever was open — one conversation at a time, the
    // same rule the web client follows. Re-clicking the same message closes it, and either way the half-typed
    // text is dropped: a reply is addressed to a specific message, so carrying it to another one would misfile it.
    [RelayCommand]
    private void ToggleReply(ChatMessageViewModel? message)
    {
        if (message is null)
        {
            return;
        }

        var opening = !message.IsReplying;

        foreach (var other in Comments)
        {
            other.IsReplying = false;
            other.ReplyText = string.Empty;
        }

        message.IsReplying = opening;
    }

    [RelayCommand]
    private async Task PostReplyAsync(ChatMessageViewModel? message)
    {
        if (_api is null || _selectedDocumentId is not { } documentId
            || message is null || string.IsNullOrWhiteSpace(message.ReplyText))
        {
            return;
        }

        try
        {
            if (IsOfflineEditing)
            {
                await OfflineAddChatAsync(documentId, message.ReplyText, message.Id);
            }
            else
            {
                await _api.Documents.PostCommentAsync(DetailHref("chat"), message.ReplyText, parentCommentId: message.Id);
            }

            // Reloading rebuilds the collection, so the open reply box disappears with it — no need to reset the
            // flag on an instance that is about to be replaced.
            await LoadCommentsAsync(DetailHref("chat"));
        }
        catch (Exception e)
        {
            ReportError(string.Format(Strings.Get("StErrPostComment"), e.Message));
        }
    }

    [RelayCommand]
    private async Task PostCommentAsync()
    {
        if (_api is null || _selectedDocumentId is not { } documentId || string.IsNullOrWhiteSpace(NewComment))
        {
            return;
        }

        try
        {
            if (IsOfflineEditing)
            {
                await OfflineAddChatAsync(documentId, NewComment, null);
            }
            else
            {
                await _api.Documents.PostCommentAsync(DetailHref("chat"), NewComment, parentCommentId: null);
            }

            NewComment = string.Empty;
            await LoadCommentsAsync(DetailHref("chat"));
        }
        catch (Exception e)
        {
            ReportError(string.Format(Strings.Get("StErrPostComment"), e.Message));
        }
    }

    // ---- Editing a posted message and its revision history (#2952, ADR 1251) ------------------------------

    [RelayCommand]
    private void StartEdit(ChatMessageViewModel? message)
    {
        if (message is null || !message.CanEdit)
        {
            return;
        }

        foreach (var other in AllComments())
        {
            other.IsReplying = false;
            other.ReplyText = string.Empty;
            if (!ReferenceEquals(other, message))
            {
                other.IsEditing = false;
                other.EditText = string.Empty;
            }
        }

        message.IsEditing = true;
        message.EditText = message.Body;
        message.ShowHistory = false;
    }

    [RelayCommand]
    private void CancelChatEdit(ChatMessageViewModel? message)
    {
        if (message is null)
        {
            return;
        }

        message.IsEditing = false;
        message.EditText = string.Empty;
    }

    [RelayCommand]
    private async Task SaveEditAsync(ChatMessageViewModel? message)
    {
        if (_api is null || _selectedDocumentId is not { } documentId || message is null
            || string.IsNullOrWhiteSpace(message.EditText))
        {
            return;
        }

        try
        {
            if (IsOfflineEditing)
            {
                await OfflineEditChatAsync(documentId, message.Id, message.EditText);
            }
            else
            {
                if (message.SelfHref is not { } selfHref || message.Etag is not { } etag)
                {
                    return;
                }

                await _api.Documents.EditCommentAsync(selfHref, message.EditText, etag);
            }

            await LoadCommentsAsync(DetailHref("chat"));
        }
        catch (Exception e)
        {
            ReportError($"{Strings.Get("StErrCommentEdit")} {e.Message}");
        }
    }

    [RelayCommand]
    private async Task ToggleHistoryAsync(ChatMessageViewModel? message)
    {
        if (_api is null || message is null)
        {
            return;
        }

        if (message.ShowHistory)
        {
            message.ShowHistory = false;
            message.Revisions.Clear();
            return;
        }

        if (message.RevisionsHref is not { } revisionsHref)
        {
            return;
        }

        message.ShowHistory = true;
        message.HistoryLoading = true;
        message.Revisions.Clear();
        try
        {
            foreach (var revision in await _api.Documents.GetCommentRevisionsAsync(revisionsHref))
            {
                message.Revisions.Add(new ChatRevisionViewModel
                {
                    RevisionNumber = revision.RevisionNumber,
                    Body = revision.Body,
                    CreatedAt = revision.CreatedAt,
                    Mentions = revision.Mentions,
                });
            }
        }
        catch (Exception e)
        {
            ReportError($"{Strings.Get("ChatHistoryTitle")}: {e.Message}");
        }
        finally
        {
            message.HistoryLoading = false;
        }
    }

    private IEnumerable<ChatMessageViewModel> AllComments()
    {
        foreach (var comment in Comments)
        {
            yield return comment;
            foreach (var reply in comment.Replies)
            {
                yield return reply;
            }
        }
    }

    // ---- @-mentions (issue #383) ----------------------------------------------------------------------------

    // The picker's endpoint, as the thread advertised it (ADR 0543) — the server decides who may be addressed
    // here, because offering somebody who cannot see the document would leak the document to them.
    private string? _mentionableUsersHref;

    public ObservableCollection<DocumentsClient.MentionableUser> MentionCandidates { get; } = [];

    // An explicit bool rather than binding IsVisible straight to Count: Avalonia does not convert int to bool for
    // a visibility binding, so the picker would simply never hide.
    [ObservableProperty] private bool _hasMentionCandidates;

    // Typing drives the picker. The query is whatever follows the LAST '@' and deliberately does not stop at a
    // space — display names contain them, so "@Demo Ad" has to keep matching — which is why it is capped instead.
    private const int MentionQueryLimit = 30;

    partial void OnNewCommentChanged(string value) => Safe.Fire(() => RefreshMentionCandidatesAsync(value));

    private async Task RefreshMentionCandidatesAsync(string text)
    {
        if (_api is null || _mentionableUsersHref is not { } href || MentionQuery(text) is not { } query)
        {
            MentionCandidates.Clear();
            HasMentionCandidates = false;
            return;
        }

        var users = await _api.Documents.GetMentionableUsersAsync(href, query);

        MentionCandidates.Clear();
        foreach (var user in users)
        {
            MentionCandidates.Add(user);
        }

        HasMentionCandidates = MentionCandidates.Count > 0;
    }

    private static string? MentionQuery(string text)
    {
        var at = text.LastIndexOf('@');
        if (at < 0)
        {
            return null;
        }

        // The '@' has to start the token — otherwise an email address in the text would open the picker.
        if (at > 0 && !char.IsWhiteSpace(text[at - 1]))
        {
            return null;
        }

        var query = text[(at + 1)..];
        return query.Length > MentionQueryLimit || query.Contains('\n') ? null : query;
    }

    // Replaces the half-typed "@Dem" with the token, so what is STORED is the id and what is SHOWN is the name.
    [RelayCommand]
    private void PickMention(DocumentsClient.MentionableUser? user)
    {
        if (user is null)
        {
            return;
        }

        var at = NewComment.LastIndexOf('@');
        if (at < 0)
        {
            return;
        }

        NewComment = $"{NewComment[..at]}@[{user.Id}] ";
        MentionCandidates.Clear();
        HasMentionCandidates = false;
        MentionInserted?.Invoke();
    }

    /// <summary>
    /// A mention replaced the half-typed name: the view puts the caret after it, so typing goes on.
    /// </summary>
    /// <remarks>
    /// Replacing the box's text keeps the OLD caret position, which then lies inside the longer token, so the next
    /// keystroke landed in the middle of the mention (owner's report). Where the caret goes is the view's business,
    /// so the view model only says that it happened.
    /// </remarks>
    public event Action? MentionInserted;
}

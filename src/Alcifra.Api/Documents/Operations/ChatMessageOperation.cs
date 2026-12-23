using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Chat;
using Alcifra.Api.Errors.Exceptions.Concurrency;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Notifications;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.Api.Documents.Operations;

public sealed record ChatMessageOperationResult(
    ChatMessage Message, string DocumentName, string AuthorName, IReadOnlyList<Guid> MentionedUserIds, bool IdReassigned = false);

/// <summary>
/// The shared chat-message add operation (ADR 1230 slice 3): the online <c>POST …/chat</c> and the offline
/// write-back applier both validate, authorize, write, subscribe, notify and audit through this class.
/// </summary>
public sealed class ChatMessageOperation(
    AlcifraDbContext dbContext,
    IEffectiveRightsCalculator effectiveRightsCalculator,
    DocumentAccessService access,
    INotificationService notifications,
    IAuditRecorder audit)
{
    public async Task<ChatMessageOperationResult> AddAsync(
        Guid documentId, string body, Guid? parentMessageId, Guid? proposedId, AuditOfflineOrigin? origin, CancellationToken cancellationToken)
    {
        var document = await dbContext.Documents
            .Where(d => d.Id == documentId)
            .Select(d => new { d.TenantId, d.CreatedByUserId, d.Name })
            .SingleOrDefaultAsync(cancellationToken);
        if (document is null)
        {
            throw DocumentNotFoundException.NotFound();
        }

        if (!await access.CanSeeAsync(documentId, cancellationToken))
        {
            throw new DocumentAccessDeniedException("comment on");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new EmptyChatMessageException();
        }

        if (parentMessageId is { } parent && !await dbContext.ChatMessages
                .AnyAsync(c => c.Id == parent && c.DocumentId == documentId && c.ParentMessageId == null, cancellationToken))
        {
            throw new InvalidParentChatMessageException();
        }

        var mentionedUserIds = await ValidateMentionsAsync(documentId, body, cancellationToken);
        var (createdByUserId, createdByServiceAccountId) = access.GetCallerIdentity();
        Guid messageId;
        var reassigned = false;
        if (proposedId is { } requested && requested != Guid.Empty
            && !await dbContext.ChatMessages.IgnoreQueryFilters(["TenantFilter"]).AnyAsync(c => c.Id == requested, cancellationToken))
        {
            messageId = requested;
        }
        else
        {
            messageId = Guid.NewGuid();
            reassigned = proposedId is { } given && given != Guid.Empty;
        }

        var comment = new ChatMessage
        {
            Id = messageId,
            TenantId = document.TenantId,
            DocumentId = documentId,
            ParentMessageId = parentMessageId,
            Body = body,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        dbContext.ChatMessages.Add(comment);
        dbContext.ChatMessageRevisions.Add(new ChatMessageRevision
        {
            Id = Guid.NewGuid(),
            TenantId = document.TenantId,
            ChatMessageId = comment.Id,
            RevisionNumber = 1,
            Body = body,
            CreatedAt = comment.CreatedAt,
        });

        foreach (var mentionedId in mentionedUserIds)
        {
            dbContext.ChatMessageMentions.Add(new ChatMessageMention
            {
                Id = Guid.NewGuid(),
                TenantId = document.TenantId,
                ChatMessageId = comment.Id,
                UserId = mentionedId,
                CreatedAt = comment.CreatedAt,
            });
        }

        var alreadySubscribed = await dbContext.DocumentSubscriptions
            .Where(s => s.DocumentId == documentId && mentionedUserIds.Contains(s.UserId))
            .Select(s => s.UserId)
            .ToListAsync(cancellationToken);
        foreach (var mentionedId in mentionedUserIds.Where(id => !alreadySubscribed.Contains(id)))
        {
            dbContext.DocumentSubscriptions.Add(new DocumentSubscription
            {
                Id = Guid.NewGuid(),
                TenantId = document.TenantId,
                UserId = mentionedId,
                DocumentId = documentId,
                CreatedAt = comment.CreatedAt,
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        var authorName = createdByUserId is { } uid
            ? await dbContext.Users.Where(u => u.Id == uid).Select(u => u.DisplayName).SingleAsync(cancellationToken)
            : await dbContext.ServiceAccounts.Where(s => s.Id == createdByServiceAccountId).Select(s => s.Name).SingleAsync(cancellationToken);

        var recipientId = parentMessageId is { } pid
            ? await dbContext.ChatMessages.Where(c => c.Id == pid).Select(c => c.CreatedByUserId).SingleAsync(cancellationToken)
            : document.CreatedByUserId;

        foreach (var mentionedId in mentionedUserIds)
        {
            await notifications.NotifyAsync(mentionedId, NotificationType.ChatMentioned,
                SystemNotificationText.Of(SystemText.ChatMentionedTitle, SystemText.ChatMentionedBody,
                    ("authorName", authorName), ("documentName", document.Name)), documentId, cancellationToken);
        }

        var alreadyTold = mentionedUserIds.ToList();
        if (recipientId is { } rid && !alreadyTold.Contains(rid))
        {
            var bodyToken = parentMessageId is null ? SystemText.CommentPostedBody : SystemText.ReplyPostedBody;
            await notifications.NotifyAsync(rid, NotificationType.ChatMessagePosted,
                SystemNotificationText.Of(SystemText.NewCommentTitle, bodyToken, ("authorName", authorName), ("documentName", document.Name)),
                documentId, cancellationToken);
            alreadyTold.Add(rid);
        }

        await notifications.NotifyDocumentSubscribersAsync(documentId, NotificationType.SubscribedActivity,
            SystemNotificationText.Of(SystemText.NewCommentTitle, SystemText.CommentPostedBody,
                ("authorName", authorName), ("documentName", document.Name)),
            alreadyTold.Count > 0 ? alreadyTold : null, cancellationToken);

        await audit.RecordAsync(AuditActions.ChatMessagePosted, "Document", documentId, document.Name,
            parentMessageId is null ? "Comment posted" : "Reply posted",
            cancellationToken: cancellationToken, offlineOrigin: origin);

        return new ChatMessageOperationResult(comment, document.Name, authorName, mentionedUserIds, reassigned);
    }

    /// <summary>
    /// Edits a posted comment or reply (#2952, ADR 1251): author only, no time limit, every edit appends a
    /// ChatMessageRevision. Mentions are recomputed from the new body and newly mentioned users are subscribed;
    /// no notifications are sent for an edit. Returns the updated message.
    /// </summary>
    public async Task<ChatMessageOperationResult> EditAsync(
        Guid documentId, Guid messageId, string body, Guid? ifMatch, AuditOfflineOrigin? origin,
        CancellationToken cancellationToken, bool requireIfMatch = false)
    {
        var document = await dbContext.Documents
            .Where(d => d.Id == documentId)
            .Select(d => new { d.TenantId, d.Name })
            .SingleOrDefaultAsync(cancellationToken);
        if (document is null)
        {
            throw DocumentNotFoundException.NotFound();
        }

        if (!await access.CanSeeAsync(documentId, cancellationToken))
        {
            throw new DocumentAccessDeniedException("edit");
        }

        var comment = await dbContext.ChatMessages
            .SingleOrDefaultAsync(c => c.Id == messageId && c.DocumentId == documentId, cancellationToken)
            ?? throw new ChatMessageNotFoundException();
        if (comment.Kind != ChatMessageKind.UserPost)
        {
            throw new ChatMessageNotEditableException();
        }

        if (!IsAuthor(comment))
        {
            throw new NotChatMessageAuthorException();
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new EmptyChatMessageException();
        }

        var mentionedUserIds = await ValidateMentionsAsync(documentId, body, cancellationToken);
        if (requireIfMatch && ifMatch is null)
        {
            throw new IfMatchRequiredException();
        }

        if (ifMatch is { } expected)
        {
            dbContext.Entry(comment).Property(c => c.ConcurrencyToken).OriginalValue = expected;
        }

        var now = DateTimeOffset.UtcNow;
        var lastRevision = await dbContext.ChatMessageRevisions
            .Where(r => r.ChatMessageId == messageId)
            .Select(r => (int?)r.RevisionNumber)
            .MaxAsync(cancellationToken) ?? 0;
        if (lastRevision == 0)
        {
            // A message created before revisions existed (the migration backfills them, so this is only a
            // defensive path for a directly inserted row): preserve its original text as revision 1.
            dbContext.ChatMessageRevisions.Add(new ChatMessageRevision
            {
                Id = Guid.NewGuid(),
                TenantId = document.TenantId,
                ChatMessageId = comment.Id,
                RevisionNumber = 1,
                Body = comment.Body,
                CreatedAt = comment.CreatedAt,
            });
            lastRevision = 1;
        }

        comment.Body = body;
        comment.EditedAt = now;
        dbContext.ChatMessageRevisions.Add(new ChatMessageRevision
        {
            Id = Guid.NewGuid(),
            TenantId = document.TenantId,
            ChatMessageId = comment.Id,
            RevisionNumber = lastRevision + 1,
            Body = body,
            CreatedAt = now,
        });

        await RecomputeMentionsAsync(documentId, comment.Id, document.TenantId, now, mentionedUserIds, cancellationToken);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw EtagMismatchException.ForChatMessage();
        }

        var authorName = await ResolveAuthorNameAsync(comment.CreatedByUserId, comment.CreatedByServiceAccountId, cancellationToken);
        await audit.RecordAsync(AuditActions.ChatMessageEdited, "Document", documentId, document.Name,
            comment.ParentMessageId is null ? "Comment edited" : "Reply edited",
            cancellationToken: cancellationToken, offlineOrigin: origin);
        return new ChatMessageOperationResult(comment, document.Name, authorName, mentionedUserIds);
    }

    private async Task<IReadOnlyList<Guid>> ValidateMentionsAsync(Guid documentId, string body, CancellationToken cancellationToken)
    {
        var mentionedUserIds = ChatMentions.Parse(body);
        foreach (var mentionedId in mentionedUserIds)
        {
            var mentionedIsActive = await dbContext.Users.AnyAsync(u => u.Id == mentionedId && u.IsActive, cancellationToken);
            if (!mentionedIsActive
                || !(await effectiveRightsCalculator.GetEffectiveRightsAsync(mentionedId, documentId, cancellationToken)).CanSee)
            {
                throw new InvalidChatMentionException(mentionedId);
            }
        }

        return mentionedUserIds;
    }

    private async Task RecomputeMentionsAsync(Guid documentId, Guid messageId, Guid tenantId, DateTimeOffset now,
        IReadOnlyList<Guid> mentionedUserIds, CancellationToken cancellationToken)
    {
        var desired = mentionedUserIds.ToHashSet();
        var existing = await dbContext.ChatMessageMentions
            .Where(m => m.ChatMessageId == messageId)
            .ToListAsync(cancellationToken);
        foreach (var stale in existing.Where(m => !desired.Contains(m.UserId)))
        {
            dbContext.ChatMessageMentions.Remove(stale);
        }

        var kept = existing.Where(m => desired.Contains(m.UserId)).Select(m => m.UserId).ToHashSet();
        foreach (var mentionedId in mentionedUserIds.Where(id => !kept.Contains(id)))
        {
            dbContext.ChatMessageMentions.Add(new ChatMessageMention
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ChatMessageId = messageId,
                UserId = mentionedId,
                CreatedAt = now,
            });
        }

        // A newly mentioned user is subscribed like one mentioned in a new message; existing subscriptions are
        // left alone, including those of a user whose mention was removed from the text.
        var alreadySubscribed = await dbContext.DocumentSubscriptions
            .Where(s => s.DocumentId == documentId && mentionedUserIds.Contains(s.UserId))
            .Select(s => s.UserId)
            .ToListAsync(cancellationToken);
        foreach (var mentionedId in mentionedUserIds.Where(id => !alreadySubscribed.Contains(id)))
        {
            dbContext.DocumentSubscriptions.Add(new DocumentSubscription
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                UserId = mentionedId,
                DocumentId = documentId,
                CreatedAt = now,
            });
        }
    }

    private bool IsAuthor(ChatMessage comment)
    {
        var (userId, serviceAccountId) = access.GetCallerIdentity();
        return serviceAccountId is { } sid
            ? comment.CreatedByServiceAccountId == sid
            : userId is { } uid && comment.CreatedByUserId == uid;
    }

    private async Task<string> ResolveAuthorNameAsync(Guid? userId, Guid? serviceAccountId, CancellationToken cancellationToken) =>
        userId is { } uid
            ? await dbContext.Users.Where(u => u.Id == uid).Select(u => u.DisplayName).SingleAsync(cancellationToken)
            : await dbContext.ServiceAccounts.Where(s => s.Id == serviceAccountId).Select(s => s.Name).SingleAsync(cancellationToken);
}

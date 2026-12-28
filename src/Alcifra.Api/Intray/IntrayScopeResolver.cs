using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Acl;
using Alcifra.Infrastructure.Intray;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Intray;

/// <summary>
/// Answers the one question every intray action starts with: <i>which storage prefix is this caller allowed to
/// act in</i> — their own intray, a group intray they belong to, or another user's (ADR 0532).
/// </summary>
/// <remarks>
/// <para>
/// Extracted from <c>IntrayController</c> when the page operations (issue #487) became a second controller that
/// needs exactly this. Copying it would have been the cheap move and the wrong one: an authorization rule with
/// two implementations is an authorization rule that will be tightened in one of them, and the copy that keeps
/// the old behaviour is a hole nothing points at. One implementation, two callers.
/// </para>
/// <para>
/// Returning <c>null</c> means "not allowed here" and the caller answers 403. Whether the item actually EXISTS
/// is deliberately a separate question the caller asks afterwards, so a probe cannot use the difference between
/// 403 and 404 to learn what sits in someone else's intray.
/// </para>
/// </remarks>
public sealed class IntrayScopeResolver(
    AlcifraDbContext dbContext,
    ICurrentTenantAccessor currentTenantAccessor,
    ICurrentUserAccessor currentUserAccessor,
    IUserSystemRightsResolver userSystemRights)
{
    /// <summary>
    /// Where an item lives, and who is acting. <see cref="UserId"/> is always the CALLER — it drives filing
    /// attribution and rights checks — while <see cref="Prefix"/> is the intray being acted on, which for a group
    /// or an administered user's intray is somebody else's.
    /// </summary>
    public sealed record IntrayScope(Guid TenantId, Guid UserId, string Prefix);

    /// <summary>
    /// Who an intray item belongs to, as a listing row labels it: the group for a group intray, the user for an
    /// administered user's intray, both null for the caller's own (ADR 0532).
    /// </summary>
    public sealed record IntraySource(Guid? GroupId, string? GroupName, Guid? UserId, string? UserName)
    {
        public static IntraySource Own { get; } = new(null, null, null, null);
    }

    /// <summary>
    /// The source labels for an item addressed by <paramref name="group"/> / <paramref name="user"/> — resolved
    /// after <see cref="ResolveAsync"/> has authorized the scope, so the row an object operation returns carries
    /// the same group/user labels its listing row carries.
    /// </summary>
    public async Task<IntraySource> SourceOfAsync(Guid? group, Guid? user, CancellationToken cancellationToken)
    {
        if (group is { } groupId)
        {
            var name = await dbContext.Groups
                .Where(g => g.Id == groupId)
                .Select(g => g.Name)
                .SingleOrDefaultAsync(cancellationToken);
            return new IntraySource(groupId, name, null, null);
        }

        if (user is { } userId && userId != Caller()?.UserId)
        {
            var name = await dbContext.Users
                .Where(u => u.Id == userId)
                .Select(u => u.DisplayName)
                .SingleOrDefaultAsync(cancellationToken);
            return new IntraySource(null, null, userId, name);
        }

        return IntraySource.Own;
    }

    public (Guid TenantId, Guid UserId)? Caller() =>
        currentTenantAccessor.TenantId is { } tenantId && currentUserAccessor.UserId is { } userId
            ? (tenantId, userId)
            : null;

    public static string UserPrefix(Guid tenantId, Guid userId) => IntrayScopePrefix.ForUser(tenantId, userId);

    // A group intray is the exact peer of the per-user intray, keyed by group (ADR 0532) — implicit for every
    // group, access = effective group membership. The formula itself lives in Infrastructure, because the
    // Worker's sweep needs it too and cannot reference the Api (ADR 0576).
    public static string GroupPrefix(Guid tenantId, Guid groupId) => IntrayScopePrefix.ForGroup(tenantId, groupId);

    /// <summary>
    /// Resolves + authorizes the storage scope of an intray item addressed by name plus an optional source
    /// selector: own intray (neither set), a group intray the caller is an effective member of, or a specific
    /// user's intray — the caller's own, or any user's for a <c>CanManageIntrays</c> holder. A mask sidecar is
    /// never addressable as an item.
    /// </summary>
    public async Task<IntrayScope?> ResolveAsync(
        Guid? group,
        Guid? user,
        string name,
        CancellationToken cancellationToken)
    {
        if (Caller() is not var (tenantId, callerId) || IsMaskSidecar(name))
        {
            return null;
        }

        if (group is { } groupId)
        {
            var groups = await GroupMembershipExpansion.GetEffectiveGroupIdsForUserAsync(dbContext, callerId, cancellationToken);
            return groups.Contains(groupId) ? new IntrayScope(tenantId, callerId, GroupPrefix(tenantId, groupId)) : null;
        }

        if (user is { } userId && userId != callerId)
        {
            // Another user's intray — admin-gated (CanManageIntrays).
            return await CanManageIntraysAsync(callerId, cancellationToken)
                ? new IntrayScope(tenantId, callerId, UserPrefix(tenantId, userId))
                : null;
        }

        // Neither source (or ?user= is the caller themselves) → the caller's own intray.
        return new IntrayScope(tenantId, callerId, UserPrefix(tenantId, callerId));
    }

    public async Task<bool> CanManageIntraysAsync(Guid userId, CancellationToken cancellationToken) =>
        (await userSystemRights.GetEffectiveSystemRightsAsync(userId, cancellationToken)).CanManageIntrays;

    public static bool IsMaskSidecar(string name) =>
        name.EndsWith(IntrayPageService.MaskSidecarSuffix, StringComparison.OrdinalIgnoreCase);
}

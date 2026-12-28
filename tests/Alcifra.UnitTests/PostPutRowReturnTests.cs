using System.Reflection;
using Microsoft.AspNetCore.Mvc;

namespace Alcifra.UnitTests;

// Every POST and PUT in the core API controllers is either a ROW-RETURNING mutation or on the explicit
// exception table (ADR 1280, issue #3085):
//
//     A POST or PUT that creates or changes a resource visible in a listing returns the affected listing
//     row(s), in the same shape the listing returns — or is on the explicit exception list.
//
// WHY A GUARD AND NOT JUST THE RULE. The 2026-12-28 audit of all 198 POST/PUT actions found 47 that already
// returned their listing row, 49 that returned a stub, a 204 or a different shape, and 102 that genuinely
// produce no row. The first two groups were converted and the third classified by named category. Without a
// guard the next POST that answers 204 is invisible: nothing breaks, and the client re-lists again.
//
// WHAT IT DOES NOT CLAIM. The list records the REVIEW, not the response shape (every action returns
// IActionResult). Parity between a returned row and the listing is tested where the rows are built
// (DocumentSummaryRowBuilder/TypedEntryRowBuilder) and end-to-end for the changed families. When this fails
// on a new action: return the affected listing row(s), or add the action to Exceptions under one of the
// named categories — with its reason. Deferred is a temporary ratchet for the intray object operations
// (#3085 Slice C) and may only shrink; never add a new action to it.
public class PostPutRowReturnTests
{
    // Actions that return the affected listing row(s) (or a resource carrying `row` alongside its own shape).
    private static readonly HashSet<string> RowReturning =
    [
        "AclEntriesController.Set",
        "AclEntriesController.SetInheritance",
        "AttestationRootsController.Update",
        "AttestationRootsController.Upload",
        "BookingsController.Book",
        "BookmarksController.EnsurePersonal",
        "CertificatesController.Enrol",
        "CertificatesController.Revoke",
        "CheckoutsController.CheckInFromStash",
        "CheckoutsController.Extend",
        "ContentAudienceController.Put",
        "DocumentAnnotationsController.Create",
        "DocumentAnnotationsController.Update",
        "DocumentAppointmentController.Put",
        "DocumentChatController.Add",
        "DocumentChatController.Edit",
        "DocumentChildrenController.CreateChild",
        "DocumentContactCardController.Put",
        "DocumentDetailController.Set",
        "DocumentExternalLinksController.Create",
        "DocumentExternalLinksController.UpdateAvailability",
        "DocumentItemSourceController.PutAppointment",
        "DocumentItemSourceController.PutContact",
        "DocumentLifecycleController.CheckOut",
        "DocumentLifecycleController.Restore",
        "DocumentMetadataController.SetMask",
        "DocumentMetadataController.SetSensitivity",
        "DocumentReferencesController.Create",
        "DocumentRemindersController.Create",
        "DocumentTagsController.Set",
        "DocumentVersionsController.Finalize",
        "DocumentVersionsController.Restore",
        "DocumentVersionsController.SetDocumentDate",
        "DocumentsController.Move",
        "DocumentsController.Rename",
        "DocumentsController.SetPrimaryLocation",
        "GroupsController.AddMember",
        "GroupsController.Create",
        "GroupsController.Rename",
        "GroupsController.SetRights",
        "IntrayController.File",
        "LegalHoldsController.AddItem",
        "LegalHoldsController.Create",
        "LegalHoldsController.Release",
        "MasksController.Create",
        "ModulesController.PutActivation",
        "ModulesController.PutLicense",
        "NotebookController.CreateNote",
        "NotebookController.CreateSection",
        "NotificationsController.MarkRead",
        "PasskeysController.Register",
        "PasswordFoldersController.CreateEntry",
        "PasswordFoldersController.CreateFolder",
        "PasswordStoresController.Mine",
        "PersonalRepositoryController.Ensure",
        "PlatformAdministratorsController.Create",
        "ProtocolDevicesController.Enrol",
        "ProtocolDevicesController.Update",
        "PushRegistrationsController.Refresh",
        "PushRegistrationsController.Register",
        "RepositoriesController.Create",
        "RepositoriesController.CreateDocument",
        "RepositoriesController.Import",
        "RetentionController.Extend",
        "SavedSearchesController.Create",
        "SavedSearchesController.Update",
        "SensitivityLabelsController.Create",
        "SensitivityLabelsController.Unretire",
        "SensitivityLabelsController.Update",
        "ServiceAccountsController.Create",
        "ServiceAccountsController.Update",
        "SourceExportersController.Register",
        "SourceExportersController.Revoke",
        "TagsController.Create",
        "TagsController.Unretire",
        "TagsController.Update",
        "TenantMailDomainsController.Add",
        "TenantMailDomainsController.SetRoles",
        "TenantMailDomainsController.Verify",
        "TenantsController.Create",
        "TypedItemsController.CreateAppointment",
        "TypedItemsController.CreateContact",
        "UserIdentityAliasesController.Add",
        "UsersController.Create",
        "UsersController.Reactivate",
        "UsersController.Rename",
        "UsersController.SetEmail",
        "UsersController.SetRights",
    ];

    // The named exception taxonomy (ADR 1280). A POST/PUT is exempt only in one of these categories.
    private static readonly Dictionary<string, string[]> Exceptions = new()
    {
        // Action result resource
        ["Action result resource"] =
        [
            "AdminController.TakeOverPersonalRepository",
        ],
        // Settings resource
        ["Settings resource"] =
        [
            "AuditEventsController.SetRetention",
            "CertificateAttestationRootsController.Put",
            "CertificatePolicyController.Put",
            "CertificateSettingsController.Put",
            "ClientDiagnosticsController.SetPolicy",
            "ClientDiagnosticsController.SetUserPolicy",
            "DocumentMetadataController.SetContentsSortOrder",
            "MigrationPolicyController.Put",
            "ModulesController.PutSettings",
            "NotificationsController.SetPreferences",
            "OfflineCachePolicyController.Put",
            "PlatformSettingsController.PutPushServer",
            "ProtocolDevicesController.PutSettings",
            "TenantBrandController.AssignAsync",
            "TenantRecoveryCertificateController.Put",
            "TenantSettingsController.UpdateAuditStreaming",
            "TenantSettingsController.UpdateCapture",
            "TenantSettingsController.UpdateCheckout",
            "TenantSettingsController.UpdateExternalLinks",
            "TenantSettingsController.UpdateGeneral",
            "TenantSettingsController.UpdateMail",
            "TenantSettingsController.UpdateOutboundMail",
            "TenantSettingsController.UpdatePushServer",
            "TenantSettingsController.UpdateRecords",
            "TenantSettingsController.UpdateSecurity",
            "TenantSettingsController.UpdateStandardRepository",
            "TenantSettingsController.UpdateStorage",
        ],
        // Bulk/action result
        ["Bulk/action result"] =
        [
            "AuditEventsController.Purge",
            "DocumentBulkController.AddTags",
            "DocumentBulkController.Move",
            "DocumentBulkController.Reference",
            "DocumentBulkController.SetSensitivity",
            "NotificationsController.MarkAllRead",
            "RecycleBinController.Purge",
            "RecycleBinController.RestoreMany",
            "TagsController.Merge",
        ],
        // Protocol/auth
        ["Protocol/auth"] =
        [
            "AuthorizationController.Authorize",
            "TokenController.Exchange",
            "UserInfoController.UserInfo",
        ],
        // Owner preference
        ["Owner preference"] =
        [
            "BrandController.SelectPaletteAsync",
            "DavCollectionColorController.Set",
            "MeController.SetDeskewPreference",
            "MeController.SetPatchCodePreference",
            "MeController.SetPreferredLanguage",
            "MeController.SetRotatePreference",
            "MeController.SetTimeZone",
            "UsersController.SetMyPhoto",
            "UsersController.SetPhoto",
        ],
        // Validation/describe
        ["Validation/describe"] =
        [
            "CertificateDescriptionsController.Describe",
            "ReaderDirectoryController.Validate",
        ],
        // Security handshake
        ["Security handshake"] =
        [
            "CertificatesController.AppAttestChallenge",
            "CertificatesController.Challenge",
            "DocumentVersionEnvelopedContentController.MintDoor",
        ],
        // Draft page state
        ["Draft page state"] =
        [
            "CheckoutPagesController.Sort",
            "IntrayPagesController.Sort",
        ],
        // Upload handshake
        ["Upload handshake"] =
        [
            "CheckoutsController.UploadWorkingCopy",
            "DocumentVersionsController.CreateVersion",
            "IntrayController.CopyFromDocument",
            "IntrayController.Upload",
        ],
        // Telemetry ingest
        ["Telemetry ingest"] =
        [
            "ClientDiagnosticsController.UploadEntries",
        ],
        // Download/bulk
        ["Download/bulk"] =
        [
            "DocumentBulkController.Export",
        ],
        // Deletion/purge
        ["Deletion/purge"] =
        [
            "DocumentLifecycleController.Purge",
            "RepositoriesController.EmptyRecycleBin",
            "RetentionController.Dispose",
        ],
        // No listing column
        ["No listing column"] =
        [
            "DocumentMetadataController.SetIndexData",
            "DocumentMetadataController.SetOcrLanguages",
        ],
        // State resource
        ["State resource"] =
        [
            "DocumentOriginController.SetOrigin",
            "DocumentSubscriptionsController.Subscribe",
        ],
        // Async action
        ["Async action"] =
        [
            "DocumentSearchableController.MakeSearchable",
        ],
        // Bulk import
        ["Bulk import"] =
        [
            "DocumentTransferController.Import",
        ],
        // Action result
        ["Action result"] =
        [
            "EncryptionKeysController.Rotate",
            "EncryptionKeysController.Sweep",
            "ModulesController.RebuildProjection",
            "SearchReindexController.Trigger",
            "SearchablePdfBackfillController.Trigger",
            "TenantSettingsController.RecomputeStorage",
            "TenantSettingsController.TestAuditWebhook",
            "TenantSettingsController.TestOutboundMail",
            "TenantsController.MigrateStorage",
        ],
        // Transition
        ["Transition"] =
        [
            "MachineTransitionsController.Execute",
            "WorkflowController.Approve",
            "WorkflowController.Reassign",
            "WorkflowController.Reject",
            "WorkflowController.Release",
            "WorkflowController.Submit",
        ],
        // Sync protocol
        ["Sync protocol"] =
        [
            "OfflinePendingBatchesController.ConfirmBlob",
            "OfflinePendingBatchesController.CreateOrResume",
            "OfflineSyncBatchesController.Apply",
            "OfflineSyncBatchesController.ConfirmBlob",
            "OfflineSyncBatchesController.CreateOrResume",
            "OfflineSyncController.Verify",
        ],
        // Security ceremony
        ["Security ceremony"] =
        [
            "PasskeysController.RegisterOptions",
            "UserMfaController.EnableMfa",
            "UserMfaController.EnrollMfa",
            "UserPasswordsController.ResetPassword",
        ],
        // Audit-only
        ["Audit-only"] =
        [
            "PasswordEntriesController.Report",
        ],
        // Credential response
        ["Credential response"] =
        [
            "PlatformAdministratorsController.RotateSecret",
            "ServiceAccountsController.RotateSecret",
        ],
        // Relay protocol
        ["Relay protocol"] =
        [
            "PushRelayController.Forward",
        ],
        // Security action
        ["Security action"] =
        [
            "UserMfaController.ResetMfa",
            "UserPasswordsController.ChangeOwnPassword",
        ],
    };

    // Temporary debt for the intray object operations (#3085 Slice C): lower priority, row conversion
    // deferred. This list may only shrink.
    private static readonly Dictionary<string, string> Deferred = new()
    {
        ["IntrayController.Move"] = "Intray object operations (#3085 Slice C) — convert to return the destination IntrayItemResource row.",
        ["IntrayController.SetMask"] = "Intray object operations (#3085 Slice C) — convert to return the destination IntrayItemResource row.",
        ["IntrayPagesController.CutAtPatchCodes"] = "Intray object operations (#3085 Slice C) — convert to return the destination IntrayItemResource row.",
        ["IntrayPagesController.Deskew"] = "Intray object operations (#3085 Slice C) — convert to return the destination IntrayItemResource row.",
        ["IntrayPagesController.Join"] = "Intray object operations (#3085 Slice C) — convert to return the destination IntrayItemResource row.",
        ["IntrayPagesController.Processed"] = "Intray object operations (#3085 Slice C) — convert to return the destination IntrayItemResource row.",
        ["IntrayPagesController.Split"] = "Intray object operations (#3085 Slice C) — convert to return the destination IntrayItemResource row.",
        ["IntrayPreviousController.Restore"] = "Intray object operations (#3085 Slice C) — convert to return the destination IntrayItemResource row.",
    };

    [Fact]
    public void Every_post_and_put_is_either_row_returning_or_a_named_exception()
    {
        var actions = PostPutActions();
        Assert.True(actions.Count > 150,
            $"Only {actions.Count} POST/PUT actions found — the controller layout changed and this guard stopped seeing them.");

        var row = RowReturning.ToHashSet(StringComparer.Ordinal);
        var exceptions = Exceptions.Values.SelectMany(v => v).ToHashSet(StringComparer.Ordinal);
        var deferred = Deferred.Keys.ToHashSet(StringComparer.Ordinal);

        var overlaps = row.Intersect(exceptions).Concat(row.Intersect(deferred)).Concat(exceptions.Intersect(deferred)).ToList();
        Assert.True(overlaps.Count == 0,
            "These actions are classified more than once:\n" + string.Join("\n", overlaps.Select(a => $"  {a}")));

        var unclassified = actions.Where(a => !row.Contains(a) && !exceptions.Contains(a) && !deferred.Contains(a)).OrderBy(a => a, StringComparer.Ordinal).ToList();
        Assert.True(unclassified.Count == 0,
            "These POST/PUT actions are not classified: return the affected listing row(s) or add them to Exceptions "
            + "under one of the named categories (ADR 1280, issue #3085):\n"
            + string.Join("\n", unclassified.Select(a => $"  {a}")));

        var stale = row.Concat(exceptions).Concat(deferred).Where(a => !actions.Contains(a)).OrderBy(a => a, StringComparer.Ordinal).ToList();
        Assert.True(stale.Count == 0,
            "These classified actions no longer exist as POST/PUT actions — remove them from PostPutRowReturnTests:\n"
            + string.Join("\n", stale.Select(a => $"  {a}")));
    }

    // The ratchet: deferred is debt created once by #3085's scope split and may only fall.
    [Fact]
    public void Deferred_row_returns_only_shrink()
    {
        Assert.True(Deferred.Count <= 8,
            $"Deferred has {Deferred.Count} entries (at most 8): a deferred entry may only be removed by returning its row. "
            + "A new POST/PUT returns its listing row or joins a named exception category.");
    }

    // Every exception category is one of ADR 1280's named categories — a new umbrella needs its own decision.
    [Fact]
    public void Exception_categories_are_the_named_taxonomy()
    {
        string[] taxonomy =
        [
            "Action result resource", "Settings resource", "Bulk/action result", "Protocol/auth", "Owner preference",
            "Validation/describe", "Security handshake", "Draft page state", "Upload handshake", "Telemetry ingest",
            "Download/bulk", "Deletion/purge", "No listing column", "State resource", "Async action", "Bulk import",
            "Action result", "Transition", "Sync protocol", "Security ceremony", "Audit-only", "Credential response",
            "Relay protocol", "Security action",
        ];

        Assert.Equal(taxonomy.OrderBy(c => c, StringComparer.Ordinal), Exceptions.Keys.OrderBy(c => c, StringComparer.Ordinal));
        Assert.All(Exceptions.Values, entries => Assert.NotEmpty(entries));
    }

    // Reflection over the core API controllers: public instance methods carrying [HttpPost] or [HttpPut].
    private static HashSet<string> PostPutActions()
    {
        var assembly = typeof(Alcifra.Api.Controllers.DocumentsController).Assembly;
        var actions = new List<string>();
        foreach (var type in assembly.GetTypes().Where(t =>
            t.Namespace == "Alcifra.Api.Controllers"
            && !t.IsAbstract
            && typeof(ControllerBase).IsAssignableFrom(t)))
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttributes<HttpPostAttribute>(inherit: true).Any()
                    || method.GetCustomAttributes<HttpPutAttribute>(inherit: true).Any())
                {
                    actions.Add($"{type.Name}.{method.Name}");
                }
            }
        }

        var duplicates = actions.GroupBy(a => a, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.True(duplicates.Count == 0,
            "Two POST/PUT methods share one action key — the guard needs method+verb keys:\n"
            + string.Join("\n", duplicates.Select(d => $"  {d}")));
        return actions.ToHashSet(StringComparer.Ordinal);
    }
}

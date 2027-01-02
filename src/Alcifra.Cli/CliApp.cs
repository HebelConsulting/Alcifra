using Alcifra.Cli.Commands;
using Alcifra.Cli.Infrastructure;
using Alcifra.ConsoleLogging;
using Microsoft.Extensions.Logging;
using Spectre.Console.Cli;

// alcifra — administrative CLI for a Alcifra installation (ADR 0822). An API client and nothing else:
// it does not write configuration, seed secrets or start containers, and everything it does is an act some
// principal could also perform through a client.
namespace Alcifra.Cli;

/// <summary>
/// Builds the configured <c>alcifra</c> application.
/// </summary>
/// <remarks>
/// Its own type rather than top-level statements so the wiring can be EXERCISED. The property that needed a
/// test is not which verbs exist but where errors are written: `login` prints shell exports to stdout for
/// `eval "$(alcifra login …)"`, so anything else on stdout is something the shell will execute. An
/// unreachable installation once put `Unexpected SocketException: Connection refused` there.
/// </remarks>
public static class CliApp
{
    /// <summary>
    /// Runs alcifra: the logger lives exactly as long as the command, and is disposed before the process exits so its
    /// background writer flushes (ADR 0906, #1661). <c>--verbose</c> is taken out of the arguments before parsing: it is
    /// a property of the output, not of any command.
    /// </summary>
    public static int Run(string[] args)
    {
        var verbose = args.Contains(PlainConsoleLogging.VerboseFlag, StringComparer.Ordinal);
        using var logging = PlainConsoleLogging.CreateFactory(verbose);
        if (args.Length > 0 && args[0] is not ("login" or "logout" or "--help" or "-h"))
        {
            Alcifra.ApiClient.Login.CliSession.LoadIntoEnvironmentAsync(renew: true).GetAwaiter().GetResult();
        }

        return Build(logging).Run([.. args.Where(a => a != PlainConsoleLogging.VerboseFlag)]);
    }

    public static CommandApp Build(ILoggerFactory logging)
    {
        OfflineCliHost.Install();
        var app = new CommandApp(TypeRegistrar.WithLogging(logging));
        app.Configure(config =>
        {
            config.SetApplicationName("alcifra");

            // `--version` (issue #2556): the running tool's build, from the one implementation every surface uses. The
            // server's version is whoami's row — a flag must answer without a session, and there may be none yet.
            config.SetApplicationVersion(Alcifra.Presentation.VersionPair.Running(typeof(CliApp).Assembly));

            // EVERY error goes to STDERR, and that is load-bearing rather than tidy. `alcifra login` prints shell
            // exports to stdout so it can be used as `eval "$(alcifra login --url …)"` — so an error written to
            // stdout is an error the shell EXECUTES. Measured before this was fixed: an unreachable installation put
            // `Unexpected SocketException: Connection refused` on stdout, where eval would have run it.
            var errors = logging.CreateLogger("alcifra");

            // Four kinds of failure, told apart because calling them all the same thing is how a tool starts lying
            // about what went wrong.
            //
            //   CliException            — something the installation said; the message is written for the reader.
            //   CommandRuntimeException — Spectre's own parse/validation failure, i.e. the command line was wrong.
            //                             Found by running the PACKAGED tool: a forgotten --url printed
            //                             "Unexpected CommandRuntimeException", which tells someone they hit a bug
            //                             when they merely mistyped.
            //   HttpRequestException    — the installation could not be REACHED. A wrong URL, a stopped server or a
            //                             firewall is the most ordinary thing that can happen to a tool whose whole
            //                             job is to call one, and reporting it as an unexpected SocketException sends
            //                             the reader looking for a bug in the binary.
            //   anything else           — a real bug, and it keeps its type rather than hiding behind a friendly
            //                             sentence.
            config.SetExceptionHandler((exception, _) =>
            {
                switch (exception.GetBaseException())
                {
                    case CliException expected:
                        errors.LogError("{Message}", expected.Message);
                        break;

                    case CommandRuntimeException usage:
                        errors.LogError("{Message} Run with --help to see the options.", usage.Message);
                        break;

                    // The base exception of a refused connection is SocketException, so catching HttpRequestException
                    // alone would miss it — which is exactly how it reached the "real bug" branch.
                    case HttpRequestException or System.Net.Sockets.SocketException:
                        errors.LogError("Could not reach the installation. Check the URL, that it is running, and that this host can reach it.");
                        break;

                    case var bug:
                        errors.LogError("Unexpected {ExceptionType}: {Message}", bug.GetType().Name, bug.Message);
                        break;
                }

                // The code comes from ONE mapping (ADR 1130): a script can tell a wrong command line from an
                // unreachable installation from a refusal from a bug, because no two scenarios share a number.
                return ExitCodeFor(exception);
            });

            // Sign-in and "where am I?" sit at the top level rather than in a branch: they are what somebody reaches
            // for first, and burying them under a noun would make the tool's entry point the least discoverable part
            // of it.
            config.AddCommand<LoginCommand>("login")
                .WithDescription("Sign in through the device grant; the session is kept for this tool and apass.");
            config.AddCommand<LogoutCommand>("logout")
                .WithDescription("End the session, on the installation and on this machine.");
            config.AddCommand<LogsCommand>("logs")
                .WithDescription("Read the client diagnostics this installation collected — filter by user, level or time (#2684, ADR 1146).")
                .WithExample("logs", "--level", "Warning", "--since", "2026-12-08T08:00:00Z");
            config.AddCommand<WhoAmICommand>("whoami")
                .WithDescription("Name the installation and identity the current session acts as.");
            config.AddBranch("diagnostics", diagnostics =>
            {
                diagnostics.SetDescription("Read an instance's operational counters (platform administrator).");
                diagnostics.AddCommand<DiagnosticsMetadataCacheCommand>("metadata-cache")
                    .WithDescription("Show the metadata cache's per-kind request, hit, miss, bypass and database-load counters (ADR 1278).");
            });
            // What a sealed file is and who can open it (#2007): local, no session, no key.
            config.AddCommand<InspectCommand>("inspect")
                .WithDescription("Show what a sealed file is (envelope, signature, archive) and whom it is sealed to, without decrypting it.");

            // The caller's OWN settings. Its self-service certificate (#1353, ADR 0833) retired with the column
            // (#1970 slice 4): a reader certificate is enrolled through `certificate enrol`.
            config.AddBranch("me", me =>
            {
                me.SetDescription("The signed-in user's own settings.");
                me.AddBranch("device", device =>
                {
                    device.SetDescription("The devices that reach your mail, files, calendars and contacts, each with its own password.");
                    device.AddCommand<DeviceListCommand>("list").WithDescription("List your devices, their protocols and when each was last used.");
                    device.AddCommand<DeviceEnrolCommand>("enrol")
                        .WithDescription("Enrol a device; its password is printed once, on stdout.");
                    device.AddCommand<DeviceRevokeCommand>("revoke").WithDescription("Revoke a device; its password stops working at once.");
                });
            });

            // CERTIFICATES, the ADMINISTRATOR's surface (owner-decided): enrolling for OTHER people, in bulk,
            // from a certification authority's manifest. Deliberately not under `me` — that branch is the
            // signed-in user's own settings and writes the self-service MAIL certificate, which is a
            // different store from the reader certificates documents are addressed to (#1501).
            config.AddBranch("certificates", certificates =>
            {
                certificates.SetDescription("Reader certificates, for a tenant administrator.");
                certificates.AddCommand<CertificateListCommand>("list")
                    .WithDescription("Report what is enrolled, including what is no longer usable and why.");
                certificates.AddCommand<CertificateEnrolCommand>("enrol")
                    .WithDescription("Enrol one certificate for a named holder or the caller, or --from-card a hardware token's reader and offline-signing pair; --kem-key issues a composite key instead.");
                certificates.AddCommand<CertificateKemKeygenCommand>("kem-keygen")
                    .WithDescription("Generate a software composite reader key (ML-KEM-768 + P-256) for the authority to issue.");
                certificates.AddCommand<CertificateRevokeCommand>("revoke")
                    .WithDescription("Revoke one, by serial or thumbprint.");
                certificates.AddCommand<CertificateAttestationCommand>("attestation")
                    .WithDescription("Prove one's attestation and print it, by serial or thumbprint.");
                certificates.AddBranch("settings", certificateSettings =>
                {
                    certificateSettings.SetDescription("Whether users enrol their own, and where the \"Reader certificates\" folder is created (ADR 0936).");
                    certificateSettings.AddCommand<CertificateSettingsShowCommand>("show")
                        .WithDescription("Show the enrolment settings.");
                    certificateSettings.AddCommand<CertificateSettingsSetCommand>("set")
                        .WithDescription("Change them; what is not named keeps its value.");
                });
                certificates.AddBranch("policy", policy =>
                {
                    policy.SetDescription("What a certificate must meet before it is enrolled; the holder's e-mail address by default (ADR 0971).");
                    policy.AddCommand<CertificatePolicyShowCommand>("show")
                        .WithDescription("Show the policy, defaults included.");
                    policy.AddCommand<CertificatePolicySetCommand>("set")
                        .WithDescription("Change it; what is not named keeps its value. Applies to the next enrolment, never to what is enrolled.");
                });
                certificates.AddCommand<CertificateImportCommand>("import")
                    .WithDescription("Enrol and revoke in bulk from a CA manifest. Safe to re-run.");
                certificates.AddBranch("attestation-roots", roots =>
                {
                    roots.SetDescription("Which of the installation's attestation roots this tenant trusts; a tenant may only switch some off (ADR 0963).");
                    roots.AddCommand<CertificateAttestationRootListCommand>("list")
                        .WithDescription("List the installation's roots and whether each is trusted here.");
                    roots.AddCommand<CertificateAttestationRootDisableCommand>("disable")
                        .WithDescription("Switch a root off for this tenant.");
                    roots.AddCommand<CertificateAttestationRootEnableCommand>("enable")
                        .WithDescription("Switch a root back on for this tenant.");
                });
            });

            // The installation's trusted attestation roots (ADR 0963): a PLATFORM ADMINISTRATOR's surface, no client UI.
            config.AddBranch("attestation-roots", roots =>
            {
                roots.SetDescription("The attestation roots this installation trusts, for a platform administrator (ADR 0963).");
                roots.AddCommand<AttestationRootListCommand>("list").WithDescription("List the roots, shipped and uploaded.");
                roots.AddCommand<AttestationRootAddCommand>("add").WithDescription("Upload a root's public certificate (switched off unless --enable).");
                roots.AddCommand<AttestationRootEnableCommand>("enable").WithDescription("Trust a root.");
                roots.AddCommand<AttestationRootDisableCommand>("disable").WithDescription("Stop trusting a root; keys attested to it stop addressing anyone.");
                roots.AddCommand<AttestationRootRenameCommand>("rename").WithDescription("Rename a root.");
            });

            // The intray's recovery path (#799). The bytes an overwrite set aside have been preserved since
            // #794 and were reachable only by going into object storage by hand; this is the way back, and it
            // is here rather than in the two user interfaces because alcifra is a client too — an endpoint
            // it reaches by following a rel is complete, not a gap waiting for a button.
            config.AddBranch("intray", intray =>
            {
                intray.SetDescription("The signed-in user's intray.");
                intray.AddBranch("previous", previous =>
                {
                    previous.SetDescription("Bytes an intray overwrite set aside, and the way back to them.");
                    previous.AddCommand<IntrayPreviousListCommand>("list")
                        .WithDescription("What is recoverable, and how long is left to recover it.");
                    previous.AddCommand<IntrayPreviousRestoreCommand>("restore")
                        .WithDescription("Put one back into the intray. Reversible: what is there now is kept.");
                });
            });

            // Modules, and for now the one act a script needs that no client covers: filing a signed licence
            // and pointing the modules it names at it. Both clients already let a HUMAN do this; nothing let
            // a script, which is why the flight-school demo seeder grew its own inline copy (#1474).
            config.AddBranch("module", module =>
            {
                module.SetDescription("Modules: activation, settings and actions (tenant administrator), and uploads with a module credential.");
                module.AddCommand<ModuleListCommand>("list")
                    .WithDescription("Name the installed modules, and whether each is active for this tenant.");
                module.AddCommand<ModuleShowCommand>("show")
                    .WithDescription("Report one module: the state word alone on stdout, refused (exit 4) when it is not installed.");
                module.AddBranch("settings", moduleSettings =>
                {
                    moduleSettings.SetDescription("What a module declared it needs configuring (ADR 0772).");
                    moduleSettings.AddCommand<ModuleSettingsShowCommand>("show")
                        .WithDescription("Report the declared settings and what is configured. A secret's value is never shown.");
                    moduleSettings.AddCommand<ModuleSettingsSetCommand>("set")
                        .WithDescription("Write one setting. The value comes from --from-env, --from-file or --stdin, never an option.");
                });
                module.AddCommand<ModuleRebuildCommand>("rebuild")
                    .WithDescription("Re-derive a module's read model from documents. One projection, or all.");
                module.AddCommand<ModuleActivateCommand>("activate")
                    .WithDescription("File a vendor-signed licence and activate every module it names; or, with --module alone, activate a module that needs no licence.");
                module.AddCommand<ModuleDeactivateCommand>("deactivate")
                    .WithDescription("Turn off a module that needs no licence (ADR 0944).");
                module.AddCommand<ModuleActionCommand>("action")
                    .WithDescription("Invoke a module's action on a document. A value it reveals once is written to a file.");
                module.AddCommand<ModuleUploadCommand>("upload")
                    .WithDescription("Upload a file to a module's upload rel with a module credential (e.g. an app to the app repository).");
            });

            // Source-exporter identities (ADR 1231, slice 1): the trusted signing certificates migration and export
            // services act with. No client UI in slice 1; the tool follows the root's sourceExporters rel.
            config.AddBranch("exporter", exporter =>
            {
                exporter.SetDescription("Source exporters: trusted signing identities for migration and source-sync services (ADR 1231).");
                exporter.AddCommand<ExporterListCommand>("list")
                    .WithDescription("List the registered source exporters, live and revoked.");
                exporter.AddCommand<ExporterShowCommand>("show")
                    .WithDescription("Show one source exporter by id, name or certificate thumbprint.");
                exporter.AddCommand<ExporterRegisterCommand>("register")
                    .WithDescription("Register a signing certificate, bound to an active service account with import rights.");
                exporter.AddCommand<ExporterRevokeCommand>("revoke")
                    .WithDescription("Revoke a source exporter; its certificate is refused from then on.");
            });

            config.AddBranch("edition", edition =>
            {
                edition.SetDescription("A white-label edition: publish a release to the vendor (Licensing ADR 0022).");
                edition.AddCommand<EditionPublishCommand>("publish")
                    .WithDescription("Upload a release's images, desktop packages and manual with the edition's push key, then seal it.");
            });

            config.AddBranch("messenger", messenger =>
            {
                messenger.SetDescription("The Messenger: back up your conversations, restore them here (core #1813), and seed a chat (core #1860).");
                messenger.AddCommand<MessengerBackupCommand>("backup")
                    .WithDescription("Write your conversations to one sealed file; nothing is decrypted.");
                messenger.AddCommand<MessengerRestoreCommand>("restore")
                    .WithDescription("Restore your backup here as read-only history; restoring twice changes nothing.");
                messenger.AddCommand<MessengerDirectCommand>("direct")
                    .WithDescription("Open your one-to-one chat with a person (created on first use); prints its id.");
                messenger.AddCommand<MessengerGroupCommand>("group")
                    .WithDescription("Open a named group (an existing one is returned); prints its id.");
                messenger.AddCommand<MessengerSendCommand>("send")
                    .WithDescription("Send one sealed text message to a conversation.");
            });
            config.AddBranch("user", user =>
            {
                user.SetDescription("Users of the signed-in tenant (needs the right to manage users).");
                user.AddCommand<UserCreateCommand>("create")
                    .WithDescription("Create a user, or find the one with that e-mail; prints the id. The password comes from stdin only.");
                user.AddBranch("alias", alias =>
                {
                    alias.SetDescription("A user's identity aliases: further addresses they are known by. An alias does not sign in; Strict certificate binding accepts a certificate naming one.");
                    alias.AddCommand<UserAliasListCommand>("list").WithDescription("List a user's identity aliases.");
                    alias.AddCommand<UserAliasAddCommand>("add").WithDescription("Add an identity alias, on a verified identity domain; adding one twice changes nothing.");
                    alias.AddCommand<UserAliasRemoveCommand>("remove").WithDescription("Remove an identity alias.");
                });
            });
            config.AddBranch("mail-domain", domain =>
            {
                domain.SetDescription("The tenant's registered domains: identity (account addresses live there), receiving (mail is filed), or both.");
                domain.AddCommand<MailDomainListCommand>("list").WithDescription("List the domains with their roles.");
                domain.AddCommand<MailDomainAddCommand>("add").WithDescription("Claim a domain; prints the DNS record that proves it.");
                domain.AddCommand<MailDomainRolesCommand>("roles").WithDescription("Set a domain's roles.");
            });
            config.AddBranch("repository", repository =>
            {
                repository.SetDescription("Repositories: the root documents everything is filed under (ADR 0200).");
                repository.AddCommand<RepositoryCreateCommand>("create")
                    .WithDescription("Create a repository, or find the one of that name. Prints its id on stdout.");
            });
            config.AddBranch("document", document =>
            {
                document.SetDescription("Documents: filed with a mask and index data (ADR 1040).");
                document.AddCommand<DocumentFolderCommand>("folder")
                    .WithDescription("Create a folder wearing a mask under a parent. Prints its id on stdout.");
                document.AddCommand<DocumentReferenceCommand>("reference")
                    .WithDescription("Place a reference to a document in a folder.");
                document.AddCommand<DocumentFileCommand>("file")
                    .WithDescription("File a local file under a folder, with a mask and fields. Prints its id on stdout.");
                document.AddCommand<DocumentDeleteCommand>("delete")
                    .WithDescription("Move a document and everything under it to the recycle bin (restorable). Needs --yes.");
                document.AddCommand<DocumentListCommand>("list")
                    .WithDescription("List the repositories, or a document's children: id, folder or document, type, name.");
                document.AddCommand<DocumentArchiveCommand>("archive")
                    .WithDescription("Write a subtree as a sealed offline archive (.alcifra), sealed to you, the named members and the recovery certificate.");
                document.AddCommand<DocumentExportCommand>("export")
                    .WithDescription("Write repositories/folders as an importable export (.zip), with the Save archive filter, multiple anchors or --all-repositories.");
                document.AddBranch("fields", fields =>
                {
                    fields.SetDescription("An existing document's fields, a module's documents among them (#2258).");
                    fields.AddCommand<DocumentFieldsShowCommand>("show")
                        .WithDescription("Print the document's mask and its fields as Name=Value lines on stdout.");
                    fields.AddCommand<DocumentFieldsSetCommand>("set")
                        .WithDescription("Set the named fields; every other field keeps its value. One request with If-Match.");
                });
            });

            // ACL: `set` states the complete set of rights (a replace, because the endpoint is a PUT), while
            // `grant` and `revoke` adjust what is there. Three verbs for one concept, owner-decided
            // 2026-10-01, because one verb makes one of the two intentions awkward or dishonest.
            // OFFLINE write-back (ADR 1230, ADR 1246): the desktop's offline editing and sync surface as commands. All
            // offline state lives in the sealed working store; the signed .alcifra container is never modified.
            config.AddBranch("offline", offline =>
            {
                offline.SetDescription("Offline road copies: open an .alcifra archive or lazy cache, edit, resolve changes and sync back through signed batches (ADR 1230, ADR 1246).");
                offline.AddCommand<OfflineOpenCommand>("open")
                    .WithDescription("Open or resume an .alcifra archive's sealed working store or a lazy cache for offline editing.");
                offline.AddCommand<OfflineStatusCommand>("status")
                    .WithDescription("Show the opened offline copy, its pending changes and its last sync.");
                offline.AddCommand<OfflineChangesCommand>("changes")
                    .WithDescription("List pending, conflicted and refused changes with old and new values; one tab-separated row per change on stdout.");
                offline.AddCommand<OfflineSyncCommand>("sync")
                    .WithDescription("Sync selected (--change) or all clean pending changes as one signed batch; one card PIN prompt per batch.");
                offline.AddCommand<OfflineDiscardCommand>("discard")
                    .WithDescription("Discard one pending change (keep the server's side).");
                offline.AddCommand<OfflineResolveCommand>("resolve")
                    .WithDescription("Resolve one conflicted or refused change: keep server/local/both, edit a field, duplicate, merge tool, retarget or discard.");
                offline.AddBranch("settings", settings =>
                {
                    settings.SetDescription("This device's offline-sync settings (ADR 1230, ADR 1246).");
                    settings.AddCommand<OfflineSettingsShowCommand>("show")
                        .WithDescription("Show auto-sync and the external merge-tool command.");
                    settings.AddCommand<OfflineSettingsSetCommand>("set")
                        .WithDescription("Change them; options left out keep their value.");
                });
                offline.AddCommand<OfflineFolderCommand>("folder")
                    .WithDescription("Record a new folder; prints its id on stdout.");
                offline.AddCommand<OfflineDocumentCommand>("document")
                    .WithDescription("Record a new document (optionally with a local file); prints its id on stdout.");
                offline.AddCommand<OfflineVersionCommand>("version")
                    .WithDescription("Record a new version of a document from a local file; prints its version id on stdout.");
                offline.AddCommand<OfflineRenameCommand>("rename")
                    .WithDescription("Record a rename of a document or folder.");
                offline.AddCommand<OfflineMoveCommand>("move")
                    .WithDescription("Record a move of a document or folder.");
                offline.AddCommand<OfflineDeleteCommand>("delete")
                    .WithDescription("Record a delete of a document or folder. Needs --yes.");
                offline.AddBranch("field", field =>
                {
                    field.SetDescription("Index fields of an offline document.");
                    field.AddCommand<OfflineFieldSetCommand>("set")
                        .WithDescription("Record a new value set for one index field, by mask field name or definition id.");
                });
                offline.AddBranch("tags", tags =>
                {
                    tags.SetDescription("Free-form tags of an offline document.");
                    tags.AddCommand<OfflineTagsSetCommand>("set")
                        .WithDescription("Record the document's complete tag set; no --tag clears it.");
                });
                offline.AddBranch("annotation", annotation =>
                {
                    annotation.SetDescription("Annotations (sticky notes and markup) on an offline document version.");
                    annotation.AddCommand<OfflineAnnotationAddCommand>("add")
                        .WithDescription("Record a new annotation; prints its id on stdout.");
                    annotation.AddCommand<OfflineAnnotationUpdateCommand>("update")
                        .WithDescription("Record a replacement for an annotation.");
                    annotation.AddCommand<OfflineAnnotationDeleteCommand>("delete")
                        .WithDescription("Record the deletion of an annotation.");
                    annotation.AddCommand<OfflineAnnotationEmbedCommand>("embed")
                        .WithDescription("Flatten a version's marks (including offline ones) into a new version; prints the new version id.");
                });
                offline.AddBranch("chat", chat =>
                {
                    chat.SetDescription("Chat messages on an offline document (append and author edit only; chat is never deleted).");
                    chat.AddCommand<OfflineChatAddCommand>("add")
                        .WithDescription("Record a chat message or a reply; prints its id on stdout.");
                    chat.AddCommand<OfflineChatEditCommand>("edit")
                        .WithDescription("Record an edit of an earlier message (author only); prints the message id.");
                });
                offline.AddBranch("reference", reference =>
                {
                    reference.SetDescription("References placed in offline folders.");
                    reference.AddCommand<OfflineReferenceAddCommand>("add")
                        .WithDescription("Record a reference to a document; prints its id on stdout.");
                    reference.AddCommand<OfflineReferenceRemoveCommand>("remove")
                        .WithDescription("Record the removal of a reference.");
                });
            });

            config.AddBranch("acl", acl =>
            {
                acl.SetDescription("Who may do what to a document.");
                acl.AddCommand<AclSetCommand>("set")
                    .WithDescription("State the COMPLETE set of rights a principal holds. Unnamed rights are withheld.");
                acl.AddCommand<AclGrantCommand>("grant")
                    .WithDescription("Add rights to what a principal already holds, leaving the rest alone.");
                acl.AddCommand<AclRevokeCommand>("revoke")
                    .WithDescription("Take rights away, leaving the rest alone.");
                acl.AddCommand<AclRemoveCommand>("remove")
                    .WithDescription("Take a principal's whole entry away: they keep only what inheritance gives them.");
                acl.AddCommand<AclBreakInheritanceCommand>("break-inheritance")
                    .WithDescription("Make the document's own grants the ones that apply: the inherited ones are copied onto it first.");
            });

            // Bookmarks (#1946 server side, #2082 CLI): the person's file in the standard browser HTML format, merged by
            // the same per-entry rules the extension syncs with.
            config.AddBranch("bookmarks", bookmarks =>
            {
                bookmarks.SetDescription("Bookmark files in the standard browser HTML format.");
                bookmarks.AddCommand<BookmarksExportCommand>("export")
                    .WithDescription("Write a bookmark file as browser HTML: stdout by default, or --out <path>. Your own file unless --file names one.");
                bookmarks.AddCommand<BookmarksImportCommand>("import")
                    .WithDescription("Merge a browser's bookmarks file in; the same per-entry rules the extension's sync uses.");
            });

            // The password store (ADRs 0964/0966): a shared store and its entries, sealed on THIS machine to the store's
            // audience (ADR 0983). Who may read it is an ordinary grant (acl); who it is encrypted for is its audience.
            config.AddBranch("passwords", passwords =>
            {
                passwords.SetDescription("Password stores: shared stores and their entries, sealed to the readers' certificates.");
                passwords.AddBranch("store", store =>
                {
                    store.SetDescription("A shared password store.");
                    store.AddCommand<PasswordStoreCreateCommand>("create")
                        .WithDescription("Create a store in a folder, or find the one of that name there. Prints its id on stdout.");
                    store.AddCommand<PasswordStoreShowCommand>("show")
                        .WithDescription("Report a store's sealing state and contents by name; entry names go to stdout. Nothing is opened.");
                    store.AddCommand<PasswordResealStatusCommand>("reseal-status")
                        .WithDescription("Report every sealed store (Password and CI/CD): how many entries need a re-seal — the count that falls as members enrol post-quantum keys and clients re-seal.");
                    store.AddBranch("audience", audience =>
                    {
                        audience.SetDescription("Who a store is encrypted for (ADR 0983); once people manage it, they change it in apass or the clients.");
                        audience.AddCommand<PasswordStoreAudienceShowCommand>("show")
                            .WithDescription("List the store's audience, one member per line on stdout, with their role.");
                        audience.AddCommand<PasswordStoreAudienceSetCommand>("set")
                            .WithDescription("Replace the audience of a store nobody manages yet (a seed's), by name; run before filing entries.");
                        audience.AddCommand<PasswordStoreAudienceAppointCommand>("appoint")
                            .WithDescription("Appoint a manager to a store left without one: a tenant administrator's act, signed in as a person.");
                    });
                });
                passwords.AddBranch("entry", entry =>
                {
                    entry.SetDescription("An entry of a password store.");
                    entry.AddCommand<PasswordEntryCreateCommand>("create")
                        .WithDescription("Create an entry sealed to the store's readers, or leave the one of that name alone. The password comes from stdin only.");
                });
            });

            config.AddBranch("search", search =>
            {
                search.SetDescription("The installation's search index (platform administrator).");
                search.AddCommand<SearchReindexCommand>("reindex")
                    .WithDescription("Rebuild the search index for every tenant (ADR 1081); --wait follows it to the end.");
                search.AddCommand<SearchReindexStatusCommand>("status")
                    .WithDescription("The latest rebuild and the index's health: alias, pending outbox, last count.");
            });
            config.AddBranch("storage", storage =>
            {
                storage.SetDescription("The installation's object storage (platform administrator).");
                storage.AddCommand<StorageMigrateCommand>("migrate")
                    .WithDescription("Move every tenant's objects from the legacy bucket prefix to the current one (ADR 1000); safe to stop and re-run.");
                storage.AddCommand<StorageCheckCommand>("check")
                    .WithDescription("Count, per tenant, the content of segmented masks that sits outside its segment (#2304); read-only.");
            });
            config.AddBranch("tenant", tenant =>
            {
                tenant.SetDescription("Tenant administration: provisioning and the runtime brand (platform administrator), the tenant's standard repository, its recovery certificate, its offline-cache policy and its phone push server (tenant administrator).");
                tenant.AddCommand<TenantCreateCommand>("create")
                    .WithDescription("Provision a tenant with its first administrator and repository; --password-stdin supplies the first password.");
                tenant.AddCommand<TenantListCommand>("list")
                    .WithDescription("List every tenant by id and name — what a re-runnable seed checks before provisioning.");
                tenant.AddBranch("standard-repository", standard =>
                {
                    standard.SetDescription($"Where {Alcifra.Localization.Strings.ProductName} files what it brings, its manuals first (ADR 0892).");
                    standard.AddCommand<StandardRepositoryShowCommand>("show")
                        .WithDescription("Show the tenant's standard repository.");
                    standard.AddCommand<StandardRepositorySetCommand>("set")
                        .WithDescription("Make another repository the standard one; the manuals folder moves with it.");
                });
                tenant.AddBranch("recovery-certificate", recovery =>
                {
                    recovery.SetDescription("The certificate every offline export is also sealed to, so it stays readable when cards expire (ADR 0960). Public half only.");
                    recovery.AddCommand<RecoveryCertificateShowCommand>("show")
                        .WithDescription("Show the recovery certificate, or that none is set.");
                    recovery.AddCommand<RecoveryCertificateSetCommand>("set")
                        .WithDescription("Set it where none is set yet; offline exports are refused until then.");
                    recovery.AddCommand<RecoveryCertificateReplaceCommand>("replace")
                        .WithDescription("Replace it; archives made so far stay sealed to the previous one.");
                });
                tenant.AddBranch("account-domains", domains =>
                {
                    domains.SetDescription("Whether account addresses may use outside domains (ADR 1294). Off by default: a sign-in address must sit on a verified identity domain.");
                    domains.AddCommand<TenantAccountDomainsShowCommand>("show")
                        .WithDescription("Show the tenant's account-domain policy.");
                    domains.AddCommand<TenantAccountDomainsSetCommand>("set")
                        .WithDescription("Set it: on allows outside e-mail domains, off requires a verified identity domain.");
                });
                tenant.AddBranch("migration", migration =>
                {
                    migration.SetDescription("Whether this tenant accepts source-exporter migration operations (ADR 1231, slice 3); audited and off until enabled.");
                    migration.AddCommand<TenantMigrationShowCommand>("show")
                        .WithDescription("Show whether source-exporter migration is enabled.");
                    migration.AddCommand<TenantMigrationEnableCommand>("enable")
                        .WithDescription("Enable source-exporter migration operations for this tenant (tenant administrator).");
                    migration.AddCommand<TenantMigrationDisableCommand>("disable")
                        .WithDescription("Disable source-exporter migration operations once the migration is complete (tenant administrator).");
                });
                tenant.AddBranch("offline-cache", cache =>
                {
                    cache.SetDescription("What the tenant allows desktop and phone apps' offline cache (#1742); it binds the apps, which honour it.");
                    cache.AddCommand<OfflineCacheShowCommand>("show")
                        .WithDescription("Show the offline-cache policy.");
                    cache.AddCommand<OfflineCacheSetCommand>("set")
                        .WithDescription("Change it (tenant administrator); options left out keep their value.");
                });
                tenant.AddBranch("brand", brand =>
                {
                    brand.SetDescription("The tenant's runtime brand (ADR 1103): the pack it wears after sign-in, its palette and whether users may choose one. A platform administrator's act.");
                    brand.AddCommand<TenantBrandShowCommand>("show")
                        .WithDescription("Show the pack, the palette in force and the packs this installation carries.");
                    brand.AddCommand<TenantBrandSetCommand>("set")
                        .WithDescription("Assign the pack/palette and the self-service switch; options left out keep their value, 'none' clears.");
                });
                tenant.AddBranch("push-server", push =>
                {
                    push.SetDescription("The tenant's own phone push server (ADR 1133, #2619); empty inherits the installation's default.");
                    push.AddCommand<TenantPushServerShowCommand>("show")
                        .WithDescription("Show the tenant's own address and the one its phones are actually offered.");
                    push.AddCommand<TenantPushServerSetCommand>("set")
                        .WithDescription("Give the tenant its own push server: an absolute http(s) address.");
                    push.AddCommand<TenantPushServerClearCommand>("clear")
                        .WithDescription("Clear the tenant's override; the installation's answer applies again.");
                });
            });
            config.AddBranch("platform-settings", settings =>
            {
                settings.SetDescription("The installation's platform-wide settings (ADR 1133, #2619; platform administrator).");
                settings.AddBranch("push-server", push =>
                {
                    push.SetDescription("The default phone push server a tenant inherits when it sets none (ADR 1133).");
                    push.AddCommand<PlatformSettingsShowCommand>("show")
                        .WithDescription("Show the installation's default push server, or that none is set.");
                    push.AddCommand<PlatformPushServerSetCommand>("set")
                        .WithDescription("Set it: an absolute http(s) address the phones can reach.");
                    push.AddCommand<PlatformPushServerClearCommand>("clear")
                        .WithDescription("Clear it; the deployment configuration answers again.");
                });
            });
        });

        return app;
    }

    /// <summary>
    /// The one failure-to-exit-code mapping (ADR 1130, <see cref="ExitCodes"/>): every scenario its own number, so a
    /// script can tell a wrong command line (2) from an unreachable installation (3), a refusal (4) and a bug (5).
    /// Pinned by <c>ExitCodeTests</c>; a new failure scenario takes a NEW code there, never another's.
    /// </summary>
    internal static int ExitCodeFor(Exception exception) => exception.GetBaseException() switch
    {
        CliException => ExitCodes.Failed,
        CommandRuntimeException => ExitCodes.Usage,
        HttpRequestException or System.Net.Sockets.SocketException => ExitCodes.Unreachable,
        _ => ExitCodes.Unexpected,
    };
}

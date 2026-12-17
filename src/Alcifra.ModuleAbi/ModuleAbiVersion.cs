namespace Alcifra.ModuleAbi;

/// <summary>
/// The ABI's own version (ADR 0741: major locks, minor floats). A module declares what it was built against
/// (<see cref="IIndustryModule.AbiMajorVersion"/>, <see cref="IIndustryModule.AbiMinorVersion"/>); the host
/// refuses a mismatch cleanly — an admin-facing message, the module inactive, the tenant's data untouched.
/// </summary>
public static class ModuleAbiVersion
{
    /// <summary>0 while the mechanism is being proven — semver's own convention that everything may
    /// change. Becomes 1 when the first module ships commercially, and changes thereafter only as a
    /// deliberate, rare, breaking act.</summary>
    /// <remarks>2 is the rename of this assembly and its namespace (ADR 1063): nothing else changed, and a module built
    /// against the earlier name is refused by that name.</remarks>
    public const int Major = 2;

    /// <summary>
    /// The ABI's minor version — raised whenever anything is ADDED to this assembly's surface (#1147).
    /// </summary>
    /// <remarks>
    /// <para>
    /// "Minor floats" means a module built against an OLDER minor keeps working, and that is now true rather
    /// than assumed: additions go in as init-only properties or secondary constructors, never as new
    /// primary-constructor parameters (see <see cref="ModuleMaskSeed"/>). A module built against a NEWER
    /// minor than the host is the case that genuinely cannot work — it may call members this host does
    /// not have — and the host's module loader refuses it.
    /// </para>
    /// <para>
    /// This exists because the promise had no enforcement and turned out to be false. ABI 0.21 added a
    /// parameter to <c>ModuleMaskSeed</c>'s primary constructor, which changed its signature; a module built
    /// against 0.20 loaded cleanly, then threw <c>MissingMethodException</c> from a static initializer and
    /// took the whole host down with it. Nothing in the version gate could see it, because the gate compared
    /// only the major and the major had not moved.
    /// </para>
    /// <para>
    /// 0.22 exists to UNDO that: the parameter became an init-only property, so a 0.20 module runs on this
    /// host again. Note that the gate below could never have fixed it — the broken case was an OLDER module
    /// on a NEWER host, which "minor floats" is supposed to allow. The gate stops the opposite direction;
    /// only an additive ABI makes the promise itself true. 0.21 is best treated as withdrawn.
    /// </para>
    /// </remarks>
    /// <para>
    /// 1.3 adds <see cref="IIndustryModule.PerUserCertificateEnrolment"/> — a DEFAULT-IMPLEMENTED property
    /// returning null, which is the additive shape this doc demands: every module built against 1.2 or
    /// earlier compiles and runs unchanged, and one that wants the surface opts in (core #1502).
    /// </para>
    /// <para>
    /// 1.4 adds <see cref="IModuleCallerContext.CanAdministerModulesAsync"/> — default-implemented as
    /// <c>IsTenantAdminAsync</c>, so a 1.3 module and a 1.3 test double are unaffected; the host answers it
    /// with a service account's <c>CanManageModules</c> right as well (core ADR 0870).
    /// </para>
    /// <para>
    /// 1.5 adds <see cref="IIndustryModule.Manual"/> and <see cref="ModuleManual"/> — a module ships its manual in
    /// its package and the core files it, versioning it when the bytes change (core ADR 0891). Default null, so a
    /// 1.4 module is unaffected.
    /// </para>
    /// <para>
    /// 1.6 adds a <see cref="IStateMachineBuilder.Transition(string, string, IReadOnlyList{StateCondition}, Func{TransitionContext, Task}, IReadOnlyList{string})"/>
    /// overload naming the subject's principal fields: the named person (or a tenant administrator) may invoke the
    /// act, instead of whoever may edit (core ADR 0897). A new default-implemented member, so a 1.5 module is
    /// unaffected.
    /// </para>
    /// <para>
    /// 1.7 adds <see cref="IIndustryModule.RootRoutePrefixes"/> (an allowlisted root route prefix) and
    /// <see cref="IModuleCredentialAuthenticator"/> with <see cref="ModuleCredentialFormat"/>: a module serves a
    /// protocol endpoint such as a NuGet feed and authenticates its clients' credentials (core ADR 0898). A default
    /// member and new types only, so a 1.6 module is unaffected.
    /// </para>
    /// <para>
    /// 1.8 adds <see cref="IModuleArchiveFacade.GetDocumentContentUrlAsync(System.Guid, System.TimeSpan, System.Threading.CancellationToken)"/> (a presigned content URL, so a module
    /// redirects instead of proxying bytes) and <see cref="ModuleActionResult"/> (an action's outcome, optionally a
    /// value revealed once), core ADR 0899. A default member and new types only, so a 1.7 module is unaffected.
    /// </para>
    /// <para>
    /// 1.9 adds <see cref="IModuleAudit"/> (a module's named audit events); the host now also audits every write a
    /// module makes through the facade (core ADR 0900). A new interface only, so a 1.8 module is unaffected.
    /// </para>
    /// <para>
    /// 1.10 adds <see cref="IModuleArchiveFacade.InTransactionAsync"/>, <see cref="IModuleNotices"/> with
    /// <see cref="IIndustryModule.SendsExternalNotices"/>, an external-recipient <c>Escalates</c> overload, and a reply-to
    /// and an attachment on notices (core ADR 0902). Default members and new types only, so a 1.9 module is unaffected.
    /// </para>
    /// <para>
    /// 1.11 adds <see cref="IModuleCredentialAuthenticator.PathCredentialPrefixes"/> and the <c>fdroid</c> root prefix
    /// (core ADR 0909). A default member only, so a 1.10 module is unaffected.
    /// </para>
    /// <para>
    /// 1.12 adds presigned uploads to the facade (<see cref="IModuleArchiveFacade.BeginUploadAsync"/>, OpenUploadAsync,
    /// FileUploadAsync, DiscardUploadAsync) and the <c>apps</c> root prefix (core ADR 0910). Default members and new
    /// types only, so a 1.11 module is unaffected.
    /// </para>
    /// <para>
    /// 1.13 adds <see cref="RevealedValue.ScanAddress"/>, which the core draws as a QR code (core ADR 0913). An init
    /// property only, so a 1.12 module is unaffected.
    /// </para>
    /// <para>
    /// 1.14 adds <see cref="ModuleRootLink.InstallationWide"/> (a root rel every caller sees while the module is
    /// loaded) and <see cref="ModuleUploadProtocol"/> (the upload offer a generic client follows), core ADR 0918.
    /// An optional parameter and a new type only, so a 1.13 module is unaffected.
    /// </para>
    /// <para>
    /// 1.15 adds <see cref="IIndustryModule.OfflineExportPolicy"/>: whether offline exports may run on a tenant that
    /// refuses plaintext doors, and whether their index data and chat are sealed (core ADR 0928). A default member and new
    /// types only, so a 1.14 module is unaffected.
    /// </para>
    /// <para>
    /// 1.16 adds <see cref="OfflineExportPolicy.ContentOncePerSession"/>: whether a device may open an offline export's
    /// content once and keep it sealed to its copy's key (core ADR 0929). An init property only, so a 1.15 module is
    /// unaffected. **Retired by core ADR 1160** — the core no longer reads it; it stays for source compatibility.
    /// </para>
    /// <para>
    /// 1.17 adds <see cref="IIndustryModule.LicensesCertificateEnrolment"/>: the module licenses certificate enrolment,
    /// so while it is active the core answers which certificates a reader is addressed by from its own registry
    /// (core ADR 0935, #1790). A default member only, so a 1.16 module is unaffected.
    /// </para>
    /// <para>
    /// 1.18 adds what the Messenger needs (core ADR 0937, #1816): <see cref="ModuleMaskSeed.ContentSegment"/>,
    /// <see cref="ModuleMaskSeed.Exemptions"/> and <see cref="ModuleMaskSeed.PersonalSpaceFolderName"/> on a module's masks,
    /// and the facade's access, purge, reference removal and user search. Init properties and default members only, so a
    /// 1.17 module is unaffected.
    /// </para>
    /// <para>
    /// 1.19 adds <see cref="IModuleArchiveFacade.GetPersonalSpaceFolderAsync"/>: which folder of the module's own mask the
    /// core provisioned in a user's personal space (core ADR 0939). A default member only, so a 1.18 module is unaffected.
    /// </para>
    /// <para>
    /// 1.20 adds <see cref="ModuleMaskSeed.ContentIsSealed"/> and <see cref="ModuleContentNotSealedException"/>: a mask whose
    /// content arrives sealed is checked at filing and handed out on the strict tier too (core ADR 0940). An init property
    /// and a new type only, so a 1.19 module is unaffected.
    /// </para>
    /// <para>
    /// 1.21 adds <see cref="IModuleArchiveFacade.GetUserAsync"/>: an active user of the tenant by id (core ADR 0942). A
    /// default member only, so a 1.20 module is unaffected.
    /// </para>
    /// <para>
    /// 1.22 adds <see cref="IModuleNotices.SignalAsync"/> and <see cref="IModuleNotices.ClearSignalsAsync"/>: a coalesced,
    /// never-mailed "something new here" for a user, pushed to the phone once while unread (core ADR 0943). Default members
    /// and a new type only, so a 1.21 module is unaffected.
    /// </para>
    /// <para>
    /// 1.23 adds <see cref="IIndustryModule.RequiresLicence"/>: a module may be activated without a licence file and then
    /// never lapses (core ADR 0944). A default member only, so a 1.22 module is unaffected.
    /// </para>
    /// <para>
    /// 1.24 adds <see cref="MobileLicense"/>: the SimplArchive Mobile app's licence, signed and verified as a tenant licence
    /// is (core ADR 0954). A new type only, so a 1.23 module is unaffected.
    /// </para>
    /// <para>
    /// 1.25 adds <see cref="IModuleLiveEvents"/>: an ephemeral event a module sends to users' open apps over the core's live
    /// hub, never stored and never pushed to a closed app (core ADR 0957). A new interface and new types only, so a 1.24
    /// module is unaffected.
    /// </para>
    /// <para>
    /// 1.26 signs a <see cref="MobileLicense"/> as <see cref="MobileLicense.Kind"/> <c>alcifra-mobile</c> and still verifies
    /// one signed as <c>simplarchive-mobile</c> (core #1117 phase 4b, ADR 1002); 2.0 no longer does. A new constant only, so a 1.25
    /// module is unaffected; a licence it signed still verifies.
    /// </para>
    /// <para>
    /// 1.27 adds <see cref="IModuleDeviceProfiles"/> through <see cref="IIndustryModule.DeviceProfiles"/>: a module adds
    /// payloads to a device's setup profile and learns of a revoked device (core ADR 1036, the provisioning module of
    /// core #2101). A default-null property and new types only, so a 1.26 module is unaffected.
    /// </para>
    /// <para>
    /// 1.28 adds <see cref="IIndustryModule.AnonymousRootPrefixes"/> (a root prefix served without a credential, the tenant
    /// resolved from the Host through a module setting), the player's form of
    /// <see cref="IModuleArchiveFacade.GetDocumentContentUrlAsync(Guid, TimeSpan, string, bool, CancellationToken)"/>
    /// and <see cref="IModuleCallerContext.TenantEncryptsAtRestAsync"/> (core ADR 1038, the video module of core #2062).
    /// Default-implemented members and a new type only, so a 1.27 module is unaffected.
    /// </para>
    /// <para>
    /// 1.29 adds <see cref="ModuleMaskSeed.AcceptedExtensions"/>: a mask names the file types it holds and the core refuses
    /// the rest at every filing door (core ADR 1046, the video module's masks of core #2144);
    /// <see cref="ModuleMaskSeed.ReferencesObeyAdmission"/> and <see cref="IModuleArchiveFacade.GetReferencedAsync"/>: what
    /// is referenced in a folder, and <see cref="IModuleArchiveFacade.GetDocumentContentExtensionAsync"/>: what it is stored as. The module may also read a document of its own masks referenced from a folder of its own
    /// that it can see, and one that such a document names in a reference field. Init properties and a default-implemented
    /// member, so a 1.28 module is unaffected.
    /// </para>
    /// <para>
    /// 2.1 adds <see cref="ModuleFieldSeed.AcceptedMasks"/>: a reference field names the masks it accepts, the core refuses
    /// any other target at save, and the field advertises a <c>targets</c> rel for a picker (core ADR 1068, core #2214). An
    /// init property, so a 2.0 module is unaffected.
    /// </para>
    /// <para>
    /// 2.2 adds <see cref="ModuleFieldSeed.ValueVocabularyRel"/>: a field's value completes from one of the module's
    /// vocabularies, and the field advertises a <c>vocabulary</c> rel beside <c>values</c> (core #2288, for the Flight
    /// School's aircraft types). An init property, so a 2.1 module is unaffected.
    /// </para>
    /// <para>
    /// 2.3 changes BEHAVIOUR, not surface: a module's <see cref="IModuleArchiveFacade.GrantAccessAsync"/> on a document
    /// that still inherited its rights now makes the document the module's own room — the core breaks its inheritance
    /// and starts the access list empty (core ADR 1097, core #2381). The signature is unchanged, so a 2.2 module
    /// compiles and runs; a module that relied on the repository's readers keeping access to its rooms must grant them.
    /// </para>
    /// <para>
    /// 2.4 adds <see cref="IIndustryModule.Jobs"/> with <see cref="ModuleJob"/>, <see cref="IModuleJobContext"/> and
    /// <see cref="ModuleJobReport"/> — background jobs the core hosts per active tenant and per instance, each item
    /// claimed before it is acted on, one transaction per item — and <see cref="IModuleJobStatus"/> /
    /// <see cref="ModuleJobLastRun"/>, so a module reports its background work as its own fact (core ADR 1117, core
    /// #2490). A default member and new types only, so a 2.3 module is unaffected.
    /// </para>
    /// <para>
    /// 2.5 adds <see cref="OfflineExportPolicy.PhoneKeyAuthentication"/> and
    /// <see cref="OfflineExportPolicy.PhoneKeyAuthenticationWindowSeconds"/>: the tenant's phone-key authentication
    /// regime, answered by the module where the administrator chose the module as its home (core ADR 1127, core
    /// #2575). Init properties only, so a 2.4 module is unaffected — it answers nothing, and the core's stored policy
    /// value stands.
    /// </para>
    /// <para>
    /// 2.6 adds <see cref="IIndustryModule.OfflineExportSections"/>: a module declares the sections it contributes
    /// to the caller's offline export — its conversations' sealed transcripts — each streamed through the writer the
    /// core hands it, one archive entry at a time (#2646). An optional member, so a 2.5 module contributes nothing
    /// and every existing surface is unchanged.
    /// </para>
    /// <para>
    /// 2.7 adds the module REPORTS surface (<see cref="IIndustryModule.ReportMasks"/>,
    /// <see cref="IIndustryModule.DocumentReport"/>, <see cref="IIndustryModule.DocumentReportDownload"/> and the
    /// <see cref="ModuleReport"/> family — core ADR 1175, #2826) and changes what <see cref="IIndustryModule.ProjectedMasks"/>
    /// reaches: a declared projected mask — a CORE mask included — is readable by the module principal for the tenant. An
    /// optional member and new types only, so a 2.6 module is unaffected.
    /// </para>
    /// <para>
    /// 2.8 adds <see cref="IIndustryModule.ReviewDocumentWrite"/> and <see cref="ModuleDocumentWriteContext"/> — the
    /// core asks a module before saving a document wearing one of the module's own masks, so a rule the core cannot
    /// express may refuse the write — plus <see cref="IModuleArchiveFacade.GetStandardRepositoryAsync"/> and the
    /// <see cref="CoreMaskIds.Repository"/>/<see cref="CoreMaskIds.EInvoice"/> constants (core ADR 1179/1181). Default
    /// members and new constants only, so a 2.7 module is unaffected.
    /// </para>
    /// <para>
    /// 2.9 adds <see cref="ModuleDocumentWriteContext.IsInPersonalSpace"/> and <see cref="ModuleDocument.IsInPersonalSpace"/>
    /// (core ADR 1189): whether the outgoing document lies inside somebody's personal space, so a module's placement
    /// rule can allow a shared repository at any depth while refusing a personal space. Init-only properties only,
    /// so a 2.8 module is unaffected.
    /// </para>
    /// <para>
    /// 2.10 adds <see cref="ModuleFieldSeed.FormatPattern"/>, <see cref="ModuleFieldSeed.MaxTextLength"/>,
    /// <see cref="ModuleFieldSeed.MinValue"/>, <see cref="ModuleFieldSeed.MaxValue"/> and
    /// <see cref="ModuleFieldSeed.ValidationHintKey"/> (core ADR 1199): a module's fields declare per-field value
    /// constraints and a localized valid-value hint, both healed onto the mask's field definitions, and
    /// <see cref="ModuleReportDownload.DisabledReason"/> (core ADR 1200): a report download may say why it is
    /// unavailable in the current filter state. Init-only properties only, so a 2.9 module is unaffected.
    /// </para>
    public const int Minor = 10;
}

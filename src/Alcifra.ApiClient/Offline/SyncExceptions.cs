namespace Alcifra.ApiClient.Offline;

/// <summary>Something the offline write-back sync files or working store refused (ADR 1230).</summary>
public class SyncException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>A sync file — source, tags, capabilities or journal — is missing a required shape or cannot be read.</summary>
public sealed class SyncFormatException(string message, Exception? innerException = null) : SyncException(message, innerException);

/// <summary>The journal's hash chain, sequence or idempotency keys are broken (ADR 1230).</summary>
public sealed class SyncChainException(string message) : SyncException(message);

/// <summary>A working store directory cannot be opened, created or reused.</summary>
public sealed class OfflineWorkingStoreException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>An offline-signing key or signature cannot be used for a write-back batch.</summary>
public sealed class OfflineSigningException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>An offline write-back client call could not build or carry its request (ADR 1230 slice 3).</summary>
public sealed class OfflineSyncClientException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>
/// A conflict resolution or duplicate merge could not be applied to the local journal — a missing pending entry, a
/// conflict shape that does not match the entry, or a merge item that cannot be mapped (ADR 1230 slice 5).
/// </summary>
public sealed class OfflineSyncResolutionException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>The configured external three-way merge tool command is invalid or could not be started (ADR 1230 slice 5).</summary>
public sealed class OfflineMergeToolException(string message, Exception? innerException = null) : Exception(message, innerException);

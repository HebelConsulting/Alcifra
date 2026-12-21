using CAManagement.Pkcs11;
using CAManagement.Pkcs11.Configuration;
using CAManagement.Pkcs11.DataStructures;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.HardwareKeys;

/// <summary>One configured PKCS#11 module as the load attempt left it: loaded, or failed with the reason (#2818).</summary>
public sealed record CardModuleEntry(string Name, string Path, bool Loaded, Exception? Error = null);

/// <summary>
/// The loaded PKCS#11 modules in this process, and the gate that serialises access to them (#1353, ADR 0832; module
/// list #2818, ADR 1172).
/// </summary>
/// <remarks>
/// <para>
/// <b>`C_Initialize` is PER PROCESS PER MODULE, not per handle.</b> A second <c>Pkcs11Library</c> over the same module
/// while a first is alive answers <c>CKR_CRYPTOKI_ALREADY_INITIALIZED</c> — and there were two creators: the
/// certificate reader (used by registration, and again to check the addressee) and the login session. They
/// never collided in a single scripted read, which is exactly why this survived every check I ran and failed
/// the moment a real preview fired its page render, its thumbnails and its text layout at once:
/// </para>
/// <code>
/// Could not load 'Invoice 2026-003': PKCS#11 call 'C_Initialize' failed with
/// CKR_CRYPTOKI_ALREADY_INITIALIZED (0x00000191).
/// </code>
/// <para>
/// So the modules are owned HERE, each library loaded once per path, and every card operation runs through
/// <see cref="UseAsync"/> or <see cref="Use"/>. The gate is not only about initialisation: PKCS#11 sessions carry
/// operation state (<c>C_DecryptInit</c> then <c>C_Decrypt</c>), so two interleaved unwraps on one session would
/// corrupt each other even with the module loaded exactly once.
/// </para>
/// <para>
/// <b>Every configured module is loaded in its OWN attempt</b> (#2818, owner decision): a driver that will not load —
/// a missing file, a wrong architecture, a library that throws while initialising — is logged at ERROR and skipped,
/// and the others still show their cards. A card operation runs against each loaded module in configured order until
/// one answers; that is what lets a YubiKey and a D-TRUST card, each read by its own driver, work side by side.
/// </para>
/// </remarks>
public static class CardModule
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    // One library per PATH, loaded once for the process: a different configuration entry naming the same file reuses it.
    private static readonly Dictionary<string, LoadedModule> Libraries = new(StringComparer.Ordinal);

    private sealed record LoadedModule(Pkcs11Library Library);

    /// <summary>
    /// Whether a token was there the last time anything actually looked — null if nothing ever has.
    /// </summary>
    /// <remarks>
    /// So that "which of the three things is missing?" can be ANSWERED FROM THE ATTEMPT THAT JUST FAILED
    /// rather than by making a fresh call to the reader. Two reasons, and the second is the one that bit:
    /// the remembered answer describes the read the user is being told about, and asking again means the
    /// client talks to whatever token is plugged in every time it composes an error message — including
    /// inside the test suite, which has no business touching a developer's card at all.
    /// </remarks>
    public static bool? LastSawToken { get; private set; }

    /// <summary>
    /// What the last failed card operation threw — so the hardware-key test can name the exact reason a library
    /// would not load (ADR 0955), where every other caller is content with "unavailable".
    /// </summary>
    public static Exception? LastFailure { get; private set; }

    /// <summary>Records what a slot query saw, for <see cref="LastSawToken"/>.</summary>
    public static void Observed(bool tokenPresent) => LastSawToken = tokenPresent;

    /// <summary>
    /// Whether a slot failure is library-noise rather than the card (#2864): libcvP11 exposes a virtual SoftSlot
    /// whose token answers <c>CKR_TOKEN_NOT_RECOGNIZED</c> on <c>C_OpenSession</c>; it is not a token to report
    /// as a failed slot and reading the real slots continues.
    /// </summary>
    internal static bool IsUnrecognisedVirtualSlot(Exception error) =>
        error is Pkcs11Exception { ReturnValue: CK_RV.CKR_TOKEN_NOT_RECOGNIZED };

    /// <summary>
    /// Loads every configured module (<see cref="Pkcs11ModuleStore.Load"/>) that is not loaded yet, each in its own
    /// try/catch. A failed load is logged at ERROR and reported in the answer; a module that loaded stays loaded.
    /// </summary>
    public static IReadOnlyList<CardModuleEntry> LoadConfigured()
    {
        Gate.Wait();
        try
        {
            return LoadConfiguredHeld();
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Runs <paramref name="work"/> against each loaded configured module, inside the gate.</summary>
    public static IReadOnlyList<(CardModuleEntry Module, T Value)> AcrossLoaded<T>(Func<CardModuleEntry, Pkcs11Library, T> work)
    {
        Gate.Wait();
        try
        {
            var entries = LoadConfiguredHeld();
            var results = new List<(CardModuleEntry, T)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries.Where(e => e.Loaded))
            {
                if (!seen.Add(entry.Path) || !Libraries.TryGetValue(entry.Path, out var loaded))
                {
                    continue;
                }

                try
                {
                    results.Add((entry, work(entry, loaded.Library)));
                }
                catch (Exception e)
                {
                    ApiClientSettings.Logger.LogWarning(e, "A card operation failed for module {Module} ({Path})", entry.Name, entry.Path);
                    LastFailure = e;
                }
            }

            return results;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Runs <paramref name="work"/> against ONE module by its library path, loading it if needed (inside the gate).</summary>
    public static T UseModule<T>(string modulePath, Func<Pkcs11Library, T> work, T whenUnavailable)
    {
        Gate.Wait();
        try
        {
            if (LoadModule(modulePath, Path.GetFileNameWithoutExtension(modulePath)) is not { } library)
            {
                return whenUnavailable;
            }

            try
            {
                return work(library.Library);
            }
            catch (Exception e)
            {
                ApiClientSettings.Logger.LogWarning(e, "A card operation failed for module {Path}", modulePath);
                LastFailure = e;
                return whenUnavailable;
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Runs <paramref name="work"/> against ONE module by its library path (inside the gate), awaiting the work.</summary>
    public static async Task<T> UseModuleAsync<T>(string modulePath, Func<Pkcs11Library, Task<T>> work, T whenUnavailable)
    {
        await Gate.WaitAsync();
        try
        {
            if (LoadModule(modulePath, Path.GetFileNameWithoutExtension(modulePath)) is not { } library)
            {
                return whenUnavailable;
            }

            try
            {
                return await work(library.Library);
            }
            catch (Exception e) when (e is not OperationCanceledException
                and not OfflineSigningException and not CardPinRejectedException)
            {
                ApiClientSettings.Logger.LogWarning(e, "A card operation failed for module {Path}", modulePath);
                LastFailure = e;
                return whenUnavailable;
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Runs <paramref name="work"/> against the loaded configured modules, or answers <paramref name="whenUnavailable"/>.</summary>
    public static async Task<T> UseAsync<T>(Func<Pkcs11Library, Task<T>> work, T whenUnavailable)
    {
        await Gate.WaitAsync();
        try
        {
            var entries = LoadConfiguredHeld();
            foreach (var entry in entries.Where(e => e.Loaded).DistinctBy(e => e.Path, StringComparer.Ordinal))
            {
                if (!Libraries.TryGetValue(entry.Path, out var library))
                {
                    continue;
                }

                try
                {
                    var result = await work(library.Library);
                    if (!EqualityComparer<T>.Default.Equals(result, whenUnavailable))
                    {
                        return result;
                    }
                }
                catch (Exception e)
                {
                    ApiClientSettings.Logger.LogWarning(e, "A card operation failed for module {Module} ({Path})", entry.Name, entry.Path);
                    LastFailure = e;
                }
            }

            return whenUnavailable;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>The synchronous form, for callers with nothing to await.</summary>
    public static T Use<T>(Func<Pkcs11Library, T> work, T whenUnavailable) =>
        UseAsync(library => Task.FromResult(work(library)), whenUnavailable).GetAwaiter().GetResult();

    /// <summary>
    /// The same, but SKIPPED rather than queued when the card is busy.
    /// </summary>
    /// <remarks>
    /// For the presence watcher. A read that is waiting for the user to type their PIN holds the gate for as
    /// long as they take, and a timer that blocked on it would pile its ticks up behind the prompt and then
    /// fire them all at once. "Somebody is using the card" is also a perfectly good answer to "is the card
    /// still there?", so the tick is simply dropped.
    /// </remarks>
    public static bool TryUse(Func<Pkcs11Library, bool> work, bool whenBusyOrUnavailable)
    {
        if (!Gate.Wait(0))
        {
            return whenBusyOrUnavailable;
        }

        try
        {
            var entries = LoadConfiguredHeld();
            var any = false;
            foreach (var entry in entries.Where(e => e.Loaded).DistinctBy(e => e.Path, StringComparer.Ordinal))
            {
                if (!Libraries.TryGetValue(entry.Path, out var library))
                {
                    continue;
                }

                any = true;
                try
                {
                    if (work(library.Library))
                    {
                        return true;
                    }
                }
                catch (Exception e)
                {
                    ApiClientSettings.Logger.LogWarning(e, "A card presence check failed for module {Module} ({Path})", entry.Name, entry.Path);
                }
            }

            return any ? false : whenBusyOrUnavailable;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Drops the logged-in session but KEEPS the modules loaded — the answer to card removal and sign-out.
    /// </summary>
    /// <remarks>
    /// <b>Deliberately not <c>C_Finalize</c>.</b> Unloading and re-initialising inside one process is a known
    /// PKCS#11 hazard, and with OpenSC it is worse than academic: after a finalize, a later
    /// <c>C_Initialize</c> in the same process could no longer see the token, so a single card-removal event
    /// left card reading broken for the whole session while a freshly started client saw the card perfectly.
    /// Observed exactly that way — and the invalid-handle <c>C_Logout</c> it left in the log was the symptom,
    /// not the cause.
    ///
    /// What removal actually requires is that the KEY stops being usable and decrypted content is discarded.
    /// Closing the session does both. The module is a loaded library, and keeping it costs nothing.
    /// </remarks>
    public static void DropSession()
    {
        Gate.Wait();
        try
        {
            CardSession.DropHeld();
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Forgets the declined PIN prompts, so the user's own "open it with my key" asks again (ADR 0967). Skipped while
    /// the module is busy: a read holding the gate is asking already, and waiting for it on the UI thread would wait
    /// for the very PIN dialog that thread has to show.
    /// </summary>
    public static void ForgetDeclines()
    {
        if (!Gate.Wait(0))
        {
            return;
        }

        try
        {
            CardSession.ForgetDeclinesHeld();
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Unloads every module entirely — for shutdown.</summary>
    /// <remarks>
    /// Callers hold the gate through <see cref="UseAsync"/>, so this takes it too rather than tearing the
    /// module out from under a decryption in flight. Not the card-removal path: see <see cref="DropSession"/>.
    /// </remarks>
    public static void Close()
    {
        Gate.Wait();
        try
        {
            Unload();
        }
        finally
        {
            Gate.Release();
        }
    }

    // Loads every configured module not yet loaded, each in its own attempt. Caller holds the gate.
    private static IReadOnlyList<CardModuleEntry> LoadConfiguredHeld() =>
        [.. Pkcs11ModuleStore.Load().Select(module =>
        {
            var path = module.LibraryPath?.Trim() ?? string.Empty;
            if (path.Length == 0)
            {
                return new CardModuleEntry(module.Name, path, false, new ArgumentException("The module has no library file."));
            }

            return LoadModule(path, module.Name) is { } loaded
                ? new CardModuleEntry(module.Name, path, true)
                : new CardModuleEntry(module.Name, path, false, FailedLoads.GetValueOrDefault(path));
        })];

    private static readonly Dictionary<string, Exception> FailedLoads = new(StringComparer.Ordinal);

    /// <summary>Forgets which modules failed to load, so the next attempt tries them again (the module list was edited).</summary>
    public static void RetryFailedLoads()
    {
        Gate.Wait();
        try
        {
            FailedLoads.Clear();
        }
        finally
        {
            Gate.Release();
        }
    }

    // The one place a Pkcs11Library is constructed (#1490: C_Initialize is per process per module).
    private static LoadedModule? LoadModule(string path, string name)
    {
        if (Libraries.TryGetValue(path, out var loaded))
        {
            return loaded;
        }

        if (FailedLoads.ContainsKey(path))
        {
            return null;   // logged when it failed; do not repeat the ERROR on every card read
        }

        try
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("The PKCS#11 library file does not exist.", path);
            }

            var library = new Pkcs11Library(new Pkcs11Options { ModulePath = path });
            // TOUCH THE LIBRARY NOW: the dynamic load must fail HERE, inside this attempt and its ERROR, rather than
            // on the first card read later as a quiet "no card" (#2818).
            _ = library.GetInfo();
            var module = new LoadedModule(library);
            Libraries[path] = module;
            FailedLoads.Remove(path);
            return module;
        }
        catch (Exception e)
        {
            FailedLoads[path] = e;
            LastFailure = e;
            // The owner's requirement (#2818): a library that will not load is an ERROR, not a quiet "no card".
            ApiClientSettings.Logger.LogError(e, "Loading the PKCS#11 module {Name} from {Path} failed", name, path);
            return null;
        }
    }

    private static void Unload()
    {
        foreach (var (_, loaded) in Libraries)
        {
            try
            {
                CardSession.DropHeld();
                loaded.Library.Dispose();
            }
            catch (Exception e)
            {
                ApiClientSettings.Logger.LogWarning(e, "Unloading a PKCS#11 module did not complete cleanly");
            }
        }

        Libraries.Clear();
        FailedLoads.Clear();
    }
}

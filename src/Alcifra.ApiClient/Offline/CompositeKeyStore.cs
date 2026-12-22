using Microsoft.Extensions.Logging;
using Alcifra.Theming;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// Where the desktop keeps the user's software composite reader keys (#2710, slice 4): one typed key file per key under
/// the application's data directory, each carrying the issued certificate back from the authority's enrolment.
/// </summary>
/// <remarks>
/// The key files are sealed by <see cref="CompositeKeyCustody"/> — DPAPI on Windows, the login keychain on macOS;
/// Linux stays plaintext with owner-only permissions until the credential store lands there. Reading is deliberately
/// tolerant: one unreadable file
/// (a hand-edited document, a truncated write) must not take the others away, and it is logged rather than thrown.
/// </remarks>
public static class CompositeKeyStore
{
    /// <summary>Replaced in tests: the directory keys are read from and written to.</summary>
    public static Func<string> Folder { get; set; } = DefaultFolder;

    private static string DefaultFolder() => Path.Combine(
        UserFolders.Get(Environment.SpecialFolder.ApplicationData), Brand.Shipped.FileStem, "composite-keys");

    /// <summary>The stored keys that carry an issued certificate, newest file last; unreadable files are skipped.</summary>
    public static IReadOnlyList<SoftwareCompositeKey> Load()
    {
        var folder = Folder();
        if (!Directory.Exists(folder))
        {
            return [];
        }

        var keys = new List<SoftwareCompositeKey>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.key").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var key = SoftwareCompositeKey.FromJson(CompositeKeyCustody.Load(file), file);
                if (key.HasCertificate)
                {
                    keys.Add(key);
                }
                else
                {
                    // A key that was never issued (an interrupted enrolment) opens nothing; not an error.
                    key.Dispose();
                }
            }
            catch (Exception e) when (e is InvalidDataException or FormatException or IOException)
            {
                ApiClientSettings.Logger.LogDebug("Skipping composite key {File}: {Reason}", file, e.Message);
            }
        }

        return keys;
    }

    /// <summary>Saves a key into the store under <paramref name="fileName"/> (its certificate must be attached).</summary>
    public static void Save(SoftwareCompositeKey key, string? fileName = null)
    {
        var folder = Folder();
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fileName ?? $"{SafeName(key)}.key");
        CompositeKeyCustody.Save(path, key.ToJson());
    }

    /// <summary>The issuing CA's serial or the thumbprint, as a file name that cannot climb out of the folder.</summary>
    private static string SafeName(SoftwareCompositeKey key)
    {
        var thumbprint = key.Certificate.Thumbprint;
        return string.IsNullOrEmpty(thumbprint) ? Guid.NewGuid().ToString("N") : thumbprint;
    }
}

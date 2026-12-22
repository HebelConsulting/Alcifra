using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// How a composite key file is kept at rest (#2710 owed piece 3, owner decision 2026-12-10: DPAPI and the Keychain
/// now, Linux later): the key's JSON is sealed under a random wrapping key that the OPERATING SYSTEM's credential
/// store holds, so the file alone is useless when copied to another account or machine.
/// </summary>
/// <remarks>
/// <para>
/// <b>macOS</b>: the 32-octet wrapping key lives in the login keychain as a generic-password item and the file is
/// AES-256-GCM sealed under it. The item is reached through the system's own <c>security</c> tool rather than
/// hand-bound Security.framework calls; creating the item through that tool puts the tool on its access list, so a
/// plain file-copy in and out of the same account never prompts. The key is passed to the tool on argv for the
/// add — visible to same-user processes for the moment it runs, which is the tool's interface; the stored item is
/// a random wrapping key, not a credential of its own.
/// </para>
/// <para>
/// <b>Windows</b>: DPAPI (<see cref="ProtectedData"/>, CurrentUser) seals the file directly — the store IS the
/// protection, derived from the user's login, so there is no separate key to keep.
/// </para>
/// <para>
/// <b>Everywhere else</b> (Linux until libsecret lands): plaintext with owner-only permissions, exactly the
/// previous behaviour, and the fallback is SAID at the site. A store that fails on macOS or Windows also falls back
/// to plaintext with a warning rather than refusing to save — an enrollment that cannot be saved is worse than one
/// saved under the old custody, and the warning names the debt.
/// </para>
/// </remarks>
public static class CompositeKeyCustody
{
    /// <summary>The keychain item's service name; a test points it at a throwaway item instead.</summary>
    public static string KeychainService { get; set; } = "com.alcifra.desktop.composite-keys";

    private const string Format = "alcifra-composite-key";
    private static readonly byte[] AssociatedData = "alcifra-composite-key;v=2"u8.ToArray();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Document(string Format, int V, string Custody, string Data);

    private sealed record LegacyMarker();

    /// <summary>Seals <paramref name="json"/> into <paramref name="path"/> under the platform's custody.</summary>
    public static void Save(string path, string json)
    {
        if (TrySeal(json) is { } sealedDocument)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(sealedDocument, Json));
        }
        else
        {
            File.WriteAllText(path, json);
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>Reads the JSON back; a legacy plaintext file (the previous custody) is returned as it is.</summary>
    /// <exception cref="InvalidDataException">The file was sealed under a custody this machine does not have.</exception>
    public static string Load(string path)
    {
        var text = File.ReadAllText(path);
        Document? document;
        try
        {
            using var probe = JsonDocument.Parse(text);
            if (!probe.RootElement.TryGetProperty("format", out var format)
                || format.GetString() != Format)
            {
                return text; // legacy: the plaintext key document, or something that fails key parsing by name
            }

            document = JsonSerializer.Deserialize<Document>(text, Json);
        }
        catch (JsonException)
        {
            return text;
        }

        if (document is null)
        {
            throw new InvalidDataException($"'{path}' is not a composite key document.");
        }

        return document.Custody switch
        {
#if WINDOWS
            "windows-dpapi" when OperatingSystem.IsWindows() => Encoding.UTF8.GetString(
                ProtectedData.Unprotect(Convert.FromBase64String(document.Data), null, DataProtectionScope.CurrentUser)),
#endif
            "mac-keychain" when OperatingSystem.IsMacOS() => Encoding.UTF8.GetString(
                Unseal(Convert.FromBase64String(document.Data))),
            "windows-dpapi" => throw new InvalidDataException(
                $"'{path}' is sealed by Windows DPAPI and can only be read on the Windows account that saved it."),
            "mac-keychain" => throw new InvalidDataException(
                $"'{path}' is sealed to the macOS keychain and can only be read on the Mac that saved it."),
            _ => throw new InvalidDataException($"'{path}' names a custody this build does not know: '{document.Custody}'."),
        };
    }

    /// <summary>Removes the installation's wrapping key from the keychain — for tests, and for a deliberate reset.</summary>
    public static void DeleteStoredWrappingKey()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        Run("/usr/bin/security", ["delete-generic-password", "-s", KeychainService]);
    }

    private static Document? TrySeal(string json)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            var sealedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser);
            return new Document(Format, 2, "windows-dpapi", Convert.ToBase64String(sealedBytes));
        }
#endif

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                return new Document(Format, 2, "mac-keychain", Convert.ToBase64String(Seal(Encoding.UTF8.GetBytes(json))));
            }
            catch (Exception e) when (e is InvalidOperationException or IOException)
            {
                ApiClientSettings.Logger.LogWarning("Saving a composite key UNSEALED: the keychain answered: {Reason}", e.Message);
                return null;
            }
        }

        // Linux until the credential store lands (owner decision 2026-12-10): owner-only permissions, said at the
        // entity — the wrapping-key work arrives with libsecret.
        return null;
    }

    private static byte[] Seal(byte[] plaintext)
    {
        var key = WrappingKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, AssociatedData);
        return [.. nonce, .. ciphertext, .. tag];
    }

    private static byte[] Unseal(byte[] sealedBytes)
    {
        if (sealedBytes.Length < 12 + 16)
        {
            throw new InvalidDataException("the sealed key is truncated.");
        }

        var nonce = sealedBytes.AsSpan(0, 12);
        var ciphertext = sealedBytes.AsSpan(12, sealedBytes.Length - 28);
        var tag = sealedBytes.AsSpan(sealedBytes.Length - 16);
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(WrappingKey(), 16);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, AssociatedData);
        return plaintext;
    }

    // The wrapping key, created on first use. `security` prints the password it stored, so the round trip is also
    // the proof that the item is readable by this account.
    private static byte[] WrappingKey()
    {
        var found = Run("/usr/bin/security", ["find-generic-password", "-s", KeychainService, "-w"]);
        if (found.ExitCode == 0 && found.Output.Trim() is { Length: > 0 } stored)
        {
            try
            {
                return Convert.FromBase64String(stored.Trim());
            }
            catch (FormatException)
            {
                throw new InvalidOperationException($"the keychain item '{KeychainService}' holds no base64 wrapping key.");
            }
        }

        if (found.ExitCode is not (44 or 0))
        {
            throw new InvalidOperationException(
                $"the keychain refused the wrapping key (exit {found.ExitCode}): {found.Error.Trim()}");
        }

        var key = RandomNumberGenerator.GetBytes(32);
        var added = Run("/usr/bin/security",
            ["add-generic-password", "-U", "-s", KeychainService, "-w", Convert.ToBase64String(key)]);
        if (added.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"the keychain refused to store the wrapping key (exit {added.ExitCode}): {added.Error.Trim()}");
        }

        return key;
    }

    private static (int ExitCode, string Output, string Error) Run(string file, string[] arguments)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"could not run {file}.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error);
    }
}

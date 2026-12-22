using System.Net.Http.Headers;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Commands;
using Alcifra.ConsoleLogging;
using Alcifra.HardwareKeys;
using Microsoft.Extensions.Logging;

namespace Alcifra.Cli.Infrastructure;

/// <summary>
/// What the offline commands take from the host (ADR 1246): the online client for the installation the copy belongs
/// to, the device's offline-signing key (a card certificate), and where its PIN is read. The seams let tests drive the
/// real command surfaces without a network or a card; production uses the defaults.
/// </summary>
public static class OfflineCliHost
{
    /// <summary>Builds the online core for an installation root and bearer token. Replaced in tests.</summary>
    public static Func<string, string, ApiCore> CoreFactory { get; set; } = DefaultCore;

    /// <summary>Resolves the device's enrolled offline-signing card key. Replaced in tests.</summary>
    public static Func<ApiCore, ILogger, CancellationToken, Task<IOfflineSigningKey>> SigningKeyResolver { get; set; } =
        OfflineSigning.ResolveAsync;

    /// <summary>Reads a hidden PIN from the terminal. Replaced in tests so no test needs a TTY.</summary>
    public static Func<string, ILogger, string?> PinReader { get; set; } = SecretInput.ReadHidden;

    /// <summary>Connects the hardware-key card openers to the shared envelope opener; idempotent.</summary>
    public static void Install() => CardKeyHost.Install();

    /// <summary>An online client for <paramref name="apiRoot"/> carrying <paramref name="accessToken"/>.</summary>
    public static ApiCore Core(string apiRoot, string accessToken)
    {
        ArgumentNullException.ThrowIfNull(apiRoot);
        return CoreFactory(apiRoot, accessToken);
    }

    private static ApiCore DefaultCore(string apiRoot, string accessToken)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri(apiRoot.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(2),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return ApiCore.Over(http);
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Alcifra.Api.Security;
using Alcifra.Api.WebDav;
using Alcifra.Application.Abstractions;

namespace Alcifra.Api.Database;

/// <summary>
/// Registers the stores that move from the in-process defaults to the shared Valkey instance when
/// <c>ConnectionStrings:Valkey</c> is set: sign-in throttle counters (ADR 0716), WebDAV locks (ADR 1052) and
/// the read-replica write pins (ADR 1260).
/// </summary>
public static class ValkeyBackedStores
{
    public static IServiceCollection AddValkeyBackedApiStores(this IServiceCollection services)
    {
        services.AddSingleton<IThrottleCounterStore, ValkeyThrottleCounterStore>();
        services.AddSingleton<IWebDavLockStore, ValkeyWebDavLockStore>();
        services.Replace(ServiceDescriptor.Singleton<IDatabaseWritePinStore, ValkeyWritePinStore>());
        return services;
    }
}

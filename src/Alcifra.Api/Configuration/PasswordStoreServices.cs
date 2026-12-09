using Alcifra.Api.PasswordStores;

namespace Alcifra.Api.Configuration;

/// <summary>The password store's services (ADR 0964), registered in one call so Program.cs gains a line, not seven.</summary>
public static class PasswordStoreServices
{
    public static IServiceCollection AddPasswordStores(this IServiceCollection services) =>
        services
            .AddSingleton<SealedRecipientCache>()
            .AddScoped<PasswordStoreTree>()
            .AddScoped<Alcifra.Api.Audience.ContentAudience>()
            .AddScoped<Alcifra.Api.Audience.EncryptedForCaller>()
            .AddScoped<Alcifra.Api.Audience.ContentAudienceBackfill>()
            .AddScoped<Alcifra.Api.Documents.SealInspectionService>()
            .AddScoped<PasswordStoreReaders>()
            .AddScoped<PasswordStoreSealing>()
            .AddScoped<PasswordStoreResourceBuilder>()
            .AddScoped<SealedStoreListing>()
            .AddScoped<PasswordEntryCreation>()
            .AddScoped<PasswordEntryVersions>()
            .AddScoped<PasswordSelfHostGuard>()   // #2716: a sign-in credential for this installation is never stored inside it
            .AddScoped<MyPasswordsProvisioner>()
            .AddScoped<Alcifra.Api.Bookmarks.BookmarkFiles>()
            .AddScoped<PasswordEntryHistory>()
            .AddSingleton<PasswordHistorySweepWorker>()
            .AddHostedService(sp => sp.GetRequiredService<PasswordHistorySweepWorker>());
}

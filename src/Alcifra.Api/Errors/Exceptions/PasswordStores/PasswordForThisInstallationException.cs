using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.PasswordStores;

// A password entry must never carry the sign-in credential OF THIS INSTALLATION (#2716, owner decisions 2026-12-09):
// the vault would be locked behind the very key it holds, and a person locked out could not reach the recovery
// material either. The check reads the plain Site index field (ADR 0973) — the sealed secret is never inspected.
public sealed class PasswordForThisInstallationException : PasswordStoreException
{
    public PasswordForThisInstallationException()
        : base("PASSWORD_FOR_THIS_INSTALLATION", StatusCodes.Status422UnprocessableEntity,
            $"This password signs you in to this installation, and storing it here would lock you out. "
            + $"Keep your {Alcifra.Localization.Strings.ProductName} sign-in (and its recovery codes) outside this installation.")
    {
    }
}

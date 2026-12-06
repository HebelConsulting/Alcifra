using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.PushRegistrations;

/// <summary>
/// A setting that names the phone push server was given something that is not an absolute http(s) address: the phone must
/// be able to reach it, and the app checks a distributor's endpoint against it — anything else would be refused on every
/// phone with no one to ask why.
/// </summary>
/// <remarks>
/// One exception for the two settings that carry the address — the installation's default (core #2615) and a tenant's
/// override (#2619) — because it is one rule and one code; a caller nowhere keys on which surface refused it.
/// </remarks>
public sealed class PushServerAddressInvalidException : ApiException
{
    public PushServerAddressInvalidException()
        : base("PUSH_SERVER_INVALID_ADDRESS", StatusCodes.Status400BadRequest,
            "A push server needs an absolute http or https address.")
    {
    }
}

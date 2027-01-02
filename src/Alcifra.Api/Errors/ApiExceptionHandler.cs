using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Alcifra.Api.Errors;

// Registered via app.UseExceptionHandler() — see ADR "Hypermedia envelope and Problem Details errors
// (foundation slice)". Translates an ApiException into its own errorCode/status; any other unhandled
// exception falls back to a generic 500 with errorCode "INTERNAL_ERROR" rather than leaking exception
// details to the client. Logs by severity (ADR "Enterprise-grade structured logging with Serilog"): a 500 is
// an Error (an exception for an admin to investigate), a handled 4xx business/validation error is Debug (normal
// control flow — no clutter at Information).
public class ApiExceptionHandler : IExceptionHandler
{
    private readonly ILogger<ApiExceptionHandler> _logger;

    public ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) => _logger = logger;

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        // THE CALLER LEFT. Nothing failed here, and saying otherwise costs twice over: it logs an Error an
        // administrator is asked to investigate, and it writes a body to a socket nobody is reading.
        //
        // A cancelled request unwinds through whatever await happened to be pending, so the exception names
        // an innocent bystander — on the kiosk (#1142) it surfaced from an S3 PUT and read as object storage
        // timing out. It was not: the AWS SDK's default timeout is ALSO 100 s, which is exactly the default
        // HttpClient.Timeout the Blazor and desktop clients both inherit, and the two coincide into a very
        // convincing wrong answer. The log's own ordering is what settled it — the PUT was logged in the same
        // second it threw, so it had not been running 100 s; it met a token that was already cancelled.
        //
        // 499 is nginx's, not an IANA code, and is chosen precisely because it never reaches a client: it
        // marks the access log so "the user gave up" stays distinguishable from "we broke", which is the
        // distinction that was lost. Returning 500 here is what made a slow operation look like a fault.
        if (httpContext.RequestAborted.IsCancellationRequested && exception is OperationCanceledException)
        {
            _logger.LogDebug(
                "Request {Method} {Path} was abandoned by the caller before it finished; no response was written.",
                httpContext.Request.Method, httpContext.Request.Path);

            if (!httpContext.Response.HasStarted)
            {
                httpContext.Response.StatusCode = 499;
            }

            return true;
        }

        string? localizedByModule = null;
        string? localizedByCatalog = null;
        var (errorCode, statusCode, detail) = exception switch
        {
            ApiException apiException => (apiException.ErrorCode, apiException.StatusCode, apiException.Message),
            // A module's refusal (ADR 0737): same wire shape as a core one — a module error must be
            // indistinguishable from a native error, which is the whole point of real controllers.
            Alcifra.ModuleAbi.ModuleApiException moduleException =>
                (moduleException.ErrorCode, moduleException.StatusCode, moduleException.Message),
            // The strict tier refusing a door that cannot carry an envelope (#1394, ADR 0829). Thrown from
            // the storage seam, which cannot reference this project's exception types — the same reason the
            // module case above exists, and the same wire shape.
            Alcifra.Application.Abstractions.PlaintextContentRefusedException plaintext =>
                (plaintext.ErrorCode, plaintext.StatusCode, plaintext.Message),
            // The encryption service refusing a KEY call (#1511, ADR 0865). Same reason as the two cases
            // above — thrown from the storage seam, which cannot reference this project's exception types —
            // and reachable from every controller that reads through that seam, so there is no one place a
            // translation could sit. Without this the at-rest read path answered INTERNAL_ERROR while the
            // service had already named the cause, and the log line below is what carries its words.
            Alcifra.Infrastructure.Storage.AtRestKeyRefusedException key =>
                (key.ErrorCode, key.ApiStatusCode, key.ApiDetail),
            // The object was wrapped by a key its generation no longer holds (#1510, ADR 0867). Distinct from
            // the case above on purpose: that one may be an outage that recovers, this one never does — so
            // "try again shortly" would be false, and a reader is told to quote it to an administrator
            // instead. The two thumbprints that identify the fault are in the Error line, not in the reply.
            Alcifra.Infrastructure.Storage.AtRestKeyChangedException changed =>
                (changed.ErrorCode, changed.ApiStatusCode, changed.ApiDetail),
            // The store holds encrypted objects and this process has no encryption service (#1582). A
            // CONFIGURATION fault, not a missing artefact — which is exactly how it used to surface, because
            // the degradation handlers that turn "could not produce a preview/text layout" into a quiet null
            // caught it along with everything else. A find box that can never match, and nothing on screen
            // saying why.
            Alcifra.Infrastructure.Storage.EncryptedObjectWithoutEncryptionServiceException unconfigured =>
                (unconfigured.ErrorCode, unconfigured.ApiStatusCode, unconfigured.ApiDetail),
            // The personal space's standing folders refusing a rename, a move or a delete from a path that does not
            // translate its own save (the rename and move endpoints commit through the document's verb contract): the
            // same code the translating paths answer, rather than a 500 for a rule the caller can act on (ADR 0964).
            Alcifra.Domain.Documents.PersonalSpaceStructureException structure =>
                ("PERSONAL_SPACE_STRUCTURE", StatusCodes.Status409Conflict, structure.Message),
            // An account address on a domain the tenant has not declared as a verified identity domain (ADR 1294).
            Alcifra.Domain.Users.UserEmailDomainNotIdentityException emailDomain =>
                ("USER_EMAIL_DOMAIN_NOT_IDENTITY", StatusCodes.Status400BadRequest, emailDomain.Message),
            // A version filed through a path that does not translate its own save (ABI 1.29, ADR 1046).
            Alcifra.Domain.Masks.ContentExtensionNotAcceptedException content =>
                ("CONTENT_EXTENSION_NOT_ACCEPTED", StatusCodes.Status415UnsupportedMediaType, content.Message),
            // A mask changed by a path that does not translate its own save, while something holds the document (ADR 1074).
            Alcifra.Domain.Masks.MaskHeldByReferenceException held =>
                ("MASK_HELD_BY_REFERENCE", StatusCodes.Status409Conflict, held.Message),
            // A typed, exclusive folder refusing where a save path that does not translate its own save placed
            // something (#2558: the certificate settings/policy saves create the "Reader certificates" folder). The
            // message names the rule and the remedy, so it must reach the caller — a 500 sent the vendor looking for
            // a build defect. Same code the translating document paths answer.
            Alcifra.Domain.Masks.TypedFolderContainmentException containment =>
                ("TYPED_FOLDER_CONTAINMENT", StatusCodes.Status409Conflict, containment.Message),
            _ => ("INTERNAL_ERROR", StatusCodes.Status500InternalServerError, "An unexpected error occurred."),
        };

        // The REQUEST's culture, from the feature — never CurrentUICulture: the exception unwound out
        // of the localization middleware's async scope before the handler ran, so the ambient culture
        // has reverted to the default and every handler-thrown refusal resolved to English while the
        // module marker claimed it was localized (found live 2026-09-08; the engine-composed
        // refusals never hit this because they localize in-request).
        var culture = httpContext.Features.Get<Microsoft.AspNetCore.Localization.IRequestCultureFeature>()
            ?.RequestCulture.UICulture ?? System.Globalization.CultureInfo.CurrentUICulture;

        // The module's catalog text for the request culture (ABI 0.10, ADR 0767): the detail becomes the
        // localized sentence and the problem carries the module id — the clients' license to render it
        // (their no-server-detail rule guards against unlocalizable English, which this is not). The acting
        // module comes from the request's module scope when set; otherwise the code finds its module, since
        // module codes are prefixed by convention. Falls back to the composed invariant message untouched.
        if (exception is Alcifra.ModuleAbi.ModuleApiException m)
        {
            var modules = httpContext.RequestServices.GetService<IReadOnlyList<Infrastructure.Modules.ModuleLoader.LoadedModule>>() ?? [];
            var actingModule = httpContext.RequestServices.GetService<Infrastructure.Modules.ModuleIdentityAccessor>()?.ModuleId;
            if (Infrastructure.Modules.ModuleTextResolver.Resolve(
                    modules, actingModule, m.ErrorCode, m.Args.Count > 0 ? m.Args[0] : null,
                    culture) is { } resolved)
            {
                detail = Infrastructure.Modules.ModuleTextResolver.Format(resolved.Template, m.Args);
                localizedByModule = resolved.ModuleId;
            }
        }
        // The CORE's own catalog, the same table the clients localize from (#2600, ADR 1131): the sentence is
        // composed here for the request culture and the problem carries "localized" — the module mechanism of
        // ADR 0767 extended to the core's refusals, so every surface can show the server's own words in the
        // user's language instead of mapping the code alone. Codes without an entry keep the invariant English
        // detail, which no client renders (the no-server-detail rule).
        else if (exception is not Alcifra.ModuleAbi.ModuleApiException
            && Alcifra.Localization.ApiErrorKeys.For(errorCode) is { } textKey
            // Only a BARE refusal is replaced: one whose exception takes no data into its sentence (the parameterless
            // constructors). A refusal that carried specifics — the policy's addresses, the App Attest reason — keeps
            // its own composed detail, which the clients never render (they localize by code); replacing it would lose
            // exactly what the refusal explained (found by the E2E legs on #2605).
            && exception.GetType().GetConstructors().All(ctor => ctor.GetParameters().Length == 0))
        {
            detail = Alcifra.Localization.Strings.Get(textKey, culture);
            localizedByCatalog = "core";
        }

        if (statusCode >= StatusCodes.Status500InternalServerError)
        {
            _logger.LogError(exception, "Request {Method} {Path} failed with {ErrorCode} ({StatusCode})",
                httpContext.Request.Method, httpContext.Request.Path, errorCode, statusCode);
        }
        else
        {
            _logger.LogDebug("Request {Method} {Path} rejected with {ErrorCode} ({StatusCode}): {Detail}",
                httpContext.Request.Method, httpContext.Request.Path, errorCode, statusCode, detail);
        }

        var problemDetails = new ProblemDetails
        {
            Status = statusCode,
            Title = ReasonPhrases.GetReasonPhrase(statusCode),
            Detail = detail,
            Instance = httpContext.Request.Path,
        };
        problemDetails.Extensions["errorCode"] = errorCode;
        if (localizedByModule is not null)
        {
            problemDetails.Extensions["module"] = localizedByModule;
        }

        if (localizedByCatalog is not null)
        {
            problemDetails.Extensions["localized"] = localizedByCatalog;
        }
        foreach (var (key, value) in (exception as ApiException)?.Extensions ?? new Dictionary<string, object?>())
        {
            problemDetails.Extensions[key] = value;
        }

        httpContext.Response.StatusCode = statusCode;
        // RFC 7807's own media type, not plain application/json — see ADR "API versioning and error
        // response model".
        await httpContext.Response.WriteAsJsonAsync(problemDetails, options: null, contentType: "application/problem+json", cancellationToken);

        return true;
    }
}

// In-place access-token renewal for the web client (#3002, ADR 1249).
//
// The OIDC library already renews silently against the OpenIddict cookie by running `prompt=none` in a hidden
// iframe (`UserManager.signinSilent`). Its `getAccessToken` only does so once the client-side clock says the token
// is expired; at the expiry boundary (or with clock skew) a request can go out with a token the server has just
// rejected, and without this the 401 handler reloads the whole page and loses the action in flight.
//
// Called by AccessTokenRenewalHandler after such a 401: force one silent renew, store the new user (so the next
// `getAccessToken` sees it), and return the new access token; null when the cookie session is gone.
let alcifraSilentRenewInFlight = null;

window.alcifraTrySilentRenew = function () {
    if (alcifraSilentRenewInFlight) {
        return alcifraSilentRenewInFlight;
    }

    alcifraSilentRenewInFlight = (async () => {
        try {
            const auth = window.AuthenticationService;
            const manager = auth && auth.instance && auth.instance._userManager;
            if (!manager || typeof manager.signinSilent !== "function") {
                return null;
            }

            const user = await manager.signinSilent();
            if (!user || !user.access_token) {
                return null;
            }

            // signinSilent stores the user itself; storing again is harmless and keeps the provider's cached
            // user in step with the renewal.
            if (typeof manager.storeUser === "function") {
                await manager.storeUser(user);
            }

            return user.access_token;
        } catch {
            return null;
        }
    })().finally(() => {
        alcifraSilentRenewInFlight = null;
    });

    return alcifraSilentRenewInFlight;
};

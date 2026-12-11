#!/bin/sh
# Install the industry modules this deployment pins, and refuse to finish if it cannot (ADR 0799).
#
# Runs as a one-shot BEFORE the API starts — a fourth init step beside db-init, storage-init and openbao-init,
# and an initContainer in the Helm chart. The application is never given the package credential and never
# resolves anything at startup: a feed outage must be a failed init step, not a boot failure of the whole app.
#
# WHY IT REFUSES RATHER THAN DEGRADES. A tenant holding an active module licence whose module did not install
# loses its controllers, masks and transitions, and every module route answers 404 MODULE_NOT_ACTIVE — which
# reads as "the feature was never built" rather than "it is not installed". That is exactly the invisible
# failure #1242 was, so the fix for it must not reintroduce it one layer down.
#
# TOOLING: a .nupkg is a ZIP, so this needs no NuGet tooling and no SDK image — plain alpine is enough. But
# `unzip` and `sha512sum` are NOT on alpine's PATH (verified, 3.22.5); they exist only as busybox applets, so
# every call below is explicit. `wget` IS on PATH and takes --header, which is how the bearer token is sent.
set -eu

MODULES_ENV="${MODULES_ENV:-/modules.env}"
TARGET="${TARGET:-/modules}"
# Each name is the ALCIFRA_ setting (#2642 retired the pre-rename SA_ spellings)
# (#2642, ADR 1145 — the retirement trigger is the first release in which no deployment sets the old name).
FEED="${ALCIFRA_MODULE_FEED:-https://get.alcifra.com/nuget}"
MODULES="${ALCIFRA_MODULES:-}"

# …UNIONED with every ALCIFRA_MODULES_<KEY> (ADR 0870's rollout).
# Each add-on overlay names ITS module in a key of its own, because compose merges an overlay's environment by
# KEY: two overlays both setting the module list means the later file silently replaces the earlier one's list,
# and that deployment boots with one module missing — answering 404 MODULE_NOT_ACTIVE on its routes as though
# it were never installed. A separate key per overlay cannot collide. The list itself still works, so an
# installer older than this and a deployment setting the list directly both keep their meaning. (_MODULES_ with
# the S and the trailing underscore — so ALCIFRA_MODULE_TOKEN/_FEED are never read.)
for extra in $(env | busybox grep -E '^ALCIFRA_MODULES_[A-Z0-9_]+=' | busybox sed -E 's/^[^=]*=//'); do
    case " $MODULES " in
        *" $extra "*) ;;
        *) MODULES="${MODULES:+$MODULES }$extra" ;;
    esac
done
MODULE_TOKEN="${ALCIFRA_MODULE_TOKEN:-}"

die() { echo "modules-init: FAILED — $*" >&2; exit 1; }

# WHICH modules this deployment installs is the deployment's choice; modules.env only says which VERSION.
# Empty is the default and is a legitimate answer: the dev stack runs core-only, so `docker compose up --build`
# needs no package credential and keeps working exactly as the README documents.
if [ -z "$MODULES" ]; then
    echo "modules-init: ALCIFRA_MODULES is empty — this deployment installs no module. Nothing to do."
    exit 0
fi

[ -f "$MODULES_ENV" ] || die "$MODULES_ENV not found, but ALCIFRA_MODULES asks for: $MODULES"
# WHERE a module comes from is its pin's: the vendor feed by default, or nuget.org for an OPEN-SOURCE module that
# needs no licence (the Messenger, core ADR 0948) — `<KEY>_SOURCE=nuget.org`. nuget.org serves anonymously, so no
# token is sent there; the pinned digest is checked exactly the same, so the source changes where the bytes come
# from and never whether they are the bytes named.
NUGET_ORG="https://api.nuget.org/v3-flatcontainer"

# Read one pinned value. Deliberately parsed rather than sourced: modules.env is plain KEY=VALUE and sourcing it
# would execute whatever it contains.
pin() { busybox grep -E "^$1=" "$MODULES_ENV" | busybox sed -E "s/^$1=//" | tail -1; }

mkdir -p "$TARGET"

for key in $MODULES; do
    package="$(pin "${key}_PACKAGE")"
    version="$(pin "${key}_VERSION")"
    digest="$(pin "${key}_SHA512")"
    source="$(pin "${key}_SOURCE")"

    [ -n "$package" ] || die "$key has no ${key}_PACKAGE in $MODULES_ENV."
    [ -n "$version" ] || die "$key has no ${key}_VERSION in $MODULES_ENV."
    # A placeholder pin is refused HERE rather than at edit time, because a module nobody installs may honestly
    # have no version yet — it stops being honest the moment a deployment asks for it.
    [ "$version" != "0.0.0" ] || die "$key is pinned at the placeholder 0.0.0 in $MODULES_ENV, but this
  deployment asks to install it. Pin the version the module repository actually published."
    [ -n "$digest" ] || die "$key has no ${key}_SHA512 in $MODULES_ENV. A version without a digest installs
  bytes nobody has checked, which is the thing ADR 0799 exists to end."

    lower="$(echo "$package" | tr 'A-Z' 'a-z')"
    case "$source" in
        nuget.org)
            url="$NUGET_ORG/$lower/$version/$lower.$version.nupkg"
            from="nuget.org"
            auth="" ;;
        "")
            [ -n "$MODULE_TOKEN" ] || die "ALCIFRA_MODULE_TOKEN is unset, and $package comes from the vendor feed, which
  serves nothing anonymously: set it to this installation's pull credential from the vendor (or, against GitHub
  Packages, a read:packages token)."
            url="$FEED/download/$lower/$version/$lower.$version.nupkg"
            from="$FEED"
            auth="Authorization: Bearer $MODULE_TOKEN" ;;
        *) die "${key}_SOURCE is '$source' in $MODULES_ENV; the only other source is nuget.org (empty means the vendor feed)." ;;
    esac
    nupkg="/tmp/$lower.$version.nupkg"

    echo "modules-init: fetching $package $version from $from"
    # curl, NOT busybox wget, and this was found by the FIRST real download (#1246): GitHub Packages answers
    # with a redirect to a PRESIGNED blob URL, busybox wget forwards the Authorization header across that
    # cross-host redirect, and the blob store rejects the request with a 403 that reads as a signature
    # problem. curl strips Authorization on a cross-host redirect BY DESIGN, which is exactly the behaviour
    # a presigned URL needs. Installed here rather than baked into an image: this script's contract is
    # "plain alpine", and the init already cannot do its job without the network this one apk call uses.
    command -v curl >/dev/null 2>&1 || apk add --no-cache curl >/dev/null \
        || die "curl is unavailable and could not be installed — the feed's presigned-blob redirect cannot
  be followed with busybox wget (it forwards the Authorization header, which the blob store refuses)."
    # A TRANSIENT fetch is retried before it fails the night (#2629): the 2026-12-06 reset installed nothing — the
    # same script installed all four modules hours later with the same configuration — and a pull-time hiccup must
    # not leave a silent empty stack. Only NETWORK-class failures retry (DNS, connect, timeout, TLS, empty reply);
    # a 404 is the version's or the token's answer and retrying it would only delay the same sentence.
    attempt=1
    while :; do
        if curl -fsSL ${auth:+-H "$auth"} -o "$nupkg" "$url"; then
            break
        else
            rc=$?
            case "$rc" in
                6|7|28|35|52|56) ;;
                *) die "could not download $package $version from $from (curl exit $rc).
  curl's own line above says which of the two this is, and they need different fixes: a 404 means the version
  is not published (or the token cannot see it), a refused connection means the feed is unreachable." ;;
            esac
            [ "$attempt" -lt 3 ] || die "could not download $package $version from $from after $attempt attempts
  (the last curl exit was $rc) — the feed stayed unreachable; the rest of the night must not run without this module."
            echo "modules-init: download attempt $attempt failed (curl exit $rc) — retrying in $((attempt * 15)) s"
            sleep $((attempt * 15))
            attempt=$((attempt + 1))
        fi
    done

    actual="$(busybox sha512sum "$nupkg" | busybox cut -d' ' -f1 | busybox xxd -r -p | busybox base64 | tr -d '\n')"
    [ "$actual" = "$digest" ] || die "$package $version does not match its pinned digest.
  pinned:   $digest
  actual:   $actual
  Nothing was installed. If the version is right, the pin is stale — update ${key}_SHA512 in modules.env."

    # Unpack into a staging directory and swap it in, never over a directory in place. A running host maps a
    # module assembly lazily, so overwriting one under it poisons IL that has not been JITted yet and surfaces
    # as "Bad IL range" hours later. Nothing is running yet at init time, but the safe form costs one mv.
    staging="/tmp/stage-$lower"
    rm -rf "$staging" && mkdir -p "$staging"
    busybox unzip -q "$nupkg" 'lib/*' -d "$staging" || die "$package $version has no lib/ payload."

    dest="$TARGET/$lower"
    rm -rf "$dest.new" && mkdir -p "$dest.new"
    # Only the assemblies, flattened. This is deliberately the same shape the hand-copied DLL had: the host
    # already provides Alcifra.ModuleAbi, so shipping the package's copy of it alongside would invite the
    # same type loaded twice from two contexts.
    find "$staging/lib" -name '*.dll' -exec cp {} "$dest.new/" \; 2>/dev/null || true
    [ -n "$(ls -A "$dest.new")" ] || die "$package $version unpacked no assemblies."

    rm -rf "$dest" && mv "$dest.new" "$dest"
    rm -rf "$staging" "$nupkg"
    echo "modules-init: installed $package $version into $dest"
done

echo "modules-init: done."

#!/usr/bin/env bash
# Sets up a GitHub Actions self-hosted runner for the HebelConsulting org on this Mac (ADR 1122): labelled with the
# machine's own name (the automatic `macOS` label every macOS runner carries is the shared selector — GitHub matches
# labels case-insensitively), registered unattended at ORG level (the `mac` group, restricted to the PRIVATE
# repositories), and started as a per-user launchd service so it survives a reboot and runs in the desktop session
# Xcode and the signing keychain need.
#
#   scripts/setup-macos-runner.sh macos-m4     # this MacBook (Apple silicon, M4)
#   scripts/setup-macos-runner.sh macos-m1     # the other MacBook (Apple silicon, M1)
#
# Requires, on the machine:
#   - gh authenticated with the admin:org scope:   gh auth refresh -s admin:org
#   - Xcode 27 or later, selected:                 sudo xcode-select -s /Applications/Xcode.app
#     (the mobile SDK is net10.0-ios27.1 and the core's desktop packaging requires Xcode 27.2's toolchain)
#   - the machine's login user must be the one who holds the signing keychain for desktop packaging (macOS keychain
#     search list; see the packaging notes), because the launchd agent runs jobs in that session.
#
# This script registers the RUNNER and checks Xcode; it does not install the release toolchain. That is
# docs/deploy/macos-runners.md: the LTS .NET 10 cask (never the STS `dotnet` formula), the MAUI/macOS workloads
# (installed FROM the repository, so global.json picks 10.x), JDK 21, the Android SDK components, and which
# secrets the workflows bring from the CI/CD store versus which are still copied by hand.
#
# Safe to re-run: re-registers with --replace, so a stale or half-removed runner heals.
set -euo pipefail

label="${1:-}"
case "$label" in
  macos-m4|macos-m1) ;;
  *) echo "usage: $0 macos-m4|macos-m1" >&2; exit 2 ;;
esac

org="HebelConsulting"
dir="${RUNNER_DIR:-$HOME/actions-runner}"
name="$(hostname -s)-$label"

echo "== GitHub authentication"
gh api user --jq .login > /dev/null   # fails when not logged in
if ! gh api "orgs/$org/actions/runners?per_page=1" > /dev/null 2>&1; then
  echo "This gh login cannot manage org runners. Run: gh auth refresh -s admin:org" >&2
  exit 1
fi

echo "== Xcode"
xcodebuild -version
case "$(xcode-select -p)" in
  /Applications/Xcode*.app/Contents/Developer) ;;
  *) echo "Select an Xcode 27 toolchain first: sudo xcode-select -s /Applications/Xcode.app" >&2; exit 1 ;;
esac
[ -n "$(xcrun --sdk iphoneos --show-sdk-version 2>/dev/null || true)" ] \
  || { echo "The selected Xcode carries no iOS SDK." >&2; exit 1; }

echo "== Runner agent in $dir"
mkdir -p "$dir"
if [ ! -x "$dir/config.sh" ]; then
  version=$(gh api repos/actions/runner/releases/latest --jq .tag_name | sed 's/^v//')
  tarball="actions-runner-osx-arm64-$version.tar.gz"
  curl -sSfL "https://github.com/actions/runner/releases/download/v$version/$tarball" -o "$dir/$tarball"
  tar -xzf "$dir/$tarball" -C "$dir"
  rm -f "$dir/$tarball"
  echo "Installed runner $version."
fi

if [ -f "$dir/.runner" ]; then
  # Already registered (perhaps under another name): labels are set through the API, so a re-run heals a machine whose
  # labels drifted instead of failing on "already configured". "macos" cannot be added — it duplicates the automatic
  # `macOS` label GitHub owns.
  echo "== Already registered: setting the machine's label ($label)"
  id=$(python3 -c "import json;print(json.load(open('$dir/.runner',encoding='utf-8-sig'))['agentId'])")
  gh api -X PUT "orgs/$org/actions/runners/$id/labels" -f "labels[]=$label" --jq '[.labels[].name]'
else
  echo "== Registration (org-level; the token is minted for this run, used once, and never printed)"
  token=$(gh api -X POST "orgs/$org/actions/runners/registration-token" --jq .token)
  (
    cd "$dir"
    ./config.sh --url "https://github.com/$org" --token "$token" \
      --name "$name" --labels "$label" --unattended --replace
  )
  unset token
fi

echo "== Service (per-user launchd; jobs run in your desktop session)"
(
  cd "$dir"
  ./svc.sh stop > /dev/null 2>&1 || true
  ./svc.sh uninstall > /dev/null 2>&1 || true
  ./svc.sh install
  ./svc.sh start
  ./svc.sh status || true
)

cat <<EOF

== Next steps
  - On GitHub, keep the org runner group (`mac`) restricted to the repositories whose hosted macOS minutes BILL — the
    PRIVATE ones (AlcifraPrivate, AlcifraMobile) — with public repositories NOT allowed: a public repository's macOS
    jobs are free on GitHub-hosted runners and never touch our hardware.
  - The M1 needs Xcode 27 installed by hand (Apple's licence): App Store or developer.apple.com, then xcode-select as above.
  - Desktop packaging additionally needs the Developer ID signing identity and the notary profile that
    scripts/package-macos-dmg.sh expects (see docs/deploy/release.md); the iOS CI jobs need only Xcode.
EOF

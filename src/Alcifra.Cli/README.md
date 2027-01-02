# alcifra — the Alcifra administrative CLI

## What Alcifra is

**Alcifra** is an open-source (Apache-2.0) **enterprise document management system**: an archive in which an
organisation files, finds, controls and keeps its documents. It covers the essentials of the category:

- **Repositories and folders**, with **index data** described by masks (typed fields per kind of document) and full
  **version history**.
- **Full-text search** across content, names and index data.
- **Permissions** per document, inherited down the tree, with groups, service accounts and clearance levels.
- An **approval workflow** with a task inbox, escalation and reminders.
- An append-only, **hash-chained audit trail**, with retention rules, **legal holds** and WORM storage.
- **Multi-tenancy**, **MFA and passkeys**, and optional **encryption at rest** with smartcard-based reading.
- **Standard protocols**, so an archive can be mounted as a drive (WebDAV) or read from a mail, calendar or address
  book client (IMAP, CalDAV, CardDAV).
- A **web client** and a cross-platform **desktop client**, and **industry modules** that extend the core per tenant.

It runs as a container image beside PostgreSQL, S3-compatible object storage and a search engine, with a Helm chart
for production. The project is also a showcase of how far an AI-assisted, senior-led development process can take an
enterprise-grade system: <https://github.com/HebelConsulting/Alcifra>

## What alcifra does

`alcifra` administers a Alcifra installation over its HTTP API, **following the links the API advertises**
rather than composing addresses, so it keeps working when routes move. It is how an installation is set up and
configured from a terminal or a script:

| Command | For |
|---|---|
| `login`, `whoami` | Sign in (interactively, or as a service account) and show who you are acting as |
| `tenant create`, `tenant standard-repository` | Provision a tenant with its first administrator; choose where Alcifra files what it brings |
| `tenant account-domains show`, `set` | Whether sign-in addresses must sit on the tenant's verified identity domains (the default) or may use any well-formed domain (ADR 1294) |
| `tenant recovery-certificate show`, `set`, `replace` | The tenant's recovery certificate (ADR 0960): every offline export is also sealed to it, so an archive stays readable after its cards expire. Only the PUBLIC certificate is uploaded; `set` refuses where one is set, `replace` where none is. Without one, every offline export is refused (`RECOVERY_CERTIFICATE_REQUIRED`). `show --pem` prints the certificate for a script |
| `tenant offline-cache show`, `set` | What the tenant allows offline copies: desktop and phone apps' offline cache (what it may keep, how it unlocks and refreshes, how long it may stay unlocked) and offline write-back (`--write-back true|false`, allowed by default). It binds the apps, which honour it; a device cannot be forced |
| `tenant push-server show`, `set`, `clear` | The tenant's own phone push server (ADR 1133): the address its phones are told to connect to, overriding the installation's default. `show` also reports the address actually offered — the tenant's, else the installation's, else the deployment configuration's |
| `platform-settings push-server show`, `set`, `clear` | The installation's default phone push server (platform administrator), which every tenant without its own inherits; `clear` returns to the deployment configuration |
| `logs` | Read the client diagnostics this installation collected (#2684, ADR 1146): filter by user (`--user <id>`), minimum level (`--level`) and time (`--since`); `--json` prints one object per line for scripts. The tenant's level, with per-user overrides, decides what clients send; `Off` collects nothing |
| `module list`, `module activate`, `module settings`, `module rebuild` | Activate industry modules with a vendor-signed licence, configure them, rebuild their read models |
| `module action` | Invoke a module's action on a document; a value it reveals once (a credential) is written to a mode-600 file |
| `module upload` | Upload a file through a module's upload link, such as a package or an app for its feed, found on the installation's root |
| `edition publish` | Publish a white-label edition's release to the vendor with its push key; safe to run again until sealed |
| `repository create` | Create a repository, or find the one of that name; prints its id |
| `document export <id> --out <file.zip>` | Export one or more repositories/folders as an importable `.zip` (ADR 0347, ADR 1295): repeat `--anchor <id>`, refine with the Save archive `--filter`, choose `--active` versions and `--include-permissions`; `--all-repositories` exports every active shared repository. Needs `CanExport` |
| `user create` | Create a user, or find the one with that e-mail; prints the id. The password is read from stdin only |
| `user alias list`, `add`, `remove` | A user's identity aliases (ADR 1015): further addresses they are known by, on a verified identity domain. An alias does not sign in; Strict certificate binding accepts a certificate naming one |
| `mail-domain list`, `add`, `roles` | The tenant's domains and their roles: identity (account addresses and aliases live there), receiving (mail is filed), or both. `add` prints the DNS record that proves ownership |
| `certificates list`, `enrol`, `revoke`, `import` | Manage the reader certificates encrypted content is addressed to, including bulk import from a CA. `enrol --from-card` reads the configured hardware token and enrols its reader and offline-signing certificates (e.g. YubiKey slots 9D and 9C) in one command; `--token <serial-or-label>` chooses the token when several carry certificates |
| `certificates policy show`, `set` | What a certificate must meet before it is enrolled; `set --binding strict\|possession` chooses how a certificate is tied to its holder: its address (strict, the default, ADR 0971) or an administrator's enrolment (possession, ADR 1017); `--san-must-match-account on\|off` is the earlier spelling; `--trust-anchors <file>\|none` names the authorities a certificate must chain to, one or several in a PEM file |
| `acl set`, `grant`, `revoke`, `break-inheritance` | Decide who may do what to a document; `break-inheritance` makes a document's own grants the ones that apply |
| `passwords store create`, `show`, `passwords entry create` | Set up a shared password store: create it, then file entries sealed on your machine to every certificate its readers hold. The password is read from stdin only (`printf '%s' "$pw" \| alcifra passwords entry create --store <id> --name … --password-stdin`); a re-run changes nothing |
| `me certificate`, `intray previous` | A user's own certificate, and recovering intray content |
| `inspect <file>`, `inspect --document <id>` | What a sealed file or document is (an encrypted or signed `.p7m`, an S/MIME message, a sealed archive, a password entry's content) and whom it is sealed to, without decrypting it. Signed in, recipients are matched to the installation's certificates (holder, key, revoked, attestation); `--certs <file or folder>` matches the rest; a document is compared with its declared audience (missing, extra). `--try-open` says which of your keys opens it (a hardware key, or `--key <file>`), never keeping the content. `-v` adds algorithms and references, `--extra-verbose` the ASN.1 tree; `--json` for a script. A local file needs no session (ADR 1029) |
| `offline open <file.alcifra> \| --cache <name> \| --cache-dir <dir>` | Open or resume an installation `.alcifra` road copy's sealed working store or a kept lazy cache for offline editing (ADR 1246). Verifies the archive cover against the cached installation signing keys (refreshed while signed in, or `--signing-key <pem>`); a source-exporter-signed copy is read-only. Pending edits resume automatically; the signed container is never modified |
| `offline status`, `offline changes` | Show the opened copy, pending/conflicted/refused counts and last sync; list changes with old and new values — one tab-separated row per change on stdout (idempotency key, sequence, state, operation, target, old, new, conflict/refusal code), summary on stderr |
| `offline folder`, `document`, `version`, `rename`, `move`, `delete`, `field set`, `tags set`, `annotation add\|update\|delete\|embed`, `chat add\|edit`, `reference add\|remove` | Record offline edits through the shared edit journal (ADR 1230): new folders/documents/versions, renames/moves/deletes (`delete --yes`), index fields (by mask name or id), the complete tag set, annotations (and flattening marks into a new version), chat messages/replies and author edits (never deleted) and references. Created ids print on stdout. The copy's capability snapshot is enforced |
| `offline sync [--change <id\|seq>]… \| --all` | Sync selected or all clean pending changes as ONE signed batch: one card PIN prompt per batch on the device's enrolled `offline-signing` certificate, upload/apply, base advancement. Conflicts/refusals stay pending and exit 1 (partial failure). Without a usable signing card it prints the exact `alcifra certificate enrol --purpose offline-signing …` command and fails exit 4 |
| `offline resolve <change> --action …`, `offline discard <change>` | Resolve one conflicted/refused change: `keep-server`, `keep-local`, `keep-both`, `edit-field` (`--value`), `file-duplicate`, `merge-duplicate` (`--duplicate <id>`), `merge-tool` (the configured external three-way merge command with `{base}`, `{local}`, `{server}`, `{result}`), `retarget`, `retarget-version`, `retarget-new`, `discard` |
| `offline settings show`, `set` | This device's offline-sync settings (shared with the desktop): auto-sync (`--auto-sync <true\|false>`) and the external merge-tool command (`--merge-tool '<command>'`, `none` clears) |

Every command has `--help`. For example, to fix how desktop and phone apps unlock their offline cache and keep the rest:

```sh
alcifra tenant offline-cache set --unlock-mode Session --max-unlocked-minutes 10
alcifra tenant offline-cache show
```

Or to see who can open a sealed file:

```sh
alcifra inspect board-pack.p7m --certs ./readers/
# Format:     CMS EnvelopedData
# Encryption: aes256 (2.16.840.1.101.3.4.1.42)
# Recipients: 2
#   - Anna Muster <anna@example.test>
#   - unknown recipient (issuer CN=Somebody Else, serial 4EEB…)
```

Or to work on an offline road copy and sync it back:

```sh
alcifra offline open road.alcifra --signing-key installation-signing.pem
alcifra offline rename <document-id> --name "Signed on the road"
alcifra offline changes                 # id  state  operation  target  old  new  detail
alcifra offline sync                    # one signed batch, one card PIN prompt
alcifra offline settings set --merge-tool 'meld {base} {local} {server} {result}'
```

An installation archive opens read-only if it was signed by a source exporter (no installation to sync back to). A lazy
cache kept by the desktop's **Work offline** is opened with `alcifra offline open --cache <anchor-name>` or
`--cache-dir <directory>` on the same computer; the working store, lazy cache and per-device settings use the same local
folders as the desktop. `offline sync` exits `1` when any item stayed conflicted or refused, and `4` (with the exact
enrolment command) when no offline-signing card certificate is available. Diagnostics go to stderr; only change rows
and created ids go to stdout.

## Install and sign in

```sh
dotnet tool install --global Alcifra.Cli

# the earlier ids SimplArchive.Cli and HebelConsulting.SimplArchive.Cli install `saconsole`; replace them once:
#   dotnet tool uninstall --global SimplArchive.Cli

# interactive: approve the sign-in in your browser; the session is kept for this tool and apass
alcifra login --url https://archive.example.com
alcifra whoami
```

For unattended use, sign in as a tenant **service account** with `alcifra login --client-id <id>`, with the secret
in `ALCIFRA_CLIENT_SECRET` (from the environment, never as an argument).

Requires the .NET 10 runtime. Source, documentation and issues: <https://github.com/HebelConsulting/Alcifra>

## Output

What is meant for a person goes to **stderr**, as plain lines (`warning:` and `error:` mark those levels); add
`--verbose` for diagnostic detail. **stdout carries only a command's result**: the exports of `login`, the id of
`repository create`, `passwords store create` and `entry create` and `tenant standard-repository show`, the entry names of `passwords store show`, the one-time password of `tenant create`, and the change rows and created ids of `offline`. So
`id=$(alcifra repository create --name Customers)` captures exactly the id, and `2>/dev/null` silences the rest.

## Exit codes

The exit status is a script's contract (ADR 1130): **0 on success, and a distinct number for every failure
scenario**, so a script can tell *why* a command failed, not only that it did. The numbers are defined and
documented in code at `src/Alcifra.ConsoleLogging/ExitCodes.cs` and pinned by `ExitCodeTests`.

| Code | Meaning |
|---|---|
| 0 | The command did what was asked. |
| 1 | The run completed and its report lists the items that failed (batch commands only). |
| 2 | The command line was wrong: an unknown command, a missing or malformed option. |
| 3 | The installation could not be reached: a wrong URL, a stopped server, a firewall. |
| 4 | The operation failed and the reason is written above: a refusal the server answered, a validation failure, a domain error. |
| 5 | An unexpected error — a bug; the message names the exception type. |
| 128+N | Interrupted by signal N (`130` SIGINT, `143` SIGTERM) — the POSIX convention, outside the table. |

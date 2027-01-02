# Alcifra

**A showcase of how a senior, AI-driven software developer can produce a complex, enterprise-grade system in a relatively short period of time.**

**Alcifra** is a multi-tenant **sovereign workspace**: a document management system (DMS) with encryption to each person's own key — post-quantum reader keys and quantum-resistant at-rest wrapping included — and open protocols (IMAP, WebDAV, CalDAV, CardDAV) for bring-your-own-device. It is a working system, built end-to-end as a demonstration of AI-assisted software engineering: Clean Architecture, a hypermedia REST API, a web app, a desktop app and phone apps, OAuth/OIDC sign-in with MFA and passkeys, full-text + OCR search — refinable by name, date, author, mask, label and index fields, with the same filter in the search, the archive export and an offline copy — document previews, versioning, ACLs, workflow, audit trails, legal hold & retention, a **fully localized UI (English, German, Italian, Spanish)**, and a production Helm chart — with an extensive automated test suite (unit, integration, container-backed E2E, and browser/desktop UI E2E) and a hardened CI pipeline.

**Website:** [www.alcifra.com](https://www.alcifra.com) — features, manuals and downloads · **Demo:** [demo.alcifra.dev](https://demo.alcifra.dev) · **Downloads:** this repository's [Releases](https://github.com/HebelConsulting/Alcifra/releases)

## What's in it

- **The workbench, on the web and on the desktop** — tree, list, index data, preview and chat side by side (comments and replies editable by their author, with the full revision history one click away); back and forward through every visited folder and document (Alt+←/→, or ⌘[ / ⌘] on macOS); a contact, an appointment or a mail previewed as a card of its own, a contact's or an appointment's with the stored text beneath it; drag and drop to file; versions you can compare; check-out and check-in; approval workflows with a task inbox; tags, reminders, references and external links, and a reference field that offers only the kinds it accepts, with a picture of each; calendars and address books; an intray that straightens and splits scans. A folder holding hundreds of documents loads a page of 200 rows at a time with **Load more**, and its references arrive beside its rows rather than after them; in a folder that has more, filtering and sorting run on the server over the whole folder rather than only the rows already loaded.
- **Electronic invoices file themselves** — a ZUGFeRD/Factur-X PDF or a bare XRechnung XML gets the well-known e-invoice mask on finalisation and carries its invoice number, issue and due dates, seller and buyer with their VAT and tax numbers, currency, totals, payment reference, document type, preceding invoice and its header tax-rate groups as index data, refreshed from each new version. Every index value says who wrote it — a green check where it was read from the document, an orange exclamation where a person edited it — and the orange badge's tooltip names the value the document embeds.
- **Logs that reach the administrator** — the desktop and the phone report their own logs — with the build, the OS and this installation identified — at the level your administrator sets, on a notice you can see and silence unless the level is required. `alcifra logs` reads them server-side, filtered by level, user or time.
- **Each tenant in its own brand** — a tenant can wear its own product name, palette and mark after sign-in, resolved from a brand pack the operator mounts on the installation: the workspace reads as that organisation's product, while the sign-in page and every other anonymous page stay installation-branded.
- **Mark up and sign documents, on every client** — highlight, rectangle, arrow, sticky note and a freehand pen directly on the preview of a PDF or an image, with a **Pastel** and a **Strong** palette, each kind of mark starting in the set that suits it — converted previews of office documents, mail, Markdown, HTML and CSV stay read-only, enforced by the server; a drawing collects its strokes until you press *Finished*, and the sign tool asks for the signer's name at that moment. *Embed annotations…* draws **every** mark into the pages — whatever its kind — and files the result as a **new version**, whose comment says what happened; the document is an ordinary PDF every reader shows the same way. The ribbon's *PDF with annotations* downloads a copy carrying the marks as real PDF annotations, without filing anything.
- **Office documents preview where you are** — on the desktop a locally installed office suite opens an office document when it is present and the document is not sealed; otherwise the server's PDF rendition is used, and when no server conversion is available (offline, or an installation without a converter) the desktop and the phone render an in-memory quick look from the document itself. The preview names its source — converted on the server, by your office suite, or quick look — and a preview generated on the device enters a sealed offline cache sealed on the device to your enrolled keys.
- **Phone and tablet apps** for Android, iPhone and iPad — Android on Google Play, and the same signed APK published at [AlcifraMobileReleases](https://github.com/HebelConsulting/AlcifraMobileReleases) for phones without the store (Obtainium follows that repository — the recipe is in its README, and both channels share one signature, so switching needs no reinstall); iPhone and iPad builds in TestFlight. The archive's tree, previews and search on the go; an offline `.alcifra` archive opened with the phone's own secure key, with the same search over the documents' content; sealed documents opened with a hardware key over NFC or USB-C; the Password Store with autofill in other apps and the browser. The phone's offline copy can be edited on the road and synchronised back — chat messages and their edits, annotations, details and index fields, tags, references, notes, files, versions, typed folders with the fields their mask requires, and contacts and appointments from their card forms — signed with a device-bound offline-signing key; an opened `.alcifra` archive is edited the same way — whether opened with the phone's own key or a hardware card — and unresolved version or content conflicts can be staged for resolution on the desktop.
- **Your own devices, with a password each** — mail, files, calendars and contacts over the open protocols, each device enrolled under *My devices…* with its own password, a QR code for the password and a one-time setup profile a phone's camera can install. In the desktop app, **Connect WebDAV** opens *My devices…* and mounts the drive with the device you pick, so the mounted drive carries that device's own password. A device shows all your calendars and address books, or only your own and the shared ones you tick for it; an iPhone or iPad set up from its profile starts with your own. Revoking a lost phone cuts off that phone only.
- **A Password Store** — logins kept in the archive, sealed on your machine to the hardware keys of the people allowed to read them: folders, shared stores with their own audience, verification codes (TOTP) and passkeys (an entry needs no password when it holds either), import from a password manager's export, autofill in the browser through an extension, and `apass`, a command-line tool in the spirit of `pass`. Beside it, a CI/CD store keeps a pipeline's secrets and variables sealed the same way, `apass` sets them on their repositories, and an `.alcifra` archive opened offline decrypts them too.
- **Bookmarks** — one file per collection in the bookmark format every browser reads, listed in a **Bookmarks** tab on the web and desktop workbenches. The browser extension keeps each file you can read in step as a folder of its own, merging changes bookmark by bookmark. A team shares one by putting it in a shared folder, and that folder's rights decide who gets it.
- **Sealed documents and offline archives** — a document sealed to its audience's keys before it leaves your machine, and a folder — or several selected roots — written as one `.alcifra` archive, sealed to its recipients and to the organisation's recovery certificate (the client says before the folder picker when the export would be refused, such as when no recovery certificate is set); *Inspect seal* shows what a sealed file or document is and who can open it, and the desktop says which of your keys opens it. An archive opens with **no server at all** — on the desktop by double-click, on the phone from its sign-in page with the phone's own enrolled key: the same tree, the same previews, and the same search over names, index fields and the documents' content. On the desktop, the phone and with the `alcifra offline` CLI commands, an archive or an offline copy can also be **edited offline and synchronised back**: new folders, documents, versions, annotations, comments (and author edits of them), index data, tags and references travel as signed batches with one user-presence prompt per batch; per-item base checks hold conflicts for resolution instead of overwriting server work, with duplicate-content merge and an optional external merge tool on desktop/CLI; the user manual’s *Preparing an offline-signing key* section covers enrolling the card-held signing key those batches use. On the desktop, staged batches from another device appear in the sync dialog’s Pending batches tab, where they can be resolved (including with the merge tool) and applied under the desktop’s own signature, and kept offline copies follow a size/age policy that never evicts one with pending edits. On the desktop, each logon profile has its own offline-copy settings — what is kept, a size limit, refresh mode, lock and delete — and opening a document or choosing a folder keeps it offline automatically within that limit, as the tenant’s offline-cache policy allows. On a tenant that refuses plaintext doors, the export's index data, chat and content-naming metadata travel inside the sealed part rather than in the clear. On the desktop, a sealed video or sound plays by ranges without unwrapping the whole envelope first — also on an at-rest-encrypted tenant and through the strict tier's encrypted delivery; an encrypted file in the Messenger plays by ranges where storage is not wrapped at rest.
- **Bringing in an existing archive** — an administrator registers a dedicated source-exporter signing identity and enables migration for the tenant; a registered exporter then loads an existing archive system into an empty repository or folder through resumable, signed migration batches and keeps it synchronised incrementally, with both-changed items held as operator conflicts, refusals on retention/legal hold/WORM, and exporter-signed sealed read-only road copies for use without a server.
- **Modules** — features added per tenant: the **Messenger** (chat sealed to its members' keys; open source, in its own repository, and free), **encryption** (paid, below) and **industry modules** for a trade's own workflows, such as a flight school's bookings, aircraft and training records. **Tube** (free and open source, in its own repository) offers videos filed in the archive to apps that speak the PeerTube API, on browser pages of their own, and in a Tube tab on the web and the desktop, where a video is added to a channel and published — the public demo's channel keeps a playlist per language.

## ▶ Try the live demo

A live instance is running at **<https://demo.alcifra.dev>** — log in and explore the archive of a fictional company, Kristall Holding AG; nothing to install. Three people are advertised, so you can also see the app from a colleague's side:

| Sign in as | Email | Password | What it's for |
|---|---|---|---|
| **Demo Admin** | `admin@demo.alcifra.dev` | `SimplDemo2026!` | The tenant administrator — start here. Sees everything: administration, audit, retention, legal holds, every user's inbox. |
| **Anna Meyer** | `anna@demo.alcifra.dev` | `SimplDemo2026!` | Works in Accounting: edits the whole archive and shares the *Accounting* group inbox, but is a **plain user without tenant-admin rights**. Signing in as a second person is how the collaboration side shows up: chat and mentions from someone else, a workflow review arriving in another inbox. |
| **Tom Fischer** | `tom@demo.alcifra.dev` | `SimplDemo2026!` | The assistant: may **read the archive but not change it** — the account to use if you want to watch a permission actually deny something. |

These are deliberately trivial, publicly posted credentials on a throwaway demo that wipes itself nightly — they are demo furniture, not an example of how the product handles secrets.

It resets to a clean, known state every night at 22:45 UTC (23:45 CET / 00:45 CEST), so feel free to create, upload, workflow, and delete anything. The user manual, in English and German, is one click away at [demo.alcifra.dev/download/manual/](https://demo.alcifra.dev/download/manual/).

> **This demo is not a deployment.** The kiosk above runs in Development with development certificates, a published password and a nightly wipe — it is furniture for exploring, and nothing about it describes how the product is deployed.
>
> **The product itself is built to run for real:** a Helm chart for Kubernetes, a fully automated AWS installation, secrets and certificates from OpenBao, backup/DR scripts, and a readiness gate that **refuses to start outside Development** when any dev-grade setting is present — with no bypass flag. What remains ahead is the proof on a live installation — the automated cloud install has not yet been run end-to-end against a real account — not basic readiness. The chart's high-availability and disaster-recovery behaviour, its rolling schema migrations (expand, then contract) and its self-verifying offsite backups have all been exercised and recorded in a local Kubernetes rehearsal.

## Run it locally (Docker Compose)

The whole stack — API + web/desktop-serving host, Postgres, S3-compatible object storage, OpenSearch + Tika, Gotenberg, OCR, mail catcher, secret store, and a pgAdmin UI — runs from one file:

```bash
docker compose up --build
```

Then open **http://localhost:8080** and log straight into the UI with the seeded demo account:

- **Email:** `admin@alcifra.local`
- **Password:** `SimplDemo2026!`

Two further advertised users share that password — **`anna@alcifra.local`** (Anna Meyer, in Accounting: she edits the archive and shares the *Accounting* group inbox) and **`tom@alcifra.local`** (Tom Fischer, the assistant, who may only read). Signing in as one of them is how you see the collaboration side of the app — chat and mentions from another person, a workflow review arriving in someone else's inbox — and, as Tom, a permission actually being refused. Neither is a tenant admin.

It comes pre-seeded with a demo tenant holding the archive of a fictional Kristall Holding AG — contracts, invoices under review, versions to compare, customers' contacts and calendars — so there's something to explore immediately. (The same file runs under Podman: `podman compose up --build`.) Handy dev UIs: pgAdmin at http://localhost:5050 (auto-connected to the database) and the Mailpit inbox at http://localhost:8025.

The entire UI — both clients plus the shared sign-in page — is available in **English, German, Italian, and Spanish**. Switch language from the flag menu in the web app bar (next to the notifications bell); the desktop app picks it on the logon window.

To try it from **another device on your network** (a phone, a second laptop), set `PROXY_HOST` to this machine's LAN IP/hostname and `S3_PUBLIC_URL` to the matching object-storage proxy URL — an optional Caddy reverse proxy then serves both the app (port 9443) and object storage (port 9444) over HTTPS:

```bash
PROXY_HOST=192.168.1.50 S3_PUBLIC_URL=https://192.168.1.50:9444 docker compose up --build
```

On the device, first visit **https://192.168.1.50:9444** once and accept the self-signed-certificate warning (needed so document previews/uploads work), then browse **https://192.168.1.50:9443** and accept its warning too. (Dev/test only.)

## Desktop app

Alongside the web client, Alcifra ships a cross-platform **desktop client** for macOS, Windows and Linux: opening a document in its native application, a mounted file drive, card-held keys, and everything the web workbench does. Its logon window keeps named **profiles** — each a name, an account and the server it signs in as — with servers (address, style, environment, cached archive signing keys) maintained separately, so one installation can back several profiles and a profile can be edited, copied or deleted without retyping the server. Several PKCS#11 card modules can be configured side by side. Every release attaches self-contained packages to this repository's [Releases](https://github.com/HebelConsulting/Alcifra/releases) — no .NET needed on the target machine. The **macOS `.dmg` is signed and notarized**; the Windows and Linux packages are unsigned, so SmartScreen warns on first run ("More info" → "Run anyway") and the Linux launcher may need `chmod +x`.

To build them yourself:

```bash
scripts/package-macos-dmg.sh          # macOS → dist/Alcifra-<version>-{arm64,x64}.dmg        (run on macOS)
scripts/package-windows-linux.sh      # Win/Linux x64 → dist/Alcifra-<version>-win-x64.zip + -linux-x64.tar.gz
```

A local macOS build without a signing identity is signed ad hoc; the Windows/Linux script cross-builds from any OS with the .NET SDK.

Package managers carry it too — the console tools on macOS and Linux through Homebrew, everything on Linux through signed dnf and apt repositories (Rocky Linux 9+ / RHEL 9+, Debian 12+ / Ubuntu 22.04+):

```bash
brew tap HebelConsulting/alcifra
brew trust HebelConsulting/alcifra  # once per tap: Homebrew refuses a third-party tap until trusted
brew install alcifra-cli apass      # the console tools (macOS and Linuxbrew); the `alcifra` command comes from `alcifra-cli`
brew install --cask alcifra-desktop # the desktop client (macOS)

# Rocky Linux 9+ / RHEL 9+
sudo curl -fsSL https://hebelconsulting.github.io/alcifra-linux-packages/alcifra.repo -o /etc/yum.repos.d/alcifra.repo
sudo dnf install alcifra apass alcifra-desktop

# Debian 12+ / Ubuntu 22.04+
sudo install -d -m 0755 /etc/apt/keyrings
curl -fsSL https://hebelconsulting.github.io/alcifra-linux-packages/keys/alcifra-packages.asc | sudo tee /etc/apt/keyrings/alcifra-packages.asc >/dev/null
curl -fsSL https://hebelconsulting.github.io/alcifra-linux-packages/alcifra.list | sudo tee /etc/apt/sources.list.d/alcifra.list >/dev/null
sudo apt update && sudo apt install alcifra apass alcifra-desktop
```

Every `.rpm` and both repositories' metadata are signed with one key (fingerprint `FCF8130A 205079DE 5A42B95B D7DC20D8 54236C3A`), which each repository serves next to itself; the repositories serve the current and the previous release, so `dnf upgrade`, `apt upgrade` and `brew upgrade` just work.

## Connect your own apps — calendars, contacts, notes, files

Your archive also speaks the protocols your existing apps already know, so calendars, contacts, notes and files show up alongside everything else on your devices rather than only in the workbench:

| What | Where to point the app | Username | Password to use |
|---|---|---|---|
| **Calendars** (CalDAV) | `https://demo.alcifra.dev/caldav` | your email | a device password |
| **Contacts** (CardDAV) | `https://demo.alcifra.dev/carddav` | your email | a device password |
| **Notes** (IMAP) | `demo.alcifra.dev`, port **993**, TLS | your email | a device password |
| **Files** (WebDAV) | `https://demo.alcifra.dev/webdav` | your email | a device password |

**On this demo, each login already has a device:** *Demo device*, whose password is the demo password, for mail,
calendars and contacts; and the account menu offers **Demo profile for iPhone and iPad**, which sets up all three on an
iPhone or iPad in one step; it shows your own calendar and address book, and *My devices…* ticks any shared ones for it. **Anywhere else, use a device password, never your login password.** Open *My devices…* in the account menu (top right) and *Enrol a device…*: each device gets its own password, for whichever of mail, files, calendars and contacts you switch on, shown once with a QR code and every server address. A phone can scan a second code to set up its accounts itself. Revoking a device cuts off that device only, without touching your login or your other devices.

Discovery is supported, so on most apps the host alone is enough and the paths above are the fallback when it asks for a full URL.

**Where your documents show up over IMAP.** Every folder is a mailbox, and each document in it is a message with the file attached. **`INBOX` is your personal space's root**, which normally holds only folders — so an empty inbox is the expected first impression, not a broken sync. The archive's contents are in the *sibling* mailboxes (`Demo Repository/Invoices`, `Templates`, …). By default a mail app shows only emails; turn on **Devices ▸ Mail shows all documents** in the account menu to have every file appear as well.

- **Apple devices** — *System Settings ▸ Internet Accounts ▸ Add Account ▸ Other*, then add a CalDAV or CardDAV account. For notes, add a Mail account and enable **Notes** on it. Worth knowing: the accounts framework quietly refuses plaintext IMAP *and* untrusted certificates — no error is shown, the account simply never syncs — so the TLS port and a trusted certificate are requirements here, not preferences.
- **Android** — the built-in accounts do not speak CalDAV/CardDAV; install a sync app that does and give it the URL, username and app password above. Notes need no extra app: any mail client that supports IMAP will show them.
- **Desktop mail/calendar clients** — usually the smoothest route on any operating system, since one client covers all three protocols. Add a calendar/address book by URL, and a mail account for notes.

**Files (WebDAV) is not universal.** A desktop file manager mounts it directly, and the address *My devices…* shows for files is your account's own (`/webdav/…/<Name (Tenant)>`), so two accounts on one computer are two volumes; **iPhone/iPad have no built-in WebDAV support**, so a third-party file client is needed there. And on an installation configured to deliver only encrypted content, *Files* over WebDAV is deliberately **not offered**: *My devices…* says so for each device, and the web and desktop apps open the same documents — a mounted drive would put unencrypted content in a local cache.

Running your own instance instead of the demo? Substitute your host; the paths and the account-menu steps are identical.

## Install in production

Production deploys via the **Helm chart** in [`charts/alcifra`](charts/alcifra) — an API Deployment/Service/Ingress/HPA/PDB with health probes, non-root containers, and secret wiring; dependencies (Postgres, object storage, OpenSearch, …) are external/managed. The chart's [`values.yaml`](charts/alcifra/values.yaml) documents the full configuration surface, and pre-install/pre-upgrade migration hooks apply schema changes off the app's startup path.

**Scheduled offsite backups that verify themselves** — the chart can run a nightly CronJob that dumps Postgres, mirrors every object bucket to a second S3 endpoint (and snapshots OpenBao where it is raft-backed), then **restores the fresh dump into a throwaway database and compares row counts**, failing loudly the same night a backup stops being restorable. Retention is the target bucket's lifecycle rule, so backups outlive the installation.

Every release publishes the chart, versioned with the release so it installs exactly that release's images: as an
OCI artifact and as a `.tgz` on the release.

```sh
helm upgrade --install alcifra oci://ghcr.io/hebelconsulting/charts/alcifra \
  --version X.Y.Z -n alcifra --create-namespace -f values-production.yaml
```

## Encryption — two paid extras

**Without either, your own hardware keys.** Every installation lets people enrol a smartcard or security key — two per
person — and seals to it what is meant only for them: the mail a device fetches,
where that device asks for it, the Password Store's entries, sealed documents and offline exports. A key is admitted by evidence: a hardware attestation from a root the platform administrator switched on, a CA-issued certificate whose chain reaches a pinned issuer root the tenant's policy admits, or — where the tenant allows it — a software key. A lost or replaced
key is revoked by its holder, or by an administrator who manages users, with a reason that stays on the key; from then
on nothing is sealed to it. A reader certificate is accepted only for receiving sealed content: one whose key usage
permits signing, or whose extended key usage conflicts with decryption, is refused at enrolment — certificates
already enrolled stay as they are. A certificate may assert several e-mail addresses in its subject alternative name;
strict binding accepts it for any of them that is the holder's account address or a confirmed identity alias, and the
hardware-key test shows the SAN addresses it carries.

Beyond that, encryption for Alcifra comes as **two separate products**, and the line between them is not
packaging: it is **whether the component holds a secret.**

**The Encryption Module — encrypted delivery.** Content leaves the archive as an envelope addressed to the
reader's own certificates, of which a person may hold several — one per device, so a smartcard in a computer and
an identity on a phone can both be addressed at once. It holds **nothing**: an envelope is built from *public*
certificates and the private keys never leave the card or device they were created on. Because there is no key
to guard, it needs no hardware security module and no second process — it installs into the archive itself, per
tenant, with a licence.

**The Encryption Service — encryption at rest.** Document content is encrypted where it is stored, with
per-object keys wrapped by an installation key held in a hardware security module the operating organisation
controls; rotating that key re-wraps the keys rather than rewriting the documents. This one *does* hold a
secret — the key that decrypts the archive — which is exactly why it is a separate process with its own
security posture.

They are bought independently, and the level is set **per tenant**, so an archive that needs either can run
beside one that does not:

| | encrypted at rest | encrypted on delivery |
|---|---|---|
| neither | — | — |
| Service | ✓ | — |
| Module | — | ✓ |
| both | ✓ | ✓ |

On top of that, a **strict** level for organisations such as government and defence, where the
archive serves no readable content at all — every read is encrypted to the certificate on the reader's
smartcard, and full-text search across document contents is given up in exchange, while names, index fields and
dates stay searchable. A contact, an appointment and an email are previewed there as cards too: sealed
envelopes that the reader's key opens in memory, read-only.

It is **custody, not mathematics**: with the Service, content is never stored in readable form, the keys live in
hardware the organisation controls, and every decryption is recorded — but it *can* decrypt, because that is
what lets a lost or reissued smartcard be replaced without losing access to the archive. It is not a claim that
nobody could ever read your documents, and a system able to re-key on card reissue could not honestly make that
claim. The Module makes a narrower and simpler claim: what leaves the archive is readable only by the person it
was addressed to — and, where it is used without the Service, **what is stored is not encrypted**.

### Post-quantum, where it matters

- **Reader keys are composite.** A reader's certificate may carry ML-KEM-768 beside a classical P-256 key — safe if either half holds. A tenant can stop new sealed content from being addressed to **software** reader certificates that carry no ML-KEM half; the switch never revokes a key and never makes what it already holds unreadable, and hardware security keys stay addressable as before. Issued by the certificate authority against a possession challenge, imported on the desktop; a card- or secure-element-held classical half can come later without changing the certificate's shape.
- **At-rest wrapping is quantum-resistant.** New key-encryption generations are symmetric on the HSM and publish a public post-quantum wrapping key (a composite carrier certificate); client uploads seal to it. Rotation re-wraps the recorded corpus as metadata only — restartable, and no blob is rewritten.
- **Server-blind stores keep themselves honest.** Password entries, CI/CD entries and sealed documents created before a member's new key flag *needs a re-seal* on every client; opening one with a still-valid key re-seals it automatically to the audience's current keys (on the desktop for the password store, CI/CD stores and sealed documents), and `alcifra passwords store reseal-status` is the operator's count that falls.
- **Strict-tier reads can skip the API.** The archive mints a short-lived Ed25519-signed door carrying the reader's enrolled certificates and a presigned ciphertext address; the encryption service verifies with its public key only and accepts no certificate from the caller — a leaked door yields ciphertext for the enrolled keys, like a presigned URL.
- **The standing exception, stated:** mail S/MIME stays classical by nature (external recipients' certificates); signatures are a separate axis.

## Architecture at a glance

- **Clean Architecture** — `Domain` → `Application` → `Infrastructure`/`Auth` → `Api` → `Client`/`Worker`, with the dependency direction enforced as tests.
- **Multi-tenant by construction** — global tenant query filters, per-tenant object-storage buckets, per-tenant verified identity and receiving e-mail domains governing account addresses (with an explicit tenant switch for external account domains), and per-tenant tamper-evident (hash-chained, WORM-sealed) audit trails.
- **Hypermedia REST API** — RFC 7807 problem details, ETag/`If-Match` optimistic concurrency, media-type API versioning, and independent JSON/XML content negotiation.
- **Documents** — a unified tree where a repository, a folder, and a leaf are all one `Document` type; immutable versioned metadata "masks"; EAV index fields; document-scoped ACLs with inheritance + override; one upload step commits once — its document or version, search-index queue and audit share a transaction — with repeated lookups cached and the kiosk's database pool pre-warmed.
- **Search & preview** — OpenSearch full-text over content (Apache Tika; scans become searchable PDFs via an **OCRmyPDF/Tesseract** sidecar), faceted navigation, search hit-overlays, and on-demand previews/renditions (images, Office → PDF via Gotenberg, email, Markdown, …).
- **Enterprise features** — approval workflow, notifications (in-app + email + push + real-time), legal hold & retention with WORM immutability, check-out/check-in, WebDAV/CalDAV/CardDAV/IMAP gateways with a password per device, MFA (TOTP + passkeys), and OpenBao-backed secrets.
- **Encryption to people, not just disks** — CMS envelopes addressed to every certificate a reader holds, hardware keys with attestation that `alcifra certificates attestation` proves on request — to which root, and whether that root still counts — sealed content the server stores but never opens, a per-tenant posture from plaintext to strict, and `alcifra inspect`, which says what a sealed file is, whose keys can open it, and whether that matches who should. Reader keys that are **post-quantum today**: composite ML-KEM-768 + P-256, issued by the certificate authority and imported per device.
- **Modules** — industry modules load per tenant behind a licence gate and a versioned ABI: their own controllers, read models, settings and manuals, acting through a consent-gated principal of their own.
- **Clients** — a Blazor WebAssembly web workbench and a native Avalonia desktop client in this repository, and phone apps (.NET MAUI) beside it, all driving the same hypermedia API through one shared client library.

## Tech stack

.NET 10 · ASP.NET Core · Blazor WebAssembly · Avalonia · .NET MAUI (phone apps) · EF Core (PostgreSQL) · OpenIddict · OpenSearch + Apache Tika · OCRmyPDF/Tesseract · Gotenberg · S3-compatible object storage · OpenBao · Serilog · Docker/Kubernetes.

## Support the project

The core — everything in this repository — is free and open source under Apache 2.0: the archive, the web and
desktop clients, the open protocols and the Password Store, complete, with no telemetry; so is the Messenger module. Beside it there are **paid
extras**: the encryption products, the industry modules, and the phone apps' Standard and Pro subscriptions. They
build on the core; nothing in the core is held back for them.

The public demo, the container images and the desktop builds all cost something to run and publish. If the project
is useful to you, or you enjoyed poking around the architecture, you can support it here:

**[☕ Buy me a coffee](https://buymeacoffee.com/hebel.it)** · **[💸 Donate via PayPal](https://www.paypal.com/donate/?business=paypal@alcifra.dev)**

(PayPal donations go to `paypal@alcifra.dev`, if you would rather send one directly from your own account.)

Entirely optional, and it buys no influence over the roadmap. Starring the repository or opening a thoughtful
issue is just as welcome.

## License

Copyright 2026 HebelConsulting GmbH.

Licensed under the [Apache License 2.0](LICENSE); the [NOTICE](NOTICE) file names the trademark position, the licensing
and evaluation contact, and the bundled third-party components with their licences. The industry modules and
commercial editions are licensed separately from this Apache-2.0 core.

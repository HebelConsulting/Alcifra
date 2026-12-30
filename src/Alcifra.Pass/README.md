# apass

A pass-like password store in a terminal: entries live in a Alcifra password store — sealed on this machine to
every reader's certificates, with names in the clear and the secrets inside an S/MIME envelope — and are opened only
with your hardware key and its PIN.

```sh
dotnet tool install --global Alcifra.Pass

apass login --url https://archive.example.com             # approve a code in your browser
apass ls                                                  # My Passwords, folders and entries
apass find bank
apass show Mail/Banking                                   # every field in the form's order: URL, user name, password, …
apass password Mail/Banking                               # the password alone, for $(…)
apass otp Mail/Banking                                    # the current code; "valid 17 s" on the next line
apass otp Mail/Banking --code-only                        # the code alone, for $(…)
apass password Mail/Banking -c                            # onto the clipboard instead, cleared after 45 s
apass otp Mail/Banking -c                                 # the code onto the clipboard, cleared when it expires
```

- `--store <name>` reads a shared store (the default is My Passwords). Where two stores share a name, give the full
  name the apps show, `Parent / Name` (e.g. `Anna Berger / My Passwords`); the plain name is refused as ambiguous — except
  `My Passwords`, which always means your own.
- `--refresh` re-reads the tree instead of using the five-minute cache.
- Completion: `apass completion bash|zsh|fish` prints the script; it completes commands, store names and paths. Add `eval "$(apass completion zsh)"` to `~/.zshrc`, or the bash line to `~/.bashrc`. Without it a TAB completes local files.

Nothing is written to the installation's servers in clear: the content is sealed to the store's readers by the shared
client, and the server stores only the envelope. The PIN is never stored — the card holds the session.

## Exit codes

The exit status is a script's contract (ADR 1130): **0 on success, and a distinct number for every failure
scenario** — so `if apass show Mail/Banking >/dev/null; then …` reads cleanly, and a script that must tell a wrong
command line from an unreachable installation can. The numbers are defined and documented in code at
`src/Alcifra.ConsoleLogging/ExitCodes.cs` and pinned by `ExitCodeTests`.

| Code | Meaning |
|---|---|
| 0 | The command did what was asked. |
| 2 | The command line was wrong: an unknown command, a missing or malformed option. |
| 3 | The installation could not be reached: a wrong URL, a stopped server, a firewall. |
| 4 | The operation failed and the reason is written above: a refusal, a refused PIN, an unopenable signature. |
| 5 | An unexpected error — a bug; the message names the exception type. |
| 128+N | Interrupted by signal N (`130` SIGINT, `143` SIGTERM) — the POSIX convention, outside the table. |

## CI/CD stores

CI/CD secrets live sealed in a CI/CD store, written by `apass cicd set`, and set on their repositories with
`apass cicd apply` (through `gh`):

```sh
apass cicd ls                                                  # the stores you can read
apass cicd ls GitHub                                           # one store's secrets, keys and targets
apass cicd show GitHub Alcifra/GpgPackages --key GPG_PRIVATE_KEY
apass cicd set GitHub Alcifra/GpgPackages --target github:owner/name --secret KEY=VALUE
apass cicd apply GitHub Alcifra/GpgPackages --all-entries --all-targets --dry-run
apass cicd audience GitHub                                     # who the store is encrypted for
apass cicd audience GitHub --add "Anna Berger" --manager "Anna Berger"
apass cicd reseal GitHub                                       # seal secrets again to the readers' current certificates
```

- `--refresh` re-reads the store's tree from the installation instead of the five-minute local cache; `cicd set` drops
  the cache for the next command, so a newly written secret appears in `ls`/`show`/`apply` on this machine at once.

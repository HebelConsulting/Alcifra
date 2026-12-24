#!/usr/bin/env bash
#
# merge-batch.sh — verify ready PRs are conflict-free as a merge batch, and group them into the
# fewest conflict-free batches when they are not.
#
# Companion to scripts/merge-ready.sh (ADR 0551): merge-ready answers "has every gate run and
# passed?"; this script answers "will these PRs merge cleanly in sequence into main on GitHub?".
# GitHub ignores `.gitattributes` `merge=union` (it resolves the merge itself without custom merge
# drivers), so a local merge that succeeds under union can still be CONFLICTING on GitHub. The
# simulation therefore performs a throwaway clone and overrides every merge driver found in
# `.gitattributes` with a plain three-way text merge, then merges the requested PR heads into
# origin/main sequentially — the batch as a whole, not pairwise. ADR 1252.
#
# Usage:
#   scripts/merge-batch.sh PR [PR...]     # e.g. scripts/merge-batch.sh 3007 3009 3012 3013
#   scripts/merge-batch.sh --help
#
# Environment:
#   MERGE_BATCH_REPO_ROOT  simulate against this repository instead of the checkout holding this
#                          script (used by the self-test with a fake repository).
#
# Exit codes (distinct, per ADR 1130):
#   0  success — the whole requested set merges cleanly as ONE batch
#   1  not conflict-free as one batch — partitioned into the fewest conflict-free batches (printed,
#      with the first conflict detail)
#   2  usage or environment problem (bad arguments, no git, missing origin, fetch failed)
#   3  conflict detail — at least one requested PR conflicts with main itself, so no conflict-free
#      batch can include it (details printed)
#
# What this script does NOT check: semantic conflicts invisible to Git (duplicate keys, index row
# order, guard rules) or whether CI has passed — run scripts/merge-ready.sh <pr> for each PR too.
# It also neither rebases nor pre-integrates branches; fixing a conflict stays the author's act.
#
set -euo pipefail

usage() {
    awk 'NR > 1 && /^#/ { sub(/^# ?/, ""); print; next } NR > 1 { exit }' "${BASH_SOURCE[0]}"
}

die() {
    printf 'merge-batch: %s\n' "$*" >&2
    exit 2
}

case "${1:-}" in
    -h|--help)
        usage
        exit 0
        ;;
esac

if [ "$#" -eq 0 ]; then
    die "no PR numbers given. Usage: scripts/merge-batch.sh PR [PR...]"
fi

command -v git >/dev/null 2>&1 || die "git is not installed."

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
repo_root="${MERGE_BATCH_REPO_ROOT:-$repo_root}"

prs=()
for arg in "$@"; do
    pr="${arg#\#}"
    case "$pr" in
        ''|*[!0-9]*) die "not a PR number: $arg" ;;
    esac
    prs+=("$pr")
done

# Sort numerically and deduplicate: the batch order and the tie-break are the ascending PR numbers,
# so the same set always produces the same simulation (and the same grouping). Bash 3.2 (macOS) has
# no mapfile, hence the read loop.
sorted=()
while IFS= read -r pr; do
    [ -n "$pr" ] && sorted+=("$pr")
done < <(printf '%s\n' "${prs[@]}" | sort -n -u)
prs=("${sorted[@]}")
n="${#prs[@]}"

if [ "$n" -gt 30 ]; then
    die "the exact grouping search supports at most 30 PRs (got $n); merge them in smaller batches."
fi

origin_url="$(git -C "$repo_root" remote get-url origin 2>/dev/null || true)"
[ -n "$origin_url" ] || die "no 'origin' remote in $repo_root."

work="$(mktemp -d "${TMPDIR:-/tmp}/merge-batch.XXXXXX")" || die "could not create a temporary directory."
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/cache" "$work/nohooks"

simdir="$work/repo"
# A shared, no-checkout clone is instant and leaves the working checkout untouched. The origin is
# then pointed at the real remote so the PR heads are fetched fresh (never taken from a stale local
# branch or tag).
if ! git clone -q --shared --no-checkout "$repo_root" "$simdir" >"$work/clone.out" 2>&1; then
    die "could not clone $repo_root: $(cat "$work/clone.out")"
fi
git -C "$simdir" remote set-url origin "$origin_url"

base_ref="refs/remotes/merge-batch/main"
refspecs=("+refs/heads/main:$base_ref")
for pr in "${prs[@]}"; do
    refspecs+=("+refs/pull/$pr/head:refs/remotes/merge-batch/pr-$pr")
done

if ! GIT_TERMINAL_PROMPT=0 git -C "$simdir" fetch -q --no-tags origin "${refspecs[@]}" >"$work/fetch.out" 2>&1; then
    die "could not fetch main and the PR head refs from $origin_url: $(cat "$work/fetch.out")"
fi

git -C "$simdir" rev-parse -q --verify "$base_ref^{commit}" >/dev/null 2>&1 \
    || die "fetched $base_ref is not a commit."

pr_commits=()
for pr in "${prs[@]}"; do
    commit="$(git -C "$simdir" rev-parse -q --verify "refs/remotes/merge-batch/pr-$pr^{commit}" 2>/dev/null || true)"
    [ -n "$commit" ] || die "could not resolve PR #$pr (refs/pull/$pr/head)."
    pr_commits+=("$commit")
done

# GitHub ignores custom merge drivers, so the simulation must too: replace every driver named in
# `.gitattributes` (main's and each PR's) with a plain three-way text merge. `merge=union` is the
# live case in this repository (docs/adr/README.md, ADR 0615).
merge_cfg=(
    -c "user.name=merge-batch"
    -c "user.email=merge-batch@localhost"
    -c "commit.gpgsign=false"
    -c "core.hooksPath=$work/nohooks"
    -c "core.editor=true"
)
attrs_refs=("$base_ref" "${pr_commits[@]}")
for ref in "${attrs_refs[@]}"; do
    attrs="$(git -C "$simdir" show "$ref:.gitattributes" 2>/dev/null || true)"
    [ -n "$attrs" ] || continue
    while IFS= read -r driver; do
        [ -n "$driver" ] || continue
        case "$driver" in
            text|binary) continue ;;
        esac
        merge_cfg+=(-c "merge.$driver.driver=git merge-file -L current -L base -L incoming %A %O %B")
    done < <(printf '%s\n' "$attrs" | awk '{ while (match($0, /merge=[A-Za-z0-9_.-]+/)) { print substr($0, RSTART + 6, RLENGTH - 6); $0 = substr($0, RSTART + RLENGTH) } }' | sort -u)
done

SIM_CLEAN=0
SIM_DETAIL=""

# Simulate merging the PRs selected by bitmask into main, in ascending PR order, from a clean
# origin/main each time. Results are cached by mask; a subset's conflict-freeness is not assumed to
# be hereditary because a sequence is simulated from main, never extended from another subset's
# intermediate tree.
simulate() {
    local mask="$1"
    local cache_clean="$work/cache/$mask.clean"
    local cache_detail="$work/cache/$mask.detail"
    if [ -f "$cache_clean" ]; then
        SIM_CLEAN="$(cat "$cache_clean")"
        SIM_DETAIL="$(cat "$cache_detail")"
        return 0
    fi

    git -C "$simdir" merge --abort >/dev/null 2>&1 || true
    git -C "$simdir" checkout -q -f -B sim-batch "$base_ref" >/dev/null 2>&1
    git -C "$simdir" reset -q --hard "$base_ref"
    git -C "$simdir" clean -q -fd

    local i pr commit out merged_chain detail clean
    clean=1
    detail=""
    merged_chain="main"
    for ((i = 0; i < n; i++)); do
        (( mask & (1 << i) )) || continue
        pr="${prs[$i]}"
        commit="${pr_commits[$i]}"
        out="$work/merge-$mask-$pr.out"
        if ! git -C "$simdir" "${merge_cfg[@]}" merge --no-ff --no-edit --quiet "$commit" >"$out" 2>&1; then
            clean=0
            local files msg
            files="$(git -C "$simdir" diff --name-only --diff-filter=U | tr '\n' ' ' | sed 's/ *$//')"
            msg="$(awk '/CONFLICT|error:|fatal:/' "$out" | head -2 | tr '\n' ';' | sed 's/;$//' || true)"
            detail="PR #$pr conflicts when merged after $merged_chain"
            if [ -n "$files" ]; then
                detail="$detail in $files"
            fi
            if [ -n "$msg" ]; then
                detail="$detail ($msg)"
            fi
            break
        fi
        merged_chain="$merged_chain + #$pr"
    done

    printf '%s\n' "$clean" >"$cache_clean"
    printf '%s\n' "$detail" >"$cache_detail"
    SIM_CLEAN="$clean"
    SIM_DETAIL="$detail"
}

print_mask() {
    local mask="$1" i pr out
    out=""
    for ((i = 0; i < n; i++)); do
        (( mask & (1 << i) )) || continue
        pr="${prs[$i]}"
        out="${out:+$out }#$pr"
    done
    printf '%s\n' "$out"
}

full_mask=$(( (1 << n) - 1 ))
simulate "$full_mask"
if [ "$SIM_CLEAN" -eq 1 ]; then
    printf '✓ one conflict-free batch: %s\n' "$(print_mask "$full_mask")"
    exit 0
fi

full_detail="$SIM_DETAIL"

# A PR that conflicts with main on its own cannot go into any batch (the ready set should have
# excluded it first); report that as a conflict detail rather than trying to partition around it.
single_details=()
for ((i = 0; i < n; i++)); do
    simulate "$(( 1 << i ))"
    if [ "$SIM_CLEAN" -eq 0 ]; then
        single_details+=("$SIM_DETAIL")
    fi
done
if [ "${#single_details[@]}" -gt 0 ]; then
    printf '✗ conflict detail — a requested PR does not merge cleanly with main:\n'
    for d in "${single_details[@]}"; do
        printf '  %s\n' "$d"
    done
    exit 3
fi

# Exact minimum-batch partition: iterative deepening on the number of batches, searching ascending
# PR numbers and trying existing batches (in creation order) before opening a new one. That order
# is deterministic and gives the stable tie-break (PR number/order). Cached simulations keep the
# handful-sized search cheap.
solution_used=0
solution_masks=()
masks=()
target_k=0

search() {
    local i="$1" used="$2"
    if [ "$i" -eq "$n" ]; then
        solution_used="$used"
        solution_masks=("${masks[@]}")
        return 0
    fi
    local b maxb old newmask next_used
    maxb=$(( used < target_k ? used : target_k - 1 ))
    for ((b = 0; b <= maxb; b++)); do
        old="${masks[b]:-0}"
        newmask=$(( old | (1 << i) ))
        simulate "$newmask"
        if [ "$SIM_CLEAN" -eq 1 ]; then
            masks[b]=$newmask
            next_used=$used
            if [ "$b" -eq "$used" ]; then
                next_used=$((used + 1))
            fi
            if search $((i + 1)) "$next_used"; then
                return 0
            fi
            masks[b]=$old
        fi
    done
    return 1
}

found=0
for ((target_k = 2; target_k <= n; target_k++)); do
    masks=()
    if search 0 0; then
        found=1
        break
    fi
done

if [ "$found" -eq 0 ]; then
    printf '✗ conflict detail — could not find a conflict-free grouping for the requested PRs:\n'
    printf '  %s\n' "$full_detail"
    exit 3
fi

printf '✗ not conflict-free as one batch\n'
printf '  %s\n\n' "$full_detail"
printf 'fewest conflict-free batches: %s\n' "$solution_used"
for ((b = 0; b < solution_used; b++)); do
    printf '  batch %s: %s\n' "$((b + 1))" "$(print_mask "${solution_masks[$b]}")"
done
exit 1

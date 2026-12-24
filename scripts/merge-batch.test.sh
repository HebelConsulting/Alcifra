#!/usr/bin/env bash
#
# merge-batch.test.sh — self-test for scripts/merge-batch.sh with fake local repositories.
#
# Builds throwaway bare remotes with refs/pull/N/head and covers: a clean batch (exit 0), a pairwise
# conflict that partitions into two batches (exit 1), a three-PR batch where every PR alone merges
# cleanly but the batch conflicts and the grouping is deterministic (exit 1), a union-driver false
# positive that must be reported as a conflict (exit 1), a PR that conflicts with main itself (exit
# 3), and usage errors (exit 2). No network, no GitHub, no Docker.
set -uo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
script="$repo_root/scripts/merge-batch.sh"

work="$(mktemp -d "${TMPDIR:-/tmp}/merge-batch-test.XXXXXX")" || exit 2
trap 'rm -rf "$work"' EXIT

fail() {
    printf 'merge-batch.test: FAIL: %s\n' "$*" >&2
    exit 1
}

assert_eq() {
    [ "$1" = "$2" ] || fail "$3 (expected '$2', got '$1')"
}

assert_rc() {
    [ "$rc" -eq "$1" ] || fail "$2: expected exit $1, got $rc; output:
$out"
}

assert_contains() {
    case "$out" in
        *"$1"*) ;;
        *) fail "$2: output does not contain '$1'; output:
$out" ;;
    esac
}

make_fixture() {
    name="$1"
    dir="$work/$name"
    mkdir -p "$dir"
    git init -q --bare "$dir/remote.git"
    git init -q -b main "$dir/repo"
    repo="$dir/repo"
    git -C "$repo" config user.name test
    git -C "$repo" config user.email test@example.invalid
    git -C "$repo" remote add origin "$dir/remote.git"
}

base_commit() {
    git -C "$repo" add -A
    git -C "$repo" commit -qm base
    git -C "$repo" push -q origin main
}

# open_pr <pr> <branch> <file> <content-with-\n-escapes> — branches from main, commits the file and
# publishes the pull/<pr>/head ref in the bare remote, then returns to main.
open_pr() {
    pr="$1"
    branch="$2"
    file="$3"
    content="$4"
    git -C "$repo" checkout -q -b "$branch" main
    printf '%b' "$content" > "$repo/$file"
    git -C "$repo" add "$file"
    git -C "$repo" commit -qm "pr $pr"
    git -C "$repo" push -q origin "refs/heads/$branch:refs/pull/$pr/head"
    git -C "$repo" checkout -q main
}

run_batch() {
    if out="$(MERGE_BATCH_REPO_ROOT="$repo" bash "$script" "$@" 2>&1)"; then
        rc=0
    else
        rc=$?
    fi
}

# 1. Clean batch: two independent PRs merge cleanly into main in sequence -> one batch, exit 0.
make_fixture clean
printf 'one\n' > "$repo/a.txt"
printf 'one\n' > "$repo/b.txt"
base_commit
open_pr 1 pr1 a.txt 'two\n'
open_pr 2 pr2 b.txt 'two\n'
run_batch 1 2
assert_rc 0 "clean batch"
assert_contains "one conflict-free batch: #1 #2" "clean batch"

# 2. Pairwise conflict: both PRs change the same line differently -> two batches, exit 1.
make_fixture pairwise
printf 'a\nb\nc\n' > "$repo/f.txt"
base_commit
open_pr 1 pr1 f.txt 'A\nb\nc\n'
open_pr 2 pr2 f.txt 'AA\nb\nc\n'
run_batch 1 2
assert_rc 1 "pairwise conflict"
assert_contains "not conflict-free as one batch" "pairwise conflict"
assert_contains "f.txt" "pairwise conflict detail names the file"
assert_contains "fewest conflict-free batches: 2" "pairwise conflict partition"
assert_contains "batch 1: #1" "pairwise conflict first batch"
assert_contains "batch 2: #2" "pairwise conflict second batch"

# 3. Three-PR batch: every PR alone merges cleanly, but the batch conflicts; minimum grouping is two
#    batches, and the result is deterministic regardless of argument order. PRs 1 and 2 both append
#    to the same file (a conflict only when merged as a sequence); PR 3 is independent, so it joins
#    the first batch.
make_fixture three
printf 'a\nb\n' > "$repo/f.txt"
printf 'x\n' > "$repo/g.txt"
base_commit
open_pr 1 pr1 f.txt 'a\nb\nx\n'
open_pr 2 pr2 f.txt 'a\nb\ny\n'
open_pr 3 pr3 g.txt 'y\n'
run_batch 1 2 3
assert_rc 1 "three-PR batch"
assert_contains "fewest conflict-free batches: 2" "three-PR partition"
assert_contains "batch 1: #1 #3" "three-PR first batch"
assert_contains "batch 2: #2" "three-PR second batch"
out_first="$out"
run_batch 3 2 1
assert_rc 1 "three-PR batch (reversed arguments)"
[ "$out" = "$out_first" ] || fail "grouping is not deterministic across argument order:
$out_first
---
$out"

# 4. Union-driver false positive: .gitattributes says merge=union, so a plain git merge would accept
#    both appends; GitHub ignores the driver and conflicts. The simulation must conflict too.
make_fixture union
printf 'a\nb\n' > "$repo/notes.md"
printf 'notes.md merge=union\n' > "$repo/.gitattributes"
base_commit
open_pr 1 pr1 notes.md 'a\nb\nx\n'
open_pr 2 pr2 notes.md 'a\nb\ny\n'
run_batch 1 2
assert_rc 1 "union driver ignored"
assert_contains "notes.md" "union conflict detail names notes.md"
assert_contains "fewest conflict-free batches: 2" "union conflict partition"

# 5. A PR that conflicts with main itself cannot go into any batch -> exit 3 with conflict detail.
make_fixture withmain
printf 'a\nb\n' > "$repo/f.txt"
base_commit
open_pr 1 pr1 f.txt 'X\nb\n'
printf 'Y\nb\n' > "$repo/f.txt"
git -C "$repo" commit -qam "advance main"
git -C "$repo" push -q origin main
run_batch 1
assert_rc 3 "conflict with main"
assert_contains "conflict detail" "conflict with main detail"
assert_contains "f.txt" "conflict with main names the file"

# 6. Usage problems -> exit 2; --help -> exit 0.
make_fixture usage
printf 'a\n' > "$repo/a.txt"
base_commit
run_batch
assert_rc 2 "no arguments"
run_batch not-a-number
assert_rc 2 "non-numeric argument"
run_batch --help
assert_rc 0 "--help"

printf 'merge-batch.test: PASS\n'

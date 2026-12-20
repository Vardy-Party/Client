#!/usr/bin/env bash
# Merge origin/<base> INTO origin/<branch> in the current clone (merge commit, never
# a rebase, never a force). Leaves the result checked out (detached) for the caller to
# push. Used by update-open-prs-from-main.sh and its tests.
#
# Usage: scripts/merge-base-into-branch.sh <branch> [base=main]
#
# Exit codes (stdout carries the detail for 11 and 12)
#   0   merged; HEAD is the new tip (push it)
#   10  already up to date (origin/<base> is an ancestor of the branch)
#   11  real conflict; merge aborted, one conflicting path per line on stdout
#   12  merge failed WITHOUT conflicting paths (untracked file in the way, unrelated
#       histories, hook failure...); git's own message on stdout and stderr
#   2   bad usage / missing refs
#
# Environment
#   MERGE_BASE_RESET=1  first discard anything left in the work tree
#                       (merge --abort, reset --hard, clean -fd). Set by the workflow,
#                       whose clone is disposable. Never set it in a clone you work in.
#
# Version.props rule (docs/VERSION_MANAGEMENT.md): branches no longer bump
# ApplicationVersion. A branch from before that change may still carry the old bump
# and so conflicts with main on that one line. We take main's Version.props ONLY when
# Version.props is the single conflicting path AND the branch's own change to it
# (against the merge-base) is nothing but the <ApplicationVersion> line. A deliberate
# edit to anything else in the file (e.g. ApplicationDisplayVersion) stays a conflict.
set -euo pipefail

branch="${1:-}"
base="${2:-main}"
if [[ -z "${branch}" ]]; then
  echo "usage: $0 <branch> [base]" >&2
  exit 2
fi

git rev-parse --verify --quiet "refs/remotes/origin/${base}" >/dev/null || { echo "missing origin/${base}" >&2; exit 2; }
git rev-parse --verify --quiet "refs/remotes/origin/${branch}" >/dev/null || { echo "missing origin/${branch}" >&2; exit 2; }

if [[ "${MERGE_BASE_RESET:-}" == "1" ]]; then
  git merge --abort 2>/dev/null || true
  git reset --hard -q
  git clean -fdq
fi

git checkout --quiet --detach "origin/${branch}"

if git merge-base --is-ancestor "origin/${base}" HEAD; then
  exit 10
fi

# A skip-CI token in a commit message would stop push CI once squashed into main
# (docs/CI_SKIP_TOKENS.md). Ref names cannot contain '[', but keep the message fixed.
message="Merge ${base} into ${branch}"

mask_app_version() {
  sed 's#<ApplicationVersion>[0-9]*</ApplicationVersion>#<ApplicationVersion>N</ApplicationVersion>#'
}

if merge_out="$(git merge --no-ff --no-edit -m "${message}" "origin/${base}" 2>&1)"; then
  exit 0
fi

mapfile -t conflicts < <(git diff --name-only --diff-filter=U)

if [[ ${#conflicts[@]} -eq 1 && "${conflicts[0]}" == "Version.props" ]]; then
  mb="$(git merge-base "origin/${base}" HEAD)"
  if [[ "$(git show "${mb}:Version.props" | mask_app_version)" == "$(git show "HEAD:Version.props" | mask_app_version)" ]]; then
    git checkout --quiet "origin/${base}" -- Version.props
    git add Version.props
    git commit --quiet --no-edit
    exit 0
  fi
fi

# Leave the tree at the branch tip. If abort cannot (no merge in progress), reset.
git merge --abort 2>/dev/null || git reset --hard -q

if [[ ${#conflicts[@]} -eq 0 ]]; then
  printf '%s\n' "${merge_out}" | head -n 5
  printf '%s\n' "${merge_out}" | head -n 5 >&2
  exit 12
fi
printf '%s\n' "${conflicts[@]}"
exit 11

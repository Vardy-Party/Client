#!/usr/bin/env bash
# Merge origin/<base> INTO origin/<branch> in the current clone (merge commit,
# never a rebase, never a force). Leaves the result checked out (detached) for
# the caller to push. Used by update-open-prs-from-main.sh and its tests.
#
# Usage: scripts/merge-base-into-branch.sh <branch> [base=main]
#
# Exit codes
#   0   merged; HEAD is the new tip (push it)
#   10  already up to date (origin/<base> is an ancestor of the branch)
#   11  real conflict (anything besides Version.props); merge aborted, HEAD is
#       back on the branch tip, conflicting paths printed on stdout
#   2   bad usage / missing refs
#
# Version.props rule (docs/VERSION_MANAGEMENT.md): the branch never owns a
# ApplicationVersion bump any more. A branch that still carries an old bump from
# the previous per-PR bot conflicts with main on that one line. When Version.props
# is the ONLY conflicting path we take main's file, so the old bump is dropped
# instead of blocking the update.
set -euo pipefail

branch="${1:-}"
base="${2:-main}"
if [[ -z "${branch}" ]]; then
  echo "usage: $0 <branch> [base]" >&2
  exit 2
fi

git rev-parse --verify --quiet "refs/remotes/origin/${base}" >/dev/null || { echo "missing origin/${base}" >&2; exit 2; }
git rev-parse --verify --quiet "refs/remotes/origin/${branch}" >/dev/null || { echo "missing origin/${branch}" >&2; exit 2; }

git checkout --quiet --detach "origin/${branch}"

if git merge-base --is-ancestor "origin/${base}" HEAD; then
  exit 10
fi

# A skip-CI token in a commit message would stop push CI once squashed into main
# (docs/CI_SKIP_TOKENS.md). Ref names cannot contain '[', but keep the message fixed.
message="Merge ${base} into ${branch}"

if git merge --no-ff --no-edit -m "${message}" "origin/${base}" >/dev/null 2>&1; then
  exit 0
fi

mapfile -t conflicts < <(git diff --name-only --diff-filter=U)
if [[ ${#conflicts[@]} -eq 1 && "${conflicts[0]}" == "Version.props" ]]; then
  git checkout --quiet "origin/${base}" -- Version.props
  git add Version.props
  git commit --quiet --no-edit
  exit 0
fi

git merge --abort || true
printf '%s\n' "${conflicts[@]}"
exit 11

#!/usr/bin/env bash
# Tests for scripts/merge-base-into-branch.sh against throwaway git repositories.
# Run: bash scripts/tests/merge-base-into-branch.test.sh
#
# Tiers (the repo rule "unit + business-rule + e2e"):
#   unit          each exit code of the script (merged, up to date, conflict)
#   business rule Version.props rule, history is never rewritten, no skip-CI token
#   e2e           the workflow itself, on a throwaway base branch with real PRs
#                 (see docs/VERSION_MANAGEMENT.md "Open PRs follow main")
set -uo pipefail

SCRIPT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/merge-base-into-branch.sh"
ROOT="$(mktemp -d)"
trap 'rm -rf "${ROOT}"' EXIT
failures=0
export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=core.autocrlf GIT_CONFIG_VALUE_0=false

fail() { echo "FAIL: $*"; failures=$((failures+1)); }
pass() { echo "ok:   $*"; }

props() { printf '<Project><PropertyGroup><ApplicationVersion>%s</ApplicationVersion></PropertyGroup></Project>\n' "$1"; }

# Builds ROOT/<name>/{origin.git,work}; main has Version.props=100 and a.txt.
new_repo() {
  local dir="${ROOT}/$1"
  mkdir -p "${dir}"
  git init --quiet --bare --initial-branch=main "${dir}/origin.git"
  git clone --quiet "${dir}/origin.git" "${dir}/work" 2>/dev/null
  (
    cd "${dir}/work"
    git config user.name t; git config user.email t@example.com
    props 100 > Version.props; echo one > a.txt; echo one > b.txt
    git add -A; git commit --quiet -m "init"; git push --quiet origin HEAD:main
  )
  echo "${dir}/work"
}

commit_on() { # <branch> <file> <content> [from]
  git checkout --quiet -B "$1" "${4:-origin/main}"
  if [[ "$2" == "Version.props" ]]; then props "$3" > Version.props; else echo "$3" > "$2"; fi
  git add -A; git commit --quiet -m "change $2 on $1"
  git push --quiet origin "HEAD:refs/heads/$1"
}

advance_main() { # <file> <content>
  git checkout --quiet -B main origin/main
  if [[ "$1" == "Version.props" ]]; then props "$2" > Version.props; else echo "$2" > "$1"; fi
  git add -A; git commit --quiet -m "main: $1"
  git push --quiet origin HEAD:main
}

run_script() { out="$(bash "${SCRIPT}" "$@" 2>&1)"; code=$?; }

# --- unit: merged -----------------------------------------------------------
w="$(new_repo behind)"; cd "${w}" || exit 1
# Arrange: branch touches a.txt, main later touches b.txt
commit_on feature a.txt two; advance_main b.txt two; git fetch --quiet origin
old_tip="$(git rev-parse origin/feature)"
# Act
run_script feature main
# Assert
[[ ${code} -eq 0 ]] && pass "behind branch is merged (exit 0)" || fail "behind branch: exit ${code}: ${out}"
[[ "$(git rev-list --parents -n1 HEAD | wc -w)" -eq 3 ]] && pass "result is a merge commit (two parents)" || fail "not a merge commit"
git merge-base --is-ancestor "${old_tip}" HEAD && pass "old tip is an ancestor (history not rewritten, plain push suffices)" || fail "old tip lost"
git merge-base --is-ancestor origin/main HEAD && pass "main is an ancestor of the new tip" || fail "main missing"
git log -1 --format=%B | grep -qiE '\[(skip ci|ci skip|no ci|skip actions|actions skip)\]|skip-checks' && fail "skip-CI token in message" || pass "no skip-CI token in the merge message"

# --- unit: up to date -------------------------------------------------------
w="$(new_repo uptodate)"; cd "${w}" || exit 1
commit_on feature a.txt two; git fetch --quiet origin
run_script feature main
[[ ${code} -eq 10 ]] && pass "up-to-date branch is left alone (exit 10)" || fail "up to date: exit ${code}"

# --- unit: real conflict ----------------------------------------------------
w="$(new_repo conflict)"; cd "${w}" || exit 1
commit_on feature a.txt mine; advance_main a.txt theirs; git fetch --quiet origin
tip="$(git rev-parse origin/feature)"
run_script feature main
[[ ${code} -eq 11 ]] && pass "content conflict reports exit 11" || fail "conflict: exit ${code}: ${out}"
[[ "${out}" == "a.txt" ]] && pass "conflicting path is listed" || fail "conflict list: ${out}"
[[ "$(git rev-parse HEAD)" == "${tip}" && -z "$(git status --porcelain)" ]] && pass "conflict leaves the branch tip and a clean tree" || fail "dirty after conflict"

# --- business rule: Version.props only conflict -> main's file -------------
w="$(new_repo versionprops)"; cd "${w}" || exit 1
# Arrange: the old per-PR bot bump (101) on the branch next to a real change, main moved to 105
commit_on feature a.txt two; commit_on feature Version.props 101 origin/feature; advance_main Version.props 105; git fetch --quiet origin
run_script feature main
[[ ${code} -eq 0 ]] && pass "Version.props-only conflict is resolved (exit 0)" || fail "version props: exit ${code}: ${out}"
grep -q '<ApplicationVersion>105<' Version.props && pass "Version.props ends as main's value" || fail "Version.props not main's"
[[ "$(cat a.txt)" == "two" ]] && pass "the branch's real change is kept" || fail "branch change lost"

# --- business rule: Version.props plus another conflict is NOT auto-resolved
w="$(new_repo mixed)"; cd "${w}" || exit 1
commit_on feature a.txt mine
props 101 > Version.props; git add -A; git commit --quiet -m "bump"; git push --quiet origin HEAD:refs/heads/feature
git checkout --quiet -B main origin/main; echo theirs > a.txt; props 105 > Version.props; git add -A; git commit --quiet -m "main both"; git push --quiet origin HEAD:main
git fetch --quiet origin
run_script feature main
[[ ${code} -eq 11 ]] && pass "Version.props plus a real conflict stays a conflict" || fail "mixed: exit ${code}: ${out}"

# --- business rule: a branch with no Version.props change merges clean ------
w="$(new_repo cleanprops)"; cd "${w}" || exit 1
commit_on feature a.txt two; advance_main Version.props 105; git fetch --quiet origin
run_script feature main
[[ ${code} -eq 0 ]] && grep -q '<ApplicationVersion>105<' Version.props && pass "branch without a Version.props edit takes main's bump cleanly" || fail "clean props: exit ${code}: ${out}"

# --- business rule: the Version.props resolve keeps merge shape and message -
w="$(new_repo vpmerge)"; cd "${w}" || exit 1
commit_on feature a.txt two; commit_on feature Version.props 101 origin/feature; advance_main Version.props 105; git fetch --quiet origin
run_script feature main
[[ "$(git rev-list --parents -n1 HEAD | wc -w)" -eq 3 ]] && pass "Version.props resolve still yields a two-parent merge commit" || fail "resolve: not a merge commit"
[[ "$(git log -1 --format=%s)" == "Merge main into feature" ]] && pass "merge message is 'Merge main into <branch>'" || fail "message: $(git log -1 --format=%s)"

# --- business rule: a deliberate display-version edit is NOT dropped --------
w="$(new_repo displayver)"; cd "${w}" || exit 1
# Arrange: branch changes ApplicationDisplayVersion (and the counter); main moves the counter
git checkout --quiet -B feature origin/main
printf '<Project><PropertyGroup><ApplicationVersion>101</ApplicationVersion><ApplicationDisplayVersion>9.9.9</ApplicationDisplayVersion></PropertyGroup></Project>\n' > Version.props
git add -A; git commit --quiet -m "branch: display version"; git push --quiet origin HEAD:refs/heads/feature
advance_main Version.props 105; git fetch --quiet origin
run_script feature main
[[ ${code} -eq 11 && "${out}" == "Version.props" ]] && pass "display-version edit stays a conflict and is listed" || fail "display: exit ${code}: ${out}"

# --- unit: missing refs -----------------------------------------------------
w="$(new_repo missing)"; cd "${w}" || exit 1
run_script nosuchbranch main
[[ ${code} -eq 2 ]] && pass "missing branch ref is exit 2" || fail "missing: exit ${code}: ${out}"
run_script
[[ ${code} -eq 2 ]] && pass "no arguments is exit 2" || fail "usage: exit ${code}"

# --- unit: merge failure without conflicting paths --------------------------
w="$(new_repo untracked)"; cd "${w}" || exit 1
commit_on feature a.txt two; advance_main newfile.txt fromMain; git fetch --quiet origin
git checkout --quiet --detach origin/feature; echo local > newfile.txt   # untracked, in main's way
run_script feature main
[[ ${code} -eq 12 ]] && pass "untracked file in the way is exit 12, not a conflict" || fail "untracked: exit ${code}: ${out}"
[[ "${out}" == *newfile.txt* ]] && pass "exit 12 prints git's own message" || fail "message missing: ${out}"

w="$(new_repo unrelated)"; cd "${w}" || exit 1
git checkout --quiet --orphan other; git rm -rfq . ; echo x > z.txt; git add -A; git commit --quiet -m "orphan"; git push --quiet origin HEAD:refs/heads/feature
git fetch --quiet origin
run_script feature main
[[ ${code} -eq 12 ]] && pass "unrelated histories is exit 12" || fail "unrelated: exit ${code}: ${out}"
[[ -z "$(git status --porcelain)" ]] && pass "tree is clean after a failed merge" || fail "dirty after exit 12"

# --- unit: MERGE_BASE_RESET cleans a dirty disposable clone ------------------
w="$(new_repo reset)"; cd "${w}" || exit 1
commit_on feature a.txt two; advance_main b.txt two; git fetch --quiet origin
git checkout --quiet --detach origin/feature; echo junk > stray.txt; echo dirty >> a.txt
out="$(MERGE_BASE_RESET=1 bash "${SCRIPT}" feature main 2>&1)"; code=$?
[[ ${code} -eq 0 && ! -e stray.txt ]] && pass "MERGE_BASE_RESET=1 discards leftovers and merges" || fail "reset: exit ${code}: ${out}"

echo
if [[ ${failures} -eq 0 ]]; then echo "all passed"; exit 0; fi
echo "${failures} failed"; exit 1

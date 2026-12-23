#!/usr/bin/env bash
# Tests for scripts/ci-needs-build.sh and the two ci.yml steps that depend on it
# (Client#304). No network, no GitHub. Run: bash scripts/tests/ci-needs-build.test.sh
#
# Tiers: unit = one path at a time; business rule = mixed changes and the documents
# the tests read; e2e = ci.yml's own "Does this change need a build?" and "Check CI
# status" blocks, run as written against a real merge commit and job results.
set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SCRIPT="${REPO_ROOT}/scripts/ci-needs-build.sh"
CIYML="${REPO_ROOT}/.github/workflows/ci.yml"
ROOT="$(mktemp -d)"
trap 'rm -rf "${ROOT}"' EXIT
failures=0
fail() { echo "FAIL: $*"; failures=$((failures+1)); }
pass() { echo "ok:   $*"; }

classify() { printf '%s\n' "$@" | bash "${SCRIPT}"; }
expect() { # <true|false> <what> <path>...
  local want="build=$1" what="$2"; shift 2
  [[ "$(classify "$@")" == "${want}" ]] && pass "${what}" || fail "${what}: wanted ${want} for $*"
}

# --- unit ---------------------------------------------------------------------
for f in README.md AGENTS.md .github/CI-CD-SETUP.md docs/ARCHITECTURE.md docs/reviews/a.md docs/picture.png; do
  expect false "documentation: ${f}" "${f}"
done
for f in src/A.cs VardyParty.slnx Version.props global.json NuGet.config Tools/x.go scripts/x.ps1 \
         .github/workflows/ci.yml .gitignore LICENSE some.unknowntype "docs.cs" \
         docs/protocol/vpn-localservice-protocol.md docs/protocol/conformance/scenarios.json \
         docs/PROBE_SCHEDULING_RULES.md docs/WINDOWS_INSTALL.md tests/Some.Tests/fixture.md; do
  expect true "builds: ${f}" "${f}"
done

# --- business rule ------------------------------------------------------------
expect false "every file is documentation: no build" README.md docs/a.md .cursor/b.md
expect true  "one other file among documentation: build" README.md docs/a.md src/A.cs
expect true  "no files listed: unknown, so build" ""

# A large change must not be read as documentation (SIGPIPE under pipefail).
big="$( { echo src/A.cs; for i in $(seq 1 5000); do echo "docs/page-${i}.md"; done; } )"
( set -o pipefail; source "${SCRIPT}"; printf '%s\n' "${big}" | ci_needs_build ) && pass "5001 files, one of them code: build" || fail "large change: status $?"

# A document under docs/ that the tests name must build, or a docs-only change could break them.
missed=""
for doc in $(git -C "${REPO_ROOT}" ls-files docs); do
  # Code lines only: doc comments cite rule documents without reading them.
  if git -C "${REPO_ROOT}" grep -hF "$(basename "${doc}")" -- 'tests/*.cs' 'tests/*.csproj' | grep -qvE '^[[:space:]]*//'; then
    [[ "$(basename "${doc}")" == README.md ]] && continue   # a made-up release asset name, not this file
    [[ "$(classify "${doc}")" == "build=true" ]] || missed+=" ${doc}"
  fi
done
[[ -z "${missed}" ]] && pass "every docs file the tests name builds" || fail "read by tests but treated as documentation:${missed}"

# --- e2e: ci.yml's own blocks -------------------------------------------------
# The `run: |` block of the step named $1, expressions left as written.
step_block() {
  awk -v name="$1" '
    index($0, "- name: " name) { found=1; next }
    found && !inrun && /run: \|/ { inrun=1; next }
    inrun { if ($0 != "" && $0 !~ /^          /) exit; sub(/^          /, ""); print }
  ' "${CIYML}" | tr -d '\r'
}

git init --quiet --initial-branch=main "${ROOT}/repo"
cd "${ROOT}/repo" || exit 1
git config user.name t; git config user.email t@example.com; git config core.autocrlf false
mkdir -p scripts; cp "${SCRIPT}" scripts/
mkdir -p src docs; echo one > src/A.cs; echo one > docs/a.md
git add -A; git commit --quiet -m base
git update-ref refs/remotes/origin/main main

flags() { # <branch> <event> <file>... : a merge commit of the branch into main, then the step
  local branch="$1" event="$2" f; shift 2
  git checkout --quiet -B "${branch}" main
  for f in "$@"; do mkdir -p "$(dirname "${f}")"; echo "${branch}" > "${f}"; done
  git add -A; git commit --quiet -m "${branch}"
  git checkout --quiet -B "merge-${branch}" main; git merge --quiet --no-ff --no-edit "${branch}" >/dev/null
  step_block "Does this change need a build?" | sed "s/\${{ github.event_name }}/${event}/g; s/\${{ github.event.repository.default_branch }}/main/g" > "${ROOT}/flags.sh"
  : > "${ROOT}/output"
  GITHUB_OUTPUT="${ROOT}/output" bash -eo pipefail "${ROOT}/flags.sh" >/dev/null 2>&1
  cat "${ROOT}/output"
}

[[ "$(flags d pull_request docs/b.md)" == "build=false" ]] && pass "docs-only pull request: build=false" || fail "docs-only PR"
[[ "$(flags m pull_request docs/b.md src/B.cs)" == "build=true" ]] && pass "mixed pull request: build=true" || fail "mixed PR"
[[ "$(flags p workflow_dispatch docs/b.md)" == "build=true" ]] && pass "workflow_dispatch always builds" || fail "dispatch"
[[ "$(flags q push docs/b.md)" == "build=true" ]] && pass "push always builds" || fail "push"
# A source file renamed into docs/ still shows its old path.
git checkout --quiet -B r main; git mv src/A.cs docs/Moved.md; git commit --quiet -m rename
git checkout --quiet -B merge-r main; git merge --quiet --no-ff --no-edit r >/dev/null
step_block "Does this change need a build?" | sed 's/${{ github.event_name }}/pull_request/g; s/${{ github.event.repository.default_branch }}/main/g' > "${ROOT}/flags.sh"
: > "${ROOT}/output"; GITHUB_OUTPUT="${ROOT}/output" bash -eo pipefail "${ROOT}/flags.sh" >/dev/null 2>&1
[[ "$(cat "${ROOT}/output")" == "build=true" ]] && pass "source file renamed to a document: build=true" || fail "rename"

# A docs PR stacked on an unmerged code branch: merged into that branch, built all the same.
git checkout --quiet -B base-code main; echo x > src/C.cs; git add -A; git commit --quiet -m code
git checkout --quiet -B stacked; echo x > docs/c.md; git add -A; git commit --quiet -m docs
git checkout --quiet -B merge-stacked base-code; git merge --quiet --no-ff --no-edit stacked >/dev/null
step_block "Does this change need a build?" | sed 's/${{ github.event_name }}/pull_request/g; s/${{ github.event.repository.default_branch }}/main/g' > "${ROOT}/flags.sh"
: > "${ROOT}/output"; GITHUB_OUTPUT="${ROOT}/output" bash -eo pipefail "${ROOT}/flags.sh" >/dev/null 2>&1
[[ "$(cat "${ROOT}/output")" == "build=true" ]] && pass "docs PR stacked on a code branch: build=true" || fail "stacked"

# No pull request may skip CI Complete: a job skipped by its condition counts as passed.
conditions="$(grep -E '^    if: "\$\{\{ (always\(\) && )?!' "${CIYML}")"
[[ "$(wc -l <<< "${conditions}")" -eq 2 ]] && ! grep -qE "pull_request|merge_group|head_ref|actions\[bot\]" <<< "${conditions}" \
  && grep -q "ci: bump ApplicationVersion" <<< "${conditions}" && pass "no pull request is exempt from the flags or CI Complete" || fail "exemptions: ${conditions}"

gate() { # <flags result> <build> <test result> <other jobs' result>; exit code of the gate
  step_block "Check CI status" | sed \
    -e "s/\${{ needs.resolve-flags.result }}/$1/g" \
    -e "s/\${{ needs.resolve-flags.outputs.build }}/$2/g" \
    -e "s/\${{ join(needs\.\*\.result, ' ') }}/$1 $3 $4/g" \
    -e "s/\${{ needs.test.result }}/$3/g" \
    -e "s/\${{ needs\.[a-z-]*\.result }}/$4/g" > "${ROOT}/gate.sh"
  bash "${ROOT}/gate.sh" >/dev/null 2>&1
}

gate success false skipped skipped && pass "CI Complete passes a documentation-only skip" || fail "docs skip is red"
gate success false skipped cancelled && fail "docs skip with a cancelled job passed" || pass "documentation-only with a cancelled job fails"
gate success false skipped failure && fail "docs skip with a failed job passed" || pass "documentation-only with a failed job fails"
gate failure "" skipped skipped && fail "failed flags passed" || pass "failed Resolve CI Flags fails"
gate cancelled false skipped skipped && fail "cancelled flags passed" || pass "cancelled Resolve CI Flags fails"
gate success true success success && pass "full run, all green, passes" || fail "green run is red"
gate success true skipped skipped && fail "skipped tests on a build passed" || pass "build wanted but tests skipped fails"
gate success true success cancelled && fail "cancelled job passed" || pass "a cancelled job fails a build"
gate success true failure skipped && fail "failed tests passed" || pass "failed tests fail"

echo
if [[ ${failures} -eq 0 ]]; then echo "all passed"; exit 0; fi
echo "${failures} failed"; exit 1

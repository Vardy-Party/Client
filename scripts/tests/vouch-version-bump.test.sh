#!/usr/bin/env bash
# Tests for scripts/vouch-version-bump.sh with a stub `gh`. No network.
# Run: bash scripts/tests/vouch-version-bump.test.sh
#
# Tiers: unit = what is posted; business rule = nothing is posted for any other change;
# e2e = bump-display-version.yml calls it between opening and merging the PR.
set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SCRIPT="${REPO_ROOT}/scripts/vouch-version-bump.sh"
ROOT="$(mktemp -d)"
trap 'rm -rf "${ROOT}"' EXIT
failures=0
fail() { echo "FAIL: $*"; failures=$((failures+1)); }
pass() { echo "ok:   $*"; }

mkdir -p "${ROOT}/stub"
cat > "${ROOT}/stub/gh" <<'STUB'
#!/usr/bin/env bash
if [[ "$*" == *"/compare/"* ]]; then printf '%s\n' ${STUB_FILES}; exit "${STUB_COMPARE_EXIT:-0}"; fi
echo "$*" >> "${STUB_LOG}"
STUB
chmod +x "${ROOT}/stub/gh"

vouch() { # <files> [compare exit]
  : > "${ROOT}/gh.log"
  STUB_FILES="$1" STUB_COMPARE_EXIT="${2:-0}" STUB_LOG="${ROOT}/gh.log" GITHUB_REPOSITORY=o/r \
    PATH="${ROOT}/stub:${PATH}" bash "${SCRIPT}" abc123 >/dev/null 2>&1
}

vouch Version.props && grep -q 'repos/o/r/statuses/abc123 -f state=success -f context=CI Complete' "${ROOT}/gh.log" \
  && pass "Version.props only: CI Complete reported on the head" || fail "not reported: $(cat "${ROOT}/gh.log")"

for files in "Version.props src/A.cs" "src/A.cs" "docs/a.md" ""; do
  vouch "${files}" && fail "accepted: '${files}'"
  [[ -s "${ROOT}/gh.log" ]] && fail "posted for: '${files}'" || pass "nothing posted for: '${files}'"
done
vouch Version.props 1
[[ -s "${ROOT}/gh.log" ]] && fail "posted although the comparison failed" || pass "a failed comparison posts nothing"

wf="${REPO_ROOT}/.github/workflows/bump-display-version.yml"
create=$(grep -n 'gh pr create' "${wf}" | head -1 | cut -d: -f1)
call=$(grep -n 'scripts/vouch-version-bump.sh' "${wf}" | head -1 | cut -d: -f1)
merge=$(grep -n 'gh pr merge' "${wf}" | head -1 | cut -d: -f1)
grep -q '^  statuses: write' "${wf}" && [[ -n "${call}" && ${create} -lt ${call} && ${call} -lt ${merge} ]] \
  && pass "the bump workflow reports the status before merging, with statuses: write" || fail "workflow wiring"

echo
if [[ ${failures} -eq 0 ]]; then echo "all passed"; exit 0; fi
echo "${failures} failed"; exit 1

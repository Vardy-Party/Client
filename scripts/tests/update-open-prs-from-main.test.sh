#!/usr/bin/env bash
# Tests for scripts/update-open-prs-from-main.sh with a stub `gh` on PATH and a bare
# origin whose pre-receive hook can refuse pushes. No network, no GitHub.
# Run: bash scripts/tests/update-open-prs-from-main.test.sh
#
# Tiers: unit = each filter and the summary; business rule = conflicts and rejected
# pushes are reported with the run still exiting 0, never forced, CI dispatched only
# for product heads, a human "ci:" PR is updated; e2e = the real run linked in the PR.
set -uo pipefail
export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=core.autocrlf GIT_CONFIG_VALUE_0=false

SCRIPT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/update-open-prs-from-main.sh"
ROOT="$(mktemp -d)"
trap 'rm -rf "${ROOT}"' EXIT
failures=0
fail() { echo "FAIL: $*"; failures=$((failures+1)); }
pass() { echo "ok:   $*"; }

ORIGIN="${ROOT}/origin.git"; DEV="${ROOT}/dev"; CI_CLONE="${ROOT}/ci"; STUB="${ROOT}/stub"
export STUB_PRS="${ROOT}/prs.tsv" STUB_LOG="${ROOT}/gh.log"
: > "${STUB_LOG}"
mkdir -p "${STUB}"

# Stub gh: `gh api --paginate ...` prints the canned PR list; `gh workflow run` is logged.
cat > "${STUB}/gh" <<'EOF'
#!/usr/bin/env bash
if [[ "$1" == "api" ]]; then cat "${STUB_PRS}"; exit 0; fi
if [[ "$1" == "workflow" && "$2" == "run" ]]; then
  echo "$*" >> "${STUB_LOG}"
  [[ "$*" == *"--ref dispatchfails"* ]] && exit 1
  exit 0
fi
exit 0
EOF
chmod +x "${STUB}/gh"

# --- Arrange: origin with main and a set of PR branches, then main moves -----
git init --quiet --bare --initial-branch=main "${ORIGIN}"
git clone --quiet "${ORIGIN}" "${DEV}" 2>/dev/null
cd "${DEV}" || exit 1
git config user.name t; git config user.email t@example.com
echo one > a.txt; echo one > b.txt; echo one > Program.cs
git add -A; git commit --quiet -m init; git push --quiet origin HEAD:main

mkbranch() { # <name> <file> <content>
  git checkout --quiet -B "$1" origin/main
  mkdir -p "$(dirname "$2")"; echo "$3" > "$2"
  git add -A; git commit --quiet -m "work on $1"; git push --quiet origin "HEAD:refs/heads/$1"
}
mkbranch docsonly docs/note.md x
mkbranch product src/New.cs x
mkbranch humanci scripts/tool.sh x          # PR title "ci: ..." must NOT be skipped
mkbranch conflicting a.txt mine
mkbranch drafty docs/d.md x
mkbranch forky docs/f.md x
mkbranch botty docs/b.md x
mkbranch ci/bump-display-version-9 docs/c.md x
mkbranch rejected src/Rej.cs x              # push always refused
mkbranch flaky src/Flaky.cs x               # first push refused, retry succeeds
mkbranch dispatchfails src/Df.cs x
mkbranch current docs/current.md x
mkbranch noproduct scripts/only.sh x         # not in ci.yml paths: no dispatch
# Build-affecting workflows/scripts keep triggering CI; housekeeping ones do not.
# KEEP IN STEP WITH ci.yml `paths` (the drift guard below fails if they diverge).
RUN_FILES=(.github/workflows/ci.yml .github/workflows/cd.yml .github/workflows/release.yml
  .github/workflows/increment-build-version.yml .github/workflows/bump-display-version.yml
  scripts/merge-appsettings-secrets.sh scripts/install-msix.ps1
  scripts/sync-application-version.sh scripts/dispatch-cd-for-release.sh)
SKIP_FILES=(.github/workflows/update-open-prs-from-main.yml .github/workflows/bump-version-on-pr.yml
  .github/workflows/auto-increment-build-version.yml scripts/update-open-prs-from-main.sh
  scripts/merge-base-into-branch.sh scripts/tests/example.test.sh scripts/gen/Helper.cs
  scripts/launch-linux-app.sh)
n=13; declare -A RUN_ROW SKIP_ROW
for fl in "${RUN_FILES[@]}"; do n=$((n+1)); RUN_ROW["${fl}"]=${n}; mkbranch "run${n}" "${fl}" x; done
for fl in "${SKIP_FILES[@]}"; do n=$((n+1)); SKIP_ROW["${fl}"]=${n}; mkbranch "skip${n}" "${fl}" x; done
n=$((n+1)); MIXED_ROW=${n}
git checkout --quiet -B mixed origin/main; mkdir -p .github/workflows src
echo x > .github/workflows/update-open-prs-from-main.yml; echo x > src/Mixed.cs
git add -A; git commit --quiet -m "workflow plus product"; git push --quiet origin HEAD:refs/heads/mixed

# main moves: touches a.txt (conflict) and b.txt
git checkout --quiet -B main origin/main
echo theirs > a.txt; echo two > b.txt; git add -A; git commit --quiet -m "main moves"; git push --quiet origin HEAD:main
# `current` already contains main
git checkout --quiet -B current origin/current; git merge --quiet --no-edit origin/main >/dev/null; git push --quiet origin HEAD:refs/heads/current

# Hook: refuse `rejected` always, `flaky` once.
cat > "${ORIGIN}/hooks/pre-receive" <<'EOF'
#!/usr/bin/env bash
while read -r old new ref; do
  if [[ "${ref}" == "refs/heads/rejected" ]]; then echo "remote: refused by test hook" >&2; exit 1; fi
  if [[ "${ref}" == "refs/heads/flaky" && ! -e "${GIT_DIR}/flaky-refused" ]]; then touch "${GIT_DIR}/flaky-refused"; echo "remote: refused once" >&2; exit 1; fi
done
EOF
chmod +x "${ORIGIN}/hooks/pre-receive"

printf '%s\t%s\t%s\t%s\t%s\n' \
  1 docsonly false o/r User \
  2 product false o/r User \
  3 humanci false o/r User \
  4 conflicting false o/r User \
  5 drafty true o/r User \
  6 forky false someone/else User \
  7 botty false o/r Bot \
  8 ci/bump-display-version-9 false o/r User \
  9 rejected false o/r User \
  10 flaky false o/r User \
  11 dispatchfails false o/r User \
  12 current false o/r User \
  13 noproduct false o/r User > "${STUB_PRS}"
for fl in "${RUN_FILES[@]}"; do printf '%s\t%s\t%s\t%s\t%s\n' "${RUN_ROW[${fl}]}" "run${RUN_ROW[${fl}]}" false o/r User >> "${STUB_PRS}"; done
for fl in "${SKIP_FILES[@]}"; do printf '%s\t%s\t%s\t%s\t%s\n' "${SKIP_ROW[${fl}]}" "skip${SKIP_ROW[${fl}]}" false o/r User >> "${STUB_PRS}"; done
printf '%s\t%s\t%s\t%s\t%s\n' "${MIXED_ROW}" mixed false o/r User >> "${STUB_PRS}"

git clone --quiet "${ORIGIN}" "${CI_CLONE}" 2>/dev/null
cd "${CI_CLONE}" || exit 1
git config user.name t; git config user.email t@example.com

# --- Act ----------------------------------------------------------------------
summary="${ROOT}/summary.md"
GITHUB_REPOSITORY=o/r GITHUB_STEP_SUMMARY="${summary}" PATH="${STUB}:${PATH}" bash "${SCRIPT}" > "${ROOT}/out.txt" 2>&1
code=$?
out="$(cat "${ROOT}/out.txt")"

# --- Assert -------------------------------------------------------------------
row() { grep -E "^\| #$1 " "${summary}"; }
has() { [[ "$(row "$1")" == *"$2"* ]]; }
head_of() { git --git-dir="${ORIGIN}" rev-parse "refs/heads/$1"; }
contains_main() { git --git-dir="${ORIGIN}" merge-base --is-ancestor main "refs/heads/$1"; }

[[ ${code} -eq 0 ]] && pass "run exits 0 even with conflicts and rejected pushes" || fail "exit ${code}: ${out}"

has 1 updated && contains_main docsonly && pass "docs-only PR is merged" || fail "docsonly: $(row 1)"
! grep -q -- '--ref docsonly' "${STUB_LOG}" && pass "docs-only head gets no CI dispatch" || fail "docsonly dispatched"

has 2 updated && contains_main product && pass "product PR is merged" || fail "product: $(row 2)"
grep -q -- '--ref product$' "${STUB_LOG}" && pass "product head gets a CI dispatch" || fail "product not dispatched: $(cat "${STUB_LOG}")"

has 3 updated && contains_main humanci && pass "human PR titled 'ci: ...' is updated (title is not a skip signal)" || fail "humanci: $(row 3)"
! grep -q -- '--ref humanci' "${STUB_LOG}" && pass "scripts/*.sh only: no CI dispatch (mirrors ci.yml paths)" || fail "humanci dispatched"

has 4 conflict && has 4 a.txt && pass "conflicting PR is listed with its path" || fail "conflict: $(row 4)"
! contains_main conflicting && pass "conflicting PR is left alone" || fail "conflicting was touched"
grep -q '::warning title=PR #4' "${ROOT}/out.txt" && pass "conflict emits a warning annotation" || fail "no annotation"

has 5 draft && pass "draft is skipped" || fail "draft: $(row 5)"
has 6 fork && pass "fork is skipped" || fail "fork: $(row 6)"
has 7 automation && pass "bot-authored PR is skipped" || fail "bot: $(row 7)"
has 8 automation && pass "bot branch prefix is skipped" || fail "prefix: $(row 8)"

has 9 "push rejected" && ! contains_main rejected && pass "refused push is reported and nothing is forced" || fail "rejected: $(row 9)"
has 9 "retried" && pass "refused push was retried once" || fail "no retry noted: $(row 9)"
has 10 updated && contains_main flaky && pass "a push refused once succeeds on the retry" || fail "flaky: $(row 10)"
has 11 updated && has 11 "dispatch failed" && pass "a failed CI dispatch is reported, PR still counted updated" || fail "dispatchfails: $(row 11)"
has 12 "up to date" && pass "up-to-date PR is left alone" || fail "current: $(row 12)"
has 13 updated && ! grep -q -- '--ref noproduct' "${STUB_LOG}" && pass "non-product head merged, no dispatch" || fail "noproduct: $(row 13)"
for fl in "${RUN_FILES[@]}"; do
  r=${RUN_ROW[${fl}]}
  has "${r}" updated && grep -q -- "--ref run${r}\$" "${STUB_LOG}" && pass "${fl}: build-affecting, CI dispatched" || fail "${fl}: $(row "${r}")"
done
for fl in "${SKIP_FILES[@]}"; do
  r=${SKIP_ROW[${fl}]}
  has "${r}" updated && ! grep -q -- "--ref skip${r}\$" "${STUB_LOG}" && pass "${fl}: housekeeping, merged without CI dispatch" || fail "${fl}: $(row "${r}")"
done
has "${MIXED_ROW}" updated && grep -q -- '--ref mixed$' "${STUB_LOG}" && pass "housekeeping workflow plus a product file: CI dispatched" || fail "mixed: $(row "${MIXED_ROW}")"

# Drift guard: every negation and re-include in ci.yml `paths` must appear in needs_ci
# with the same file name (and the other way round for the explicit files).
CIYML="$(cd "$(dirname "${SCRIPT}")/.." && pwd)/.github/workflows/ci.yml"
needs_body="$(sed -n '/^needs_ci()/,/^}/p' "${SCRIPT}")"
drift=""
for fl in "${RUN_FILES[@]}"; do
  grep -qF "      - \"${fl}\"" "${CIYML}" || drift+=" ci.yml-missing:${fl}"
  grep -qF "${fl}" <<< "${needs_body}" || drift+=" needs_ci-missing:${fl}"
done
for neg in '!.github/workflows/**' '!scripts/**'; do grep -qF "      - \"${neg}\"" "${CIYML}" || drift+=" ci.yml-missing:${neg}"; done
listed="$(sed -n '/^  pull_request:/,/^  merge_group:/p' "${CIYML}" | grep -oE '"(\.github/workflows|scripts)/[^*"]+"' | tr -d '"' | sort -u)"
for fl in ${listed}; do printf '%s\n' "${RUN_FILES[@]}" | grep -qxF "${fl}" || drift+=" test-list-missing:${fl}"; done
[[ -z "${drift}" ]] && pass "needs_ci, ci.yml paths and the test list agree" || fail "drift:${drift}"

grep -q "updated: $((6+${#RUN_FILES[@]}+${#SKIP_FILES[@]}+1)) · conflicts: 1 · merge failed: 0 · push rejected: 1 · skipped: 5" "${summary}" && pass "summary counts are right" || fail "counts: $(sed -n 3p "${summary}")"


# --- unit: escaping of author-controlled text ---------------------------------
bash -c 'source <(sed -n "/^esc_cmd()/,/^esc_cell()/p" "$1"); [[ "$(esc_cmd $'"'"'a%b\nc'"'"')" == "a%25b%0Ac" ]] && [[ "$(esc_cell "a|b")" == "a/b" ]]' _ "${SCRIPT}" \
  && pass "workflow-command and table-cell escaping" || fail "escaping"

echo
if [[ ${failures} -eq 0 ]]; then echo "all passed"; exit 0; fi
echo "${failures} failed"; exit 1

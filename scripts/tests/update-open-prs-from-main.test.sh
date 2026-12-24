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
mkbranch humanci docs/tool.md x             # PR title "ci: ..." must NOT be skipped
mkbranch conflicting a.txt mine
mkbranch drafty docs/d.md x
mkbranch forky docs/f.md x
mkbranch botty docs/b.md x
mkbranch ci/bump-display-version-9 docs/c.md x
mkbranch rejected src/Rej.cs x              # push always refused
mkbranch flaky src/Flaky.cs x               # first push refused, retry succeeds
mkbranch dispatchfails src/Df.cs x
mkbranch current docs/current.md x
mkbranch noproduct .cursor/notes.md x       # documentation outside docs/: no dispatch
# Everything that is not documentation dispatches CI, unknown file types included (Client#304).
RUN_FILES=(.github/workflows/update-open-prs-from-main.yml scripts/only.sh Tools/unknown.bin
  LICENSE docs/protocol/vpn-localservice-protocol.md tests/fixture.md)
SKIP_FILES=(README.md AGENTS.md .github/CI-CD-SETUP.md docs/reviews/x.md docs/picture.png)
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

[[ ${code} -ne 0 ]] && pass "a rejected push or failed dispatch fails the run, after every PR" || fail "exit ${code}: ${out}"

has 1 updated && contains_main docsonly && pass "docs-only PR is merged" || fail "docsonly: $(row 1)"
! grep -q -- '--ref docsonly' "${STUB_LOG}" && pass "docs-only head gets no CI dispatch" || fail "docsonly dispatched"

has 2 updated && contains_main product && pass "product PR is merged" || fail "product: $(row 2)"
grep -q -- '--ref product$' "${STUB_LOG}" && pass "product head gets a CI dispatch" || fail "product not dispatched: $(cat "${STUB_LOG}")"

has 3 updated && contains_main humanci && pass "human PR titled 'ci: ...' is updated (title is not a skip signal)" || fail "humanci: $(row 3)"
! grep -q -- '--ref humanci' "${STUB_LOG}" && pass "documentation only: no CI dispatch" || fail "humanci dispatched"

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
has 13 updated && ! grep -q -- '--ref noproduct' "${STUB_LOG}" && pass "documentation-only head merged, no dispatch" || fail "noproduct: $(row 13)"
for fl in "${RUN_FILES[@]}"; do
  r=${RUN_ROW[${fl}]}
  has "${r}" updated && grep -q -- "--ref run${r}\$" "${STUB_LOG}" && pass "${fl}: not documentation, CI dispatched" || fail "${fl}: $(row "${r}")"
done
for fl in "${SKIP_FILES[@]}"; do
  r=${SKIP_ROW[${fl}]}
  has "${r}" updated && ! grep -q -- "--ref skip${r}\$" "${STUB_LOG}" && pass "${fl}: documentation, merged without CI dispatch" || fail "${fl}: $(row "${r}")"
done
has "${MIXED_ROW}" updated && grep -q -- '--ref mixed$' "${STUB_LOG}" && pass "workflow plus a source file: CI dispatched" || fail "mixed: $(row "${MIXED_ROW}")"

# Drift guard: ci.yml and this script use the one classifier, and ci.yml filters no paths.
CIYML="$(cd "$(dirname "${SCRIPT}")/.." && pwd)/.github/workflows/ci.yml"
drift=""
grep -q 'bash scripts/ci-needs-build.sh' "${CIYML}" || drift+=" ci.yml-not-using-the-classifier"
grep -q 'source "${HERE}/ci-needs-build.sh"' "${SCRIPT}" || drift+=" script-not-using-the-classifier"
sed -n '/^  pull_request:/,/^  merge_group:/p' "${CIYML}" | grep -q 'paths' && drift+=" ci.yml-has-a-paths-filter"
[[ -z "${drift}" ]] && pass "ci.yml and needs_ci share one rule" || fail "drift:${drift}"

grep -q "updated: $((6+${#RUN_FILES[@]}+${#SKIP_FILES[@]}+1)) · conflicts: 1 · merge failed: 0 · push rejected: 1 · skipped: 5" "${summary}" && pass "summary counts are right" || fail "counts: $(sed -n 3p "${summary}")"


# --- unit: escaping of author-controlled text ---------------------------------
bash -c 'source <(sed -n "/^esc_cmd()/,/^esc_cell()/p" "$1"); [[ "$(esc_cmd $'"'"'a%b\nc'"'"')" == "a%25b%0Ac" ]] && [[ "$(esc_cell "a|b")" == "a/b" ]]' _ "${SCRIPT}" \
  && pass "workflow-command and table-cell escaping" || fail "escaping"


# --- Client#284: UPDATE_PRS_TOKEN ---------------------------------------------
# unit: where the token travels; business rule: what fails the run, and a deleted branch
# stays deleted; e2e: the update job's own `run:` steps, in a clone that carries the
# scripts, where one pull request branch has replaced the merge script (it must never run).
WORKFLOW="$(cd "$(dirname "${SCRIPT}")/.." && pwd)/.github/workflows/update-open-prs-from-main.yml"
job="$(sed -n '/^  update:/,/^  script-tests:/p' "${WORKFLOW}" | tr -d '\r')"
grep -qF 'token: ${{ github.token }}' <<< "${job}" && ! grep -qF 'token: ${{ secrets.' <<< "${job}" \
  && pass "checkout stores only GITHUB_TOKEN" || fail "checkout token"
grep -qF 'UPDATE_PRS_TOKEN: ${{ secrets.UPDATE_PRS_TOKEN }}' <<< "${job}" && pass "the script gets the secret" || fail "token wiring"
grep -qxF '    environment: pr-updates' <<< "${job}" \
  && pass "the update job reads the main-only environment" || fail "environment"

steps() { grep -E '^        run: ' <<< "${job}" | sed 's/^        run: //'; }

# A git on PATH that records the config variables `git push` was given, and can delete a
# branch just before it is pushed.
REAL_GIT="$(command -v git)"; export REAL_GIT
mkdir -p "${ROOT}/gitstub"
cat > "${ROOT}/gitstub/git" <<'EOF'
#!/usr/bin/env bash
if [[ "$1" == "push" && -n "${PUSH_LOG:-}" ]]; then
  env | grep '^GIT_CONFIG_' >> "${PUSH_LOG}"
  if [[ -n "${VANISH_ORIGIN:-}" && "$*" == *"refs/heads/vanishing"* ]]; then "${REAL_GIT}" --git-dir="${VANISH_ORIGIN}" update-ref -d refs/heads/vanishing; fi
fi
exec "${REAL_GIT}" "$@"
EOF
chmod +x "${ROOT}/gitstub/git"

token_run() { # <name> <token> <branch>... : a fresh origin with those PR branches, then the job
  local name="$1" token="$2" dir="${ROOT}/$1" b n=0; shift 2
  git init --quiet --bare --initial-branch=main "${dir}/origin.git"
  git clone --quiet "${dir}/origin.git" "${dir}/dev" 2>/dev/null
  cd "${dir}/dev" || exit 1
  git config user.name t; git config user.email t@example.com
  mkdir -p scripts; cp "$(dirname "${SCRIPT}")"/{update-open-prs-from-main.sh,merge-base-into-branch.sh,ci-needs-build.sh} scripts/
  chmod +x scripts/*.sh; echo one > a.txt
  git add -A; git update-index --chmod=+x scripts/*.sh; git commit --quiet -m init; git push --quiet origin HEAD:main
  : > "${STUB_PRS}"
  for b in "$@"; do
    n=$((n+1))
    if [[ "${b}" == tamper ]]; then
      git checkout --quiet -B tamper main
      printf '#!/usr/bin/env bash\ntouch "%s/pwned"\nexit 10\n' "${dir}" > scripts/merge-base-into-branch.sh
      git add -A; git commit --quiet -m tamper; git push --quiet origin HEAD:refs/heads/tamper
    else
      mkbranch "${b}" "src/${b}.cs" x
    fi
    printf '%s\t%s\t%s\t%s\t%s\n' "${n}" "${b}" false o/r User >> "${STUB_PRS}"
  done
  git checkout --quiet -B main origin/main; echo two > b.txt; git add -A; git commit --quiet -m moves; git push --quiet origin HEAD:main
  : > "${STUB_LOG}"
  git clone --quiet "${dir}/origin.git" "${dir}/ci" 2>/dev/null
  cd "${dir}/ci" || exit 1
  git config user.name t; git config user.email t@example.com
  mkdir -p "${dir}/runner"; : > "${dir}/push.log"
  local step; job_exit=0
  while IFS= read -r step; do
    RUNNER_TEMP="${dir}/runner" GITHUB_REPOSITORY=o/r GITHUB_STEP_SUMMARY="${dir}/summary.md" \
      UPDATE_PRS_TOKEN="${token}" PUSH_LOG="${dir}/push.log" VANISH_ORIGIN="${dir}/origin.git" \
      PATH="${ROOT}/gitstub:${STUB}:${PATH}" bash -c "${step}" >> "${dir}/out.txt" 2>&1 < /dev/null || job_exit=1
  done < <(steps)
}

TOKEN="not-a-real-token-1234"
HEADER="$(printf 'x-access-token:%s' "${TOKEN}" | base64 | tr -d '\n')"
token_run with-token "${TOKEN}" tamper later vanishing
dir="${ROOT}/with-token"
[[ -e "${dir}/pwned" ]] && fail "a pull request's copy of the merge script ran" || pass "pull request copies of the scripts never run"
grep -q '^| #2 .*updated.*CI starts from the push' "${dir}/summary.md" && ! grep -q -- '--ref' "${STUB_LOG}" \
  && pass "with the token: merged, and nothing dispatched" || fail "with token: $(cat "${dir}/summary.md" "${STUB_LOG}")"
grep -qF "GIT_CONFIG_VALUE_1=AUTHORIZATION: basic ${HEADER}" "${dir}/push.log" && grep -qx 'GIT_CONFIG_VALUE_0=' "${dir}/push.log" \
  && pass "the push carries the token header and drops checkout's" || fail "push env"
! grep -rqF -e "${TOKEN}" -e "${HEADER}" "${dir}/ci/.git/config" "${dir}/out.txt" "${dir}/summary.md" \
  && pass "the token is in no config file, output or summary" || fail "token leaked"
! git --git-dir="${dir}/origin.git" rev-parse --verify --quiet refs/heads/vanishing >/dev/null \
  && grep -q '^| #3 .*no longer exists' "${dir}/summary.md" && [[ ${job_exit} -eq 0 ]] \
  && pass "a branch deleted before the push stays deleted, and that is not a failure" || fail "vanishing: ${job_exit} $(cat "${dir}/summary.md")"

token_run without-token "" later
grep -q -- '--ref later$' "${STUB_LOG}" && [[ ${job_exit} -eq 0 ]] && ! grep -q AUTHORIZATION "${ROOT}/without-token/push.log" \
  && pass "without the token: pushed as checkout, CI dispatched, run passes" || fail "without token: $(cat "${ROOT}/without-token/out.txt")"

# A token without the needed permission: the push is the only CI start, so the run is red.
token_run no-permission "${TOKEN}" later
printf '#!/usr/bin/env bash\necho "refused: no permission" >&2\nexit 1\n' > "${ROOT}/no-permission/origin.git/hooks/pre-receive"
chmod +x "${ROOT}/no-permission/origin.git/hooks/pre-receive"
git --git-dir="${ROOT}/no-permission/origin.git" update-ref refs/heads/later "$(git --git-dir="${ROOT}/no-permission/origin.git" rev-parse 'refs/heads/later^1')"
GITHUB_REPOSITORY=o/r GITHUB_STEP_SUMMARY="${ROOT}/no-permission/summary2.md" UPDATE_PRS_TOKEN="${TOKEN}" \
  PATH="${STUB}:${PATH}" bash "${SCRIPT}" > "${ROOT}/no-permission/out2.txt" 2>&1
[[ $? -ne 0 ]] && grep -q 'push rejected.*refused: no permission' "${ROOT}/no-permission/summary2.md" \
  && pass "a refused push fails the run and keeps the reason" || fail "no permission: $(cat "${ROOT}/no-permission/out2.txt")"

# Only a conflict: listed, and the run passes.
cd "${ROOT}/without-token/dev" || exit 1
git fetch --quiet origin; git checkout --quiet -B clash origin/main; echo mine > a.txt; git commit --quiet -am mine; git push --quiet origin HEAD:refs/heads/clash
git checkout --quiet -B main origin/main; echo theirs > a.txt; git commit --quiet -am theirs; git push --quiet origin HEAD:main
printf '%s\t%s\t%s\t%s\t%s\n' 1 clash false o/r User > "${STUB_PRS}"
cd "${ROOT}/without-token/ci" || exit 1
GITHUB_REPOSITORY=o/r GITHUB_STEP_SUMMARY="${ROOT}/clash.md" PATH="${STUB}:${PATH}" bash "${SCRIPT}" > "${ROOT}/clash.txt" 2>&1
[[ $? -eq 0 ]] && grep -q '^| #1 .*conflict' "${ROOT}/clash.md" && pass "a conflict alone does not fail the run" || fail "conflict: $(cat "${ROOT}/clash.txt")"

# The listing itself failing is a failed run.
printf '#!/usr/bin/env bash\nexit 1\n' > "${ROOT}/gitstub/gh"; chmod +x "${ROOT}/gitstub/gh"
GITHUB_REPOSITORY=o/r GITHUB_STEP_SUMMARY=/dev/null PATH="${ROOT}/gitstub:${PATH}" bash "${SCRIPT}" >/dev/null 2>&1
[[ $? -ne 0 ]] && pass "pull requests that cannot be listed fail the run" || fail "listing failure passed"

echo
if [[ ${failures} -eq 0 ]]; then echo "all passed"; exit 0; fi
echo "${failures} failed"; exit 1

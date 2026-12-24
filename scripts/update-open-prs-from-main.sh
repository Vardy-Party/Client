#!/usr/bin/env bash
# Merge the base branch (main) into every open, non-draft, same-repo PR branch that
# is behind it. Run by .github/workflows/update-open-prs-from-main.yml from a full,
# DISPOSABLE clone whose origin is this repository, with GH_TOKEN set.
#
# Never rebases, never rewrites a branch, never resolves a conflict. Every PR is
# attempted and listed in the run summary; the run then fails if a merge, push or CI
# dispatch failed (or the pull requests could not be listed). A conflict only warns.
#
# Env
#   BASE         branch whose open PRs are updated (default: main)
#   DISPATCH_CI  true|false (default true): start "CI - Build & Test" on each updated
#                head that is not documentation only (see docs/VERSION_MANAGEMENT.md)
#   UPDATE_PRS_TOKEN  optional (Client#284). When set, the push uses it, so the pull
#                request's own CI run starts from the push and nothing is dispatched.
#   GITHUB_REPOSITORY, GH_TOKEN, GITHUB_STEP_SUMMARY: set by Actions
set -uo pipefail

BASE="${BASE:-main}"
DISPATCH_CI="${DISPATCH_CI:-true}"
# Taken out of the environment at once: no child process but git push gets it.
push_token="${UPDATE_PRS_TOKEN:-}"
unset UPDATE_PRS_TOKEN
REPO="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}"
SUMMARY="${GITHUB_STEP_SUMMARY:-/dev/null}"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export MERGE_BASE_RESET=1   # disposable clone: drop anything a failed merge left behind

git config user.name "github-actions[bot]"
git config user.email "41898282+github-actions[bot]@users.noreply.github.com"

git fetch --quiet origin "+refs/heads/${BASE}:refs/remotes/origin/${BASE}"
base_sha="$(git rev-parse --short "origin/${BASE}")"

rows=()
updated=0 conflicts=0 failed=0 skipped=0 rejected=0 dispatch_failed=0

# File names and git output are controlled by PR authors: neutralise them before they
# reach a workflow command or a Markdown table cell.
esc_cmd()  { local s="$1"; s="${s//'%'/'%25'}"; s="${s//$'\r'/'%0D'}"; s="${s//$'\n'/'%0A'}"; printf '%s' "${s}"; }
esc_cell() { local s="$1"; s="${s//$'\r'/ }"; s="${s//$'\n'/ }"; s="${s//'|'/'/'}"; s="${s//'`'/\'}"; printf '%s' "${s}"; }

add_row() { rows+=("| #$1 | \`$(esc_cell "$2")\` | $3 | $4 |"); }

# The rule ci.yml applies to a pull request: build unless every changed file is documentation.
# Sourced now, from main: the clone later checks out pull request branches.
# shellcheck source=ci-needs-build.sh
source "${HERE}/ci-needs-build.sh"

needs_ci() {
  local files
  files="$(git -c core.quotePath=false diff --name-only --no-renames "origin/${BASE}...HEAD")" || return 0  # unknown: build
  ci_needs_build <<< "${files}"
}
# Bot-made PRs only: the display-version bump PR is squash-merged within seconds and
# must not be touched. A human PR titled "ci: ..." is a normal PR and is updated.
is_automation() {
  local user_type="$1" ref="$2"
  [[ "${user_type}" == "Bot" || "${ref}" == ci/increment-application-version-* || "${ref}" == ci/bump-display-version-* ]]
}

# The push credential travels in the environment of that one git command, so it is in no
# argument list, remote URL or config file. The empty value drops the header that
# actions/checkout stored for GITHUB_TOKEN.
# The lease names the tip that was merged, which HEAD descends from, so this can only
# fast-forward. It refuses a branch that moved, was rewound or was deleted meanwhile;
# a plain push would re-create a deleted one.
push_branch() (
  if [[ -n "${push_token}" ]]; then
    header_key="http.https://github.com/.extraheader"
    GIT_CONFIG_VALUE_1="AUTHORIZATION: basic $(printf 'x-access-token:%s' "${push_token}" | base64 | tr -d '\n')"
    export GIT_CONFIG_COUNT=2 GIT_CONFIG_KEY_0="${header_key}" GIT_CONFIG_VALUE_0="" \
      GIT_CONFIG_KEY_1="${header_key}" GIT_CONFIG_VALUE_1
  fi
  git push --force-with-lease="refs/heads/$1:$2" origin "HEAD:refs/heads/$1" 2>&1
)

# Fetch, merge, push once. Sets: result (updated|uptodate|conflict|failed|rejected|skipped),
# detail, old_sha, new_sha.
merge_and_push() {
  local ref="$1" code out tip
  if ! git fetch --quiet origin "+refs/heads/${ref}:refs/remotes/origin/${ref}"; then
    # ls-remote exits 2 only when the branch is not there.
    git ls-remote --exit-code --heads origin "refs/heads/${ref}" >/dev/null 2>&1
    if [[ $? -eq 2 ]]; then result=skipped; detail="the branch no longer exists"
    else result=failed; detail="could not fetch the branch"; conflict_raw="${detail}"; fi
    return
  fi
  tip="$(git rev-parse "origin/${ref}")"
  old_sha="$(git rev-parse --short "${tip}")"
  out="$("${HERE}/merge-base-into-branch.sh" "${ref}" "${BASE}" 2>/dev/null)"; code=$?
  case "${code}" in
    0) ;;
    10) result=uptodate; detail="already contains \`${BASE}\`"; return ;;
    11) result=conflict; detail="$(printf '%s' "${out}" | tr '\n' ' ')"; conflict_raw="${out}"; return ;;
    12) result=failed; detail="merge failed without a conflict: ${out}"; conflict_raw="${out}"; return ;;
    *) result=failed; detail="merge script exit ${code}"; conflict_raw="${detail}"; return ;;
  esac
  if push_out="$(push_branch "${ref}" "${tip}")"; then
    result=updated; new_sha="$(git rev-parse --short HEAD)"
  else
    result=rejected
    # Keep the reason ("! [remote rejected] ... (...)"), not only git's last line.
    detail="$(grep -E 'rejected|^remote:' <<< "${push_out}" | tail -n 3 | tr '\n' ' ')"
    detail="${detail:-${push_out##*$'\n'}}"
  fi
}

if ! prs="$(gh api --paginate "repos/${REPO}/pulls?state=open&base=${BASE}&per_page=100" \
  --jq '.[] | [.number, .head.ref, .draft, (.head.repo.full_name // ""), .user.type] | @tsv')"; then
  echo "::error::Could not list the open pull requests."
  exit 1
fi

while IFS=$'\t' read -r number ref draft head_repo user_type; do
  [[ -z "${number}" ]] && continue

  if [[ "${draft}" == "true" ]]; then add_row "${number}" "${ref}" "skipped" "draft"; skipped=$((skipped+1)); continue; fi
  if [[ "${head_repo}" != "${REPO}" ]]; then add_row "${number}" "${ref}" "skipped" "fork or deleted head repo"; skipped=$((skipped+1)); continue; fi
  if is_automation "${user_type}" "${ref}"; then add_row "${number}" "${ref}" "skipped" "automation PR"; skipped=$((skipped+1)); continue; fi

  result="" detail="" old_sha="" new_sha="" conflict_raw="" push_out=""
  merge_and_push "${ref}"
  if [[ "${result}" == "rejected" ]]; then
    # The branch gained commits while we merged. Re-fetch and merge once more.
    first_reject="${detail}"
    merge_and_push "${ref}"
    [[ "${result}" == "rejected" ]] && detail="${first_reject}; retried: ${detail}"
  fi

  case "${result}" in
    uptodate) add_row "${number}" "${ref}" "up to date" "${detail}"; skipped=$((skipped+1)) ;;
    skipped)  add_row "${number}" "${ref}" "skipped" "${detail}"; skipped=$((skipped+1)) ;;
    conflict)
      add_row "${number}" "${ref}" "**conflict**" "needs a session: $(esc_cell "${detail}")"
      echo "::warning title=PR #${number} conflicts with ${BASE}::$(esc_cmd "${ref}: ${conflict_raw//$'\n'/, }")"
      conflicts=$((conflicts+1)) ;;
    failed)
      add_row "${number}" "${ref}" "**merge failed**" "$(esc_cell "${detail}")"
      echo "::error title=PR #${number} could not be merged::$(esc_cmd "${ref}: ${conflict_raw}")"
      failed=$((failed+1)) ;;
    rejected)
      add_row "${number}" "${ref}" "**push rejected**" "$(esc_cell "${detail}")"
      echo "::error title=PR #${number} push rejected::$(esc_cmd "${ref}: ${detail}")"
      rejected=$((rejected+1)) ;;
    updated)
      ci_note="CI not needed (documentation only)"
      if [[ -n "${push_token}" ]]; then
        ci_note="CI starts from the push"
      elif [[ "${DISPATCH_CI}" != "true" ]]; then
        ci_note="CI dispatch disabled"
      elif needs_ci; then
        if gh workflow run ci.yml --repo "${REPO}" --ref "${ref}" >/dev/null 2>&1; then
          ci_note="CI dispatched"
        else
          ci_note="**CI dispatch failed** (run CI manually)"
          dispatch_failed=$((dispatch_failed+1))
          echo "::error title=PR #${number} CI dispatch failed::could not dispatch CI on $(esc_cmd "${ref}")"
        fi
      fi
      add_row "${number}" "${ref}" "updated" "\`${old_sha}\` → \`${new_sha}\`; ${ci_note}"
      updated=$((updated+1)) ;;
  esac
done <<< "${prs}"

{
  echo "## Open PRs from \`${BASE}\` (@ \`${base_sha}\`)"
  echo
  echo "updated: ${updated} · conflicts: ${conflicts} · merge failed: ${failed} · push rejected: ${rejected} · skipped: ${skipped}"
  echo
  if [[ ${#rows[@]} -eq 0 ]]; then
    echo "No open pull requests target \`${BASE}\`."
  else
    echo "| PR | Branch | Result | Detail |"
    echo "|---|---|---|---|"
    printf '%s\n' "${rows[@]}"
  fi
} | tee -a "${SUMMARY}"

# Every pull request has been tried; now say whether any of them was left without its
# update or its CI.
[[ $((failed + rejected + dispatch_failed)) -eq 0 ]]

#!/usr/bin/env bash
# Merge the base branch (main) into every open, non-draft, same-repo PR branch
# that is behind it. Run by .github/workflows/update-open-prs-from-main.yml from a
# full clone whose origin is this repository, with GH_TOKEN set.
#
# Never rebases, never force-pushes, never fails the run because one PR could
# not be updated: conflicts and rejected pushes are listed in the run summary.
#
# Env
#   BASE         branch whose open PRs are updated (default: main)
#   DISPATCH_CI  true|false (default true): start "CI - Build & Test" on each
#                updated head (see AGENTS.md "Open PRs follow main")
#   GITHUB_REPOSITORY, GH_TOKEN, GITHUB_STEP_SUMMARY: set by Actions
set -uo pipefail

BASE="${BASE:-main}"
DISPATCH_CI="${DISPATCH_CI:-true}"
REPO="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}"
SUMMARY="${GITHUB_STEP_SUMMARY:-/dev/null}"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

git config user.name "github-actions[bot]"
git config user.email "41898282+github-actions[bot]@users.noreply.github.com"

git fetch --quiet origin "+refs/heads/${BASE}:refs/remotes/origin/${BASE}"
base_sha="$(git rev-parse --short "origin/${BASE}")"

rows=()
updated=0 conflicts=0 skipped=0 rejected=0

add_row() { rows+=("| #$1 | \`$2\` | $3 | $4 |"); }

# Docs-only heads do not start product CI on a pull_request (ci.yml paths), so do
# not dispatch it for them either.
needs_ci() {
  local f
  while IFS= read -r f; do
    [[ -z "${f}" ]] && continue
    case "${f}" in
      *.md|Version.props) ;;
      *) return 0 ;;
    esac
  done < <(git diff --name-only "origin/${BASE}...HEAD")
  return 1
}

prs="$(gh api --paginate "repos/${REPO}/pulls?state=open&base=${BASE}&per_page=100" \
  --jq '.[] | [.number, .head.ref, .draft, (.head.repo.full_name // ""), .user.type, .title] | @tsv')"

while IFS=$'\t' read -r number ref draft head_repo user_type title; do
  [[ -z "${number}" ]] && continue

  if [[ "${draft}" == "true" ]]; then add_row "${number}" "${ref}" "skipped" "draft"; skipped=$((skipped+1)); continue; fi
  if [[ "${head_repo}" != "${REPO}" ]]; then add_row "${number}" "${ref}" "skipped" "fork or deleted head repo"; skipped=$((skipped+1)); continue; fi
  if [[ "${user_type}" == "Bot" || "${ref}" == ci/* || "${title}" == ci:* ]]; then add_row "${number}" "${ref}" "skipped" "automation PR"; skipped=$((skipped+1)); continue; fi

  if ! git fetch --quiet origin "+refs/heads/${ref}:refs/remotes/origin/${ref}"; then
    add_row "${number}" "${ref}" "skipped" "could not fetch the branch"; skipped=$((skipped+1)); continue
  fi

  old_sha="$(git rev-parse --short "origin/${ref}")"
  conflict_paths="$("${HERE}/merge-base-into-branch.sh" "${ref}" "${BASE}")"
  code=$?

  case "${code}" in
    10) add_row "${number}" "${ref}" "up to date" "already contains \`${BASE}\`"; skipped=$((skipped+1)); continue ;;
    11)
      add_row "${number}" "${ref}" "**conflict**" "needs a session: $(printf '%s' "${conflict_paths}" | tr '\n' ' ' | sed 's/ *$//' | sed 's/[^ ]*/`&`/g')"
      echo "::warning title=PR #${number} conflicts with ${BASE}::${ref}: ${conflict_paths//$'\n'/, }"
      conflicts=$((conflicts+1)); continue ;;
    0) ;;
    *) add_row "${number}" "${ref}" "skipped" "merge script exit ${code}"; skipped=$((skipped+1)); continue ;;
  esac

  # Plain push, no --force: fails (and is reported) if someone pushed meanwhile.
  if ! push_out="$(git push origin "HEAD:refs/heads/${ref}" 2>&1)"; then
    add_row "${number}" "${ref}" "**push rejected**" "$(printf '%s' "${push_out}" | tail -n 1 | tr '|' '/')"
    echo "::warning title=PR #${number} push rejected::${push_out}"
    rejected=$((rejected+1)); continue
  fi

  new_sha="$(git rev-parse --short HEAD)"
  ci_note="CI not needed (docs only)"
  if [[ "${DISPATCH_CI}" != "true" ]]; then
    ci_note="CI dispatch disabled"
  elif needs_ci; then
    if gh workflow run ci.yml --repo "${REPO}" --ref "${ref}" >/dev/null 2>&1; then
      ci_note="CI dispatched"
    else
      ci_note="**CI dispatch failed** (run CI manually)"
      echo "::warning title=PR #${number}::could not dispatch CI on ${ref}"
    fi
  fi
  add_row "${number}" "${ref}" "updated" "\`${old_sha}\` → \`${new_sha}\`; ${ci_note}"
  updated=$((updated+1))
done <<< "${prs}"

{
  echo "## Open PRs from \`${BASE}\` (@ \`${base_sha}\`)"
  echo
  echo "updated: ${updated} · conflicts: ${conflicts} · push rejected: ${rejected} · skipped: ${skipped}"
  echo
  if [[ ${#rows[@]} -eq 0 ]]; then
    echo "No open pull requests target \`${BASE}\`."
  else
    echo "| PR | Branch | Result | Detail |"
    echo "|---|---|---|---|"
    printf '%s\n' "${rows[@]}"
  fi
} | tee -a "${SUMMARY}"

exit 0

#!/usr/bin/env bash
# Merge the base branch (main) into every open, non-draft, same-repo PR branch that
# is behind it. Run by .github/workflows/update-open-prs-from-main.yml from a full,
# DISPOSABLE clone whose origin is this repository, with GH_TOKEN set.
#
# Never rebases, never force-pushes, never fails the run because one PR could not be
# updated: conflicts, merge failures and rejected pushes are listed in the run summary.
#
# Env
#   BASE         branch whose open PRs are updated (default: main)
#   DISPATCH_CI  true|false (default true): start "CI - Build & Test" on each updated
#                head that changes product files (see docs/VERSION_MANAGEMENT.md)
#   GITHUB_REPOSITORY, GH_TOKEN, GITHUB_STEP_SUMMARY: set by Actions
set -uo pipefail

BASE="${BASE:-main}"
DISPATCH_CI="${DISPATCH_CI:-true}"
REPO="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}"
SUMMARY="${GITHUB_STEP_SUMMARY:-/dev/null}"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export MERGE_BASE_RESET=1   # disposable clone: drop anything a failed merge left behind

git config user.name "github-actions[bot]"
git config user.email "41898282+github-actions[bot]@users.noreply.github.com"

git fetch --quiet origin "+refs/heads/${BASE}:refs/remotes/origin/${BASE}"
base_sha="$(git rev-parse --short "origin/${BASE}")"

rows=()
updated=0 conflicts=0 failed=0 skipped=0 rejected=0

# File names and git output are controlled by PR authors: neutralise them before they
# reach a workflow command or a Markdown table cell.
esc_cmd()  { local s="$1"; s="${s//'%'/'%25'}"; s="${s//$'\r'/'%0D'}"; s="${s//$'\n'/'%0A'}"; printf '%s' "${s}"; }
esc_cell() { local s="$1"; s="${s//$'\r'/ }"; s="${s//$'\n'/ }"; s="${s//'|'/'/'}"; s="${s//'`'/\'}"; printf '%s' "${s}"; }

add_row() { rows+=("| #$1 | \`$(esc_cell "$2")\` | $3 | $4 |"); }

# Product files, exactly the pull_request `paths` allowlist of ci.yml. A head that
# changes none of them would not start CI on an ordinary push, so do not dispatch it
# either. KEEP IN STEP WITH ci.yml.
needs_ci() {
  local f
  while IFS= read -r f; do
    case "${f}" in
      # Mirror of ci.yml's carve-outs. GitHub applies the LAST matching pattern; case
      # applies the FIRST, so the build-affecting re-includes come before the skip.
      .github/workflows/ci.yml|.github/workflows/cd.yml|.github/workflows/release.yml) return 0 ;;
      .github/workflows/increment-build-version.yml|.github/workflows/bump-display-version.yml) return 0 ;;
      scripts/merge-appsettings-secrets.sh|scripts/install-msix.ps1) return 0 ;;
      scripts/sync-application-version.sh|scripts/dispatch-cd-for-release.sh) return 0 ;;
      .github/workflows/*|scripts/*) continue ;;
      *.sln|*.slnx|*.csproj|*.cs|*.xaml|*.axaml|*.resx|*.yml|*.yaml) return 0 ;;
      Directory.Build.props|Directory.Build.targets|Directory.Packages.props|Directory.WireProxy.targets) return 0 ;;
      Tools/wireproxy-android/*|AndroidManifest.xml|*/AndroidManifest.xml|*.plist) return 0 ;;
      VardyParty/appsettings.json|VardyParty.Linux/appsettings.json|VardyParty/Resources/*|tests/*) return 0 ;;
    esac
  done < <(git diff --name-only "origin/${BASE}...HEAD")
  return 1
}

# Bot-made PRs only: the display-version bump PR is squash-merged within seconds and
# must not be touched. A human PR titled "ci: ..." is a normal PR and is updated.
is_automation() {
  local user_type="$1" ref="$2"
  [[ "${user_type}" == "Bot" || "${ref}" == ci/increment-application-version-* || "${ref}" == ci/bump-display-version-* ]]
}

# Fetch, merge, push once. Sets: result (updated|uptodate|conflict|failed|rejected|skipped),
# detail, old_sha, new_sha.
merge_and_push() {
  local ref="$1" code out
  git fetch --quiet origin "+refs/heads/${ref}:refs/remotes/origin/${ref}" || { result=skipped; detail="could not fetch the branch"; return; }
  old_sha="$(git rev-parse --short "origin/${ref}")"
  out="$("${HERE}/merge-base-into-branch.sh" "${ref}" "${BASE}" 2>/dev/null)"; code=$?
  case "${code}" in
    0) ;;
    10) result=uptodate; detail="already contains \`${BASE}\`"; return ;;
    11) result=conflict; detail="$(printf '%s' "${out}" | tr '\n' ' ')"; conflict_raw="${out}"; return ;;
    12) result=failed; detail="merge failed without a conflict: ${out}"; conflict_raw="${out}"; return ;;
    *) result=failed; detail="merge script exit ${code}"; conflict_raw="${detail}"; return ;;
  esac
  # Plain push, no --force: refused if the branch moved since the fetch.
  if push_out="$(git push origin "HEAD:refs/heads/${ref}" 2>&1)"; then
    result=updated; new_sha="$(git rev-parse --short HEAD)"
  else
    result=rejected; detail="${push_out##*$'\n'}"
  fi
}

prs="$(gh api --paginate "repos/${REPO}/pulls?state=open&base=${BASE}&per_page=100" \
  --jq '.[] | [.number, .head.ref, .draft, (.head.repo.full_name // ""), .user.type] | @tsv')"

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
      echo "::warning title=PR #${number} could not be merged::$(esc_cmd "${ref}: ${conflict_raw}")"
      failed=$((failed+1)) ;;
    rejected)
      add_row "${number}" "${ref}" "**push rejected**" "$(esc_cell "${detail}")"
      echo "::warning title=PR #${number} push rejected::$(esc_cmd "${ref}: ${detail}")"
      rejected=$((rejected+1)) ;;
    updated)
      ci_note="CI not needed (no product files)"
      if [[ "${DISPATCH_CI}" != "true" ]]; then
        ci_note="CI dispatch disabled"
      elif needs_ci; then
        if gh workflow run ci.yml --repo "${REPO}" --ref "${ref}" >/dev/null 2>&1; then
          ci_note="CI dispatched"
        else
          ci_note="**CI dispatch failed** (run CI manually)"
          echo "::warning title=PR #${number}::could not dispatch CI on $(esc_cmd "${ref}")"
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

exit 0

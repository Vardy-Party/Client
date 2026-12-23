#!/usr/bin/env bash
# Tests for scripts/apple-queue-limit.sh and the workflows around it (Client#310), with a
# stub gh. unit = what the guard does for each job state; business rule = a started build is
# never cancelled, nothing required waits for Apple and nothing required can be cancelled;
# e2e = the guard step exactly as apple-build.yml runs it.
set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SCRIPT="${REPO_ROOT}/scripts/apple-queue-limit.sh"
WF="${REPO_ROOT}/.github/workflows"
ROOT="$(mktemp -d)"
trap 'rm -rf "${ROOT}"' EXIT

failures=0
pass() { echo "ok:   $1"; }
fail() { echo "FAIL: $1"; failures=$((failures+1)); }

# The stub answers the jobs listing with the next line of ${ROOT}/states (the last one
# repeats), as "status<TAB>created_at", and records every other call.
mkdir -p "${ROOT}/bin"
cat > "${ROOT}/bin/gh" <<EOF
#!/usr/bin/env bash
if [[ "\$*" == *"/jobs?"* ]]; then
  line="\$(head -n 1 "${ROOT}/states")"
  [[ "\$(wc -l < "${ROOT}/states")" -gt 1 ]] && sed -i 1d "${ROOT}/states"
  [[ "\${line}" == "error" ]] && exit 1
  printf '%s\n' "\${line}"
else
  echo "\$*" >> "${ROOT}/calls"
fi
EOF
chmod +x "${ROOT}/bin/gh"

ago() { date -u -d "@$(( $(date +%s) - $1 ))" +%Y-%m-%dT%H:%M:%SZ; }

guard() { # <limit> <state line>... ; output in ${ROOT}/out, cancels in ${ROOT}/calls
  local limit="$1"; shift
  printf '%s\n' "$@" > "${ROOT}/states"; : > "${ROOT}/calls"
  PATH="${ROOT}/bin:${PATH}" GITHUB_REPOSITORY=o/r GITHUB_RUN_ID=42 JOB_NAME="Build iOS" \
    LIMIT_SECONDS="${limit}" POLL_SECONDS=1 timeout 60 bash "${SCRIPT}" > "${ROOT}/out" 2>&1
  code=$?
}
cancels() { grep -c 'repos/o/r/actions/runs/42/cancel' "${ROOT}/calls"; }

# --- unit ---------------------------------------------------------------------
guard 60 "queued"$'\t'"$(ago 90)"
[[ ${code} -eq 0 && $(cancels) -eq 1 ]] && pass "queued past the limit: the run is cancelled" || fail "queued past limit: ${code} $(cat "${ROOT}/out")"

guard 2 "queued"$'\t'"$(ago 0)"
[[ ${code} -eq 0 && $(cancels) -eq 1 ]] && grep -q 'No runner after [2-9]s' "${ROOT}/out" \
  && pass "queued within the limit is given the rest of it, then cancelled" || fail "within limit: $(cat "${ROOT}/out")"

for state in in_progress completed; do
  guard 60 "${state}"$'\t'"$(ago 600)"
  [[ ${code} -eq 0 && $(cancels) -eq 0 ]] && pass "${state}: nothing is cancelled" || fail "${state}: $(cat "${ROOT}/out")"
done

guard 1 "error"
[[ ${code} -eq 0 && $(cancels) -eq 0 ]] && grep -q 'nothing cancelled' "${ROOT}/out" \
  && pass "an unreadable job listing cancels nothing and does not fail" || fail "error: ${code} $(cat "${ROOT}/out")"

# --- business rules -------------------------------------------------------------
# The wait is measured, not the build: queued for a while, then started.
guard 60 "queued"$'\t'"$(ago 5)" "in_progress"$'\t'"$(ago 6)"
[[ $(cancels) -eq 0 ]] && grep -q 'has started' "${ROOT}/out" \
  && pass "a build that starts inside the minute is left to run" || fail "starts late: $(cat "${ROOT}/out")"

ci="$(tr -d '\r' < "${WF}/ci.yml")"
! grep -qiE 'build-ios|build-macos|xcode|maccatalyst|apple-build' <<< "$(grep -vE '^\s*#' <<< "${ci}")" \
  && pass "ci.yml, and so CI Complete, has no Apple job to wait for" || fail "Apple job left in ci.yml"

reusable="$(tr -d '\r' < "${WF}/apple-build.yml")"
! grep -q 'CI Complete' <<< "$(grep -vE '^\s*#' <<< "${reusable}")" \
  && pass "the cancellable runs hold no required check" || fail "required check in apple-build.yml"

[[ "$(grep -lE 'uses: \./\.github/workflows/apple-build\.yml' "${WF}"/*.yml | wc -l)" -eq 2 ]] \
  && ! grep -q 'apple-queue-limit' "${WF}"/ci.yml "${WF}"/cd.yml "${WF}"/release.yml \
  && pass "one run per platform, so a started build is never cancelled for the other" || fail "callers"

for platform in ios macos; do
  caller="$(tr -d '\r' < "${WF}/build-${platform}.yml")"
  grep -q '^      actions: write$' <<< "${caller}" && [[ "$(grep -c 'uses: ./' <<< "${caller}")" -eq 1 ]] \
    && pass "build-${platform}.yml may cancel its own run and builds one platform" || fail "build-${platform}.yml"
done

! grep -qiE 'xcode|maccatalyst|net11\.0-ios|package-(ios|macos)' <<< "$(cat "${WF}"/cd.yml "${WF}"/release.yml | grep -vE '^\s*#')" \
  && pass "CD and release have no Apple job to wait for" || fail "Apple job left in cd.yml or release.yml"

# The Apple runs get the one secret they use, nothing else.
! grep -q 'secrets: inherit' "${WF}"/apple-build.yml "${WF}"/build-ios.yml "${WF}"/build-macos.yml \
  && [[ "$(grep -ohE 'secrets\.[A-Z0-9_]+' "${WF}"/apple-build.yml "${WF}"/build-ios.yml "${WF}"/build-macos.yml | sort -u)" == "secrets.NUGET_READ_TOKEN" ]] \
  && pass "the Apple runs are passed NUGET_READ_TOKEN only" || fail "secrets passed to the Apple runs"

# The Apple build keeps the same SDK and workload set as every other platform job.
pins() { grep -ohE 'DOTNET_VERSION: "[^"]+"|--version [0-9.]+' "$@" | sort -u; }
[[ -n "$(pins "${WF}/apple-build.yml")" && "$(pins "${WF}/apple-build.yml")" == "$(pins "${WF}/ci.yml")" ]] \
  && pass "apple-build.yml pins the same SDK and workload set as ci.yml" || fail "pins differ: $(pins "${WF}/apple-build.yml") / $(pins "${WF}/ci.yml")"

# --- e2e: the step as the workflow runs it ----------------------------------------
step="$(sed -n '/name: Cancel this run if the build has not started/,/^  build:/p' <<< "${reusable}")"
command="$(sed -n 's/^        run: //p' <<< "${step}")"
job_name="$(sed -n 's/^          JOB_NAME: //p' <<< "${step}")"
limit="$(sed -n 's/^          LIMIT_SECONDS: "\(.*\)"$/\1/p' <<< "${step}")"
[[ "${limit}" == "60" ]] && pass "the workflow's limit is one minute" || fail "limit ${limit}"
# The watched name is the build job's own name.
grep -qF "    name: ${job_name}" <<< "$(sed -n '/^  build:/,/runs-on:/p' <<< "${reusable}")" \
  && pass "the guard watches the build job by its name" || fail "job name ${job_name}"

printf 'queued\t%s\n' "$(ago 61)" > "${ROOT}/states"; : > "${ROOT}/calls"
(cd "${REPO_ROOT}" && PATH="${ROOT}/bin:${PATH}" GITHUB_REPOSITORY=o/r GITHUB_RUN_ID=42 \
  JOB_NAME="${job_name/'${{ inputs.label }}'/macOS}" LIMIT_SECONDS="${limit}" bash -c "${command}" > "${ROOT}/out" 2>&1)
[[ $? -eq 0 && $(cancels) -eq 1 ]] && pass "the workflow step cancels a build still queued after a minute" || fail "step: $(cat "${ROOT}/out")"

echo
if [[ ${failures} -eq 0 ]]; then echo "all passed"; else echo "${failures} failed"; exit 1; fi

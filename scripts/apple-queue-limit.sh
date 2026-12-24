#!/usr/bin/env bash
# Cancel an Apple build whose job is still waiting for a runner after a time limit
# (Client#310). The limit is on the wait, never on the build: a job that has started
# is left alone. GitHub cancels a whole run, not a job, so each Apple platform has its
# own workflow and this only ever cancels the run it is part of.
#
# Env
#   GITHUB_REPOSITORY, GITHUB_RUN_ID, GITHUB_RUN_ATTEMPT, GH_TOKEN (actions: write)
#   JOB_NAME        name of the job being watched, e.g. "Build iOS"
#   LIMIT_SECONDS   longest wait for a runner (default 60)
#   POLL_SECONDS    pause between looks (default 5)
#
# Always exits 0: when the job cannot be read, nothing is cancelled.
set -uo pipefail

REPO="${GITHUB_REPOSITORY:?}"
RUN_ID="${GITHUB_RUN_ID:?}"
ATTEMPT="${GITHUB_RUN_ATTEMPT:-1}"
export JOB_NAME="${JOB_NAME:?}"
LIMIT="${LIMIT_SECONDS:-60}"
POLL="${POLL_SECONDS:-5}"

began="$(date +%s)"

while true; do
  # A job of a called workflow is listed as "<caller job> / <job name>".
  line="$(gh api "repos/${REPO}/actions/runs/${RUN_ID}/attempts/${ATTEMPT}/jobs?per_page=100" \
    --jq '.jobs[] | select(.name == env.JOB_NAME or (.name | endswith(" / " + env.JOB_NAME))) | [.status, (.created_at // "")] | @tsv' \
    2>/dev/null | head -n 1)" || line=""
  IFS=$'\t' read -r status created <<< "${line}"
  now="$(date +%s)"

  case "${status}" in
    in_progress|completed)
      echo "${JOB_NAME} has started (${status}): leaving it alone."
      exit 0 ;;
    queued|waiting|pending|requested)
      queued_at="$(date -d "${created}" +%s 2>/dev/null)" || queued_at="${began}"
      [[ -n "${created}" ]] || queued_at="${began}"
      if (( now - queued_at >= LIMIT )); then
        echo "::notice title=${JOB_NAME} cancelled::No runner after $(( now - queued_at ))s (limit ${LIMIT}s). Apple builds are not required."
        gh api -X POST "repos/${REPO}/actions/runs/${RUN_ID}/cancel" >/dev/null \
          || echo "::warning::Could not cancel the run; ${JOB_NAME} stays queued."
        exit 0
      fi ;;
    *)
      if (( now - began >= LIMIT * 3 )); then
        echo "::warning::Could not read ${JOB_NAME}; nothing cancelled."
        exit 0
      fi ;;
  esac

  sleep "${POLL}"
done

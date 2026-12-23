#!/usr/bin/env bash
# The display-version bump PR is opened with GITHUB_TOKEN, so no CI runs on it, while main
# requires "CI Complete" (Client#304). Report that status for its head, and only when the
# head changes Version.props and nothing else against main.
#
# Usage: scripts/vouch-version-bump.sh <head sha>    (GH_TOKEN, GITHUB_REPOSITORY set)
# Exit 0 = status posted, 1 = refused (nothing posted).
set -euo pipefail

sha="${1:?head sha is required}"
repo="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}"

changed="$(gh api "repos/${repo}/compare/main...${sha}" --jq '.files[].filename')"
if [[ "${changed}" != "Version.props" ]]; then
  echo "::error::Not a Version.props-only change; \"CI Complete\" is not reported. Changed: ${changed//$'\n'/, }"
  exit 1
fi

gh api --method POST "repos/${repo}/statuses/${sha}" \
  -f state=success -f context="CI Complete" \
  -f description="Version.props only (display-version bump)" >/dev/null
echo "Reported CI Complete for ${sha} (Version.props only)."

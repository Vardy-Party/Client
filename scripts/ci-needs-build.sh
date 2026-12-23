#!/usr/bin/env bash
# Does a change need the build and tests (Client#304)? Changed paths on stdin, one per line.
# The rule is by exclusion: build unless EVERY file is documentation; anything unknown builds.
# Used by ci.yml ("Resolve CI Flags") and update-open-prs-from-main.sh, so they cannot differ.
#
# Sourced: defines ci_needs_build (exit 0 = build, 1 = documentation only).
# Run:     prints build=true or build=false.

ci_needs_build() {
  # Reads to the end before answering: returning early would give the writer SIGPIPE.
  local f seen=0 build=0
  while IFS= read -r f || [[ -n "${f}" ]]; do
    [[ -z "${f}" ]] && continue
    seen=1
    case "${f}" in
      # Under tests/ anything can be a fixture, Markdown included.
      tests/*) build=1 ;;
      # Documentation that the tests or the packaging read.
      docs/protocol/*|docs/PROBE_SCHEDULING_RULES.md|docs/WINDOWS_INSTALL.md) build=1 ;;
      # Documentation.
      docs/*|*.md) ;;
      *) build=1 ;;
    esac
  done
  # Nothing listed: unknown, so build.
  (( seen && ! build )) && return 1
  return 0
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  if ci_needs_build; then echo "build=true"; else echo "build=false"; fi
fi

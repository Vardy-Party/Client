#!/usr/bin/env bash
# Writes libvlc's plugin cache (plugins.dat) into a primed snap (Client#262). The snap stages
# the plugins with stage-packages, which runs no dpkg triggers, and the installed snap is
# read-only, so without this every start opens all ~375 plugins.
#
# The cache only makes start-up faster, so nothing here fails a build: it warns and exits 0.
#
# Usage: snap-vlc-cache.sh <prime directory> [multiarch triplet]
# VLC_CACHE_GEN overrides the generator (tests).
set -uo pipefail

PRIME="${1:?usage: snap-vlc-cache.sh <prime directory> [triplet]}"
TRIPLET="${2:-$(dpkg-architecture -qDEB_HOST_MULTIARCH)}"
GEN="${VLC_CACHE_GEN:-/usr/lib/${TRIPLET}/vlc/vlc-cache-gen}"
LIBDIR="${PRIME}/usr/lib/${TRIPLET}"
PLUGINS="${LIBDIR}/vlc/plugins"

if [[ ! -x "${GEN}" || ! -d "${PLUGINS}" ]]; then
  echo "::warning::libvlc plugin cache not generated: missing generator (${GEN}) or plugin directory (${PLUGINS})"
  exit 0
fi

echo "libvlc-bin on the build host: $(dpkg-query -W -f='${Version}' libvlc-bin 2>/dev/null || echo unknown)"
if ! LD_LIBRARY_PATH="${LIBDIR}:${PRIME}/usr/lib:${PRIME}/lib/${TRIPLET}" "${GEN}" "${PLUGINS}"; then
  echo "::warning::vlc-cache-gen failed; the snap ships without plugins.dat"
elif [[ -s "${PLUGINS}/plugins.dat" ]]; then
  echo "libvlc plugin cache written: ${PLUGINS}/plugins.dat"
else
  echo "::warning::vlc-cache-gen wrote no plugins.dat"
fi
exit 0

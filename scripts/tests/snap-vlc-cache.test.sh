#!/usr/bin/env bash
# Tests for scripts/snap-vlc-cache.sh and the snap jobs in cd.yml (Client#262), with a stub
# generator. unit = what the script does with a good, missing or failing generator;
# business rule = both snap builds make and check the cache, and it never fails a release;
# e2e = the override-prime of each snap job exactly as cd.yml writes it.
set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SCRIPT="${REPO_ROOT}/scripts/snap-vlc-cache.sh"
CD="${REPO_ROOT}/.github/workflows/cd.yml"
ROOT="$(mktemp -d)"
trap 'rm -rf "${ROOT}"' EXIT

failures=0
pass() { echo "ok:   $1"; }
fail() { echo "FAIL: $1"; failures=$((failures+1)); }
check() { local name="$1"; shift; if "$@"; then pass "${name}"; else fail "${name}"; fi; }

# The stub writes plugins.dat where it is told and records the library path it was given.
cat > "${ROOT}/gen" <<EOF
#!/usr/bin/env bash
printf '%s\n' "\${LD_LIBRARY_PATH}" > "${ROOT}/ld"
echo cache > "\$1/plugins.dat"
EOF
printf '#!/usr/bin/env bash\nexit 1\n' > "${ROOT}/gen-fails"
chmod +x "${ROOT}/gen" "${ROOT}/gen-fails"

prime() { # <name> <triplet> ; a primed tree with a plugin directory
  mkdir -p "${ROOT}/$1/usr/lib/$2/vlc/plugins"
  echo "${ROOT}/$1"
}

run() { # <generator> <prime> <triplet> ; output in ${ROOT}/out, exit status in ${status}
  VLC_CACHE_GEN="$1" bash "${SCRIPT}" "$2" "$3" > "${ROOT}/out" 2>&1; status=$?
}

# ---- unit
T=x86_64-linux-gnu
P="$(prime good "${T}")"
run "${ROOT}/gen" "${P}" "${T}"
check "a good generator writes plugins.dat into the primed plugin directory" test -s "${P}/usr/lib/${T}/vlc/plugins/plugins.dat"
check "it loads the staged libraries, not the build host's" grep -qx "${P}/usr/lib/${T}:${P}/usr/lib:${P}/lib/${T}" "${ROOT}/ld"

run "${ROOT}/absent" "${P}" "${T}"
check "a missing generator succeeds" test "${status}" -eq 0
check "  with a warning" grep -q '::warning::libvlc plugin cache not generated' "${ROOT}/out"

mkdir -p "${ROOT}/bare"
run "${ROOT}/gen" "${ROOT}/bare" "${T}"
check "a missing plugin directory succeeds" test "${status}" -eq 0
check "  with a warning" grep -q '::warning::libvlc plugin cache not generated' "${ROOT}/out"

P="$(prime failing "${T}")"
run "${ROOT}/gen-fails" "${P}" "${T}"
check "a failing generator succeeds" test "${status}" -eq 0
check "  with a warning" grep -q '::warning::vlc-cache-gen failed' "${ROOT}/out"

# ---- business rule
count() { tr -d '\r' < "${CD}" | grep -c -- "$1"; }
check "both snap builds have the cache part" test "$(count '^            vlc-plugin-cache:$')" -eq 2
check "both run it after the app part" test "$(count '^              after: \[app\]$')" -eq 2
check "both check the built snap for plugins.dat" test "$(count "grep -q 'vlc/plugins/plugins.dat")" -eq 2
check "that check only warns" test "$(count '::warning::The .* snap has no libvlc plugins.dat')" -eq 2

# An edit once cut the file's last line to "shell: bas", which only a release would have found.
check "every step shell in cd.yml is a real one" \
  test -z "$(tr -d '\r' < "${CD}" | grep -E '^ +shell:' | grep -vE 'shell: (bash|pwsh|powershell)$')"
# ---- e2e: each job's override-prime, as written
mkdir -p "${ROOT}/bin"
printf '#!/usr/bin/env bash\necho "$*" >> "%s/craftctl"\n' "${ROOT}" > "${ROOT}/bin/craftctl"
printf '#!/usr/bin/env bash\necho "${STUB_TRIPLET}"\n' > "${ROOT}/bin/dpkg-architecture"
chmod +x "${ROOT}/bin/craftctl" "${ROOT}/bin/dpkg-architecture"

override() { # <n> ; the nth override-prime block of cd.yml, unindented
  tr -d '\r' < "${CD}" | awk -v want="$1" '
    /^              override-prime: \|$/ { n++; take = (n == want); next }
    take && /^                / { print substr($0, 17); next }
    { take = 0 }'
}

n=0
for t in x86_64-linux-gnu aarch64-linux-gnu; do
  n=$((n+1))
  P="$(prime "e2e-${n}" "${t}")"
  override "${n}" > "${ROOT}/override.sh"
  : > "${ROOT}/craftctl"
  PATH="${ROOT}/bin:${PATH}" STUB_TRIPLET="${t}" VLC_CACHE_GEN="${ROOT}/gen" \
    CRAFT_PROJECT_DIR="${REPO_ROOT}" CRAFT_PRIME="${P}" bash -e "${ROOT}/override.sh" > "${ROOT}/out" 2>&1; status=$?
  check "${t}: the override-prime succeeds" test "${status}" -eq 0
  check "${t}: it still primes as usual" grep -qx default "${ROOT}/craftctl"
  check "${t}: the primed snap has plugins.dat" test -s "${P}/usr/lib/${t}/vlc/plugins/plugins.dat"
done

echo
if [[ "${failures}" -gt 0 ]]; then echo "${failures} failure(s)"; exit 1; fi
echo "all passed"

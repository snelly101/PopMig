#!/usr/bin/env bash
# SnelsonServer MailBridge - Linux/macOS/CI build.
#
# Restores (locked mode), builds, tests and publishes the same self-contained layout as
# scripts/build.ps1 into artifacts/publish/win-x64, WITHOUT the MSI: the MSI needs WiX, which
# needs Windows. Use scripts/build.ps1 on a Windows build agent for the release build.
#
# Usage: scripts/build.sh [options]
#   -c, --configuration <name>   Build configuration (default: Release)
#   -v, --version <x.y.z>        Version to stamp (default: <Version> in Directory.Build.props)
#       --skip-tests             Do not run the tests
#       --skip-publish           Stop after restore/build/test (no publish layout)
#   -h, --help                   Show this help
#
# Exit codes: 0 success; 1 build, test or publish failure; 2 invalid arguments or missing prerequisite.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
PROJECT_LIST="${SCRIPT_DIR}/publish-projects.txt"

CONFIGURATION="Release"
VERSION=""
SKIP_TESTS=0
SKIP_PUBLISH=0

log()  { printf '\n==> %s\n' "$*"; }
note() { printf '    %s\n' "$*"; }
fail() { printf '\nERROR: %s\n' "$1" >&2; exit "${2:-1}"; }

usage() { sed -n '2,16p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    -c|--configuration) [[ $# -ge 2 ]] || fail "$1 needs a value." 2; CONFIGURATION="$2"; shift 2 ;;
    -v|--version)       [[ $# -ge 2 ]] || fail "$1 needs a value." 2; VERSION="$2"; shift 2 ;;
    --skip-tests)       SKIP_TESTS=1; shift ;;
    --skip-publish)     SKIP_PUBLISH=1; shift ;;
    -h|--help)          usage; exit 0 ;;
    *)                  fail "Unknown argument: $1 (try --help)." 2 ;;
  esac
done

# ---------------------------------------------------------------- prerequisites
if ! command -v dotnet >/dev/null 2>&1; then
  if [[ -n "${DOTNET_ROOT:-}" && -x "${DOTNET_ROOT}/dotnet" ]]; then
    PATH="${DOTNET_ROOT}:${PATH}"
  else
    fail "The .NET SDK ('dotnet') was not found on PATH (global.json pins the version). Install it or set DOTNET_ROOT." 2
  fi
fi

cd "${REPO_ROOT}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

if [[ -z "${VERSION}" ]]; then
  [[ -f Directory.Build.props ]] || fail "Directory.Build.props not found in ${REPO_ROOT}; pass --version." 2
  VERSION="$(sed -n 's:.*<Version>\([^<]*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)"
  [[ -n "${VERSION}" ]] || fail "No <Version> element found in Directory.Build.props; pass --version." 2
fi
[[ "${VERSION}" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] \
  || fail "Version '${VERSION}' is not of the form major.minor.build (Windows Installer requires three numeric fields)." 2

PUBLISH_ROOT="${REPO_ROOT}/artifacts/publish/win-x64"
SYMBOLS_ROOT="${REPO_ROOT}/artifacts/symbols"

# ---------------------------------------------------------------- project lists
# Publish entries come from scripts/publish-projects.txt (the single list shared with build.ps1).
PUBLISH_PROJECTS=(); PUBLISH_RIDS=(); PUBLISH_SUBDIRS=()
[[ -f "${PROJECT_LIST}" ]] || fail "Project list not found: ${PROJECT_LIST}" 2
while IFS='|' read -r proj rid subdir || [[ -n "${proj}" ]]; do
  proj="$(printf '%s' "${proj}" | tr -d '[:space:]')"
  [[ -z "${proj}" || "${proj}" == \#* ]] && continue
  rid="$(printf '%s' "${rid:-}" | tr -d '[:space:]')"
  subdir="$(printf '%s' "${subdir:-}" | tr -d '[:space:]')"
  [[ -n "${rid}" && -n "${subdir}" ]] || fail "Malformed line in ${PROJECT_LIST}: '${proj}' (expected: project | rid | sub-directory)." 2
  PUBLISH_PROJECTS+=("${proj}"); PUBLISH_RIDS+=("${rid}"); PUBLISH_SUBDIRS+=("${subdir}")
done < "${PROJECT_LIST}"
[[ ${#PUBLISH_PROJECTS[@]} -gt 0 ]] || fail "No publish entries found in ${PROJECT_LIST}." 2

# Fail fast (before spending minutes on restore/build) when a listed project is missing.
if [[ ${SKIP_PUBLISH} -eq 0 ]]; then
  missing=()
  for proj in "${PUBLISH_PROJECTS[@]}"; do
    [[ -f "${REPO_ROOT}/${proj}" ]] || missing+=("${proj}")
  done
  if [[ ${#missing[@]} -gt 0 ]]; then
    printf '\nERROR: project(s) listed in scripts/publish-projects.txt do not exist:\n' >&2
    printf '         %s\n' $(printf '%s\n' "${missing[@]}" | sort -u) >&2
    printf '       Create them, correct the list, or pass --skip-publish to run restore/build/test only.\n' >&2
    exit 2
  fi
fi

# Everything under src/ and tests/ is restored and built (there is no solution file by design).
ALL_PROJECTS=()
while IFS= read -r p; do ALL_PROJECTS+=("${p}"); done \
  < <(find src tests -name '*.csproj' -not -path '*/bin/*' -not -path '*/obj/*' 2>/dev/null | LC_ALL=C sort)
[[ ${#ALL_PROJECTS[@]} -gt 0 ]] || fail "No .csproj files found under src/ or tests/." 2

TEST_PROJECTS=()
while IFS= read -r p; do
  # A test project is one that references the test SDK; helper libraries under tests/ are only built.
  if grep -q 'Microsoft\.NET\.Test\.Sdk' "${p}"; then TEST_PROJECTS+=("${p}"); fi
done < <(find tests -name '*.csproj' -not -path '*/bin/*' -not -path '*/obj/*' 2>/dev/null | LC_ALL=C sort)

log "SnelsonServer MailBridge build (no MSI)"
note "Repository:     ${REPO_ROOT}"
note "Version:        ${VERSION}"
note "Configuration:  ${CONFIGURATION}"
note ".NET SDK:       $(dotnet --version)"
note "Projects:       ${#ALL_PROJECTS[@]} to build, ${#TEST_PROJECTS[@]} test project(s), ${#PUBLISH_PROJECTS[@]} publish entr(y/ies)"

# ---------------------------------------------------------------- restore / build / test
log "Restore (locked mode)"
for p in "${ALL_PROJECTS[@]}"; do
  note "restore ${p}"
  dotnet restore "${p}" --locked-mode --verbosity quiet || fail "Restore failed for ${p}. If a dependency changed on purpose, regenerate packages.lock.json and commit it."
done

log "Build (${CONFIGURATION})"
for p in "${ALL_PROJECTS[@]}"; do
  note "build ${p}"
  dotnet build "${p}" -c "${CONFIGURATION}" --no-restore --verbosity quiet -p:Version="${VERSION}" || fail "Build failed for ${p}."
done

if [[ ${SKIP_TESTS} -eq 1 ]]; then
  log "Tests SKIPPED (--skip-tests)"
elif [[ ${#TEST_PROJECTS[@]} -eq 0 ]]; then
  fail "No test projects found under tests/ (pass --skip-tests to build without tests)."
else
  log "Test"
  for p in "${TEST_PROJECTS[@]}"; do
    note "test ${p}"
    dotnet test "${p}" -c "${CONFIGURATION}" --no-build --verbosity quiet -p:Version="${VERSION}" || fail "Tests failed in ${p}."
  done
fi

if [[ ${SKIP_PUBLISH} -eq 1 ]]; then
  log "Publish SKIPPED (--skip-publish). Restore, build and test completed."
  exit 0
fi

# ---------------------------------------------------------------- publish
log "Publish self-contained layout to ${PUBLISH_ROOT}"
rm -rf "${PUBLISH_ROOT}" "${SYMBOLS_ROOT}"
mkdir -p "${PUBLISH_ROOT}" "${SYMBOLS_ROOT}"
for i in "${!PUBLISH_PROJECTS[@]}"; do
  proj="${PUBLISH_PROJECTS[$i]}"; rid="${PUBLISH_RIDS[$i]}"; subdir="${PUBLISH_SUBDIRS[$i]}"
  out="${PUBLISH_ROOT}"
  [[ "${subdir}" == "." ]] || out="${PUBLISH_ROOT}/${subdir}"
  note "publish ${proj} (${rid}) -> ${out#"${REPO_ROOT}/"}"
  # The publish restores for the runtime identifier; it stays in locked mode, so every project's
  # packages.lock.json must already cover the runtime (RuntimeIdentifiers in the project file).
  dotnet publish "${proj}" -c "${CONFIGURATION}" -r "${rid}" --self-contained true \
    -p:Version="${VERSION}" -p:RestoreLockedMode=true -p:PublishSingleFile=false \
    --verbosity quiet -o "${out}" || fail "Publish failed for ${proj} (${rid})."
done

# Debug symbols are kept out of the installed layout.
while IFS= read -r pdb; do
  rel="${pdb#"${PUBLISH_ROOT}/"}"
  mkdir -p "${SYMBOLS_ROOT}/$(dirname "${rel}")"
  mv "${pdb}" "${SYMBOLS_ROOT}/${rel}"
done < <(find "${PUBLISH_ROOT}" -name '*.pdb')

log "Copy licences and documentation"
mkdir -p "${PUBLISH_ROOT}/licences" "${PUBLISH_ROOT}/docs"
[[ -f docs/third-party-licences.md ]] || fail "docs/third-party-licences.md is missing; it must ship in licences/."
cp docs/third-party-licences.md "${PUBLISH_ROOT}/licences/"
# The full licence texts of the bundled third-party components (docs/third-party/) ship next to the list.
[[ -d docs/third-party ]] || fail "docs/third-party/ is missing; the licence texts of the bundled components must ship in licences/."
find docs/third-party -maxdepth 1 -type f -name '*.txt' -exec cp {} "${PUBLISH_ROOT}/licences/" \;
for f in LICENSE LICENSE.txt LICENSE.md LICENCE LICENCE.txt LICENCE.md THIRD-PARTY-NOTICES.txt THIRD-PARTY-NOTICES.md; do
  if [[ -f "${f}" ]]; then cp "${f}" "${PUBLISH_ROOT}/licences/"; fi
done
find docs -maxdepth 1 -name '*.md' -exec cp {} "${PUBLISH_ROOT}/docs/" \;

# Every licence text that docs/third-party-licences.md names must really be in the layout.
LICENCE_TEXTS=()
while IFS= read -r name; do LICENCE_TEXTS+=("${name}"); done \
  < <(grep -oE '[A-Za-z0-9.]+(-[A-Za-z0-9.]+)*-(LICENSE|THIRD-PARTY-NOTICES|PUBLIC-DOMAIN)\.txt' docs/third-party-licences.md | LC_ALL=C sort -u)
[[ ${#LICENCE_TEXTS[@]} -gt 0 ]] || fail "docs/third-party-licences.md names no licence text (expected names such as XstReader-LICENSE.txt)."
for name in "${LICENCE_TEXTS[@]}"; do
  [[ -s "${PUBLISH_ROOT}/licences/${name}" ]] \
    || fail "docs/third-party-licences.md names ${name}, but docs/third-party/${name} does not exist. Add the licence text or correct the list."
done
note "${#LICENCE_TEXTS[@]} licence text(s) copied to licences/"

log "Verify layout"
for required in MailBridge.exe MailBridge.UI.exe MailBridge.Agent.exe \
                OutlookHelper/x64/MailBridge.OutlookHelper.exe OutlookHelper/x86/MailBridge.OutlookHelper.exe \
                licences/third-party-licences.md licences/XstReader-LICENSE.txt licences/dotnet-runtime-LICENSE.txt; do
  [[ -f "${PUBLISH_ROOT}/${required}" ]] || fail "Expected file missing from the publish layout: ${required}"
  note "ok  ${required}"
done

log "Checksums"
( cd "${PUBLISH_ROOT}" && find . -type f ! -name 'SHA256SUMS.txt' -print0 | LC_ALL=C sort -z \
    | if command -v sha256sum >/dev/null 2>&1; then xargs -0 sha256sum; else xargs -0 shasum -a 256; fi ) \
  > "${REPO_ROOT}/artifacts/publish/SHA256SUMS-win-x64.txt"
note "artifacts/publish/SHA256SUMS-win-x64.txt"

log "Done"
note "Publish layout: ${PUBLISH_ROOT}"
note "NOTE: no MSI was built. The MSI requires Windows (WiX Toolset 7): run scripts\\build.ps1 on a"
note "      Windows build agent to produce artifacts/installer/*.msi, signatures and the build manifest."

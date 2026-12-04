#!/usr/bin/env bash
#
# Builds NotPad for Linux.
#
# Always produces:
#   artifacts/linux-x64/NotPad                       a self-contained single-file binary
#   artifacts/notpad-<version>-linux-x64.tar.gz      binary + .desktop + icon + install.sh
#
# Produces when dpkg-deb is available:
#   artifacts/notpad_<version>_amd64.deb
#
# A missing dpkg-deb is NOT a build failure. The cross-RID publish works from any host, but
# assembling a .deb needs Debian's own tooling, and the .tar.gz is a fallback that installs
# everywhere. Faking a .deb would be worse than not shipping one.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
ARTIFACTS="${REPO_ROOT}/artifacts"
PUBLISH_DIR="${ARTIFACTS}/linux-x64"
ASSETS_DIR="${REPO_ROOT}/src/NotPad/Assets"
LINUX_DIR="${SCRIPT_DIR}/linux"

SKIP_TESTS=0
VERSION=""

while [ $# -gt 0 ]; do
    case "$1" in
        --skip-tests) SKIP_TESTS=1; shift ;;
        --version) VERSION="${2:-}"; shift 2 ;;
        -h|--help)
            echo "Usage: $0 [--version X.Y.Z] [--skip-tests]"
            exit 0
            ;;
        *)
            echo "Unknown argument: $1" >&2
            exit 1
            ;;
    esac
done

step() {
    echo ""
    echo "==> $1"
}

if [ -z "${VERSION}" ]; then
    VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "${REPO_ROOT}/Directory.Build.props" | head -n 1)"
fi

if [ -z "${VERSION}" ]; then
    echo "Could not determine the version. Pass --version X.Y.Z." >&2
    exit 1
fi

echo "NotPad ${VERSION} - Linux build"
echo "Repository: ${REPO_ROOT}"

cd "${REPO_ROOT}"

step "Generating icons"
dotnet run --project tools/IconGen -c Release -- "${ASSETS_DIR}"

for required in notpad.ico notpad.png; do
    if [ ! -f "${ASSETS_DIR}/${required}" ]; then
        echo "IconGen did not produce ${required}." >&2
        exit 1
    fi
done

step "Building the solution"
dotnet build NotPad.sln -c Release

if [ "${SKIP_TESTS}" -eq 1 ]; then
    echo "Skipping tests (--skip-tests)."
else
    step "Running tests"
    dotnet test tests/NotPad.Tests -c Release --no-build
fi

step "Publishing linux-x64 (self-contained, single file)"
rm -rf "${PUBLISH_DIR}"
dotnet publish src/NotPad -c Release -r linux-x64 --self-contained true -p:Version="${VERSION}" -o "${PUBLISH_DIR}"

BINARY="${PUBLISH_DIR}/NotPad"
if [ ! -f "${BINARY}" ]; then
    echo "The publish did not produce ${BINARY}." >&2
    exit 1
fi

# Required. A publish produced on Windows carries no executable bit, and a package built from it
# would install a binary nobody can run.
chmod 755 "${BINARY}"

BINARY_MB="$(( $(stat -c %s "${BINARY}" 2>/dev/null || stat -f %z "${BINARY}") / 1048576 ))"
echo "Published ${BINARY} (${BINARY_MB} MB)"

# The static build has x11grab and libx264 and needs no system library at all. It has no
# PulseAudio input, which the application works around through ALSA; the distribution's ffmpeg,
# when installed, is preferred at run time for that reason. Everything else records with this one.
step "Bundling ffmpeg (static)"
FFMPEG_CACHE="${REPO_ROOT}/build/cache/ffmpeg-linux"
FFMPEG_ARCHIVE="${FFMPEG_CACHE}/ffmpeg-release-amd64-static.tar.xz"
FFMPEG_URL="https://johnvansickle.com/ffmpeg/releases/ffmpeg-release-amd64-static.tar.xz"
mkdir -p "${FFMPEG_CACHE}"
if [ ! -f "${FFMPEG_ARCHIVE}" ]; then
    echo "Downloading ${FFMPEG_URL}"
    curl -fsSL -o "${FFMPEG_ARCHIVE}" "${FFMPEG_URL}"
fi

FFMPEG_EXTRACT="${FFMPEG_CACHE}/extract"
rm -rf "${FFMPEG_EXTRACT}"
mkdir -p "${FFMPEG_EXTRACT}"
tar -xJf "${FFMPEG_ARCHIVE}" -C "${FFMPEG_EXTRACT}"
FFMPEG_BIN="$(find "${FFMPEG_EXTRACT}" -type f -name ffmpeg | head -n 1)"
if [ -z "${FFMPEG_BIN}" ]; then
    echo "The ffmpeg archive did not contain an ffmpeg binary." >&2
    exit 1
fi

FFMPEG_STAGE="${PUBLISH_DIR}/ffmpeg"
mkdir -p "${FFMPEG_STAGE}"
cp "${FFMPEG_BIN}" "${FFMPEG_STAGE}/ffmpeg"
chmod 755 "${FFMPEG_STAGE}/ffmpeg"
FFMPEG_LICENSE="$(find "${FFMPEG_EXTRACT}" -maxdepth 2 -type f -name 'GPLv3.txt' | head -n 1)"
if [ -n "${FFMPEG_LICENSE}" ]; then
    cp "${FFMPEG_LICENSE}" "${FFMPEG_STAGE}/LICENSE-ffmpeg.txt"
fi
echo "Bundled $("${FFMPEG_STAGE}/ffmpeg" -version 2>/dev/null | head -n 1 || echo 'ffmpeg (not runnable on this host)')"

step "Building the tar.gz"
STAGE="$(mktemp -d)"
trap 'rm -rf "${STAGE}"' EXIT

TAR_ROOT="${STAGE}/notpad-${VERSION}"
mkdir -p "${TAR_ROOT}"

cp "${BINARY}" "${TAR_ROOT}/NotPad"
chmod 755 "${TAR_ROOT}/NotPad"
mkdir -p "${TAR_ROOT}/ffmpeg"
cp "${FFMPEG_STAGE}/ffmpeg" "${TAR_ROOT}/ffmpeg/ffmpeg"
chmod 755 "${TAR_ROOT}/ffmpeg/ffmpeg"
[ -f "${FFMPEG_STAGE}/LICENSE-ffmpeg.txt" ] && cp "${FFMPEG_STAGE}/LICENSE-ffmpeg.txt" "${TAR_ROOT}/ffmpeg/LICENSE-ffmpeg.txt"
cp "${SCRIPT_DIR}/installer/THIRD-PARTY-NOTICES.txt" "${TAR_ROOT}/THIRD-PARTY-NOTICES.txt"
cp "${LINUX_DIR}/notpad.desktop" "${TAR_ROOT}/notpad.desktop"
cp "${ASSETS_DIR}/notpad.png" "${TAR_ROOT}/notpad.png"
cp "${SCRIPT_DIR}/installer/LICENSE.txt" "${TAR_ROOT}/LICENSE.txt"

cat > "${TAR_ROOT}/install.sh" <<'INSTALLER'
#!/usr/bin/env bash
# Installs NotPad from this archive.
#
# Run as root for a system-wide install under /opt, or as a normal user for a per-user install
# under ~/.local. Uninstalling never touches your notes: they live in
# $XDG_DATA_HOME/notpad (or ~/.local/share/notpad) and only the application deletes them.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if [ "$(id -u)" -eq 0 ]; then
    BIN_DIR="/opt/notpad"
    LINK_DIR="/usr/local/bin"
    DESKTOP_DIR="/usr/share/applications"
    ICON_DIR="/usr/share/icons/hicolor/256x256/apps"
else
    BIN_DIR="${HOME}/.local/share/notpad-app"
    LINK_DIR="${HOME}/.local/bin"
    DESKTOP_DIR="${HOME}/.local/share/applications"
    ICON_DIR="${HOME}/.local/share/icons/hicolor/256x256/apps"
fi

mkdir -p "${BIN_DIR}" "${LINK_DIR}" "${DESKTOP_DIR}" "${ICON_DIR}"

# The MCP server is no longer shipped; an install over a build that had it must not leave it runnable.
rm -rf "${BIN_DIR}/mcp"

install -m 755 "${HERE}/NotPad" "${BIN_DIR}/NotPad"
install -m 644 "${HERE}/notpad.png" "${ICON_DIR}/notpad.png"

# The bundled ffmpeg: screen recording works without anything else installed.
if [ -f "${HERE}/ffmpeg/ffmpeg" ]; then
    mkdir -p "${BIN_DIR}/ffmpeg"
    install -m 755 "${HERE}/ffmpeg/ffmpeg" "${BIN_DIR}/ffmpeg/ffmpeg"
    [ -f "${HERE}/ffmpeg/LICENSE-ffmpeg.txt" ] && install -m 644 "${HERE}/ffmpeg/LICENSE-ffmpeg.txt" "${BIN_DIR}/ffmpeg/LICENSE-ffmpeg.txt"
fi
[ -f "${HERE}/THIRD-PARTY-NOTICES.txt" ] && install -m 644 "${HERE}/THIRD-PARTY-NOTICES.txt" "${BIN_DIR}/THIRD-PARTY-NOTICES.txt"

# The shipped .desktop points at /opt; rewrite it for a per-user install.
sed "s|Exec=/opt/notpad/NotPad|Exec=${BIN_DIR}/NotPad|" \
    "${HERE}/notpad.desktop" > "${DESKTOP_DIR}/notpad.desktop"
chmod 644 "${DESKTOP_DIR}/notpad.desktop"

ln -sf "${BIN_DIR}/NotPad" "${LINK_DIR}/notpad"

command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database -q "${DESKTOP_DIR}" || true
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -q -t -f "$(dirname "$(dirname "${ICON_DIR}")")" || true

echo "Installed to ${BIN_DIR}."
echo "Run it with: ${LINK_DIR}/notpad"
echo "Your notes will be stored in \${XDG_DATA_HOME:-\$HOME/.local/share}/notpad."

# Recordings are H.264 MP4. GStreamer players (GNOME Videos, Showtime, Totem) need gstreamer1.0-libav to play them.
if command -v gst-inspect-1.0 >/dev/null 2>&1 && ! gst-inspect-1.0 avdec_h264 >/dev/null 2>&1; then
    echo ""
    echo "To play recordings in your desktop's video player, install its H.264 decoder:"
    echo "  Debian/Ubuntu: sudo apt install gstreamer1.0-libav"
    echo "  Fedora:        sudo dnf install gstreamer1-libav"
fi
INSTALLER

chmod 755 "${TAR_ROOT}/install.sh"

mkdir -p "${ARTIFACTS}"
TARBALL="${ARTIFACTS}/notpad-${VERSION}-linux-x64.tar.gz"
rm -f "${TARBALL}"

TAR_ARGS=(--owner=0 --group=0)

if [ ! -x "${TAR_ROOT}/NotPad" ]; then
    # A Windows host cannot store a POSIX execute bit on an ELF file: chmod succeeds and changes
    # nothing, and the archive would then ship a binary that answers "Permission denied". Forcing
    # the mode for every member is blunt — the licence and the icon become executable too — but a
    # tidy archive nobody can run is the worse of the two outcomes.
    echo "note: this host cannot store a POSIX execute bit; forcing it for the archive members"
    TAR_ARGS+=(--mode='u+rwx,go+rx')
fi

tar -czf "${TARBALL}" "${TAR_ARGS[@]}" -C "${STAGE}" "notpad-${VERSION}"
echo "Wrote ${TARBALL}"

step "Building the .deb"
if ! command -v dpkg-deb >/dev/null 2>&1; then
    echo "dpkg-deb not found; skipping .deb (the .tar.gz was still produced)"
    echo ""
    echo "Done."
    echo "  Binary:  ${BINARY}"
    echo "  Tarball: ${TARBALL}"
    exit 0
fi

PKGROOT="${STAGE}/pkgroot"
mkdir -p "${PKGROOT}/DEBIAN"
mkdir -p "${PKGROOT}/opt/notpad"
mkdir -p "${PKGROOT}/usr/bin"
mkdir -p "${PKGROOT}/usr/share/applications"
mkdir -p "${PKGROOT}/usr/share/icons/hicolor/256x256/apps"
mkdir -p "${PKGROOT}/usr/share/mime/packages"
mkdir -p "${PKGROOT}/usr/share/doc/notpad"

install -m 755 "${BINARY}" "${PKGROOT}/opt/notpad/NotPad"
mkdir -p "${PKGROOT}/opt/notpad/ffmpeg"
install -m 755 "${FFMPEG_STAGE}/ffmpeg" "${PKGROOT}/opt/notpad/ffmpeg/ffmpeg"
[ -f "${FFMPEG_STAGE}/LICENSE-ffmpeg.txt" ] && install -m 644 "${FFMPEG_STAGE}/LICENSE-ffmpeg.txt" "${PKGROOT}/opt/notpad/ffmpeg/LICENSE-ffmpeg.txt"
install -m 644 "${SCRIPT_DIR}/installer/THIRD-PARTY-NOTICES.txt" "${PKGROOT}/opt/notpad/THIRD-PARTY-NOTICES.txt"
ln -sf /opt/notpad/NotPad "${PKGROOT}/usr/bin/notpad"
install -m 644 "${LINUX_DIR}/notpad.desktop" "${PKGROOT}/usr/share/applications/notpad.desktop"
install -m 644 "${ASSETS_DIR}/notpad.png" "${PKGROOT}/usr/share/icons/hicolor/256x256/apps/notpad.png"
install -m 644 "${LINUX_DIR}/notpad-mime.xml" "${PKGROOT}/usr/share/mime/packages/notpad.xml"
install -m 644 "${SCRIPT_DIR}/installer/LICENSE.txt" "${PKGROOT}/usr/share/doc/notpad/copyright"

install -m 755 "${LINUX_DIR}/postinst" "${PKGROOT}/DEBIAN/postinst"
install -m 755 "${LINUX_DIR}/prerm" "${PKGROOT}/DEBIAN/prerm"

SIZE_KB="$(du -ks "${PKGROOT}" | cut -f1)"
sed -e "s/__VERSION__/${VERSION}/" -e "s/__SIZE_KB__/${SIZE_KB}/" \
    "${LINUX_DIR}/control.template" > "${PKGROOT}/DEBIAN/control"
chmod 644 "${PKGROOT}/DEBIAN/control"

DEB="${ARTIFACTS}/notpad_${VERSION}_amd64.deb"
rm -f "${DEB}"
dpkg-deb --build --root-owner-group "${PKGROOT}" "${DEB}"

echo ""
echo "Done."
echo "  Binary:  ${BINARY}"
echo "  Tarball: ${TARBALL}"
echo "  Package: ${DEB}"

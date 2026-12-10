#!/usr/bin/env bash
# Build Sunshine.app from this checkout, sign it with an explicitly named identity and install it.
# macOS only. Nothing is chosen automatically: the signing identity must always be given, so a
# keychain holding several identities can never sign with the wrong one. No notarization.
set -euo pipefail

usage() {
  cat <<EOF
Usage: $0 -s IDENTITY [options]

  -s, --sign-identity ID  codesign identity: SHA-1 hash (preferred) or exact name; "-" signs ad hoc.
                          Env: SIGN_IDENTITY. Required.
  -d, --install-dir DIR   Where Sunshine.app goes. Env: INSTALL_DIR. Default: /Applications
  -b, --build-dir DIR     CMake build directory. Env: BUILD_DIR. Default: <repo>/cmake-build-release
  Env APP_NAME sets the installed bundle name (default: Sunshine Optimized).
  -l, --launchd-label L   Restart this per-user LaunchAgent (gui/<uid>/L) after installing.
                          Env: LAUNCHD_LABEL. Default: none, nothing is restarted.
      --skip-build        Install what is already built.
  -h, --help              Show this help.

TCC permissions (screen recording, accessibility, ...) are tied to the code signature, so sign
every build with the same identity to keep them across updates.
EOF
}

SIGN_IDENTITY="${SIGN_IDENTITY:-}"
INSTALL_DIR="${INSTALL_DIR:-/Applications}"
REPO_DIR="$(cd "$(dirname "$0")/.." && pwd)"
BUILD_DIR="${BUILD_DIR:-$REPO_DIR/cmake-build-release}"
LAUNCHD_LABEL="${LAUNCHD_LABEL:-}"
# Installed bundle name. The bundle identifier is unchanged, so macOS permissions carry over.
APP_NAME="${APP_NAME:-Sunshine Optimized}"
skip_build=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    -s|--sign-identity) SIGN_IDENTITY="$2"; shift 2 ;;
    -d|--install-dir) INSTALL_DIR="$2"; shift 2 ;;
    -b|--build-dir) BUILD_DIR="$2"; shift 2 ;;
    -l|--launchd-label) LAUNCHD_LABEL="$2"; shift 2 ;;
    --skip-build) skip_build=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown argument: $1" >&2; usage >&2; exit 2 ;;
  esac
done

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "This script only runs on macOS." >&2
  exit 1
fi
if [[ -z "$SIGN_IDENTITY" ]]; then
  echo "A signing identity is required (-s or SIGN_IDENTITY); see 'security find-identity -p codesigning'." >&2
  exit 2
fi

entitlements="$REPO_DIR/src_assets/macos/entitlements.plist"

if [[ $skip_build -eq 0 ]]; then
  if [[ ! -f "$BUILD_DIR/build.ninja" ]]; then
    # Same dependency layout as the macOS CI build: Homebrew boost links against icu4c.
    icu_formula="${ICU_FORMULA:-$(brew deps --installed boost 2>/dev/null | grep -m1 '^icu4c' || true)}"
    icu_prefix="$(brew --prefix "${icu_formula:-icu4c}")"
    openssl_prefix="$(brew --prefix "${OPENSSL_FORMULA:-openssl@3}")"
    cmake -S "$REPO_DIR" -B "$BUILD_DIR" -G Ninja \
      -DCMAKE_BUILD_TYPE=Release \
      -DBUILD_DOCS=OFF \
      -DBUILD_TESTS=OFF \
      -DICU_ROOT="$icu_prefix" \
      -DCMAKE_EXE_LINKER_FLAGS="-L$icu_prefix/lib" \
      -DOPENSSL_ROOT_DIR="$openssl_prefix" \
      -DQt6_DIR="$(brew --prefix qtbase)/lib/cmake/Qt6" \
      -DQt6Svg_DIR="$(brew --prefix qtsvg)/lib/cmake/Qt6Svg"
  fi
  cmake --build "$BUILD_DIR"
fi

# fixup_bundle compares paths as strings, so give it a canonical one (no // or /var symlink).
stage="$(mktemp -d "${TMPDIR:-/tmp}"/sunshine-install.XXXXXX)"
stage="$(cd "$stage" && pwd -P)"
trap 'rm -rf "$stage"' EXIT

# Bundles the non-system libraries into the .app (fixup_bundle) and strips old signatures.
cmake --install "$BUILD_DIR" --prefix "$stage"
app="$stage/Sunshine.app"
[[ -d "$app" ]] || { echo "Install step produced no $app" >&2; exit 1; }

sign() {
  /usr/bin/codesign --force --options runtime --timestamp=none --sign "$SIGN_IDENTITY" "$@"
}

# Nested code first, the app last.
while IFS= read -r -d '' item; do
  sign "$item"
done < <(find "$app/Contents/Frameworks" "$app/Contents/PlugIns" \( -name '*.dylib' -o -name '*.framework' \) -print0 2>/dev/null || true)
sign --entitlements "$entitlements" "$app"
/usr/bin/codesign --verify --deep --strict "$app"

mkdir -p "$INSTALL_DIR"
dest="$INSTALL_DIR/$APP_NAME.app"
# Copy next to the destination first so the swap is a rename on the same volume.
next="$INSTALL_DIR/.$APP_NAME.app.new"
rm -rf "$next"
/usr/bin/ditto "$app" "$next"
if [[ -d "$dest" ]]; then
  old="$INSTALL_DIR/.$APP_NAME.app.old"
  rm -rf "$old"
  mv "$dest" "$old"
  mv "$next" "$dest"
  rm -rf "$old"
else
  mv "$next" "$dest"
fi
echo "Installed $dest"
/usr/bin/codesign -dv "$dest" 2>&1 | grep -E '^(Identifier|Authority|TeamIdentifier|Runtime Version|CDHash)=' || true

if [[ -n "$LAUNCHD_LABEL" ]]; then
  if launchctl print "gui/$(id -u)/$LAUNCHD_LABEL" >/dev/null 2>&1; then
    launchctl kickstart -k "gui/$(id -u)/$LAUNCHD_LABEL"
    echo "Restarted gui/$(id -u)/$LAUNCHD_LABEL"
  else
    echo "LaunchAgent $LAUNCHD_LABEL is not loaded; not restarting anything." >&2
  fi
fi

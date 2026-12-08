#!/bin/sh
# Install the `pl` operator CLI on Linux, with `olve`, the shared sign-in of the Olve CLIs.
#
#   curl -fsSL https://<instance>/install.sh | sh                                                    # the instance's pl
#   curl -fsSL https://raw.githubusercontent.com/OliverVea/Olve.Pipelines/main/install.sh | sh          # the latest release
#
# Served by an instance, it installs the pl and olve that instance was deployed with
# (/download/pl-linux-x64, /download/olve-linux-x64); from the repo, the latest GitHub release.
# PL_API_URL picks an instance, PL_INSTALL_DIR the target dir.
set -e

INSTANCE="__OLVE_INSTANCE__"
RELEASES="https://github.com/OliverVea/Olve.Pipelines/releases/latest/download"
DEST="${PL_INSTALL_DIR:-$HOME/.local/bin}"

arch=$(uname -m)
case "$arch" in
  x86_64 | amd64) platform=linux-x64 ;;
  *) echo "Unsupported architecture: $arch (only linux x86_64 is published)" >&2; exit 1 ;;
esac

if [ -n "$PL_API_URL" ]; then BASE="${PL_API_URL%/}"; FROM="$BASE/download"
else
  case "$INSTANCE" in
    __OLVE*) BASE=""; FROM="$RELEASES" ;;
    *) BASE="${INSTANCE%/}"; FROM="$BASE/download" ;;
  esac
fi

mkdir -p "$DEST"
# Download next to the target and move into place, so a failed download never leaves a broken binary.
install_cli() {
  echo "Downloading $FROM/$1-$platform ..."
  curl -fsSL "$FROM/$1-$platform" -o "$DEST/$1.download" || { rm -f "$DEST/$1.download"; return 1; }
  chmod +x "$DEST/$1.download"
  mv -f "$DEST/$1.download" "$DEST/$1"
  echo "Installed $("$DEST/$1" --version 2>/dev/null || echo "$1") to $DEST/$1"
}
install_cli pl
# An instance or release from before olve was published has none: pl still works on its own login.
install_cli olve || echo "Note: $FROM has no olve yet; pl still signs in to bundled-Dex instances itself."

case ":$PATH:" in
  *":$DEST:"*) ;;
  *) echo "Note: $DEST is not on your PATH — add it, e.g. export PATH=\"$DEST:\$PATH\"" ;;
esac

echo "Next: pl login --api-url ${BASE:-https://<instance>}"

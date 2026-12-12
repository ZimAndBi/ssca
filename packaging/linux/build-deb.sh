#!/usr/bin/env bash
set -euo pipefail

VERSION="${1:?Usage: build-deb.sh <version> <amd64|arm64> <publish-dir> <out-dir>}"
ARCH="${2:?}"
PUB_DIR="${3:?}"
OUT_DIR="${4:?}"

PKG_DIR="$(mktemp -d)"
trap 'rm -rf "$PKG_DIR"' EXIT

install -d "$PKG_DIR/DEBIAN"
install -d "$PKG_DIR/opt/ember"
install -d "$PKG_DIR/usr/bin"
install -d "$PKG_DIR/usr/share/applications"
install -d "$PKG_DIR/usr/share/icons/hicolor/512x512/apps"
install -d "$PKG_DIR/usr/lib/udev/rules.d"
install -d "$PKG_DIR/usr/lib/systemd/user"

cp -a "$PUB_DIR"/. "$PKG_DIR/opt/ember/"
chmod +x "$PKG_DIR/opt/ember/Ember"
ln -s /opt/ember/Ember "$PKG_DIR/usr/bin/ember"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
install -m 644 "$SCRIPT_DIR/ember.desktop" "$PKG_DIR/usr/share/applications/ember.desktop"
if [ -f "$SCRIPT_DIR/ember.png" ]; then
    install -m 644 "$SCRIPT_DIR/ember.png" "$PKG_DIR/usr/share/icons/hicolor/512x512/apps/ember.png"
fi
install -m 644 "$SCRIPT_DIR/99-ember-turing.rules" "$PKG_DIR/usr/lib/udev/rules.d/99-ember-turing.rules"
install -m 644 "$SCRIPT_DIR/ember.service" "$PKG_DIR/usr/lib/systemd/user/ember.service"

cat > "$PKG_DIR/DEBIAN/control" <<EOF
Package: ember
Version: $VERSION
Section: utils
Priority: optional
Architecture: $ARCH
Maintainer: cybvlsky <github.com/cybvlsky/Ember>
Depends: libc6, libstdc++6, libfontconfig1, libx11-6
Recommends: fonts-inter
Description: Hardware monitor & theme studio for Turing Smart Screen 3.5"
 Animated themes, a WYSIWYG layout editor, native Linux CPU/GPU sensors,
 Claude Code usage screen, and MPRIS2 Spotify integration at up to 30 fps.
EOF

cat > "$PKG_DIR/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e
if command -v udevadm >/dev/null 2>&1; then
    udevadm control --reload-rules || true
    udevadm trigger --subsystem-match=tty || true
fi
EOF
chmod 755 "$PKG_DIR/DEBIAN/postinst"

cat > "$PKG_DIR/DEBIAN/postrm" <<'EOF'
#!/bin/sh
set -e
if command -v udevadm >/dev/null 2>&1; then
    udevadm control --reload-rules || true
fi
EOF
chmod 755 "$PKG_DIR/DEBIAN/postrm"

mkdir -p "$OUT_DIR"
dpkg-deb --build --root-owner-group "$PKG_DIR" "$OUT_DIR/ember_${VERSION}_${ARCH}.deb"

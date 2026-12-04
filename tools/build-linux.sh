#!/bin/sh
set -eu

repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
output=${1:-"$repo/artifacts/linux"}
case "$output" in /*) ;; *) output="$(pwd)/$output" ;; esac
version=${2:-0.4.0}
if ! printf '%s\n' "$version" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+$'; then
    printf '%s\n' 'Expected a numeric version such as 0.1.0.' >&2
    exit 2
fi

mkdir -p "$output"
stage=$(mktemp -d "$output/.roomy-build.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
package="$stage/package"
payload="$package/usr/lib/roomy"
mkdir -p "$package/DEBIAN" "$payload" "$package/usr/bin" "$package/usr/share/applications" \
    "$package/usr/share/icons/hicolor/192x192/apps" "$package/usr/share/doc/roomy"

dotnet publish "$repo/src/Roomy.Linux" -c Release -r linux-x64 --self-contained true \
    -p:Version="$version" -p:DebugType=None -p:DebugSymbols=false -o "$payload"

cat > "$package/usr/bin/roomy" <<'EOF'
#!/bin/sh
exec /usr/lib/roomy/Roomy.Linux --installed "$@"
EOF
chmod 755 "$package/usr/bin/roomy" "$payload/Roomy.Linux"
install -m 755 "$repo/tools/roomy-swap-linux.sh" "$payload/roomy-swap"

cat > "$package/usr/share/applications/roomy.desktop" <<'EOF'
[Desktop Entry]
Name=Roomy
Comment=Inspect directories and installed applications
Comment[ru]=Посмотреть, чем занят диск
Exec=/usr/bin/roomy
Icon=roomy
Terminal=false
Type=Application
Categories=System;Utility;
EOF
install -m 644 "$repo/site/assets/icon-192.png" "$package/usr/share/icons/hicolor/192x192/apps/roomy.png"
install -m 644 "$repo/LICENSE" "$package/usr/share/doc/roomy/copyright"

installed_size=$(du -sk "$package/usr" | cut -f1)
cat > "$package/DEBIAN/control" <<EOF
Package: roomy
Version: $version
Section: utils
Priority: optional
Architecture: amd64
Maintainer: Roomy contributors <noreply@users.noreply.github.com>
Installed-Size: $installed_size
Depends: util-linux, libc6 (>= 2.35), ca-certificates, libgcc-s1, libstdc++6, zlib1g, libssl3t64 | libssl3, libicu78 | libicu77 | libicu76 | libicu74 | libicu72 | libicu70, libgssapi-krb5-2, libbrotli1, tzdata, libfontconfig1, libfreetype6, libx11-6, libice6, libsm6, libxext6, libxrender1, libxi6, libxrandr2, libxcb1, libxkbcommon0
Recommends: xdg-utils, libnotify-bin
Suggests: sudo, x-terminal-emulator, smartmontools, e2fsprogs, memtester, pkexec, systemd
Homepage: https://github.com/LeksssGray/roomy
Description: Disk and application space analyzer
 Analyzes folders and displays installed applications and related data.
EOF

portable="$stage/Roomy-Linux-x64"
mkdir "$portable"
cp -a "$payload/." "$portable/"
rm -- "$portable/roomy-swap"
install -m 644 "$repo/LICENSE" "$portable/LICENSE"
cat > "$portable/roomy" <<'EOF'
#!/bin/sh
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
exec "$here/Roomy.Linux" "$@"
EOF
chmod 755 "$portable/roomy"

tar -C "$stage" -czf "$output/Roomy-Linux-x64.tar.gz" Roomy-Linux-x64
dpkg-deb --root-owner-group --build "$package" "$output/roomy_${version}_amd64.deb"
printf '%s\n' "$output/Roomy-Linux-x64.tar.gz" "$output/roomy_${version}_amd64.deb"

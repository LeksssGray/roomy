#!/bin/sh
set -eu

repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
output=${1:-"$repo/artifacts/macos"}
case "$output" in /*) ;; *) output="$(pwd)/$output" ;; esac
arch=${2:-$(uname -m)}
case "$arch" in
    arm64) rid=osx-arm64 ;;
    x64|x86_64) arch=x64; rid=osx-x64 ;;
    *) printf '%s\n' 'Expected arm64 or x64.' >&2; exit 2 ;;
esac
version=${3:-0.4.0}
if ! printf '%s\n' "$version" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+$'; then
    printf '%s\n' 'Expected a numeric version such as 0.3.0.' >&2
    exit 2
fi

mkdir -p "$output"
stage=$(mktemp -d "$output/.roomy-build.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
app="$stage/Roomy.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
dotnet publish "$repo/src/Roomy.Linux" -c Release -r "$rid" --self-contained true \
    -p:Version="$version" -p:DebugType=None -p:DebugSymbols=false -o "$app/Contents/MacOS"
chmod 755 "$app/Contents/MacOS/Roomy.Linux"
install -m 644 "$repo/LICENSE" "$app/Contents/Resources/LICENSE"

cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleExecutable</key><string>Roomy.Linux</string>
    <key>CFBundleIdentifier</key><string>com.krezio.roomy</string>
    <key>CFBundleName</key><string>Roomy</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
    <key>CFBundleVersion</key><string>$version</string>
    <key>CFBundleShortVersionString</key><string>$version</string>
    <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
EOF
plutil -lint "$app/Contents/Info.plist"
codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"
archive="$output/Roomy-macOS-$arch.zip"
ditto -c -k --keepParent "$app" "$archive"
printf '%s\n' "$archive"

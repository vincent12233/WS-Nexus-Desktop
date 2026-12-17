#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"

if [[ "$(uname -s)" != Darwin ]]; then
    echo "请在装有 Xcode 命令行工具的 Mac 上构建。" >&2
    exit 1
fi
case "$(uname -m)" in
    arm64) rid=osx-arm64 ;;
    x86_64) rid=osx-x64 ;;
    *) echo "无法识别 Mac 处理器。" >&2; exit 1 ;;
esac
official=false
signature=(--force --sign - --timestamp=none)
case "$*" in
    '') standalone=false ;;
    --self-contained) standalone=true ;;
    '--self-contained --official')
        standalone=true
        official=true
        [[ "${MAC_SIGN_IDENTITY:-}" == "Developer ID Application: "* ]] || {
            echo "请指定钥匙串中的 Developer ID Application 身份。" >&2; exit 1;
        }
        signature=(--force --sign "$MAC_SIGN_IDENTITY" --timestamp --options runtime)
        ;;
    *) echo "用法：./build.sh [--self-contained [--official]]" >&2; exit 1 ;;
esac

[[ -d ../ui/node_modules ]] || npm --prefix ../ui ci
npm --prefix ../ui run build

mkdir -p bin
work="$(mktemp -d "$PWD/bin/.build.XXXXXXXX")"
output="$PWD/bin/WS Nexus.app"
installed=false
cleanup() {
    if [[ "$installed" == false && -d "$work/previous.app" ]]; then
        if [[ -e "$output" ]] || ! mv "$work/previous.app" "$output"; then
            echo "未能自动恢复，原应用保留在 $work/previous.app" >&2
            return
        fi
    fi
    rm -rf "$work"
}
trap cleanup EXIT
app="$work/WS Nexus.app"
contents="$app/Contents"
assets="$contents/Resources"
mkdir -p "$contents/MacOS" "$assets"
plutil -lint Info.plist
cp Info.plist "$contents/"
mkdir "$work/WSNexus.iconset"
xcrun swift -swift-version 5 Icon/main.swift "$work/WSNexus.iconset"
iconutil -c icns -o "$assets/WSNexus.icns" "$work/WSNexus.iconset"
cp ../ui/dist/WS-Nexus.html "$assets/"
dotnet publish ../Bridge/Nexus.Bridge.csproj -c Release -r "$rid" \
    --self-contained "$standalone" -p:UseAppHost=true -p:DebugType=None -o "$assets/Bridge"
bridge="$assets/Bridge"
test -x "$bridge/Nexus.Bridge"
test -s "$bridge/libe_sqlcipher.dylib"
if [[ "$standalone" == true ]]; then
    for lib in libcoreclr libhostfxr libhostpolicy libclrjit; do test -s "$bridge/$lib.dylib"; done
fi

xcrun swiftc -swift-version 5 -O -target "$(uname -m)-apple-macosx14.0" \
    -framework AppKit -framework WebKit -framework UniformTypeIdentifiers \
    -framework ImageIO -framework UserNotifications -framework CryptoKit \
    main.swift Bridge.swift AvatarWindow.swift -o "$contents/MacOS/WSNexus"

# Sign inside out. The .NET native files are also sealed as resources by the outer app.
sign_code() {
    local path="$1" rights="${2:-}" details
    local flags=("${signature[@]}")
    if [[ -n "$rights" ]]; then flags+=(--entitlements "$rights"); fi
    codesign "${flags[@]}" "$path"
    codesign --verify --strict --all-architectures "$path"
    if [[ -n "$rights" ]]; then
        plutil -convert xml1 -o "$work/expected.plist" "$rights"
        codesign --display --xml --entitlements - "$path" 2>/dev/null | plutil -convert xml1 -o "$work/actual.plist" -
        cmp "$work/expected.plist" "$work/actual.plist"
    fi
    if $official; then
        details=$(codesign --display --verbose=4 "$path" 2>&1)
        [[ "$details" == *"Authority=$MAC_SIGN_IDENTITY"* && "$details" == *"Timestamp="* && "$details" == *"(runtime)"* ]] || {
            echo "签名身份、时间戳或强化运行时检查失败。请核对 $path" >&2; return 1;
        }
    fi
}
cpu=$(uname -m)
while IFS= read -r -d '' native; do
    [[ "$native" != "$bridge/Nexus.Bridge" && "$(file -b "$native")" == Mach-O* ]] || continue
    xcrun lipo "$native" -verify_arch "$cpu"
    sign_code "$native"
done < <(find "$bridge" -type f -print0)
xcrun lipo "$bridge/Nexus.Bridge" -verify_arch "$cpu"
sign_code "$bridge/Nexus.Bridge" Bridge.entitlements
sign_code "$app" Desktop.entitlements
codesign --verify --strict --deep "$app"

if [[ -d "$output" ]]; then mv "$output" "$work/previous.app"; fi
mv "$app" "$output"
installed=true
echo "$output"

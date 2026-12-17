#!/bin/bash
# Build on the Mac architecture being shipped. Never infer permission to notarize.
set -euo pipefail
cd "$(dirname "$0")/.."
die() { echo "$*" >&2; exit 1; }
[[ "$(uname -s)" == Darwin ]] || die "请在真实 Mac 上构建 DMG。"
case "$(uname -m)" in
    arm64) arch=arm64 ;;
    x86_64) arch=x64 ;;
    *) die "未支持的 Mac 处理器。" ;;
esac
case "$*" in
    '') official=false; identity=-; timestamp=--timestamp=none ;;
    --official)
        official=true
        identity="${MAC_SIGN_IDENTITY:-}"
        timestamp=--timestamp
        [[ "$identity" == "Developer ID Application: "* && -n "${MAC_NOTARY_PROFILE:-}" ]] ||
            die "请指定 Developer ID Application 身份及 notarytool 的钥匙串配置名。"
        security find-identity -v -p codesigning | grep -F "\"${identity}\"" >/dev/null ||
            die "登录钥匙串中没有可用的指定签名身份。"
        xcrun --find notarytool >/dev/null
        xcrun --find stapler >/dev/null
        ;;
    *) die "用法为 bash scripts/macos-package.sh [--official]" ;;
esac

version=$(plutil -extract CFBundleShortVersionString raw -o - next/Mac/Info.plist)
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ &&
   "$version" == "$(node -p 'require("./next/ui/package.json").version')" &&
   "$version" == "$(sed -n 's:.*<Version>\([^<]*\)</Version>.*:\1:p' next/Directory.Build.props)" ]] ||
    die "请先统一 Mac、界面和核心程序版本号。"
name="WS-Nexus-$version-macOS-$arch.dmg"
mkdir -p dist
work=$(mktemp -d "$PWD/dist/.mac-package.XXXXXXXX")
mountpoint="$work/mounted"
cleanup() {
    if [[ -e "$mountpoint/WS Nexus.app" ]]; then
        hdiutil detach "$mountpoint" || { echo "请手动推出 $mountpoint" >&2; return; }
    fi
    rm -rf "$work"
}
trap cleanup EXIT

npm --prefix next/ui ci --include=dev --no-audit --no-fund
node next/Device/prepare.mjs "$work/device"
args=(--self-contained)
if $official; then args+=(--official); fi
DeviceRuntime="$work/device" bash next/Mac/build.sh "${args[@]}"

mkdir "$work/image"
app="$work/image/WS Nexus.app"
ditto "next/Mac/bin/WS Nexus.app" "$app"
ln -s /Applications "$work/image/Applications"
codesign --verify --deep --strict "$app"

# Apple accepts an app in a ZIP. Staple the app first so a copy dragged out of the
# final image retains its own ticket. Then submit and staple the signed DMG itself.
notarize() {
    local archive="$1" target="$2"
    xcrun notarytool submit "$archive" --keychain-profile "$MAC_NOTARY_PROFILE" \
        --wait --output-format json >"$work/notary.json"
    [[ "$(plutil -extract status raw -o - "$work/notary.json")" == Accepted ]] ||
        die "Apple 未通过此次公证，请在 notarytool 的提交记录中核对原因。"
    xcrun stapler staple "$target"
    xcrun stapler validate "$target"
}
if $official; then
    ditto -c -k --keepParent "$app" "$work/app.zip"
    notarize "$work/app.zip" "$app"
    spctl --assess --type execute "$app"
fi

dmg="$work/$name"
hdiutil create -srcfolder "$work/image" -volname "WS Nexus" -format UDZO "$dmg"
codesign --force --sign "$identity" "$timestamp" --identifier app.wsnexus.next.dmg "$dmg"
if $official; then
    info=$(codesign --display --verbose=4 "$dmg" 2>&1)
    [[ "$info" == *"Authority=$identity"* && "$info" == *"Timestamp="* ]] || die "DMG 签名身份或时间戳不符。"
    notarize "$dmg" "$dmg"
    spctl --assess --type open --context context:primary-signature "$dmg"
fi
codesign --verify --strict "$dmg"
hdiutil verify "$dmg"

# Test the actual read-only image with a disposable in-memory workspace.
mkdir "$mountpoint" "$work/home"
hdiutil attach -readonly -nobrowse -noautoopen -mountpoint "$mountpoint" "$dmg"
mounted="$mountpoint/WS Nexus.app"
codesign --verify --deep --strict "$mounted"
if $official; then xcrun stapler validate "$mounted"; fi
bridge="$mounted/Contents/Resources/Bridge"
cmp "$work/device/login.mjs" "$bridge/Device/login.mjs"
cmp "$work/device/LICENSES.txt" "$bridge/Device/LICENSES.txt"
printf '%s\n' '{"id":1,"action":"session.demo","args":{}}' |
    HOME="$work/home" XDG_DATA_HOME="$work/home" DOTNET_EnableDiagnostics=0 "$bridge/Nexus.Bridge" |
    node -e 'const { id, result } = JSON.parse(require("node:fs").readFileSync(0, "utf8"))
        if (id !== 1 || !result?.demo || !result.session) process.exit(1)'
hdiutil detach "$mountpoint"

(cd "$work" && shasum -a 256 "$name" >"$name.sha256")
mv "$dmg" "$dmg.sha256" dist/
echo "已生成 dist/$name"

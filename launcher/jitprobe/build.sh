#!/bin/bash
# Builds JITProbe.tipa (get-task-allow only) and JITProbe-DCS.tipa (+ dynamic-codesigning) into $1.
set -euo pipefail
OUT=${1:?out dir}; HERE=$(cd "$(dirname "$0")" && pwd); mkdir -p "$OUT"
SDK=$(xcrun -sdk iphoneos --show-sdk-path)
W=$(mktemp -d)
xcrun -sdk iphoneos clang -arch arm64 -miphoneos-version-min=14.0 -isysroot "$SDK" -fobjc-arc -O1 \
  -framework UIKit -framework Foundation -framework CoreGraphics "$HERE/main.m" -o "$W/bin.JITProbe"
build() { # name bundle-id entitlements-xml
  local APP="$W/$1/Payload/JITProbe.app"; mkdir -p "$APP"; cp "$W/bin.JITProbe" "$APP/JITProbe"
  cat > "$APP/Info.plist" <<PL
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>$2</string>
<key>CFBundleExecutable</key><string>JITProbe</string>
<key>CFBundleName</key><string>$1</string>
<key>CFBundleDisplayName</key><string>$1</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>1.0</string>
<key>CFBundleVersion</key><string>1</string>
<key>CFBundleSupportedPlatforms</key><array><string>iPhoneOS</string></array>
<key>MinimumOSVersion</key><string>14.0</string>
<key>UIDeviceFamily</key><array><integer>1</integer><integer>2</integer></array>
<key>UILaunchScreen</key><dict/>
<key>UIFileSharingEnabled</key><true/>
<key>LSSupportsOpeningDocumentsInPlace</key><true/>
<key>UIRequiredDeviceCapabilities</key><array><string>arm64</string></array>
</dict></plist>
PL
  cat > "$W/$1.ent" <<EN
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>application-identifier</key><string>$2</string>
<key>get-task-allow</key><true/>
$3
</dict></plist>
EN
  ldid -S"$W/$1.ent" "$APP/JITProbe"
  (cd "$W/$1" && zip -qry "$OUT/$1.tipa" Payload)
  echo "built $1.tipa"
}
build JITProbe com.forge.jitprobe ""
build JITProbe-DCS com.forge.jitprobe.dcs "<key>dynamic-codesigning</key><true/>"

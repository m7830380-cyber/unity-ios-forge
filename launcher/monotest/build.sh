#!/bin/bash
# build.sh <mono-ios dir> <bcl dir (Managed + etc)> <out.tipa>
set -euo pipefail
MONO=$1; BCL=$2; OUT=$3; HERE=$(cd "$(dirname "$0")" && pwd)
SDK=$(xcrun -sdk iphoneos --show-sdk-path); W=$(mktemp -d)
APP="$W/Payload/MonoJITTest.app"; mkdir -p "$APP"
xcrun -sdk iphoneos clang -arch arm64 -miphoneos-version-min=14.0 -isysroot "$SDK" -fobjc-arc -O1 \
  -I"$MONO/include/mono-2.0" "$HERE/main.m" "$MONO/lib/libmonobdwgc-2.0.a" \
  -lz -liconv -lc++ -framework UIKit -framework Foundation -framework CoreFoundation -framework CoreGraphics \
  -o "$APP/MonoJITTest"
CSC=$(ls -d "$(dirname "$(readlink -f "$(which dotnet)")")"/sdk/*/Roslyn/bincore/csc.dll | tail -1)
dotnet "$CSC" -nologo -noconfig -nostdlib -t:library -langversion:7.3 -optimize+ \
  -r:"$BCL/Managed/mscorlib.dll" -r:"$BCL/Managed/System.dll" -r:"$BCL/Managed/System.Core.dll" \
  -out:"$APP/JitTest.dll" "$HERE/JitTest.cs"
cp -R "$BCL/Managed" "$APP/Managed"; cp -R "$BCL/etc" "$APP/etc"
cat > "$APP/Info.plist" <<PL
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>com.forge.monojittest</string>
<key>CFBundleExecutable</key><string>MonoJITTest</string>
<key>CFBundleName</key><string>MonoJITTest</string>
<key>CFBundleDisplayName</key><string>Mono JIT Test</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>1.0</string>
<key>CFBundleVersion</key><string>1</string>
<key>CFBundleSupportedPlatforms</key><array><string>iPhoneOS</string></array>
<key>MinimumOSVersion</key><string>14.0</string>
<key>UIDeviceFamily</key><array><integer>1</integer><integer>2</integer></array>
<key>UILaunchScreen</key><dict/>
<key>UIFileSharingEnabled</key><true/>
<key>LSSupportsOpeningDocumentsInPlace</key><true/>
</dict></plist>
PL
cat > "$W/ent.plist" <<EN
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>application-identifier</key><string>com.forge.monojittest</string>
<key>get-task-allow</key><true/>
<key>com.apple.developer.kernel.increased-memory-limit</key><true/>
<key>com.apple.developer.kernel.extended-virtual-addressing</key><true/>
</dict></plist>
EN
ldid -S"$W/ent.plist" "$APP/MonoJITTest"
(cd "$W" && zip -qry "$OUT" Payload)
echo "built $(basename "$OUT") ($(du -h "$OUT" | cut -f1))"

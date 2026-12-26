#!/bin/bash
set -euo pipefail

ROOT="${MOKO_ROOT:-$(pwd)}"
RID="${MOKO_RID:-osx-arm64}"
OUT="$ROOT/artifacts/macos"
APP="$OUT/Moko.app"
CONTENTS="$APP/Contents"

rm -rf "$APP"
mkdir -p "$CONTENTS/MacOS" "$CONTENTS/Resources"

dotnet publish "$ROOT/apps/desktop/Moko.Desktop.csproj" \
  --configuration Release --runtime "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  --output "$OUT/desktop"
dotnet publish "$ROOT/apps/native-host/Moko.NativeHost.csproj" \
  --configuration Release --runtime "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  --output "$OUT/native-host"

cp "$OUT/desktop/Moko.Desktop" "$CONTENTS/MacOS/Moko.Desktop"
cp "$OUT/native-host/moko-native-host" "$CONTENTS/MacOS/moko-native-host"
chmod +x "$CONTENTS/MacOS/Moko.Desktop" "$CONTENTS/MacOS/moko-native-host"
node "$ROOT/scripts/verify-extension-package.mjs" "$ROOT/apps/extension"
cp -R "$ROOT/apps/extension" "$CONTENTS/Resources/extension"
node "$ROOT/scripts/verify-extension-package.mjs" "$CONTENTS/Resources/extension"

cat > "$CONTENTS/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>Moko</string>
  <key>CFBundleDisplayName</key><string>Moko</string>
  <key>CFBundleIdentifier</key><string>com.moko.app</string>
  <key>CFBundleExecutable</key><string>Moko.Desktop</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>0.2.0</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSAppleEventsUsageDescription</key><string>Moko 需要在你确认后激活 Chrome 并检查前台状态，以执行本地发布。</string>
</dict>
</plist>
PLIST

if [[ -n "${CODESIGN_IDENTITY:-}" ]]; then
  codesign --force --deep --sign "$CODESIGN_IDENTITY" "$APP"
fi

printf '%s\n' "Built $APP"

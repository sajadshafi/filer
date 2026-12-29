#!/usr/bin/env bash
# Runs the iPhone app in a simulator against the real desktop engine. usage: ios-app.sh <folder for screenshots>
set -euo pipefail
cd "$(dirname "$0")/../.."
shots=$1
work=$(mktemp -d)
mkdir -p "$work"/{desktop,desktop-inbox}
head -c 20000000 /dev/urandom > "$work/desktop/holiday.mov"
echo "from the desktop" > "$work/desktop/readme.txt"
device=$(xcrun simctl list devices available -j | python3 -c '
import json, sys
print(next(d["udid"] for r, ds in reversed(sorted(json.load(sys.stdin)["devices"].items())) if "iOS" in r for d in ds if d["name"].startswith("iPhone")))')
xcrun simctl boot "$device" || true
(cd src/ios && xcodegen)
# Signed to run locally, because the share extension and the app meet in an app group.
build=(-project src/ios/Filer.xcodeproj -scheme Filer -destination "id=$device" -derivedDataPath "$work/build" CODE_SIGN_IDENTITY=- CODE_SIGNING_REQUIRED=NO)
xcodebuild build-for-testing -quiet "${build[@]}"

dotnet build tests/interoperability/EngineHost -c Release
dotnet run --project tests/interoperability/EngineHost -c Release --no-build -- "$work" "$work/desktop-inbox" "$work/desktop" > "$work/host.log" 2>&1 &
host=$!
python3 tests/interoperability/tls-front.py "$work" > "$work/front.log" 2>&1 &
front=$!
finish() {
  kill $host $front 2>/dev/null || true
  cat "$work/host.log" "$work/front.log"
  xcrun xcresulttool export attachments --path "$work/result.xcresult" --output-path "$shots" || true
}
trap finish EXIT
xcrun simctl bootstatus "$device" -b
TEST_RUNNER_FILER_WORK="$work" xcodebuild test-without-building "${build[@]}" -resultBundlePath "$work/result.xcresult" 2>&1 | grep -vE "^    |^$" | tail -80
ls -l "$work/desktop-inbox"
file "$work/desktop-inbox/"* | grep "image data" # The shared photo arrived, and is a photo.

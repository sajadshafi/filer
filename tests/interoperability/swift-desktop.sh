#!/usr/bin/env bash
# Pairs the iPhone's engine, over Apple's own TLS, with the real desktop engine on one Mac and sends files both ways, twice:
# once with a pairing code and once as a remembered device.
set -euo pipefail
cd "$(dirname "$0")/../.."
work=$(mktemp -d)
mkdir -p "$work"/{phone/album,desktop,desktop-inbox,phone-inbox}
head -c 60000000 /dev/urandom > "$work/phone/album/video.mov"
: > "$work/phone/album/empty.txt"
echo "from the phone" > "$work/phone/note.txt"
head -c 40000001 /dev/urandom > "$work/desktop/archive.zip"
echo "from the desktop" > "$work/desktop/readme.txt"

dotnet build tests/interoperability/EngineHost -c Release
swift build --package-path src/ios/FilerKit -c release --product filer-peer
dotnet run --project tests/interoperability/EngineHost -c Release --no-build -- "$work" "$work/desktop-inbox" "$work/desktop" > "$work/host.log" 2>&1 &
host=$!
python3 tests/interoperability/tls-front.py "$work" > "$work/front.log" 2>&1 &
front=$!
trap 'kill $host $front 2>/dev/null || true; cat "$work/host.log" "$work/front.log"' EXIT
for _ in $(seq 60); do [ -s "$work/uri" ] && break; sleep 1; done

"$(swift build --package-path src/ios/FilerKit -c release --show-bin-path)/filer-peer" \
  "$work/uri" "$work/phone-inbox" 1 "$work/phone/album" "$work/phone/note.txt"
diff -r "$work/phone/album/video.mov" "$work/desktop-inbox/album/video.mov"
diff "$work/phone/note.txt" "$work/desktop-inbox/note.txt"
diff "$work/phone/album/video.mov" "$work/desktop-inbox/album/video (1).mov"
diff -r "$work/desktop/archive.zip" "$work/phone-inbox/desktop/archive.zip"
diff "$work/desktop/archive.zip" "$work/phone-inbox/desktop/archive (1).zip"
echo "All files are identical on both sides."

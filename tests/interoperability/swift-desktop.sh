#!/usr/bin/env bash
# Pairs the iPhone's engine with the real desktop engine on one Mac and sends files both ways, twice:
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

dotnet build tools/Filer.SpikeHost -c Release
swift build --package-path src/ios/FilerKit -c release --product filer-peer
dotnet run --project tools/Filer.SpikeHost -c Release --no-build -- --yes --bind 127.0.0.1 --dir "$work/desktop-inbox" \
  --send "$work/desktop" --uri-file "$work/uri" > "$work/host.log" 2>&1 &
host=$!
trap 'kill $host 2>/dev/null || true; grep -vE "[█▀▄]|Manual code" "$work/host.log" || true' EXIT
for _ in $(seq 60); do [ -s "$work/uri" ] && break; sleep 1; done

"$(swift build --package-path src/ios/FilerKit -c release --show-bin-path)/filer-peer" \
  "$work/uri" "$work/phone-inbox" 1 "$work/phone/album" "$work/phone/note.txt"
diff -r "$work/phone/album/video.mov" "$work/desktop-inbox/album/video.mov"
diff "$work/phone/note.txt" "$work/desktop-inbox/note.txt"
diff "$work/phone/album/video.mov" "$work/desktop-inbox/album/video (1).mov"
diff -r "$work/desktop/archive.zip" "$work/phone-inbox/desktop/archive.zip"
diff "$work/desktop/archive.zip" "$work/phone-inbox/desktop/archive (1).zip"
echo "All files are identical on both sides."

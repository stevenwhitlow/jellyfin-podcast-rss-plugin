#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "$0")/.."

plugin=Jellyfin.Plugin.PodcastRSS
output="src/$plugin/bin/Release/net10.0/$plugin.dll"
staging=dist/PodcastRSS
archive=dist/PodcastRSS.zip
mkdir -p "$staging"
cp "$output" "$staging/$plugin.dll"
cp "src/$plugin/meta.json" "$staging/meta.json"
# Explicit file list: never include Jellyfin/ASP.NET assemblies or stale staging files.
rm -f "$archive"
(cd "$staging" && zip -q -X ../PodcastRSS.zip "$plugin.dll" meta.json)
expected=$(printf '%s\n' "$plugin.dll" meta.json)
[[ $(unzip -Z1 "$archive") == "$expected" ]]
printf '%s\n' "$archive"

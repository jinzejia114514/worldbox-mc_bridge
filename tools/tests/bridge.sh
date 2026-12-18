#!/bin/sh
# Run from repository root with Mono. Exclude packet encoding and Unity dependencies.
set -eu
dir=$(mktemp -d)
trap 'rm -rf "$dir"' EXIT
sed '/^    \/\/ 生物群系$/,$d' Code/Mc/McChunkBody.cs > "$dir/terrain.cs"
sed -n "/private static int FloorDiv/,\$p" Code/Mc/McChunkBody.cs >> "$dir/terrain.cs"
mcs -langversion:latest -out:"$dir/test.exe" Code/TerrainLayer.cs Code/Mc/McListener.cs Code/Mc/TerrainCache.cs Code/Mc/McProjection.cs "$dir/terrain.cs" tools/tests/Bridge.cs.txt
mono "$dir/test.exe"

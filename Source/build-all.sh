#!/bin/sh
# Builds Rimling.dll for every supported RimWorld version into <mod>/<version>/Assemblies.
# Usage: Source/build-all.sh [Debug|Release]   (default Release)
set -e
export PATH="$HOME/.dotnet:$PATH"
cd "$(dirname "$0")/Rimling"
config="${1:-Release}"
for v in 1.6 1.5 1.4; do
  echo "== RimWorld $v"
  dotnet build Rimling.csproj -c "$config" -p:RimVersion="$v" -nologo -v:q
done

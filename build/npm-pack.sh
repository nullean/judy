#!/usr/bin/env bash
# Packs the npm packages for judy: one @nullean/judy-<platform> package per native binary, and @nullean/judy, which
# launches the right one. Nothing is committed with a version; this script stamps it.
# Usage: build/npm-pack.sh <version> <out dir> <rid>=<binary path>...
#   build/npm-pack.sh 0.3.0 .artifacts/npm osx-arm64=.artifacts/bin/Nullean.Judy.Cli/release_osx-arm64/native/judy
# The main package lists every platform it knows as an optional dependency, so a run with fewer binaries packs a main
# package that cannot install on the missing platforms: CI packs all five, a local run is for smoke tests.
# Runs on bash 3.2 (macOS) and Git Bash (Windows).
set -euo pipefail

if [ "$#" -lt 3 ]; then
  echo "usage: $0 <version> <out dir> <rid>=<binary path>..." >&2
  exit 2
fi

root="$(cd "$(dirname "$0")/.." && pwd)"
version="$1"
out="$2"
shift 2
mkdir -p "$out"
out="$(cd "$out" && pwd)"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

# RID -> npm os, cpu and libc (libc is empty where it does not apply).
platform_of() {
  case "$1" in
    osx-arm64)   echo "darwin arm64 " ;;
    linux-x64)   echo "linux x64 glibc" ;;
    linux-arm64) echo "linux arm64 glibc" ;;
    win-x64)     echo "win32 x64 " ;;
    win-arm64)   echo "win32 arm64 " ;;
    *) echo "unknown rid $1" >&2; return 1 ;;
  esac
}

all_rids="osx-arm64 linux-x64 linux-arm64 win-x64 win-arm64"

# The optional dependencies of the main package: all five platforms, pinned to this version.
optional=""
for rid in $all_rids; do
  read -r npm_os npm_cpu _ <<< "$(platform_of "$rid")"
  optional="$optional\"@nullean/judy-$npm_os-$npm_cpu\": \"$version\", "
done
optional="{${optional%, }}"

for spec in "$@"; do
  rid="${spec%%=*}"
  binary="${spec#*=}"
  [ -f "$binary" ] || { echo "no binary at $binary" >&2; exit 1; }
  read -r npm_os npm_cpu npm_libc <<< "$(platform_of "$rid")"
  name="judy-$npm_os-$npm_cpu"
  exe="judy"; [ "$npm_os" = "win32" ] && exe="judy.exe"
  dir="$stage/$name"
  mkdir -p "$dir/bin"
  cp "$binary" "$dir/bin/$exe"
  chmod +x "$dir/bin/$exe"
  libc_line=""
  [ -n "$npm_libc" ] && libc_line="\"libc\": [\"$npm_libc\"],"
  cat > "$dir/package.json" <<EOF_PKG
{
  "name": "@nullean/$name",
  "version": "$version",
  "description": "The native judy binary for $npm_os-$npm_cpu. Install @nullean/judy, not this package.",
  "license": "MIT",
  "repository": { "type": "git", "url": "git+https://github.com/nullean/judy.git" },
  "os": ["$npm_os"],
  "cpu": ["$npm_cpu"],
  $libc_line
  "files": ["bin"]
}
EOF_PKG
  (cd "$dir" && npm pack --pack-destination "$out" --silent)
done

main="$stage/judy"
mkdir -p "$main"
cp -R "$root/npm/judy/." "$main/"
# JSON edits go through node, which is on the PATH wherever npm is.
node -e '
  const fs = require("fs");
  const path = process.argv[1];
  const pkg = JSON.parse(fs.readFileSync(path, "utf8"));
  pkg.version = process.argv[2];
  pkg.optionalDependencies = JSON.parse(process.argv[3]);
  fs.writeFileSync(path, JSON.stringify(pkg, null, 2) + "\n");
' "$main/package.json" "$version" "$optional"
(cd "$main" && npm pack --pack-destination "$out" --silent)

ls -la "$out"

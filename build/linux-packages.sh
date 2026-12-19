#!/usr/bin/env bash
# Build the .deb and .rpm of a judy release binary with nfpm (which must be on PATH): packaging/linux/nfpm.yaml, one
# architecture at a time.
#
#   build/linux-packages.sh <version> <amd64|arm64> <path to the judy binary> <out-dir>
# Runs on bash 3.2.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
version="${1:?usage: build/linux-packages.sh <version> <amd64|arm64> <binary> <out-dir>}"
version="${version#v}"
arch="${2:?usage: build/linux-packages.sh <version> <amd64|arm64> <binary> <out-dir>}"
binary="${3:?usage: build/linux-packages.sh <version> <amd64|arm64> <binary> <out-dir>}"
out="${4:?usage: build/linux-packages.sh <version> <amd64|arm64> <binary> <out-dir>}"
case "$arch" in amd64 | arm64) ;; *) echo "linux-packages: arch must be amd64 or arm64, not $arch" >&2; exit 2 ;; esac
[ -f "$binary" ] || { echo "linux-packages: no binary at $binary" >&2; exit 1; }

mkdir -p "$out"
out="$(cd "$out" && pwd)"
# nfpm does not expand variables in contents.src, so it runs from a directory holding the binary as ./judy.
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cp "$binary" "$work/judy"
chmod +x "$work/judy"
cd "$work"
for packager in deb rpm; do
  NFPM_VERSION="$version" NFPM_ARCH="$arch" \
    nfpm package --config "$root/packaging/linux/nfpm.yaml" --packager "$packager" --target "$out/"
done
ls -la "$out"

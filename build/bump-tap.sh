#!/usr/bin/env bash
# Write the formula for a published release to nullean/homebrew-tap: packaging/homebrew/judy.rb with the version and the
# sha256s the release's SHA256SUMS carries. Run by the release workflow after publishing, and by the tap workflow to redo it.
#
#   TAP_TOKEN=… build/bump-tap.sh 0.5.0
#   TAP_DRY_RUN=1 SHA256SUMS_FILE=./SHA256SUMS build/bump-tap.sh 0.5.0   print the formula; no token, no network, no push
# Runs on bash 3.2.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
version="${1:?usage: build/bump-tap.sh <version>}"
version="${version#v}" # tags are the bare version; this tolerates a v anyway
dry="${TAP_DRY_RUN:-}"
token=""
[ -n "$dry" ] || token="${TAP_TOKEN:?set TAP_TOKEN (the HOMEBREW_TAP_TOKEN secret)}"
release="https://github.com/nullean/judy/releases/download/$version"

# The published checksums, so the formula matches what users download.
if [ -n "${SHA256SUMS_FILE:-}" ]; then sums="$(cat "$SHA256SUMS_FILE")"; else sums="$(curl -fsSL "$release/SHA256SUMS")"; fi
sha_for() {
  local file="judy-$version-$1" sha
  sha="$(printf '%s\n' "$sums" | awk -v f="$file" '$2 == f { print $1 }')"
  [[ "$sha" =~ ^[0-9a-f]{64}$ ]] || { echo "bump-tap: no sha256 for $file in v$version's SHA256SUMS" >&2; exit 1; }
  printf '%s' "$sha"
}
osx_arm64="$(sha_for osx-arm64.zip)"
linux_arm64="$(sha_for linux-arm64.tar.gz)"
linux_x64="$(sha_for linux-x64.tar.gz)"

tap="$(mktemp -d)"
trap 'rm -rf "$tap"' EXIT
if [ -n "$dry" ]; then
  mkdir -p "$tap/Formula"
else
  git clone --quiet --depth 1 "https://x-access-token:$token@github.com/nullean/homebrew-tap.git" "$tap"
  mkdir -p "$tap/Formula"
fi
# The template's header is about the template; the tap's copy says where it comes from instead.
{
  echo "# Written by judy's release workflow from packaging/homebrew/judy.rb in https://github.com/nullean/judy;"
  echo "# change it there, not here."
  sed -e '/^# TEMPLATE:/,/^[^#]/{/^#/d;}' \
    -e "s/__VERSION__/$version/g" \
    -e "s/__SHA256_OSX_ARM64__/$osx_arm64/" \
    -e "s/__SHA256_LINUX_ARM64__/$linux_arm64/" \
    -e "s/__SHA256_LINUX_X64__/$linux_x64/" \
    "$root/packaging/homebrew/judy.rb"
} >"$tap/Formula/judy.rb"
if grep -q '__[A-Z0-9_]*__' "$tap/Formula/judy.rb"; then
  echo "bump-tap: unfilled placeholder left in the formula" >&2
  exit 1
fi

if [ -n "$dry" ]; then
  cat "$tap/Formula/judy.rb"
  ruby -c "$tap/Formula/judy.rb"
  echo "bump-tap: dry run, nothing pushed"
  exit 0
fi

cd "$tap"
git add -A
if git diff --cached --quiet; then
  echo "bump-tap: the tap already has judy $version"
  exit 0
fi
git -c user.name="judy release" -c user.email="41898282+github-actions[bot]@users.noreply.github.com" \
  commit --quiet -m "judy $version"
git push --quiet origin HEAD:main
echo "bump-tap: nullean/homebrew-tap now installs judy $version"

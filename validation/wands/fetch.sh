#!/usr/bin/env bash
# Downloads the WANDS product search dataset (Wayfair, MIT licence: https://github.com/wayfair/WANDS) into .cache/wands,
# pinned to one commit and checked against known SHA-256 sums. The data is not kept in this repository.
set -euo pipefail
cd "$(dirname "$0")/../.."
COMMIT=3b74dcf4ba29ab8ff3e6a50b5b09fc627cb882b5
DIR=.cache/wands
mkdir -p "$DIR"
sha() { if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi; }
expected() {
  case "$1" in
    query) echo 63b61660560fecc33ec490804c7e2b81402ee3e7c31a9cbb5e03736639f68e95 ;;
    label) echo c11fe81ad62f17f56f316b0ec9630ebe8fbe1393578cb0ca4f05c17253a180ef ;;
    product) echo d993926254572e6eba96c8fd87cc549a17fb91ad3748308036eee4cf92b10ac6 ;;
  esac
}
for f in query label product; do
  if [ -f "$DIR/$f.csv" ] && [ "$(sha "$DIR/$f.csv")" = "$(expected $f)" ]; then
    echo "$f.csv: present"
    continue
  fi
  echo "$f.csv: downloading"
  curl -fsSL -o "$DIR/$f.csv.tmp" "https://raw.githubusercontent.com/wayfair/WANDS/$COMMIT/dataset/$f.csv"
  if [ "$(sha "$DIR/$f.csv.tmp")" != "$(expected $f)" ]; then
    echo "$f.csv: checksum mismatch, not using it" >&2
    rm -f "$DIR/$f.csv.tmp"
    exit 1
  fi
  mv "$DIR/$f.csv.tmp" "$DIR/$f.csv"
done
echo "WANDS is in $DIR (MIT licence, (c) Wayfair; see the repository above)"

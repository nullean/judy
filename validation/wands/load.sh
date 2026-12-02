#!/usr/bin/env bash
# Converts the fetched WANDS data with `judy import wands`, then creates the judy-wands index on ES_URL and bulk-loads the
# 42,994 products (about 100 MB). The index has a product_semantic semantic_text field fed by copy_to from the name, class and
# description, so loading runs the cluster's default inference endpoint over every product: allow several minutes.
# Needs ES_URL and ES_API_KEY (mise.local.env), curl, jq and a built judy.
# Usage: load.sh create|delete
set -euo pipefail
cd "$(dirname "$0")/../.."
: "${ES_URL:?set ES_URL in mise.local.env}" "${ES_API_KEY:?set ES_API_KEY in mise.local.env}"
JUDY=${JUDY:-.artifacts/bin/Nullean.Judy.Cli/release/judy}
IDX=judy-wands
es() { curl -sS -f -H "Authorization: ApiKey $ES_API_KEY" "$@"; }
case "${1:-}" in
  create)
    [ -f .cache/wands/product.csv ] || validation/wands/fetch.sh
    "$JUDY" import wands .cache/wands --output .cache/wands
    es -X DELETE "$ES_URL/$IDX" >/dev/null 2>&1 || true
    es -X PUT "$ES_URL/$IDX" -H 'Content-Type: application/json' --data-binary @validation/wands/mapping.json >/dev/null
    tmp=$(mktemp -d)
    trap 'rm -rf "$tmp"' EXIT
    # 500 documents per request keeps each bulk call well inside the request timeout while inference runs
    split -l 1000 .cache/wands/wands.products.ndjson "$tmp/chunk-"
    total=$(ls "$tmp" | wc -l | tr -d ' ')
    n=0
    for c in "$tmp"/chunk-*; do
      attempt=1
      while true; do
        # indexing the same _id again is harmless, so a failed chunk (a 429 from inference, a timeout) is simply retried
        if es -X POST "$ES_URL/$IDX/_bulk" -H 'Content-Type: application/x-ndjson' --data-binary @"$c" | jq -e '.errors == false' >/dev/null 2>&1; then
          break
        fi
        if [ "$attempt" -ge 4 ]; then
          echo; echo "chunk $(basename "$c") failed $attempt times" >&2
          es -X POST "$ES_URL/$IDX/_bulk" -H 'Content-Type: application/x-ndjson' --data-binary @"$c" | jq -c '[.items[] | select(.index.error) | .index.error.reason][0:3]' >&2 || true
          exit 1
        fi
        attempt=$((attempt + 1))
        sleep $((attempt * 5))
      done
      n=$((n + 1))
      printf '\rloaded %d of %d chunks' "$n" "$total"
    done
    echo
    es -X POST "$ES_URL/$IDX/_refresh" >/dev/null
    echo "created $IDX with $(es "$ES_URL/$IDX/_count" | jq .count) documents"
    ;;
  delete)
    es -X DELETE "$ES_URL/$IDX" >/dev/null 2>&1 || true
    echo "deleted $IDX"
    ;;
  *) echo "usage: load.sh create|delete" >&2; exit 2 ;;
esac

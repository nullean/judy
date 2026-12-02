#!/usr/bin/env bash
# index.sh create|delete: (re)creates or deletes the judy-validation-docs index on ES_URL, seeded with docs.ndjson.
# Needs ES_URL and ES_API_KEY (mise.local.env), curl and jq.
set -euo pipefail
cd "$(dirname "$0")"
: "${ES_URL:?set ES_URL in mise.local.env}" "${ES_API_KEY:?set ES_API_KEY in mise.local.env}"
IDX=judy-validation-docs
es() { curl -sS -f -H "Authorization: ApiKey $ES_API_KEY" "$@"; }
case "${1:-}" in
  create)
    es -X DELETE "$ES_URL/$IDX" >/dev/null 2>&1 || true
    es -X PUT "$ES_URL/$IDX" -H 'Content-Type: application/json' --data-binary @mapping.json >/dev/null
    es -X POST "$ES_URL/$IDX/_bulk?refresh=wait_for" -H 'Content-Type: application/x-ndjson' --data-binary @docs.ndjson | jq -e '.errors == false' >/dev/null
    echo "created $IDX with $(grep -c '"url"' docs.ndjson) documents"
    ;;
  delete)
    es -X DELETE "$ES_URL/$IDX" >/dev/null 2>&1 || true
    echo "deleted $IDX"
    ;;
  *) echo "usage: index.sh create|delete" >&2; exit 2 ;;
esac

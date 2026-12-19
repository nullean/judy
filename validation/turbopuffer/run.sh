#!/usr/bin/env bash
# Validates judy against a real Turbopuffer account. It writes five documents to a namespace it names itself
# (judy-validation-<epoch>), runs init, the BM25 target, the judge-free parts of why and a lookup, and then deletes that namespace
# and nothing else. It spends a few cents of writes and queries. Needs TURBOPUFFER_API_KEY and TURBOPUFFER_REGION
# (mise.local.env), curl, jq and a built judy. Runs on bash 3.2.
#
# What this checks that the unit tests cannot: that Turbopuffer accepts the requests judy sends, and the three things the tests
# only assume: the shape of a multi-query (RRF) response, the field names in the metadata response, and the output of
# compute_attributes and explain_query.
set -euo pipefail
cd "$(dirname "$0")"
: "${TURBOPUFFER_API_KEY:?set TURBOPUFFER_API_KEY in mise.local.env}" "${TURBOPUFFER_REGION:?set TURBOPUFFER_REGION in mise.local.env}"
JUDY=${JUDY:-$PWD/../../.artifacts/bin/Nullean.Judy.Cli/release/judy}
NS="judy-validation-$(date +%s)"
HOST="https://${TURBOPUFFER_REGION}.turbopuffer.com"
WORK="$(mktemp -d)"

api() { # method path [json body]
  if [ "$#" -ge 3 ]; then
    curl -fsS -X "$1" "$HOST$2" -H "Authorization: Bearer $TURBOPUFFER_API_KEY" -H 'Content-Type: application/json' -d "$3"
  else
    curl -fsS -X "$1" "$HOST$2" -H "Authorization: Bearer $TURBOPUFFER_API_KEY"
  fi
}
cleanup() { api DELETE "/v2/namespaces/$NS" >/dev/null 2>&1 || true; rm -rf "$WORK"; }
trap cleanup EXIT

echo "== seed $NS"
api POST "/v2/namespaces/$NS" '{
  "upsert_rows": [
    {"id": 1, "title": "red running shoes",  "body": "light shoes for road running"},
    {"id": 2, "title": "red dress",          "body": "evening dress in red silk"},
    {"id": 3, "title": "blue running shoes", "body": "trail shoes with grip"},
    {"id": 4, "title": "garden hose",        "body": "30 metre hose"},
    {"id": 5, "title": "shoe rack",          "body": "holds ten pairs of shoes"}
  ],
  "schema": {
    "title": {"type": "string", "full_text_search": true},
    "body":  {"type": "string", "full_text_search": {"stemming": true}}
  }
}' | jq -c .
# the index builds in the background: wait until the namespace says it is current
for _ in $(seq 1 30); do
  [ "$(api GET "/v1/namespaces/$NS/metadata" | jq -r '.index.status // "up-to-date"')" = "up-to-date" ] && break
  sleep 2
done

echo "== metadata field names judy reads (approx_row_count or approx_num_rows, schema, index.status)"
api GET "/v1/namespaces/$NS/metadata" | jq -c '{approx_row_count, approx_num_rows, index, schema}'

cd "$WORK"
export TURBOPUFFER_REGION TURBOPUFFER_API_KEY
echo "== judy init"
"$JUDY" init "$NS" --backend turbopuffer
cat > shoes.judgements.yaml <<YAML
name: shoes
k: 5
queries:
  - q: red shoes
    id: q1
    ratings: {"1": 3, "3": 1, "2": 0}
YAML

echo "== judy run (the lexical target)"
"$JUDY" run shoes.judgements.yaml --target lexical --no-explain

echo "== judy why: needs the clause table (compute_attributes) and a plan (explain_query)"
"$JUDY" why shoes.judgements.yaml --target lexical --query q1 --doc 2 || echo "why exited $?"

echo "== hybrid: the RRF response shape. Does the response hold one list in rows, or a list for each query?"
api POST "/v2/namespaces/$NS/query" '{
  "queries": [
    {"rank_by": ["title", "BM25", "red shoes"], "limit": 3},
    {"rank_by": ["body", "BM25", "shoes"], "limit": 3}
  ],
  "rerank_by": ["RRF"]
}' | jq -c '{keys: keys, rows: (.rows | length? // null), results: (.results | length? // null)}'

echo "== lookup by id, written as the type the schema has"
api POST "/v2/namespaces/$NS/query" '{"rank_by": ["id", "asc"], "filters": ["id", "In", [1, 4]], "limit": 2}' | jq -c .
echo "== synthesize --index on a Turbopuffer namespace: the sample is read and the calls are counted (nothing is sent to a model)"
"$JUDY" synthesize --index "$NS" --max-docs 3 --dry-run --output synth.judgements.yaml
echo "== done; the namespace $NS is deleted on exit"

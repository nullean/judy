#!/usr/bin/env bash
# Validates judy against a real Elasticsearch (a Serverless project is fine): seeds judy-validation-docs, runs the
# dsl, esql and builder targets, checks DSL and builder agree, then deletes the index. Needs ES_URL and ES_API_KEY
# (mise.local.env), curl, jq and a built judy.
set -euo pipefail
cd "$(dirname "$0")"
: "${ES_URL:?set ES_URL in mise.local.env}" "${ES_API_KEY:?set ES_API_KEY in mise.local.env}"
JUDY=${JUDY:-../../.artifacts/bin/Nullean.Judy.Cli/release/judy}
IDX=judy-validation-docs
es() { curl -sS -f -H "Authorization: ApiKey $ES_API_KEY" "$@"; }
json='Content-Type: application/json'
trap 'es -X DELETE "$ES_URL/$IDX" >/dev/null || true' EXIT
es -X DELETE "$ES_URL/$IDX" >/dev/null 2>&1 || true
es -X PUT "$ES_URL/$IDX" -H "$json" --data-binary @mapping.json >/dev/null
es -X POST "$ES_URL/$IDX/_bulk?refresh=wait_for" -H 'Content-Type: application/x-ndjson' --data-binary @docs.ndjson | jq -e '.errors == false' >/dev/null
rc=0
mkdir -p out
for t in dsl esql builder; do
  echo "== $t"; "$JUDY" run live.judgements.yaml --target "$t" --format json --output out > "out/$t.json" || rc=$?
  jq -c '{target, queries, errors, ndcg: .scorecard["ndcg@5"], success1: .scorecard["success@1"]}' "out/$t.json"
done
echo "== dsl vs builder hit ids must be identical"
diff <(grep -o '^ *[0-9?~]* */docs[^ ]*' out/live.dsl.results.yaml) <(grep -o '^ *[0-9?~]* */docs[^ ]*' out/live.builder.results.yaml) && echo identical
exit $rc

#!/usr/bin/env bash
# Validates the LLM judge backends against a real cluster: seeds judy-validation-docs, has each backend label the unjudged
# hits of the dsl target into its own cache, then deletes the index. Needs ES_URL, ES_API_KEY and ANTHROPIC_API_KEY.
set -euo pipefail
cd "$(dirname "$0")"
: "${ES_URL:?}" "${ES_API_KEY:?}" "${ANTHROPIC_API_KEY:?}"
JUDY=${JUDY:-../../.artifacts/bin/Nullean.Judy.Cli/release/judy}
IDX=judy-validation-docs
es() { curl -sS -f -H "Authorization: ApiKey $ES_API_KEY" "$@"; }
trap 'es -X DELETE "$ES_URL/$IDX" >/dev/null || true' EXIT
es -X DELETE "$ES_URL/$IDX" >/dev/null 2>&1 || true
es -X PUT "$ES_URL/$IDX" -H 'Content-Type: application/json' --data-binary @mapping.json >/dev/null
es -X POST "$ES_URL/$IDX/_bulk?refresh=wait_for" -H 'Content-Type: application/x-ndjson' --data-binary @docs.ndjson | jq -e '.errors == false' >/dev/null
mkdir -p out
for p in eis anthropic; do
  echo "== judge $p"
  cp live.judgements.yaml "out/$p.judgements.yaml"
  "$JUDY" judge "out/$p.judgements.yaml" --target dsl --config "judy.$p.yaml" --max-calls 20
  "$JUDY" run "out/$p.judgements.yaml" --target dsl --config "judy.$p.yaml" --labels all --format json --output out | jq -c '{labels, ndcg: .scorecard["ndcg@5"], judged: .scorecard["judged@5"]}'
done

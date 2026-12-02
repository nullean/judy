#!/usr/bin/env bash
# Validates lexical, semantic and hybrid retrieval and a word-count router on a real cluster: seeds judy-validation-semantic
# (the validation corpus with a semantic_text field, which runs the default inference endpoint on 12 short documents), runs
# `judy modes` over the synthetic set, then deletes the index. Needs ES_URL and ES_API_KEY (mise.local.env), curl and jq.
set -euo pipefail
cd "$(dirname "$0")"
: "${ES_URL:?set ES_URL in mise.local.env}" "${ES_API_KEY:?set ES_API_KEY in mise.local.env}"
JUDY=${JUDY:-../../.artifacts/bin/Nullean.Judy.Cli/release/judy}
IDX=judy-validation-semantic
es() { curl -sS -f -H "Authorization: ApiKey $ES_API_KEY" "$@"; }
trap 'es -X DELETE "$ES_URL/$IDX" >/dev/null 2>&1 || true' EXIT
es -X DELETE "$ES_URL/$IDX" >/dev/null 2>&1 || true
es -X PUT "$ES_URL/$IDX" -H 'Content-Type: application/json' --data-binary @mapping.json >/dev/null
jq -c 'if .url then . + {body_semantic: (.title + ". " + .body)} else . end' ../live/docs.ndjson > /tmp/judy-semantic-docs.ndjson
es -X POST "$ES_URL/$IDX/_bulk?refresh=wait_for" -H 'Content-Type: application/x-ndjson' --data-binary @/tmp/judy-semantic-docs.ndjson | jq -e '.errors == false' >/dev/null
rm -f /tmp/judy-semantic-docs.ndjson
mkdir -p out
"$JUDY" modes ../synthetic/synthetic.judgements.yaml --target lexical --target semantic --target hybrid --router router "$@"

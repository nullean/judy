#!/usr/bin/env bash
# Validates diagnose (EIS) and suggest (Anthropic) against a real cluster on the throwaway index, then deletes it.
# Needs ES_URL, ES_API_KEY and ANTHROPIC_API_KEY (mise.local.env).
set -euo pipefail
cd "$(dirname "$0")"
: "${ES_URL:?}" "${ES_API_KEY:?}" "${ANTHROPIC_API_KEY:?}"
JUDY=${JUDY:-../../.artifacts/bin/Nullean.Judy.Cli/release/judy}
trap './index.sh delete >/dev/null || true' EXIT
./index.sh create
mkdir -p out
echo "== diagnose (eis)"
"$JUDY" diagnose live.judgements.yaml --target dsl --config judy.eis.yaml --output out --max-queries 3
echo; echo "== suggest (anthropic)"
"$JUDY" suggest live.judgements.yaml --target dsl --config judy.anthropic.yaml --output out --variants 3

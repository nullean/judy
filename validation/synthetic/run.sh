#!/usr/bin/env bash
# Runs the synthetic set (LLM-written queries for the validation corpus) against the live index and shows keyword vs question
# queries separately. Seeds judy-validation-docs and deletes it on exit. Needs ES_URL and ES_API_KEY (mise.local.env).
set -euo pipefail
cd "$(dirname "$0")/.."
JUDY=${JUDY:-../.artifacts/bin/Nullean.Judy.Cli/release/judy}
trap 'live/index.sh delete >/dev/null || true' EXIT
live/index.sh create
"$JUDY" run synthetic/synthetic.judgements.yaml --target dsl --config live/judy.yaml --output synthetic/out

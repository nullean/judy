#!/bin/bash
# Stage 3: commit a snapshot; a change that makes search worse fails the compare, the fix passes it.
. "$(dirname "$0")/../lib.sh"
workspace
[ -f queries/lexical.starter.json ] || bash "$(dirname "$0")/../02-llm-loop/run.sh" || exit 1
C=("$JUDY" compare "$SET.lexical.results.yaml" lexical --set "$SET.judgements.yaml" --max-regression 0.01 --no-explain)
say "take the snapshot of the good request"
expect_code 0 "$JUDY" run "$SET.judgements.yaml" --target lexical --no-explain
[ -f "$SET.lexical.results.yaml" ] || fail "no snapshot written"
cp queries/lexical.json queries/lexical.good.json
say "the same request passes the compare"
expect_code 0 "${C[@]}"
say "break it on purpose: go back to the starter request"
cp queries/lexical.starter.json queries/lexical.json
expect_code 1 "${C[@]}"
say "fix it: the good request passes again"
cp queries/lexical.good.json queries/lexical.json
expect_code 0 "${C[@]}"
say "03-battle-harden passed"

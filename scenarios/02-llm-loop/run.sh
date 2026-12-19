#!/bin/bash
# Stage 2: a model writes the query. It proposes, judy measures, and adopts only what wins on held-out queries.
. "$(dirname "$0")/../lib.sh"
workspace
[ -f "$SET.judgements.yaml" ] || bash "$(dirname "$0")/../01-bootstrap/run.sh" || exit 1
before="$(ndcg_of)"
say "ask for variants"
expect_code 0 "$JUDY" suggest "$SET.judgements.yaml" --target lexical --variants 4 --max-calls 400
expect_in 'better on both'
best="$(printf '%s\n' "$LAST_OUT" | awk '/better on both/ {print $1; exit}')"
[ -n "$best" ] || fail "no variant won"
say "adopt $best by copying it over the starter request"
cp queries/lexical.json queries/lexical.starter.json
cp "$SET.lexical.$best.json" queries/lexical.json
after="$(ndcg_of)"
echo "ndcg@10: $before -> $after"
gt "$after" "$before" || fail "the adopted request did not improve the score"
say "02-llm-loop passed"

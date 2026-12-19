#!/bin/bash
# Stage 4: a result you did not expect. judy says why, and the answer decides: fix the rubric, or fix the request.
. "$(dirname "$0")/../lib.sh"
workspace
[ -f queries/lexical.good.json ] || bash "$(dirname "$0")/../03-battle-harden/run.sh" || exit 1
say "which queries still miss"
expect_code 0 "$JUDY" run "$SET.judgements.yaml" --target lexical --no-explain
expect_code 0 "$JUDY" issues "$SET.judgements.yaml" --target lexical
say "why does one query rank as it does"
expect_code 0 "$JUDY" why "$SET.judgements.yaml" "bookc" --target lexical
say "04-diagnose passed"

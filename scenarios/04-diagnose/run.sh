#!/bin/bash
# Stage 4: a result you did not expect. judy groups the misses and says why one query ranks as it does.
# The answer then decides: the rubric was wrong, or the request is (back to stage 2).
. "$(dirname "$0")/../lib.sh"
workspace
[ -f queries/lexical.good.json ] || bash "$(dirname "$0")/../03-battle-harden/run.sh" || exit 1
cp queries/lexical.starter.json queries/lexical.json
say "the starter request: what are the real misses, grouped by what they share"
expect_code 0 "$JUDY" issues --target lexical
expect_in 'real misses'
say "why does one of them rank as it does"
expect_code 0 "$JUDY" why "$SET.judgements.yaml" --query "bookc" --target lexical
say "the rubric is right, so the request is wrong: adopt the good request from stage 2"
cp queries/lexical.good.json queries/lexical.json
expect_code 0 "$JUDY" issues --target lexical
say "04-diagnose passed"

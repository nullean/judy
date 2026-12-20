#!/bin/bash
# Stage 1: start from nothing. A vanilla query, a judged set, a score that says where it misses.
. "$(dirname "$0")/../lib.sh"
workspace
# a re-run starts from the request judy init wrote, not the one stage 2 adopted
[ -f queries/lexical.starter.json ] && cp queries/lexical.starter.json queries/lexical.json
rm -f "$SET".* queries/lexical.starter.json queries/lexical.good.json
say "write the rubrics: the typed query, the page the whole word finds first, and what the person means"
printf '%s\n' "$PREFIX_QUERIES" | while IFS=: read -r typed meant; do
  id="$("$JUDY" add "$meant" --set scratch --create --target lexical --pool 1 2>&1 | awk '/^  [0-9]+ / {print $1; exit}')"
  [ -n "$id" ] || fail "no page found for $meant"
  "$JUDY" add "$typed" --set "$SET" --create --match "$id" --why "The person typed the start of '$meant'. Any page for $meant is right." >/dev/null || fail "add $typed"
done
rm -f scratch.*
say "let the LLM judge grade the pool of results"
expect_code 0 "$JUDY" judge "$SET.judgements.yaml" --pool --max-calls 400
expect_in 'labelled [0-9]+ of'
say "score the vanilla query"
expect_code 0 "$JUDY" run "$SET.judgements.yaml" --target lexical --no-explain
score="$(printf '%s\n' "$LAST_OUT" | awk '/ndcg@10/ {print $2; exit}')"
echo "vanilla ndcg@10 = $score"
gt 0.8 "$score" || fail "the vanilla request scores $score; the scenario needs it to miss"
gt "$score" 0.05 || fail "the score $score is too low to be real"
say "01-bootstrap passed"

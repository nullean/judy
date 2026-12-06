# Find out what is wrong

The search "feels wrong" and you do not know where to look. You have a set and a target; if not, start with
[Get a first score from nothing](first-score.md).

```sh
judy run my.judgements.yaml --target prod
judy triage my.judgements.yaml --target prod
```

`triage` tells you which of five things is going on. Read the line about unjudged results first, then the bucket with the most
queries.

| What triage shows | What it means | Go to |
|---|---|---|
| most results unjudged | the set does not know most of what the search returns, so the misses are suspect | [The score looks wrong](score-looks-wrong.md) |
| many **stale** | the set points at pages that are not in the index | fix the set, then run again |
| many **not retrieved** | the right pages are not found at all | [The right page is missing](page-is-missing.md) |
| many **ranked low** | the right pages are found, just not first | [A query ranks the right page too low](ranks-too-low.md) |
| few misses, all fine | the search is good on this set | add harder queries, or [compare](did-my-change-help.md) a change |

Also look at the scorecard by group. judy tags every query with `words:1`, `words:2` or `words:3+`, and any tags your set gives
it. A search that is good on long questions and poor on one-word queries shows up there, and it points to a different cause than
a search that is poor everywhere.

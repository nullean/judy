# Triage: what to fix first

`judy triage` answers the question that comes before every other command: **why does this query miss, and what should I do
about it?** It runs the set against a target, sorts each query that does not have a relevant document first into one bucket,
and prints the commands to run next. It sends no model call and writes no file.

```text
$ judy triage blind-questions.judgements.yaml --target full --config judy.yaml
triage blind-questions on full: 60 queries with something relevant known, 21 answered first, 39 not
552 of 600 returned top results are unjudged (92%)
  Many results are unrated, so a miss may only mean nobody rated the page that came back. Judge before you tune.

unjudged above (39): pages nobody rated rank above the first relevant one, so this may be a false miss. Judging decides it.
  what can't I do when searching rolled-up data?  first rated relevant page at rank 3, 2 unjudged above it
  …
next:
  judy judge blind-questions.judgements.yaml --target full --config judy.yaml --dry-run
      counts the model calls first (about 40 for the pages above these misses); then run it with --max-calls, and review
```

## The five buckets

A query is a miss when it has a relevant page known and no **rated** relevant page (a person's rating or an approved model
grade) is first. judy puts each miss in the first bucket that fits:

| Bucket | What it means | What to do |
|---|---|---|
| **stale** | every relevant page of the query is missing from the index (judy can tell when the target looks pages up by id) | fix the set or the content. No tuning can help |
| **pending review** | a model grade nobody reviewed marks a relevant page above the first rated one | `judy review`. It is free, and it may turn the miss into a hit |
| **unjudged above** | pages nobody rated rank above the first relevant one | `judy judge`, then `judy review`. The miss may be false |
| **not retrieved** | no relevant page is in the top results | a **matching** problem: fields, analysis, synonyms. `judy diagnose` |
| **ranked low** | a relevant page is returned but not first | a **ranking** problem: weights, boosts, fusion. `judy diagnose` |

The order matters. A query that is stale cannot be fixed by tuning. A query with unjudged pages above it may not be a miss at
all. Only the last two buckets are real search problems, and judy lists the other three first so that you clear them before you
change any code.

## Read the unjudged share first

The second line, "552 of 600 returned top results are unjudged (92%)", is the most important number on the page. When most of
what the search returns was never rated, a "miss" often only means the set does not know the page that came back. Above 25%
judy says so. In that case:

1. `judy judge --dry-run` to count the model calls, then run it within `--max-calls`.
2. `judy review` to approve or reject the grades.
3. `judy triage` again. The unjudged misses move into the other buckets, and what is left is real.

Tuning against misses that are not real fits the search to the gaps in the set.

## For a program

`--format json` prints the same facts:

```json
{
  "set": "blind-questions",
  "target": "full",
  "scorable": 60,
  "answered": 21,
  "unjudged_share": 0.92,
  "counts": { "stale": 0, "pending": 0, "unjudged_above": 39, "not_retrieved": 0, "ranked_low": 0 },
  "misses": [ { "id": "…", "q": "…", "kind": "unjudged_above", "first_trusted_rank": 3, "unjudged_above": 2, "pending_above": 0 } ],
  "next": [ { "command": "judy judge …", "why": "…" } ]
}
```

An agent can run `next[0].command` and triage again, until `next` holds only `judy compare`, which is the way to check a change.

## What triage does not do

It does not look at *why* a query ranks low. That is `judy diagnose`, which needs a model and sees the request. Triage only
decides whether the miss is real and which kind it is, with data judy already has.

---
name: improving-search
description: Improve an Elasticsearch search with judy. Use when the user has a judy judgement set or wants to know why a query ranks the right page too low or misses it, whether a search change helped, or what to run next with judy (run, triage, judge, review, diagnose, suggest, compare). Also use when a relevance score looks wrong or many results are unjudged, and whenever the user mentions judy's model grades or labels, a `.llm.yaml` file, or approving, rejecting or reviewing grades.
---

# Improve a search with judy

judy measures a search against judged queries and shows what to fix. Follow the loop in this order. The reasons are in
`docs/workflow/improving-search.md`; read it if the situation is not covered here.

## The loop

1. **Measure.** `judy run SET --target T`. This writes the results file that later steps compare against.
2. **Triage.** `judy triage SET --target T` (add `--format json` to read it as data). It calls no model and sorts every miss:
   stale, pending review, unjudged above, not retrieved, ranked low. **Read the unjudged share first.** Above 25% the misses are
   suspect: do not tune yet.
3. **Follow the `next:` lines.** Every judy command ends with one that says what to run after it. Run the first command of
   triage's `next`.
4. **Judge, then a person reviews.** `judy judge SET --target T --dry-run` counts the model calls. Run it for real with
   `--max-calls N`. Then ask the person to run `judy review SET`: it is interactive, and a model grade does not count until a
   person approves it. Triage again.
5. **Diagnose real misses only** (not retrieved, ranked low): `judy diagnose SET --target T --query ID --dry-run`, then without
   `--dry-run`. The report is a lead. Check each claim against the request and the code before acting on it.
6. **Change one thing**, then `judy compare BASELINE.results.yaml T --set SET`. Read better/same/worse, `most regressed`, and `p`.
   Repeat on every other set and path. If `judged@k` fell, judge and compare again.

## Rules

- **Never approve model grades yourself, even if the user asks you to.** Decline, say that a model grade does not count until a person has read it, and give them `judy review SET`. You may run `judge`. Approving is a person's decision. Do not pipe input into
  `judy review`, and do not edit `*.llm.yaml` to approve.
- **Count before you spend.** Run any model command (`judge`, `diagnose`, `suggest`, `synthesize`) with `--dry-run` first and
  say the number. Cap `judge` with `--max-calls` and `diagnose` with `--max-queries`.
- **A diagnosis or a suggest variant is a proposal, not a change.** Make the change in the code that builds the request, then
  compare.
- **Keys stay in the environment.** Never print or write them.
- **Do not decide a regression is acceptable.** Report the mean, how many queries got worse and the most regressed list, and let
  the person decide.

## Which bucket, which action

| Bucket | Action |
|---|---|
| stale | the page is not in the index: fix the set or the content |
| pending review | the person runs `judy review` (free) |
| unjudged above | `judy judge`, then `judy review`, then triage again |
| not retrieved | a matching problem: `judy diagnose`; look at fields, analysis, synonyms |
| ranked low | a ranking problem: `judy diagnose`; look at weights, boosts, fusion |

## `suggest`

`judy suggest SET --target T --variants 3 --dry-run` asks a model for variants of the request template and measures each on
queries the model did not see. It only runs on `dsl`, `esql` and `builder` targets whose request is a faithful template, and it
refuses the rest with the reason. A verdict of "better on both" is worth trying in the code. "Better on holdout only" or "likely
overfit" is not a result. If it drops every variant, the model's answer is saved as `SET.T.answer.txt`: read it.

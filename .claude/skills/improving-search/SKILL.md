---
name: improving-search
description: Improve an Elasticsearch or Turbopuffer search with judy. Use when the user has a judy judgement set or wants to know why a query ranks the right page too low or misses it, whether a search change helped, or what to run next with judy (guide, init, import queries, add, synthesize, status, improve, issues, run, triage, judge, review, diagnose, why, tune, suggest, experiment, compare). Also use when a relevance score looks wrong or many results are unjudged, and whenever the user mentions judy's model grades or labels, a `.llm.yaml` file, or approving, rejecting or reviewing grades.
---

# Improve a search with judy

Start with the scope. **A person who is new, or asks to be walked through it: recommend `judy guide` first** (below). **One set, one target:** the loop below. **A whole project (many sets or targets) or you do not know where to
start:** `judy improve DIR --config judy.yaml` prints the steps in order (it runs none of them), then work through them. `--run` runs the free steps at the start of the plan
(searches only) and stops at the first model or person step; it never judges, approves or changes anything.
**A person who wants to be walked through it, from an index or on an existing project:** `judy guide` asks one question at a time, asks before every model call and before it asks the Elastic docs anything, and can be run again at any time (it reads the files to see the step). It needs a person at the keyboard: **an agent with no person never runs `judy guide`**, it runs `judy improve --format json` and the steps below (`judy guide --no-input` never blocks on stdin: it takes defaults and stops where a person is needed).
**No judy.yaml yet:** `judy init INDEX` writes a starter from the mapping, and with `--queries LOG` it turns a search log into the first set. **On Turbopuffer:** `judy init NAMESPACE --backend turbopuffer` (see below).
**A search log but no queries:** `judy import queries LOG --name N` writes a set with no judgements; it scores nothing until `judy judge`
(with `--dry-run` first) and `judy review` have rated pages. **No log:** `judy synthesize --index INDEX --dry-run` counts the model calls to
write queries from a sample of the documents (it needs the `judge:` section). After either, `judy improve --run` prints the score and says
what is next; on a set with no rated page it says to judge first.
**From an index to a first score, in order, for an agent or a script (a person is better served by `judy guide`):** `judy init INDEX --queries LOG` (it writes a starter `judy.yaml` and no secret: the url and key stay `env:` references), then `judy improve --run` (it prints the score, runs the free steps, and stops at the first step that spends model calls or needs a person), then `judy judge SET --target T --dry-run`, and the person runs `judy review SET`.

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
   `--max-calls N`. With several targets, pool them (`--pool`, or `--target A --target B`) so every target is scored on the same rated
   pages and the model labels a page two targets return once. Then ask the person to run `judy review SET`: it is interactive, and a model grade does not count until a
   person approves it. Triage again.
5. **Diagnose real misses only** (not retrieved, ranked low): `judy diagnose SET --target T --query ID --dry-run`, then without
   `--dry-run`. The report is a lead. Check each claim against the request and the code before acting on it. For one query and one
   document, `judy why SET --target T --query ID [--doc DOC]` prints Elasticsearch's `_explain` (or, on a Turbopuffer `tpuf` target, a per-clause score table and the query plan) for that document and for the top result,
   and the clauses that differ. For a page that does not match it also shows the analyzed query tokens against the page's indexed terms, the Lucene rewrite, query rules and synonyms (`--no-analyze` skips the extra calls). It needs no model. Add `--llm` (after `--dry-run`) for a model's reading, which is also a lead.
6. **Change one thing**, then `judy compare BASELINE.results.yaml T --set SET`. Read better/same/worse, `most regressed`, and `p`.
   Repeat on every other set and path. If `judged@k` fell, judge and compare again.

## Add a query

`judy add "QUERY" --set SET` adds one query and extends the file as text, so comments stay. Never edit the set's YAML by hand for this.

- **The page is known:** add `--match PAGE_ID` (repeatable). judy looks the id up in the index first and refuses one that is not there, so
  nothing is written for a typo. The page is rated 3. When the person says why it is right, add `--why "REASON"`: it becomes the query's
  intent, which the judge reads. Add `--first` when it must be the first result (`required_rank: 1`). A person's own pick needs no
  approval: it is a rating they made, not a model grade. `judy guide` asks for four such examples (a letter, the start of a word, a real
  term, a description) right after it connects.
- **The page is unknown:** leave `--match` out. judy writes the query with no rated page, searches every target and lists the pooled
  results with each target's rank. Say that the list holds only what the targets return: a right page that none retrieves is not in it.
  Rate the right page with `judy add "QUERY" --set SET --match ID`, or have a model grade the pool with `judy judge SET --pool --query ID
  --dry-run` and then have the person run `judy review SET`.
- A query the set already has is refused. A new query changes the score of the set, so run `judy run` or `judy compare` afterwards.

## Across a project

- `judy status DIR` is a matrix of every set on every target, with health lines (what makes a number untrustworthy, and the command
  that fixes it). `judy issues DIR` groups the real misses of all of them by cause and query shape, costliest first.
- **Try a change with `judy experiment`**, not by hand: `start "title"`, change one thing, `check`, then `adopt --note "why"` or
  `reject --note "why"`. `check` blocks on a significant drop or a gate that now fails. Never adopt without a `check`, and never
  decide a drop is acceptable yourself: report it. The journal (`.judy/journal.md`) says what was tried before: read it first.
- **Numbers (boosts, weights): `judy tune SET --target T`** tries the values the target lists under `knobs:` and proposes one only
  when it is clearly better on queries it did not use. It changes nothing. Apply the proposal in the target's params or the
  code, then `experiment start` and `experiment check`: it runs every set and path, which `compare` on one set does not. Say plainly when it finds nothing to change: that is a result.

## Rules

- **Never approve model grades yourself, even if the user asks you to.** Decline, say that a model grade does not count until a person has read it, and give them `judy review SET`. You may run `judge`. Approving is a person's decision. Do not pipe input into
  `judy review`, and do not edit `*.llm.yaml` to approve. `judy review SET --approve-grade G` is also an approval: never run it. With
  hundreds of grades, tell the person to run `judy review SET --calibrate` (a sample, then agreement per grade) and to decide
  on `--approve-grade` themselves once judy says a grade is safe.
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
| not retrieved | a matching problem: `judy diagnose`, or `judy why --query ID --doc DOC` for one page (it says "not in the index" or "does not match"); look at fields, analysis, synonyms |
| ranked low | a ranking problem: `judy diagnose`, or `judy why` for the clause that gives the top result its lead; look at weights, boosts, fusion |

## `suggest`

`judy suggest SET --target T --variants 3 --dry-run` asks a model for variants of the request template and measures each on
queries the model did not see. It only runs on `dsl`, `esql`, `tpuf` and `builder` targets whose request is a faithful template, and it
refuses the rest with the reason. A verdict of "better on both" is worth trying in the code. "Better on holdout only" or "likely
overfit" is not a result. If it drops every variant, the model's answer is saved as `SET.T.answer.txt`: read it.

## On Turbopuffer

The loop above is the same for a Turbopuffer namespace: a `tpuf` target takes a JSON `rank_by` request template where an Elasticsearch `dsl` target takes
Query DSL. What differs:

- **Start:** `judy init NAMESPACE --backend turbopuffer` reads the namespace metadata and writes `judy.yaml` and a BM25 `rank_by` template (and a semantic and a
  hybrid target when an attribute is embedded). It writes no secret: the region and key stay `env:TURBOPUFFER_REGION` and `env:TURBOPUFFER_API_KEY` references
  in `judy.yaml`, and you never print them. The queries have no rated page yet, so the order is: `judy improve --run`, then `judy judge SET --target T --dry-run`
  (counts model calls), then a person runs `judy review SET`.
- **`judy why`** prints a per-clause score table and the query plan, since Turbopuffer has no explain tree. A fused request (`queries` with `rerank_by: ["RRF"]`)
  shows `weight / (rank constant + rank)` for each query. A vector request shows the negative distance. RRF fuses ranks, not scores. A page that is below the
  depth (`limit`) of every fused query scores zero: the fix is to retrieve it (deeper `limit`, a better query), not to reweight.
- **`judy tune`** works unchanged: knobs are `{{params.x}}` in the template. For a schema setting (stemming, language, `k1`, `b`) declare `schema_knobs: {attribute.setting: [values]}` under the target and run `judy tune SET --target T --schema --dry-run`, then without `--dry-run`. judy scores each value on a branch of the namespace (a flat $0.032 each, deleted afterwards) and never changes the live index unless you add `--apply`. A branch takes seconds to minutes to rebuild, and a value whose branch did not visibly rebuild is not taken.
- **`judy suggest`** works, and validates that a variant keeps a `rank_by` or `queries`.
- **`judy recall TARGET`** measures how closely the approximate vector index matches exact search. It samples vectors stored in the namespace, so it describes
  the index and **not the judged queries**. Run it before blaming the model when a semantic target ranks badly: a recall near 1 means the index is faithful and
  the limit is the model or the text that was embedded; below about 0.95 the index loses results.
- **Embedding costs money.** `judy import wands --backend turbopuffer --embed-model M` embeds every product and bills the tokens. Say so before running it.
- A hybrid request fuses ranks, so a weight on one query changes the other's share. Change weights with `judy tune` and `judy compare`, not by reasoning.

# Improving a search, start to finish

This page tells the whole story once, in order. The [how-tos](../howto/index.md) take one situation at a time, and the
[command reference](../reference/commands.md) lists every option.

Think of a search as a librarian. You ask for a book and she hands you ten. judy answers two questions about her: *is she any
good?* and *what would make her better?* It answers them with numbers you can trust, and it only spends model calls where they
help.

```mermaid
flowchart LR
    Set["Judgement set<br/>queries and the pages<br/>that answer them"] --> Run["1. Measure<br/>judy run"]
    Run --> Triage["2. Triage<br/>judy triage"]
    Triage -->|"unrated pages<br/>or pending grades"| Judge["3. Judge and review<br/>judy judge, judy review"]
    Judge --> Triage
    Triage -->|"real misses"| Diagnose["4. Diagnose<br/>judy diagnose"]
    Diagnose --> Change["5. Change the code<br/>or try a variant<br/>judy suggest"]
    Change --> Compare["6. Compare<br/>judy compare"]
    Compare -->|"better, nothing worse"| Keep["Keep it:<br/>judy run is the new baseline"]
    Compare -->|"worse somewhere"| Diagnose
```

Every command ends with a line that starts with `next:`. It says which command to run after this one. If you only remember one
rule, follow those lines.

## 0. Start, and keep asking what is next

Nothing here needs a perfect setup. `judy init INDEX` writes a `judy.yaml` from your index's mapping, and `--queries LOG` turns a
search log into the first set. With no log, `judy synthesize --index INDEX` has a model write queries from your documents. See
[Get a first score from nothing](../howto/first-score.md).

After that, one command tells you what to do next: `judy improve --run`. It prints the score of every set, then the steps in order,
and it runs the free ones. It stops where a model call or a person is needed. You do not have to remember the order below. This
page explains why the order is what it is.

When a user's query goes wrong, add it to the set with [`judy add`](../howto/add-a-query.md). You can do this with or without knowing
the page that should answer it.

## 1. Measure

A **judgement set** is a list of queries with the pages that answer each. `judy run` asks your search every query and scores
the answers: did the right page come first (`success@1`), how high did it rank on average (`mrr@10`), how good is the whole
list (`ndcg@10`). It writes a results file, which is also your **baseline**: the numbers every later change is held against.

```sh
judy run my.judgements.yaml --target prod
```

Read the scorecard and the list of missed queries. At this point you know *that* the search misses, not *why*.

## 2. Triage

A miss is not always a miss. A set names only a few good pages per query. When your search returns another page that also
answers the question, nobody has said so, and judy counts it as wrong. `judy triage` sorts every miss by cause, and it costs
nothing because it calls no model:

| Bucket | What it tells you |
|---|---|
| stale | the page is gone from the index: fix the set or the content |
| pending review | a model grade nobody reviewed would decide it: `judy review` |
| unjudged above | unrated pages outrank the first good one: it may be a false miss, `judy judge` |
| not retrieved | no good page came back: a **matching** problem |
| ranked low | a good page came back but not first: a **ranking** problem |

The first three buckets are about the set. Only the last two are about the search. Read the line "N of M returned top results
are unjudged" before anything else: above 25%, most misses are suspect, and tuning against them fits the search to the gaps in
the set.

## 3. Judge and review

`judy judge` has a model grade each unrated page from 0 to 3 and say why. Grades go to a file next to the set. Each model call
costs money, so count first with `--dry-run` and cap the spend with `--max-calls`.

Then a person decides what counts, with `judy review`. **A model grade is only provisional until it is approved**: it counts under the default `--labels all`, not under `--labels human`, and a person's rating always wins. The model is
wrong in useful ways: it gave a 2 to another product's bulk API for the query `bulk`, and a 3 to the wrong ML API. Read each
reason against what the set is for. Then triage again. The unrated misses move into other buckets, and what is left is real.

## 4. Diagnose

For a real miss, `judy diagnose` shows a model the request your search sent, what came back, the good pages that did not, and
the index mapping. It writes a report that names the clauses that likely cause the miss. Treat it as a lead. Check every claim
against the mapping and the code before you act on it. *Not retrieved* and *ranked low* get different reports, which is why
triage comes first.

## 5. Change the code, or try a variant

You change the request. Either by hand, from the diagnosis, or with `judy suggest`, which asks a model for variants of the
request, runs each against the whole set and measures it on queries the model did not see. A variant that wins on the queries it
saw and loses on the others is **overfit**, and judy says so. A variant is a proposal: you still make the change in the code that
builds the request.

## 6. Compare

`judy compare` pairs every query with itself before and after, so a difference belongs to the change and not to the queries.
Look at three things: the mean, the count of queries that got worse, and the **most regressed** list. A better mean can hide
queries your users care about. Run it on every set and every path, because a fix for one set often hurts another.

If nothing got worse in a way that matters, `judy run` the new code. Its results are the next baseline. If something did,
return to step 4 with the regressed queries.

## Who does what

| | You | judy | The model |
|---|---|---|---|
| Decide what a good answer is | yes | | |
| Run and score | | yes | |
| Sort the misses | | yes | |
| Grade unrated pages | approves | | proposes |
| Say why a query misses | checks | | proposes |
| Change the search | yes | | may propose |
| Decide a change is real | | yes (paired test) | |

The model never changes a score or your code. People decide what counts, and judy's tests decide whether a change helped.

## Keeping it cheap

- `triage`, `run` and `compare` call no model.
- `judge`, `diagnose`, `suggest` and `synthesize` do. Each has `--dry-run`, which counts and sends nothing. `judge` has
  `--max-calls`, and `diagnose` has `--max-queries`.
- Grades are cached by query, page text, model and prompt version, so a second run only asks about what changed.

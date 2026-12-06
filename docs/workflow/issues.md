# Issues: patterns across queries

`judy triage` shows the misses of one set on one target. That is where you start, but it is the wrong size for deciding what
to change: a search fix helps a *kind* of query, and the kind shows up across sets. `judy issues` runs every set on every
target and groups the real misses by what they have in common. It sends no model call.

```text
$ judy issues relevance --config relevance/judy.yaml
issues: 74 real misses in 5 groups, costliest first (impact = ranks from the top, summed)
212 more misses are not real yet (stale, pending review or unrated above): judy status says how to settle them.

1. not retrieved (matching), names and identifiers: 18 queries in 3 cells, impact 180
     api-first-hits on api
     keyword-style-queries on full
     keyword-style-queries on navigation
     e.g. "indices.put_mapping"
     e.g. "_source filtering"
     judy diagnose relevance/api-first-hits.judgements.yaml --target api --config relevance/judy.yaml --query put-mapping --dry-run
2. ranked low (ranking), questions: 21 queries in 2 cells, impact 73
     …

next: run the first command above, without --dry-run once the count looks right. …
```

The numbers are illustrative.

## What it groups by

Only **real** misses are grouped: *not retrieved* (no relevant page is in the top results: a matching problem) and *ranked low*
(a relevant page is there but not first: a ranking problem). Stale queries, misses behind unrated pages and misses waiting for
review are counted on the second line and left out, because tuning cannot fix them. [Settle them first](triage.md).

Within a cause, a query's **shape** comes from how it is written:

| Shape | A query that… |
|---|---|
| names and identifiers | has a word with an underscore, a dot inside it, or digits mixed with letters: `indices.put_mapping`, `_source`, `v8x` |
| questions | ends with `?` or starts with a question word: `what is a shard` |
| one word | is a single word |
| two or three words | is a short phrase |
| long phrases | is four or more words that are not a question |

The shape is a cheap proxy for "what these queries have in common". It is not a model's reading of the queries. It is wrong
sometimes, and it never invents a group the queries do not support. When two groups are really one cause, `diagnose` shows
that, so the groups are where to point it.

## Impact

Impact is the sum, over the misses in a group, of how far the first relevant page is from rank 1. A page at rank 4 counts as 3.
A page that is not returned counts as 10. So a group of a few queries that are nowhere near the top outranks many queries that
are one place off. The group is ranked by impact, then by size.

## What to do with an issue

Each issue ends with a `diagnose` command for its worst cell, with the group's worst queries together and `--dry-run`. One call
sees them all, which says more than one query at a time: a clause that fails for three similar queries is a cause, and one that
fails for a single query may be an accident. Read the diagnosis as a lead and check it against the request. Then change one
thing and use [experiment](experiment.md), because a fix for one group often hurts another.

## For a program

`--format json` prints `issues` (each with `kind`, `shape`, `impact`, `queries` and the `diagnose` command) and `not_real`.

## Cost

It costs one run of every query on every target and no model call. Narrow it with `--target` and `--directory`.

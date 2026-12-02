# judy

**Know whether a search change made search better, before your users tell you.**

judy scores a set of judged queries against your search, compares a baseline with a candidate query by query, and tells
you whether the difference is real or noise. It is one native binary that runs the same way on a laptop and in CI.

```text
$ judy compare lexical hybrid --set wands.judgements.yaml
ran 480 queries against lexical in 12.7s
ran 480 queries against hybrid in 15.9s
ndcg@10: lexical -> hybrid over 479 paired queries
  mean 0.594 -> 0.662  (+0.068)
  241 better, 142 same, 96 worse   p = 0.0001 (a real difference at 5%)
```

That is a real run on WANDS, Wayfair's public product search dataset: 480 queries, 42,994 products and 231,873 human
judgements, against an Elasticsearch Serverless project.

## What it is for

- **Metrics you can trust.** nDCG, MRR, ERR, Success@k, Precision@k, Recall@k and Judged@k. On the validation set judy's mean
  nDCG@5 is `0.9237767155100333`; Elasticsearch's `_rank_eval` says `0.923776715535`.
- **Differences, not just scores.** Paired per query, with the most improved and most regressed queries and a randomization test.
- **Your search, however you build it.** Query DSL, ES|QL, an HTTP API, a TREC run file, or your own query-building code run as a
  process. See [dynamic query building](workflow/dynamic-queries.md).
- **Lexical, semantic and hybrid.** judy works out how each query was answered and shows whether a router pays off. See
  [modes](concepts/modes.md).
- **An LLM that helps without grading its own homework.** The [judge](workflow/judge.md) never sees the request;
  [diagnose and suggest](workflow/diagnose-suggest.md) see the request and the index mapping, and every proposal is measured on
  queries the model never saw.
- **Built for CI.** [Gates and exit codes](workflow/ci.md) that mean something.

## Where to start

| If you want to | Read |
|---|---|
| see it work in a minute, with no cluster | [Getting started](getting-started/index.md) |
| run it on real data against Elasticsearch | [Against Elasticsearch](getting-started/elasticsearch.md) |
| understand the pieces | [Concepts](concepts/index.md) |
| gate a pull request | [In CI](workflow/ci.md) |
| measure queries your application builds | [Dynamic query building](workflow/dynamic-queries.md) |
| look up a command or an option | [Reference](reference/index.md) |

:::{note}
judy is pre-release and is not on NuGet yet. Build it from source for now: see [Getting started](getting-started/index.md).
:::

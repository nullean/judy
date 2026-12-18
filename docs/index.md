# judy

**Measure, judge and improve your Elasticsearch or Turbopuffer search.**

judy scores your search against queries that people have rated. It asks an LLM to rate the results nobody has rated. It tests
every change before you ship it, and it tells you if the change is real. It runs on your laptop and in CI, as one native binary.

```text
$ judy compare lexical hybrid --set wands.judgements.yaml
ran 480 queries against lexical in 12.1s
ran 480 queries against hybrid in 15.4s
ndcg@10: lexical -> hybrid over 479 paired queries
  mean 0.594 -> 0.661  (+0.067)
  244 better, 146 same, 89 worse   p = 0.0001 (a real difference at 5%)
```

That is a real run on WANDS, a public example dataset: 480 rated queries and 42,994 products, in an Elasticsearch Serverless
project. judy works with any index, alias or data stream. It is built for Elasticsearch, and it also scores any search API over
HTTP and the run files that other tools write (TREC format). New terms? See the [glossary](concepts/glossary.md).

## What it does

- **Measures.** judy reports seven scores per search, including [nDCG and MRR](concepts/metrics.md). It checked them against
  Elasticsearch's `_rank_eval`: the mean nDCG@5 is `0.9237767155100333` in judy and `0.923776715535` in Elasticsearch.
- **Compares.** Each query is scored on both versions. judy lists the queries that got better and worse, and a
  [permutation test](https://en.wikipedia.org/wiki/Permutation_test) says if the difference is real.
- **Judges.** The [LLM judge](llm/judging.md) rates the results nobody has rated. It never sees your search request.
- **Improves.** [Diagnose](llm/diagnose.md) and [suggest](llm/suggest.md) see the request and the index mapping. judy tests every
  proposal on queries the model never saw.
- **Fits your search.** Query DSL, ES|QL, or [your own query-building code](workflow/dynamic-queries.md). judy also works out how
  each query was answered, so you can see if a [router](concepts/modes.md) pays off.
- **Gates CI.** A score below the gate exits with code 1. See [CI](workflow/ci.md).

## Where to start

| If you want to | Read |
|---|---|
| see it work in a minute, with no cluster | [Getting started](getting-started/index.md) |
| run it on real data against Elasticsearch | [Against Elasticsearch](getting-started/elasticsearch.md) |
| understand the pieces | [Concepts](concepts/index.md) |
| fix a specific problem with your search | [How-to guides](howto/index.md) |
| follow the whole loop in order | [Improving a search, start to finish](workflow/improving-search.md) |
| gate a pull request | [In CI](workflow/ci.md) |
| measure queries your application builds | [Dynamic query building](workflow/dynamic-queries.md) |
| look up a command or an option | [Reference](reference/index.md) |

:::{note}
judy is a 0.x release. Install it with `brew install nullean/tap/judy`, `npm install -g @nullean/judy` or `dotnet tool install -g Nullean.Judy.Cli`: see [Getting started](getting-started/index.md).
:::

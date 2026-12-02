# Metrics

Every `judy run` reports the same seven numbers at depth `k` (the set's `k`, or `--k`): `success@1`, `success@3`, `mrr`, `ndcg`,
`recall`, `err` and `judged`. A metric looks only at the ranked list of document ids a target returned and at the judgements, so
it scores every kind of search the same way.

| Metric | Reads as |
|---|---|
| `success@k` | 1 if any relevant document is in the top k, else 0 |
| `precision@k` | the share of the top k that is relevant |
| `recall@k` | the share of the relevant documents that is in the top k |
| `mrr@k` | the reciprocal rank of the first relevant document |
| `ndcg@k` | graded gain `2^grade - 1`, discounted by rank, normalised by the best possible ordering of every judged document |
| `err@k` | expected reciprocal rank: how likely a searcher is to stop at each result |
| `judged@k` | the share of the top k that has a judgement of any grade |

Scorecards print the mean over scorable queries. `precision@k` is not in the default set, but you can ask for any metric by name,
written `kind@k` (`precision@5`, `ndcg@20`), in a set's `gates` and with `judy compare --metric`.

## Which one to look at

- **`ndcg@k`** is the one to optimise when your judgements are graded: it rewards putting the best result first and punishes a
  great result buried at rank 8.
- **`success@1`, `success@3`** answer "did the searcher see something right at the top", which is often the user's experience.
- **`mrr@k`** is the same question as an average rank.
- **`recall@k`** is low whenever a query has more relevant documents than `k`. WANDS has up to hundreds per query, so
  `recall@10` of 0.057 is not a failure.
- **`err@k`** models a searcher who stops once satisfied. It agrees with nDCG on most changes and disagrees where a perfect result
  at rank 1 matters more than a good list.

## Judged@k: the metric that guards the others

A document the target returns that nobody judged counts as not relevant. If a new target returns many documents your set has
never seen, its metrics are understated and the comparison is unfair. `judged@k` says how much of the top k has a judgement:

```text
  ndcg@10    0.594
  judged@10  0.865
```

`judy compare` prints a warning when the two sides judged noticeably different shares of their top results (a gap of 0.10 or
more). Semantic and hybrid retrieval surface unjudged documents most; `judy judge` fills the gaps.

## Queries with no relevant document

A query whose judgements contain no relevant document cannot be scored by relevance metrics. judy counts it (`480 (479 scorable)`)
and leaves it out of the means.

## Validated against Elasticsearch

judy's metrics were checked against Elasticsearch's own `_rank_eval` API on the same index, queries and judgements: the mean
nDCG@5 is `0.9237767155100333` in judy and `0.923776715535` in Elasticsearch, a difference in the eleventh decimal place.

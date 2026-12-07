# Search got worse and you have no judgements

Something changed (a deploy, a new analyzer, a reindex) and people say the search is worse. You have no judged queries. This
page is the fastest honest way to find out, and says what you cannot find out.

## What you need

The **old behaviour must still be runnable**: as a second target in `judy.yaml` (the old index or alias, or the old request
template), or as a results file you saved before. If it is gone, you cannot measure the change. Save a baseline now so the next
one can be measured: [Did my change help?](did-my-change-help.md).

## 1. Take real queries

Use your search log, because the queries that matter are the ones people typed:

```sh
judy import queries search-log.txt --name worse --max 150 --min-count 2
```

See [Start from your query log](query-log.md).

## 2. Rate what both versions return

Pool the two targets so neither is scored only on pages it found itself, and count the model calls first:

```sh
judy judge worse.judgements.yaml --target old --target new --dry-run
judy judge worse.judgements.yaml --target old --target new --max-calls 300
```

## 3. Check where the model can be trusted

```sh
judy review worse.judgements.yaml --calibrate
```

Read the report and approve only the grades it says are safe; read the rest. See
[Trust the model's labels in bulk](calibrate-labels.md).

## 4. Compare

```sh
judy compare old new --set worse.judgements.yaml --labels all
```

You get the mean for each version, how many queries got better, stayed the same and got worse, and a p-value. Read the worse
queries first: they say what broke. See [Compare](../workflow/compare.md).

## What you can and cannot say

- You can say which version scores higher **on these queries, by these ratings**, and which queries moved.
- You cannot say how good either version is in absolute terms: a score depends on the queries and the ratings.
- Anything that rests on grades nobody reviewed is a lead, not a finding. Say so when you report it.
- A small set says little: see [how far to trust it](../workflow/compare.md#how-far-to-trust-it-on-a-small-set).

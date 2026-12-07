# Did my change help?

You changed how the search builds its request, or its weights, or the mapping. This guide tells you whether the change is real,
whether it hurt something, and what to do with the answer. It calls no model.

## The short way: one experiment

If you have more than one set, or you want the reason kept, use [`judy experiment`](../workflow/experiment.md). It runs every set
on every target, pairs each query with itself, blocks a change that is significantly worse or breaks a gate, and records why:

```sh
judy experiment start "title boost 3 to 4"
# change the search
judy experiment check
judy experiment adopt --note "better on questions, no regression"    # or: reject --note "..."
```

The rest of this page does the same by hand for one set, which is also the way to look closer at a single comparison.

## Before the change: keep a baseline

```sh
judy run my.judgements.yaml --target prod
```

This writes `my.prod.results.yaml`. Keep it (commit it, or copy it). It is the "before".

## After the change: compare

```sh
judy compare my.prod.results.yaml prod --set my.judgements.yaml
```

judy runs the target again now, pairs every query with itself, and prints:

```text
ndcg@10: my.prod.results.yaml -> prod over 60 paired queries
  mean 0.578 -> 0.601  (+0.023)
  14 better, 40 same, 6 worse   p = 0.11 (not distinguishable from noise)

most improved
   +0.612  0.388 -> 1.000  reindex
most regressed
   -0.431  1.000 -> 0.569  flush ML job
```

Read it in this order:

1. **better, same, worse.** A change that makes 6 queries worse is a trade, not a free win. Look at those queries.
2. **`most regressed`.** These are the queries your change broke. Decide whether you care about them.
3. **`p`.** Under 0.05 the mean moved by more than chance. Above it, you do not know yet: more queries help.
4. **"were sent a different search request".** You expect this for a change to the request. If it is non-zero when you changed
   something else, the change leaked.

## Check every set and every path

A fix that helps one set often hurts another. Run the same comparison on each:

```sh
for set in sets/*.judgements.yaml; do judy compare "${set%.judgements.yaml}.prod.results.yaml" prod --set "$set" --no-explain; done
```

## Decide

| You see | Do |
|---|---|
| better, none worse, p under 0.05 | keep it. `judy run` the new code: that is the new baseline |
| better, a few worse that you care about | change the idea, using the regressed queries as the test cases |
| no real difference | do not ship it for relevance. Keep it only if it is simpler or faster |
| worse | drop it |
| `judged@k` fell | the new version returns pages nobody rated. [Judge them](score-looks-wrong.md), then compare again |

## Gate it in CI

To stop regressions, pass `--max-regression 0.01` to `judy compare` (exit code 1 when the mean drops by more) or set gates in
the set. See [In CI](../workflow/ci.md).

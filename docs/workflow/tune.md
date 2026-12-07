# Tune: find a better value for a boost or a weight

Many search problems are a number: a title boost, a weight on the semantic part, a minimum score. `judy tune` tries the values
you list for each of them, and tells you which ones help on queries it did not use to choose. It needs no model, so it costs
only searches, and it never changes your configuration or your code.

## Declare the knobs

A knob is a parameter your target reads, with the values worth trying:

```yaml
targets:
  full:
    builder: {command: [dotnet, run, --project, essc, --, search, build-request]}
    params: {title_boost: 3}
    knobs:
      title_boost: [1, 2, 3, 4, 6]
      semantic_weight: [0.5, 1, 2]
```

A builder reads `params` as `JUDY_PARAM_TITLE_BOOST` and in the `params` object it receives. A template reads them as
`{{params.title_boost}}`. judy tries only the values you list, so the range is your decision, and a value that makes no sense
for the search is never sent.

## Run it

```text
$ judy tune authors.judgements.yaml --target full --config judy.yaml
ndcg@10 on full: 0.612; 69 training queries, 29 held out

title_boost (now 3)
  value          train                  holdout                verdict
  1              -0.021 (3w 9l, p=0.07) -0.012 (1w 4l, p=0.31) no gain
  4              +0.018 (8w 3l, p=0.09) +0.011 (4w 1l, p=0.22) better on both
  6              +0.022 (9w 5l, p=0.11) -0.019 (2w 5l, p=0.40) likely overfit: worse on holdout
  take title_boost = 4

semantic_weight (now the builder's default)
  …
  keep semantic_weight: no value is clearly better on both the training and the held-out queries.

Nothing was changed. The values that held on the held-out queries, as parameters of the target:
  title_boost: 4
next: these are proposals for this set only. judy experiment start, apply them … then judy experiment check to see every set.
```

The numbers are illustrative.

## How it decides

- **Coordinate ascent, one knob at a time.** For each knob it tries every listed value but the current one, with the other knobs
  at their current values. It takes the value with the best gain on the training queries **if** the verdict is *better on both*.
  Then it moves to the next knob with that value in place.
- **Small sets are thin.** The holdout is about 30% of the queries, so a set of 100 queries holds out about 30. A verdict on that few is
  weak: tune a set of at least 100 queries, and treat a holdout p-value above 0.2 as "no evidence either way".
- **Noise is not taken.** A gain whose paired test gives p of 0.10 or more on the training queries is shown as *better on both, but
  could be noise* and is not taken. Across dozens of values on many knobs some win by luck, and on a real project most small gains
  are luck: an honest run often ends with *nothing to change*, which says the weights are about right.
- **The holdout.** About 30% of the queries (`--holdout`) are set aside by a hash of the query id, the same on every run. A
  value that wins on the training queries and loses on the held-out ones is *likely overfit*, and is not taken. A set with fewer
  than four queries has no holdout, so nothing can be taken: judy would rather say nothing than suggest an overfit.
- **Paired comparison.** Each row is the paired comparison [compare](compare.md) uses: the mean change, wins and losses, and the
  randomization test's p. A gain with a large p is worth less than it looks.

## What to do with the result

It is a proposal for this set on this target. A weight that helps `authors` often hurts the navigation sets. So:

1. `judy experiment start "title boost 3 to 4"`.
2. Apply the values in the target's `params:` (or in the code, if the builder has its own default).
3. `judy experiment check`. It runs every set. Adopt only if nothing got significantly worse.

Tune on one set and check on another that was never used to choose a value: the honest test of a weight is a set it was not
chosen on.

## Limits

- It tries one knob at a time, so it can miss two knobs that only help together. List both in one run to see the combination
  that a single-knob step takes, or run it again after the first change.
- It tunes numbers. A change in the shape of the request is a job for [suggest](../llm/suggest.md) or a person.
- The builder has to read the parameter. A knob that nothing reads shows no difference on every value.

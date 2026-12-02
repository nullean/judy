# Comparing changes

`judy compare <baseline> <candidate>` pairs every query with itself, so a difference is a property of the change and not of the
queries. Each side is a results file, or a target to run now (which needs `--set`).

```text
$ judy compare lexical hybrid --set wands.judgements.yaml
ran 480 queries against lexical in 12.7s
ran 480 queries against hybrid in 15.9s
ndcg@10: lexical -> hybrid over 479 paired queries
  mean 0.594 -> 0.662  (+0.068)
  241 better, 142 same, 96 worse   p = 0.0001 (a real difference at 5%)
  479 queries were sent a different search request
  1 queries could not be paired

most improved
   +0.789  0.000 -> 0.789  donaldson teak couch
   +0.780  0.220 -> 1.000  black fluffy stool
   +0.738  0.000 -> 0.738  nautical platters
   +0.714  0.220 -> 0.934  desk for kids
   +0.712  0.000 -> 0.712  kitchen islands with seating

most regressed
   -0.721  0.950 -> 0.228  board game storage cabinet
   -0.569  1.000 -> 0.431  jordanna solid wood rocking
   -0.540  0.958 -> 0.418  malachi sled
   -0.476  0.706 -> 0.230  gurney  slade 56
   -0.427  0.801 -> 0.373  outdoor privacy wall
```

## Reading it

- **The mean** is the average difference in the metric over the paired queries (`ndcg@10` by default, or `--metric`).
- **Better, same, worse** count queries. A good mean with 96 worse queries is a change to look at before you ship, and the
  *most regressed* list is where to start.
- **`p`** comes from a two-sided paired randomization (sign-flip) test of the mean difference against zero: it asks how often
  a mean this far from zero appears when each query's difference is as likely to be positive as negative. With up to 16 pairs
  judy tries every sign pattern; with more it tries 10,000 random ones from a fixed seed, so **the answer is the same on every
  run**. With three queries a perfect improvement still gives `p = 0.25`, and judy says so:

  ```text
  3 better, 0 same, 0 worse   p = 0.25 (not distinguishable from noise)
  ```

- **"were sent a different search request"** counts queries whose request differs between the two sides, which is expected when
  you change the query and worth noticing when you did not.
- **"could not be paired"** counts queries only one side had, or that had no value in one of the runs (for example a query with no
  relevant documents).

## Options

| Option | Meaning |
|---|---|
| `--set <file>` | the judgement set; needed when a side is a target |
| `--config <file>` | the configuration file (default `judy.yaml`) |
| `--metric <kind@k>` | the metric to compare; defaults to the baseline's nDCG |
| `--labels all\|human` | for sides that run now: count cached LLM labels, or ignore them |
| `--max-regression <n>` | exit 1 when the candidate's mean is lower than the baseline's by more than `n` |
| `--format text\|md\|json` | the output |
| `--concurrency <n>` | how many queries run at once (default 4) |

## Comparing a parameter

A side can be `target:key=value`, which runs the target with one [tuning parameter](../concepts/targets.md#tuning-parameters)
changed:

```sh
judy compare full full:title_boost=5 --set wands.judgements.yaml
```

so a boost sweep is a loop of compares.

## Comparing against yesterday

Results files are plain files. Run the baseline once and keep it:

```sh
judy run set.yaml --target prod            # writes set.prod.results.yaml
git add set.prod.results.yaml              # or keep it as a CI artifact
judy compare set.prod.results.yaml candidate --set set.yaml
```

## Warnings you should believe

If the two sides judged noticeably different shares of their top results (a gap in `judged@k` of 0.10 or more), `compare` says
so, because the side with more unjudged documents is being scored unfairly. Run [`judy judge`](judge.md) and compare again.

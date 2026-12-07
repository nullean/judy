# Comparing changes

`judy compare <baseline> <candidate>` pairs every query with itself, so a difference is a property of the change and not of the
queries. Each side is a results file, or a target to run now (which needs `--set`).

```text
$ judy compare lexical hybrid --set wands.judgements.yaml
ran 480 queries against lexical in 12.1s
ran 480 queries against hybrid in 15.4s
ndcg@10: lexical -> hybrid over 479 paired queries
  mean 0.594 -> 0.661  (+0.067)
  244 better, 146 same, 89 worse   p = 0.0001 (a real difference at 5%)
  479 queries were sent a different search request
  1 queries could not be paired

most improved
   +0.775  0.000 -> 0.775  donaldson teak couch
   +0.716  0.220 -> 0.936  black fluffy stool
   +0.716  0.284 -> 1.000  china clock
   +0.676  0.202 -> 0.878  turquoise pillows
   +0.631  0.369 -> 1.000  cake cutlery

most regressed
   -0.721  0.950 -> 0.228  board game storage cabinet
   -0.642  0.706 -> 0.064  gurney  slade 56
   -0.569  1.000 -> 0.431  pennfield playhouse
   -0.515  0.841 -> 0.326  mystic swivel
   -0.507  0.840 -> 0.333  itchington butterfly

in plain words
  hybrid is better than lexical, and the difference is unlikely to be chance (p = 0.0001). On
    average ndcg@10 goes up by 0.067 (11% more than the baseline's 0.594).
  244 of 479 queries improved (51%), 89 got worse (19%) and 146 did not change.
  A better average can hide queries that got worse, and here 19% did. Read 'most regressed' before
    you ship: if those are queries your users care about, the average is not the whole story.
```

The `in plain words` block is added after the numbers and changes none of them; `--no-explain` leaves it out.

## Reading it

- **The mean** is the average difference in the metric over the paired queries (`ndcg@10` by default, or `--metric`).
- **Better, same, worse** count queries. A good mean with 89 worse queries is a change to look at before you ship, and the
  *most regressed* list is where to start.
- **`p`** comes from a two-sided paired [permutation test](https://en.wikipedia.org/wiki/Permutation_test) (a sign-flip test)
of the mean difference against zero. It asks how often a mean this far from zero appears when each query's difference is as
likely to be positive as negative. With up to 16 pairs judy tries every sign pattern. With more pairs it tries 10,000 random patterns from a fixed seed. **The
answer is the same on every run**. With three queries a perfect improvement still gives `p = 0.25`, and judy says so:

  ```text
  3 better, 0 same, 0 worse   p = 0.25 (not distinguishable from noise)
  ```

- **"were sent a different search request"** counts the queries whose request differs between the two sides. You expect this
when you change the query. Look closer when you did not.
- **"could not be paired"** counts the queries that only one side had. It also counts queries with no value in one run, such as
a query with no relevant documents.

## How far to trust it on a small set

With about 40 queries, `p < 0.05` says the change helped **this set**, not that it will help your users. Report the counts (how
many queries got better, stayed the same, got worse) and `judged@k`, and not "x% better". Look at the worse ones before you
conclude, and add queries when the count is close. A set drawn from your own query log says more than one you wrote.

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

## Run part of a set

`judy run`, `judy compare` and `judy judge` take three options that choose some queries of the set. Use them to re-run what failed, or to run one surface of a set that mixes several.

| Option | Selects |
|---|---|
| `--query <id>` | the query with that id. Repeat it for more |
| `--tag <tag>` | the queries that have the tag. Repeat it, and a query needs every tag. `!tag` leaves out the queries that have it |
| `--failed <results.yaml>` | the queries that failed in that results file |

The options combine with AND. `--tag search --tag '!hard'` runs the queries tagged `search` that are not tagged `hard`.

A query failed when its search errored, when its first relevant result ranks beyond its [required rank](ci.md#required-ranks), or when it has no required rank and no relevant result came back. A query with nothing judged relevant did not fail. judy cannot check its required rank, and without one no result could be relevant. An id in the results file that the set lacks is ignored, and judy says so.

A filter sees the `tags` of the query and its `words:1`, `words:2` or `words:3+` group. It does not see `mode:lexical`, `mode:semantic` or `mode:hybrid`, because the run decides those. judy rejects a `--tag mode:...` and explains why. An unknown id or tag is an error that names it, and judy runs nothing. `--failed` with no failures prints `no failed queries in <file>` and exits 0.

### A filtered run is partial

A filtered run never replaces the full results file. It writes `{set}.{target}.partial.results.yaml` and `{set}.{target}.partial.requests.jsonl`, or the same files under `--output`, and it says so. The file carries `filtered: true`.

The means of a partial run cover only its queries. So a filtered run checks no [gates](ci.md#gates), and it prints a note when the set has one for the target. It still checks required ranks, and it keeps the exit codes of a full run.

`judy compare` pairs queries by id. When a side is partial, it compares the queries both sides have, counts the others as unpaired and prints a note.

### Iterate on failures

```sh
judy run set.yaml --target full                                  # the whole set; writes set.full.results.yaml
judy run set.yaml --target full --failed set.full.results.yaml   # only what failed; writes set.full.partial.results.yaml
# fix the query builder, then run the failures again
judy run set.yaml --target full --failed set.full.partial.results.yaml
judy run set.yaml --target full                                  # the whole set, to check nothing else got worse
```

Each `--failed` run reads the last file. It narrows to what still fails. When nothing fails, judy says `no failed queries` and runs nothing. A final full run checks the gates and keeps the baseline current.

To judge only the documents of some queries, add the options to `judy judge`. judy then searches and labels only those queries, so it makes fewer model calls.

## Comparing against yesterday

Results files are plain files. Run the baseline once and keep it:

```sh
judy run set.yaml --target prod            # writes set.prod.results.yaml
git add set.prod.results.yaml              # or keep it as a CI artifact
judy compare set.prod.results.yaml candidate --set set.yaml
```

## Warnings you should believe

If the two sides judged different shares of their top results, `compare` says so. The gap in `judged@k` that triggers it is
0.10. The side with more unjudged documents is scored unfairly. Run [`judy judge`](../llm/judging.md) and compare again.

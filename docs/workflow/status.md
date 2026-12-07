# Status: the whole project at a glance

`judy status` answers the question that comes before triage: **which set should I look at, and can I trust its numbers?** It
runs every judgement set in a folder against the targets that apply to it and prints one matrix. It sends no model call and
writes no file.

```text
$ judy status relevance --config relevance/judy.yaml
set                      target      queries  success@1  ndcg@10  unjudged  misses: stale/pend/unj/notret/low
api-first-hits           api              88      0.716    0.790  71%       0/0/25/0/0
blind-questions          full             60      0.350    0.512  92%       0/0/39/0/0
navigation-first-hits    navigation       43      0.860    0.905  12%       0/0/0/2/4

health:
  blind-questions on full: 39 misses have unrated pages above the first relevant one (92% of returned top results are unjudged), so they may be false
      judy judge relevance/blind-questions.judgements.yaml --target full --config relevance/judy.yaml --dry-run
  api-first-hits on api: 25 misses have unrated pages above the first relevant one (71% of returned top results are unjudged), so they may be false
      judy judge relevance/api-first-hits.judgements.yaml --target api --config relevance/judy.yaml --dry-run

next: fix the first of these, then run judy status again. judy triage SET --target TARGET shows the misses of one cell.
```

The numbers above are illustrative. Run it on your own project to see yours.

## Which targets a set runs on

A set runs on the targets its gates name (a target named `*` is skipped), and on every target when it has no gates. A target that
no set's gates name is not run by `status`, `improve` or `experiment`: name it in a gate, or pass `--target` (repeatable).

## Reading the matrix

| Column | What it is |
|---|---|
| `queries` | how many queries the set has |
| `success@1` | the share of queries whose first result is relevant |
| the metric | `ndcg@10` unless you pass `--metric` |
| `unjudged` | the share of returned top results nobody rated. Above 25% the misses are suspect |
| `misses` | the [triage](triage.md) buckets, in order: stale, pending review, unjudged above, not retrieved, ranked low |

Only the last two buckets are real search problems. A row with a high `unjudged` share and misses in the third bucket is a
row to judge, not to tune.

## Which targets run

Each set runs against the targets its gates name, because those are the paths the set is meant to hold. A set with only `*`
gates, or none, runs against every target in the configuration. Pass `--target` (repeatable) to choose yourself. A gate that
names a target the configuration does not have, such as one held by another test, is skipped.

## Health lines

A health line says what is wrong and the command that fixes it. They come in the order of the cells, and each names the set
and the target.

| Health line | What to do |
|---|---|
| the run failed | the error is in the line. Fix the target or the set, and rerun |
| gates not met | `judy run`, then `judy triage` to see the misses behind it |
| stale queries | their pages are not in the index. Fix the set or the content |
| misses with unrated pages above, and over 25% of the top results unjudged | `judy judge --dry-run` to count the calls, then judge and review. A set with one right page per query, such as exact titles, has mostly unrated results by design, and gets no line while none of its misses depends on them |
| model grades waiting for review | `judy review`. It is free. Said once per set, not per target |

When nothing is wrong, status says so and points at triage.

## For a program

`--format json` prints the metric, one object per cell (`set`, `target`, `queries`, `success@1`, the metric, `unjudged_share`,
`misses`, `gates_failed`, `pending_grades`, `error`) and the `health` list with each problem and its command. It never prints a
`next:` line.

## Cost

`status` runs every set on every target, so it costs as many searches as the sets have queries. It calls no model. On a large
project pass `--target` to run one path, or point it at a folder with the sets you care about.

# Snapshots: keep relevance from regressing

A snapshot is a results file you commit: `{set}.{target}.results.yaml`. It records the score of every query at one moment.
A later run pairs each query with its snapshot, so a drop shows which queries got worse.

```mermaid
flowchart LR
  A[judy run] --> B[commit the snapshot]
  B --> C[change the request]
  C --> D[judy compare snapshot target]
  D -->|within --max-regression| E[merge]
  D -->|exit 1| F[fix the request, or accept on purpose]
  F -->|accept| A
```

## Take a snapshot

```sh
judy run search.judgements.yaml --target lexical
git add search.lexical.results.yaml search.judgements.yaml search.llm.yaml
git commit -m "Snapshot lexical relevance"
```

`judy run` writes `search.lexical.results.yaml` beside the judgement set. Commit the labels (`search.llm.yaml`) with it,
so the same labels score the next run.

## Compare a live run with the snapshot

```sh
judy compare search.lexical.results.yaml lexical --set search.judgements.yaml --max-regression 0.01
```

The baseline is the committed file. The candidate is the target, run now. The command exits 1 when the mean ndcg
drops by more than 0.01. Without `--no-explain`, it also prints the queries that got worse.

## Run it in CI

[`examples/ci/relevance.yml`](https://github.com/nullean/judy/blob/main/examples/ci/relevance.yml) is a complete GitHub Actions
workflow. It runs the compare on every pull request and writes the scorecard to the run page.

## Accept a change on purpose

A regression is sometimes the right answer: a rubric was wrong, or the new request trades one query for ten. Check which
case you have before you accept it.

| What `judy compare` shows | What it means | What to do |
|---|---|---|
| A query got worse and its rubric is wrong | The old score was a mistake | Fix the rubric with `judy add --why`, run again |
| A query got worse and the rubric is right | The request regressed | Fix the request, or run [`judy suggest`](tune.md) |
| Many queries moved, the mean rose | A real trade | Run `judy run`, commit the new snapshot |

To accept, run `judy run` again and commit the new file in the same pull request as the change. The review then shows
the request and its effect together.

## Expect a little drift between runs

A search engine does not always return the same order for pages that tie on score. Two runs of an unchanged request can then
differ by a few thousandths of ndcg@10. Turbopuffer showed this on the WANDS set: a compare against a snapshot taken seconds earlier
reported "8 better, 4 worse" with a mean change of +0.000.

Set `--max-regression` above that noise, for example `0.01`, and never to `0`. Read the `p` value as well: a large `p` means the
difference is not distinguishable from noise. Retake the snapshot with `judy run` when you accept a change on purpose.

## Why not only a gate

A [gate](ci.md) protects an absolute level. A snapshot protects against going backwards from where you are, so it needs no
number you chose in advance. Use both.

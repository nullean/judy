# In CI

judy is built to fail a build for the right reason. A gate names a number that must hold. `--max-regression` names a drop you will not accept. Exit codes say which kind of
failure happened.

## Gate a whole project

This page also has [a GitHub Actions job](#a-github-actions-job) and [how to keep a baseline](#keeping-a-baseline) for one set.

For many sets, run `judy experiment check` in the job. It compares every set on every target with the baseline recorded by
`judy experiment start` in `.judy/experiment/`, and exits 1 when a result is significantly worse (paired test, p < 0.05), a gate
that held now breaks, or a cell could not run. The baseline is not committed: [experiment](experiment.md#the-journal) keeps
`.judy/experiment/` out of git and only the journal in it. So in a job, record the baseline first, then check:

1. on the revision you compare against (the base of the pull request), run `judy experiment start "ci"`;
2. on the revision under test, run `judy experiment check`.

That is the shape the commands allow. judy does not ship a workflow file for it, and the steps need the search code of each revision
to be built before it runs, so wire it to your own pipeline.

`judy status` is a report, not a gate: it exits 0 even when a gate fails, and 3 when a cell could not run.

`--max-regression` on `judy compare` is different: it fails on any drop in the mean beyond the number you give, with no
significance test, so a small value can fail on noise. Use it for one set, and `experiment check` for a project.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | ok |
| 1 | a gate was breached, a query missed its required rank, or the candidate regressed by more than `--max-regression` |
| 2 | usage error or an invalid file (for example an unknown target) |
| 3 | an IO error or failed searches |

A failed search is its own exit code, not a bad score: a cluster that is down never looks like a relevance regression.

```text
$ judy run fruit.judgements.yaml --target nope
error: No target 'nope'. Defined: baseline, candidate.
$ echo $?
2
```

## Gates

Put the numbers a target must hold in the judgement set, per target:

```yaml
gates:
  candidate: {ndcg@5: 0.9, success@1: 0.5}
```

```text
gates
  FAIL ndcg@5 0.638 < 0.800
  FAIL success@1 0.333 < 0.500
```

`judy run` exits 1 when any gate fails. Set gates a little under what you measure today. A gate at the current score fails on noise. A gate far below it never fires.

### Gates on answers

A gate can also name an answer metric, `recall` or `citations`, with no cut-off. These gates guard the answers of a chat or RAG system, which `judy grade` checks. Each command checks only its own gates.

```yaml
gates:
  candidate: {ndcg@10: 0.8, recall: 0.7, citations: 0.98}
```

| Command | Checks | Ignores |
|---|---|---|
| `judy run` | `ndcg@10` | `recall` and `citations` |
| `judy grade` | `recall` and `citations` | `ndcg@10` |

Run both commands in the job to check the whole gate list. `judy grade` exits 1 when a gate fails, and 3 when an answer is missing or generation failed. See [Grade recorded answers](answers.md#gates).

## Required ranks

A gate averages over all queries, so one query can get worse while the average holds. A required rank guards a single query. It says where that query's first relevant result must rank.

```yaml
required_rank: 10            # the default for every query
queries:
  - q: login
    required_rank: 3         # this query must do better
    relevant: [/login]
```

`judy run` prints one line for the check and one line for each query that missed:

```text
required ranks: 2 of 227 queries missed
  MISS login: needs rank 3, found at rank 5
  MISS sso setup: needs rank 10, not found
```

A query misses when its first relevant result ranks beyond its required rank, or when no relevant result comes back. A required rank must not exceed `k`. A set with a larger value is invalid, and `judy run --k` exits with code 2 before any search when `--k` is smaller than a required rank. A query with nothing judged relevant is not checked. judy lists it as `not checked: nothing is judged relevant`. `--labels human` and `--labels all` decide which documents count as relevant, as they do for the metrics. A miss exits with code 1, like a failed gate. A query whose search failed is an error and exits with code 3. It does not count as a miss. A query without a required rank is not checked.

Use a gate when you care about the overall level of a metric. Use a required rank when a named query must keep working. The two combine: a run fails when either one fails.

A [filtered run](compare.md#run-part-of-a-set) checks required ranks and skips gates. Use `--failed` to re-run only the queries that missed.

The `--format json` output has the same data under `required_ranks`: `checked`, `missed`, `errors`, `unjudged` and a `misses` list. Each entry has `id`, `q`, `required_rank` and `found_rank`, which is `null` when the query found nothing. The results file records `required_rank` on each query that has one.

## Regressions

A gate protects an absolute level. `--max-regression` protects against going backwards, whatever the level:

```sh
judy compare main.results.yaml pr.results.yaml --max-regression 0.01
```

It exits 1 when the candidate's mean is lower than the baseline's by more than 0.01.

For a committed baseline, see [snapshots](snapshots.md).

## A GitHub Actions job

```yaml
- name: Score the pull request
  run: judy run search.judgements.yaml --target candidate --format md
  env:
    ES_URL: ${{ secrets.ES_URL }}
    ES_API_KEY: ${{ secrets.ES_API_KEY }}

- name: Compare with main
  run: judy compare search.main.results.yaml search.candidate.results.yaml --max-regression 0.01
```

`judy run` appends its markdown to `$GITHUB_STEP_SUMMARY` when that variable is set. The scorecard then shows on the run page
without a step of its own. `--format md` prints the same table for a pull request comment:

```text
### fruit on baseline

3 queries, 3 scorable, labels: human

| metric | all | `words:2` | `words:1` |
|---|---|---|---|
| success@1 | 0.333 | 0.000 | 1.000 |
| success@3 | 1.000 | 1.000 | 1.000 |
| mrr@5 | 0.667 | 0.500 | 1.000 |
| ndcg@5 | 0.638 | 0.650 | 0.613 |
```

`--format json` gives the same data for your own tooling.

## Keeping a baseline

`judy compare` needs no cluster when both sides are results files. Store the main branch's results as a CI artifact (or commit
them) and compare each pull request with them. Results files hold each query's metrics and ranked ids, so they are small and
diff well.

## Tips

- **Run the same judgement set everywhere.** A set is a file: commit it next to the code that changes the search.
- **Mind `judged@k`.** A new query that returns many unjudged documents can lower a score without being worse. Look at the
  `judged@k` line, and fill the gaps with [`judy judge`](../llm/judging.md) when it drops.
- **Cap spend in CI.** `judy judge` has `--max-calls`; leave the LLM commands out of the pull request job and run them on a
  schedule.

# Workflow

How people use judy day to day, from the first measurement to a gate in CI.

| Step | Command | Page |
|---|---|---|
| Measure a target | `judy run` | [Getting started](../getting-started/index.md) |
| Find out what to fix first | `judy triage` | [Triage](triage.md) |
| Decide whether a change is real | `judy compare` | [Comparing changes](compare.md) |
| Check recorded answers | `judy grade` | [Grade recorded answers](answers.md) |
| Stop regressions | gates, `--max-regression`, exit codes | [In CI](ci.md) |
| Keep a committed baseline | snapshots, `compare` against a results file | [Snapshots](snapshots.md) |
| Fill the unjudged gaps | `judy judge`, `judy review` | [LLM as a judge](../llm/index.md) |
| Understand and fix bad queries | `judy diagnose`, `judy suggest` | [Diagnose](../llm/diagnose.md) and [suggest](../llm/suggest.md) |
| Measure queries your code builds | a `builder` target | [Dynamic query building](dynamic-queries.md) |
| Choose between retrieval modes | `judy modes` | [Modes](../concepts/modes.md) |

The whole loop, told once in order, is [Improving a search, start to finish](improving-search.md). For one situation at a time, see the [how-to guides](../howto/index.md).

A typical loop on a search change:

1. Keep a results file from the main branch: `judy run set.yaml --target prod`.
2. Change the query. Run the same set against the new query.
3. `judy compare` the two results. Read the most regressed queries, not only the mean.
4. If the new target returns documents nobody judged (`judged@k` dropped), run `judy judge` and compare again.
5. In CI, gate on `ndcg` and fail the build on a regression.

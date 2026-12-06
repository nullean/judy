# Reference

| Page | What is in it |
|---|---|
| [Commands](commands.md) | every command and option |
| [Configuration](configuration.md) | `judy.yaml`: clusters, targets, document fields, the judge and modes |
| [File formats](formats.md) | judgement sets, results, request logs, TREC files and exit codes |

For a task-shaped introduction, start with [Getting started](../getting-started/index.md) or the [concepts](../concepts/index.md).

## Known limits

judy is a 0.x release. What is not there yet, so you do not discover it the hard way:

- Documents that are judged but absent from the index are not detected; they count as misses. `diagnose` flags them on `dsl` targets.
- Imported alternates (website-search) all get grade 3.
- There is no JUnit output and no `--calibrate` yet.
- `diagnose` and `suggest` do not know which retrieval mode a query used.
- `judged@k` for semantic and hybrid targets is understated until `judy judge` fills the holes.
- A variant from `suggest` that scores better is a hypothesis. With a small set the p-values stay high: check it on queries the set
  does not hold.
- The OpenAI-compatible judge backend has not been run against a live service.
- `suggest` works on `dsl`, `esql` and `builder` targets (a builder only when its request makes a faithful template), and `diagnose` can fetch missing documents only from a `dsl` target.
- ES|QL `suggest` variants and ES|QL mode detection are covered by tests, but have not been checked against a live cluster.

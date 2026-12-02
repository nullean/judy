# Concepts

judy has four moving parts, and every command is some combination of them.

| Part | What it is | File |
|---|---|---|
| [Judgement set](judgements.md) | Queries, and the graded documents that answer each | `*.judgements.yaml` |
| [Target](targets.md) | Whatever answers a query: a Query DSL template, ES\|QL, a query builder, an HTTP API or a TREC run | `judy.yaml` |
| Results | What a target returned for every query, with each query's metrics | `{set}.{target}.results.yaml` |
| Comparison | Two results, paired per query | printed, or `--format json` |

The loop is always the same:

1. `judy run` runs the set against a target and writes a results file.
2. `judy compare` pairs two results and says whether the difference is real.
3. When the result is surprising, `judy diagnose` and `judy suggest` ask an LLM why, and `judy judge` labels what nobody judged.

## Why results are files

A results file holds each query's metrics and the ranked ids it returned. Comparing two of them needs no cluster, so you can run
a baseline once on the main branch, keep it, and compare every pull request against it. `{set}.{target}.requests.jsonl` holds the
exact request judy sent for each query, so a surprising score can always be traced to a request.

## How judy decides what is relevant

Only the judgement set says. A document the target returns that the set does not mention counts as not relevant, and
[Judged@k](metrics.md) tells you how many that is. The LLM [judge](../workflow/judge.md) can fill those gaps, and its labels are
kept apart (`{set}.llm.yaml`) so you can always score with or without them (`--labels human`).

## Where to go next

- [Judgement sets](judgements.md): the file format, grades, tags and gates
- [Metrics](metrics.md): what each number means and how it is computed
- [Targets](targets.md): the five ways judy can ask a search system
- [Modes](modes.md): lexical, semantic and hybrid, and routers

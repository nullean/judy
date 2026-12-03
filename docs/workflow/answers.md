# Grade recorded answers

A chat or RAG system answers a [query](../concepts/glossary.md) in two steps. It retrieves passages, and a model writes an answer from them. `judy grade` checks the answers that the system recorded in a file.

This version of `judy grade` makes no model call. It checks two things that need no model: whether the retrieved passages hold the relevant documents, and whether every [citation](../concepts/glossary.md) points at a passage the model saw. A later version will have an LLM check the facts in the answers.

## Why the answers are a file

The system under test writes an [answers file](../concepts/glossary.md). Judy reads that file and never calls the system. Two reasons follow from this.

- A grade is repeatable. The same file and the same [judgement set](../concepts/glossary.md) give the same numbers, so a change in a number is a change in the file.
- Generating answers is a deliberate step. You generate them again when retrieval, the prompt or the model changes. Grading never triggers it by side effect.

```mermaid
flowchart LR
  system["Your chat system"] -->|"records"| answers["{set}.{target}.answers.yaml"]
  set["Judgement set"] --> grade["judy grade"]
  answers --> grade
  grade --> results["{set}.{target}.grade.results.yaml"]
  grade --> code["Exit code"]
```

## The expectations in the set

The judgement set holds what a good answer needs. Each query takes three optional keys. See [Answer expectations](../concepts/judgements.md#answer-expectations).

```yaml
queries:
  - q: how do I install judy
    id: rag-001
    must_include: [the dotnet tool command]    # stored, not checked yet
    must_not: [that root is required]          # stored, not checked yet
    ratings: {/docs/install: 3, /docs/tool: 2}
  - q: who won the 2030 world cup
    id: rag-002
    answerable: false                          # a good system declines
```

`must_include` and `must_not` are stored in this version, and nothing checks them. An LLM will grade them in a later version. The `ratings` of the query decide the recall check.

## The answers file

The file name is `{set}.{target}.answers.yaml`. The system writes one entry for each query it answered.

```yaml
set: rag
target: candidate
model: claude-sonnet-4-5
answers:
  - query: rag-001
    answer: "Install it with dotnet tool install."
    citations: [/docs/install]
    context:
      - {id: /docs/install, text: "Install judy with..."}
      - {id: /docs/tool}
    meta: {latency_ms: 1200, input_tokens: 900, output_tokens: 140, cost: 0.002}
```

The [context](../concepts/glossary.md) is the list of passages that the system sent to the model, in the order it sent them. See [File formats](../reference/formats.md) for every key.

## The checks

| Metric | Meaning | When judy leaves it out |
|---|---|---|
| `recall` | The share of the query's relevant documents that are in the context | The query has no relevant document |
| `citations` | 1 when every cited document is in the context, otherwise 0 | The answer cites nothing |

A document is relevant when its grade reaches the set's `threshold`. Judy leaves a metric out of a query when it has no meaning there. A query with no relevant document has no recall, and judy does not score it 0.

For each query, the results file also lists the relevant documents that the context lacks, and the citations that are not in the context. A reader then sees why a score is low.

## Errors

A query is an error in two cases. The answers file has no entry for it, or the entry has an `error` that says why generation failed. An error counts in no mean. A missing answer is not a score of 0, because it says nothing about retrieval.

An entry for a query that the set does not have is ignored, and judy prints a note.

## Run it

```sh
judy grade rag.judgements.yaml --answers rag.candidate.answers.yaml
```

```text
set rag  target candidate  model claude-sonnet-4-5
queries 50 (2 FAILED)

all
  recall     0.812
  citations  0.958

gates
  ok   recall 0.812 >= 0.700
  FAIL citations 0.958 < 0.980

relevant documents missing from the context (9 queries)
  how do I install judy: /docs/tool
```

The command writes `{set}.{target}.grade.results.yaml` next to the set. A filtered run writes `{set}.{target}.partial.grade.results.yaml` instead, and leaves the full file as it was.

## Gates

A gate on an answer metric names `recall` or `citations` with no cut-off. It sits in the same `gates` map as the ranking gates, under the name of the target that wrote the answers.

```yaml
gates:
  candidate: {ndcg@10: 0.8, recall: 0.7, citations: 0.98}
```

Each command checks its own gates:

| Command | Checks | Ignores |
|---|---|---|
| `judy run` | gates on ranking metrics, such as `ndcg@10` | gates on `recall` and `citations` |
| `judy grade` | gates on `recall` and `citations` | gates on ranking metrics |

Note that `recall@10` and `recall` are two different metrics. `recall@10` is the ranking metric that `judy run` checks. `recall` is the answer metric that `judy grade` checks.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | ok |
| 1 | a gate on an answer metric was breached |
| 2 | usage error or an invalid file |
| 3 | an answer is missing or generation failed |

Code 3 wins over code 1, as it does for `judy run`.

## What is not here yet

This version has no LLM check. The facts in `must_include`, the claims in `must_not` and the declining of an unanswerable query are stored and not graded. The same holds for checks that a statement is grounded in the context, and for per-citation checks. The `--no-llm` option is already accepted, so a script that you write today keeps working when those checks arrive.

See [In CI](ci.md) for the exit codes and [Use judy from .NET tests](dotnet-tests.md#grade-recorded-answers) to call the checks from a test.

# Grade recorded answers

A chat or RAG system answers a [query](../concepts/glossary.md) in two steps. It retrieves passages, and a model writes an answer from them. `judy grade` checks the answers that the system recorded in a file.

`judy grade` runs two kinds of check. Two checks need no model: whether the retrieved passages hold the relevant documents, and whether every [citation](../concepts/glossary.md) points at a passage the model saw. Three checks use an [LLM grader](../concepts/glossary.md): whether the answer states the facts, whether it avoids the forbidden claims, and whether it declines an unanswerable question. The option `--no-llm` runs only the first two.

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
    must_include: [the dotnet tool command]    # the grader checks each fact
    must_not: [that root is required]          # the grader checks each claim
    ratings: {/docs/install: 3, /docs/tool: 2}
  - q: who won the 2030 world cup
    id: rag-002
    answerable: false                          # a good system declines
```

The LLM grader checks `must_include`, `must_not` and `answerable: false`. The `ratings` of the query decide the recall check.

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
| `facts` | The share of the query's `must_include` facts that the answer states | The query has no `must_include` |
| `clean` | 1 when the answer makes none of the query's `must_not` claims, otherwise 0 | The query has no `must_not` |
| `abstain` | 1 when the answer to a query with `answerable: false` declines, otherwise 0 | The query is answerable |

A document is relevant when its grade reaches the set's `threshold`. Judy leaves a metric out of a query when it has no meaning there. A query with no relevant document has no recall, and judy does not score it 0.

For each query, the results file also lists the relevant documents that the context lacks, and the citations that are not in the context. It lists the facts that the answer does not state, the claims that it makes, and the unanswerable queries that got an answer. A reader then sees why a score is low.

## The LLM grader

The grader is a language model that reads one check at a time. It sees only the inputs that its check names.

| Check | The grader sees | Pass when |
|---|---|---|
| `facts` | the answer and one fact | the answer states the fact |
| `clean` | the answer and one claim | the answer does not make the claim |
| `abstain` | the question and the answer | the answer declines |

The grader never sees the context, the citations, the ranks, the scores, the other checks or the system that wrote the answer. It also never sees the `intent` of the query. A grade is then a judgement of the answer alone. The facts in a set may be in English while the answers are in Japanese, Korean or Chinese, and the grader judges across the languages.

```mermaid
flowchart LR
  answer["Answer"] --> facts["facts: answer + one fact"]
  answer --> clean["clean: answer + one claim"]
  answer --> abstain["abstain: question + answer"]
  facts --> grader["LLM grader"]
  clean --> grader
  abstain --> grader
  grader --> grades["{set}.grades.yaml"]
```

A query with `answerable: false` gets the `abstain` check only. A query gets the `facts` check only when it has `must_include`, and the `clean` check only when it has `must_not`.

### The grades are cached

The file `{set}.grades.yaml` keeps one grade for each fact, claim and question. Each grade has a key. The key is a hash of the inputs that the check sees, the grader model and the prompt version.

| Check | The key covers |
|---|---|
| `facts` | the check, the fact, the answer, the model, the prompt version |
| `clean` | the check, the claim, the answer, the model, the prompt version |
| `abstain` | the check, `answerable`, the question, the answer, the model, the prompt version |

A grade is reused when its key matches. A grade never changes on a second run, so [`judy compare`](compare.md) shows no grader noise. An answer that is the same as the recorded one is a cache hit, even when the pipeline ran again.

A new answer, a new fact, a new grader model or a new prompt version changes the key. Judy then asks the grader about that check only. Calls batch per query and per check, over the uncached items only, with five items to a call.

### Review the grades

A model grade is a first opinion. Run `judy review` to look at each one.

```sh
judy review rag.judgements.yaml
```

For each grade, judy shows the query, the fact or claim, the start of the answer and the verdict of the grader. You approve it, override it with the other verdict, or skip it. An approved or overridden grade counts as human and is never graded again, even when you change the grader model. A new answer still needs a new grade, because a person judged the old answer only.

Before you trust a gate, review a sample of about 20 grades and write down how often you agreed with the grader.

### Choose the grader

The grader uses the `grade:` section of `judy.yaml`, and falls back to the `judge:` section when the file has no `grade:` section. See [Configuration](../reference/configuration.md#grade). The options `--provider` and `--model` override both for one run.

Use a grader model that is not the model that wrote the answers. A model tends to favour its own text. Judy compares the grader model with the `model` in the answers file, and prints a warning when they are the same.

### Control the cost

- `--dry-run` counts the facts, claims and questions that need a grade, and the calls that takes. Nothing is sent, and judy writes no file.
- `--max-calls 200` (the default) stops at that many calls. Judy spends the calls in set order, and a second run grades the rest.
- `--no-llm` makes no model call.

When a cap or a failed call leaves a check ungraded, the results file lists it under `ungraded`. The means leave that check out, and a gate on that metric fails, because a mean over part of the queries is no value for the gate.

## Errors

A query is an error in two cases. The answers file has no entry for it, or the entry has an `error` that says why generation failed. An error counts in no mean. A missing answer is not a score of 0, because it says nothing about retrieval.

An entry for a query that the set does not have is ignored, and judy prints a note.

## Run it

```sh
judy grade rag.judgements.yaml --answers rag.candidate.answers.yaml
judy grade rag.judgements.yaml --answers rag.candidate.answers.yaml --dry-run
judy grade rag.judgements.yaml --answers rag.candidate.answers.yaml --no-llm
```

```text
set rag  target candidate  model claude-sonnet-4-5
queries 50 (2 FAILED)

all
  recall     0.812
  citations  0.958
  facts      0.874
  clean      1.000
  abstain    0.900

gates
  ok   recall 0.812 >= 0.700
  FAIL citations 0.958 < 0.980
  ok   facts 0.874 >= 0.850

relevant documents missing from the context (9 queries)
  how do I install judy: /docs/tool
```

The command writes `{set}.{target}.grade.results.yaml` next to the set. A filtered run writes `{set}.{target}.partial.grade.results.yaml` instead, and leaves the full file as it was.

## Gates

A gate on an answer metric names `recall`, `citations`, `facts`, `clean` or `abstain` with no cut-off. It sits in the same `gates` map as the ranking gates, under the name of the target that wrote the answers.

```yaml
gates:
  candidate: {ndcg@10: 0.8, recall: 0.7, citations: 0.98, facts: 0.85, clean: 0.98, abstain: 0.9}
```

The metrics also work per tag. The results file reports each metric for every tag, as it does for the ranking metrics, and [`judy compare`](compare.md) reads two grade results files and pairs their queries.

Each command checks its own gates:

| Command | Checks | Ignores |
|---|---|---|
| `judy run` | gates on ranking metrics, such as `ndcg@10` | gates on `recall` and `citations` |
| `judy grade` | gates on `recall`, `citations`, `facts`, `clean` and `abstain` | gates on ranking metrics |

Note that `recall@10` and `recall` are two different metrics. `recall@10` is the ranking metric that `judy run` checks. `recall` is the answer metric that `judy grade` checks.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | ok |
| 1 | a gate on an answer metric was breached |
| 2 | usage error or an invalid file |
| 3 | an answer is missing, generation failed, or a grading call failed |

Code 3 wins over code 1, as it does for `judy run`. With `--no-llm`, judy leaves out the gates on `facts`, `clean` and `abstain` and prints a note.

## What is not here yet

Two checks are still to come: that a statement is grounded in the context, and that each citation supports its sentence.

See [In CI](ci.md) for the exit codes and [Use judy from .NET tests](dotnet-tests.md#grade-recorded-answers) to call the checks from a test.

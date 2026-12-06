# File formats

judy reads and writes plain files, so they can be committed, diffed and kept as CI artifacts.

| File | Written by | Holds |
|---|---|---|
| `*.judgements.yaml` | you, `judy import`, `judy synthesize` | queries and graded judgements. See [Judgement sets](../concepts/judgements.md) |
| `{set}.{target}.results.yaml` | `judy run` | each query's metrics and ranked ids |
| `{set}.{target}.requests.jsonl` | `judy run` | the request judy sent for each query |
| `{set}.{target}.partial.results.yaml`, `{set}.{target}.partial.requests.jsonl` | `judy run` with a filter | the same for the selected queries only |
| `{set}.{target}.answers.yaml` | the chat or RAG system under test | the answers it recorded. See the answers section below |
| `{set}.{target}.grade.results.yaml`, `{set}.{target}.partial.grade.results.yaml` | `judy grade` | the checks on those answers, for all queries or for the selected ones only |
| `{set}.llm.yaml` | `judy judge` | LLM labels, kept apart from your set |
| `{set}.grades.yaml` | `judy grade` | LLM grades of the facts, claims, questions, answers and citations of the answers. See [Grades](#grades) |
| `{set}.{target}.diagnosis.md` | `judy diagnose` | the advisor's answer |
| `{set}.{target}.{variant}.json` / `.esql` | `judy suggest` | a proposed template |
| `{set}.{target}.answer.txt` | `judy suggest` | what the model wrote, kept when none of it could be used |
| `*.run` | other systems, `judy export run` | a TREC run |

`{set}` is the set's file name without `.judgements.yaml`: `wands.judgements.yaml` gives `wands.lexical.results.yaml`.

## Results: `{set}.{target}.results.yaml`

```yaml
set: wands
target: lexical
k: 10
labels: human
queries: 480
scorable: 479
errors: 0
scorecard:
  success@1: 0.8205
  ndcg@10: 0.5939
  judged@10: 0.8645
  …
by_tag:
  "words:1":
    ndcg@10: 0.9005
    …
  "mode:lexical":
    ndcg@10: 0.5939
    …
results:
  - id: "0"
    q: salon chair
    request: "0d6519b2be78"     # a hash of the request, to tell whether two runs sent the same one
    mode: lexical
    required_rank: 3            # only when the query has one: the rank the first relevant document must reach
    first: 1                    # the rank of the first relevant document
    metrics:
      ndcg@10: 0.5455
      …
    hits:
      - "3 7465"                # the grade ("?" for unjudged) and the document id, in rank order
      - "1 9234"
      …
```

`judy compare` reads two of these, so it needs no cluster.

### Required ranks

A query with a [required rank](../concepts/judgements.md#required-ranks) carries it as `required_rank` in its entry. `first` is the rank of the first relevant document. The query misses when `first` is absent or larger than `required_rank`, unless it has an `error` or `unjudged: true`. A query with nothing judged relevant carries `unjudged: true`, and judy does not check it. Files from earlier versions have no `required_rank`, and judy reads them as before.

### Partial runs

A run with `--tag`, `--query` or `--failed` writes a `.partial.results.yaml` file with `filtered: true` on the first level. Its counts and means cover only the selected queries. Files without `filtered` are full runs. See [Run part of a set](../workflow/compare.md#run-part-of-a-set).

### Stale judgements

A judgement can point at a page that is not in the index any more. No search can find such a page. When the target can look documents up by id, judy checks this after the run. A query whose relevant pages are all missing is **stale**. A stale query still scores as a miss and still counts in every mean. judy reports it apart from the queries that ranked badly.

The file then has a `stale` count and a `stale: true` line on each stale query. A run with no stale query writes neither.

```yaml
errors: 0
stale: 2
…
results:
  - id: "17"
    q: old page title
    stale: true
```

Fix or remove a stale judgement before you read the scores as search quality. The `json` output lists the same queries under `stale_judgements`.

## Answers: `{set}.{target}.answers.yaml`

A chat or RAG system writes this file. judy reads it with [`judy grade`](commands.md) and never changes it.

```yaml
set: rag                 # optional: the set's name
target: candidate        # required: the system that wrote the answers
model: claude-sonnet-4-5 # optional: the generating model
answers:
  - query: rag-001       # required: a query id from the set
    answer: "text"       # required, unless error is given
    citations: [/docs/a, /docs/b#heading]    # optional: ids as the judgements write them; [n] in the answer names the n-th
    context:             # required, unless error is given: the passages sent to the model, in order
      - {id: /docs/a, text: "..."}           # id is required, text is optional
    meta: {latency_ms: 1200, input_tokens: 900, output_tokens: 140, cost: 0.002}   # optional: numbers
    error: "why generation failed"           # optional: then answer and context may be absent
```

judy checks the file strictly. It rejects an unknown key, a repeated query id, a value of the wrong type and a missing required key. The message names the file and line. Write `context: []` when the system sent no passage.

Ids in `citations` and `context` pass through the `docs.normalize` rules of `judy.yaml`, as the ids of the judgements do. An id then matches by exact text after normalisation. A fragment such as `#heading` is part of the id.

The checks `grounded` and `cited` read the `text` of the context passages. A marker `[n]` in the answer names the n-th id of `citations`, counted from 1. See [Cite sentences with markers](../workflow/answers.md#cite-sentences-with-markers).

## Grade results: `{set}.{target}.grade.results.yaml`

```yaml
set: rag
target: candidate
model: claude-sonnet-4-5
queries: 50
errors: 2
filtered: true           # only in a partial file
scorecard:               # means over the queries where the metric is defined
  recall: 0.8125
  citations: 0.9583
  grounded: 0.94
  cited: 0.91
by_tag:
  how-to:
    recall: 0.75
results:
  - id: rag-001
    q: how do I install judy
    tags: [how-to, "words:3+"]
    metrics: {recall: 0.5, citations: 0}
    missing: [/docs/tool]          # relevant documents that the context lacks
    bad_citations: [/docs/x]       # cited ids that are not in the context
    missing_facts: [the dotnet tool command]   # must_include facts that the answer does not state
    claims_made: [that root is required]       # must_not claims that the answer makes
    declined: false                # for answerable: false, whether the answer declined
    grounded: false                # whether the context supports every claim of the answer
    unsupported_citations: ["Install it with the tool. [/docs/install]"]   # sentence and cited id
    ungraded: [facts]              # checks that have no grade yet
  - id: rag-002
    error: no answer recorded      # or the error of the answers file
    metrics: {}
```

A query with an `error` counts in no mean. A metric is absent from a query when it has no meaning there. The metrics `facts`, `clean`, `abstain`, `grounded` and `cited` appear only when the LLM grader ran.

## Grades

`judy grade` writes `{set}.grades.yaml`, and `judy review` changes it. Check it in with the set. The last entry for a query, a check and an item that fits the inputs is the one in force.

```yaml
entries:
  - query: rag-001
    check: facts                       # facts, clean, abstain, grounded or cited
    item: the dotnet tool command      # the fact or claim, or the sentence and cited id for cited; absent for abstain and grounded
    pass: true                         # the answer passes the check
    model: claude-sonnet-5-5
    prompt: v1
    key: 4f1c9a0e2b7d3c58              # a hash of what the check saw, the model and the prompt version
    input: 9d2e7b61a0c4f358            # a hash of what the check saw
    status: approved                   # absent while pending; approved or overridden after a review
    reason: The answer names the command.
    answer: "Install it with dotnet tool install."   # the start of the answer, for review
```

Judy reuses a model grade when its `key` matches. It reuses an approved or overridden grade when its `input` matches, whatever the model or prompt version.

## Requests: `{set}.{target}.requests.jsonl`

One line per query, with the exact request judy sent:

```text
{"id":"0","hash":"0d6519b2be78","request":{"size":10,"_source":["product_id", …],"query":{"multi_match":{…}}}}
```

The `hash` is the same value as `request` in the results file. It is written when judy built the request (Query DSL, ES|QL and
builder targets).

## TREC

`judy` reads and writes the formats used by `trec_eval` and `ranx`.

A **run file** has one line per result: `topic Q0 document rank score tag`.

```text
q1 Q0 /banana 1 9 cand
q1 Q0 /lemon 2 8 cand
```

A `run` target reads one, matching `topic` to the set's query `id`. `judy export run` writes the run behind a results file. `judy export trec` writes a set's topics and qrels. You can then
check judy's numbers with `trec_eval`. `judy import trec` converts
topics and qrels into a judgement set.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | ok |
| 1 | a gate was breached, or a comparison regressed beyond `--max-regression` |
| 2 | usage error or an invalid file |
| 3 | an IO error or failed searches |

## Query DSL templates: `_judy_retries`

A `dsl` template is a JSON search body with `{{query}}` and `{{size}}` placeholders. It may also hold a top-level `_judy_retries`
array of search bodies. judy sends the template's own request, then each retry in order while the page is empty, scores the last
request it ran, and removes the key before sending, so Elasticsearch never sees it. `judy suggest` writes it when a builder
retries. See [Retries](../llm/suggest.md#retries).

```json
{
  "query": { "match": { "title": "{{query}}" } },
  "_judy_retries": [ { "query": { "fuzzy": { "title": "{{query}}" } } } ]
}
```

# File formats

judy reads and writes plain files, so they can be committed, diffed and kept as CI artifacts.

| File | Written by | Holds |
|---|---|---|
| `*.judgements.yaml` | you, `judy import`, `judy synthesize` | queries and graded judgements. See [Judgement sets](../concepts/judgements.md) |
| `{set}.{target}.results.yaml` | `judy run` | each query's metrics and ranked ids |
| `{set}.{target}.requests.jsonl` | `judy run` | the request judy sent for each query |
| `{set}.{target}.partial.results.yaml`, `{set}.{target}.partial.requests.jsonl` | `judy run` with a filter | the same for the selected queries only |
| `{set}.llm.yaml` | `judy judge` | LLM labels, kept apart from your set |
| `{set}.{target}.diagnosis.md` | `judy diagnose` | the advisor's answer |
| `{set}.{target}.{variant}.json` / `.esql` | `judy suggest` | a proposed template |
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

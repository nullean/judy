# Against Turbopuffer

[Turbopuffer](https://turbopuffer.com) is a search engine for BM25 and vector search. judy scores a Turbopuffer namespace in the same
way as an Elasticsearch index. This page takes you from a namespace to a first [score](../concepts/glossary.md).

You need a namespace with at least one attribute that has `full_text_search`, a [judgement set](../concepts/judgements.md), and an API
key.

## 1. Write the configuration

`judy init` reads the schema of the namespace and writes a starter `judy.yaml` with a BM25 [target](../concepts/targets.md).

```sh
export TURBOPUFFER_REGION=gcp-us-central1 TURBOPUFFER_API_KEY=…
judy init products --backend turbopuffer
```

```text
wrote judy.yaml
wrote queries/lexical.json

note: Attributes searched with BM25: title, description.
note: Documents are identified by their Turbopuffer id. Name an attribute under docs.id if your judgements use another one.

The region and key are written as env: references and read from the environment when judy runs; nothing secret is written.
```

The command guesses. It weights an attribute named like a title and searches the text attributes next. The notes say what it assumed.
Without access to the namespace, pass `--mapping-file` with a saved copy of `GET /v1/namespaces/NAME/metadata`.

The file it writes looks like this:

```yaml
connections:
  live: {backend: turbopuffer, region: env:TURBOPUFFER_REGION, api_key: env:TURBOPUFFER_API_KEY}
targets:
  lexical:
    tpuf: {connection: live, namespace: products, file: queries/lexical.json}
    params: {title_boost: 3}
docs: {id: _id, title: title, text: [description]}
```

## 2. Read the request template

A `tpuf` target sends the JSON in its `file` to `POST /v2/namespaces/NAME/query`. judy fills the placeholders for each query. A query
with quotes or brackets cannot change the shape of the request.

```json
{
  "rank_by": ["Sum", [
    ["Product", "{{params.title_boost}}", ["title", "BM25", "{{query}}"]],
    ["description", "BM25", "{{query}}"]
  ]],
  "limit": "{{size}}"
}
```

If the template names no `limit`, `top_k` or `include_attributes`, judy adds them. It asks for the attributes that `docs:` names, so the
LLM judge can read the text.

The same format covers the other kinds of search:

| Search | `rank_by` |
|---|---|
| Vector, with Turbopuffer making the vector | `["vector", "ANN", ["Embed", "{{query}}", {"model": "…"}]]` |
| Hybrid | `"queries": [{…vector…}, {…BM25…}]`, with `"rerank_by": ["RRF"]` |

judy reads the `rank_by` to say whether a query ran as `lexical`, `semantic` or `hybrid`. See [modes](../concepts/modes.md). When a
response holds several result lists, judy fuses them with reciprocal rank fusion (k = 60).

## 3. Score it

```sh
judy run products.judgements.yaml --target lexical
```

[`judy improve --run`](../workflow/improve.md), [`compare`](../workflow/compare.md), [`judge`](../llm/judging.md) and
[`add`](../howto/add-a-query.md) work as they do for Elasticsearch. The judge sees the query, the optional intent and the document
text. It never sees the request, the scores or the rank.

## Why a document ranks low

[`judy why`](../llm/why.md) works on a `tpuf` target. Turbopuffer has no explain tree, so judy builds two views from what it has.

```mermaid
flowchart LR
    R["The request judy sent"] --> C["compute_attributes:<br/>one BM25 score per clause"]
    R --> P["explain_query:<br/>the query plan"]
    C --> T["The clauses that score<br/>the two documents differently"]
    P --> Plan["How the engine ran the request"]
```

The table says which clause causes the gap. The plan says how Turbopuffer ran the request. It does not explain a score. A namespace that has no index yet, such as one with a handful of rows written a moment ago, makes `explain_query` answer 400. judy prints that as a note and still shows the table.

## Try it on WANDS

[WANDS](https://github.com/wayfair/WANDS) is the example dataset of the [Elasticsearch page](elasticsearch.md). This command loads its
42,994 products into a Turbopuffer namespace and writes the judgement set and a lexical target:

```sh
export TURBOPUFFER_REGION=gcp-us-central1 TURBOPUFFER_API_KEY=…
judy import wands --backend turbopuffer --region env:TURBOPUFFER_REGION
judy improve --run
```

The load writes to a real namespace, `judy-wands` unless you pass `--index`, and Turbopuffer bills for the writes. judy says where it
loads before it writes anything. It never deletes a namespace unless you pass `--recreate`. Without `--region`, `--url` or `--cluster`
it loads nothing and writes only the files.

The product ids go in as `uint`. Each text field becomes an attribute with `full_text_search` and Turbopuffer's defaults, which are
the same as Elasticsearch's standard analyzer: no stemming and no stop words. By default only the lexical target is written.

### Add a semantic and a hybrid target

Pass an embedding model, and Turbopuffer makes the vectors for you:

```sh
judy import wands --backend turbopuffer --region env:TURBOPUFFER_REGION \
  --index judy-wands-embedded --embed-model nvidia/nemotron-3-embed-8b
```

Each product gets a `product_semantic` attribute, which joins the name, class and description. The schema declares `"embed": "<model>"`
on it, and the first write carries `distance_metric: cosine_distance`. Turbopuffer embeds the text as it writes and bills the tokens, so
use a new namespace. A namespace created without a vector refuses `distance_metric`, and judy has not found a way to add `embed` to rows that are already there. Which models your region offers is in
Turbopuffer's embedding documentation. The load prints the tokens Turbopuffer reports. A full WANDS load embedded 4,183,644 tokens. Turbopuffer lists $0.05 per million tokens for `nvidia/nemotron-3-embed-8b`, so that load cost about $0.21. Check the current price in the embedding documentation. judy retries a write that Turbopuffer rate limits with a 429.

The command then writes three targets. `semantic` ranks by `["product_semantic", "ANN", ["Embed", "{{query}}"]]`. `hybrid` fuses the
BM25 request and the semantic one with `"rerank_by": ["RRF"]`.

## Improve a request

`judy suggest` and `judy tune` work on a `tpuf` target.

- **`judy tune`** sweeps the knobs of a target. A knob is a `{{params.name}}` in the request, for example the weight in
  `["Product", "{{params.title_boost}}", ["title", "BM25", "{{query}}"]]`. `judy init` writes a `title_boost` knob when it finds a title
  attribute. A value is taken only when it helps on the training and the held-out queries.
- **`judy tune --schema`** tries index settings, such as `product_name.stemming`, listed under `schema_knobs:` on the target. It scores each
  value on a [branch](https://turbopuffer.com/docs/branching) of the namespace and deletes the branch, so the live namespace changes
  only with `--apply`. See [Tune](../workflow/tune.md#tune-index-settings-on-a-branch-turbopuffer).
- **`judy suggest`** asks a model for variants of the request. The model reads the `rank_by` vocabulary (BM25, `Sum`, `Max`, `Product`, ANN,
  RRF) and the namespace schema, and judy keeps a variant only if it measurably helps. It drops a variant that has no `rank_by`, never uses
  `{{query}}`, or fuses fewer than two queries.

## Measure ANN recall

```sh
judy recall semantic --searches 25
```

Approximate search can miss neighbours that exact search finds. `judy recall` asks Turbopuffer to search with stored vectors,
both ways, and reports the share of the exact results that the approximate search returned. A value near 1 means a poor semantic score comes
from the vectors or the model, not from the index.

Three limits apply. The sample is stored vectors, so the number describes the index and not your judged queries. The endpoint refuses a
`rank_by` with `Embed`, so judy cannot measure one query. A namespace with no vector attribute returns 0, so judy refuses it before it asks.
Turbopuffer bills a call as a few queries.

## What judy does not do for Turbopuffer yet

| Command | Status |
|---|---|
| `judy tune` on a schema setting | A knob is a request parameter. Changing `stemming` or the tokenizer is a schema write and a background index rebuild, which `tune` does not do. |
| `judy import wands` | The semantic and hybrid targets need `--embed-model`. Without it, only the lexical target is written. |

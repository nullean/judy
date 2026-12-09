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

The table says which clause causes the gap. The plan says how Turbopuffer ran the request. It does not explain a score.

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
the same as Elasticsearch's standard analyzer: no stemming and no stop words. Only the lexical target is written. A semantic or hybrid
target needs a vector attribute and an embedding model, which this command does not set up yet.

## What judy does not do for Turbopuffer yet

| Command | Status |
|---|---|
| `judy suggest`, `judy tune` rewrites, the guide's template steps | They work on `dsl`, `esql` and `builder` targets only. |
| `judy import wands` | It writes the lexical target only. A semantic and a hybrid target need an embedding setup. |
| Vector and fused scores in `judy why` | The table covers BM25 clauses. The plan covers the rest. |

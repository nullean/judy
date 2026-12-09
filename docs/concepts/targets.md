# Targets

A target is anything that answers a query with a ranked list of documents. You define targets in `judy.yaml` and pick one with
`--target name`. There are six kinds; each says how to ask.

```yaml
connections:
  dev: {backend: elasticsearch, url: env:ES_URL, api_key: env:ES_API_KEY}     # env:NAME reads an environment variable when used
  tp:  {backend: turbopuffer, region: gcp-us-central1, api_key: env:TURBOPUFFER_API_KEY}
targets:
  full:    {dsl:     {connection: dev, index: docs, file: queries/full.json}}
  esql:    {esql:    {connection: dev, file: queries/full.esql}}
  dynamic: {builder: {connection: dev, index: docs, command: [node, build-query.js]}}
  puffer:  {tpuf:    {connection: tp, namespace: docs, file: queries/puffer.json}}
  api:     {http:    {url: "https://example.test/search?q={{query}}", hits: "$.results", id: url}}
  replay:  {run:     {file: earlier.run}}
docs: {id: url, title: title, text: [summary, body]}   # how ids and text are read from hits
```

Relative file paths resolve against the folder of the configuration file. Write secrets as `env:NAME`, which reads an environment
variable when it is used, so the file can be committed.

## `dsl`: a Query DSL template

A JSON file with placeholders. judy renders it for each query and sends it to `{index}/_search`.

| Placeholder | Replaced with |
|---|---|
| `{{query}}` | the query text (escaped for JSON) |
| `{{size}}` | the number of results wanted (the set's `k`, or `--k`) |
| `{{params.name}}` | a tuning parameter (see below) |

```json
{"size": "{{size}}",
 "_source": ["product_id", "product_name"],
 "query": {"multi_match": {"query": "{{query}}", "fields": ["product_name^3", "product_description"]}}}
```

Settings: `connection`, `index` and `file`. A template that sets its own `size` keeps it. Retrievers (`rrf`, `linear`) work like any
other body, so hybrid search is just a template.

## `tpuf`: a Turbopuffer request template

A JSON file with the same placeholders as `dsl`. judy renders it for each query and sends it to the `query` endpoint of a Turbopuffer
namespace. The template holds a `rank_by` for BM25, vector or hybrid search.

Settings: `connection` (a `turbopuffer` connection), `namespace` and `file`. A template that sets its own `limit`, `top_k` or
`include_attributes` keeps it. See [Against Turbopuffer](../getting-started/turbopuffer.md).

## `esql`: an ES|QL query

An inline `query` or a `file`, with named parameters: `?query`, `?size` and `?name` for your own parameters. judy only sends the
parameters a query actually uses.

```text
FROM docs METADATA _score
| WHERE MATCH(title, ?query)
| SORT _score DESC
| LIMIT ?size
```

Each result column that matches the `docs:` mapping is read as the id, title or text; `_score` is kept when present.

## `builder`: your own code

Your own code, in any language, builds the request for each query. judy starts the command once per query. It gives the
command the query as a JSON line on standard input and as `JUDY_*` environment variables. It reads one JSON line back, so the
request can depend on anything your code knows. A shell script is enough. See [dynamic query building](../workflow/dynamic-queries.md).

Settings:

| Setting | Meaning |
|---|---|
| `command` | the program and its arguments, as a list |
| `cluster` | the cluster to send the request to |
| `index` | the default index, for answers that name none |
| `cwd` | the working folder. It defaults to the configuration's folder, and a relative `./program` resolves against it |
| `timeout_seconds` | how long to wait for an answer. The default is 60 |
| `lifetime` | `query` (the default) starts a new process for each query. `process` keeps one long-lived command that reads a line per query and echoes its `id`. Use it for builders that are slow to start |

## `http`: any search API

Calls a URL and reads hits from a JSON response.

| Setting | Meaning |
|---|---|
| `url` | the URL; `{{query}}` and `{{size}}` are filled in (and URL-encoded) |
| `method` | `GET`, or `POST` when there is a `body_file` |
| `headers` | a map; values may be `env:` references |
| `body_file` | a JSON body template with the same placeholders |
| `hits` | a JSONPath to the array of hits, `$` by default |
| `id`, `title`, `text`, `score` | the fields to read from each hit; they default to the `docs:` mapping |

## `run`: a TREC run file

Reads a file written by another system, with lines of `topic Q0 doc rank score tag`. Nothing is searched, so it needs no cluster
and the same file always gives the same scores. It is how you try judy offline, and how you score a system judy cannot call.

## Tuning parameters

A target can carry `params`, which fill `{{params.name}}` in a template or are passed to a builder:

```yaml
targets:
  full: {dsl: {cluster: dev, index: docs, file: queries/full.json}, params: {title_boost: 3}}
```

`--target full:title_boost=5` overrides a parameter for one run, and `judy compare full full:title_boost=5 --set …` compares the
two. A boost sweep is a loop of compares.

## Reading hits: the `docs` mapping

```yaml
docs:
  id: product_id           # the field that holds the id judgements use
  title: product_name      # shown in reports and sent to the judge
  text: [product_description]   # sent to the judge and the advisors, clipped
  normalize: [lowercase, trailing-slash, strip-host]   # optional, for ids that are URLs
```

`id` is read from the document's `_source` (or a returned field), not from `_id`, so judgements can use any stable key.

`strip-host` removes the scheme and host from every absolute http(s) URL. That merges `https://youtube.com/watch?v=a` and
`https://www.elastic.co/watch?v=a` into one id. To strip only your own site, list its hosts after a colon, with commas and no
spaces: `strip-host:www.elastic.co,elastic.co`. Hosts match without regard to case. A URL on another host keeps its scheme and
host, so `https://youtube.com/watch?v=a` stays distinct. The other rules still apply to it.

`strip-fragment` removes the `#fragment` from an id: `/docs/a#install` becomes `/docs/a`, and
`https://www.elastic.co/docs/a#x` becomes `https://www.elastic.co/docs/a`. It cuts at the first `#`. Use it when a RAG answer
records passage ids but the judgements are per page, so that both sides meet at page level. It runs before `trailing-slash`
and `lowercase`, so `/A/#x` becomes `/a`. An id that is only a fragment becomes an empty string.

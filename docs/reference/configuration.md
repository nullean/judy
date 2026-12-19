# Configuration: `judy.yaml`

judy reads `judy.yaml` from the current folder, or the file named by `--config`. Relative paths inside it resolve against its
folder.

```yaml
connections:
  dev: {backend: elasticsearch, url: env:ES_URL, api_key: env:ES_API_KEY}
targets:
  full:    {dsl:     {connection: dev, index: docs, file: queries/full.json}, params: {title_boost: 3}}
  esql:    {esql:    {connection: dev, file: queries/full.esql}}
  dynamic: {builder: {connection: dev, index: docs, command: [node, build-query.js]}}
  api:     {http:    {url: "https://example.test/search?q={{query}}", hits: "$.results", id: url}}
  replay:  {run:     {file: earlier.run}}
docs: {id: url, title: title, text: [summary, body], normalize: [trailing-slash]}
judge: {provider: anthropic}
grade: {provider: anthropic, model: claude-sonnet-5-5}
modes: {semantic_fields: [body_semantic]}
```

## Secrets

A value that starts with `env:` reads an environment variable when it is used, so the file can be committed. judy also accepts a
secret written inline, so nothing stops you committing one: use `env:`.

## `connections`

A map of names to connections. Each connection names its `backend`, the search engine it reaches. The backends are
`elasticsearch` and `turbopuffer`.

| Key | Meaning |
|---|---|
| `backend` | the search engine: `elasticsearch` or `turbopuffer` |

An `elasticsearch` connection also takes these keys:

| Key | Meaning |
|---|---|
| `url` | the cluster URL |
| `api_key` | an API key (`ApiKey` authentication) |
| `username`, `password` | basic authentication, as an alternative |

A `turbopuffer` connection takes these keys:

| Key | Meaning |
|---|---|
| `region` | the region, such as `gcp-us-central1`; judy calls `https://REGION.turbopuffer.com` |
| `api_key` | an API key, sent as a bearer token. Defaults to `env:TURBOPUFFER_API_KEY` |
| `url` | a host to use instead of the region's host |

A connection needs a `region` or a `url`.

`clusters` is the older name for a map of Elasticsearch connections, and judy still reads it. A `clusters` entry needs no `backend`.
A name cannot appear in both sections.

## `targets`

A map of names to a target. Each has one kind key (`dsl`, `esql`, `builder`, `tpuf`, `http` or `run`) holding the settings, and optionally
`params`. See [Targets](../concepts/targets.md).

| Kind | Settings |
|---|---|
| `dsl` | `connection`, `index`, `file` (a Query DSL template) |
| `esql` | `connection`, and exactly one of `query` (inline) or `file` |
| `tpuf` | `connection`, `namespace`, `file` (a Turbopuffer request template) |
| `builder` | `command` (a list), `connection`, `index`, `cwd`, `timeout_seconds`, `lifetime` (`query`, the default, or `process`) |
| `http` | `url`, `method`, `headers`, `body_file`, `hits`, `id`, `title`, `text`, `score` |
| `run` | `file` (a TREC run file) |

`params` is a map of tuning parameters for `{{params.name}}` in templates and for builders. `--target name:key=value` overrides one
for a run.

`knobs` is a map from a parameter name to the values `judy tune` may try for it: `knobs: {title_boost: [1, 2, 3, 4]}`. The builder or
template must read that parameter. judy never tries a value you did not list. See [Tune](../workflow/tune.md).

`schema_knobs` is the same for index settings of a `tpuf` target: a map from `attribute.setting` to the values
`judy tune --schema` may try on a branch of the namespace, such as `schema_knobs: {title.stemming: [true], title.k1: [0.9, 1.5]}`.

## `docs`

How documents are read from hits.

| Key | Meaning |
|---|---|
| `id` | the field holding the id your judgements use (read from `_source`, not `_id`) |
| `title` | the title, for reports and the LLM |
| `text` | a list of fields holding the text, for the LLM and the advisors |
| `normalize` | ids are made comparable on both sides: `lowercase`, `trailing-slash`, `strip-fragment` (cuts the id at the first `#`, so passage ids meet page ids), `strip-host`, or `strip-host:host1,host2` to strip only those hosts |

## `judge`

The LLM behind `judge`, `diagnose`, `suggest` and `synthesize`.

| Key | Meaning |
|---|---|
| `provider` | `anthropic`, `openai` or `eis` |
| `model` | the model (for `eis`, the name recorded with labels) |
| `api_key` | `env:NAME`; Anthropic defaults to `env:ANTHROPIC_API_KEY` |
| `base_url` | for OpenAI-compatible endpoints and proxies |
| `cluster`, `inference_id` | for `eis`: the connection (`cluster`) and the chat-completion endpoint, such as `.anthropic-claude-4.5-haiku-chat_completion` |
| `effort` | an optional effort level for Anthropic models that accept one |
| `batch_size` | documents graded per model call |

`--provider` and `--model` on a command override these for one run.

## `grade`

The LLM behind [`judy grade`](commands.md#judy-grade-set). It takes the same keys as `judge`. Without a `grade:` section, `judy grade` uses the `judge:` section.

```yaml
judge: {provider: anthropic, model: claude-haiku-5-5}
grade: {provider: anthropic, model: claude-sonnet-5-5}
```

Use a grader model that is not the model that wrote the answers. Judy prints a warning when they are the same. A key that is invalid names the `grade` section in its message. `--provider` and `--model` on `judy grade` override the section for one run.

## `modes`

| Key | Meaning |
|---|---|
| `semantic_fields` | fields that make a `match` on them count as semantic, such as a `semantic_text` field. See [modes](../concepts/modes.md) |

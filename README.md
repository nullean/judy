# judy

Search relevance judgements, ranking metrics and LLM relevance judging. Point it at a search endpoint or at
Elasticsearch (Query DSL or ES|QL), score a set of judged queries, and compare a baseline with a candidate.

**Status: working locally, not released.** The engine and CLI are built and tested against fakes and TREC run files.
The Elasticsearch requests (Query DSL, ES|QL, `_inference`) and the Anthropic and OpenAI-compatible backends have not
yet been run against a live service, so treat them as untested until you have.

## Try it with no cluster

`examples/offline` scores two TREC run files against a tiny judgement set:

```sh
dotnet build -c Release src/Nullean.Judy.Cli
J=$PWD/.artifacts/bin/Nullean.Judy.Cli/release/judy
cd examples/offline
$J run fruit.judgements.yaml --target baseline    # scorecard, exit 1 if a gate is breached
$J run fruit.judgements.yaml --target candidate
$J compare fruit.baseline.results.yaml fruit.candidate.results.yaml   # paired, with a randomization test
```

## Against a real Elasticsearch

Copy `mise.local.env.example` to `mise.local.env` (git-ignored) and set `ES_URL` and `ES_API_KEY`.

```sh
mise run create-index     # creates and seeds judy-validation-docs, and keeps it
cd validation/live
mise exec -- ../../.artifacts/bin/Nullean.Judy.Cli/release/judy run live.judgements.yaml --target dsl
mise run delete-index     # when you are done
```

`validation/live/run.sh` and `judge.sh` seed the index themselves and delete it on exit (so they replace a kept one).

## Commands

| Command | What it does |
|---|---|
| `judy run <set> --target t` | Runs the set, prints the scorecard (`--format text\|md\|json`), writes `{set}.{target}.results.yaml` and, when judy built the request, `.requests.jsonl`. Exit 1 when a gate is breached, 3 when searches failed. Appends markdown to `$GITHUB_STEP_SUMMARY` when set. |
| `judy compare <baseline> <candidate>` | Each side is a results file, or a target to run now (needs `--set`). Per-query deltas, wins/losses, a paired randomization test, `--max-regression` for a CI gate. `name:key=value` runs a target with a parameter changed. |
| `judy judge <set> --target t` | The LLM labels unjudged top-k documents into `{set}.llm.yaml`. `--dry-run` counts calls first; `--max-calls` caps spend. |
| `judy diagnose <set> --target t` | An LLM explains why the worst queries rank their relevant documents badly. Unlike `judge` it sees the request, what came back, and the judged documents that did not (text fetched from a `dsl` target, with ids that match nothing flagged). Writes `{set}.{target}.diagnosis.md`. `--dry-run`, `--query`, `--max-queries`. |
| `judy suggest <set> --target t` | An LLM proposes variants of a `dsl` or `esql` target's template. judy validates them (must parse, use `{{query}}`/`?query`, differ from the current one), runs each against the whole set and compares it with the current template on the queries the model saw and on a hash-chosen holdout (`--holdout 0.3`) it did not. A gain on seen queries only is reported as likely overfit. Variants are written next to the set; your configuration is never changed. |
| `judy review <set>` | Approve, reject or skip each LLM label. An approved label counts as a human rating. |
| `judy import docs-builder\|website-search\|trec` | Convert older judgement lists. |
| `judy export trec\|run` | Write topics/qrels, or a results file's run, for trec_eval or ranx. |

Exit codes: 0 ok, 1 a gate breached or a comparison regressed, 2 usage or an invalid file, 3 an IO error or failed searches.

## Judgement sets

```yaml
name: fruit
k: 5                         # depth
gates:                       # per target; a breach exits 1
  candidate: {ndcg@5: 0.7, success@1: 0.5}
queries:
  - q: yellow fruit
    id: q1                   # optional stable key; defaults to q
    intent: wants fruits that are yellow   # optional; the LLM judge reads it
    tags: [colour]           # metrics are also reported per tag
    ratings: {/banana: 3, /lemon: 2, /apple: 0}   # grades 0-3
  - q: citrus
    relevant: [/lemon, /orange]               # shorthand: grade 1
```

Metrics: Success@k, Precision@k, Recall@k, MRR@k, nDCG@k (exponential gain, normalised by all judged documents), ERR@k
and Judged@k. Queries with no relevant document are counted and left out of the means.

## Configuration: `judy.yaml`

```yaml
clusters:
  dev: {url: env:ES_URL, api_key: env:ES_API_KEY}     # secrets are env: references only
targets:
  full:    {dsl:     {cluster: dev, index: docs, file: queries/full.json}}   # {{query}} {{size}} {{params.x}}
  esql:    {esql:    {cluster: dev, file: queries/full.esql}}                # ?query ?size ?x
  dynamic: {builder: {cluster: dev, index: docs, command: [node, build-query.js]}}
  api:     {http:    {url: "https://example.test/search?q={{query}}", hits: "$.results", id: url}}
  replay:  {run:     {file: earlier.run}}                                    # a TREC run file
docs: {id: url, title: title, text: [summary, body]}   # how ids and text are read from hits
judge: {provider: anthropic}   # or openai (base_url, model) or eis (cluster, inference_id)
```

A `builder` is a long-lived process: judy writes one JSON line per query
(`{"v":1,"id":1,"query":"...","size":10,"queryId":"q1","params":{}}`) and reads one back that echoes the `id` and carries
either `{"dsl":{...}}` or `{"esql":"...","params":[...]}`. judy runs the request, so it always knows what was sent.

The LLM judge sees the query, the optional `intent` and each document's title and text. It never sees the request, scores
or ranks.

## Known limits

- Documents that are judged but absent from the index are not detected; they count as misses.
- Imported alternates (website-search) all get grade 3.
- No JUnit output or `--calibrate` yet.
- `suggest` only works on `dsl` and `esql` targets, and `diagnose` can only fetch missing documents from a `dsl` target. A variant that scores better is a hypothesis: with a small set the p-values stay high, so check it on queries the set does not hold.

## Develop

```sh
mise run setup   # restore the local .NET tools
mise run test    # build, then run every test project
mise run check   # formatting (curb) and workflow findings (zizmor)
```

The SDK version lives in `global.json`. Libraries target net10.0 and net11.0; the tool and the tests target net11.0.

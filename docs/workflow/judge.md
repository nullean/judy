# The LLM judge

Semantic search surfaces documents nobody judged, and unjudged documents count as not relevant. `judy judge` has an LLM label
the unjudged documents a target returns, so scores stop depending on which documents happened to be judged.

## What it sees, and what it never sees

The judge sees **the query, the optional `intent`, and each document's title and text**. It never sees the search request, the
scores or the ranks. That is deliberate: the question is "is this document relevant to this query", and an answer that knew
how the engine ranked it could be flattered by it. Contrast the advisors in [diagnose and suggest](diagnose-suggest.md), which
see the request because their question is about how the engine read the query.

## Count first

```text
$ judy judge wands.judgements.yaml --target hybrid --dry-run
ran 480 queries against hybrid in 15.5s
539 documents need a label, which takes up to 176 calls to claude-haiku-5-5. Nothing was sent.
```

`--dry-run` runs the target, counts the unjudged documents in each query's top k, and says how many model calls that is. Nothing
is sent. Then run it for real, with a cap:

```sh
judy judge wands.judgements.yaml --target hybrid --max-calls 200
```

`--max-calls` (default 200) stops spending at that many calls. Documents are graded in batches (`judge.batch_size`).

## Where the labels go

Labels are written to `{set}.llm.yaml` next to the set, as a cache keyed by query and document, with the model that wrote them.
They are never written into your judgement set. A document that already has a label is not asked about again.

By default scores count LLM labels where no human rating exists (`--labels all`). `--labels human` ignores them, so you can
always see both numbers.

## Review

```sh
judy review wands.judgements.yaml
```

`judy review` shows each LLM label and lets you approve, reject or skip it. An approved label counts as a human rating; a
rejected one is ignored and not asked again.

## Backends

Configure the judge in `judy.yaml`:

```yaml
judge: {provider: anthropic}                                   # ANTHROPIC_API_KEY, or judge.api_key: env:NAME
# judge: {provider: openai, base_url: "https://…/v1", model: gpt-…, api_key: env:OPENAI_API_KEY}
# judge: {provider: eis, cluster: live, inference_id: .anthropic-claude-4.5-haiku-chat_completion}
```

| Provider | Notes |
|---|---|
| `anthropic` | the Messages API; `model`, `effort` and `batch_size` are optional |
| `eis` | a chat-completion endpoint on an Elasticsearch cluster, such as Elastic Inference Service |
| `openai` | any OpenAI-compatible endpoint (`base_url`, `model`). Not yet run against a live service |

`--provider` and `--model` override the configuration for one run.

## Starting from nothing: `judy synthesize`

No judgements yet? `judy synthesize corpus.ndjson --id url --title title --text body` has an LLM write keyword and question
queries for each document, and builds a set in which each document is the grade-3 answer to its own queries. Each query is tagged
`style:keyword` or `style:question`, so you can see which kind a search handles better. It is a quick way to a first scorecard.
It flatters retrieval, because the queries come from the documents' own words: replace it with real judgements for decisions.

# Get a first score from nothing

You have an Elasticsearch index and no judged queries. By the end you have a scorecard, a list of what is wrong with it, and
a set you can grow. It takes a few model calls, which you can count before you spend them.

## 1. Tell judy about your index

Let judy read the mapping and write a starting point (it asks the cluster named by `ES_URL` and `ES_API_KEY`, and writes no secret):

```sh
judy init products
```

It writes `judy.yaml` and `queries/lexical.json` (and a semantic target when the index has a `semantic_text` field), and notes what
it assumed: check them, because it guesses the title and id fields from their names. No cluster to hand? Save the response of
`GET products/_mapping` and pass `--mapping-file`. To write it yourself instead, here is what it would write.

Create `judy.yaml`. A **target** is whatever answers a query. Here it is a Query DSL template; `{{query}}` and `{{size}}` are
filled in for every query.

```yaml
clusters:
  live: {url: "env:ES_URL", api_key: "env:ES_API_KEY"}
targets:
  lexical: {dsl: {cluster: live, index: products, file: queries/lexical.json}}
docs: {id: sku, title: name, text: [description]}
judge: {provider: anthropic, model: claude-haiku-5-5}
```

```json
{"size": "{{size}}",
 "query": {"multi_match": {"query": "{{query}}", "fields": ["name^3", "description"]}}}
```

`docs:` says which fields hold a page's id, title and text. Keys come from environment variables and never go into files.

## 2. Write a first set of queries

Export a sample of your documents, one JSON object per line (for example with a `_search` over a few hundred documents, or a
scroll, written out with `jq -c '.hits.hits[]._source'`), and let a model write queries for them. This step calls a model, so it
needs the provider's key in the environment (`ANTHROPIC_API_KEY` for the default provider; others in
[Providers](../llm/providers.md)). Steps 1 and 3 need only the Elasticsearch key (`ES_API_KEY`), which needs read access to the index (`init` also reads its mapping). `--dry-run` prints the number of model calls, not dollars: multiply it by your provider's price for one call (see [Controlling cost](../llm/trust.md#controlling-cost)):

```sh
judy synthesize corpus.ndjson --id sku --title name --text description --max-docs 50 --name products \
  --output products.judgements.yaml --dry-run          # counts the calls, sends nothing
judy synthesize corpus.ndjson --id sku --title name --text description --max-docs 50 --name products \
  --output products.judgements.yaml
```

Each document is the right answer to the queries written for it. That flatters the search, because the queries use the
document's own words, so treat the numbers as a smoke test. If you have a query log, start from it instead with `judy import queries` (see [Start from your query log](query-log.md)):
real queries are worth more than any synthetic one.

## 3. Measure

```sh
judy run products.judgements.yaml --target lexical
```

The scorecard has `success@1` (the right page first), `mrr@10` and `ndcg@10`. The results file it wrote is your baseline.

## 4. Find out what to fix

```sh
judy triage products.judgements.yaml --target lexical
```

On a fresh synthetic set most misses land in **unjudged above**: your search returned pages that are as good as the one the
model wrote the query for, and the set does not know. Follow the `next:` lines:

```sh
judy judge products.judgements.yaml --target lexical --dry-run     # how many calls?
judy judge products.judgements.yaml --target lexical --max-calls 20
judy review products.judgements.yaml                               # you approve or reject each grade
judy triage products.judgements.yaml --target lexical
```

After review, the misses that remain are real. See [A query ranks the right page too low](ranks-too-low.md) and
[The right page is missing](page-is-missing.md).

## What you have now

- a target, a set and a baseline;
- a way to say whether a change helped: [Did my change help?](did-my-change-help.md);
- a loop you can repeat. Add real queries as you meet them.

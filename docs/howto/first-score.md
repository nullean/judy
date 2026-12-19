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
connections:
  live: {backend: elasticsearch, url: "env:ES_URL", api_key: "env:ES_API_KEY"}
targets:
  lexical: {dsl: {connection: live, index: products, file: queries/lexical.json}}
docs: {id: sku, title: name, text: [description]}
judge: {provider: anthropic, model: claude-haiku-5-5}
```

```json
{"size": "{{size}}",
 "query": {"multi_match": {"query": "{{query}}", "fields": ["name^3", "description"]}}}
```

`docs:` says which fields hold a page's id, title and text. Keys come from environment variables and never go into files.

## 2. Write a first set of queries

A first set needs queries. Pick the case that fits.

**You have a search log.** Real queries are worth more than any synthetic one. Hand the log to `init` in step 1 (`judy init products
--queries log.txt`), or run `judy import queries` later (see [Start from your query log](query-log.md)). The set has the queries and
no rated page yet.

**You have no log.** Let a model write queries from a sample of the documents in your index. judy reads the documents through the
`docs:` mapping of `judy.yaml`, so you export nothing. On Elasticsearch the sample is random with a fixed seed. On Turbopuffer, `--index` names the namespace, and the sample is spread across its ids, so the same namespace gives the same sample. This step calls a model, so it needs the provider's key in the environment
(`ANTHROPIC_API_KEY` for the default provider; others in [Providers](../llm/providers.md)) and a `judge:` section in `judy.yaml`.
`--dry-run` prints the number of model calls, not dollars. Multiply it by your provider's price for one call (see
[Controlling cost](../llm/trust.md#controlling-cost)):

```sh
judy synthesize --index products --max-docs 50 --name products --dry-run     # counts the calls, sends nothing
judy synthesize --index products --max-docs 50 --name products
```

Each document is the right answer to the queries written for it. That flatters the search, because the queries use the document's
own words. Treat the numbers as a smoke test. A file of documents works too: `judy synthesize corpus.ndjson --id sku --title name --text
description`.

## 3. Measure, and see what comes next

```sh
judy improve --run
```

`improve` runs every set on every target, prints a `score:` line for each, and then prints the plan: the commands to run, in order,
with what each costs. `--run` also runs the free steps at the start of the plan. It stops at the first step that calls a model or needs
a person, and says so. Run it again after each step: it rebuilds the plan from the new state.

A set whose queries have no rated page cannot be scored yet. `improve` says that, and its first step is `judy judge ... --dry-run`.

To measure one set on one target, without the plan:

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
- a loop you can repeat. Add real queries as you meet them with [`judy add`](add-a-query.md).

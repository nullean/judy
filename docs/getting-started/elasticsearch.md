# Against Elasticsearch, on real data

[WANDS](https://github.com/wayfair/WANDS) is Wayfair's product search dataset (MIT licence): 480 queries, 42,994 products and
231,873 human judgements (Exact, Partial, Irrelevant). It is a good first test because the answers are not obvious.

## 1. Get the data and convert it

`judy import wands` writes the judgement set and an Elasticsearch bulk file:

```sh
COMMIT=3b74dcf4ba29ab8ff3e6a50b5b09fc627cb882b5
mkdir wands && for f in query label product; do
  curl -fsSL -o wands/$f.csv "https://raw.githubusercontent.com/wayfair/WANDS/$COMMIT/dataset/$f.csv"
done
judy import wands wands --output .
```

```text
wands.judgements.yaml: 480 queries, 231873 judgements
wands.products.ndjson: 42994 products
1575 products were labelled twice for the same query (16 with different labels; the higher grade was kept)
```

Exact becomes grade 3, Partial grade 1, Irrelevant grade 0.

## 2. Index the products

Set `ES_URL` and `ES_API_KEY`. The mapping adds a `semantic_text` field fed from the name, class and description, so you can
compare lexical, semantic and hybrid search. It runs inference over every product, so loading takes a few minutes. If your
cluster has no inference endpoint, leave out `product_semantic` and the semantic and hybrid targets.

```sh
curl -s -X PUT "$ES_URL/judy-wands" -H "Authorization: ApiKey $ES_API_KEY" -H 'Content-Type: application/json' -d '{
  "mappings": {"properties": {
    "product_id": {"type": "keyword"},
    "product_name": {"type": "text", "copy_to": "product_semantic"},
    "product_class": {"type": "text", "copy_to": "product_semantic"},
    "category_hierarchy": {"type": "text"},
    "product_description": {"type": "text", "copy_to": "product_semantic"},
    "product_features": {"type": "text"},
    "product_semantic": {"type": "semantic_text"}}}}'

mkdir chunks && split -l 2000 wands.products.ndjson chunks/c-
for c in chunks/c-*; do
  curl -s -X POST "$ES_URL/judy-wands/_bulk" -H "Authorization: ApiKey $ES_API_KEY" \
    -H 'Content-Type: application/x-ndjson' --data-binary @"$c" -o /dev/null -w '%{http_code}\n'
done
curl -s -X POST "$ES_URL/judy-wands/_refresh" -H "Authorization: ApiKey $ES_API_KEY"
```

## 3. Describe your search

A target is a Query DSL body with `{{query}}` and `{{size}}` placeholders. Write secrets as `env:` references so the file can be committed:

```yaml
# judy.yaml
clusters:
  live: {url: "env:ES_URL", api_key: "env:ES_API_KEY"}
targets:
  lexical: {dsl: {cluster: live, index: judy-wands, file: queries/lexical.json}}
docs: {id: product_id, title: product_name, text: [product_description]}
```

```sh
mkdir queries && cat > queries/lexical.json <<'EOF'
{"size": "{{size}}",
 "_source": ["product_id", "product_name", "product_class", "product_description"],
 "query": {"multi_match": {"query": "{{query}}",
   "fields": ["product_name^3", "product_class^2", "category_hierarchy", "product_description", "product_features"]}}}
EOF
```

The `docs:` line tells judy how to read an id, a title and text from each hit. The id must be the same value your judgements use
(here the WANDS `product_id`).

## 4. Score it

```text
$ judy run wands.judgements.yaml --target lexical
ran 480 queries against lexical in 12.2s
set wands  target lexical  labels human
queries 480 (479 scorable)

all
  success@1  0.820
  success@3  0.900
  mrr@10     0.860
  ndcg@10    0.594
  recall@10  0.057
  err@10     0.540
  judged@10  0.865

tag words:1
  success@1  0.957
  success@3  0.957
  mrr@10     0.957
  ndcg@10    0.900
…
tag words:3+
  success@1  0.813
  success@3  0.902
  mrr@10     0.858
  ndcg@10    0.566
…
misses: no relevant result in the top 10 (32)
  beds that have leds
  bathroom vanity knobs
  non slip shower floor tile
  medium size chandelier
  nautical platters
  ... and 27 more
wrote wands.lexical.results.yaml
```

What one command gives you:

- **Headline metrics.** Seven numbers, so a change that trades one for another is visible.
- **Automatic groups.** judy tags every query with its length (`words:1`, `words:2`, `words:3+`) and how it was answered
  (`mode:lexical`). A one-word query scores 0.900 and a three-word query 0.566: the long queries are where this search is weak.
- **Misses.** The 32 queries with nothing relevant in the top ten, named. Start there.
- **A results file.** `wands.lexical.results.yaml` holds every query's metrics and ranked ids, so later comparisons need no
  cluster. `wands.lexical.requests.jsonl` holds the exact request sent for each query.

`judged@10  0.865` says 86.5% of what the search returned in the top ten has a judgement. The rest counts as not relevant, so
keep an eye on it, especially for semantic search, which surfaces documents nobody labelled. The [judge](../workflow/judge.md)
fills those gaps.

## Next

[Compare](../workflow/compare.md) lexical with hybrid search, or [measure a router](../concepts/modes.md).

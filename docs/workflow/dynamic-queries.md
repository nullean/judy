# Dynamic query building

Most real search is not one static template. The application looks at the query and decides: a short query goes lexical, a long
one goes semantic, a filter is added when the user is in a region, a boost depends on the tenant. A static template cannot measure
that, and a copy of the logic in a test drifts from production.

A `builder` target runs **your query-building code** as a long-lived process. judy writes one JSON line per query to its standard
input and reads one JSON line back from its standard output. judy then sends the request to Elasticsearch itself, so it always
knows exactly what was sent, and records it.

```yaml
targets:
  router: {builder: {cluster: live, index: judy-wands, command: [./router.sh]}}
```

## The protocol (version 1)

### A request line, from judy

```text
{"v":1,"id":1,"query":"salon chair","size":10,"queryId":"0","params":{}}
```

| Field | Meaning |
|---|---|
| `v` | the protocol version, `1` |
| `id` | a number to echo back in the answer |
| `query` | the query text |
| `size` | how many results judy wants |
| `queryId` | the query's id in the judgement set |
| `params` | the target's [tuning parameters](../concepts/targets.md#tuning-parameters), with numbers and booleans typed |

### An answer line, from your code

Exactly one line per request, echoing the `id`, with one of:

| Answer | Meaning |
|---|---|
| `{"id":1,"dsl":{…}}` | a Query DSL body, sent to `{index}/_search` |
| `{"id":1,"esql":"FROM …","params":[{"name":value}]}` | an ES\|QL query with named parameters |
| `{"id":1,"error":"why"}` | the builder cannot build this query; the run reports it |

And, optionally, next to `dsl` or `esql`:

| Field | Meaning |
|---|---|
| `"index"` | the index for this query, overriding the target's `index` (required if the target sets none) |
| `"mode"` | `"lexical"`, `"semantic"` or `"hybrid"`: what this request is. It wins over what judy infers from the request |

Blank lines are skipped. A line that is not JSON, a builder that exits before answering, or no answer within `timeout_seconds`
(60 by default) is an error that names the problem and includes the end of the builder's standard error.

## A builder in a dozen lines

This one is a router: queries of `MIN_WORDS` words (default 3) or more go semantic, the rest lexical. It states its mode. It needs
`jq`, and any language works the same way.

```sh
#!/bin/bash
SRC='["product_id","product_name","product_class","product_description"]'
while IFS= read -r line; do
  echo "$line" | jq -c --argjson min "${MIN_WORDS:-3}" --argjson src "$SRC" '
    (.query | split(" ") | map(select(length > 0)) | length) as $words
    | if $words >= $min
      then {id: .id, mode: "semantic", dsl: {size: .size, _source: $src, query: {semantic: {field: "product_semantic", query: .query}}}}
      else {id: .id, mode: "lexical", dsl: {size: .size, _source: $src, query: {multi_match: {query: .query, fields: ["product_name^3","product_class^2","category_hierarchy","product_description","product_features"]}}}}
      end'
done
```

Asked about a short and a long query, it answers (real output, with the field lists abbreviated):

```text
{"id":1,"mode":"lexical","dsl":{"size":10,"_source":[…],"query":{"multi_match":{"query":"salon chair","fields":["product_name^3", …]}}}}
{"id":2,"mode":"semantic","dsl":{"size":10,"_source":[…],"query":{"semantic":{"field":"product_semantic","query":"low profile loveseat recliner"}}}}
```

## Wrapping your real query builder

The point of a builder is that it is the code your application runs. Whatever language you build queries in, a wrapper that reads
a line, calls the query-building function and prints the request is enough. In pseudo-code:

```text
for each line on stdin:
    request = parse(line)
    body    = build_search_request(request.query, request.params)   # your application's function
    print(json({id: request.id, dsl: body}))
```

A few rules keep it reliable:

- **Echo the `id`.** judy matches answers to requests by it.
- **One line, flushed.** Write the answer as a single line and flush standard output.
- **Keep standard output for answers.** Log to standard error, which judy shows when something fails.
- **Do not search.** Return the request. judy sends it, so it can record exactly what was sent and talks to the cluster the
  same way as for every other target.

judy sends a builder one query at a time and starts the process on the first query, once per run. The command resolves against
the folder of the configuration file (or the target's `cwd`), so `./router.sh` works from anywhere.

## What you get

A builder target is an ordinary target: `judy run`, `judy compare`, `judy modes` and gates all work on it, and
`{set}.{target}.requests.jsonl` holds the request your code built for every query:

```text
{"id":"0","hash":"0d6519b2be78","request":{"size":10,"_source":[…],"query":{"multi_match":{…}}}}
```

Because a builder can state its mode, `mode:semantic` and `mode:lexical` groups appear in the scorecard even when the request
alone would not say. See [modes](../concepts/modes.md) for what to do with them.

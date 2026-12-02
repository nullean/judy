# Lexical, semantic and hybrid

Metrics only look at the ranked list, so they score every retrieval mode alike. What judy adds around that is knowing *how* each
query was answered, so you can ask whether lexical, semantic or hybrid retrieval does better, for which queries, and whether a
router picks well.

## How judy knows the mode

judy works the mode out from the request it sent:

| Request | Mode |
|---|---|
| a `semantic`, `knn`, `sparse_vector`, `text_expansion` or `rank_vectors` query | semantic |
| a `match`, `multi_match`, `combined_fields`, `query_string` or `simple_query_string` on ordinary fields | lexical |
| an `rrf` retriever (or a request that is both) | hybrid |
| ES\|QL `KNN(...)`, `TEXT_EMBEDDING(...)`, `SPARSE_VECTOR(...)` | semantic |
| ES\|QL `QSTR(...)`, `KQL(...)`, `MATCH(field, ...)` | lexical |
| ES\|QL `\| FUSE` | hybrid |

A `match` on a `semantic_text` field looks lexical in the request, but it is a semantic query. Tell judy which fields are semantic
in `judy.yaml`:

```yaml
modes: {semantic_fields: [product_semantic]}
```

A [builder](../workflow/dynamic-queries.md) can also state its mode (`"mode": "semantic"` next to the `dsl`), and that always wins
over inference.

## Automatic groups

Every scorecard and results file reports each metric per group, next to your own tags:

- `mode:lexical`, `mode:semantic`, `mode:hybrid`
- `words:1`, `words:2`, `words:3+`, the query length in words

```text
tag words:1
  ndcg@10    0.900
…
tag words:3+
  ndcg@10    0.566
```

On WANDS a one-word query scores 0.900 with lexical search and a three-word query 0.566: where the search is weak is a fact you
get without asking.

## `judy modes`: is your router worth it?

A *router* picks a retrieval mode per query. "Only go semantic above two words" is a common one, and a plausible one.
`judy modes` runs targets that each retrieve one way, and optionally a router, and compares them query by query:

```text
$ judy modes wands.judgements.yaml --target lexical --target semantic --target hybrid --router router
ndcg@10 over 479 queries

  lexical                  0.594  (lexical)
  semantic                 0.635  (semantic)
  hybrid                   0.662  (hybrid)
  oracle (best per query)  0.728
  router (router)          0.624

router vs oracle: -0.104 (perfect routing would add 0.104)
router vs best single target (hybrid): -0.038
…
routed by mode:
  lexical      131 queries  0.667
  semantic     348 queries  0.608

by query length (best target, and the oracle for that group)
  words:1     23 queries  lexical 0.900  semantic 0.823  hybrid 0.907*  router 0.900  oracle 0.938
  words:2    108 queries  lexical 0.617  semantic 0.684  hybrid 0.694*  router 0.617  oracle 0.778
  words:3+   348 queries  lexical 0.566  semantic 0.608  hybrid 0.636*  router 0.608  oracle 0.698
```

- **Oracle.** The best fixed target for every query. It is the ceiling for any router built from those modes.
- **Router vs oracle.** How much a perfect router would add (here 0.104).
- **Router vs best single target.** Whether routing beats simply always running the best mode. Here it does not: hybrid wins by
  0.038.
- **Routed by mode.** How the router actually split the queries, and what each half scored.
- **By query length.** The best target in each bucket (marked `*`), next to the oracle for that bucket.

On this data hybrid beats every single mode in every length bucket, semantic beats lexical from two words up, and lexical beats
semantic only on one-word queries. Your data will differ; the point is to find out in a minute.

Targets for `modes` are ordinary [targets](targets.md): two or more that each retrieve one way (`--target` is repeatable), and a
router that is usually a [builder](../workflow/dynamic-queries.md) with `--router`. A target that fails is reported by name and the
command exits 3, never as a score of zero.

## Holes in the judgements

Semantic retrieval surfaces documents nobody judged, and unjudged documents count as not relevant. A semantic or hybrid target can
therefore look worse than it is. `judy compare` warns when the two sides judged noticeably different shares of their top results,
and [`judy judge`](../workflow/judge.md) fills the gaps.

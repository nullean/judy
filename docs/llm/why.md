# Why is a document not the top result

`judy why` answers two questions about one query. Why is the document you want not the top result? And why does the document not
appear at all? It asks Elasticsearch to [explain](https://www.elastic.co/docs/api/doc/elasticsearch/operation/operation-explain)
the score of that document, and of the result above it, for the exact request judy sent.

Most of the command needs no model. A model reads the explanation only when you pass `--llm`.

## How it works

```mermaid
flowchart LR
    Q["Judged query"] --> Run["Run it on the target"]
    Run --> Req["The request judy sent"]
    Req --> Query["Take its query"]
    Query --> E1["_explain the wanted document"]
    Query --> E2["_explain the top result"]
    E1 --> Out["Both trees, the clause gap, a verdict"]
    E2 --> Out
    Out -. "--llm" .-> M(("Model"))
```

judy does not rebuild a query by hand. It takes the `query` of the request the [target](../reference/commands.md#judy-run-set) ran,
so the explanation matches what judy scored. A `dsl` target and a `builder` target work. An `esql` request has no Query DSL query,
an `http` target hides its index, and a `run` file holds recorded results, so those three exit with code 2 and say why.

## What it prints

```text
$ judy why shop.judgements.yaml --target lexical --query q1 --doc /shoes/red
query q1: red shoes (target lexical, lexical)

wanted:  /shoes/red: matches the query, ranked 2 of the top 10, score 9.0000
against: /shoes/blue: matches the query, ranked 1 of the top 10, score 10.0000

Explanation for /shoes/red:
  2.0000 - max of:
    2.0000 - sum of:
      2.0000 - weight(body:shoes in 3) [PerFieldSimilarity], result of:
        2.0000 - score(freq=1.0), computed as boost * idf * tf from:
          2.2000 - boost
          1.8000 - idf, computed as log(1 + (N - n + 0.5) / (n + 0.5)) from:
            3.0000 - n, number of documents containing term
            40.0000 - N, total number of documents with field
          0.5051 - tf, computed as freq / (freq + k1 * (1 - b + b * dl / avgdl)) from:
            1.0000 - freq, occurrences of term within document
            1.2000 - k1, term saturation parameter
            0.7500 - b, length normalization parameter
            12.0000 - dl, length of field
            30.0000 - avgdl, average length of field
Explanation for /shoes/blue:
  7.0000 - sum of:
    4.0000 - weight(title:shoes^2.0 in 3) [PerFieldSimilarity], result of:
    ...
Clauses that score the two differently (against minus doc):
  score: doc 2.0000, against 7.0000, gap +5.0000
  clause                  doc     against        gap
  title:shoes^2.0           -      4.0000    +4.0000
  body:shoes           2.0000      3.0000    +1.0000
```

The shape of this example comes from the command's tests. It is not the output of a live cluster.

The report has four parts:

- **The verdict.** It gives the rank and score of the wanted document, and of the one it is compared with.
- **The explanation of each document.** Each line reads `value - description`, indented by one level for each step down.
- **The clauses that differ.** judy adds up the term clauses in each tree and lists the largest gaps. In the example, the title clause gives the top result its lead.
- **The next step.** The last line says what to run.

By default judy prints every node of each tree, so no detail is hidden. Two options shorten a long tree:

- `--collapse` shows the boost, idf and tf of each BM25 term score on one `parts:` line.
- `--depth <n>` prints only the first `n` levels, with the root at level 0. It counts the nodes it hides.

## Which documents

| You pass | judy explains |
|---|---|
| nothing | the best-judged relevant document that is not the top result, against the top result |
| `--doc <id>` | that document, against the top result |
| `--doc <id> --against <id>` | the two documents you name |

When the wanted document is already the top result, judy says so and explains nothing more.

## A document that does not appear

If the wanted document is not in the top results, judy still calls `_explain` for it. It finds the document by the id field of the
target, `docs.id` in `judy.yaml`, and uses the Elasticsearch `_id` and concrete index it finds. The verdict then takes one of four forms:

| Verdict | Meaning |
|---|---|
| `matches the query, ranked N` | The document is in the top results. The gap is in the clauses. |
| `matches the query ... but is not in the top K` | The query matches the document, and others score higher. This is a ranking problem. |
| `does not match the query` | No clause matches. This is a matching problem: look at the field, the analyzer and the synonyms. |
| `not in the index` | No document has that id. The id in the set may be wrong, or the page may be missing. |

judy compares the id as the index holds it. When the set spells ids another way, for example without the trailing slash, the lookup
cannot find the document, and the verdict says the id may differ. The `docs.normalize` rules compare ids between the set and the
results, but judy does not undo them for the lookup.

## What the explanation cannot see

`_explain` explains the `query` of a request. It does not explain a `knn` search, a rescore, a post filter, rank fusion or a
vector score. judy prints a note for each of these that the request has, and a note when the request is hybrid or semantic. The
explanation of such a request is thin. A request with no `query` at all, such as a pure `knn` search, exits with code 2.

judy does not run `_analyze` on the query text. To see how an analyzer reads a query, call `_analyze` on the field yourself.

## With a model

```text
$ judy why shop.judgements.yaml --target lexical --query q1 --llm --dry-run
would send 6120 characters of prompt (the request, both explanations and the index summary) to the model. Nothing was sent.
```

With `--llm`, judy sends the model:

- the query and its intent;
- the request judy sent;
- the judged grade of both documents;
- both explanation trees, as printed, and the clause table;
- the notes about what the explanation leaves out;
- the index mapping and settings, unless you pass `--no-index-info`.

Like [diagnose](diagnose.md), and unlike the [judge](judging.md), this advisor sees the request. The prompt asks the model to name
the clause, field or analyzer that causes the gap, and to propose one small change. It also asks the model to say what it cannot
see. judy prints the answer and writes it to `{set}.{target}.why.md`.

The answer is a hypothesis. Check it against the clause it names. Then change the request, and run
[compare](../reference/commands.md#judy-compare-baseline-candidate) on every set, not only on this one.

judy sends nothing without `--llm`. It never sends the cluster address or a credential. See [providers](providers.md) for the model.

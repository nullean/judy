# Diagnose and suggest

When a query ranks its relevant documents badly, two commands ask an LLM why, and what to change. Both are built so the model's
answer is a hypothesis that judy then tests.

Unlike the [judge](judge.md), these advisors **see the request**: the question is about how the engine read the query. They also
see what came back, the judged documents that did not, and **the index mapping and settings**.

## What the advisor sees

For each of the worst queries:

- the query, its intent, and its score;
- the request judy sent, and the top results with their grades (`3`, `1`, `0`, or `?` for unjudged) and text;
- the judged-relevant documents that were **not** returned, best grades first: at most ten per query, with a count of the rest
  (a WANDS query can have hundreds). For a `dsl` target their text is fetched from the index, and ids that match nothing are flagged
  as possibly wrong;
- the request template, and the mean of the metric over the whole set.

And once, for the whole index, a condensed summary of the mapping and settings:

- one line per field with its type and analysis: `title: text analyzer=english`, multi-fields as `title.raw`, `copy_to`,
  `semantic_text` with its inference id and model settings;
- the settings that change scoring: `analysis`, `similarity`, `number_of_shards`, pipelines, sort.

Uuids, dates and versions are left out, at most three indices are described, and the summary is cut at 8,000 characters. It
works for `dsl` and `builder` targets (with an index) and for `esql` targets whose `FROM` names an index. When the cluster refuses
the read (an API key without `view_index_metadata`), judy warns and goes on without it. `--no-index-info` leaves it out.

## `judy diagnose`

```text
$ judy diagnose wands.judgements.yaml --target lexical --max-queries 2
ran 480 queries against lexical in 12.1s
including the index mapping and settings (556 characters); --no-index-info leaves them out
```

The answer is printed and written to `wands.lexical.diagnosis.md`. An excerpt:

```text
**Query 14: "beds that have leds"**

- **Stopwords and OR semantics:** "that" and "have" are not removed, unless the analyzer has a stopword filter (the mapping does not
  show one). Under OR matching, any document containing "that" or "have" qualifies. That explains the wall decals and mugs at ranks 1–7, …
- **Singular/plural mismatch:** … The relevant beds say "led" … Without stemming, "leds" does not match "led", and "beds" does not
  match "bed". …
- **Ignored field:** Again `product_semantic` is not queried. The embedding would relate "beds with LEDs" to LED-lit beds directly.
```

Because it was shown the mapping, the model noticed what nobody had told it: the index has a populated `semantic_text` field, and
the query never uses it. Without the mapping, the same model wrote "I can't see the index mapping, so the analyzers are
assumptions to verify".

| Option | Meaning |
|---|---|
| `--max-queries <n>` | how many of the worst queries to send (default 5) |
| `--query <id>` | diagnose these query ids instead (repeatable) |
| `--metric <kind@k>` | the metric that ranks "worst" (defaults to nDCG) |
| `--dry-run` | say how many queries and characters would be sent, and send nothing |
| `--no-index-info` | leave the mapping and settings out |
| `--provider`, `--model` | the LLM, overriding `judge:` in `judy.yaml` |

## `judy suggest`

`suggest` turns a diagnosis into an experiment. It asks the model for new request templates, **runs every one against the whole
set**, and compares each with the current template, on the queries the model saw and on queries it did not.

```text
$ judy suggest wands.judgements.yaml --target lexical --variants 3
ran 480 queries against lexical in 12.2s
including the index mapping and settings (556 characters); --no-index-info leaves them out
ran 480 queries against lexical+min-should-match-75 in 12.1s
ran 480 queries against lexical+phrase-boost-product-name in 12.0s
ran 480 queries against lexical+semantic-hybrid-product-semantic in 14.8s
ndcg@10 on lexical: 0.594; model claude-haiku-5-5 saw 8 of 336 training queries; holdout 144 queries

variant                      train                  holdout                verdict
min-should-match-75          -0.006 (93w 68l, p=0.60) -0.049 (35w 30l, p=0.03) no gain
phrase-boost-product-name    +0.003 (9w 7l, p=0.25) +0.004 (6w 1l, p=0.11) better on both
semantic-hybrid-product-semantic +0.033 (130w 35l, p=0.00) +0.037 (60w 16l, p=0.00) better on both

Nothing was changed in your configuration. To adopt a variant, copy its file over the target's template and confirm with: judy compare <results> <results>.
```

(The model's reason for each variant and the file it was written to are printed under its row.)

What makes this trustworthy:

- **A holdout.** judy splits the queries by a hash of their id: 30% (`--holdout`) are never shown to the model. With fewer than four
  queries there is no split, and judy warns. Every variant is measured on both halves. A gain on the seen queries that does not
  carry over is reported as *likely overfit*.
- **Bad ideas are caught.** `min-should-match-75` sounds sensible. It lost 0.049 nDCG on the held-out queries (35 better, 30 worse,
  p = 0.03), and judy says "no gain".
- **The good idea is measured.** Putting the `semantic_text` field into the query gained 0.033 on the queries the model saw and 0.037
  on the 144 it did not, better on 60 of them and worse on 16.
- **Validated before it runs.** A variant has to parse, use `{{query}}` (or `?query` for ES|QL), and differ from the current
  template. Variants that do not are dropped, with the reason on standard error.
- **Your configuration never changes.** Each variant is written next to the set, such as
  `wands.lexical.semantic-hybrid-product-semantic.json`. Adopt one by copying it over the template.

`suggest` works on `dsl` and `esql` targets.

| Option | Meaning |
|---|---|
| `--variants <n>` | how many variants to ask for (default 3) |
| `--max-queries <n>` | how many of the worst training queries the model sees (default 8) |
| `--holdout <fraction>` | the share of queries kept from the model (default 0.3) |
| `--metric <kind@k>` | the metric to improve (defaults to nDCG) |
| `--dry-run` | say what would be sent, and send nothing |
| `--no-index-info` | leave the mapping and settings out |
| `--provider`, `--model` | the LLM, overriding `judy.yaml` |

## Reading the results with care

A variant that scores better is a hypothesis. With a small set the p-values stay high, so check a promising variant on queries the
set does not hold. The advisors do not yet know which retrieval mode a query used, so a suggestion can ignore that a query was
answered semantically.

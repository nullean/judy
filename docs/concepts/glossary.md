# Glossary

Each term has one meaning in judy. Other pages link here the first time they use a term.

| Term | Meaning |
|---|---|
| **Query** | The text a searcher types. |
| **Result** | One document that a search returns for a query. |
| **Grade** | A number from 0 (not relevant) to 3 (perfect) that says how well a result answers a query. |
| **Judgement set** | A file of queries, and a grade for each result a person rated. See [judgement sets](judgements.md). |
| **Judgement** | One grade for one result of one query. |
| **Target** | Whatever answers the queries: a Query DSL template, an ES\|QL query, your own query builder, an HTTP API or a run file. See [targets](targets.md). |
| **Score** | A [metric](metrics.md) computed from a target's results and the grades. |
| **Baseline and candidate** | The two versions you compare. The baseline is what you run today. The candidate is the change. |
| **Paired comparison** | A comparison that scores each query on both versions, so a difference belongs to the change and not to the queries. |
| **p-value** | The chance of seeing a difference this large if the change did nothing. A value under 0.05 means the difference is probably real. judy computes it with a [permutation test](https://en.wikipedia.org/wiki/Permutation_test). |
| **LLM judge** | A language model that grades results nobody rated. It sees the query and the document, never the search request. See [the LLM judge](../llm/judging.md). |
| **LLM grader** | A language model that checks a recorded answer against one fact, one claim or one question, against its context, or one sentence against the passage it cites. It sees only the inputs of that check. See [the LLM grader](../workflow/answers.md#the-llm-grader). |
| **Issue** | Real misses that share a cause (not retrieved, ranked low) and a shape (names, questions, one word...), across every set and target. `judy issues` ranks them by impact. See [Issues](../workflow/issues.md). |
| **Knob** | A parameter a target lists under `knobs:` with the values worth trying, such as a boost. `judy tune` tries them. See [Tune](../workflow/tune.md). |
| **Experiment** | One change tried against every set and target: `judy experiment start`, change, `check`, then `adopt` or `reject`. The journal keeps why. See [Experiment](../workflow/experiment.md). |
| **Triage** | Sorting the queries that miss into causes: stale, pending review, unjudged above, not retrieved and ranked low. `judy triage` does it, with no model. See [Triage](../workflow/triage.md). |
| **Stale query** | A query whose relevant pages are all missing from the index. No search can find them. |
| **Unjudged result** | A returned page nobody has rated. Many of them make a miss suspect, because the page may be as good as the rated one. |
| **Pending grade** | A grade the model wrote that nobody has reviewed. It counts provisionally under the default `--labels all`, not at all under `--labels human`, and never over a person's rating. |
| **Baseline** | The results of today's search, kept as a file so a later change can be compared with it. `judy run` writes it. |
| **Matching problem** | A relevant page is not in the top results. It is about fields, analysis and synonyms. |
| **Ranking problem** | A relevant page is returned, but not first. It is about weights, boosts and fusion. |
| **Gate** | A minimum score in a set. A run that falls below it exits with code 1. |
| **Mode** | How a search matched: *lexical* (the words), *semantic* (the meaning) or *hybrid* (both). |
| **Router** | The logic that picks a mode for each query. See [modes](modes.md). |
| **Oracle** | The score you get if every query uses its best mode. No router can beat it. |
| **Holdout** | The queries that `judy suggest` never shows to the model. They test whether an idea works beyond the examples it saw. |
| **Answers file** | The file in which a chat or RAG system records its answers to the queries of a set. judy reads it and never calls the system. See [Grade recorded answers](../workflow/answers.md). |
| **Context** | The passages that a system sent to its model to write an answer, in the order it sent them. |
| **Citation** | The id of a document that an answer names as its source. A marker such as `[1]` in the answer ties a sentence to the n-th citation. See [Cite sentences with markers](../workflow/answers.md#cite-sentences-with-markers). |
| **Grounded** | An answer is grounded when the context supports every claim that it makes. |
| **Query log** | A file of the searches people made, one per line, with an optional count. `judy import queries` turns it into a set with no judgements. See [Start from your query log](../howto/query-log.md). |
| **Calibration** | Checking where the model's labels can be trusted: you review a sample, and judy reports how often you agreed per grade. A grade you agreed with 95% of the time, over at least 10 reviews, can be approved in bulk. See [Trust the model's labels in bulk](../howto/calibrate-labels.md). |
| **Pooling** | Rating the union of several targets' top results, so no target is scored only on pages it found itself. `judy judge --pool`. See [Pool several targets](../llm/judging.md#pool-several-targets). |

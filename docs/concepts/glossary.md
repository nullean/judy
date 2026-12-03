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
| **Gate** | A minimum score in a set. A run that falls below it exits with code 1. |
| **Mode** | How a search matched: *lexical* (the words), *semantic* (the meaning) or *hybrid* (both). |
| **Router** | The logic that picks a mode for each query. See [modes](modes.md). |
| **Oracle** | The score you get if every query uses its best mode. No router can beat it. |
| **Holdout** | The queries that `judy suggest` never shows to the model. They test whether an idea works beyond the examples it saw. |
| **Answers file** | The file in which a chat or RAG system records its answers to the queries of a set. judy reads it and never calls the system. See [Grade recorded answers](../workflow/answers.md). |
| **Context** | The passages that a system sent to its model to write an answer, in the order it sent them. |
| **Citation** | The id of a document that an answer names as its source. A marker such as `[1]` in the answer ties a sentence to the n-th citation. See [Cite sentences with markers](../workflow/answers.md#cite-sentences-with-markers). |
| **Grounded** | An answer is grounded when the context supports every claim that it makes. |

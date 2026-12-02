# LLM as a judge

A relevance set is only as good as its judgements, and nobody has time to judge everything. judy puts a language model to work on
that, and on two neighbouring problems, and keeps the jobs apart so you always know what a model did and did not touch.

The central one is the **judge**: `judy judge` has a model grade the documents your search returned that no human ever rated.
That turns a half-judged set into one you can trust for semantic and hybrid search, where unjudged documents are the norm. The
other commands use the same model to write a first set from your documents (`synthesize`), to explain why a query ranks badly
(`diagnose`), and to propose a fix that judy then measures (`suggest`).

Use the model you already have: [Anthropic, any OpenAI-compatible endpoint, or the Elastic Inference Service](providers.md) on the
cluster you search. EIS needs no key of its own.

## Judge, diagnose, suggest: what is the difference?

They answer different questions, and the model is shown different things, on purpose.

| Command | The question | What the model sees | What it produces | What it changes |
|---|---|---|---|---|
| [`judy judge`](judging.md) | Is this document relevant to this query? | the query, its `intent`, the document's title and text. **Never the request, the scores or the ranks** | a grade for each unjudged document | the scores, when LLM labels count; it never edits your set |
| [`judy synthesize`](synthesize.md) | What would someone type to find this document? | a document | queries, as a new judgement set | creates a new set |
| [`judy diagnose`](diagnose.md) | Why does this query rank its relevant documents badly? | the query, the request judy sent, the results with their grades, the relevant documents that were missing, **the index mapping and settings** | a written diagnosis | nothing |
| [`judy suggest`](suggest.md) | What request would do better? | the same as diagnose | variant request templates, each run against the whole set | nothing: variants are files next to the set |

The short version:

- **The judge works on the data.** It improves the *measurement*, so a score means something. It is blind to how the engine
  ranked a document, because the question is only "is this relevant", and an answer that knew the rank could be flattered by it.
- **The advisors work on the search.** They help you *improve* it, so they are shown the request and the mapping, because the
  question is how the engine read the query. Their answers are hypotheses, and `suggest` tests each one.

You can run any of them alone. The usual order is judge first, so the scores are fair, then diagnose the worst queries, then ask
for a fix.

## What stays under your control

- **Nothing is sent without you asking.** `--dry-run` on `judge`, `diagnose` and `suggest` says what would be sent and sends
  nothing. `--max-calls` and `--max-queries` cap spending.
- **LLM labels never overwrite human ones.** They live in `{set}.llm.yaml`, and `--labels human` ignores them. `judy review`
  turns the ones you agree with into human ratings.
- **Proposals are measured, not trusted.** `suggest` holds queries back from the model and reports whether a gain carries over.
- **Your configuration never changes.** Advice is text and files next to the set.

See [what the model sees, and what it costs](trust.md) for the details.

| Page | What is in it |
|---|---|
| [Providers](providers.md) | Anthropic, OpenAI-compatible endpoints and the Elastic Inference Service |
| [Judging unjudged results](judging.md) | `judy judge` and `judy review` |
| [Writing a first set](synthesize.md) | `judy synthesize` |
| [Diagnose](diagnose.md) | `judy diagnose` |
| [Suggest](suggest.md) | `judy suggest` |
| [What the model sees, and what it costs](trust.md) | privacy, caching and spending limits |

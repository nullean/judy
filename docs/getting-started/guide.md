# Your first search, with judy guide

`judy guide` takes you from an index to a search you can trust. It asks one question at a time, says what each answer buys you, and
asks before it spends a model call or sends anything outside your machine. You can run it again at any time. It reads your files to
see where you are.

Use it when you have an index and no queries, no `judy.yaml`, or a project you set up a while ago and want to improve.

```sh
judy guide
```

## The short version

1. `judy guide` connects to your index and asks for a few example searches: a letter, the start of a word, a real term and a description.
   For each one you say which document should come first and why.
2. It adds queries from a search log, a model or your own typing, so the set is more than your own examples.
3. A model grades the other pages. You approve a sample. Your own picks always count first.
4. `judy improve --run` says what to change next. `judy why` and `judy diagnose` explain a miss. `judy tune`, `judy suggest` and
   `judy experiment` try a change. `judy compare` shows whether it helped.

An agent with no person at the keyboard skips the guide: `judy init`, `judy import queries LOG`,
`judy add QUERY --set SET --match ID --why "..." --first`, then `judy improve --run`.

## What happens

```mermaid
flowchart LR
    A["Where you are<br/>(read from your files)"] --> B{"Which step?"}
    B -->|"no judy.yaml"| S1["1. Set up"]
    B -->|"no queries"| S2["2. Queries"]
    B -->|"pages without a grade"| S3["3. Judge and review"]
    B -->|"graded queries"| S4["4. Improve"]
    S1 --> A
    S2 --> A
    S3 --> A
    S4 --> A
```

Each step ends with "Go on to the next step?". Answer no to stop. Run `judy guide` again and it starts where you left off.

### 1. Set up

judy asks for five things:

| It asks | Why |
|---|---|
| the index, alias or data stream | the search to measure |
| the environment variables for the cluster URL and API key | judy stores the names, never the values |
| how your search builds its request: **static** or **builder** | static is a Query DSL file that judy sends. A builder is a command that prints the request your product sends, so judy measures the real thing |
| the judge: **EIS** or **Anthropic** | the model that rates pages. EIS uses a chat model on your own cluster and needs no extra key. Anthropic needs `ANTHROPIC_API_KEY` |
| who searches this index and what they look for | judy writes a short **brief** from your words. You edit it. It steers how queries are written and pages are judged. It never changes the search |

It writes `judy.yaml` and keeps your answers in `.judy/guide.yaml`.

judy first asks which search engine you use. For **Turbopuffer** it asks for the environment variables that hold the region and the API key, and for
the namespace. It then writes the same starter as `judy init --backend turbopuffer`. The judge is Anthropic, because EIS belongs to an
Elasticsearch cluster. The guide does not ask the Elastic docs about a Turbopuffer request. In the improve step it asks the judge model for up to three
alternative requests, measures each beside yours, and adopts one only when it is better on the held-out queries.

With a static request, judy drafts a better first request. It ships with a few proven recipes: a title boost, typo tolerance, a phrase
boost, a semantic search and a hybrid search. The judge model you chose writes a draft from the recipes and your brief. You see the
draft and accept or refuse it. The starter stays on disk as `queries/lexical.starter.json`. If the draft cannot run, judy keeps the starter.

Optionally, judy can add advice from the Elastic documentation. It shows you the one general question first and asks before it
sends it. The question names nothing of your project. If the docs are down, judy goes on with its own recipes.

### 2. Queries

A [query](../concepts/judgements.md) is what a person types. judy needs some, to tell whether a change helps.

**Your examples come first.** You usually know a few searches that should find a particular document. judy asks for four, and you can skip
any of them:

| It asks for | Example |
|---|---|
| a single letter | `b` |
| the start of a word | `bulk ind` |
| a word or name your documents contain | `elasticsearch` |
| a description in your own words | `how do I load many documents at once` |

**You do not need to know the best answer.** After each search you fill in one short form: is the page good or bad, why (tick as many reasons as apply, from a menu
such as "the right result is missing", "they match a word, not what I meant" or "too many near-duplicates"), your own words if you like, and, on a good page, the best result.
`↑` and `↓` (or `Tab` and `Shift+Tab`) move between the questions, so you can go back and change an answer, and `Enter` on Submit locks them in.
Each ticked reason becomes a rule for the LLM judge, written into the query's `intent`. The best result becomes a rating of 3 and, when your reasons say it must come first, a required rank of 1.

At a terminal, each example shows a heading and a table of the answers already locked in above it.

**At a terminal the search is live.** You type the query and the table follows it, a quarter of a second after your last key. `←` and `→` change the page and
`Enter` (green: judge these results) says you have seen enough. In a pipe, in CI, with `--plain` or in a test, the same questions are asked line by line, as below. When you pick the best result,
`↑` and `↓` move the highlight, `←` and `→` change the page, and `Enter` picks the row. `Esc` means none of these.

For each, judy runs the search and shows ten results at a time. You answer with a row number, `n` or `p` for another page, or
`id <value>` for a document that is not in the list. Past the first 30 results, `n` fetches more, up to 300. A document that the search
did not return at all is a useful answer: it records a miss. Then judy asks why that document is right, and whether it must be the
first result.

**Say it in words instead.** You do not have to name a document. Press Enter at the question and describe what the search should
return, such as "products whose name starts with b, the most installed one first". judy records the query with that sentence as its
intent and no rating. The judge model then grades the results against your sentence. A sentence is the way to state a rule that no
single document captures.

**Letters and word starts are searched by prefix.** For the first two examples, judy shows the documents whose words *start* with what you
typed, so `b` finds beds and bookcases and `bul` finds bulbs. It does this for the example only. Your configured request still matches whole
words, so the recorded query shows as a miss until you change the request. Turbopuffer gets `last_as_prefix` on its BM25 clauses.
Elasticsearch gets `bool_prefix`. A request with no such clause is searched as it is.

The table shows the columns that help tell documents apart. It always shows the id. It adds the score only when the scores differ, and
the text beside the title only when titles are short or repeat. A title that only repeats the id is replaced by the text.

judy writes each example into the set with the tag `bootstrap`:

- The document gets a rating of **3** that you made yourself. A person's rating always counts first, so the judge model is never asked
  about that document.
- Your reason becomes the query's **intent**. The judge model reads it for every other document it grades for this query.
- "Must be first" sets the query's **required rank** to 1, so the report says whether the first result is the one you named.

These queries are the searches you already had in mind, and the search is probably tuned to them. They anchor the scores, but
they do not make a test set. Add queries from a log or a model too, before you trust a number.

A single letter or the start of a word finds nothing in the starter request, because it matches whole words. judy says so, and you can
still name the document that should come back. The report then shows the miss. Prefix matching is a change to the request, which
`judy suggest` or a hand edit can make.

After your examples, judy offers three sources for more queries:

- **A model writes them** from a sample of your documents. Fast, a little artificial. judy shows the number of model calls first.
- **Your search log.** The best source. See [Start from your query log](../howto/query-log.md).
- **You type them.** Slow, and exactly what you care about.

### 3. Judge and review

The judge model rates each page your search returns for each query: 0 (not relevant) to 3 (a perfect answer). The grades belong to
the set, so every target shares them. judy shows the cost first, and you confirm.

Then you review. The model only proposes, and only approved grades count. When more than 30 grades wait, judy offers to check a
sample first. You press `a` to approve, `r` to reject, `s` to skip or `q` to stop. judy then shows how often you agreed with the
model for each grade. It offers to approve the rest of a grade at once only when you agreed at least 95% of the time. You read the
grades that are left. The steps are the ones in [Trust the model's labels in bulk](../howto/calibrate-labels.md).

### 4. Improve

judy scores your queries, and tells you what to try next. It runs the free steps for you. It stops before a step that spends model calls
or needs you.

judy can also try other ways to write the request. The judge model proposes alternatives from judy's recipes, judy runs each beside your
current request on your graded queries, and shows whether it is better on queries the model did not see. See
[Try request ideas](../howto/use-the-guide.md#try-alternatives).

## What it writes

| File | What it holds |
|---|---|
| `judy.yaml` | the cluster, the targets, the judge. Only `env:` references, no secrets |
| `queries/lexical.json` | your request template |
| `NAME.judgements.yaml` | the queries and their grades |
| `NAME.llm.yaml` | the model's grades and what you did with them |
| `.judy/guide.yaml` | your answers. Delete a line to be asked again |
| `queries/alternatives/` | request ideas from the Elastic docs, each measured before you adopt one |

## Next

- [Use the guide on a project you already have](../howto/use-the-guide.md)
- [`judy guide` reference](../reference/commands.md#judy-guide-directory)
- [Improving a search, start to finish](../workflow/improving-search.md), for what each step does by hand

# Commands

```text
judy <command> [options]
judy --help          list the commands
judy <command> --help
judy --version
```

Paths are relative to the current folder, and each command that reads a configuration takes `--config` (default `judy.yaml` in
the current folder). Exit codes: 0 ok, 1 a gate breached, a query missed its required rank or a comparison regressed, 2 usage or an invalid file, 3 an IO error,
failed searches, or an answer that is missing or failed.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | ok |
| 1 | a gate was breached, a query missed its required rank, a comparison regressed, or `experiment check` found a blocking change or a cell that could not run |
| 2 | usage error or an invalid file |
| 3 | an I/O error or failed searches; for `status`, a cell that could not run; for `grade`, a missing answer |

The per-command details are with each command, and [In CI](../workflow/ci.md#exit-codes) explains how to use them.

## `judy run <set>`

Runs a judgement set against a target and prints the scorecard. Writes `{set}.{target}.results.yaml` next to the set and, when
judy built the request, `{set}.{target}.requests.jsonl`. With a filter it writes `.partial` files instead. Appends markdown to `$GITHUB_STEP_SUMMARY` when it is set.

| Option | Meaning |
|---|---|
| `--target <name>` | **required.** A target from `judy.yaml`, optionally `name:key=value,key=value` to override parameters |
| `--config <file>` | the configuration file |
| `--output <folder>` | where to write the results file (default: the set's folder) |
| `--format text\|md\|json` | the output (default `text`) |
| `--labels all\|human` | `all` counts cached LLM labels where no human rating exists; `human` ignores them |
| `--k <n>` | the depth, overriding the set's. It must be at least the largest `required_rank`, or `judy run` exits 2 before it searches |
| `--concurrency <n>` | how many queries run at once (default 4) |
| `--no-explain` | leave out the [plain-words reading](../concepts/reading-output.md) that follows the numbers |
| `--tag <tag>` | **repeatable.** Run only queries that have the tag. `!tag` leaves the queries with that tag out. Every positive tag must be present |
| `--query <id>` | **repeatable.** Run only these query ids |
| `--failed <results.yaml>` | run only the queries that failed in that results file: an error, a missed required rank, or no relevant result. A query with nothing judged relevant did not fail |

The three filters combine: a query must pass all of them. A filtered run writes `{set}.{target}.partial.results.yaml` and leaves the full results file as it was. It checks no gates, because a gate holds for the whole set. It still checks required ranks. See [Run part of a set](../workflow/compare.md#run-part-of-a-set).

The output lists each query that missed its [required rank](../workflow/ci.md#required-ranks), with a summary line such as `required ranks: 3 of 227 queries missed`. The `json` format adds a `required_ranks` object. `judy run` exits 1 when a gate fails or a query misses its required rank. It exits 3 when a search failed.

## `judy grade <set>`

Checks the answers that a chat or RAG system recorded. It reads a `{set}.{target}.answers.yaml` file. It computes `recall` and `citations` with no model. An LLM grader computes `facts`, `clean`, `abstain`, `grounded` and `cited`, and caches its grades in `{set}.grades.yaml`. It writes `{set}.{target}.grade.results.yaml` next to the set. Appends markdown to `$GITHUB_STEP_SUMMARY` when it is set. See [Grade recorded answers](../workflow/answers.md).

| Option | Meaning |
|---|---|
| `--answers <file>` | the answers file. judy finds it when exactly one `{set}.*.answers.yaml` file sits beside the set, and says which. Otherwise the option is required, and the usage error names the candidates |
| `--config <file>` | the configuration file, for `docs.normalize` and the grader. It is optional. The default is `judy.yaml` in the current folder, when it exists |
| `--output <folder>` | where to write the results file (default: the set's folder) |
| `--format text\|md\|json` | the output (default `text`) |
| `--tag <tag>` | **repeatable.** Grade only queries that have the tag. `!tag` leaves the queries with that tag out |
| `--query <id>` | **repeatable.** Grade only these query ids |
| `--no-llm` | compute only `recall` and `citations`. It makes no model call and leaves out the gates on `facts`, `clean`, `abstain`, `grounded` and `cited` |
| `--dry-run` | say how many facts, claims, questions, answers and citations need a grade, and how many calls that takes. It sends nothing and writes no file |
| `--max-calls <n>` | the most model calls to make (default 200). Judy grades the checks in set order and leaves the rest for the next run |
| `--provider <name>` | `anthropic`, `openai` or `eis`, overriding the [`grade:`](configuration.md#grade) section, or the `judge:` section when there is no `grade:` section |
| `--model <name>` | the grader model, overriding the configuration |
| `--concurrency <n>` | how many queries are graded at once, at most 4 (default 4) |

A filtered run writes `{set}.{target}.partial.grade.results.yaml`, leaves the full file as it was and checks no gates.

`judy grade` checks only the gates on answer metrics (`recall`, `citations`, `facts`, `clean`, `abstain`, `grounded` and `cited`) for the target that wrote the answers. It ignores the gates on ranking metrics, and `judy run` ignores the gates on answer metrics. It exits 1 when a checked gate fails. It exits 3 when an answer is missing, generation failed, or a grading call failed, and that code wins over code 1. It exits 2 for a usage error or an invalid file.

The grader sees only the inputs of its check. It reads the context only for `grounded` and `cited`, and never the ranks or the scores. It warns when the grader model is the model that wrote the answers. See [The LLM grader](../workflow/answers.md#the-llm-grader).

`judy compare` reads two `grade.results.yaml` files and pairs their queries on a metric such as `facts`.

## `judy compare <baseline> <candidate>`

Each side is a results file, or a target name (`name:key=value` runs it with a parameter changed). Per-query deltas, wins and
losses, the most improved and regressed queries and a paired randomization test. See [Comparing changes](../workflow/compare.md).

| Option | Meaning |
|---|---|
| `--set <file>` | the judgement set; needed when a side is a target |
| `--config <file>` | the configuration file |
| `--metric <kind@k>` | the metric to compare (default: the baseline's nDCG) |
| `--labels all\|human` | for sides run now |
| `--max-regression <n>` | exit 1 when the candidate's mean is lower by more than `n` |
| `--format text\|md\|json` | the output |
| `--concurrency <n>` | how many queries run at once |
| `--no-explain` | leave out the [plain-words reading](../concepts/reading-output.md) |
| `--tag <tag>`, `--query <id>`, `--failed <results.yaml>` | as for `run`. They choose the queries of each side that runs now |

A results file is not filtered. With `--tag`, `--query` or `--failed`, at least one side must be a target. A comparison with a partial side pairs the queries both sides have, and says that a side is partial.

## `judy modes <set>`

Compares retrieval modes query by query. See [Modes](../concepts/modes.md).

| Option | Meaning |
|---|---|
| `--target <name>` | **repeatable.** A target that retrieves one way |
| `--router <name>` | a target that chooses its mode per query, usually a builder |
| `--config`, `--metric`, `--labels`, `--concurrency` | as for `compare` |
| `--format text\|json` | the output |
| `--no-explain` | leave out the [plain-words reading](../concepts/reading-output.md) |

## `judy judge <set>`

Has the LLM label the unjudged documents a target returns, into `{set}.llm.yaml`. The model sees the query, the intent and the
document text, never the request, scores or ranks. See [the judge](../llm/judging.md).

| Option | Meaning |
|---|---|
| `--target <name>` | **required** (or `--pool`). The target to search with. Repeat it to [pool](../llm/judging.md#pool-several-targets) several targets |
| `--pool` | pool every named target in `judy.yaml` |
| `--max-calls <n>` | the most model calls to make (default 200) |
| `--dry-run` | say how many documents and calls it would take, and send nothing |
| `--provider`, `--model` | the LLM, overriding `judy.yaml` |
| `--tag <tag>`, `--query <id>`, `--failed <results.yaml>` | as for `run`. judy searches and judges only the selected queries, and `--dry-run` counts only those |
| `--config`, `--concurrency` | as above |

## `judy review <set>`

Reviews LLM labels and LLM grades one by one.

- A label: approve it (it then counts as a human rating), reject it (it is ignored and not asked again) or skip it.
- A grade from `{set}.grades.yaml`: approve it, override it with the other verdict, or skip it. An approved or overridden grade counts as human and is never graded again for the same answer.

| Option | Meaning |
|---|---|
| `--calibrate` | review a stratified sample of the labels nobody has looked at (taking turns between grades), then report how often you agreed with the model per grade |
| `--sample <n>` | with `--calibrate`: how many labels to review (default 30) |
| `--approve-grade <g>` | approve every unreviewed label of grade `g`. Refused unless at least 10 labels of that grade are reviewed with 95% agreement |
| `--force` | with `--approve-grade`: approve without that agreement |

See [Trust the model's labels in bulk](../howto/calibrate-labels.md).

## `judy add <query>`

Adds one query to a [judgement set](../concepts/judgements.md). It extends the file as text, so the comments and the layout of
the rest of the file stay as they are, and it parses the result before it writes. It sends no model call.

```sh
judy add "how do I rotate an api key" --set contributed-queries                  # you do not know the page
judy add "bulk api" --set contributed-queries --match /docs/api/bulk             # you know the page
```

| Option | Meaning |
|---|---|
| `--set <file\|name>` | the set: a file, or its name without `.judgements.yaml` |
| `--match <id>` | **repeatable.** The id of a page that answers the query. judy looks each id up in the index first and refuses a missing one, so a typo never shows up later as a stale query. The page is rated 3 |
| `--id <id>` | the query's id (default the query text) |
| `--target <name>` | **repeatable.** With no `--match`: the targets to search (default the ones the set's gates name, else all) |
| `--pool <n>` | with no `--match`: how many results of each target to list (default 5) |
| `--no-check` | add the ids without looking them up |
| `--why <text>` | why the page is right, or, with no `--match`, what the search should return. It becomes the query's `intent`, which the LLM judge reads. An existing intent keeps its text and gains the reason as a new sentence |
| `--first` | with `--match`: the page must be the first result. Sets `required_rank: 1` |
| `--create` | start the set when its file does not exist, named after the file |
| `--config <file>` | the configuration file |

**The page is known.** `--match` writes the query with its page rated 3. The check needs a target that can look a page up by id
(a `dsl` target, or a `builder` target whose builder names an index); `--no-check` skips it.

**The page is unknown.** Without `--match`, judy writes the query with no rated page, searches every target for it and lists the
pooled results with each target's rank, such as `[lexical:#2 semantic:#1]`. Pick the right page and run `judy add` again with
`--match`: that rates the query judy already wrote. Or run `judy judge <set> --pool --query <id>` to have a model grade the pool,
then `judy review`. The list holds only what the targets return, so a right page that none of them retrieves is not in it. A
semantic target or a larger `--pool` can find it.

judy refuses a query the set already has (the same id, or the same text in any case). It refuses to rewrite lines that are not
laid out as judy writes them, and tells you to edit by hand.

## `judy guide [directory]`

Walks a person from an index to a search that is measured good, one step at a time, and can be run again at any time. It reads the
files in the folder to find the step: set up, queries, judge and review, or improve. It asks one question at a time and asks before
every model call. It needs a person at the keyboard: scripts and agents use [`judy improve --format json`](#judy-improve-directory).
See [Your first search, with judy guide](../getting-started/guide.md).

| Option | Meaning |
|---|---|
| `[directory]` | the project folder. Defaults to the current folder |
| `--plain` | plain text, one question per line, even at a terminal |
| `--no-input` | never read standard input, for agents and scripts. Every question takes its default, and a step that needs a person stops with what to run |

The rich form (colour, selection lists, a spinner) runs only at a terminal, with no `--plain`, no `NO_COLOR`, no `CI` and `TERM` not `dumb`.

It writes `judy.yaml`, `queries/lexical.json`, a judgement set, and `.judy/guide.yaml` with your answers. With a static request and
your consent, it asks the Elastic docs one general question, and the same for alternatives on a graded project. It sends nothing of your project. It writes
alternatives to `queries/alternatives/`, and adopts one only after you say yes and only when it is better on queries the model did
not see.

## `judy init <index>`

Reads an index's mapping and writes a starter `judy.yaml`, the query templates under `queries/`, and notes on what it assumed.
It sends no model call and writes no secrets. It writes queries only when you pass `--queries`. See [Get a first score from nothing](../howto/first-score.md).

| Option | Meaning |
|---|---|
| `--url <value>` | the cluster URL, as `env:NAME` or a literal. Defaults to `env:ES_URL` |
| `--api-key <value>` | the API key, as `env:NAME`. Defaults to `env:ES_API_KEY` |
| `--cluster-name <name>` | the cluster's name in the configuration (default `live`) |
| `--mapping-file <path>` | a saved response of `GET {index}/_mapping`, instead of asking the cluster |
| `--directory <folder>` | where to write (default the current folder) |
| `--force` | replace an existing `judy.yaml` |
| `--queries <log>` | turn a search log into the first judgement set, named after the index (as [`judy import queries`](#judy-import-queries) does, up to 200 queries). The log must exist before `init` writes anything |
| `--backend elasticsearch\|turbopuffer` | the search engine (default `elasticsearch`). For `turbopuffer` the index is the namespace and `--mapping-file` is a saved `GET /v1/namespaces/NAME/metadata` response |
| `--region <value>` | for `turbopuffer`, the region, as `env:NAME` or a literal. Defaults to `env:TURBOPUFFER_REGION` |

`judy guide` asks the same questions and also picks the judge for you. Without `--queries`, `init` ends by pointing at `judy guide` and `judy synthesize --index`. With it, `init` ends by pointing at `judy improve --run`.

It picks the title from a text field named `title`, `name`, `headline`, `subject` or `product_name`, the id from a keyword field
named like an id (else `_id`), and searches the title and up to three other text fields. A `semantic_text` field adds a
`semantic` target. With a title field the lexical target has a `title_boost` parameter and `knobs:` for [tune](../workflow/tune.md).
A mapping with no text field is refused with the fields it found.

For Turbopuffer it searches the attributes that have `full_text_search`, and weights a title attribute with `title_boost`. A string
attribute that Turbopuffer embeds adds a `semantic` target (ANN over `Embed`) and a `hybrid` target (BM25 and ANN fused with RRF).
A vector attribute that Turbopuffer does not embed adds a note, because judy cannot make a query vector for it.

## `judy improve [directory]`

Reads the state of every set and target and prints the plan an expert would follow, in order, with what each step costs. It runs
the sets to know the state. It runs none of the steps and calls no model. With `--run` it prints a `score:` line (success@1 and ndcg@10) for each set and target first. A set with no queries, or none with a rated page, gets its own first step: import queries, or `judy judge --dry-run`. See [Improve: the plan](../workflow/improve.md).

| Option | Meaning |
|---|---|
| `directory`, `--target`, `--config`, `--concurrency` | as for `judy status` |
| `--format <text\|json>` | text for a person (default), json for a program: each step with its `command`, `why` and `cost` (`free`, `model` or `person`) |
| `--run` | after the plan, run the free steps at its start (searches only) and stop at the first step that spends model calls, needs a person or has a placeholder. See [Run the free steps](../workflow/improve.md#run-the-free-steps) |

Exit codes: 0 ok, 3 when a cell did not run; with `--run`, the exit code (2 or 3) of a step that could not run. A step that exits 1 (a failed gate) does not stop it.

## `judy status [directory]`

Runs every `*.judgements.yaml` in a folder against the targets that apply to each set and prints one matrix, then **health
lines**: what makes a number untrustworthy, each with the command that fixes it. It sends no model call and writes no file. See
[Status: the whole project at a glance](../workflow/status.md).

| Option | Meaning |
|---|---|
| `directory` | the folder with the sets. Defaults to the folder of the configuration file |
| `--target <spec>` | run these targets instead of the ones each set's gates name. Repeatable, and takes `name:param=value` |
| `--metric <name>` | the metric shown beside success@1 (default `ndcg@10`) |
| `--format <text\|json>` | text for a person (default), json for a program: one cell per set and target, and the health lines |
| `--config`, `--concurrency` | as above |

A set runs against the non-`*` targets its gates name, when the configuration has them. Otherwise it runs against every target.
A set or a target that fails shows as an `error` row and does not stop the others.

Exit codes: 0 ok, 3 when any cell failed.

## `judy issues [directory]`

Runs every set on every target, keeps the **real** misses (not retrieved or ranked low, see [triage](../workflow/triage.md)),
groups them by cause and by how the query is written, and ranks the groups by impact. It sends no model call. See
[Issues: patterns across queries](../workflow/issues.md).

| Option | Meaning |
|---|---|
| `directory`, `--target`, `--config`, `--concurrency` | as for `judy status` |
| `--format <text\|json>` | text for a person (default), json for a program: each issue with its queries and its diagnose command |
| `--max-issues <n>` | how many issues to list in the text (default 8) |

Exit codes: 0 ok, 3 when a cell did not run.

## `judy tune <set>`

Tries the values a target lists under `knobs:` for each parameter, one knob at a time, on the training queries, and reports which
value is also better on held-out queries. It sends no model call and changes nothing. See [Tune](../workflow/tune.md).

| Option | Meaning |
|---|---|
| `--target <name>` | **required.** The target to tune. It must declare `knobs:` |
| `--knob <name>` | tune only this knob (repeatable). Defaults to every declared knob |
| `--holdout <share>` | the share of queries held out (default 0.3). A set under four queries has no holdout, and then no value can be taken |
| `--metric <name>` | the metric to improve. Defaults to the first ndcg |
| `--config`, `--concurrency` | as above |

## `judy experiment <start|check|adopt|reject>`

The one way to try a change. It sends no model call. See [Experiment: try a change and keep the evidence](../workflow/experiment.md).

| Action | What it does |
|---|---|
| `start "<title>"` | runs every set on every target and records the results as the baseline in `.judy/experiment/`. Refuses when one is already running or a cell fails |
| `check` | runs everything again and pairs each query with itself. Prints one row per cell and a verdict. Exit 1 when something got significantly worse, a gate that held now fails, or a cell could not be compared |
| `adopt --note "<why>"` | the candidate results become the baselines (`{set}.{target}.results.yaml`), the entry goes into `.judy/journal.md` and the experiment ends. Needs a `check` first |
| `reject --note "<why>"` | writes the entry and ends the experiment. The baselines stay as they were |

| Option | Meaning |
|---|---|
| `--directory <folder>` | the sets. Defaults to the folder of the configuration file |
| `--target <spec>` | run these targets instead of the ones each set's gates name (repeatable) |
| `--metric <name>` | with `start`: the metric to compare (default `ndcg@10`) |
| `--note <text>` | with `adopt` or `reject`: why, for the journal |
| `--config`, `--concurrency` | as above |

A drop is *significant* when the mean is lower and the paired randomization test gives p below 0.05.

## `judy triage <set>`

Runs the set against a target, sorts every query that does not have a relevant document first into one bucket, and prints the
commands to run next. It sends no model call and writes no file, so run it before `judge` or `diagnose`. See
[Triage: what to fix first](../workflow/triage.md).

| Option | Meaning |
|---|---|
| `--target <name>` | **required.** The target to run |
| `--format <text\|json>` | text for a person (default), json for a program: counts, every miss with its bucket, and the next commands |
| `--max-listed <n>` | how many queries to list per bucket in the text (default 5) |
| `--config`, `--concurrency` | as above |

Exit codes: 0 ok, 3 when searches failed.

## `judy diagnose <set>`

Has an LLM say why the worst queries rank their relevant documents badly. It sees the request, what came back, the judged documents
that did not and the index mapping and settings. Writes `{set}.{target}.diagnosis.md`. See
[Diagnose](../llm/diagnose.md) and [suggest](../llm/suggest.md).

| Option | Meaning |
|---|---|
| `--target <name>` | **required.** The target to run |
| `--query <id>` | **repeatable.** Only diagnose these query ids. `judy run`, `compare` and `judge` take the same option |
| `--max-queries <n>` | how many of the worst queries to send (default 5) |
| `--metric <kind@k>` | the metric that ranks the queries (default nDCG) |
| `--dry-run` | say what would be sent, and send nothing |
| `--no-index-info` | do not send the index mapping and settings |
| `--provider`, `--model`, `--output`, `--config`, `--concurrency` | as above |

## `judy why <set>`

Says why a document is not the top result for a query, or why it does not appear at all. It runs the one query. It takes the `query`
of the request the target sent and calls Elasticsearch `_explain` for the document and for the result above it. It prints both
explanations and the clauses that score the two differently. It also gathers evidence for a document that does not match: the query
tokens, the terms the document has, the Lucene rewrite, query rules and synonyms. It needs no model. See [Why is a document not the top result](../llm/why.md).

| Option | Meaning |
|---|---|
| `--target <name>` | **required.** A `dsl`, `builder` or `tpuf` target. An `esql`, `http` or `run` target exits 2. A `tpuf` target prints per-clause BM25 scores and the `explain_query` plan instead of `_explain` |
| `--query <id>` | **required.** The judged query to look at |
| `--doc <id>` | the document that ranks too low or is missing. It defaults to the best-judged relevant document that is not the top result |
| `--against <id>` | the document to compare it with. It defaults to the top result |
| `--depth <n>` | print each explanation only down to level `n`. The root is level 0. Without it, every level prints |
| `--collapse` | show the boost, idf and tf of each BM25 term score on one line. Without it, every node prints |
| `--no-analyze` | skip the evidence calls `_analyze`, `_termvectors` and `_validate/query`. Query rules and synonym sets are still checked when the request or index names them |
| `--max-fields <n>` | the most field and text pairs to analyze (default 4) |
| `--llm` | have a model read the explanations and propose a change. It writes `{set}.{target}.why.md` |
| `--dry-run` | with `--llm`, say how many characters would be sent, and send nothing |
| `--no-index-info` | with `--llm`, do not send the index mapping and settings |
| `--provider`, `--model`, `--output`, `--config` | as above |

Exit codes: 0 ok, 2 for a target that has no index to ask, an unknown query, or a request with no query to explain, 3 when the
search or a cluster call failed. A document that is not in the index, or that the query does not match, is a result and exits 0.

## `judy recall <target>`

Measures how closely a target's approximate vector search matches exact search. It asks Turbopuffer to search with stored vectors both
ways, and prints the recall: the share of the exact results that the approximate search also returned. It describes the index, not the
queries of a judgement set, and it sends no model call. Turbopuffer bills a call as a few queries. See
[Turbopuffer](../getting-started/turbopuffer.md#measure-ann-recall).

| Option | Meaning |
|---|---|
| `--searches <n>` | how many stored vectors to search with (default 25) |
| `--top-k <n>` | how many neighbours each search asks for (default 10) |
| `--config` | as above |

Only `tpuf` targets whose namespace has a vector attribute can be measured. Any other target exits 2.

## `judy suggest <set>`

An LLM proposes variants of a `dsl`, `esql` or `tpuf` target's template. judy runs each against the set and compares it with the
current one. It tests on the queries the model saw and on a held-out share.

| Option | Meaning |
|---|---|
| `--target <name>` | **required.** A `dsl`, `esql`, `tpuf` or `builder` target |
| `--variants <n>` | how many variants to ask for (default 3) |
| `--max-queries <n>` | how many of the worst training queries the model sees (default 8) |
| `--holdout <fraction>` | the share kept from the model, chosen by a hash of the id (default 0.3) |
| `--metric <kind@k>` | the metric to improve (default nDCG) |
| `--dry-run`, `--no-index-info` | as for `diagnose` |
| `--provider`, `--model`, `--output`, `--config`, `--concurrency` | as above |

## `judy synthesize <corpus>`

An LLM writes search queries for the documents of a corpus file (JSON lines, or an Elasticsearch bulk file), or, with `--index`,
for a sample of the documents in your index. judy builds a
set in which each document is the perfect answer to its own queries. Each query is tagged `style:keyword` or
`style:question`.

| Option | Meaning |
|---|---|
| `--index <name>` | read a random sample of documents from this index instead of a file, through the `docs:` mapping of `judy.yaml`. Give a corpus file or `--index`, not both. The sample uses a fixed seed, so the same index gives the same documents. A document with no title and no text is left out |
| `--cluster <name>` | with `--index`: the cluster of `judy.yaml` to read from. Defaults to the only one |
| `--id <field>` | the field holding the document id (default `id`). With `--index` the `docs:` mapping decides |
| `--title <field>` | the field holding the title |
| `--text <field>` | **repeatable.** The fields holding the text |
| `--per-doc <n>` | how many queries per document (default 2) |
| `--max-docs <n>` | how many documents to use, sampled by a hash of the id (default 50) |
| `--name <name>` | the set's name (default: the corpus file's name) |
| `--output <file>` | the file to write (default `{name}.judgements.yaml`) |
| `--k <n>` | the depth the set measures at (default 10) |
| `--dry-run` | say how many calls it would make |
| `--provider`, `--model`, `--config`, `--concurrency` | as above |

## `judy import`

| Command | Converts |
|---|---|
| `judy import wands` | the WANDS example dataset: downloads it, writes `wands.judgements.yaml` and a `judy.yaml` with its targets, and with `--cluster` or `--url` creates an index and loads the products. See [below](#judy-import-wands) |
| `judy import queries` | a query log into a set of queries with no judgements yet. See [below](#judy-import-queries) |
| `judy import trec` | TREC topics and qrels into a judgement set |
| `judy import docs-builder` | a folder of docs-builder relevance sets (`*.json`) into judgement sets; a floor becomes gates |
| `judy import website-search` | website-search's `judgements.csv` into a judgement set. The `source` and `mode` columns become tags. The `required_rank` column becomes each query's [`required_rank`](../concepts/judgements.md#required-ranks). The set's `k` is 10, or the largest required rank when that is higher |

## `judy export`

| Command | Writes |
|---|---|
| `judy export trec` | a judgement set's topics and qrels in TREC format |
| `judy export run` | the run behind a results file, in `trec_eval`'s format, to check judy's numbers with `trec_eval` or `ranx` |

### `judy import queries`

```sh
judy import queries search-log.txt --name shop --max 200 --min-count 2
```

Reads a query log and writes a judgement set that holds the queries and no judgements. It sends no model call. A line is a
query, `query<TAB>count` or `query,count`; a line with no count counts once. Queries that differ only in case or spacing are
merged and their counts added. Queries over 200 characters (pasted text, not searches) are dropped.

| Option | Meaning |
|---|---|
| `LOG` | the query log |
| `--name <name>` | the set's name (required) |
| `--output <file>` | where to write. Defaults to `NAME.judgements.yaml` |
| `--max <n>` | keep the n most searched queries (default 200, 0 for all) |
| `--min-count <n>` | drop queries searched fewer times (default 1) |
| `--k <n>` | the depth of the set (default 10) |
| `--force` | replace an existing file |

The queries are tagged `from:log` and numbered `l1`, `l2`… from the most searched. The set scores nothing until pages are
rated: run `judy judge` against every target, then `judy review`. See [Start from your query log](../howto/query-log.md).

### `judy import wands`

[WANDS](https://github.com/wayfair/WANDS) is Wayfair's product search dataset (MIT licence): 480 judged queries and 42,994 products.
judy uses it as an example; everything else works against your own index, alias or data stream.

```sh
judy import wands --cluster live --index wands
```

With no folder judy downloads the three files at the commit it was built against. It converts the judgements (Exact is grade 3,
Partial 1, Irrelevant 0). When you name a cluster, judy creates the index and bulk loads the products. The index has a `semantic_text` field
`product_semantic`, fed from the name, class and description.

| Option | Meaning |
|---|---|
| `<directory>` | a folder that already holds `query.csv`, `label.csv` and `product.csv`, instead of downloading |
| `--commit <ref>` | a commit, tag or branch of `wayfair/WANDS` to download (default: the one judy was built against) |
| `--output <folder>` | where to write `wands.judgements.yaml`, `judy.yaml` and `queries/` (default: the current folder). A `judy.yaml` that is already there is left as it is |
| `--cluster <name>` | a cluster from `judy.yaml` to load the products into |
| `--url <url>`, `--api-key <key>` | a cluster without a configuration file. Both accept `env:NAME` |
| `--config <file>` | the configuration file for `--cluster` |
| `--index <name>` | the index to create (default `judy-wands`) |
| `--no-semantic` | leave out the `semantic_text` field, so loading runs no inference and is much faster |
| `--inference-id <id>` | the inference endpoint for the `semantic_text` field (default: the cluster's default) |
| `--recreate` | delete the index first when it exists. Without it an existing index is an error and nothing is changed |
| `--backend elasticsearch\|turbopuffer` | where to load the products (default `elasticsearch`). For `turbopuffer`, `--index` is the namespace and `--api-key` defaults to `env:TURBOPUFFER_API_KEY` |
| `--region <value>` | for `turbopuffer`, the region to load into, as `env:NAME` or a literal such as `gcp-us-central1`. `--url` replaces the host |
| `--embed-model <model>` | for `turbopuffer`, an embedding model such as `nvidia/nemotron-3-embed-8b`. Turbopuffer embeds every product at write time and bills it per token, and judy adds a semantic and a hybrid target. Without it only the lexical target is written |

Without `--cluster` or `--url` judy writes the products to `wands.products.ndjson` instead, for you to load yourself. The `judy.yaml` it writes has a lexical target, and a semantic and a hybrid target unless you pass `--no-semantic`; it reads `ES_URL` and `ES_API_KEY` from the environment.

Your numbers will differ a little from the ones on the getting-started page: the number of shards changes the term statistics BM25 scores with. On a single node the lexical target scored success@1 0.806 and ndcg@10 0.592.

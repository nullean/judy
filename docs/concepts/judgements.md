# Judgement sets

A judgement set is a YAML file, conventionally named `*.judgements.yaml`. It holds queries and, for each, the documents a
person (or a reviewed LLM) judged, with a grade.

```yaml
name: fruit
description: A tiny example set.
k: 5                         # depth the metrics are measured at
threshold: 1                 # the lowest grade that counts as relevant (default 1)
required_rank: 5             # optional; every query's first relevant result must rank 5 or better
gates:                       # per target; a breach exits 1
  candidate: {ndcg@5: 0.7, success@1: 0.5}   # recall and citations gate recorded answers, see below
queries:
  - q: yellow fruit
    id: q1                   # optional stable key; defaults to the query text
    intent: wants fruits that are yellow   # optional; the LLM judge reads it
    tags: [colour]           # metrics are also reported per tag
    required_rank: 3         # optional; overrides the set's value for this query
    ratings: {/banana: 3, /lemon: 2, /apple: 0}   # grades 0 and up
  - q: citrus
    relevant: [/lemon, /orange]               # shorthand: grade 1 each
  - q: which fruit is blue
    answerable: false        # optional; false when the documents hold no answer (default true)
    must_include: [no such fruit is stocked]   # optional; facts a good answer states
    must_not: [that blueberries are blue fruit]  # optional; claims a good answer never makes
```

## Grades

Grades are integers from 0 up; 0 is irrelevant and 3 is a perfect answer in the examples on these pages. A document counts as
relevant when its grade is at least `threshold`. [nDCG](metrics.md) uses the grades themselves, so a grade-3 document is worth much more than a grade-1 one. The other metrics
only need relevant or not.

`relevant: [...]` is shorthand for a list of documents at the threshold grade, for when you only know which documents are right.

## Query ids

`id` is optional and defaults to the query text. Give a query an id when:

- the query text changes but it is the same query (so comparisons stay paired across runs);
- a [TREC run file](../reference/formats.md) keys its rows by topic id: the run's `q1` is matched to the set's `id: q1`;
- two queries have the same text but different intents (ids must be unique, and judy rejects a duplicate).

## Intent

`intent` says in a sentence what the searcher wants. The [LLM judge](../llm/judging.md) reads it next to the query. It helps
with ambiguous queries ("jaguar").

## Tags

Every query can carry `tags`. Scorecards and results files report each metric per tag, next to the overall number. judy adds two groups itself. One is
`words:1`, `words:2` and `words:3+`, by query length. The other is `mode:lexical`, `mode:semantic` or `mode:hybrid`, by how
the query was answered (see [modes](modes.md)).

`--tag` on `judy run`, `judy compare` and `judy judge` selects queries by tag. See [Run part of a set](../workflow/compare.md#run-part-of-a-set). A filter sees the tags you wrote and the `words` group. It does not see the `mode` group, because the mode depends on the run and not on the set.

## Gates

`gates` maps a target name to minimum metric values. `judy run` prints each gate as `ok` or `FAIL`. It exits with code 1 when
a gate fails:

```text
gates
  FAIL ndcg@5 0.638 < 0.800
  FAIL success@1 0.333 < 0.500
```

A gate may also name an answer metric, such as `recall`, `citations` or `grounded`, with no cut-off. `judy run` ignores those gates, and `judy grade` checks only those. See [In CI](../workflow/ci.md) and [Grade recorded answers](../workflow/answers.md#gates).

## Answer expectations

A query can say what a good answer looks like, for a system that writes answers from retrieved passages. The same set then serves `judy run` and `judy grade`. Three optional keys hold the expectations.

| Key | Meaning |
|---|---|
| `must_include` | A list of facts that a good answer states |
| `must_not` | A list of claims that a good answer never makes |
| `answerable` | `false` when the documents hold no answer, so a good system declines. The default is `true` |

Every entry in `must_include` and `must_not` is a non-empty string. judy rejects an empty entry and names the query and line.

A query with `answerable: false` has no relevant document. judy rejects a set that gives such a query a rating at or above the `threshold`. The message names the query and the line. Remove the rating or the key to fix it.

The LLM grader checks each `must_include` fact and each `must_not` claim against the answer. It checks `answerable: false` as the declining of the question. See [Grade recorded answers](../workflow/answers.md).

## Required ranks

`required_rank` says where the first relevant result of a query must rank. A set can give one value to every query, and a query can override it. Both are whole numbers of 1 or more. A query with neither is not checked.

A query misses when its first relevant result ranks beyond its required rank, or when no relevant result comes back. `judy run` lists the misses and exits with code 1. A query whose search failed is an error, not a miss. A query with nothing judged relevant is not checked, because no rank can be right for it.

A required rank must not exceed `k`, because a target returns at most `k` results. judy rejects a set that breaks this rule, and names the line. `judy run --k` follows the same rule: it exits with code 2 before any search when a required rank exceeds the depth in use.

A gate holds an average for a target. A required rank holds one query. See [Required ranks in CI](../workflow/ci.md#required-ranks).

## Where sets come from

- **By hand**, in YAML.
- **`judy import wands`** converts the WANDS dataset (Exact 3, Partial 1, Irrelevant 0). A product labelled twice for one query
  keeps the higher grade, and judy says how many that was.
- **`judy import trec`** reads TREC qrels, **`judy import docs-builder`** and **`judy import website-search`** read older judgement
  lists.
  `import website-search` turns the `mode` column (`search`, `typeahead` or `both`) into a `surface:` tag, such as
  `surface:typeahead`. The column names the search surface, so the tag does not start with `mode:`.
- **`judy synthesize`** has an LLM write queries for the documents of a corpus: each document is the grade-3 answer to its own
  queries. It is quick, and it flatters retrieval, because the queries come from the documents' own words. Use it for a first
  look, then replace it with real judgements.
- **`judy judge`** adds LLM labels for documents nobody judged (see [the judge](../llm/judging.md)). They live in
  `{set}.llm.yaml`, never in your set.

`judy export trec` writes topics and qrels for `trec_eval` or `ranx`; `judy export run` writes a results file's run.

## Document ids

A hit and a judgement meet by id, so the id your target returns must be the id your judgements use. For URLs and paths, the
`docs.normalize` setting in `judy.yaml` makes both sides comparable: `lowercase`, `trailing-slash`, `strip-fragment`,
`strip-host` and `strip-host:host1,host2`. The last form strips only the listed hosts and keeps other URLs distinct (see
[the `docs` mapping](targets.md#reading-hits-the-docs-mapping)). The rules apply to the set and to the results alike.

The `strip-fragment` rule cuts an id at the first `#`. A RAG answer often cites a passage, such as `/docs/a#install`, while
the judgements name the page `/docs/a`. With the rule on, both sides meet at page level.

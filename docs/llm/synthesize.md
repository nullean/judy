# Writing a first set: `judy synthesize`

No judgements yet? `judy synthesize` has a model write queries for your own documents, and builds a judgement set in which each
document is the grade-3 answer to the queries written for it.

```sh
judy synthesize corpus.ndjson --id url --title title --text body --max-docs 200
```

`corpus.ndjson` is one JSON document per line. `--id`, `--title` and `--text` name the fields (`--text` can be repeated). For each
sampled document the model sees its title and text (clipped to 3,000 characters) and writes queries in two styles: **keyword**,
one to four words as people type them, and **question**, a natural sentence. It is told not to copy the document's wording. Each
query is tagged `style:keyword` or `style:question`, so the scorecard has a group for each and you can see which kind your search
handles better.

Count the cost first with `--dry-run`, which says how many calls it would make and sends nothing.

## What it is good for, and what it is not

A synthetic set is a fast way to a first scorecard, to compare two configurations, or to smoke-test a pipeline before real
judgements exist. It **flatters retrieval**: the queries come from the documents' own words, and the document that produced a
query is its only judged answer. Other documents that are equally relevant count as misses until [`judy judge`](judging.md) labels
them. Replace it with real judgements, from users or from reviewers, for decisions that matter.

| Option | Meaning |
|---|---|
| `--per-doc <n>` | how many queries to ask for per document (default 2) |
| `--max-docs <n>` | how many documents to use (default 50), sampled by a hash of the id so the same ones are chosen every time |
| `--name`, `--output` | the set's name and file |
| `--k` | the depth the set measures at |
| `--dry-run` | say how many calls it would make, and send nothing |
| `--provider`, `--model`, `--config` | the model; see [providers](providers.md) |

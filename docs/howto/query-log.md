# Start from your query log

Real queries beat invented ones. If your search writes a log, turn it into a judgement set in one command, then have a
model rate what each target returns and review the grades that matter.

## 1. Export the queries

Any text file works: one query per line, or `query<TAB>count`, or `query,count`. A log of every search is fine, because judy
merges repeats (ignoring case and spacing) and adds their counts.

## 2. Import them

```sh
judy import queries search-log.txt --name shop --max 200 --min-count 2
```

```text
shop.judgements.yaml: 200 queries, no judgements yet (most searched: "red shoes", 412)
next: the set knows no relevant pages, so nothing scores yet. Run judy judge shop.judgements.yaml --pool --dry-run to count the pages ...
```

`--max` keeps the most searched queries, which are the ones worth getting right. `--min-count 2` leaves out queries nobody
repeated, which are often typos or one-off pastes. A set of 100 to 200 queries is enough to start.

## 3. Rate the results

The set has queries and no answers, so every result is unrated.

Have the model rate the top results of every target at once, so none is scored only on what it found itself (see [pooling](../llm/judging.md#pool-several-targets)):

```sh
judy judge shop.judgements.yaml --pool --dry-run
judy judge shop.judgements.yaml --pool --max-calls 300
```

A page that two targets return is rated once. Then confirm the grades that matter:

```sh
judy review shop.judgements.yaml
```

## 4. Score

```sh
judy run shop.judgements.yaml --target lexical
judy status
```

## What to watch for

- **Popular queries are easy.** A log is dominated by a few queries the search already answers. If you cap with `--max`, add
  some rarer queries too, or `judy issues` will find nothing to fix.
- **A log has no answers.** Clicks say what people chose, not what is right. Treat model grades as a starting point and
  review them.
- **Personal data.** Queries can contain names or emails. Look through the file before you commit the set.

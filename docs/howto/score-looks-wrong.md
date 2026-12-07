# The score says the search failed, but the results look fine

The scorecard says `success@1` is 0.35, and when you look at the results they are good. The set is wrong, not the search.

A set lists only a few good pages per query. If your search returns another page that also answers the question, nobody said so,
and judy counts it as a miss. `judy triage` tells you how bad it is:

```text
552 of 600 returned top results are unjudged (92%)
  Many results are unrated, so a miss may only mean nobody rated the page that came back. Judge before you tune.
```

## 1. Count, then judge

```sh
judy judge my.judgements.yaml --target prod --dry-run
judy judge my.judgements.yaml --target prod --max-calls 20
```

A model grades each unrated top-10 page from 0 to 3 and gives a reason. Five pages go in one call, so 20 calls grade about 100
pages. The grades go to `my.llm.yaml`. Run it again and it asks only about pages it has not graded.

If your target returns only titles, judy has nothing to judge with. Make the target return text: for a template, add the text
fields to `_source`; for a builder, ask your builder (a builder can take a parameter for this, passed as `--target name:text=true`).

## 2. Review: a person decides what counts

```sh
judy review my.judgements.yaml
```

`review` is interactive. For each grade you approve it, reject it, or override it. **An approved grade counts like a person's rating.** Until then it counts only provisionally (the default `--labels all`) and not at all with `--labels human`; a rejected grade never counts. Read
each reason against what the set is for. Models give near misses a 2, and sometimes a 3 to the wrong page. For a set that names
the one page that must come first, set `threshold: 3`, so only a 3 counts as a hit.

## 3. Triage again

```sh
judy triage my.judgements.yaml --target prod
```

The **unjudged above** misses move into other buckets. What is left is real.

## 4. Update the baseline

```sh
judy run my.judgements.yaml --target prod
```

The scorecard now counts the approved grades, and says `labels: human+llm`. judy keeps the human-only score beside it, so you can
always see what the numbers were before.

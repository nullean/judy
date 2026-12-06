# A query ranks the right page too low

The query `bulk` finds the right page, but at rank 7. This guide takes you from that to a change you have tested.

## 1. Check it is real

```sh
judy triage my.judgements.yaml --target prod
```

Find your query under **ranked low**. If it is under **unjudged above**, pages nobody rated rank above the good one, and they
may be good: [judge them first](score-looks-wrong.md). If it is under **pending review**, run `judy review`.

## 2. Ask why

```sh
judy diagnose my.judgements.yaml --target prod --query bulk --dry-run   # what would be sent
judy diagnose my.judgements.yaml --target prod --query bulk
```

`--query` takes the query's id (the text, unless the set gives ids). The model sees your request, the ten results, and the
pages that should have won. It writes `my.prod.diagnosis.md` and names clauses that probably decide the order: a field weight, a
synonym rule, a filter, how lexical and semantic scores are fused.

**Read it as a lead.** Open the request judy sent (`my.prod.requests.jsonl` holds one per query) and check each claim against
it. A claim about a clause that is not in the request is wrong. Discard it.

## 3. Make one change

Change one thing: a boost, a weight, a clause. Not three. If you change three, you cannot tell which one helped.

## 4. Compare

```sh
judy compare my.prod.results.yaml prod --set my.judgements.yaml
```

The first argument is the baseline from before your change, the second runs the target again now. Read, in this order:

1. **Your query.** Did `bulk` move up? Look for it in *most improved*.
2. **Worse queries.** How many got worse, and which? Read *most regressed*. A better mean can hide queries your users care
   about.
3. **`p`.** Below 0.05, the difference is unlikely to be chance. With a small set it stays high even for a real gain, and judy
   says so.

Then run the same comparison on every other set and path. A fix for one set often hurts another.

## 5. Keep it or drop it

If nothing got worse in a way that matters, `judy run my.judgements.yaml --target prod` and commit the code. That run is the new
baseline. If something got worse, change the idea, not the test.

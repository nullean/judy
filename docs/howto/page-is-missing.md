# The right page is missing

A query has a page that should answer it, and the page is not in the top results at all. That is a **matching** problem, and
it needs a different fix from a ranking problem.

## 1. Rule out the boring causes

```sh
judy triage my.judgements.yaml --target prod
```

- Under **stale**: the page is not in the index. No change to the search can find it. Fix the set or index the page.
- Under **unjudged above**: the search returned pages that may be just as good. [Judge them](score-looks-wrong.md) first.
- Under **not retrieved**: the page is in the index but is not in the top results. Go on.

## 2. Ask why it does not match

```sh
judy diagnose my.judgements.yaml --target prod --query "indices.put_mapping" --dry-run
judy diagnose my.judgements.yaml --target prod --query "indices.put_mapping"
```

Diagnose sees the index mapping and, on a `dsl` target, the missing page's text, so it can say what a person would: the words of the query are not
in the page, an analyzer splits `indices.put_mapping` into tokens the page does not have, the page is in a field the search does
not query, or the field is a keyword and the query is analysed text.

## 3. Check the claim in the index, not in the report

Fetch the page and look at the field the report names, then test the analysis the report suspects:

```sh
curl -s "$ES_URL/products/_analyze" -H "Authorization: ApiKey $ES_API_KEY" -H 'content-type: application/json' \
  -d '{"field":"title","text":"indices.put_mapping"}'
```

If the tokens do not match what the page holds, the cause is real, and the fix is in the mapping, the analyzer, a synonym or
the fields the request searches.

## 4. Fix, then compare

Make the change and follow [Did my change help?](did-my-change-help.md). Matching fixes often change many queries at once, so
read *most regressed* with care.

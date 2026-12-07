# How-to guides

Each guide starts from a situation and ends with something you can check. If you want the whole story first, read
[Improving a search, start to finish](../workflow/improving-search.md).

## If you are new

| You have | Read |
|---|---|
| an index and you want to be walked through it | [Your first search, with judy guide](../getting-started/guide.md) |
| an index and no queries | [Get a first score from nothing](first-score.md) |
| a score and no idea what it means | [Reading output](../concepts/reading-output.md), then [what a good score is](../concepts/metrics.md#what-a-good-score-is) |
| a search that "feels wrong" | [Find out what is wrong](find-what-is-wrong.md) |

## By situation

| The situation | Read |
|---|---|
| One query ranks the right page too low | [A query ranks the right page too low](ranks-too-low.md) |
| The right page is not in the results | [The right page is missing](page-is-missing.md) |
| The model rated hundreds of pages and you cannot read them all | [Trust the model's labels in bulk](calibrate-labels.md) |
| The search got worse and you have no judgements | [Search got worse and you have no judgements](worse-without-judgements.md) |
| An error, or a number that looks wrong | [Errors and surprising numbers](troubleshooting.md) |
| You have a search log | [Start from your query log](query-log.md) |
| A user's query went wrong and you want it in the set | [Add a query to a set](add-a-query.md) |
| The score says the search failed, but the results look fine | [The score looks wrong](score-looks-wrong.md) |
| You changed the search and want to know if it helped | [Did my change help?](did-my-change-help.md) |
| You build the request in code | [Tune a search that builds its request in code](tune-in-code.md) |
| You have a project and want to improve it, step by step | [Use the guide on a project you already have](use-the-guide.md) |
| You want a program or an agent to run the loop | [Run the loop from a program or an agent](agents.md) |
| You want a gate in CI | [In CI](../workflow/ci.md) |

## Which command, when

| You want to know | Run | Calls a model |
|---|---|---|
| how good is the search | `judy run` | no |
| a starting config from an index's mapping | `judy init` | no |
| a set of queries from a search log | `judy import queries`, or `judy init --queries` | no |
| one more query in a set, with the page checked or candidates listed | `judy add` | no |
| what to do next, in order, on a project | `judy improve` | no |
| which set needs attention first | `judy status` | no |
| which kinds of query fail most, across all sets | `judy issues` | no |
| which value of a boost or weight works best | `judy tune` | no |
| whether a change helped everywhere, and why it was kept | `judy experiment` | no |
| which misses are real, and what to do next | `judy triage` | no |
| what a person would say about pages nobody rated | `judy judge`, then `judy review` | yes |
| which of the model's labels you can approve in bulk | `judy review --calibrate` | no |
| why one query misses | `judy diagnose` | yes |
| a better version of the request | `judy suggest` | yes |
| whether a change helped | `judy compare` | no |
| a first set for an area with none, written from your documents | `judy synthesize --index` | yes |
| the score of recorded chat or RAG answers | `judy grade` | no |
| which mode (lexical, semantic, hybrid) fits each query | `judy modes` | no |
| judgements converted from, or exported to, another tool | `judy import`, `judy export` | no |

# Add a query to a set

A user searched for something and the result was wrong. You want that query in a [judgement set](../concepts/judgements.md), so
the search is held to it from now on. `judy add` writes the query for you and checks what it can before it writes.

There are two cases. You know the page that should answer, or you do not.

```mermaid
flowchart TD
    Q["A query that should be in the set"] --> K{"Do you know the page?"}
    K -->|"yes"| M["judy add QUERY --set SET --match ID<br/>judy checks the id, then rates the page 3"]
    K -->|"no"| U["judy add QUERY --set SET<br/>judy writes the query and lists candidates"]
    U --> P{"Is the right page in the list?"}
    P -->|"yes"| M2["judy add QUERY --set SET --match ID<br/>rates the query judy already wrote"]
    P -->|"no, or you want help"| J["judy judge SET --pool --query ID<br/>then judy review SET"]
    M --> R["judy run SET --target T<br/>see where the page ranks"]
    M2 --> R
    J --> R
```

## You know the page

Pass the page's id with `--match`. The id is the value of the field your `docs:` mapping names as `id`.

```sh
judy add "bulk api" --set contributed-queries --match /docs/api/bulk
```

judy looks the id up in the index first. A missing id stops the command, and nothing is written:

```text
error: Not in the index: /docs/api/blk. Nothing was written. Check the id (the path field), or pass --no-check.
```

This check matters. Without it, a typo in the id only shows later, as a [stale](../workflow/triage.md) query. Pass `--match`
more than once when several pages answer the query. Each page is rated 3.

The check needs a target that can look a page up by its id: a `dsl` target, or a `builder` target whose builder names an index.
`--no-check` adds the ids without looking.

## You do not know the page

Leave `--match` out.

```sh
judy add "how do I rotate an api key" --set contributed-queries
```

judy writes the query with no rated page. It then runs the query on every target and pools what they return. It lists each page once,
with the rank each target gave it:

```text
candidates (the top 5 of each of lexical, semantic):
  /docs/security/api-keys  API keys  [lexical:#2 semantic:#1]
  /docs/security/rotate    Rotate credentials  [semantic:#3]
```

Read the list and choose. If one page is right, rate it. The query is already in the file, so this rates it and adds nothing new:

```sh
judy add "how do I rotate an api key" --set contributed-queries --match /docs/security/api-keys
```

To start a set from nothing, add `--create`. judy writes an empty set named after the file, then adds the query. Without `--create`, a missing set is an error, so a typo does not start a new file.

To record why the page is right, add `--why`. Add `--first` when it must be the first result:

```sh
judy add "b" --set contributed-queries --match /docs/api/bulk \
  --why "Elasticsearch is the most installed product, so its bulk API is what most people mean" --first
```

`--why` becomes the query's `intent`, which the LLM judge reads for every page it grades for that query. When the query already has an
intent, judy adds the reason as a new sentence. `--first` sets `required_rank: 1` and needs `--match`. `--why` works without `--match`: it
states a rule in words, such as `--why "products whose name starts with b"`, and the judge grades the results against it.

`--match` always rates a page 3, so use it only for a page that answers the query. A page that answers it only in part is a 1: change the number in the file by hand. If none is clearly right, leave the query unrated rather than pick the nearest page. Or, if none is clearly right, or the list is long, have a model grade the pool. Count the calls first. A person must review the grades,
because a model grade does not count until a person approves it:

```sh
judy judge contributed-queries.judgements.yaml --pool --query "how do I rotate an api key" --dry-run
judy judge contributed-queries.judgements.yaml --pool --query "how do I rotate an api key" --max-calls 10
judy review contributed-queries.judgements.yaml
```

### What the list cannot find

The list holds only what your targets return. A page that none of them retrieves is not in it, so judy cannot suggest it. Two
things help. Add a semantic target, which finds pages that share meaning but not words. Or raise `--pool` to list more results per
target. If the page is still missing, the search has a retrieval gap, and [The right page is missing](page-is-missing.md) is the
next guide.

## What judy keeps and what it refuses

- **Comments and layout stay.** judy adds the query to the end of the file as text and then parses the file again. A file it cannot
  extend that way is refused, and you add the query by hand.
- **A duplicate is refused.** A query with the same id, or the same text in any letter case, is already in the set.
- **No model runs.** `judy add` searches, and that is all. Only `judy judge` calls a model.

## After you add it

A new query changes the score of its set. Run the set to see where the page ranks, and compare against your baseline if you keep one:

```sh
judy run contributed-queries.judgements.yaml --target full
```

If the set has [gates](../concepts/judgements.md), a new query can break one. Put new queries in a set with no tight gate, so adding a
query never fails the gate of another set.

See the [`judy add` reference](../reference/commands.md#judy-add-query) for every option.

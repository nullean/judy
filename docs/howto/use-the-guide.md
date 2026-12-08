# Use the guide on a project you already have

`judy guide` is not only for a first run. Run it on a project that already has `judy.yaml` and graded sets, and it starts at the
step that matters now.

## Answers and defaults

Press Enter to accept the default. Every yes or no defaults to yes, so Enter moves you forward. Each question that spends a model call or
sends a question to the Elastic docs says what it does first, and `n` sends nothing.

The guide trims what you type and checks it. For the index it lists the aliases and indices of your cluster to pick from (filter by
typing), and asks again when a name does not exist. When `ES_URL` and `ES_API_KEY` are set, it uses them and does not ask.

With `--no-input`, a question that spends, or that sends text outside your machine, or that changes your request, is answered **no**.

## Which step it starts at

judy reads the files in the folder. It does not trust `.judy/guide.yaml` over them.

| It finds | It starts at |
|---|---|
| no `judy.yaml` | set up |
| `judy.yaml` and no `*.judgements.yaml` | queries |
| grades waiting for review, or queries with no graded page | judge and review |
| graded queries | improve |

## Review many grades

With more than 30 grades waiting, the guide offers to check a sample before you read them all.

1. You answer y. judy picks a sample from every grade the model gave, at least 12 checked per grade where it can.
2. You approve or reject each sampled grade.
3. judy shows a table: for each grade, how often you agreed, and how many still wait.
4. For a grade you agreed with at least 95% of the time, judy asks to approve the rest of that grade. Answer n and nothing changes.
5. judy shows the number left and offers to review them.

A grade you disagreed with too often is never offered. Reading those is the part of the work that stays yours.

## Run it from another folder

```sh
judy guide path/to/project
```

## Try alternatives

On a graded project, the improve step can try other ways to write your request.

1. judy asks. The judge model proposes up to three alternatives from judy's search recipes. Answer n and nothing is sent.
2. judy drops any alternative that cannot run.
3. judy writes each to `queries/alternatives/NAME.json` and runs it beside your current request on your graded queries.
4. judy shows two columns: queries the model saw, and held-out queries it did not. It offers to adopt an alternative only when it
   is better on both.
5. When you adopt one, judy copies it over your request, keeps the old one as `NAME.json.before-ALTERNATIVE`, and writes a line to
   `.judy/journal.md`.

An alternative that is no better is a result. Your request stays.

Optionally, judy can add advice from the Elastic docs to that proposal. See the next section. This needs a `dsl` target. For a builder
target, [`judy suggest`](../llm/suggest.md) tries variants of the request instead.

## What leaves your machine

| Call | Sends | Asks first |
|---|---|---|
| the judge | page text and queries, to the model you chose | yes, with the cost |
| the brief | your own words | no: it needs your judge model, which you chose |
| the Elastic docs (optional) | one general question about Elasticsearch, shown to you | yes |

The Elastic docs never see your index name, fields, queries, brief or cluster URL.

## When the docs or the model are down

The guide does not stop. The recipes are inside judy, so a first request and alternatives need no network. If the optional Elastic docs advice times out or returns an error, judy says so in one line and goes on with its recipes. If the
judge model is not ready when it writes the brief, judy keeps your own words as the brief.

## Scripts and agents

The guide asks questions, so it needs a person. A program or an agent that must not block runs `judy guide --no-input`: it never reads standard input, takes every question's default (so it never spends a model call and never asks the Elastic docs, which both default to no), and stops where a person is needed. Or it runs the same loop without the guide:

```sh
judy improve --format json
```

See [Run the loop from a program or an agent](agents.md). Run `judy guide --plain` when you want plain text at a terminal, one question
per line. It is also the form judy uses when input or output is a pipe, or when `NO_COLOR` or `CI` is set.

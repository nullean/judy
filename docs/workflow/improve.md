# Improve: the plan an expert would follow

Every command in judy answers one question. The hard part is knowing which question to ask next, and in what order: judge
before you trust a miss, find the biggest problem before you tune, try a change on every set before you keep it. `judy improve`
reads the state of your project and prints that order. It runs the sets to know the state. It **runs none of the steps** (unless you
pass [`--run`](#run-the-free-steps), which runs only the free ones) and calls no model, so it is safe to run at any time, and it is the right first command for a person who is new to a project or an
agent that has just been handed one.

```text
$ judy improve relevance --config relevance/judy.yaml
plan: nothing below has run. Steps marked [model] spend money, so each starts with a count; [person] needs a decision.
1. [model] judy judge relevance/blind-questions.judgements.yaml --target full --config relevance/judy.yaml --dry-run
     blind-questions on full: 39 misses have unrated pages above the first relevant one (92% of returned top results are unjudged), so they may be false
2. [model] judy judge relevance/blind-questions.judgements.yaml --target full --config relevance/judy.yaml --max-calls N
     run this once the count above looks right. It sends the model calls; N is the most it may make
3. [person] judy review relevance/blind-questions.judgements.yaml
     blind-questions on full: 12 model grades are waiting for review
4. judy issues relevance --config relevance/judy.yaml
     4 groups of real misses. The first (14 queries, impact 98) is the one to work on
5. [model] judy diagnose relevance/api-first-hits.judgements.yaml --target api --config relevance/judy.yaml --query put-mapping … --dry-run
     a model reads the group's queries together with the request and says what decides the order. …
6. judy experiment start "what you change" relevance --config relevance/judy.yaml
7. [person] (make the change in the search code or the target's params)
8. judy experiment check relevance --config relevance/judy.yaml
9. [person] judy experiment adopt --note "why"  (or reject --note "why it failed")

next: run step 1, then judy improve again. The plan changes as the sets get trustworthy.
```

The plan above is illustrative.

## How it orders the steps

1. **Settle what is untrustworthy.** The health lines of [status](status.md): failed runs, broken gates, stale queries, misses
   hidden behind unrated pages (judge, then review), and grades waiting for review. Nothing after this is worth doing while the
   misses may be false.
2. **Find the biggest real problem.** [issues](issues.md) ranks the groups of real misses. The plan points at the first.
3. **Look for the cause.** `diagnose` on that group's worst queries, with `--dry-run` first.
4. **Change a number or the code.** If a target declares `knobs:`, the plan offers [tune](tune.md) first, which costs no model.
5. **Try the change.** [experiment](experiment.md): `start`, change, `check`, then `adopt` or `reject` and say why.

When no real misses are left, the plan says to run `status` again and to add queries if the sets are small.

## Costs and decisions are in the plan

| Mark | Meaning |
|---|---|
| none | searches only |
| `[model]` | calls a model. The command given is a `--dry-run` that counts the calls. The step after it is the real run, with `--max-calls N` for you to size |
| `[person]` | needs a decision: approving grades (a model's grade is only provisional until a person approves it: it counts under the default `--labels all` and not under `--labels human`), making the change, adopting it |

An agent can follow the plan to the first `[person]` step and stop there. That is the rule the [agent guide](../howto/agents.md)
gives: never approve grades, never adopt without a `check`.

## Run the free steps

```sh
judy improve relevance --config relevance/judy.yaml --run
```

After printing the plan, `--run` runs the **free steps at the start of it**, in order, each as its own judy command: searches
only, no model call. It stops at the first step that spends model calls, needs a person, or holds a placeholder such as
`"what you change"`, because what comes after depends on that step. It also stops when a step cannot run (exit code 2 or 3: a bad call, or a failed search), and `improve` then exits with that code. A step
that exits 1 has run and found a failed gate or a regression, which is its result, so the run goes on.

If step 1 is not free, nothing runs. On a project with grades waiting for review that is the usual case: the plan starts with
`judy review`, which only a person can do. `--run` never judges, reviews, changes the search or adopts an experiment. It needs
`--format text`.

## Run it again

The plan is a function of the state, so run `improve` after each step. Step 1 changes as grades get approved, the groups change
as misses get fixed, and the plan ends when there is nothing left to do. `--format json` gives each step as `command`, `why`
and `cost` for a program.

## Cost

One run of every query on every target and no model call.

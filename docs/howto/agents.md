# Run the loop from a program or an agent

Every step of the loop prints something a program can read, and tells the next step. An agent needs no special knowledge: it
follows `next` until there is nothing left to fix.

## The loop as commands

```sh
judy run my.judgements.yaml --target prod --format json
judy triage my.judgements.yaml --target prod --format json
```

`triage --format json` prints:

```json
{
  "set": "my", "target": "prod", "scorable": 60, "answered": 21, "unjudged_share": 0.92,
  "counts": { "stale": 0, "pending": 0, "unjudged_above": 39, "not_retrieved": 0, "ranked_low": 0 },
  "misses": [ { "id": "…", "q": "…", "kind": "unjudged_above", "first_trusted_rank": 3, "unjudged_above": 2, "pending_above": 0 } ],
  "next": [ { "command": "judy judge … --dry-run", "why": "…" } ]
}
```

`next` is ordered by cost: review (free), then judge (a model, counted first), then diagnose (a model), then compare. Each
command is written out and can be run as it stands.

## Rules that keep an agent safe

- **Spend only after a count.** Run any model command with `--dry-run` first and read the number. Cap `judge` with `--max-calls`
  and `diagnose` with `--max-queries`. A model call costs money.
- **A person approves grades.** `judy review` is interactive on purpose. A model's grade is only provisional until a person approves
  it (it counts under the default `--labels all`, not under `--labels human`). An agent can propose grades, never approve them.
- **Never adopt on a suggestion.** A `diagnose` report is a lead and a `suggest` variant is a proposal. Make the change in the
  code, then run `judy compare` on every set and read `most regressed`.
- **Keys stay in the environment.** Config values like `env:ES_API_KEY` are read at run time. judy does not print them. Do not
  write them into files.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | ok |
| 1 | a gate was breached, a query missed its required rank, or a comparison regressed |
| 2 | usage or an invalid file |
| 3 | an I/O error, or searches failed |

## A skeleton for an agent

For a whole project, start with `judy improve DIR --format json` (the ordered steps, each marked free, model or person) and
`judy status DIR --format json` (the matrix and the health problems). `judy issues DIR --format json` groups the real misses. The
steps marked person are yours to hand back: reviewing grades and adopting a change.

For one set:

1. `judy triage … --format json`. If `counts.stale > 0`, report them and stop: the set needs a person.
2. Run the first command in `next`. If it is `judy judge`, run `--dry-run` first, then with `--max-calls`.
3. If it is `judy review`, stop and ask a person.
4. Triage again. When `not_retrieved` or `ranked_low` are non-zero, run `judy diagnose --query <id> …` for the worst three.
5. Propose a change. After it is made, `judy experiment check` (every set, every target; exit 1 means blocked), or `judy compare` per set. Report the mean, the count of worse queries and the
   most regressed list. Do not decide for the person that a regression is acceptable.

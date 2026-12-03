---
name: grading-answers
description: Grade the answers of a RAG or chat system with judy. Use when the user wants to evaluate generated answers, add must_include or must_not expectations to a judgement set, run judy grade, review LLM grades, or gate a pipeline on facts, clean, abstain, grounded or cited.
---

# Grade answers with judy

`judy grade` scores answers that a system already wrote. Judy never calls the system under test. The full reference is
`docs/workflow/answers.md`: read it before you change a set or a command.

## The loop

1. **Expectations in the set.** Each query takes `must_include: [facts]`, `must_not: [claims]` and `answerable: false`
   next to its `ratings`. Facts and claims are short phrases in English, even when the question is not.
2. **Record the answers.** The system writes `{set}.{target}.answers.yaml`: per query the `answer`, the `citations` (ids), the
   `context` (the passages sent to the model, with `text` when `grounded` or `cited` matter) and the generating `model`. A
   marker `[n]` in the answer names the n-th id of `citations`. Judy does not write this file: a script in the host project does.
3. **Free run first.** `judy grade SET --answers FILE --no-llm` computes `recall` and `citations` only. It makes no model call.
4. **Count the cost.** `--dry-run` prints the calls an LLM run would make and sends nothing.
5. **Grade.** Drop `--no-llm`. Cap spending with `--max-calls`. Re-running grades only what is not cached.
6. **Review a sample.** `judy review` approves or overrides grades. Check about 20 verdicts and note the agreement rate
   before you trust a gate.
7. **Gate.** Add `facts`, `clean`, `abstain`, `grounded`, `cited`, `recall` or `citations` to the `gates` of the target.

## Rules that keep the grades honest

- The grader model must differ from the model that wrote the answers. Judy warns when they match: do not silence it.
- A grade is cached per check by only what that check sees, so an unchanged answer is never regraded. Do not delete
  `{set}.grades.yaml` to "refresh" it: change the answers file, the grader model or the prompt version instead.
- The grader sees only the inputs its check names. Never add ranks, scores or the system's name to a grader prompt.
- An answer with an `error` or a missing entry counts in no mean. Do not turn it into a score of 0.
- `recall` (answers) and `recall@10` (ranking) are different metrics. `judy grade` checks the first, `judy run` the second.
- A check left ungraded by `--max-calls` or a failed call fails its gate. Run again to grade the rest.
- Secrets in `judy.yaml` stay `env:` references. Never print a key.

## Exit codes

A gate failure exits 1, a usage error or an invalid file exits 2 (for example no grader configured and no `--no-llm`),
and a missing answer, a failed generation or a failed grading call exits 3. A non-zero exit on a CI job is the signal: do not mask it.

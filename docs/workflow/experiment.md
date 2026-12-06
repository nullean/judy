# Experiment: try a change and keep the evidence

`judy experiment` is the one way to try a change to the search. It answers the three questions that come after "I think this
will help": **did it help, did it hurt anything else, and why did we keep it?** It runs every set on every target, pairs each
query with itself before and after, and writes the decision into a journal that stays with the project. It sends no model call.

```text
$ judy experiment start "title boost 3 to 4" --config judy.yaml
experiment started: title boost 3 to 4. Recorded 27 cells as the baseline in .judy/experiment.
next: change the search, then judy experiment check --config judy.yaml

   … change the code, rebuild if a builder target needs it …

$ judy experiment check --config judy.yaml
experiment: title boost 3 to 4
set        target  ndcg@10 before  after  better/same/worse  p      verdict
authors    full    0.612           0.634  9/80/3             0.041  better
blind      full    0.512           0.508  4/50/6             0.620  same
nav-first  nav     0.905           0.861  1/36/6             0.031  WORSE

verdict: do not adopt yet.
  nav-first on nav: ndcg@10 fell 0.905 to 0.861 (p=0.031), 6 queries worse

next: judy compare on the worst cell shows which queries moved. To drop the change, judy experiment reject --note "why it failed".
```

The numbers are illustrative.

## The four steps

1. **`start "<title>"`** runs every set on every target that applies (see [status](status.md)) and keeps the results as the
   baseline under `.judy/experiment/`. It refuses when another experiment is running, or when a cell fails, because there would
   be nothing to compare against.
2. **Change the search.** Edit the code, the template or the weights. Nothing else in judy changes.
3. **`check`** runs everything again and pairs each query with itself, the same test as [compare](compare.md). A cell is
   *worse* when its mean fell and the paired randomization test gives p below 0.05, so noise does not block a change. A gate
   that held before and fails now also blocks it, and so does a cell that could not run. `check` exits 1 when anything blocks,
   so a script can use it. You can run it as often as you like while you work.
4. **`adopt` or `reject`**, each with `--note` saying why.
   - `adopt` needs a `check` first. The candidate results become the new baselines (`{set}.{target}.results.yaml`, the files
     `compare` and `triage` point at).
   - `reject` leaves the baselines as they were.
   - Both append to `.judy/journal.md` and end the experiment.

## The journal

`.judy/journal.md` is plain Markdown, one entry per experiment: the date, the decision, the title, your note and the last
`check` output as evidence. Commit it. Its purpose is the second person, or the next agent, who is about to try the same idea:
they read why it failed before they spend an afternoon on it.

```markdown
## 2026-12-07 rejected: title boost 3 to 4

Navigation got worse on queries where the title is a common word. Keep 3.
```

Put `.judy/experiment/` in `.gitignore`: it holds the baseline and candidate results while an experiment runs. Keep
`.judy/journal.md`.

## When to use it, and when to use compare

Use `compare` to look at one cell closely: which queries got better and which got worse. Use `experiment` before you keep a
change, because a fix for one set often hurts another, and only a run over every set shows that. The usual path is `check`, then
`compare` on the cell it flags, then change and `check` again.

## Choosing the targets

By default each set runs on the targets its gates name. Pass `--target` (repeatable) to limit an experiment, for example
`--target full` when you only changed the full search. `check` runs the same targets `start` recorded unless you pass others.

## Cost

An experiment costs two runs of every query on every target and no model calls. On a large project, narrow it with `--target`
and `--directory`.

# judy: conventions

Layout and conventions follow [nullean/snapshots](https://github.com/nullean/snapshots): read its `AGENTS.md` and
`DECISIONS.md` for the rules this repository copies.

- Packages are `Nullean.Judy*`. The tool is `judy` (`Nullean.Judy.Cli`), a native AOT dotnet tool. Anything in `src/`
  must stay AOT-clean.
- The core package does not depend on Nullean.Snapshots. The reverse holds: `Nullean.Snapshots.Relevance`, in
  nullean/snapshots, depends on `Nullean.Judy`.
- Every runtime dependency needs a justification comment in `Directory.Packages.props`.
- Metrics are pure functions. Each has a reference fixture computed with trec_eval or ranx, CsCheck properties, and has
  been mutated on purpose to confirm the suite fails.
- The LLM judge sees the user's query, the optional `intent` and the document text. It never sees the search request,
  the scores or the rank.
- Secrets are `env:` references only and never appear in output.
- Scripts are bash or POSIX sh and run on macOS's bash 3.2.
- Every pull request carries exactly one release label. In 0.x, `breaking` bumps the minor version.

## Writing the docs

The docs and the landing page follow the sentence mechanics of ASD-STE100, adapted. The approved word list does not apply.

- Use the active voice and name the actor: "A retry clears the lock", not "The lock is cleared on retry".
- Write one idea per sentence, with 25 words at most, and six sentences at most per paragraph.
- Use the present tense for what the code does now. Use the past tense only for what it used to do.
- Keep noun clusters to three words or fewer. Keep the articles.
- Use one term for one concept, every time: judgement set, target, query, score, LLM judge. Link the first use to the glossary.
- Use one subordinate clause per sentence, and no chains of em dashes.
- Explain a metric or a concept with a picture when one helps. Use Mermaid for flows. Link the definition of a standard term.
- A rewrite changes prose only. Commands, options, output blocks and numbers stay as they are.

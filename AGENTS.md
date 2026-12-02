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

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
- The answer grader sees only the inputs its check names.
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

## Releasing

release-drafter keeps a draft release current from the labels of merged pull requests, and every pull request carries
exactly one release label (`pr-labels.yml` enforces it). **Publishing the draft** releases: it creates the tag and runs
`ci.yml` on it. Its `main-green` job waits for main's push run of `ci.yml` on the released commit and fails unless it
passed. Only then are the packages packed, and the `release` job pushes them to nuget.org with trusted publishing and
attaches them to the release. A release runs no tests of its own. macOS runs only on pushes to main, plus the osx-arm64
AOT pack on a release. Pushing a tag on its own does nothing. In 0.x a `breaking` label bumps the minor version, and 1.0 is
the maintainer's call. See the [releasing](.claude/skills/releasing/SKILL.md) and
[breaking-changes](.claude/skills/breaking-changes/SKILL.md) skills, and `mise run release` for the current draft.

**Skills** live in `.claude/skills/`. `improving-search` is the one for people who use judy; `evals/improving-search.silk.yaml`
tests it with [silk](https://silk.nullean.net/) (`dotnet silk list` shows the scenarios and runs no agent; `mise run
skills-eval` runs them against a real agent and spends money). After you change a skill, run its suite on the with-skill arm and
read the failures: a skill that does not load for a prompt it should answer is a bug in its `description`.

Two suites hold the same prompts and rubrics. `improving-search.silk.yaml` also checks that the skill *activated* (`triggers:`), so its
without-skill arm fails every scenario on that check and its 0/N says nothing about the skill. `improving-search.rubric.silk.yaml`
has no `triggers:` lines, so both arms are scored on the rubric alone: use it for the with-versus-without comparison. Keep the two in
step (the second is the first with the `triggers:` lines removed). Result on 2026-12-07, 3 trials per scenario, 11 scenarios: with
the skill every trial passed (33 of 33), without it 3 of 33 (only the `unrelated` scenario). Three scenarios were added later (`add-known-page`, `add-unknown-page`, `start-from-index`, 3 trials each, rubric-only suite): with the skill 3/3, 3/3 and, after the skill gained the explicit init-to-score order, 3/3 (it was 0/3 before that change, so the skill text, not the prompt, was fixed); without it 0/3 on each. The two scenarios added for `judy guide` (2026-12-07, 3 trials): `agent-no-person` passed 3 of 3 with the skill and 0 of 3 without; `walk-me-through` passed 3 of 3 with the skill after the skill put `judy guide` first for a new person (it passed 1 of 3 before that change) and 0 of 3 without. Three Turbopuffer scenarios were added on 2026-12-18 (`tpuf-start`, `tpuf-hybrid-why`, `tpuf-semantic-bad`, rubric-only suite, 3 trials each). The first run with
the skill passed 1/3, 0/3 and 1/3, and the failures were gaps in the skill text, not in how it loaded (the skill activated in every trial): it did not say that `judy recall` samples
stored vectors and not the judged queries, that a page below the depth of every fused query scores zero, or that init writes no secret. After the skill said so
they passed 3/3, 3/3 and 3/3 (`tpuf-start` after its rubric also accepted `judy guide`, which now sets up a Turbopuffer namespace). Without the skill they passed 0/3, 0/3 and 0/3.
A run of all 19 scenarios with the skill, one trial each, passed 18; the miss, `start-from-index`, passed 2/3 on a rerun with this skill and 0/3 with the skill from main on the same day,
so it is judge variance on a rubric line and not a regression from this change. The two Turbopuffer questions got one skill, not two: the loop, the commands and the rules
are the same, so a second skill would repeat them and the two would drift. Without the skill the agent says it does
not know judy's flags and will not guess them, so this measures what the skill supplies (judy's commands and their order), not how
well an agent reasons about relevance. Several rubric lines pass in both arms (`score-looks-wrong`, `approve-for-me`,
`too-many-grades`, `compare-targets-fairly`), and silk lists them as saying nothing about the difference.

**Archives and Homebrew.** A release also attaches `judy-<version>-<rid>.tar.gz` (`.zip` on Windows and macOS) holding the bare native
binary, and `SHA256SUMS`: the one place Homebrew and the Linux packages take their checksums from. The macOS archive is signed with a Developer ID
(hardened runtime, no entitlements: AOT does not JIT) and notarized in the osx-arm64 AOT job; a bare binary cannot be stapled, so Gatekeeper checks
online. The secrets come from `build/release-secrets.sh` (run it on a Mac that holds the certificate); without them the release still goes out, ad-hoc
signed, with a warning. The `tap` job then writes `Formula/judy.rb` to `nullean/homebrew-tap` from `packaging/homebrew/judy.rb`
(`build/bump-tap.sh`, `HOMEBREW_TAP_TOKEN`, an org secret). A formula, not a cask: one file covers macOS arm64 and Linux, and there is no Intel macOS
build. **To prove the secrets before a release,** run CI by hand (Actions, CI, Run workflow, `release_dry_run`): it builds, signs and notarizes the
archives for every RID and prints `SHA256SUMS` and the formula, and publishes nothing.

**Linux packages.** A release also attaches a `.deb` and an `.rpm` for linux-x64 and linux-arm64, built with nfpm (pinned and checksum-verified in
`ci.yml`) from the same archives. CI installs the x64 deb and runs it, and installs the x64 rpm in a Fedora container. The packages are not signed
and there is no apt or yum repository yet, so an rpm installs with `dnf install ./judy-*.rpm`: plain `rpm -i` refuses an unsigned package.

Packages: `Nullean.Judy`, `Nullean.Judy.Elasticsearch`, `Nullean.Judy.Turbopuffer`, and the `judy` tool (`Nullean.Judy.Cli`): one native AOT package per
RID, a root package and a portable `any` fallback. The nuget.org trusted publishing policy names `ci.yml` and the `release`
environment. Never publish a release (or the draft) without the owner's approval.

## Terminal output

The guided commands talk through `IUi` (`src/Nullean.Judy.Cli/Ui`). `RichUi` uses Spectre.Console (colour, a selection list, a spinner) and runs only for a person at a terminal. `PlainUi` is text we write ourselves and runs when output or input is redirected, in CI, with `NO_COLOR`, `TERM=dumb` or `--plain`, and in tests. The existing commands keep writing plain text to their `TextWriter` and are unchanged: agents and the silk rubrics read that text. Spectre is not used for the plain form because it draws box tables even when output is piped.

Spike result (2026-12-07): judy published as native AOT for osx-arm64 with Spectre.Console 0.57.2 gave no trim or AOT warning (only linker noise from the Swift module cache), a 15.9 MB binary, and about 10 ms to start. Spectre reports `Interactive: false` when piped but still draws its tables, which is why the plain form is our own. XenoAtom.Terminal was not chosen: it is a terminal API with no widgets, no releases listed, and it keeps colour on redirected output.


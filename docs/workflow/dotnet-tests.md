# Use judy from .NET tests

You can run a [judgement set](../concepts/glossary.md) from a .NET test. The test calls your own search code in the same process. It needs no `judy.yaml`, no
cluster settings in judy and no command line. A test can then fail on a [gate](ci.md#gates), and it can compare a run with an accepted one.

Add the package to the test project:

```text
dotnet add package Nullean.Judy
```

## Run a set against your code

A `DelegateTarget` wraps a function. judy calls it once for each query and scores what it returns.

```csharp
using Nullean.Judy.Model;
using Nullean.Judy.Reporting;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

var set = JudgementSet.Load("relevance/fruit.judgements.yaml");

var target = new DelegateTarget("app", async (request, cancellationToken) =>
{
    // your code: take request.Query and request.Size, return the ranked page ids
    var ids = await MySearch.FindAsync(request.Query, request.Size, cancellationToken);
    return new SearchOutcome([.. ids.Select(id => new Hit(id, null, null, null))], null);
});

var run = await SetRunner.RunAsync(set, target, IdNormalizer.None, new RunOptions(), cancellationToken);
var labels = LabelBook.Create(set, IdNormalizer.None, null, includeLlm: false);
var card = Scorecard.Compute(set, run, labels);
var results = ResultsData.From(run, card, "human");
```

`results` is the same data that `judy run` writes to `{set}.{target}.results.yaml`. `results.ToYaml()` gives you the text.

## Fail on a gate

`card.Evaluate` returns one result for each gate that names this target. The gate target is the name you gave the `DelegateTarget`.

```csharp
var gates = card.Evaluate(set, target.Name);
var misses = results.Items.Where(i => i.Error is null && i.FirstRelevantRank is null && i.Metrics.Count > 0).ToList();

if (gates.Any(g => !g.Passed))
    throw new Exception(ReportWriter.Text(results, gates, misses));
```

## Fail on a required rank

`RequiredRankResult.Evaluate` checks each query against its [required rank](ci.md#required-ranks). A query whose search failed counts as an error, not a miss.

```csharp
var ranks = RequiredRankResult.Evaluate(results.Items);

if (!ranks.Passed)
    throw new Exception(string.Join("\n", ranks.Misses.Select(m => $"{m.Q}: needs rank {m.RequiredRank}, found {m.FoundRank?.ToString() ?? "nothing"}")));
```

The report text has no colour and no absolute paths, so it reads well in a test failure.

## Compare with an accepted run

Keep an accepted results file in the repository. A paired test then says whether the change is real.

```csharp
using Nullean.Judy.Comparing;

var baseline = ResultsData.Load("relevance/accepted/fruit.app.results.yaml");
var comparison = Comparison.Compute(baseline, results, "ndcg@10");

// comparison.MeanDelta, comparison.Wins, comparison.Losses and comparison.PValue
Console.Write(ReportWriter.Text(comparison));
```

A `PValue` below 0.05 means the difference is unlikely to be chance. The test is deterministic: the same two runs always give the same p-value.

## Grade recorded answers

`AnswerChecks.Evaluate` checks the answers that a system recorded. It is a pure function of the set, the answers and an `IdNormalizer`, and it makes no model call. Pass a `GradeBook` to add `facts`, `clean`, `abstain`, `grounded` and `cited`. See [Grade recorded answers](answers.md).

```csharp
using Nullean.Judy.Grading;

var answers = AnswerSet.Load("relevance/rag.candidate.answers.yaml");
var grade = AnswerChecks.Evaluate(set, answers, IdNormalizer.None);

// grade.Scorecard["recall"], grade.Scorecard["citations"], and per query: Missing and BadCitations
var gates = AnswerChecks.EvaluateGates(set, grade, answers.Target);
if (gates.Any(g => !g.Passed) || grade.Errors > 0)
    throw new Exception(GradeReport.Text(grade, gates));
```

A query with no answer, or with an answer that carries an `error`, is an error item. It counts in no mean. `EvaluateGates` looks only at the gates on `recall` and `citations`. `card.Evaluate` looks only at the ranking gates. The test can build the `AnswerSet` in code and skip the file.

## Judged pages that no longer exist

A judgement can name a page that is not in the index any more. Give `RunOptions` a presence function, and judy marks such queries as [stale](../reference/formats.md#stale-judgements).
They still score as misses. The report lists them apart from queries that ranked badly.

```csharp
// lookup is an IDocLookup, such as a DslTarget
var options = new RunOptions { Presence = DocPresence.For(lookup) };
```

## Move an existing set over

`Importers.FromDocsBuilder(json, name)` reads a docs-builder relevance set. Each floor becomes gates named after the search path, so a set with `full` and
`navigation` floors fits two targets called `full` and `navigation`. `judy import docs-builder <directory>` does the same for a whole folder.

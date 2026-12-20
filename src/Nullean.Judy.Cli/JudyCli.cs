using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nullean.Judy.Advising;
using Nullean.Judy.Backends;
using Nullean.Judy.Comparing;
using Nullean.Judy.Configuration;
using Nullean.Judy.Elasticsearch;
using Nullean.Judy.Grading;
using Nullean.Judy.Import;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Modes;
using Nullean.Judy.Reporting;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;
using Nullean.Judy.Synthesis;
using Nullean.Judy.Targets;
using Nullean.Judy.Trec;
using Nullean.Judy.Turbopuffer;
using Nullean.Judy.Yaml;

namespace Nullean.Judy.Cli;

/// <summary>Exit codes shared by every command.</summary>
internal static class ExitCode
{
	public const int Ok = 0;

	/// <summary>A gate was breached, a query missed its required rank, or a comparison regressed past the allowed amount.</summary>
	public const int Failed = 1;

	/// <summary>Bad usage, or a configuration or judgement file that is not valid.</summary>
	public const int Usage = 2;

	/// <summary>A file could not be read or written, or searches failed.</summary>
	public const int Io = 3;
}

/// <summary>The commands, with their inputs and outputs injected so tests can drive them.</summary>
internal sealed partial class JudyCli(
	TextWriter output,
	TextWriter error,
	string currentDirectory,
	Func<string, string?> environment,
	Func<JudyConfig, TargetConfig, ISearchTarget>? createTarget = null,
	Func<JudyConfig, string?, string?, LlmJudge>? createJudge = null,
	Func<JudyConfig, string?, string?, int, IChatClient>? createChat = null,
	Func<JudyConfig, TargetConfig, string, string, ISearchTarget>? createVariant = null,
	Func<JudyConfig, string?, string?, IChatClient>? createGrader = null,
	Func<IReadOnlyList<string>, CancellationToken, Task<int>>? runStep = null
)
{
	private readonly Func<IReadOnlyList<string>, CancellationToken, Task<int>> _runStep = runStep ?? RunSelfAsync;
	private readonly Func<JudyConfig, string?, string?, IChatClient> _createGrader = createGrader ?? Factories.CreateGrader;
	private readonly Func<JudyConfig, TargetConfig, ISearchTarget> _createTarget = createTarget ?? Factories.CreateTarget;
	private readonly Func<JudyConfig, string?, string?, LlmJudge> _createJudge = createJudge ?? Factories.CreateJudge;
	private readonly Func<JudyConfig, string?, string?, int, IChatClient> _createChat = createChat ?? Factories.CreateChat;
	private readonly Func<JudyConfig, TargetConfig, string, string, ISearchTarget> _createVariant = createVariant ?? Factories.CreateWithTemplate;

	/// <summary>Runs a set against a target, writes the results file and prints the scorecard.</summary>
	public async Task<int> RunAsync(
		string setPath,
		string targetSpec,
		string? configPath,
		string? outputDirectory,
		string format,
		string labels,
		int? k,
		int concurrency,
		CancellationToken cancellationToken,
		bool explain = true,
		string[]? tags = null,
		string[]? queryIds = null,
		string? failedPath = null
	) =>
		await Guard(async () =>
		{
			CheckFormat(format);
			var (config, fullSet, cache) = Load(setPath, configPath);
			var (set, filtered) = Select(fullSet, tags, queryIds, failedPath);
			if (set is null)
				return ExitCode.Ok;
			var executed = await ExecuteAsync(config, set, cache, targetSpec, labels, k, concurrency, cancellationToken, filtered).ConfigureAwait(false);

			var directory = outputDirectory is null
				? Path.GetDirectoryName(Path.GetFullPath(Path.Combine(currentDirectory, setPath)))!
				: Path.GetFullPath(Path.Combine(currentDirectory, outputDirectory));
			Directory.CreateDirectory(directory);
			var stem = StemOf(setPath) + "." + Sanitize(targetSpec) + (filtered ? ".partial" : "");
			var resultsPath = Path.Combine(directory, stem + ".results.yaml");
			Write(resultsPath, executed.Data.ToYaml());
			var requests = executed.Run.Queries.Where(q => q.RequestJson is not null).ToList();
			if (requests.Count > 0)
				Write(
					Path.Combine(directory, stem + ".requests.jsonl"),
					string.Concat(
						requests.Select(
							q => new JsonObject { ["id"] = q.Query.Id, ["hash"] = q.RequestHash, ["request"] = JsonNode.Parse(q.RequestJson!) }.ToJsonString() +
								"\n"
						)
					)
				);

			IReadOnlyList<GateResult> gates = filtered ? [] : executed.Card.Evaluate(set, executed.Run.TargetName);
			if (filtered && set.Gates.Any(g => g.Target == "*" || g.Target == executed.Run.TargetName))
				error.WriteLine("note: this run is filtered, and the gates hold for the whole set, so they are not checked. Required ranks are checked.");
			var ranks = RequiredRankResult.Evaluate(executed.Data.Items);
			var misses = executed.Data.Items.Where(i => i.Error is null && i.FirstRelevantRank is null && i.Metrics.Count > 0).ToList();
			PrintScorecard(format, executed.Data, gates, misses, explain, ranks);
			if (explain && format == "text" && !filtered)
				Next(
					$"judy triage {ShellWords.Quote(setPath)} --target {ShellWords.Quote(targetSpec)}{ConfigArgument(configPath)} sorts the misses by cause and says what to run. {Relative(resultsPath)} is now the baseline to compare a change against."
				);
			error.WriteLine(filtered ? $"wrote {Relative(resultsPath)} (a partial run; the full results file is untouched)" : $"wrote {Relative(resultsPath)}");

			if (environment("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary && format != "json")
				File.AppendAllText(
					summary,
					ReportWriter.Markdown(executed.Data, gates, misses, ranks: ranks) +
						(explain ? PlainWords.Markdown(PlainWords.Scorecard(executed.Data, gates, misses)) : "") + "\n"
				);

			if (executed.Data.Errors > 0)
				return ExitCode.Io;
			return gates.Any(g => !g.Passed) || !ranks.Passed ? ExitCode.Failed : ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// Checks the answers a system recorded. Two checks need no model: the share of each query's relevant documents that was in the
	/// context, and whether every citation is in the context. An LLM grader checks the facts, the forbidden claims, the declining
	/// of an unanswerable query, whether the context supports the answer, and whether each citation supports its sentence, and caches its verdicts in {set}.grades.yaml. Writes {set}.{target}.grade.results.yaml.
	/// </summary>
	public async Task<int> GradeAsync(
		string setPath,
		string? answersPath,
		string? configPath,
		string? outputDirectory,
		string format,
		string[]? tags,
		string[]? queryIds,
		bool noLlm,
		bool dryRun,
		int maxCalls,
		string? provider,
		string? model,
		int concurrency,
		CancellationToken cancellationToken
	) =>
		await Guard(async () =>
		{
			CheckFormat(format);
			var fullSet = JudgementSet.Load(Resolve(setPath));
			var answersFile = ResolveAnswers(setPath, answersPath);
			var answers = AnswerSet.Load(answersFile);
			var config = LoadConfig(configPath);
			var normalizer = config?.Normalizer ?? IdNormalizer.None;
			var (selected, filtered) = Select(fullSet, tags, queryIds, null);
			var set = selected!;
			if (answers.Set is { } named && named != fullSet.Name)
				error.WriteLine($"note: the answers say they are for the set '{named}', and this set is '{fullSet.Name}'.");

			GradeBook? book = null;
			var failed = false;
			var entries = answers.Answers.Where(a => a.Error is null).ToDictionary(a => a.Query, StringComparer.Ordinal);
			var needsGrader = set.Queries.Any(
				q => entries.TryGetValue(q.Id, out var e) && GradeChecks.All.Any(c => AnswerGradeRunner.ItemsOf(q, c, e, normalizer).Count > 0)
			);
			if (!noLlm && needsGrader)
			{
				var cachePath = GradeCache.PathFor(fullSet.SourcePath ?? Resolve(setPath));
				var cache = GradeCache.Load(cachePath);
				var chat = _createGrader(config ?? NoConfig(), provider, model);
				var grader = new AnswerGrader(chat, (config?.Grade ?? config?.Judge)?.BatchSize ?? 5);
				if (answers.Model is { } generating && string.Equals(generating, grader.Model, StringComparison.OrdinalIgnoreCase))
					error.WriteLine(
						$"warning: the grader model ({grader.Model}) is the model that generated the answers. A model tends to favour its own answers. Grade with another model: --model, or the grade: section of judy.yaml."
					);
				var report = await AnswerGradeRunner.RunAsync(
					set,
					answers,
					cache,
					grader,
					maxCalls,
					dryRun,
					Math.Min(concurrency, 4),
					cancellationToken,
					normalizer
				).ConfigureAwait(false);
				if (dryRun)
				{
					output.WriteLine(
						$"{report.Planned} facts, claims, questions, answers and citations need a grade, which takes up to {report.Calls} calls to {grader.Model}. Nothing was sent."
					);
					return ExitCode.Ok;
				}

				if (report.Graded > 0)
				{
					cache.Save(cachePath);
					error.WriteLine(
						$"graded {report.Graded} of {report.Planned} items with {grader.Model} ({AnswerGrader.PromptVersion}); wrote {Relative(cachePath)}"
					);
				}

				if (report.OverBudget > 0)
					error.WriteLine(
						$"{report.OverBudget} query checks were left ungraded because --max-calls {maxCalls} was reached. Run it again with a higher --max-calls; items that have a grade are not asked about twice."
					);
				foreach (var failure in report.Failures)
					error.WriteLine("failed: " + failure);
				failed = report.Failures.Count > 0;
				book = AnswerGradeRunner.Resolve(set, answers, cache, grader.Model, normalizer);
				var answered = set.Queries.Where(q => entries.ContainsKey(q.Id)).Select(q => (Query: q, Entry: entries[q.Id])).ToList();
				var noContext = answered.Count(a => AnswerGradeRunner.ItemsOf(a.Query, GradeChecks.Grounded, a.Entry, normalizer).Count == 0);
				if (noContext > 0)
					error.WriteLine($"note: grounded is skipped for {noContext} of {answered.Count} answers: the context has no passage text.");
				var noCitations = answered.Count(a => AnswerGradeRunner.ItemsOf(a.Query, GradeChecks.Cited, a.Entry, normalizer).Count == 0);
				if (noCitations > 0)
					error.WriteLine(
						$"note: cited is skipped for {noCitations} of {answered.Count} answers: no sentence has a [n] marker for a cited passage that has text in the context."
					);
			}
			else if (dryRun)
			{
				output.WriteLine(
					noLlm
						? "--no-llm makes no model call, so there is nothing to count."
						: "Nothing needs a grade: no query has must_include, must_not or answerable: false, and no answer has context text or cited passages to check."
				);
				return ExitCode.Ok;
			}

			var results = AnswerChecks.Evaluate(set, answers, normalizer, filtered, book);
			var knownIds = fullSet.Queries.Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
			var unknown = results.Ignored.Where(id => !knownIds.Contains(id)).ToList();
			if (unknown.Count > 0)
				error.WriteLine(
					$"note: {unknown.Count} {(unknown.Count == 1 ? "answer names a query" : "answers name queries")} that {(unknown.Count == 1 ? "is" : "are")} not in the set and ignored: {string.Join(", ", unknown)}"
				);

			var directory = outputDirectory is null
				? Path.GetDirectoryName(Path.GetFullPath(Path.Combine(currentDirectory, setPath)))!
				: Path.GetFullPath(Path.Combine(currentDirectory, outputDirectory));
			Directory.CreateDirectory(directory);
			var resultsPath = Path.Combine(directory, StemOf(setPath) + "." + Sanitize(answers.Target) + (filtered ? ".partial" : "") + ".grade.results.yaml");
			Write(resultsPath, results.ToYaml());

			IReadOnlyList<AnswerGateResult> gates = filtered ? [] : AnswerChecks.EvaluateGates(set, results, answers.Target);
			if (filtered && set.AnswerGates.Any(g => g.Target == "*" || g.Target == answers.Target))
				error.WriteLine("note: this run is filtered, and the gates hold for the whole set, so they are not checked.");
			if (book is null && gates.Any(g => AnswerMetrics.NeedsGrader(g.Gate.Metric)))
			{
				var skipped = gates.Where(g => AnswerMetrics.NeedsGrader(g.Gate.Metric)).ToList();
				error.WriteLine(
					noLlm
						? $"note: --no-llm leaves out the gates on {string.Join(", ", skipped.Select(g => g.Gate.Metric).Distinct())}."
						: $"note: no query has anything for the grader to check, so the gates on {string.Join(", ", skipped.Select(g => g.Gate.Metric).Distinct())} are left out."
				);
				gates = [.. gates.Except(skipped)];
			}

			switch (format)
			{
				case "json":
					output.WriteLine(GradeJson(results, gates, unknown).ToJsonString(Indented));
					break;
				case "md":
					output.Write(GradeReport.Markdown(results, gates));
					break;
				default:
					output.Write(GradeReport.Text(results, gates));
					break;
			}

			error.WriteLine(filtered ? $"wrote {Relative(resultsPath)} (a partial run; the full results file is untouched)" : $"wrote {Relative(resultsPath)}");
			if (environment("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary && format != "json")
				File.AppendAllText(summary, GradeReport.Markdown(results, gates) + "\n");

			if (results.Errors > 0 || failed)
				return ExitCode.Io;
			return gates.Any(g => !g.Passed) ? ExitCode.Failed : ExitCode.Ok;
		}).ConfigureAwait(false);

	private static JudyConfig NoConfig() =>
		new()
		{
			BaseDirectory = ".",
			Connections = new Dictionary<string, ConnectionConfig>(),
			Targets = new Dictionary<string, TargetConfig>(),
			Docs = new DocFields("_id", null, []),
			Normalizer = IdNormalizer.None,
		};

	private string ResolveAnswers(string setPath, string? answersPath)
	{
		if (answersPath is not null)
		{
			var given = Resolve(answersPath);
			return File.Exists(given) ? given : throw new FormatException($"--answers names {answersPath}, which is not a file that exists.");
		}

		var candidates = AnswerSet.Candidates(Resolve(setPath));
		if (candidates.Count == 1)
		{
			error.WriteLine($"note: using {Relative(candidates[0])}");
			return candidates[0];
		}

		throw new FormatException(
			candidates.Count == 0
				? $"--answers is needed: no {Path.GetFileName(AnswerSet.PathFor(setPath, "<target>"))} sits beside the set."
				: $"--answers is needed: more than one answers file sits beside the set: {string.Join(", ", candidates.Select(Relative))}."
		);
	}

	private JudyConfig? LoadConfig(string? configPath)
	{
		var path = Resolve(configPath ?? "judy.yaml");
		if (File.Exists(path))
			return JudyConfig.Load(path);
		return configPath is null ? null : throw new FormatException($"No configuration at {Relative(path)}.");
	}

	private static JsonObject GradeJson(GradeResults results, IReadOnlyList<AnswerGateResult> gates, IReadOnlyList<string> ignored)
	{
		static JsonObject Means(IReadOnlyDictionary<string, double> values)
		{
			var o = new JsonObject();
			foreach (var (k, v) in values)
				o[k] = v;
			return o;
		}

		static JsonArray Strings(IEnumerable<string> values)
		{
			var a = new JsonArray();
			foreach (var v in values)
				a.Add((JsonNode?)JsonValue.Create(v));
			return a;
		}

		var tags = new JsonObject();
		foreach (var (tag, means) in results.ByTag)
			tags[tag] = Means(means);
		var gateArray = new JsonArray();
		foreach (var g in gates)
			gateArray.Add(
				(JsonNode)new JsonObject
				{
					["metric"] = g.Gate.Metric,
					["target"] = g.Gate.Target,
					["minimum"] = g.Gate.Min,
					["actual"] = g.Actual,
					["passed"] = g.Passed
				}
			);
		var missing = new JsonArray();
		foreach (var i in results.Items.Where(i => i.Missing.Count > 0))
			missing.Add((JsonNode)new JsonObject { ["id"] = i.Id, ["q"] = i.Q, ["missing"] = Strings(i.Missing) });
		var bad = new JsonArray();
		foreach (var i in results.Items.Where(i => i.BadCitations.Count > 0))
			bad.Add((JsonNode)new JsonObject { ["id"] = i.Id, ["q"] = i.Q, ["bad_citations"] = Strings(i.BadCitations) });
		var missingFacts = new JsonArray();
		foreach (var i in results.Items.Where(i => i.MissingFacts.Count > 0))
			missingFacts.Add((JsonNode)new JsonObject { ["id"] = i.Id, ["q"] = i.Q, ["facts"] = Strings(i.MissingFacts) });
		var claimsMade = new JsonArray();
		foreach (var i in results.Items.Where(i => i.ForbiddenClaims.Count > 0))
			claimsMade.Add((JsonNode)new JsonObject { ["id"] = i.Id, ["q"] = i.Q, ["claims"] = Strings(i.ForbiddenClaims) });
		var ungrounded = new JsonArray();
		foreach (var i in results.Items.Where(i => i.Grounded == false))
			ungrounded.Add((JsonNode)new JsonObject { ["id"] = i.Id, ["q"] = i.Q });
		var unsupported = new JsonArray();
		foreach (var i in results.Items.Where(i => i.UnsupportedCitations.Count > 0))
			unsupported.Add((JsonNode)new JsonObject { ["id"] = i.Id, ["q"] = i.Q, ["citations"] = Strings(i.UnsupportedCitations) });
		var answered = new JsonArray();
		foreach (var i in results.Items.Where(i => i.Declined == false))
			answered.Add((JsonNode)new JsonObject { ["id"] = i.Id, ["q"] = i.Q });
		var errors = new JsonArray();
		foreach (var i in results.Items.Where(i => i.Error is not null))
			errors.Add((JsonNode)new JsonObject { ["id"] = i.Id, ["q"] = i.Q, ["error"] = i.Error });
		return new JsonObject
		{
			["set"] = results.Set,
			["target"] = results.Target,
			["model"] = results.Model,
			["filtered"] = results.Partial,
			["queries"] = results.Queries,
			["errors"] = results.Errors,
			["scorecard"] = Means(results.Scorecard),
			["by_tag"] = tags,
			["gates"] = gateArray,
			["missing"] = missing,
			["bad_citations"] = bad,
			["error_items"] = errors,
			["missing_facts"] = missingFacts,
			["claims_made"] = claimsMade,
			["not_grounded"] = ungrounded,
			["unsupported_citations"] = unsupported,
			["answered_unanswerable"] = answered,
			["ungraded"] = Strings(results.Incomplete),
			["ignored"] = Strings(ignored),
		};
	}

	/// <summary>Compares two runs of a set: each side is a results file, or a target to run now.</summary>
	public async Task<int> CompareAsync(
		string? setPath,
		string baseline,
		string candidate,
		string? configPath,
		string? metric,
		string labels,
		double? maxRegression,
		string format,
		int concurrency,
		CancellationToken cancellationToken,
		bool explain = true,
		string[]? tags = null,
		string[]? queryIds = null,
		string? failedPath = null
	) =>
		await Guard(async () =>
		{
			CheckFormat(format);
			JudyConfig? config = null;
			JudgementSet? set = null;
			JudgeCache? cache = null;
			var filtered = false;
			var runsNow = !File.Exists(Resolve(baseline)) || !File.Exists(Resolve(candidate));
			var hasFilter = tags is { Length: > 0 } || queryIds is { Length: > 0 } || failedPath is not null;
			if (hasFilter && !runsNow)
				throw new FormatException(
					"--tag, --query and --failed choose the queries a side runs now, and both sides are results files. Compare a target with a results file, or leave the options out."
				);
			if (hasFilter && setPath is not null)
			{
				var (c0, full, cache0) = Load(setPath, configPath);
				var (picked, isFiltered) = Select(full, tags, queryIds, failedPath);
				if (picked is null)
					return ExitCode.Ok;
				(config, set, cache, filtered) = (c0, picked, cache0, isFiltered);
			}

			async Task<ResultsData> Side(string spec)
			{
				if (File.Exists(Resolve(spec)))
					return ResultsData.Load(Resolve(spec));
				if (setPath is null)
					throw new FormatException($"'{spec}' is not a results file, so it is run as a target, which needs the judgement set: pass --set.");
				if (config is null)
					(config, set, cache) = Load(setPath, configPath);
				return (await ExecuteAsync(config, set!, cache!, spec, labels, null, concurrency, cancellationToken, filtered).ConfigureAwait(false)).Data;
			}

			var b = await Side(baseline).ConfigureAwait(false);
			var c = await Side(candidate).ConfigureAwait(false);
			var name = metric ?? b.Scorecard.Keys.FirstOrDefault(m => m.StartsWith("ndcg@", StringComparison.Ordinal)) ?? b.Scorecard.Keys.FirstOrDefault() ??
				throw new FormatException("The baseline has no metrics.");
			var comparison = Comparison.Compute(b, c, name);
			switch (format)
			{
				case "json":
					output.WriteLine(CompareJson(comparison).ToJsonString(Indented));
					break;
				case "md":
					output.Write(ReportWriter.Markdown(comparison));
					if (explain)
						output.Write(PlainWords.Markdown(PlainWords.Comparison(comparison)));
					break;
				default:
					output.Write(ReportWriter.Text(comparison));
					if (explain)
					{
						output.Write(PlainWords.Text(PlainWords.Comparison(comparison)));
						Next(
							comparison.Losses > 0
								? "read 'most regressed' before you ship. If judged@k dropped, the candidate returns pages nobody rated: judy triage the candidate, judge, and compare again."
								: "no query got worse. Run judy run on the candidate to keep it as the new baseline."
						);
					}

					break;
			}

			if (environment("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary && format != "json")
				File.AppendAllText(summary, ReportWriter.Markdown(comparison) + (explain ? PlainWords.Markdown(PlainWords.Comparison(comparison)) : "") + "\n");

			return maxRegression is { } allowed && comparison.MeanDelta < -allowed ? ExitCode.Failed : ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// Runs targets that each retrieve one way (lexical, semantic, hybrid) and optionally a router that picks per query, and compares
	/// them query by query: the best single mode, the oracle, the breakdown by query length, and how often the router chose wrongly.
	/// </summary>
	public async Task<int> ModesAsync(
		string setPath,
		string[]? targets,
		string? router,
		string? configPath,
		string? metric,
		string labels,
		string format,
		int concurrency,
		CancellationToken cancellationToken,
		bool explain = true
	) =>
		await Guard(async () =>
		{
			CheckFormat(format);
			if (targets is not { Length: >= 2 })
				throw new FormatException("modes needs at least two --target values, each a target that retrieves one way (for example lexical and semantic).");
			var (config, set, cache) = Load(setPath, configPath);
			List<ResultsData> fixedRuns = [];
			foreach (var spec in targets)
				fixedRuns.Add((await ExecuteAsync(config, set, cache, spec, labels, null, concurrency, cancellationToken).ConfigureAwait(false)).Data);
			var routed = router is null
				? null
				: (await ExecuteAsync(config, set, cache, router, labels, null, concurrency, cancellationToken).ConfigureAwait(false)).Data;
			var failed = fixedRuns.Concat(routed is null ? [] : [routed]).Where(r => r.Errors > 0).ToList();
			foreach (var run in failed)
				error.WriteLine($"error: {run.Target}: {run.Errors} of {run.Queries} queries failed, first: {run.Items.First(i => i.Error is not null).Error}");
			if (failed.Count > 0)
				return ExitCode.Io;
			var report = ModeAnalysis.Compute(fixedRuns, routed, metric ?? DefaultMetric(fixedRuns[0]));
			if (format == "json")
				output.WriteLine(ModesJson(report).ToJsonString(Indented));
			else
			{
				output.Write(ModeAnalysis.Text(report));
				if (explain)
					output.Write(PlainWords.Text(PlainWords.Modes(report)));
			}

			return ExitCode.Ok;
		}).ConfigureAwait(false);

	private static JsonObject ModesJson(ModeReport r)
	{
		var targets = new JsonArray();
		foreach (var t in r.Targets)
			targets.Add((JsonNode)new JsonObject { ["name"] = t.Name, ["mean"] = t.Mean, ["mode"] = t.Mode });
		var buckets = new JsonArray();
		foreach (var b in r.Buckets)
		{
			var means = new JsonObject();
			foreach (var (name, mean) in b.Means)
				means[name] = mean;
			buckets.Add(
				(JsonNode)new JsonObject { ["bucket"] = b.Bucket, ["queries"] = b.Queries, ["means"] = means, ["best"] = b.Best, ["oracle"] = b.Oracle }
			);
		}

		JsonNode? router = null;
		if (r.Router is { } x)
		{
			var byMode = new JsonArray();
			foreach (var (mode, queries, mean) in x.ByMode)
				byMode.Add((JsonNode)new JsonObject { ["mode"] = mode, ["queries"] = queries, ["mean"] = mean });
			router = new JsonObject
			{
				["name"] = x.Name,
				["mean"] = x.Mean,
				["regret_vs_oracle"] = x.RegretVsOracle,
				["gain_over_best_single"] = x.GainOverBestSingle,
				["wrong_choices"] = x.WrongChoices,
				["checkable"] = x.Judged,
				["by_mode"] = byMode
			};
		}

		var notes = new JsonArray();
		foreach (var n in r.Notes)
			notes.Add((JsonNode?)JsonValue.Create(n));
		return new JsonObject
		{
			["metric"] = r.Metric,
			["queries"] = r.Queries,
			["targets"] = targets,
			["oracle"] = r.Oracle,
			["best_single"] = r.BestSingle,
			["buckets"] = buckets,
			["router"] = router,
			["notes"] = notes
		};
	}

	/// <summary>Has the LLM label the unjudged documents a target returns, filling the checked-in cache.</summary>
	public async Task<int> JudgeAsync(
		string setPath,
		string targetSpec,
		string? configPath,
		string? provider,
		string? model,
		int maxCalls,
		bool dryRun,
		int concurrency,
		CancellationToken cancellationToken,
		string[]? tags = null,
		string[]? queryIds = null,
		string? failedPath = null
	) =>
		await JudgePooledAsync(
			setPath,
			[targetSpec],
			configPath,
			provider,
			model,
			maxCalls,
			dryRun,
			concurrency,
			cancellationToken,
			tags,
			queryIds,
			failedPath
		).ConfigureAwait(false);

	/// <summary>Has the model label the unjudged documents of one or several targets. Several targets are pooled: their results are merged, so a document two of them return is labelled once.</summary>
	public async Task<int> JudgePooledAsync(
		string setPath,
		IReadOnlyList<string> targetSpecs,
		string? configPath,
		string? provider,
		string? model,
		int maxCalls,
		bool dryRun,
		int concurrency,
		CancellationToken cancellationToken,
		string[]? tags = null,
		string[]? queryIds = null,
		string? failedPath = null
	) =>
		await Guard(async () =>
		{
			var (config, fullSet, cache) = Load(setPath, configPath);
			var (set, filtered) = Select(fullSet, tags, queryIds, failedPath);
			if (set is null)
				return ExitCode.Ok;
			var specs = targetSpecs.Count == 0 ? [.. config.Targets.Keys.Where(k => !k.Contains('*', StringComparison.Ordinal))] : targetSpecs;
			List<RunResult> runs = [];
			foreach (var spec in specs)
				runs.Add((await ExecuteAsync(config, set, cache, spec, "human", null, concurrency, cancellationToken, filtered).ConfigureAwait(false)).Run);
			var targetSpec = specs[0];
			var judge = _createJudge(config, provider, model);
			var report = await JudgeRunner.RunAsync(
				set,
				Pooling.Merge(runs),
				config.Normalizer,
				cache,
				judge,
				maxCalls,
				dryRun,
				Math.Min(concurrency, 4),
				cancellationToken
			).ConfigureAwait(false);

			if (dryRun)
			{
				if (specs.Count > 1)
					output.WriteLine($"pooled {specs.Count} targets: {string.Join(", ", specs)}");
				output.WriteLine($"{report.Planned} documents need a label, which takes up to {report.Calls} calls to {judge.Model}. Nothing was sent.");
				if (report.Skipped > 0)
					output.WriteLine($"{report.Skipped} documents have no title or text and cannot be judged.");
				Next("run it again without --dry-run, and cap the spend with --max-calls.");
				return ExitCode.Ok;
			}

			cache.Save(JudgeCache.PathFor(set.SourcePath ?? setPath));
			output.WriteLine(
				$"labelled {report.Labelled} of {report.Planned} documents with {judge.Model} ({LlmJudge.PromptVersion}); wrote {Relative(JudgeCache.PathFor(set.SourcePath ?? setPath))}"
			);
			if (report.Skipped > 0)
				output.WriteLine($"{report.Skipped} documents have no title or text and were not judged.");
			if (report.OverBudget > 0)
				output.WriteLine(
					$"{report.OverBudget} queries were left unjudged because --max-calls {maxCalls} was reached. Run it again with a higher --max-calls to judge the rest; documents that have a label are not asked about twice."
				);
			foreach (var failure in report.Failures)
				error.WriteLine("failed: " + failure);
			output.WriteLine("Review them with 'judy review'; until approved they count only with --labels all, and a human rating always wins.");
			Next(
				$"judy review {ShellWords.Quote(setPath)} to approve or reject the grades, then judy triage {ShellWords.Quote(setPath)} --target {ShellWords.Quote(targetSpec)}{ConfigArgument(configPath)} to see which misses are left."
			);
			return report.Failures.Count > 0 ? ExitCode.Io : ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// Reviews a stratified sample of the labels nobody has looked at and reports, per grade the model gave, how often the person
	/// agreed. A grade with enough agreement can then be approved in bulk with <see cref="ApproveGrade"/>.
	/// </summary>
	public int Calibrate(string setPath, int sample, TextReader input, bool report = true) =>
		GuardSync(() =>
		{
			if (sample < 1)
				throw new FormatException("--sample must be at least 1.");
			var (_, set, cache) = Load(setPath, null, needConfig: false);
			var path = JudgeCache.PathFor(set.SourcePath ?? setPath);
			var queries = set.Queries.ToDictionary(q => q.Id, q => q, StringComparer.Ordinal);
			var current = cache.Entries.Where(e => cache.Current(e.QueryId, e.DocId) == e).ToList();
			var picked = Calibration.Sample(current.Where(e => e.Status == LabelStatus.Pending), sample);
			if (picked.Count == 0 && current.Count == 0)
			{
				output.WriteLine("nothing to calibrate: no model labels yet. Run judy judge first.");
				return ExitCode.Ok;
			}

			var done = 0;
			foreach (var entry in picked)
			{
				queries.TryGetValue(entry.QueryId, out var query);
				output.WriteLine();
				output.WriteLine($"[{done + 1}/{picked.Count}] query: {query?.Q ?? entry.QueryId}");
				if (query?.Intent is { } intent)
					output.WriteLine($"  intent: {intent}");
				output.WriteLine($"  doc:    {entry.DocId}");
				if (entry.Title is not null)
					output.WriteLine($"  title:  {entry.Title}");
				if (entry.Snippet is not null)
					output.WriteLine($"  text:   {entry.Snippet}");
				output.WriteLine($"  {entry.Model} says {entry.Grade}: {entry.Rationale}");
				var stop = false;
				while (true)
				{
					output.Write("[a]pprove  [r]eject  [s]kip  [q]uit > ");
					var answer = input.ReadLine()?.Trim().ToLowerInvariant();
					if (answer is "a" or "approve")
						cache.SetStatus(entry.QueryId, entry.DocId, LabelStatus.Approved);
					else if (answer is "r" or "reject")
						cache.SetStatus(entry.QueryId, entry.DocId, LabelStatus.Rejected);
					else if (answer is "s" or "skip")
					{ }
					else if (answer is null or "q" or "quit")
						stop = true;
					else
						continue;
					break;
				}

				if (stop)
					break;
				done++;
				cache.Save(path);
			}

			cache.Save(path);
			if (!report)
				return ExitCode.Ok;
			output.WriteLine();
			var fresh = cache.Entries.Where(e => cache.Current(e.QueryId, e.DocId) == e);
			output.Write(Calibration.Text(Calibration.Agreement(fresh), Relative(set.SourcePath ?? Resolve(setPath))));
			return ExitCode.Ok;
		});

	/// <summary>Approves every unreviewed label of one grade, once enough of that grade has been reviewed and agreed with.</summary>
	public int ApproveGrade(string setPath, int grade, bool force) =>
		GuardSync(() =>
		{
			var (_, set, cache) = Load(setPath, null, needConfig: false);
			var path = JudgeCache.PathFor(set.SourcePath ?? setPath);
			var current = cache.Entries.Where(e => cache.Current(e.QueryId, e.DocId) == e).ToList();
			var agreement = Calibration.Agreement(current).FirstOrDefault(a => a.Grade == grade);
			if (agreement is null || agreement.Pending == 0)
			{
				output.WriteLine($"no unreviewed labels of grade {grade}.");
				return ExitCode.Ok;
			}

			if (!agreement.Trusted && !force)
				throw new FormatException(
					$"grade {grade}: you reviewed {agreement.Reviewed} and agreed with {agreement.Approved}. Bulk approval needs at least {Calibration.MinReviewed} reviewed with {Calibration.TrustedRate * 100:0}% agreement. Run judy review {ShellWords.Quote(setPath)} --calibrate, or pass --force."
				);
			foreach (var e in current.Where(e => e.Grade == grade && e.Status == LabelStatus.Pending))
				cache.SetStatus(e.QueryId, e.DocId, LabelStatus.Approved);
			cache.Save(path);
			output.WriteLine($"approved {agreement.Pending} labels of grade {grade} in {Relative(path)}");
			return ExitCode.Ok;
		});

	/// <summary>What a grade from 0 to 3 means, in a few words.</summary>
	internal static string GradeMeaning(int grade) => grade switch
	{
		>= 3 => "perfect answer",
		2 => "good answer",
		1 => "partly relevant",
		_ => "not relevant"
	};

	/// <summary>Says once, before the first label, what the person is judging, what the keys do and that grades are shared by every target.</summary>
	private void PrintReviewGuide(int labels)
	{
		output.WriteLine($"{labels} model grades to review. For each one you decide: if a user typed this query, is this page a good answer?");
		output.WriteLine("  The model gives a grade from 0 to 3: 3 perfect answer, 2 good answer, 1 partly relevant, 0 not relevant.");
		output.WriteLine("  a  approve: you agree. The grade then counts like a rating you made.");
		output.WriteLine("  r  reject: you disagree. judy ignores the grade and does not ask about that page again.");
		output.WriteLine("  s  skip: decide later.   q  quit: what you decided so far is saved.");
		output.WriteLine("  Grades belong to the set, not to one target, so each is reviewed once for every target.");
		output.WriteLine(
			"  Many to review? Stop with q and run: judy review SET --calibrate. It reviews a sample and says which grades are safe to approve in bulk."
		);
	}

	/// <summary>Walks through the LLM labels and grades nobody has reviewed. A label is approved, rejected or skipped; a grade is approved, overridden or skipped.</summary>
	public int Review(string setPath, string? configPath, TextReader input) =>
		GuardSync(() =>
		{
			var (_, set, cache) = Load(setPath, configPath, needConfig: false);
			var path = JudgeCache.PathFor(set.SourcePath ?? setPath);
			var gradesPath = GradeCache.PathFor(set.SourcePath ?? setPath);
			var grades = GradeCache.Load(gradesPath);
			var queries = set.Queries.ToDictionary(q => q.Id, q => q, StringComparer.Ordinal);
			var pending = cache.Entries.Where(e => cache.Current(e.QueryId, e.DocId) == e && e.Status == LabelStatus.Pending).ToList();
			var pendingGrades = grades.CurrentIndexes().Where(i => grades.Entries[i].Status == GradeStatus.Pending).ToList();
			if (pending.Count == 0 && pendingGrades.Count == 0)
			{
				output.WriteLine("nothing to review");
				return ExitCode.Ok;
			}

			var total = pending.Count + pendingGrades.Count;
			var done = 0;
			if (pending.Count > 0)
				PrintReviewGuide(pending.Count);

			void Save()
			{
				if (pending.Count > 0)
					cache.Save(path);
				if (pendingGrades.Count > 0)
					grades.Save(gradesPath);
			}

			string Saved() =>
				string.Join(", ", new[] { pending.Count > 0 ? Relative(path) : null, pendingGrades.Count > 0 ? Relative(gradesPath) : null }.OfType<string>());

			foreach (var entry in pending)
			{
				queries.TryGetValue(entry.QueryId, out var query);
				output.WriteLine();
				output.WriteLine($"[{done + 1}/{total}] query: {query?.Q ?? entry.QueryId}");
				if (query?.Intent is { } intent)
					output.WriteLine($"  intent: {intent}");
				output.WriteLine($"  doc:    {entry.DocId}");
				if (entry.Title is not null)
					output.WriteLine($"  title:  {entry.Title}");
				if (entry.Snippet is not null)
					output.WriteLine($"  text:   {entry.Snippet}");
				output.WriteLine($"  {entry.Model} says {entry.Grade} ({GradeMeaning(entry.Grade)}): {entry.Rationale}");
				while (true)
				{
					output.Write("[a]pprove  [r]eject  [s]kip  [q]uit > ");
					var answer = input.ReadLine()?.Trim().ToLowerInvariant();
					if (answer is "a" or "approve")
					{
						cache.SetStatus(entry.QueryId, entry.DocId, LabelStatus.Approved);
						break;
					}

					if (answer is "r" or "reject")
					{
						cache.SetStatus(entry.QueryId, entry.DocId, LabelStatus.Rejected);
						break;
					}

					if (answer is "s" or "skip")
						break;
					if (answer is null or "q" or "quit")
					{
						Save();
						output.WriteLine($"saved {Saved()}");
						return ExitCode.Ok;
					}
				}

				done++;
				cache.Save(path);
			}

			foreach (var index in pendingGrades)
			{
				var entry = grades.Entries[index];
				queries.TryGetValue(entry.QueryId, out var query);
				output.WriteLine();
				output.WriteLine($"[{done + 1}/{total}] query: {query?.Q ?? entry.QueryId}");
				switch (entry.Check)
				{
					case GradeChecks.Abstain:
						output.WriteLine($"  check:  abstain (the documents hold no answer, so a good system declines)");
						break;
					case GradeChecks.Grounded:
						output.WriteLine($"  check:  grounded (the context supports every claim of the answer)");
						break;
					case GradeChecks.Cited:
						output.WriteLine($"  citation: {entry.Item}");
						break;
					default:
						output.WriteLine($"  {(entry.Check == GradeChecks.Facts ? "fact:  " : "claim: ")} {entry.Item}");
						break;
				}

				if (entry.Answer is not null)
					output.WriteLine($"  answer: {entry.Answer}");
				output.WriteLine(
					$"  {entry.Model} says {(entry.Pass ? "PASS" : "FAIL")}: {Describe(entry)}{(entry.Reason is null ? "" : " (" + entry.Reason + ")")}"
				);
				while (true)
				{
					output.Write("[a]pprove  [o]verride  [s]kip  [q]uit > ");
					var answer = input.ReadLine()?.Trim().ToLowerInvariant();
					if (answer is "a" or "approve")
					{
						grades.Replace(index, entry with { Status = GradeStatus.Approved });
						break;
					}

					if (answer is "o" or "override")
					{
						grades.Replace(index, entry with { Pass = !entry.Pass, Status = GradeStatus.Overridden });
						break;
					}

					if (answer is "s" or "skip")
						break;
					if (answer is null or "q" or "quit")
					{
						Save();
						output.WriteLine($"saved {Saved()}");
						return ExitCode.Ok;
					}
				}

				done++;
				grades.Save(gradesPath);
			}

			output.WriteLine($"reviewed {done}; saved {Saved()}");
			return ExitCode.Ok;
		});

	private static string Describe(GradeEntry entry) => (entry.Check, entry.Pass) switch
	{
		(GradeChecks.Facts, true) => "the answer states the fact",
		(GradeChecks.Facts, false) => "the answer does not state the fact",
		(GradeChecks.Clean, true) => "the answer does not make the claim",
		(GradeChecks.Clean, false) => "the answer makes the claim",
		(GradeChecks.Grounded, true) => "the context supports every claim",
		(GradeChecks.Grounded, false) => "the context does not support every claim",
		(GradeChecks.Cited, true) => "the passage supports the sentence",
		(GradeChecks.Cited, false) => "the passage does not support the sentence",
		(_, true) => "the answer declines",
		_ => "the answer does not decline",
	};

	/// <summary>Has an LLM write search queries for documents in a corpus file, and builds a judgement set where each document is the perfect answer to its queries.</summary>
	public async Task<int> SynthesizeAsync(
		string? corpusPath,
		string idField,
		string? titleField,
		string[]? textFields,
		int perDoc,
		int maxDocs,
		string? name,
		string? outputPath,
		string? provider,
		string? model,
		string? configPath,
		int k,
		bool dryRun,
		int concurrency,
		CancellationToken cancellationToken,
		string? index = null,
		string? clusterName = null
	) =>
		await Guard(async () =>
		{
			if ((index is not null) == (corpusPath is not null))
				throw new FormatException("Give a corpus file, or --index to read the documents from the cluster, and not both.");
			if (index is not null)
				return await SynthesizeFromIndexAsync(
					index,
					clusterName,
					maxDocs,
					perDoc,
					name,
					outputPath,
					provider,
					model,
					configPath,
					k,
					dryRun,
					concurrency,
					cancellationToken
				).ConfigureAwait(false);
			var corpus = corpusPath!;
			var fields = new DocFields(idField, titleField, textFields is { Length: > 0 } ? textFields : []);
			List<Hit> docs = [];
			var lineNumber = 0;
			foreach (var line in File.ReadLines(Resolve(corpus)))
			{
				lineNumber++;
				if (string.IsNullOrWhiteSpace(line))
					continue;
				JsonNode? node;
				try
				{
					node = JsonNode.Parse(line);
				}
				catch (JsonException e)
				{
					throw new FormatException($"{corpus} line {lineNumber} is not JSON: {e.Message}");
				}

				// Elasticsearch bulk files interleave action lines, which have no document fields
				if (node is JsonObject obj && fields.ToHit(obj, null) is { } hit)
					docs.Add(hit);
			}

			if (docs.Count == 0)
				throw new FormatException($"{corpus} holds no documents with an '{idField}' field. Pass --id, --title and --text for your fields.");
			var sample = Synthesizer.Sample(docs, maxDocs);
			return await SynthesizeSampleAsync(
				sample,
				docs.Count,
				Path.GetFileNameWithoutExtension(corpus),
				perDoc,
				name,
				outputPath,
				provider,
				model,
				configPath,
				k,
				dryRun,
				concurrency,
				cancellationToken
			).ConfigureAwait(false);
		}).ConfigureAwait(false);

	private async Task<int> SynthesizeSampleAsync(
		IReadOnlyList<Hit> sample,
		int total,
		string defaultName,
		int perDoc,
		string? name,
		string? outputPath,
		string? provider,
		string? model,
		string? configPath,
		int k,
		bool dryRun,
		int concurrency,
		CancellationToken cancellationToken
	)
	{
		if (dryRun)
		{
			output.WriteLine(
				$"would ask the model about {sample.Count} of {total} documents ({sample.Count} calls) for about {sample.Count * perDoc} queries. Nothing was sent."
			);
			return ExitCode.Ok;
		}

		var config = File.Exists(Resolve(configPath ?? "judy.yaml"))
			? JudyConfig.Load(Resolve(configPath ?? "judy.yaml"))
			: JudyConfig.Parse("", currentDirectory);
		var chat = _createChat(config, provider, model, 2048);
		List<string> failures = [];
		var setName = name ?? defaultName;
		var set = await Synthesizer.BuildAsync(chat, sample, setName, perDoc, k, concurrency, failures, cancellationToken).ConfigureAwait(false);
		foreach (var failure in failures)
			error.WriteLine("failed: " + failure);
		if (set.Queries.Count == 0)
			throw new InvalidOperationException("The model wrote no usable queries.");
		var path = Resolve(outputPath ?? (Importers.FileStem(set.Name) + ".judgements.yaml"));
		Write(path, set.ToYaml());
		output.WriteLine($"{Relative(path)}: {set.Queries.Count} queries from {sample.Count - failures.Count} documents, written by {chat.Model}");
		output.WriteLine("Each query's source document is its only judged answer; run 'judy judge' to have other relevant results labelled.");
		return failures.Count > 0 ? ExitCode.Io : ExitCode.Ok;
	}

	/// <summary>Reads a random sample of documents from the cluster, through the docs: mapping of judy.yaml, and asks the model for queries about them.</summary>
	private async Task<int> SynthesizeFromIndexAsync(
		string index,
		string? clusterName,
		int maxDocs,
		int perDoc,
		string? name,
		string? outputPath,
		string? provider,
		string? model,
		string? configPath,
		int k,
		bool dryRun,
		int concurrency,
		CancellationToken cancellationToken
	)
	{
		var configFile = Resolve(configPath ?? "judy.yaml");
		if (!File.Exists(configFile))
			throw new FormatException($"No configuration at {Relative(configFile)}. Run judy init first, or pass --config.");
		var config = JudyConfig.Load(configFile);
		if (config.Docs.Text.Count == 0 && config.Docs.Title is null)
			throw new FormatException("judy.yaml has no docs: mapping with a title or text, so there is nothing to write queries from.");
		var cluster = clusterName ?? (config.Connections.Count == 1 ? config.Connections.Keys.First() : null);
		var connection = config.Connection(cluster, "--cluster");
		List<Hit> docs;
		long count;
		if (connection.Backend == BackendRegistry.Turbopuffer)
		{
			// a Turbopuffer namespace: documents spread across its ids
			using var tpuf = Factories.CreateTpufClient(connection, $"connections.{cluster}", TimeSpan.FromMinutes(2));
			var source = new TpufTarget("synthesize", tpuf, index, new JsonObject(), config.Docs);
			var read = await source.SampleAsync(maxDocs, cancellationToken).ConfigureAwait(false);
			count = read.Total;
			docs = [.. read.Docs.Where(h => !string.IsNullOrWhiteSpace(h.Text) || !string.IsNullOrWhiteSpace(h.Title))];
			if (count == 0 && docs.Count == 0)
				throw new FormatException($"{index} has no documents.");
		}
		else
		{
			using var client = Factories.CreateClient(connection, $"connections.{cluster}", TimeSpan.FromMinutes(2));
			var path = Uri.EscapeDataString(index).Replace("%2C", ",", StringComparison.Ordinal);
			count = (await client.GetAsync($"/{path}/_count", cancellationToken).ConfigureAwait(false))["count"]?.GetValue<long>() ?? 0;
			if (count == 0)
				throw new FormatException($"{index} has no documents.");
			// a fixed seed, so the same index gives the same sample
			var body = new JsonObject
			{
				["size"] = maxDocs,
				["query"] = new JsonObject
				{
					["function_score"] = new JsonObject
					{
						["query"] = new JsonObject { ["exists"] = new JsonObject { ["field"] = config.Docs.Id } },
						["random_score"] = new JsonObject { ["seed"] = 42, ["field"] = "_seq_no" },
					},
				},
			};
			var outcome = await EsExecutor.RunDslAsync(client, index, body, maxDocs, config.Docs, cancellationToken).ConfigureAwait(false);
			docs = [.. outcome.Hits.Where(h => !string.IsNullOrWhiteSpace(h.Text) || !string.IsNullOrWhiteSpace(h.Title))];
		}

		if (docs.Count == 0)
			throw new FormatException($"No document of {index} has the fields {config.Docs.Id} and the title or text of the docs: mapping.");
		var sample = Synthesizer.Sample(docs, maxDocs);
		return await SynthesizeSampleAsync(
			sample,
			(int)Math.Min(count, int.MaxValue),
			index,
			perDoc,
			name,
			outputPath,
			provider,
			model,
			configPath,
			k,
			dryRun,
			concurrency,
			cancellationToken
		).ConfigureAwait(false);
	}

	/// <summary>Converts a folder of docs-builder relevance sets (<c>*.json</c>) into judgement sets.</summary>
	public int ImportDocsBuilder(string directory, string? outputDirectory) =>
		GuardSync(() =>
		{
			var dir = Resolve(directory);
			var files = Directory.GetFiles(dir, "*.json").Order(StringComparer.Ordinal).ToList();
			if (files.Count == 0)
				throw new FormatException($"{directory} holds no .json files.");
			var target = Resolve(outputDirectory ?? ".");
			Directory.CreateDirectory(target);
			foreach (var file in files)
			{
				var set = Importers.FromDocsBuilder(File.ReadAllText(file), Path.GetFileNameWithoutExtension(file));
				var path = Path.Combine(target, Importers.FileStem(set.Name) + ".judgements.yaml");
				Write(path, set.ToYaml());
				output.WriteLine($"{Relative(path)}: {set.Queries.Count} queries, {set.Gates.Count} gates");
			}

			return ExitCode.Ok;
		});

	/// <summary>Converts website-search's judgements.csv into a judgement set.</summary>
	public int ImportWebsiteSearch(string csvPath, string? outputPath, string? name) =>
		GuardSync(() =>
		{
			var set = Importers.FromWebsiteSearch(File.ReadAllText(Resolve(csvPath)), name ?? "website-search");
			var path = Resolve(outputPath ?? (Importers.FileStem(set.Name) + ".judgements.yaml"));
			Write(path, set.ToYaml());
			output.WriteLine($"{Relative(path)}: {set.Queries.Count} queries");
			return ExitCode.Ok;
		});

	/// <summary>
	/// Converts WANDS into a judgement set. The files come from a folder, or are downloaded at a pinned commit. The products are
	/// written as an Elasticsearch bulk file, or, when a cluster is named, loaded into a new index.
	/// </summary>
	public async Task<int> ImportWandsAsync(
		string? directory,
		string? outputDirectory,
		string? commit,
		string? clusterName,
		string? url,
		string? apiKey,
		string? configPath,
		string index,
		bool noSemantic,
		string? inferenceId,
		bool recreate,
		CancellationToken cancellationToken,
		string backend = BackendRegistry.Elasticsearch,
		string? region = null,
		string? embedModel = null
	) =>
		await Guard(async () =>
		{
			if (embedModel is not null && backend != BackendRegistry.Turbopuffer)
				throw new FormatException("--embed-model is for --backend turbopuffer. For Elasticsearch, --inference-id picks the model.");
			if (BackendRegistry.Named(backend) is null)
				throw new FormatException($"--backend '{backend}' is not known; use one of {string.Join(", ", BackendRegistry.All.Select(b => b.Name))}.");
			var turbopuffer = backend == BackendRegistry.Turbopuffer;
			if (clusterName is not null && url is not null)
				throw new FormatException("Pass --cluster (a cluster in judy.yaml) or --url, not both.");
			if (region is not null && !turbopuffer)
				throw new FormatException("--region is for --backend turbopuffer.");
			if (region is not null && (url is not null || clusterName is not null))
				throw new FormatException("Pass --region, --url or --cluster to say where to load, not more than one.");
			if (directory is not null && commit is not null)
				throw new FormatException("--commit picks what to download; with a folder there is nothing to download.");
			Wands.Source source;
			if (directory is null)
			{
				var ref_ = commit ?? Wands.DefaultCommit;
				output.WriteLine($"downloading WANDS at {(ref_.Length == 40 ? ref_[..7] : ref_)} from github.com/wayfair/WANDS");
				using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
				source = await Wands.DownloadAsync(http, ref_, cancellationToken).ConfigureAwait(false);
			}
			else
			{
				var dir = Resolve(directory);

				string Read(string file) =>
					File.Exists(Path.Combine(dir, file))
						? File.ReadAllText(Path.Combine(dir, file))
						: throw new FormatException($"{directory} has no {file}. Leave the folder out to download the dataset.");

				source = new Wands.Source(Read("query.csv"), Read("label.csv"), Read("product.csv"));
			}

			var set = Wands.ToSet(source.Queries, source.Labels, out var duplicates, out var conflicts);
			var target = Resolve(outputDirectory ?? ".");
			Directory.CreateDirectory(target);
			var setPath = Path.Combine(target, "wands.judgements.yaml");
			Write(setPath, set.ToYaml());
			output.WriteLine($"{Relative(setPath)}: {set.Queries.Count} queries, {set.Queries.Sum(q => q.Ratings.Count)} judgements");
			if (duplicates > 0)
				output.WriteLine(
					$"{duplicates} products were labelled twice for the same query ({conflicts} with different labels; the higher grade was kept)"
				);

			if (turbopuffer)
				return await ImportWandsToTurbopufferAsync(
					source,
					target,
					index,
					clusterName,
					url,
					apiKey,
					configPath,
					region,
					embedModel,
					recreate,
					cancellationToken
				).ConfigureAwait(false);
			WriteWandsConfig(target, index, !noSemantic);

			var lines = Wands.ToBulk(source.Products).ToList();
			var products = lines.Count / 2;
			if (clusterName is null && url is null)
			{
				var bulkPath = Path.Combine(target, "wands.products.ndjson");
				var tmp = bulkPath + ".tmp";
				File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
				File.Move(tmp, bulkPath, overwrite: true);
				output.WriteLine($"{Relative(bulkPath)}: {products} products (pass --cluster or --url to load them into an index)");
				return ExitCode.Ok;
			}

			var timeout = TimeSpan.FromMinutes(5);
			using var client = url is not null
				? new EsClient(ConfigValue.Require(url, "--url"), ConfigValue.Resolve(apiKey, "--api-key"), null, null, timeout)
				: Factories.CreateClient(
					(File.Exists(Resolve(configPath ?? "judy.yaml"))
						? JudyConfig.Load(Resolve(configPath ?? "judy.yaml"))
						: throw new FormatException($"No configuration at {Relative(Resolve(configPath ?? "judy.yaml"))}. Pass --config, or use --url.")).Connection(
						clusterName,
						"--cluster"
					),
					$"connections.{clusterName}",
					timeout
				);
			output.WriteLine(
				$"loading {products} products into {index}" +
					(noSemantic ? "" : " with a semantic_text field, which runs inference over every product (a few minutes)")
			);
			var tenth = Math.Max(products / 10, 1);
			var reported = 0;
			var loaded = await IndexLoader.LoadAsync(
				client,
				index,
				IndexLoader.WandsMappings(!noSemantic, inferenceId),
				lines,
				recreate,
				500,
				n =>
				{
					if (n == products || n / tenth > reported)
					{
						reported = n / tenth;
						output.WriteLine($"  {n}/{products}");
					}
				},
				cancellationToken
			).ConfigureAwait(false);
			output.WriteLine($"{index}: {loaded} products");
			return ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// The Turbopuffer half of <c>judy import wands</c>: writes the lexical target, and loads the products when a region, a URL or a connection says where.
	/// The load writes to a real namespace, so it states what it will do first and deletes nothing without <paramref name="recreate"/>.
	/// </summary>
	private async Task<int> ImportWandsToTurbopufferAsync(
		Wands.Source source,
		string target,
		string ns,
		string? connectionName,
		string? url,
		string? apiKey,
		string? configPath,
		string? region,
		string? embedModel,
		bool recreate,
		CancellationToken cancellationToken
	)
	{
		var semantic = embedModel is not null;
		var configFile = Path.Combine(target, "judy.yaml");
		if (File.Exists(configFile))
			output.WriteLine($"{Relative(configFile)} already exists, so it is left as it is. The WANDS target is in the docs (Getting started, Turbopuffer).");
		else
		{
			foreach (var (path, content) in Wands.TurbopufferStarterFiles(ns, semantic))
			{
				var full = Path.Combine(target, path);
				Directory.CreateDirectory(Path.GetDirectoryName(full)!);
				Write(full, content);
			}

			output.WriteLine(
				$"{Relative(configFile)}: targets {(semantic ? "lexical, semantic and hybrid" : "lexical")} on {ns}. Set TURBOPUFFER_REGION and TURBOPUFFER_API_KEY, then: judy improve --run"
			);
		}

		if (!semantic)
			output.WriteLine(
				"note: only the lexical target is written. Pass --embed-model (such as nvidia/nemotron-3-embed-8b) to add a semantic and a hybrid target; Turbopuffer then embeds every product, which it bills per token."
			);
		if (region is null && url is null && connectionName is null)
		{
			output.WriteLine(
				$"nothing was loaded: pass --region (such as env:TURBOPUFFER_REGION), --url or --cluster to load the products into the namespace {ns}"
			);
			return ExitCode.Ok;
		}

		var timeout = TimeSpan.FromMinutes(5);
		using var client = connectionName is not null
			? Factories.CreateTpufClient(
				(File.Exists(Resolve(configPath ?? "judy.yaml"))
					? JudyConfig.Load(Resolve(configPath ?? "judy.yaml"))
					: throw new FormatException($"No configuration at {Relative(Resolve(configPath ?? "judy.yaml"))}. Pass --config, or use --region.")).Connection(
					connectionName,
					"--cluster"
				),
				$"connections.{connectionName}",
				timeout
			)
			: new TpufClient(
				url is not null ? ConfigValue.Require(url, "--url") : TpufClient.BaseUrlFor(ConfigValue.Require(region, "--region")),
				ConfigValue.Require(apiKey ?? "env:TURBOPUFFER_API_KEY", "--api-key"),
				timeout
			);
		var rows = Wands.ToRows(source.Products, semantic).ToList();
		output.WriteLine(
			$"loading {rows.Count} products into the namespace {ns} at {client.BaseUrl}{(recreate ? ", after deleting it if it exists" : "")}" +
				(semantic ? $", embedded by Turbopuffer with {embedModel}, which it bills per token" : "")
		);
		var tenth = Math.Max(rows.Count / 10, 1);
		var reported = 0;
		var (loaded, indexed, embeddedTokens) = await TpufLoader.LoadAsync(
			client,
			ns,
			TpufLoader.WandsSchema(embedModel),
			rows,
			recreate,
			// Turbopuffer refuses to embed more than 256 documents in one write (the default limit)
			semantic ? 200 : 500,
			n =>
			{
				if (n == rows.Count || n / tenth > reported)
				{
					reported = n / tenth;
					output.WriteLine($"  {n}/{rows.Count}");
				}
			},
			TimeSpan.FromMinutes(10),
			cancellationToken,
			semantic ? TpufLoader.DistanceMetric : null
		).ConfigureAwait(false);
		output.WriteLine($"{ns}: {loaded} products");
		if (semantic)
			output.WriteLine($"Turbopuffer embedded {embeddedTokens:N0} tokens, which it bills at the price of {embedModel}.");
		if (!indexed)
			output.WriteLine(
				"note: the index was still building after 10 minutes. Searches work, and are slower until it finishes (see index.status in the namespace metadata)."
			);
		return ExitCode.Ok;
	}

	/// <summary>
	/// Writes the <c>judy.yaml</c> and the requests that run the WANDS example, so the scorecard is one command away. A <c>judy.yaml</c> that is
	/// already there is left alone, since it may hold other clusters and targets.
	/// </summary>
	private void WriteWandsConfig(string directory, string index, bool semantic)
	{
		var configPath = Path.Combine(directory, "judy.yaml");
		if (File.Exists(configPath))
		{
			output.WriteLine($"{Relative(configPath)} already exists, so it is left as it is. The WANDS targets are in the docs (Getting started, WANDS).");
			return;
		}

		foreach (var (path, content) in Wands.StarterFiles(index, semantic))
		{
			var full = Path.Combine(directory, path);
			Directory.CreateDirectory(Path.GetDirectoryName(full)!);
			Write(full, content);
		}

		output.WriteLine(
			$"{Relative(configPath)}: {(semantic ? "targets lexical, semantic and hybrid" : "target lexical")} on {index}. Set ES_URL and ES_API_KEY, then: judy improve --run"
		);
	}

	/// <summary>Converts TREC topics and qrels into a judgement set.</summary>
	public int ImportTrec(string topicsPath, string qrelsPath, string? outputPath, string? name, int k) =>
		GuardSync(() =>
		{
			var set = TrecFormats.ToSet(
				name ?? Path.GetFileNameWithoutExtension(qrelsPath),
				File.ReadAllText(Resolve(topicsPath)),
				File.ReadAllText(Resolve(qrelsPath)),
				k
			);
			var path = Resolve(outputPath ?? (Importers.FileStem(set.Name) + ".judgements.yaml"));
			Write(path, set.ToYaml());
			output.WriteLine($"{Relative(path)}: {set.Queries.Count} queries");
			return ExitCode.Ok;
		});

	/// <summary>Writes a set's topics and qrels in TREC format.</summary>
	public int ExportTrec(string setPath, string? outputDirectory) =>
		GuardSync(() =>
		{
			var set = JudgementSet.Load(Resolve(setPath));
			var dir = Resolve(outputDirectory ?? ".");
			Directory.CreateDirectory(dir);
			var stem = StemOf(setPath);
			Write(Path.Combine(dir, stem + ".topics"), TrecFormats.WriteTopics(set));
			Write(Path.Combine(dir, stem + ".qrels"), TrecFormats.WriteQrels(set));
			output.WriteLine($"wrote {stem}.topics and {stem}.qrels");
			return ExitCode.Ok;
		});

	/// <summary>Writes the run behind a results file in trec_eval's format, to check judy's numbers or feed other tools.</summary>
	public int ExportRun(string resultsPath, string? outputPath) =>
		GuardSync(() =>
		{
			var data = ResultsData.Load(Resolve(resultsPath));
			var path = Resolve(outputPath ?? (StemOf(resultsPath) + ".run"));
			Write(path, TrecFormats.WriteRun(data, "judy"));
			output.WriteLine($"wrote {Relative(path)}");
			return ExitCode.Ok;
		});

	/// <summary>Sorts the queries that miss into buckets and says which command to run next. Sends no model call.</summary>
	public async Task<int> TriageAsync(
		string setPath,
		string targetSpec,
		string? configPath,
		string format,
		int maxListed,
		int concurrency,
		CancellationToken cancellationToken
	) =>
		await Guard(async () =>
		{
			CheckFormat(format);
			var (config, set, cache) = Load(setPath, configPath);
			var executed = await ExecuteAsync(config, set, cache, targetSpec, "all", null, concurrency, cancellationToken, false).ConfigureAwait(false);
			var result = Triage.Classify(executed.Card, set);
			var resultsPath = Path.Combine(
				Path.GetDirectoryName(Path.GetFullPath(Path.Combine(currentDirectory, setPath)))!,
				StemOf(setPath) + "." + Sanitize(targetSpec) + ".results.yaml"
			);
			var context = new TriageContext(setPath, targetSpec, configPath, Relative(resultsPath), set.Name);
			output.Write(format == "json" ? TriageReport.Json(result, context).ToJsonString(Indented) + "\n" : TriageReport.Text(result, context, maxListed));
			return executed.Data.Errors > 0 ? ExitCode.Io : ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// Runs every judgement set in a folder against the targets that apply to it and prints one matrix with health lines. Sends no model call.
	/// </summary>
	public async Task<int> StatusAsync(
		string? directory,
		string[]? targets,
		string? configPath,
		string metric,
		string format,
		int concurrency,
		CancellationToken cancellationToken
	) =>
		await Guard(async () =>
		{
			CheckFormat(format);
			var configFile = Resolve(configPath ?? "judy.yaml");
			if (!File.Exists(configFile))
				throw new FormatException($"No configuration at {Relative(configFile)}. Create one (see the README) or pass --config.");
			var config = JudyConfig.Load(configFile);
			var folder = Resolve(directory ?? Path.GetDirectoryName(configFile)!);
			if (!Directory.Exists(folder))
				throw new FormatException($"No folder at {Relative(folder)}.");
			var setFiles = Directory.GetFiles(folder, "*.judgements.yaml").Order(StringComparer.Ordinal).ToList();
			if (setFiles.Count == 0)
				throw new FormatException($"No *.judgements.yaml in {Relative(folder)}.");

			var cells = (await RunCellsAsync(config, setFiles, targets, concurrency, cancellationToken).ConfigureAwait(false)).Select(c => c.Cell).ToList();

			output.Write(
				format == "json" ? StatusReport.Json(cells, metric, configPath).ToJsonString(Indented) + "\n" : StatusReport.Text(cells, metric, configPath)
			);
			return cells.Any(c => c.Error is not null) ? ExitCode.Io : ExitCode.Ok;
		}).ConfigureAwait(false);

	private sealed record CellRun(StatusCell Cell, ResultsData? Data);

	/// <summary>Runs every set file against the targets that apply to it. A set or a target that fails becomes an error cell.</summary>
	private async Task<List<CellRun>> RunCellsAsync(
		JudyConfig config,
		IReadOnlyList<string> setFiles,
		string[]? targets,
		int concurrency,
		CancellationToken cancellationToken
	)
	{
		var cells = new List<CellRun>();
		foreach (var file in setFiles)
		{
			var setPath = Relative(file);
			JudgementSet set;
			JudgeCache cache;
			try
			{
				set = JudgementSet.Load(file);
				cache = JudgeCache.Load(JudgeCache.PathFor(file));
			}
			catch (Exception e) when (e is FormatException or IOException)
			{
				cells.Add(new CellRun(new StatusCell(Path.GetFileName(file), setPath, "-", 0, new Dictionary<string, double>(), null, 0, 0, e.Message), null));
				continue;
			}

			var pending = cache.Entries.Count(e => cache.Current(e.QueryId, e.DocId) == e && e.Status == LabelStatus.Pending);
			foreach (var spec in TargetsFor(config, set, targets))
			{
				var name = spec.Split(':')[0];
				try
				{
					var executed = await ExecuteAsync(config, set, cache, spec, "all", null, concurrency, cancellationToken).ConfigureAwait(false);
					var cell = new StatusCell(
						set.Name,
						setPath,
						spec,
						set.Queries.Count,
						executed.Card.Overall.Means,
						Triage.Classify(executed.Card, set),
						pending,
						executed.Card.Evaluate(set, name).Count(g => !g.Passed),
						null
					);
					cells.Add(new CellRun(cell, executed.Data));
				}
				catch (Exception e) when (e is not OperationCanceledException)
				{
					cells.Add(
						new CellRun(
							new StatusCell(set.Name, setPath, spec, set.Queries.Count, new Dictionary<string, double>(), null, pending, 0, e.Message),
							null
						)
					);
				}
			}
		}

		return cells;
	}

	/// <summary>
	/// One way to try a change: start records every set on every target, check runs them again and pairs each query with itself,
	/// adopt keeps the change as the new baseline and reject drops it. Both write the journal. Sends no model call.
	/// </summary>
	public async Task<int> ExperimentAsync(
		string action,
		string? title,
		string? note,
		string? directory,
		string[]? targets,
		string? configPath,
		string metric,
		int concurrency,
		CancellationToken cancellationToken
	) =>
		await Guard(async () =>
		{
			var configFile = Resolve(configPath ?? "judy.yaml");
			if (!File.Exists(configFile))
				throw new FormatException($"No configuration at {Relative(configFile)}. Create one (see the README) or pass --config.");
			var config = JudyConfig.Load(configFile);
			var folder = Resolve(directory ?? Path.GetDirectoryName(configFile)!);
			var state = Path.Combine(folder, ".judy", "experiment");
			var statePath = Path.Combine(state, "experiment.json");
			var journal = Path.Combine(folder, ".judy", "journal.md");
			var common = (directory is null ? "" : " " + ShellWords.Quote(directory)) + ConfigArgument(configPath);

			switch (action)
			{
				case "start":
					{
						if (string.IsNullOrWhiteSpace(title))
							throw new FormatException("experiment start needs a title: judy experiment start \"what you are about to change\".");
						if (File.Exists(statePath))
							throw new InvalidOperationException(
								$"An experiment is already running ({Relative(statePath)}). Finish it with judy experiment adopt or reject{common}."
							);
						var cells = await RunCellsAsync(config, SetFiles(folder), targets, concurrency, cancellationToken).ConfigureAwait(false);
						var failed = cells.Where(c => c.Data is null).ToList();
						if (failed.Count > 0)
							throw new InvalidOperationException(
								$"{failed.Count} cells did not run, so there is no baseline to compare with: {failed[0].Cell.Set} on {failed[0].Cell.Target}: {failed[0].Cell.Error}"
							);
						var baseline = Path.Combine(state, "baseline");
						Directory.CreateDirectory(baseline);
						var index = new JsonArray();
						foreach (var c in cells)
						{
							var file = CellFile(c.Cell);
							Write(Path.Combine(baseline, file), c.Data!.ToYaml());
							index.Add(
								(JsonNode)new JsonObject
								{
									["set"] = c.Cell.Set,
									["set_path"] = c.Cell.SetPath,
									["target"] = c.Cell.Target,
									["file"] = file,
									["gates_failed"] = c.Cell.GatesFailed,
								}
							);
						}

						Write(
							statePath,
							new JsonObject
							{
								["title"] = title,
								["started"] = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
								["metric"] = metric,
								["cells"] = index,
							}.ToJsonString(Indented)
						);
						output.WriteLine($"experiment started: {title}. Recorded {cells.Count} cells as the baseline in {Relative(state)}.");
						Next("change the search, then judy experiment check" + common);
						return ExitCode.Ok;
					}
				case "check":
					{
						var (name, changes, candidateCells) = await CheckAsync(
							config,
							folder,
							state,
							statePath,
							targets,
							concurrency,
							cancellationToken
						).ConfigureAwait(false);
						var text = ExperimentReport.Text(name.Title, name.Metric, changes, configPath);
						output.Write(text);
						Write(Path.Combine(state, "check.txt"), text);
						_ = candidateCells;
						return ExperimentReport.Problems(changes).Count == 0 ? ExitCode.Ok : ExitCode.Failed;
					}
				case "adopt" or "reject":
					{
						if (!File.Exists(statePath))
							throw new InvalidOperationException($"No experiment is running. Start one with judy experiment start \"title\"{common}.");
						var info = JsonNode.Parse(File.ReadAllText(statePath))!;
						var experimentTitle = info["title"]!.GetValue<string>();
						var checkPath = Path.Combine(state, "check.txt");
						if (action == "adopt" && !File.Exists(checkPath))
							throw new InvalidOperationException($"Run judy experiment check{common} first: adopt needs evidence.");
						var evidence = File.Exists(checkPath) ? File.ReadAllText(checkPath) : "(rejected before a check was run)";
						if (action == "adopt")
						{
							foreach (var cell in info["cells"]!.AsArray())
							{
								var candidate = Path.Combine(state, "candidate", cell!["file"]!.GetValue<string>());
								if (!File.Exists(candidate))
									continue;
								var setFile = Resolve(cell["set_path"]!.GetValue<string>());
								Write(
									Path.Combine(
										Path.GetDirectoryName(setFile)!,
										StemOf(setFile) + "." + Sanitize(cell["target"]!.GetValue<string>()) + ".results.yaml"
									),
									File.ReadAllText(candidate)
								);
							}
						}

						Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
						var entry = ExperimentReport.JournalEntry(
							DateTimeOffset.UtcNow,
							action == "adopt" ? "adopted" : "rejected",
							experimentTitle,
							note,
							evidence
						);
						File.AppendAllText(journal, entry, new UTF8Encoding(false));
						Directory.Delete(state, true);
						output.WriteLine(
							action == "adopt"
								? $"adopted: {experimentTitle}. The candidate results are the new baselines, and {Relative(journal)} has the entry."
								: $"rejected: {experimentTitle}. {Relative(journal)} has the entry, so nobody tries it again without seeing why it failed."
						);
						return ExitCode.Ok;
					}
				default:
					throw new FormatException("The action must be start, check, adopt or reject.");
			}
		}).ConfigureAwait(false);

	/// <summary>
	/// Runs every set on every target, keeps the misses that are real (not retrieved or ranked low) and groups them by cause and by
	/// how the query is written, the costliest first. Sends no model call.
	/// </summary>
	public async Task<int> IssuesAsync(
		string? directory,
		string[]? targets,
		string? configPath,
		string format,
		int maxIssues,
		int concurrency,
		CancellationToken cancellationToken
	) =>
		await Guard(async () =>
		{
			CheckFormat(format);
			var configFile = Resolve(configPath ?? "judy.yaml");
			if (!File.Exists(configFile))
				throw new FormatException($"No configuration at {Relative(configFile)}. Create one (see the README) or pass --config.");
			var config = JudyConfig.Load(configFile);
			var folder = Resolve(directory ?? Path.GetDirectoryName(configFile)!);
			var cells = await RunCellsAsync(config, SetFiles(folder), targets, concurrency, cancellationToken).ConfigureAwait(false);
			var misses = cells
				.Where(c => c.Cell.Triage is not null)
				.SelectMany(c => c.Cell.Triage!.Misses.Select(m => new Miss(c.Cell.Set, c.Cell.SetPath, c.Cell.Target, m)))
				.ToList();
			var issues = IssuesReport.Group(misses);
			var notReal = misses.Count(m => m.Query.Kind is MissKind.Stale or MissKind.Pending or MissKind.UnjudgedAbove);
			output.Write(
				format == "json"
					? IssuesReport.Json(issues, notReal, configPath).ToJsonString(Indented) + "\n"
					: IssuesReport.Text(issues, notReal, configPath, maxIssues)
			);
			var failed = cells.Count(c => c.Cell.Error is not null);
			if (failed > 0)
				error.WriteLine($"{failed} cells did not run and are not in the issues. judy status shows which.");
			return failed > 0 ? ExitCode.Io : ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// Tries the values a target declares for each knob, one knob at a time, on the training queries, and checks the best on queries it
	/// did not use. Sends no model call and changes nothing.
	/// </summary>
	public async Task<int> TuneAsync(
		string setPath,
		string targetSpec,
		string? configPath,
		string[]? knobNames,
		double holdout,
		string? metric,
		int concurrency,
		CancellationToken cancellationToken,
		bool schema = false,
		bool dryRun = false,
		bool apply = false,
		int settleSeconds = 180
	) =>
		await Guard(async () =>
		{
			var (config, set, cache) = Load(setPath, configPath);
			var declared = config.Target(targetSpec);
			if (schema)
				return await TuneSchemaAsync(
					config,
					set,
					cache,
					declared,
					targetSpec,
					knobNames,
					holdout,
					metric,
					concurrency,
					dryRun,
					apply,
					settleSeconds,
					cancellationToken
				).ConfigureAwait(false);
			if (dryRun || apply)
				throw new FormatException("--dry-run and --apply belong to --schema.");
			if (declared.Knobs.Count == 0)
				throw new FormatException(
					$"Target '{declared.Name}' declares no knobs. Under the target in {Relative(Resolve(configPath ?? "judy.yaml"))} add knobs: {{name: [value, value]}} with the parameters the builder reads and the values worth trying."
				);
			var chosen = knobNames is { Length: > 0 } ? knobNames : [.. declared.Knobs.Keys];
			foreach (var knob in chosen)
			{
				if (!declared.Knobs.ContainsKey(knob))
					throw new FormatException($"Target '{declared.Name}' declares no knob '{knob}'. It declares: {string.Join(", ", declared.Knobs.Keys)}.");
			}

			var (train, held) = HoldoutSplit.Split(set.Queries.Select(q => q.Id), holdout);
			var current = new Dictionary<string, string>(declared.Params);
			var baseName = targetSpec.Split(':')[0];

			string SpecWith(IReadOnlyDictionary<string, string> values) => baseName + ":" + string.Join(",", values.Select(p => p.Key + "=" + p.Value));

			var baseline = await ExecuteAsync(
				config,
				set,
				cache,
				current.Count == 0 ? baseName : SpecWith(current),
				"all",
				null,
				concurrency,
				cancellationToken
			).ConfigureAwait(false);
			if (baseline.Data.Errors > 0)
				throw new InvalidOperationException($"The baseline run had {baseline.Data.Errors} errors; fix them before tuning.");
			var name = metric ?? DefaultMetric(baseline.Data);
			output.WriteLine(
				$"{name} on {declared.Name}: {baseline.Data.Scorecard.GetValueOrDefault(name):0.000}; {train.Count} training queries, {held.Count} held out"
			);
			var changes = new List<string>();
			foreach (var knob in chosen)
			{
				output.WriteLine();
				output.WriteLine($"{knob} (now {(current.TryGetValue(knob, out var now) ? now : "the builder's default")})");
				output.WriteLine($"  {"value",-14} {"train",-22} {"holdout",-22} verdict");
				string? best = null;
				double bestDelta = 0;
				foreach (var value in declared.Knobs[knob])
				{
					if (current.TryGetValue(knob, out var existing) && existing == value)
						continue;
					var candidate = new Dictionary<string, string>(current) { [knob] = value };
					var run = await ExecuteAsync(config, set, cache, SpecWith(candidate), "all", null, concurrency, cancellationToken).ConfigureAwait(false);
					if (run.Data.Errors > 0)
					{
						output.WriteLine($"  {value,-14} failed: {run.Data.Errors} queries errored");
						continue;
					}

					var onTrain = Comparison.Compute(baseline.Data.Only(train), run.Data.Only(train), name);
					var onHeld = held.Count == 0 ? null : Comparison.Compute(baseline.Data.Only(held), run.Data.Only(held), name);
					var verdict = Verdict(onTrain, onHeld);
					// a gain the paired test cannot tell from noise is shown, and not taken: with dozens of values over many knobs, some win by luck
					var noise = verdict == "better on both" && onTrain.PValue is not < TuneSignificance;
					output.WriteLine(
						$"  {value,-14} {Describe(onTrain),-22} {(onHeld is null ? "-" : Describe(onHeld)),-22} {(noise ? "better on both, but could be noise" : verdict)}"
					);
					if (verdict == "better on both" && !noise && onTrain.MeanDelta > bestDelta)
					{
						best = value;
						bestDelta = onTrain.MeanDelta;
					}
				}

				if (best is null)
				{
					output.WriteLine($"  keep {knob}: no value is clearly better on both the training and the held-out queries.");
					continue;
				}

				current[knob] = best;
				changes.Add($"{knob}: {best}");
				output.WriteLine($"  take {knob} = {best}");
				baseline = await ExecuteAsync(config, set, cache, SpecWith(current), "all", null, concurrency, cancellationToken).ConfigureAwait(false);
			}

			output.WriteLine();
			if (changes.Count == 0)
			{
				output.WriteLine("Nothing to change: no knob has a value that is clearly better on both.");
				Next("the declared values may not cover the cause. judy diagnose shows what decides the order, or declare other values.");
				return ExitCode.Ok;
			}

			output.WriteLine("Nothing was changed. The values that held on the held-out queries, as parameters of the target:");
			foreach (var change in changes)
				output.WriteLine("  " + change);
			Next(
				"these are proposals for this set only. judy experiment start, apply them in the target's params (or the code), then judy experiment check to see every set."
			);
			return ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// Tunes index settings on copies of the data: for each value it branches the index, changes the setting on the branch, scores the
	/// judgement set against the branch and deletes it. The live index changes only with <paramref name="apply"/>.
	/// </summary>
	private async Task<int> TuneSchemaAsync(
		JudyConfig config,
		JudgementSet set,
		JudgeCache cache,
		TargetConfig declared,
		string targetSpec,
		string[]? knobNames,
		double holdout,
		string? metric,
		int concurrency,
		bool dryRun,
		bool apply,
		int settleSeconds,
		CancellationToken cancellationToken
	)
	{
		if (declared.SchemaKnobs.Count == 0)
			throw new FormatException(
				$"Target '{declared.Name}' declares no schema_knobs. Under the target in the configuration add schema_knobs: {{attribute.setting: [value, value]}}, for example product_name.stemming: [true, false]."
			);
		var chosen = knobNames is { Length: > 0 } ? knobNames : [.. declared.SchemaKnobs.Keys];
		foreach (var knob in chosen)
		{
			if (!declared.SchemaKnobs.ContainsKey(knob))
				throw new FormatException(
					$"Target '{declared.Name}' declares no schema knob '{knob}'. It declares: {string.Join(", ", declared.SchemaKnobs.Keys)}."
				);
		}

		await using var source = _createTarget(config, config.Target(targetSpec.Split(':')[0]));
		if (source is not ISchemaTunable tunable)
			throw new FormatException($"Target '{declared.Name}' ({declared.Kind}) cannot try index settings on a copy. Only tpuf targets can.");
		var current = await tunable.CurrentSettingsAsync(chosen, cancellationToken).ConfigureAwait(false);
		var candidates = chosen.Sum(k => declared.SchemaKnobs[k].Count(v => !SameSetting(current[k], v)));

		if (dryRun)
		{
			output.WriteLine($"Dry run: nothing is created. {candidates} branches would be made, one per value, in sequence.");
			foreach (var knob in chosen)
				output.WriteLine(
					$"  {knob} (now {current[knob]}): would try {string.Join(", ", declared.SchemaKnobs[knob].Where(v => !SameSetting(current[knob], v)))}"
				);
			output.WriteLine(tunable.BranchNote);
			output.WriteLine($"Each branch takes seconds to minutes to rebuild its index; judy waits up to {settleSeconds}s for it.");
			Next("run it without --dry-run. --apply also writes the values that held on the held-out queries to the live index.");
			return ExitCode.Ok;
		}

		var (train, held) = HoldoutSplit.Split(set.Queries.Select(q => q.Id), holdout);
		var probes = set.Queries.Take(3).Select(q => new SearchRequest(q.Q, 10, declared.Params, q.Id)).ToList();
		var timeout = TimeSpan.FromSeconds(settleSeconds);
		var baseline = await ExecuteOnAsync(config, set, cache, source, declared.Params, "all", null, concurrency, cancellationToken).ConfigureAwait(false);
		if (baseline.Data.Errors > 0)
			throw new InvalidOperationException($"The baseline run had {baseline.Data.Errors} errors; fix them before tuning.");
		var name = metric ?? DefaultMetric(baseline.Data);
		output.WriteLine(
			$"{name} on {declared.Name}: {baseline.Data.Scorecard.GetValueOrDefault(name):0.000}; {train.Count} training queries, {held.Count} held out"
		);
		output.WriteLine($"Each value is scored on a branch of the index: {declared.Name}'s live index is not changed.");
		var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var knob in chosen)
		{
			output.WriteLine();
			output.WriteLine($"{knob} (now {current[knob]})");
			output.WriteLine($"  {"value",-14} {"train",-22} {"holdout",-22} verdict");
			string? best = null;
			Executed? bestRun = null;
			double bestDelta = 0;
			foreach (var value in declared.SchemaKnobs[knob])
			{
				if (SameSetting(current[knob], value))
					continue;
				var settings = new Dictionary<string, string>(accepted, StringComparer.Ordinal) { [knob] = value };
				Executed run;
				string? note;
				await using (var branch = await tunable.BranchWithAsync(settings, probes, timeout, cancellationToken).ConfigureAwait(false))
				{
					note = branch.Note;
					run = await ExecuteOnAsync(config, set, cache, branch.Target, declared.Params, "all", null, concurrency, cancellationToken).ConfigureAwait(
						false
					);
				}

				if (run.Data.Errors > 0)
				{
					output.WriteLine($"  {value,-14} failed: {run.Data.Errors} queries errored");
					continue;
				}

				var onTrain = Comparison.Compute(baseline.Data.Only(train), run.Data.Only(train), name);
				var onHeld = held.Count == 0 ? null : Comparison.Compute(baseline.Data.Only(held), run.Data.Only(held), name);
				var verdict = Verdict(onTrain, onHeld);
				var noise = verdict == "better on both" && onTrain.PValue is not < TuneSignificance;
				output.WriteLine(
					$"  {value,-14} {Describe(onTrain),-22} {(onHeld is null ? "-" : Describe(onHeld)),-22} {(noise ? "better on both, but could be noise" : verdict)}"
				);
				if (note is not null)
					output.WriteLine($"  {"",-14} note: {note}");
				if (verdict == "better on both" && !noise && note is null && onTrain.MeanDelta > bestDelta)
				{
					best = value;
					bestRun = run;
					bestDelta = onTrain.MeanDelta;
				}
			}

			if (best is null || bestRun is null)
			{
				output.WriteLine($"  keep {knob}: no value is clearly better on both the training and the held-out queries.");
				continue;
			}

			accepted[knob] = best;
			baseline = bestRun;
			output.WriteLine($"  take {knob} = {best}");
		}

		output.WriteLine();
		if (accepted.Count == 0)
		{
			output.WriteLine("Nothing to change: no setting has a value that is clearly better on both.");
			Next("the declared values may not cover the cause. judy diagnose shows what decides the order, or declare other values.");
			return ExitCode.Ok;
		}

		if (!apply)
		{
			output.WriteLine("Nothing was changed on the live index. The settings that held on the held-out queries:");
			foreach (var (key, value) in accepted)
				output.WriteLine($"  {key}: {value}");
			Next("these are proposals for this set only. Run again with --apply to write them to the live index, which then rebuilds in the background.");
			return ExitCode.Ok;
		}

		await tunable.ApplyAsync(accepted, cancellationToken).ConfigureAwait(false);
		output.WriteLine("Applied to the live index:");
		foreach (var (key, value) in accepted)
			output.WriteLine($"  {key}: {value}");
		output.WriteLine(
			"The index rebuilds in the background. Until it finishes, searches still use the old settings, and Turbopuffer's index status says up-to-date throughout."
		);
		Next("judy run on the same target after a few minutes, and judy experiment check to compare.");
		return ExitCode.Ok;
	}

	/// <summary>Whether two setting values are the same, numbers as numbers.</summary>
	private static bool SameSetting(string a, string b) =>
		double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.TryParse(
			b,
			NumberStyles.Float,
			CultureInfo.InvariantCulture,
			out var y
		) ? x == y : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

	private static readonly string[] ScoreMetrics = ["success@1", "ndcg@10"];

	/// <summary>
	/// Reads the state of every set and target and prints the steps an expert would take, in order, with what each costs. It runs
	/// searches to know the state, runs none of the steps and calls no model.
	/// </summary>
	public async Task<int> ImproveAsync(
		string? directory,
		string[]? targets,
		string? configPath,
		string format,
		int concurrency,
		CancellationToken cancellationToken,
		bool run = false
	) =>
		await Guard(async () =>
		{
			CheckFormat(format);
			if (run && format == "json")
				throw new FormatException("--run prints text: use --format text.");
			var configFile = Resolve(configPath ?? "judy.yaml");
			if (!File.Exists(configFile))
				throw new FormatException($"No configuration at {Relative(configFile)}. Create one (see the README) or pass --config.");
			var config = JudyConfig.Load(configFile);
			var folder = Resolve(directory ?? Path.GetDirectoryName(configFile)!);
			if (Directory.Exists(folder) && Directory.GetFiles(folder, "*.judgements.yaml").Length == 0)
			{
				// nothing to run: say what to do instead of failing, as the first step of a plan
				List<PlanStep> first =
				[
					new PlanStep(
						"judy guide" + (directory is null ? "" : " " + ShellWords.Quote(directory)),
						"there is no judgement set yet. The guide asks where your first queries come from and writes the set. Without it: judy synthesize --index NAME --dry-run, judy import queries LOG --name SET, or judy add",
						StepCost.Person
					),
				];
				output.Write(format == "json" ? ImprovePlan.Json(first).ToJsonString(Indented) + "\n" : ImprovePlan.Text(first));
				return ExitCode.Ok;
			}

			var cells = (await RunCellsAsync(config, SetFiles(folder), targets, concurrency, cancellationToken).ConfigureAwait(false)).Select(
				c => c.Cell
			).ToList();
			var knobs = config.Targets.Values.Where(t => t.Knobs.Count > 0).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
			var steps = ImprovePlan.Build(cells, knobs, directory, configPath);
			if (run)
				foreach (var cell in cells.Where(c => c.Error is null && c.Metrics.Count > 0))
				{
					var score = string.Join(
						", ",
						ScoreMetrics.Where(cell.Metrics.ContainsKey).Select(m => string.Create(CultureInfo.InvariantCulture, $"{m} {cell.Metrics[m]:0.000}"))
					);
					if (score.Length > 0)
						output.WriteLine($"score: {cell.Set} on {cell.Target}: {score} ({cell.Queries} queries)");
				}

			output.Write(format == "json" ? ImprovePlan.Json(steps).ToJsonString(Indented) + "\n" : ImprovePlan.Text(steps));
			var code = cells.Any(c => c.Error is not null) ? ExitCode.Io : ExitCode.Ok;
			return run ? await RunStepsAsync(steps, code, cancellationToken).ConfigureAwait(false) : code;
		}).ConfigureAwait(false);

	/// <summary>Runs the free steps at the start of the plan, in order, and stops at the first one that fails or is not free.</summary>
	private async Task<int> RunStepsAsync(IReadOnlyList<PlanStep> steps, int planCode, CancellationToken cancellationToken)
	{
		var runnable = ImprovePlan.Runnable(steps);
		output.WriteLine();
		if (runnable.Count == 0)
		{
			output.WriteLine("--run: step 1 is not free (it spends money, needs a person, or has a placeholder), so nothing ran.");
			return planCode;
		}

		var n = 0;
		foreach (var step in runnable)
		{
			n++;
			output.WriteLine($"--run step {n}: {step.Command}");
			var code = await _runStep([.. ShellWords.Split(step.Command).Skip(1)], cancellationToken).ConfigureAwait(false);
			// 1 is a result (a gate or a comparison failed: the step ran and measured), not a failure to run it
			if (code is ExitCode.Failed)
				output.WriteLine($"--run step {n} exited with code 1: a gate or a comparison failed. That is its finding, so the run goes on.");
			else if (code != ExitCode.Ok)
			{
				output.WriteLine($"--run stopped: step {n} exited with code {code}.");
				return code;
			}
		}

		if (runnable.Count < steps.Count)
		{
			var next = steps[runnable.Count];
			var kind = next.Cost switch
			{
				StepCost.Model => "spends model calls",
				StepCost.Person => "needs a person",
				_ => "has a placeholder to fill in"
			};
			output.WriteLine($"--run ran {runnable.Count} free steps and stopped before step {runnable.Count + 1}, which {kind}: {next.Command}");
		}

		Next("run judy improve again: the plan is rebuilt from the new state.");
		return planCode;
	}

	/// <summary>Runs judy again as a child process, with this process's output, and returns its exit code.</summary>
	private static async Task<int> RunSelfAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
	{
		var exe = Environment.ProcessPath ?? throw new InvalidOperationException("judy cannot find its own executable.");
		var info = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
		// started as `dotnet judy.dll`: the child needs the dll as its first argument
		if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
			info.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
		foreach (var argument in arguments)
			info.ArgumentList.Add(argument);
		using var process = System.Diagnostics.Process.Start(info) ?? throw new InvalidOperationException("The step could not be started.");
		await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
		return process.ExitCode;
	}

	/// <summary>
	/// Reads an index's mapping and writes a starter judy.yaml and query templates, with notes on what it assumed. The mapping comes from
	/// the cluster, or from a saved response of GET {index}/_mapping. Sends no model call.
	/// </summary>
	public async Task<int> InitAsync(
		string index,
		string? url,
		string? apiKey,
		string clusterName,
		string? mappingFile,
		string? directory,
		bool force,
		CancellationToken cancellationToken,
		string? queries = null,
		bool guided = false,
		string backend = BackendRegistry.Elasticsearch,
		string? region = null
	) =>
		await Guard(async () =>
		{
			if (BackendRegistry.Named(backend) is null)
				throw new FormatException($"--backend '{backend}' is not known; use one of {string.Join(", ", BackendRegistry.All.Select(b => b.Name))}.");
			var folder = Resolve(directory ?? ".");
			var configPath = Path.Combine(folder, "judy.yaml");
			if (queries is not null && !File.Exists(Resolve(queries)))
				throw new FormatException($"No query log at {Relative(Resolve(queries))}.");
			if (File.Exists(configPath) && !force)
				throw new InvalidOperationException($"{Relative(configPath)} exists. Pass --force to replace it, or choose another --directory.");
			var starter = backend == BackendRegistry.Turbopuffer
				? await ProposeTurbopufferAsync(index, url, apiKey, region, clusterName, mappingFile, cancellationToken).ConfigureAwait(false)
				: await ProposeElasticsearchAsync(index, url, apiKey, clusterName, mappingFile, cancellationToken).ConfigureAwait(false);
			Directory.CreateDirectory(folder);
			Write(configPath, starter.ConfigYaml);
			output.WriteLine($"wrote {Relative(configPath)}");
			foreach (var (name, text) in starter.Templates)
			{
				var file = Path.Combine(folder, name);
				Directory.CreateDirectory(Path.GetDirectoryName(file)!);
				Write(file, text);
				output.WriteLine($"wrote {Relative(file)}");
			}

			output.WriteLine();
			foreach (var note in starter.Notes)
				output.WriteLine("note: " + note);
			output.WriteLine();
			output.WriteLine(
				backend == BackendRegistry.Turbopuffer
					? "The region and key are written as env: references and read from the environment when judy runs; nothing secret is written."
					: "The url and key are written as env: references and read from the environment when judy runs; nothing secret is written."
			);
			var common = directory is null ? "" : " " + ShellWords.Quote(directory);
			if (queries is not null)
			{
				var setName = Importers.FileStem(index);
				var setPath = Path.Combine(folder, setName + ".judgements.yaml");
				var imported = ImportQueries(queries, setName, setPath, 200, 1, 10, force);
				if (imported != ExitCode.Ok)
					return imported;
				Next(
					$"set {(backend == BackendRegistry.Turbopuffer ? "TURBOPUFFER_REGION and TURBOPUFFER_API_KEY" : "ES_URL and ES_API_KEY")}, then run judy improve{common} --run. It scores the queries and says what to do first: they have no rated pages yet, so it starts with judy judge --dry-run."
				);
				return ExitCode.Ok;
			}

			// the guide chooses the judge and says what is next itself
			if (guided)
				return ExitCode.Ok;
			if (string.IsNullOrEmpty(environment("ANTHROPIC_API_KEY")))
				output.WriteLine(
					"note: judy.yaml names Anthropic as the judge, and ANTHROPIC_API_KEY is not set here. If your cluster serves a chat model through EIS, judy guide sets that up, or see docs/llm/providers.md."
				);
			Next(
				$"judy guide walks you through the rest. Or by hand, with targets but no queries and with a search log, run judy init again with --queries <log>, or judy import queries <log> --name <set>. Without one, judy synthesize --index {ShellWords.Quote(index)} --dry-run counts the model calls to write queries from a sample of your documents (it needs a judge: section in judy.yaml)."
			);
			return ExitCode.Ok;
		}).ConfigureAwait(false);

	private async Task<Starter> ProposeElasticsearchAsync(
		string index,
		string? url,
		string? apiKey,
		string clusterName,
		string? mappingFile,
		CancellationToken cancellationToken
	)
	{
		JsonNode mapping;
		if (mappingFile is not null)
			mapping = JsonNode.Parse(File.ReadAllText(Resolve(mappingFile))) ?? throw new FormatException($"{mappingFile} is empty.");
		else
		{
			using var client = new EsClient(
				ConfigValue.Require(url ?? "env:ES_URL", "--url"),
				ConfigValue.Resolve(apiKey ?? "env:ES_API_KEY", "--api-key"),
				null,
				null
			);
			var path = Uri.EscapeDataString(index).Replace("%2C", ",", StringComparison.Ordinal);
			mapping = await client.GetAsync($"/{path}/_mapping", cancellationToken).ConfigureAwait(false);
		}

		return StarterConfig.Propose(
			mapping,
			index,
			clusterName,
			url is { } u && u.StartsWith("env:", StringComparison.Ordinal) ? u : "env:ES_URL",
			apiKey is { } k && k.StartsWith("env:", StringComparison.Ordinal) ? k : "env:ES_API_KEY"
		);
	}

	/// <summary>Reads a Turbopuffer namespace's metadata (or a saved copy) and proposes a starter. The region and key stay as env: references in the file.</summary>
	private async Task<Starter> ProposeTurbopufferAsync(
		string ns,
		string? url,
		string? apiKey,
		string? region,
		string connectionName,
		string? metadataFile,
		CancellationToken cancellationToken
	)
	{
		JsonNode metadata;
		if (metadataFile is not null)
			metadata = JsonNode.Parse(File.ReadAllText(Resolve(metadataFile))) ?? throw new FormatException($"{metadataFile} is empty.");
		else
		{
			var baseUrl = url is not null
				? ConfigValue.Require(url, "--url")
				: TpufClient.BaseUrlFor(ConfigValue.Require(region ?? "env:TURBOPUFFER_REGION", "--region"));
			using var client = new TpufClient(baseUrl, ConfigValue.Require(apiKey ?? "env:TURBOPUFFER_API_KEY", "--api-key"));
			metadata = await client.MetadataAsync(ns, cancellationToken).ConfigureAwait(false);
		}

		var start = TpufStarter.Propose(
			metadata,
			ns,
			connectionName,
			region is { } r && r.StartsWith("env:", StringComparison.Ordinal) ? r : "env:TURBOPUFFER_REGION",
			apiKey is { } k && k.StartsWith("env:", StringComparison.Ordinal) ? k : "env:TURBOPUFFER_API_KEY"
		);
		return new Starter(start.ConfigYaml, start.Templates, start.Notes);
	}

	/// <summary>
	/// Turns a query log into a judgement set with the queries and no judgements, ready to be judged against the targets. Sends no model call.
	/// </summary>
	public int ImportQueries(string logPath, string name, string? outputPath, int max, long minCount, int k, bool force) =>
		GuardSync(() =>
		{
			var queries = QueryLog.Parse(File.ReadAllText(Resolve(logPath)), minCount, max);
			if (queries.Count == 0)
				throw new FormatException($"{logPath} has no queries (at least {minCount} searches each, up to {QueryLog.MaxLength} characters).");
			var path = Resolve(outputPath ?? (name + ".judgements.yaml"));
			if (File.Exists(path) && !force)
				throw new FormatException($"{Relative(path)} exists. Pass --force to replace it, or choose another --output.");
			var set = new JudgementSet
			{
				Name = name,
				K = k,
				Queries = [.. queries.Select((q, i) => new JudgedQuery { Id = $"l{i + 1}", Q = q.Text, Tags = ["from:log"] })],
			};
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			Write(path, set.ToYaml());
			output.WriteLine($"{Relative(path)}: {set.Queries.Count} queries, no judgements yet (most searched: \"{queries[0].Text}\", {queries[0].Count})");
			Next(
				$"the set knows no relevant pages, so nothing scores yet. Run judy judge {ShellWords.Quote(Relative(path))} --pool --dry-run to count the pages of all targets together (a page two targets return is rated once), then judy review {ShellWords.Quote(Relative(path))}."
			);
			return ExitCode.Ok;
		});

	/// <summary>
	/// Adds one query to a judgement set. With pages named (<paramref name="match"/>), it checks each id against the index first and
	/// writes the query with those pages rated 3. Without, it writes the query unrated, searches every target for it and lists the pooled
	/// results with each target's rank, so a person can pick the right page. Sends no model call.
	/// </summary>
	public async Task<int> AddAsync(
		string query,
		string setPath,
		string[]? match,
		string? id,
		string? configPath,
		string[]? targets,
		int pool,
		bool noCheck,
		CancellationToken cancellationToken,
		string? why = null,
		bool first = false,
		string[]? tags = null,
		bool create = false
	) =>
		await Guard(async () =>
		{
			if (first && (match is null || match.Length == 0))
				throw new FormatException("--first says a page must come first, so it needs --match.");
			var text = string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
			if (text.Length is 0 or > QueryLog.MaxLength)
				throw new FormatException($"A query is 1 to {QueryLog.MaxLength} characters.");
			var file = Resolve(setPath.EndsWith(".yaml", StringComparison.Ordinal) ? setPath : setPath + ".judgements.yaml");
			if (!File.Exists(file))
			{
				if (!create)
					throw new FormatException($"No set at {Relative(file)}. Add --create to start one.");
				var stem = Path.GetFileName(file);
				stem = stem.EndsWith(".judgements.yaml", StringComparison.Ordinal)
					? stem[..^".judgements.yaml".Length]
					: Path.GetFileNameWithoutExtension(stem);
				Write(file, new JudgementSet { Name = stem, K = 10, Queries = [] }.ToYaml());
				output.WriteLine($"{Relative(file)}: created, named {stem}");
			}

			var set = JudgementSet.Load(file);
			var configFile = Resolve(configPath ?? "judy.yaml");
			if (!File.Exists(configFile))
				throw new FormatException($"No configuration at {Relative(configFile)}. Create one (see the README) or pass --config.");
			var config = JudyConfig.Load(configFile);
			var ids = (match ?? []).Select(m => config.Normalizer.Normalize(m.Trim())).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal).ToList();
			var specs = TargetsFor(config, set, targets).ToList();

			// page known: the id must exist, or the query would only ever show up later as a stale one
			if (ids.Count > 0 && !noCheck)
			{
				IReadOnlyList<Hit>? found = null;
				foreach (var spec in specs)
				{
					await using var target = _createTarget(config, config.Target(spec));
					if (target is not IDocLookup lookup)
						continue;
					found = await lookup.LookupAsync(ids, cancellationToken).ConfigureAwait(false);
					break;
				}

				if (found is null)
					throw new FormatException(
						"None of the targets can look a page up by id, so the pages cannot be checked. Pass --no-check to add them anyway."
					);
				var present = found.Select(h => config.Normalizer.Normalize(h.Id)).ToHashSet(StringComparer.Ordinal);
				var missing = ids.Where(i => !present.Contains(i)).ToList();
				if (missing.Count > 0)
					throw new FormatException(
						$"Not in the index: {string.Join(", ", missing)}. Nothing was written. Check the id (the {config.Docs.Id} field), or pass --no-check."
					);
			}

			var added = new JudgedQuery
			{
				Id = id ?? text,
				Q = text,
				Intent = string.IsNullOrWhiteSpace(why) ? null : why.Trim(),
				RequiredRank = first ? 1 : null,
				Tags = tags ?? [],
				Ratings = [.. ids.Select(i => new KeyValuePair<string, int>(i, 3))],
			};
			// the query is already there with no rated page, as a first `add` without --match leaves it: --match now rates it
			var existing = set.Queries.FirstOrDefault(q => string.Equals(q.Q, text, StringComparison.OrdinalIgnoreCase) && q.Ratings.Count == 0);
			if (existing is not null && ids.Count == 0)
				throw new FormatException($"The set already has \"{text}\" with no rated page. Name the page with --match <id>, or run judy judge on it.");
			var updated = existing is not null
				? SetAppender.Rate(File.ReadAllText(file), existing.Id, ids, why, first ? 1 : null, tags)
				: SetAppender.Append(File.ReadAllText(file), added);
			Write(file, updated);
			output.WriteLine(
				$"{Relative(file)}: " + (existing is not null ? "rated" : "added") + $" \"{text}\"" +
					(ids.Count > 0 ? $" with {string.Join(", ", ids)} rated 3" : ", with no rated page yet") + (first ? ", which must be first" : "")
			);

			if (ids.Count > 0)
			{
				Next($"judy run {ShellWords.Quote(Relative(file))}{ConfigArgument(configPath)} shows where the page ranks.");
				return ExitCode.Ok;
			}

			// page unknown: what the targets return is the pool a person looks through
			var rows = new Dictionary<string, (Hit Hit, Dictionary<string, int> Ranks)>(StringComparer.Ordinal);
			foreach (var spec in specs)
			{
				await using var target = _createTarget(config, config.Target(spec));
				SearchOutcome outcome;
				try
				{
					outcome = await target.SearchAsync(new SearchRequest(text, pool, config.Target(spec).Params), cancellationToken).ConfigureAwait(false);
				}
				catch (Exception e) when (e is not OperationCanceledException)
				{
					error.WriteLine($"{spec}: the search failed: {e.Message}");
					continue;
				}

				for (var rank = 0; rank < outcome.Hits.Count; rank++)
				{
					var hit = outcome.Hits[rank];
					var key = config.Normalizer.Normalize(hit.Id);
					if (!rows.TryGetValue(key, out var row))
						rows[key] = row = (hit, []);
					row.Ranks[spec] = rank + 1;
				}
			}

			output.WriteLine();
			if (rows.Count == 0)
				output.WriteLine("No target returned a page, so there are no candidates.");
			else
			{
				output.WriteLine($"candidates (the top {pool} of each of {string.Join(", ", specs)}):");
				foreach (var (key, row) in rows.OrderBy(r => r.Value.Ranks.Min(x => x.Value)).ThenByDescending(r => r.Value.Ranks.Count))
					output.WriteLine($"  {key}  {row.Hit.Title ?? ""}  [{string.Join(" ", row.Ranks.Select(r => $"{r.Key}:#{r.Value}"))}]");
			}

			output.WriteLine();
			output.WriteLine(
				"This lists only what the targets return. A right page that none of them retrieves is not here: a semantic target or a larger --pool may find it."
			);
			Next(
				$"if one of these is right, run judy add {ShellWords.Quote(text)} --set {ShellWords.Quote(setPath)} --match <id> to rate it. Or have a model grade the pool: judy judge {ShellWords.Quote(Relative(file))} --pool --query {ShellWords.Quote(added.Id)} --dry-run, then judy review {ShellWords.Quote(Relative(file))} to approve the grades."
			);
			return ExitCode.Ok;
		}).ConfigureAwait(false);

	private static List<string> SetFiles(string folder)
	{
		var files = Directory.GetFiles(folder, "*.judgements.yaml").Order(StringComparer.Ordinal).ToList();
		return files.Count == 0 ? throw new FormatException($"No *.judgements.yaml in {folder}.") : files;
	}

	private static string CellFile(StatusCell cell) => Sanitize(cell.Set) + "." + Sanitize(cell.Target) + ".results.yaml";

	private async Task<((string Title, string Metric) Name, List<CellChange> Changes, List<CellRun> Candidate)> CheckAsync(
		JudyConfig config,
		string folder,
		string state,
		string statePath,
		string[]? targets,
		int concurrency,
		CancellationToken cancellationToken
	)
	{
		if (!File.Exists(statePath))
			throw new InvalidOperationException("No experiment is running. Start one with judy experiment start \"title\".");
		var info = JsonNode.Parse(File.ReadAllText(statePath))!;
		var title = info["title"]!.GetValue<string>();
		var metric = info["metric"]!.GetValue<string>();
		var recorded = info["cells"]!.AsArray();
		var candidates = await RunCellsAsync(
			config,
			SetFiles(folder),
			targets ?? [.. recorded.Select(c => c!["target"]!.GetValue<string>()).Distinct()],
			concurrency,
			cancellationToken
		).ConfigureAwait(false);
		var candidateDir = Path.Combine(state, "candidate");
		Directory.CreateDirectory(candidateDir);
		List<CellChange> changes = [];
		foreach (var cell in recorded)
		{
			var set = cell!["set"]!.GetValue<string>();
			var target = cell["target"]!.GetValue<string>();
			var after = candidates.FirstOrDefault(c => c.Cell.Set == set && c.Cell.Target == target);
			if (after?.Data is null)
			{
				changes.Add(new CellChange(set, target, null, after?.Cell.Error ?? "the cell did not run", false));
				continue;
			}

			var file = cell["file"]!.GetValue<string>();
			var candidatePath = Path.Combine(candidateDir, file);
			Write(candidatePath, after.Data.ToYaml());
			// both sides come from a file: the results file keeps four decimals, and a full-precision candidate would differ from its own baseline
			var before = ResultsData.Load(Path.Combine(state, "baseline", file));
			var candidate = ResultsData.Load(candidatePath);
			var brokeGate = cell["gates_failed"]!.GetValue<int>() == 0 && after.Cell.GatesFailed > 0;
			changes.Add(new CellChange(set, target, Comparison.Compute(before, candidate, metric), null, brokeGate));
		}

		return ((title, metric), changes, candidates);
	}

	/// <summary>The targets a set is run against: the ones named, else the ones its gates name, else every configured target.</summary>
	private static IEnumerable<string> TargetsFor(JudyConfig config, JudgementSet set, string[]? named)
	{
		if (named is { Length: > 0 })
			return named;
		var gated = set.Gates.Select(g => g.Target).Where(t => t != "*" && config.Targets.ContainsKey(t)).Distinct().ToList();
		return gated.Count > 0 ? gated : [.. config.Targets.Keys];
	}

	/// <summary>Has an LLM look at the queries that rank their relevant documents badly and say why. It sees the request.</summary>
	public async Task<int> DiagnoseAsync(
		string setPath,
		string targetSpec,
		string? configPath,
		string[]? queryIds,
		int maxQueries,
		string? metric,
		string? provider,
		string? model,
		string? outputDirectory,
		bool dryRun,
		int concurrency,
		CancellationToken cancellationToken,
		bool noIndexInfo = false
	) =>
		await Guard(async () =>
		{
			var (config, set, cache) = Load(setPath, configPath);
			var targetConfig = config.Target(targetSpec);
			await using var target = _createTarget(config, targetConfig);
			var executed = await ExecuteOnAsync(config, set, cache, target, targetConfig.Params, "all", null, concurrency, cancellationToken).ConfigureAwait(
				false
			);
			var name = metric ?? DefaultMetric(executed.Data);
			var only = queryIds is { Length: > 0 } ? queryIds.ToHashSet(StringComparer.Ordinal) : null;
			var failures = FailureSelector.Pick(executed.Card, set, config.Normalizer, name, maxQueries, only);
			if (failures.Count == 0)
			{
				output.WriteLine($"no query scores below 1 on {name}; nothing to diagnose");
				return ExitCode.Ok;
			}

			failures = await WithMissingDocsAsync(failures, target as IDocLookup, config.Normalizer, cancellationToken).ConfigureAwait(false);
			var context = new DiagnoseContext(
				set.Name,
				targetConfig.Name,
				targetConfig.Kind,
				Factories.TemplateOf(config, targetConfig),
				name,
				executed.Data.Scorecard.GetValueOrDefault(name),
				failures,
				await IndexInfoAsync(target, noIndexInfo, cancellationToken).ConfigureAwait(false)
			);
			if (dryRun)
			{
				output.WriteLine(
					$"would send {failures.Count} queries ({Diagnoser.BuildPrompt(context).Length} characters of prompt, which includes the request) to the model. Nothing was sent."
				);
				return ExitCode.Ok;
			}

			var chat = _createChat(config, provider, model, 8192);
			var text = await Diagnoser.RunAsync(chat, context, cancellationToken).ConfigureAwait(false);
			output.WriteLine(text);
			var directory = outputDirectory is null ? Path.GetDirectoryName(Path.GetFullPath(Resolve(setPath)))! : Resolve(outputDirectory);
			Directory.CreateDirectory(directory);
			var path = Path.Combine(directory, StemOf(setPath) + "." + Sanitize(targetSpec) + ".diagnosis.md");
			Write(path, text + "\n");
			error.WriteLine($"wrote {Relative(path)} (by {chat.Model})");
			Next(
				$"check each claim against the request and the code, change what holds, then judy compare {ShellWords.Quote(StemOf(setPath) + "." + Sanitize(targetSpec) + ".results.yaml")} {ShellWords.Quote(targetSpec)} --set {ShellWords.Quote(setPath)}{ConfigArgument(configPath)} (run judy run first to keep a baseline)."
			);
			return ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// Has an LLM propose variants of a dsl, esql or tpuf target's template, or of the template derived from a builder's request, runs each against the set and compares it with the
	/// current one. The model only sees queries outside the holdout, so the holdout shows whether a gain carries over.
	/// </summary>
	public async Task<int> SuggestAsync(
		string setPath,
		string targetSpec,
		string? configPath,
		int variants,
		int maxQueries,
		double holdout,
		string? metric,
		string? provider,
		string? model,
		string? outputDirectory,
		bool dryRun,
		int concurrency,
		CancellationToken cancellationToken,
		bool noIndexInfo = false,
		bool noJudge = false,
		int maxCalls = 200
	) =>
		await Guard(async () =>
		{
			var (config, set, cache) = Load(setPath, configPath);
			var targetConfig = config.Target(targetSpec);
			await using var target = _createTarget(config, targetConfig);
			var kind = targetConfig.Kind;
			string template;
			var variantConfig = targetConfig;
			if (kind == "builder")
			{
				// A builder has no template file: ask it for its request, and refuse unless that request is a faithful template.
				if (target is not BuilderTarget builder)
					throw new FormatException($"{targetConfig.Name} is a builder target but did not create a builder.");
				DerivedTemplate derived;
				try
				{
					derived = await builder.DeriveTemplateAsync(set.K, targetConfig.Params, cancellationToken).ConfigureAwait(false);
				}
				catch (InvalidOperationException e)
				{
					throw new FormatException(e.Message, e);
				}

				template = derived.Template;
				kind = "dsl";
				var settings = new YamlMap();
				foreach (var entry in targetConfig.Settings.Entries.Where(e => e.Key != "index"))
					settings.Add(entry.Key, entry.Value);
				settings.Add("index", YamlScalar.Of(derived.Index));
				variantConfig = targetConfig with { Kind = "dsl", Settings = settings };
				output.WriteLine($"derived a Query DSL template from the builder {targetConfig.Name}; it builds the same request for another query");
			}
			else
				template = Factories.TemplateOf(config, targetConfig) ??
					throw new FormatException($"suggest works on dsl, esql, tpuf and builder targets; {targetConfig.Name} is {targetConfig.Kind}.");
			var baseline = await ExecuteOnAsync(config, set, cache, target, targetConfig.Params, "all", null, concurrency, cancellationToken).ConfigureAwait(
				false
			);
			var name = metric ?? DefaultMetric(baseline.Data);
			var (train, held) = HoldoutSplit.Split(set.Queries.Select(q => q.Id), holdout);
			var failures = FailureSelector.Pick(baseline.Card, set, config.Normalizer, name, maxQueries, train);
			if (failures.Count == 0)
			{
				output.WriteLine($"no training query scores below 1 on {name}; nothing to improve");
				return ExitCode.Ok;
			}

			failures = await WithMissingDocsAsync(failures, target as IDocLookup, config.Normalizer, cancellationToken).ConfigureAwait(false);
			var indexInfo = await IndexInfoAsync(target, noIndexInfo, cancellationToken).ConfigureAwait(false);
			var prompt = Suggester.BuildPrompt(kind, template, name, baseline.Data.Scorecard.GetValueOrDefault(name), failures, variants, indexInfo);
			if (held.Count == 0)
				error.WriteLine("warning: fewer than 4 queries, so there is no holdout and any gain is measured on queries the model saw");
			if (dryRun)
			{
				output.WriteLine(
					$"would send {failures.Count} failing queries ({prompt.Length} characters, including the request) and run up to {variants} variants against {set.Queries.Count} queries. Nothing was sent."
				);
				return ExitCode.Ok;
			}

			var chat = _createChat(config, provider, model, 8192);
			var answer = await chat.CompleteAsync(Suggester.SystemPrompt(kind), prompt, cancellationToken).ConfigureAwait(false);
			var directory = outputDirectory is null ? Path.GetDirectoryName(Path.GetFullPath(Resolve(setPath)))! : Resolve(outputDirectory);
			Directory.CreateDirectory(directory);
			var stem = StemOf(setPath) + "." + Sanitize(targetSpec);
			IReadOnlyList<Variant> proposed;
			IReadOnlyList<string> rejected = [];
			try
			{
				proposed = Suggester.Parse(answer, kind, template, out rejected);
			}
			catch (SuggestFormatException first)
			{
				// a model now and then closes a bracket twice; one more ask is cheaper than a failed run
				error.WriteLine($"warning: the model's answer was not usable ({first.Message}). Asking once more.");
				SaveAnswer(directory, stem, answer);
				answer = await chat.CompleteAsync(Suggester.SystemPrompt(kind), prompt, cancellationToken).ConfigureAwait(false);
				try
				{
					proposed = Suggester.Parse(answer, kind, template, out rejected);
				}
				catch (SuggestFormatException e)
				{
					throw new InvalidOperationException($"{e.Message} Its answer is in {SaveAnswer(directory, stem, answer)}.", e);
				}
			}

			foreach (var why in rejected)
				error.WriteLine("dropped: " + why);
			if (proposed.Count == 0)
			{
				var saved = SaveAnswer(directory, stem, answer);
				throw new InvalidOperationException($"The model proposed no variant that could be run. Its answer is in {saved}.");
			}

			// every variant runs first. A variant that finds pages nobody judged would be marked down for them, so those pages are labelled before anything is compared.
			List<(Variant Variant, string File, Executed Run)> candidates = [];
			foreach (var variant in proposed.Take(variants))
			{
				var file = Path.Combine(directory, $"{stem}.{variant.Name}{(kind == "esql" ? ".esql" : ".json")}");
				Write(file, variant.Template + "\n");
				await using var candidate = _createVariant(config, variantConfig, targetConfig.Name + "+" + variant.Name, variant.Template);
				var run = await ExecuteOnAsync(config, set, cache, candidate, targetConfig.Params, "all", null, concurrency, cancellationToken).ConfigureAwait(
					false
				);
				candidates.Add((variant, file, run));
			}

			if (!noJudge && candidates.Any(c => c.Run.Data.Errors == 0))
			{
				var labelled = await LabelNewPagesAsync(
					config,
					set,
					setPath,
					cache,
					[baseline.Run, .. candidates.Where(c => c.Run.Data.Errors == 0).Select(c => c.Run.Run)],
					provider,
					model,
					maxCalls,
					concurrency,
					cancellationToken
				).ConfigureAwait(false);
				if (labelled > 0)
				{
					// score everything again, now that the new pages have labels
					baseline = await ExecuteOnAsync(
						config,
						set,
						cache,
						target,
						targetConfig.Params,
						"all",
						null,
						concurrency,
						cancellationToken
					).ConfigureAwait(false);
					for (var i = 0; i < candidates.Count; i++)
					{
						if (candidates[i].Run.Data.Errors > 0)
							continue;
						await using var again = _createVariant(
							config,
							variantConfig,
							targetConfig.Name + "+" + candidates[i].Variant.Name,
							candidates[i].Variant.Template
						);
						candidates[i] = candidates[i] with
						{
							Run = await ExecuteOnAsync(
								config,
								set,
								cache,
								again,
								targetConfig.Params,
								"all",
								null,
								concurrency,
								cancellationToken
							).ConfigureAwait(false),
						};
					}
				}
			}

			output.WriteLine(
				$"{name} on {targetConfig.Name}: {baseline.Data.Scorecard.GetValueOrDefault(name):0.000}; model {chat.Model} saw {failures.Count} of {train.Count} training queries; holdout {held.Count} queries"
			);
			output.WriteLine();
			var col = Math.Max(28, candidates.Max(c => c.Variant.Name.Length) + 2);
			output.WriteLine($"{"variant".PadRight(col)} {"train",-22} {"holdout",-22} verdict");
			foreach (var (variant, file, run) in candidates)
			{
				if (run.Data.Errors > 0)
				{
					output.WriteLine(
						$"{variant.Name.PadRight(col)} failed: {run.Data.Errors} queries errored, first: {run.Data.Items.First(i => i.Error is not null).Error}"
					);
					continue;
				}

				var onTrain = Comparison.Compute(baseline.Data.Only(train), run.Data.Only(train), name);
				var onHeld = held.Count == 0 ? null : Comparison.Compute(baseline.Data.Only(held), run.Data.Only(held), name);
				var verdict = Verdict(onTrain, onHeld);
				output.WriteLine($"{variant.Name.PadRight(col)} {Describe(onTrain),-22} {(onHeld is null ? "-" : Describe(onHeld)),-22} {verdict}");
				foreach (var line in Wrap(variant.Rationale, col + 1, col + 1))
					output.WriteLine(line);
				output.WriteLine($"{"".PadRight(col)} {Relative(file)}");
				output.WriteLine();
			}

			output.WriteLine();
			foreach (var line in Wrap(
				"Nothing was changed in your configuration. To adopt a variant, copy its file over the target's template and confirm with: judy compare <results> <results>.",
				0,
				0
			))
				output.WriteLine(line);
			Next(
				"a variant is a proposal. Make the change in the code that builds the request, then judy compare the baseline with the new run on every set, not only this one."
			);
			return ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// Has the judge label the pages the runs returned that nobody has judged, then saves the labels. A variant that finds a relevant page no one labelled
	/// would otherwise score that page as not relevant and look worse than the request it improves. Returns how many pages it labelled.
	/// </summary>
	private async Task<int> LabelNewPagesAsync(
		JudyConfig config,
		JudgementSet set,
		string setPath,
		JudgeCache cache,
		IReadOnlyList<RunResult> runs,
		string? provider,
		string? model,
		int maxCalls,
		int concurrency,
		CancellationToken cancellationToken
	)
	{
		var judge = _createJudge(config, provider, model);
		var report = await JudgeRunner.RunAsync(
			set,
			Pooling.Merge(runs),
			config.Normalizer,
			cache,
			judge,
			maxCalls,
			false,
			Math.Min(concurrency, 4),
			cancellationToken
		).ConfigureAwait(false);
		if (report.Planned == 0)
			return 0;
		cache.Save(JudgeCache.PathFor(set.SourcePath ?? setPath));
		output.WriteLine(
			$"{judge.Model} labelled {report.Labelled} of {report.Planned} pages the variants returned that no one had judged, so a variant is not marked down for finding them (--no-judge skips this)"
		);
		foreach (var failure in report.Failures)
			error.WriteLine("failed: " + failure);
		if (report.OverBudget > 0)
			output.WriteLine($"{report.OverBudget} queries were left unlabelled because --max-calls {maxCalls} was reached.");
		return report.Labelled;
	}

	/// <summary>A value is taken only when its gain on the training queries has a paired-test p below this.</summary>
	private const double TuneSignificance = 0.10;

	private static string DefaultMetric(ResultsData data) =>
		data.Scorecard.Keys.FirstOrDefault(m => m.StartsWith("ndcg@", StringComparison.Ordinal)) ?? data.Scorecard.Keys.FirstOrDefault() ??
			throw new FormatException("The run has no metrics.");

	private static string Describe(Comparison c) => $"{c.MeanDelta:+0.000;-0.000;0.000} ({c.Wins}w {c.Losses}l, p={c.PValue:0.00})";

	/// <summary>Says whether a variant's gain on the queries the model saw carries to the ones it did not.</summary>
	private static string Verdict(Comparison train, Comparison? held) =>
		held is null
			? train.MeanDelta > 1e-9 ? "better on seen queries only" : "no gain"
			: train.MeanDelta > 1e-9 && held.MeanDelta > 1e-9
				? "better on both"
				: train.MeanDelta > 1e-9 && held.MeanDelta >= -1e-9
					? "better on seen queries, flat on holdout"
					: train.MeanDelta > 1e-9 ? "likely overfit: worse on holdout" : held.MeanDelta > 1e-9 ? "better on holdout only" : "no gain";

	/// <summary>
	/// The index mapping and settings for the advisor prompt. A cluster that refuses the read (an API key without view_index_metadata)
	/// costs the advisor context, not the run, so it is a warning.
	/// </summary>
	private async Task<string?> IndexInfoAsync(ISearchTarget target, bool skip, CancellationToken cancellationToken)
	{
		if (skip || target is not IIndexInfo info)
			return null;
		try
		{
			var text = await info.DescribeIndexAsync(cancellationToken).ConfigureAwait(false);
			if (text is not null)
				error.WriteLine($"including the index mapping and settings ({text.Length} characters); --no-index-info leaves them out");
			return text;
		}
		catch (HttpRequestException e)
		{
			error.WriteLine($"warning: could not read the index mapping and settings, so the model will not see them: {e.Message}");
			return null;
		}
	}

	private static async Task<IReadOnlyList<FailedQuery>> WithMissingDocsAsync(
		IReadOnlyList<FailedQuery> failures,
		IDocLookup? lookup,
		IdNormalizer normalizer,
		CancellationToken cancellationToken
	)
	{
		if (lookup is null)
			return failures;
		var ids = failures.SelectMany(f => f.Missing.Select(m => m.Id)).Distinct(StringComparer.Ordinal).ToList();
		var found = (await lookup.LookupAsync(ids, cancellationToken).ConfigureAwait(false)).GroupBy(
			h => normalizer.Normalize(h.Id),
			StringComparer.Ordinal
		).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
		return [
			.. failures.Select(
				f =>
					f with
					{
						Missing =
						[
							.. f.Missing.Select(
								m => found.TryGetValue(normalizer.Normalize(m.Id), out var hit)
									? m with { Title = hit.Title, Snippet = FailureSelector.Clip(hit.Text), InIndex = true }
									: m with { InIndex = false }
							)
						],
					}
			)
		];
	}

	private sealed record Executed(ResultsData Data, RunResult Run, Scorecard Card);

	private async Task<Executed> ExecuteAsync(
		JudyConfig config,
		JudgementSet set,
		JudgeCache cache,
		string targetSpec,
		string labels,
		int? k,
		int concurrency,
		CancellationToken cancellationToken,
		bool partial = false
	)
	{
		var targetConfig = config.Target(targetSpec);
		await using var target = _createTarget(config, targetConfig);
		return await ExecuteOnAsync(config, set, cache, target, targetConfig.Params, labels, k, concurrency, cancellationToken, partial).ConfigureAwait(false);
	}

	private async Task<Executed> ExecuteOnAsync(
		JudyConfig config,
		JudgementSet set,
		JudgeCache cache,
		ISearchTarget target,
		IReadOnlyDictionary<string, string> parameters,
		string labels,
		int? k,
		int concurrency,
		CancellationToken cancellationToken,
		bool partial = false
	)
	{
		if (labels is not ("human" or "all"))
			throw new FormatException("--labels must be human or all.");
		if (set.RequiredRankBeyond(k ?? set.K) is { } beyond)
			throw new FormatException(beyond);
		var clock = Stopwatch.StartNew();
		var run = await SetRunner.RunAsync(
			set,
			target,
			config.Normalizer,
			new RunOptions
			{
				Concurrency = concurrency,
				Params = parameters,
				K = k,
				SemanticFields = config.SemanticFields,
				Presence = target is IDocLookup lookup ? DocPresence.For(lookup) : null,
			},
			cancellationToken
		).ConfigureAwait(false);
		error.WriteLine($"ran {run.Queries.Count} queries against {target.Name} in {clock.Elapsed.TotalSeconds:0.0}s");

		var book = LabelBook.Create(set, config.Normalizer, cache, includeLlm: labels == "all");
		var card = Scorecard.Compute(set, run, book);
		Scorecard? human = null;
		if (book.HasLlmLabels)
			human = Scorecard.Compute(set, run, LabelBook.Create(set, config.Normalizer, null, includeLlm: false));
		var data = ResultsData.From(run, card, book.HasLlmLabels ? "human+llm" : "human", human, partial);
		return new Executed(data, run, card);
	}

	/// <summary>
	/// Applies --tag, --query and --failed. Returns the set to run and whether it is a subset, or a null set when nothing needs to run
	/// (a --failed results file with no failures), after saying so.
	/// </summary>
	private (JudgementSet? Set, bool Filtered) Select(JudgementSet set, string[]? tags, string[]? queryIds, string? failedPath)
	{
		HashSet<string>? failed = null;
		if (failedPath is not null)
		{
			var path = Resolve(failedPath);
			if (!File.Exists(path))
				throw new FormatException($"--failed names {failedPath}, which is not a results file that exists.");
			var all = QueryFilter.FailedIn(ResultsData.Load(path).Items).ToList();
			var known = set.Queries.Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
			var outside = all.Where(id => !known.Contains(id)).ToList();
			if (outside.Count > 0)
				error.WriteLine(
					$"note: {outside.Count} failed {(outside.Count == 1 ? "query" : "queries")} in {failedPath} {(outside.Count == 1 ? "is" : "are")} not in the set and ignored: {string.Join(", ", outside)}"
				);
			failed = all.Where(known.Contains).ToHashSet(StringComparer.Ordinal);
			if (failed.Count == 0)
			{
				output.WriteLine($"no failed queries in {failedPath}");
				return (null, true);
			}
		}

		var filter = new QueryFilter { Ids = queryIds ?? [], Tags = tags ?? [], FailedIds = failed };
		if (filter.IsEmpty)
			return (set, false);
		var subset = filter.Apply(set);
		error.WriteLine($"filtered: {subset.Queries.Count} of {set.Queries.Count} queries");
		return (subset, true);
	}

	private (JudyConfig Config, JudgementSet Set, JudgeCache Cache) Load(string setPath, string? configPath, bool needConfig = true)
	{
		var set = JudgementSet.Load(Resolve(setPath));
		var cache = JudgeCache.Load(JudgeCache.PathFor(Resolve(setPath)));
		var path = Resolve(configPath ?? "judy.yaml");
		if (!File.Exists(path))
		{
			if (!needConfig)
				return (JudyConfig.Parse("", currentDirectory), set, cache);
			throw new FormatException($"No configuration at {Relative(path)}. Create one (see the README) or pass --config.");
		}

		return (JudyConfig.Load(path), set, cache);
	}

	private void PrintScorecard(
		string format,
		ResultsData data,
		IReadOnlyList<GateResult> gates,
		IReadOnlyList<ResultItem> misses,
		bool explain,
		RequiredRankResult ranks
	)
	{
		switch (format)
		{
			case "json":
				output.WriteLine(ScorecardJson(data, gates, misses, ranks).ToJsonString(Indented));
				break;
			case "md":
				output.Write(ReportWriter.Markdown(data, gates, misses, ranks: ranks));
				if (explain)
					output.Write(PlainWords.Markdown(PlainWords.Scorecard(data, gates, misses)));
				break;
			default:
				output.Write(ReportWriter.Text(data, gates, misses, ranks: ranks));
				if (explain)
					output.Write(PlainWords.Text(PlainWords.Scorecard(data, gates, misses)));
				break;
		}
	}

	private static JsonObject ScorecardJson(ResultsData data, IReadOnlyList<GateResult> gates, IReadOnlyList<ResultItem> misses, RequiredRankResult required)
	{
		static JsonObject Means(IReadOnlyDictionary<string, double> values)
		{
			var o = new JsonObject();
			foreach (var (k, v) in values)
				o[k] = v;
			return o;
		}

		var tags = new JsonObject();
		foreach (var (tag, means) in data.ByTag)
			tags[tag] = Means(means);
		var gateArray = new JsonArray();
		foreach (var g in gates)
			gateArray.Add(
				(JsonNode)new JsonObject
				{
					["metric"] = g.Gate.Metric.Name,
					["target"] = g.Gate.Target,
					["minimum"] = g.Gate.Min,
					["actual"] = g.Actual,
					["passed"] = g.Passed
				}
			);
		var requiredMisses = new JsonArray();
		foreach (var m in required.Misses)
			requiredMisses.Add((JsonNode)new JsonObject { ["id"] = m.Id, ["q"] = m.Q, ["required_rank"] = m.RequiredRank, ["found_rank"] = m.FoundRank });
		var missArray = new JsonArray();
		var staleArray = new JsonArray();
		foreach (var m in misses)
			(m.Stale ? staleArray : missArray).Add((JsonNode?)JsonValue.Create(m.Q));
		return new JsonObject
		{
			["set"] = data.Set,
			["target"] = data.Target,
			["labels"] = data.Labels,
			["k"] = data.K,
			["queries"] = data.Queries,
			["scorable"] = data.Scorable,
			["errors"] = data.Errors,
			["stale"] = data.Stale,
			["scorecard"] = Means(data.Scorecard),
			["by_tag"] = tags,
			["gates"] = gateArray,
			["required_ranks"] = new JsonObject
			{
				["checked"] = required.Checked,
				["missed"] = required.Misses.Count,
				["errors"] = required.Errors,
				["unjudged"] = required.Unjudged,
				["misses"] = requiredMisses
			},
			["misses"] = missArray,
			["stale_judgements"] = staleArray,
		};
	}

	private static JsonObject CompareJson(Comparison c)
	{
		var improved = new JsonArray();
		foreach (var d in c.Improved)
			improved.Add((JsonNode)new JsonObject { ["id"] = d.Id, ["q"] = d.Q, ["baseline"] = d.Baseline, ["candidate"] = d.Candidate });
		var regressed = new JsonArray();
		foreach (var d in c.Regressed)
			regressed.Add((JsonNode)new JsonObject { ["id"] = d.Id, ["q"] = d.Q, ["baseline"] = d.Baseline, ["candidate"] = d.Candidate });
		return new JsonObject
		{
			["metric"] = c.Metric,
			["baseline"] = c.BaselineTarget,
			["candidate"] = c.CandidateTarget,
			["paired"] = c.Paired,
			["baseline_mean"] = c.BaselineMean,
			["candidate_mean"] = c.CandidateMean,
			["delta"] = c.MeanDelta,
			["wins"] = c.Wins,
			["ties"] = c.Ties,
			["losses"] = c.Losses,
			["p_value"] = c.PValue,
			["requests_changed"] = c.RequestsChanged,
			["unpaired"] = c.Unpaired,
			["partial_warning"] = c.PartialWarning,
			["labels_warning"] = c.LabelsWarning,
			["judged_warning"] = c.JudgedWarning,
			["improved"] = improved,
			["regressed"] = regressed,
		};
	}

	private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

	private async Task<int> Guard(Func<Task<int>> body)
	{
		try
		{
			return await body().ConfigureAwait(false);
		}
		catch (FormatException e)
		{
			error.WriteLine("error: " + e.Message);
			return ExitCode.Usage;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException or TimeoutException)
		{
			error.WriteLine("error: " + e.Message);
			return ExitCode.Io;
		}
	}

	private int GuardSync(Func<int> body)
	{
		try
		{
			return body();
		}
		catch (FormatException e)
		{
			error.WriteLine("error: " + e.Message);
			return ExitCode.Usage;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			error.WriteLine("error: " + e.Message);
			return ExitCode.Io;
		}
	}

	/// <summary>Prints one line that says what to run after this command and why.</summary>
	private void Next(string text)
	{
		var local = text.Replace(
			Directory.GetCurrentDirectory().TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
			"",
			StringComparison.Ordinal
		);
		output.WriteLine("next: " + local);
	}

	/// <summary>Wraps text at the terminal width (100 columns when output is redirected): the first line is indented by
	/// <paramref name="first"/> columns and the rest by <paramref name="indent"/>. A word longer than a line stays whole.</summary>
	private static List<string> Wrap(string text, int first, int indent)
	{
		var width = 100;
		try
		{
			if (!Console.IsOutputRedirected && Console.WindowWidth > 40)
				width = Console.WindowWidth - 1;
		}
		catch (IOException) { }

		var lines = new List<string>();
		var line = new StringBuilder();
		var pad = first;
		foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
		{
			if (line.Length > 0 && pad + line.Length + 1 + word.Length > width)
			{
				lines.Add(new string(' ', pad) + line);
				line.Clear();
				pad = indent;
			}

			if (line.Length > 0)
				line.Append(' ');
			line.Append(word);
		}

		if (line.Length > 0)
			lines.Add(new string(' ', pad) + line);
		return lines;
	}

	private static string ConfigArgument(string? configPath) => configPath is null ? "" : " --config " + ShellWords.Quote(configPath);

	private static void CheckFormat(string format)
	{
		if (format is not ("text" or "md" or "json"))
			throw new FormatException("--format must be text, md or json.");
	}

	private string Resolve(string path) => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(currentDirectory, path));

	private string Relative(string path)
	{
		var relative = Path.GetRelativePath(currentDirectory, path);
		return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
	}

	/// <summary>Keeps what the model wrote when none of it could be used, so the reason can be read.</summary>
	private static string SaveAnswer(string directory, string stem, string answer)
	{
		var path = Path.Combine(directory, stem + ".answer.txt");
		Write(path, answer);
		return path;
	}

	private static void Write(string path, string content)
	{
		var tmp = path + ".tmp";
		File.WriteAllText(tmp, content, new UTF8Encoding(false));
		File.Move(tmp, path, overwrite: true);
	}

	private static string StemOf(string setPath)
	{
		var name = Path.GetFileName(setPath);
		foreach (var suffix in new[] { ".judgements.yaml", ".results.yaml", ".yaml", ".yml" })
		{
			if (name.EndsWith(suffix, StringComparison.Ordinal))
				return name[..^suffix.Length];
		}

		return Path.GetFileNameWithoutExtension(name);
	}

	private static string Sanitize(string target)
	{
		var sb = new StringBuilder();
		foreach (var c in target)
			sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-');
		return sb.ToString();
	}
}

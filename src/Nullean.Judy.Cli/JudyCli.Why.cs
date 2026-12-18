using System.Globalization;
using Nullean.Judy.Advising;
using Nullean.Judy.Configuration;
using Nullean.Judy.Explain;
using Nullean.Judy.Model;
using Nullean.Judy.Modes;
using Nullean.Judy.Running;

namespace Nullean.Judy.Cli;

internal sealed partial class JudyCli
{
	/// <summary>
	/// Says why a document is not the top result for a query, or does not appear at all, from Elasticsearch's _explain on the request the
	/// target ran. The tree, the clause comparison and the verdict need no model; an LLM reads them only with <paramref name="llm"/>.
	/// </summary>
	public async Task<int> WhyAsync(
		string setPath,
		string targetSpec,
		string? configPath,
		string queryId,
		string? docId,
		string? againstId,
		int? depth,
		bool collapse,
		bool llm,
		bool noIndexInfo,
		string? provider,
		string? model,
		string? outputDirectory,
		bool dryRun,
		CancellationToken cancellationToken,
		bool noAnalyze = false,
		int maxFields = 4
	) =>
		await Guard(async () =>
		{
			if (maxFields < 1)
				throw new FormatException("--max-fields must be 1 or more.");
			if (depth < 0)
				throw new FormatException("--depth must be 0 or more.");
			var (config, set, _) = Load(setPath, configPath);
			var targetConfig = config.Target(targetSpec);
			// kinds that can never be explained get a reason; any other kind is asked for the IDocExplain capability below
			if (targetConfig.Kind is "esql" or "http" or "run")
				throw new FormatException(
					$"judy why works on dsl and builder targets; {targetConfig.Name} is {targetConfig.Kind}. " +
						(targetConfig.Kind switch
						{
							"esql" => "_explain explains a Query DSL query, and an ES|QL request has none.",
							"http" => "judy cannot see the index behind an HTTP service, so it cannot call _explain.",
							_ => "a run file holds recorded results, with no index to ask."
						})
				);
			var subset = new QueryFilter { Ids = [queryId] }.Apply(set);
			var query = (subset.Queries.Count > 0 ? subset.Queries[0] : null) ?? throw new FormatException($"{setPath} has no query with the id '{queryId}'.");
			await using var target = _createTarget(config, targetConfig);
			var explainer = target as IDocExplain;
			if (explainer is null && target is not IDocScoreBreakdown)
				throw new FormatException(
					$"{targetConfig.Name} cannot explain documents: it is not an Elasticsearch Query DSL target or a target that can break a score down."
				);

			var outcome = await target.SearchAsync(new SearchRequest(query.Q, set.K, targetConfig.Params, query.Id), cancellationToken).ConfigureAwait(false);
			var ranked = WhyPlan.Rank(outcome.Hits, config.Normalizer, set.K);
			var mode = outcome.Mode ?? ModeDetector.Detect(outcome.RequestJson, config.SemanticFields);
			if (explainer is null)
				return await WhyByBreakdownAsync(
					(IDocScoreBreakdown)target,
					target,
					config,
					set,
					query,
					targetConfig,
					outcome,
					ranked,
					mode,
					setPath,
					targetSpec,
					configPath,
					docId,
					againstId,
					llm,
					noIndexInfo,
					provider,
					model,
					outputDirectory,
					dryRun,
					cancellationToken
				).ConfigureAwait(false);
			var explainable = ExplainRequest.From(outcome.RequestJson);
			List<string> notes = [.. explainable.Notes];
			if (ExplainRequest.IsThin(mode))
				notes.Add($"the request is {mode}: _explain shows the term statistics of its query part, and says little about vector or fused scores");
			if (explainable.Query is null)
			{
				foreach (var note in notes)
					error.WriteLine("note: " + note);
				throw new FormatException("judy why needs a request with a query to explain. " + string.Join("; ", explainable.Notes) + ".");
			}

			var wantedId = docId ?? WhyPlan.PickDoc(query, ranked, set.Threshold, config.Normalizer) ??
				throw new FormatException($"Query {queryId} has no relevant judged document outside rank 1 to explain; name one with --doc.");
			var wanted = WhyPlan.Find(ranked, wantedId, config.Normalizer);
			output.WriteLine($"query {query.Id}: {query.Q} (target {targetConfig.Name}, {mode})");
			if (wanted is { Rank: 1 })
			{
				output.WriteLine($"{wantedId} is already the top result (score {Score(wanted.Score)}); there is nothing to explain.");
				return ExitCode.Ok;
			}

			var against = againstId is null ? (ranked.Count > 0 ? ranked[0] : null) : WhyPlan.Find(ranked, againstId, config.Normalizer);
			var againstRaw = againstId is null ? against?.RawId : against?.RawId ?? againstId;
			var againstJudged = againstId ?? against?.Id;
			foreach (var note in notes)
				output.WriteLine("note: " + note);
			output.WriteLine();

			var docExplanation = await explainer.ExplainAsync(explainable.Query, wanted?.RawId ?? wantedId, cancellationToken).ConfigureAwait(false);
			var againstExplanation = againstRaw is null
				? null
				: await explainer.ExplainAsync(explainable.Query, againstRaw, cancellationToken).ConfigureAwait(false);

			var docStatus = StatusOf(wantedId, docExplanation, wanted, set.K, config.Docs.Id);
			var againstStatus = againstExplanation is null || againstJudged is null
				? null
				: StatusOf(againstJudged, againstExplanation, against, set.K, config.Docs.Id);
			var docTree = TreeOf(docExplanation);
			var againstTree = againstExplanation is null ? null : TreeOf(againstExplanation);

			output.WriteLine($"wanted:  {docStatus}");
			if (docExplanation.Detail is not null)
				output.WriteLine("         " + docExplanation.Detail);
			if (againstStatus is not null)
			{
				output.WriteLine($"against: {againstStatus}");
				if (againstExplanation?.Detail is not null)
					output.WriteLine("         " + againstExplanation.Detail);
			}
			else
				output.WriteLine("against: the search returned no hits");
			output.WriteLine();

			var docText = docTree is null ? null : ExplainFormatter.Format(docTree, depth, collapse);
			var againstText = againstTree is null ? null : ExplainFormatter.Format(againstTree, depth, collapse);
			if (docText is not null)
			{
				output.WriteLine($"Explanation for {wantedId}:");
				output.Write(Indent(docText));
			}
			if (againstText is not null)
			{
				output.WriteLine($"Explanation for {againstJudged}:");
				output.Write(Indent(againstText));
			}

			string? table = null;
			string? shardNote = null;
			if (docTree is not null && againstTree is not null)
			{
				table = ClauseDiff.Format(ClauseDiff.Compare(docTree, againstTree), "doc", "against", docTree.Value, againstTree.Value);
				output.WriteLine("Clauses that score the two differently (against minus doc):");
				output.Write(Indent(table));
				shardNote = ShardStats.Note(docTree, againstTree);
				if (shardNote is not null)
				{
					output.WriteLine();
					output.Write(Indent(shardNote));
				}
			}

			string? evidence = null;
			if (target is IDocEvidence gatherer)
			{
				evidence = (await gatherer.GatherAsync(
					explainable.Query,
					docExplanation,
					new EvidenceOptions(!noAnalyze, maxFields),
					cancellationToken
				).ConfigureAwait(false)).TrimEnd();
				if (evidence.Length > 0)
				{
					output.WriteLine("Evidence for the wanted document:");
					output.Write(Indent(evidence + "\n"));
				}
				else
					evidence = null;
			}

			if (!llm)
			{
				Next(
					$"add --llm to have a model read this and propose a change, or change the request and judy compare {ShellWords.Quote(StemOf(setPath) + "." + Sanitize(targetSpec) + ".results.yaml")} {ShellWords.Quote(targetSpec)} --set {ShellWords.Quote(setPath)}{ConfigArgument(configPath)}."
				);
				return ExitCode.Ok;
			}

			var context = new WhyContext(
				query.Q,
				query.Intent,
				outcome.RequestJson,
				wantedId,
				WhyPlan.GradeOf(query, wantedId, config.Normalizer),
				docStatus,
				docText,
				againstJudged,
				againstJudged is null ? null : WhyPlan.GradeOf(query, againstJudged, config.Normalizer),
				againstStatus,
				againstText,
				table,
				notes,
				await IndexInfoAsync(target, noIndexInfo, cancellationToken).ConfigureAwait(false),
				evidence,
				shardNote
			);
			if (dryRun)
			{
				output.WriteLine(
					$"would send {WhyAdvisor.BuildPrompt(context).Length} characters of prompt (the request, both explanations and the index summary) to the model. Nothing was sent."
				);
				return ExitCode.Ok;
			}

			var chat = _createChat(config, provider, model, 4096);
			var text = await WhyAdvisor.RunAsync(chat, context, cancellationToken).ConfigureAwait(false);
			output.WriteLine("Model's reading (a hypothesis to check, not a finding):");
			output.WriteLine(text);
			var directory = outputDirectory is null ? Path.GetDirectoryName(Path.GetFullPath(Resolve(setPath)))! : Resolve(outputDirectory);
			Directory.CreateDirectory(directory);
			var path = Path.Combine(directory, StemOf(setPath) + "." + Sanitize(targetSpec) + ".why.md");
			Write(path, text + "\n");
			error.WriteLine($"wrote {Relative(path)} (by {chat.Model})");
			Next(
				"check the claim against the clause it names, change the request, then judy compare the baseline with a new run on every set, not only this one."
			);
			return ExitCode.Ok;
		}).ConfigureAwait(false);

	/// <summary>
	/// <c>judy why</c> for a target with no explain tree: the score of the wanted document and the one above it, clause by clause, and the
	/// engine's query plan when it gives one.
	/// </summary>
	private async Task<int> WhyByBreakdownAsync(
		IDocScoreBreakdown scorer,
		ISearchTarget target,
		JudyConfig config,
		JudgementSet set,
		JudgedQuery query,
		TargetConfig targetConfig,
		SearchOutcome outcome,
		IReadOnlyList<RankedHit> ranked,
		string mode,
		string setPath,
		string targetSpec,
		string? configPath,
		string? docId,
		string? againstId,
		bool llm,
		bool noIndexInfo,
		string? provider,
		string? model,
		string? outputDirectory,
		bool dryRun,
		CancellationToken cancellationToken
	)
	{
		if (outcome.RequestJson is null)
			throw new FormatException("judy why needs to see the request the target ran, and this target did not report it.");
		var wantedId = docId ?? WhyPlan.PickDoc(query, ranked, set.Threshold, config.Normalizer) ??
			throw new FormatException($"Query {query.Id} has no relevant judged document outside rank 1 to explain; name one with --doc.");
		var wanted = WhyPlan.Find(ranked, wantedId, config.Normalizer);
		output.WriteLine($"query {query.Id}: {query.Q} (target {targetConfig.Name}, {mode})");
		if (wanted is { Rank: 1 })
		{
			output.WriteLine($"{wantedId} is already the top result (score {Score(wanted.Score)}); there is nothing to explain.");
			return ExitCode.Ok;
		}

		var against = againstId is null ? (ranked.Count > 0 ? ranked[0] : null) : WhyPlan.Find(ranked, againstId, config.Normalizer);
		var againstJudged = againstId ?? against?.Id;
		var wantedRaw = wanted?.RawId ?? wantedId;
		var againstRaw = against?.RawId ?? againstId;
		IReadOnlyList<string> asked = againstRaw is null ? [wantedRaw] : [wantedRaw, againstRaw];
		var breakdown = await scorer.BreakdownAsync(outcome.RequestJson, asked, cancellationToken).ConfigureAwait(false);
		var docRow = breakdown.Docs[0];
		var againstRow = againstRaw is null ? null : breakdown.Docs[1];

		var docStatus = BreakdownStatus(wantedId, docRow, wanted, set.K, breakdown.Clauses.Count > 0, config.Docs.Id);
		var againstStatus = againstRow is null || againstJudged is null
			? null
			: BreakdownStatus(againstJudged, againstRow, against, set.K, breakdown.Clauses.Count > 0, config.Docs.Id);
		foreach (var note in breakdown.Notes)
			output.WriteLine("note: " + note);
		output.WriteLine();
		output.WriteLine($"wanted:  {docStatus}");
		output.WriteLine(againstStatus is null ? "against: the search returned no hits" : $"against: {againstStatus}");
		output.WriteLine();

		string? table = null;
		if (againstRow is not null && breakdown.Clauses.Count > 0)
		{
			table = BreakdownFormatter.Table(breakdown, docRow, againstRow);
			output.WriteLine("Clauses that score the two differently (against minus doc):");
			output.Write(Indent(table));
			output.WriteLine();
		}

		string? plan = breakdown.Plan is { Length: > 0 } text ? text : null;
		if (plan is not null)
		{
			output.WriteLine("Query plan (how the engine ran the request; it does not explain the scores):");
			output.Write(Indent(plan + "\n"));
		}

		if (!llm)
		{
			Next(
				$"add --llm to have a model read this and propose a change, or change the request and judy compare {ShellWords.Quote(StemOf(setPath) + "." + Sanitize(targetSpec) + ".results.yaml")} {ShellWords.Quote(targetSpec)} --set {ShellWords.Quote(setPath)}{ConfigArgument(configPath)}."
			);
			return ExitCode.Ok;
		}

		var context = new WhyContext(
			query.Q,
			query.Intent,
			outcome.RequestJson,
			wantedId,
			WhyPlan.GradeOf(query, wantedId, config.Normalizer),
			docStatus,
			null,
			againstJudged,
			againstJudged is null ? null : WhyPlan.GradeOf(query, againstJudged, config.Normalizer),
			againstStatus,
			null,
			table,
			breakdown.Notes,
			await IndexInfoAsync(target, noIndexInfo, cancellationToken).ConfigureAwait(false),
			plan,
			null,
			"turbopuffer"
		);
		if (dryRun)
		{
			output.WriteLine(
				$"would send {WhyAdvisor.BuildPrompt(context).Length} characters of prompt (the request, the clause scores, the plan and the namespace summary) to the model. Nothing was sent."
			);
			return ExitCode.Ok;
		}

		var chat = _createChat(config, provider, model, 4096);
		var answer = await WhyAdvisor.RunAsync(chat, context, cancellationToken).ConfigureAwait(false);
		output.WriteLine("Model's reading (a hypothesis to check, not a finding):");
		output.WriteLine(answer);
		var directory = outputDirectory is null ? Path.GetDirectoryName(Path.GetFullPath(Resolve(setPath)))! : Resolve(outputDirectory);
		Directory.CreateDirectory(directory);
		var path = Path.Combine(directory, StemOf(setPath) + "." + Sanitize(targetSpec) + ".why.md");
		Write(path, answer + "\n");
		error.WriteLine($"wrote {Relative(path)} (by {chat.Model})");
		Next("check the claim against the clause it names, change the request, then judy compare the baseline with a new run on every set, not only this one.");
		return ExitCode.Ok;
	}

	/// <summary>One line that says where a document stands in a breakdown: not in the namespace, filtered out, matching nothing, or scored and ranked.</summary>
	private static string BreakdownStatus(string id, BreakdownDoc d, RankedHit? ranked, int k, bool hasClauses, string idField)
	{
		if (!d.InIndex)
			return ranked is null
				? $"{id}: not in the namespace (no document has {(idField == "_id" ? "id" : idField)} = {id}); the id in the judgements may differ from the namespace"
				: $"{id}: returned at rank {ranked.Rank} but not found by its id when scored";
		if (!d.PassesFilters)
			return $"{id}: is in the namespace but the filters of the request exclude it, so it can only rank if the filters change";
		if (hasClauses && d.Clauses.All(c => (c ?? 0) == 0) && (d.Total ?? 0) == 0)
			return $"{id}: scores zero in every clause (no BM25 term matches it, or it is below the depth of every fused query), so Turbopuffer does not return it";
		var score = d.Total is { } t ? ExplainNode.Number(t) : Score(ranked?.Score);
		return ranked is not null
			? $"{id}: ranked {ranked.Rank} of the top {k.ToString(CultureInfo.InvariantCulture)}, score {Score(ranked.Score)}"
			: $"{id}: scores {score} but is not in the top {k.ToString(CultureInfo.InvariantCulture)}";
	}

	private static ExplainNode? TreeOf(Nullean.Judy.Running.DocExplanation e) => ExplainNode.FromResponse(e.Response);

	private static string Score(double? score) => score is null ? "none" : ExplainNode.Number(score.Value);

	private static string Indent(string text) => string.Concat(text.Split('\n', StringSplitOptions.None).Select(l => l.Length == 0 ? "" : "  " + l + "\n"));

	/// <summary>One line that says where a document stands: not in the index, not matching, matching and ranked, or matching below the top k.</summary>
	private static string StatusOf(string id, DocExplanation e, RankedHit? ranked, int k, string idField)
	{
		if (!e.InIndex)
			return ranked is null
				? $"{id}: not in the index (no document has {idField} = {id}); the id in the judgements may differ from the index"
				: $"{id}: returned at rank {ranked.Rank} but not found by its id when explained";
		return e.Matched switch
		{
			true when ranked is not null =>
				$"{id}: matches the query, ranked {ranked.Rank} of the top {k.ToString(CultureInfo.InvariantCulture)}, score {Score(ranked.Score)}",
			true =>
				$"{id}: matches the query (explained score {ExplainNode.Number(TreeOf(e)?.Value ?? 0)}) but is not in the top {k.ToString(CultureInfo.InvariantCulture)}",
			false => $"{id}: does not match the query, so it can only rank if another request retrieves it",
			_ => $"{id}: in the index, but the explanation failed",
		};
	}
}

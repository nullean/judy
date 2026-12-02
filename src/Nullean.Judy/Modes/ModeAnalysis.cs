using System.Globalization;
using System.Text;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Modes;

/// <summary>One fixed target's overall result.</summary>
/// <param name="Name">The target.</param>
/// <param name="Mean">The mean of the metric over the paired queries.</param>
/// <param name="Mode">The mode most of its queries used, or unknown.</param>
public sealed record TargetSummary(string Name, double Mean, string Mode);

/// <summary>Results for the queries of one length.</summary>
/// <param name="Bucket">words:1, words:2 or words:3+.</param>
/// <param name="Queries">How many queries.</param>
/// <param name="Means">The mean by target (and by router, when there is one).</param>
/// <param name="Best">The target with the highest mean.</param>
/// <param name="Oracle">The mean when every query takes its best target.</param>
public sealed record BucketRow(string Bucket, int Queries, IReadOnlyDictionary<string, double> Means, string Best, double Oracle);

/// <summary>How a router that picks a mode per query did.</summary>
/// <param name="Name">The router target.</param>
/// <param name="Mean">Its mean.</param>
/// <param name="RegretVsOracle">Oracle minus its mean: what perfect routing would add.</param>
/// <param name="GainOverBestSingle">Its mean minus the best single target's: positive means routing paid off.</param>
/// <param name="ByMode">How many queries it sent to each mode and the mean they scored.</param>
/// <param name="WrongChoices">Queries where another mode scored higher than the one it chose.</param>
/// <param name="Judged">Queries whose chosen mode matched one of the fixed targets, so the choice could be checked.</param>
public sealed record RouterReport(
	string Name,
	double Mean,
	double RegretVsOracle,
	double GainOverBestSingle,
	IReadOnlyList<(string Mode, int Queries, double Mean)> ByMode,
	int WrongChoices,
	int Judged
);

/// <summary>What the fixed targets and a router scored, side by side.</summary>
public sealed record ModeReport(
	string Metric,
	int Queries,
	IReadOnlyList<TargetSummary> Targets,
	double Oracle,
	string BestSingle,
	IReadOnlyList<BucketRow> Buckets,
	RouterReport? Router,
	IReadOnlyList<string> Notes
);

/// <summary>
/// Compares retrieval modes query by query. Each fixed target is a mode run on its own (lexical, semantic, hybrid); the oracle takes the
/// best of them for every query, which is the ceiling for any router. A router, such as a query builder that only goes semantic
/// above a number of words, is then measured against that ceiling and against the best single mode.
/// </summary>
public static class ModeAnalysis
{
	private const double Epsilon = 1e-9;

	/// <summary>Builds the report.</summary>
	/// <param name="fixedRuns">At least two runs, each retrieving one way.</param>
	/// <param name="router">A run whose queries chose their own mode, or null.</param>
	/// <param name="metric">The metric, such as ndcg@10.</param>
	/// <exception cref="InvalidOperationException">Fewer than two runs, or no query scored by all of them.</exception>
	public static ModeReport Compute(IReadOnlyList<ResultsData> fixedRuns, ResultsData? router, string metric)
	{
		if (fixedRuns.Count < 2)
			throw new InvalidOperationException("Comparing modes needs at least two targets.");
		var byRun = fixedRuns.Select(r => r.Items.ToDictionary(i => i.Id, StringComparer.Ordinal)).ToList();
		var routerById = router?.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
		List<(ResultItem Item, double[] Scores, double? Routed)> rows = [];
		foreach (var item in fixedRuns[0].Items)
		{
			var scores = new double[fixedRuns.Count];
			var ok = true;
			for (var i = 0; i < fixedRuns.Count; i++)
			{
				if (byRun[i].TryGetValue(item.Id, out var other) && other.Metrics.TryGetValue(metric, out var v))
					scores[i] = v;
				else
					ok = false;
			}

			double? routed = null;
			if (routerById is not null)
			{
				if (!routerById.TryGetValue(item.Id, out var r) || !r.Metrics.TryGetValue(metric, out var rv))
					ok = false;
				else
					routed = rv;
			}

			if (ok)
				rows.Add((item, scores, routed));
		}

		if (rows.Count == 0)
			throw new InvalidOperationException($"No query has {metric} in every run.");

		var names = fixedRuns.Select(r => r.Target).ToList();
		var modes = fixedRuns.Select(DominantMode).ToList();
		var targets = names.Select((n, i) => new TargetSummary(n, rows.Average(r => r.Scores[i]), modes[i])).ToList();
		var oracle = rows.Average(r => r.Scores.Max());
		var best = targets.MaxBy(t => t.Mean)!;

		List<BucketRow> buckets = [];
		foreach (var group in rows.GroupBy(r => QueryModes.WordsTag(r.Item.Q)).OrderBy(g => g.Key, StringComparer.Ordinal))
		{
			Dictionary<string, double> means = [with(StringComparer.Ordinal)];
			for (var i = 0; i < names.Count; i++)
				means[names[i]] = group.Average(r => r.Scores[i]);
			if (router is not null)
				means[router.Target] = group.Average(r => r.Routed!.Value);
			var winner = names.Select((n, i) => (n, m: means[n])).MaxBy(t => t.m).n;
			buckets.Add(new BucketRow(group.Key, group.Count(), means, winner, group.Average(r => r.Scores.Max())));
		}

		RouterReport? routerReport = null;
		List<string> notes = [];
		if (router is not null)
		{
			var mean = rows.Average(r => r.Routed!.Value);
			List<(string Mode, int Queries, double Mean)> byMode = [];
			foreach (var g in rows.GroupBy(r => routerById![r.Item.Id].Mode ?? QueryModes.Unknown).OrderBy(g => g.Key, StringComparer.Ordinal))
				byMode.Add((g.Key, g.Count(), g.Average(r => r.Routed!.Value)));

			var wrong = 0;
			var judged = 0;
			foreach (var (item, scores, _) in rows)
			{
				var chosen = routerById![item.Id].Mode;
				var index = chosen is null ? -1 : modes.IndexOf(chosen);
				if (index < 0)
					continue;
				judged++;
				if (scores[index] < scores.Max() - Epsilon)
					wrong++;
			}

			routerReport = new RouterReport(router.Target, mean, rows.Average(r => r.Scores.Max()) - mean, mean - best.Mean, byMode, wrong, judged);
			if (byMode.All(m => m.Mode == QueryModes.Unknown))
				notes.Add(
					"The router's queries have no mode: its requests were not visible. Have the builder state a mode, or give modes.semantic_fields so judy can tell."
				);
			else if (judged < rows.Count)
				notes.Add($"{rows.Count - judged} routed queries used a mode none of the fixed targets ran, so their choice could not be checked.");
		}

		if (modes.Distinct(StringComparer.Ordinal).Count() < modes.Count)
			notes.Add("Two fixed targets used the same mode, so mode names cannot tell them apart; the oracle and the tables are still right.");
		if (modes.Contains(QueryModes.Unknown, StringComparer.Ordinal))
			notes.Add("A fixed target's mode is unknown (its request was not visible or has no recognisable retrieval clause).");

		return new ModeReport(metric, rows.Count, targets, oracle, best.Name, buckets, routerReport, notes);
	}

	private static string DominantMode(ResultsData run) =>
		run
			.Items
			.Select(i => i.Mode)
			.Where(m => m is not null and not QueryModes.Unknown)
			.GroupBy(m => m)
			.OrderByDescending(g => g.Count())
			.Select(g => g.Key)
			.FirstOrDefault() ?? QueryModes.Unknown;

	/// <summary>The report as plain text.</summary>
	public static string Text(ModeReport report)
	{
		var sb = new StringBuilder();

		static string F(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

		sb.Append(report.Metric).Append(" over ").Append(report.Queries).Append(" queries\n\n");
		foreach (var t in report.Targets)
			sb.Append(CultureInfo.InvariantCulture, $"  {t.Name,-24} {F(t.Mean)}  ({t.Mode})\n");
		sb.Append(CultureInfo.InvariantCulture, $"  {"oracle (best per query)",-24} {F(report.Oracle)}\n");
		if (report.Router is { } r)
		{
			sb.Append(CultureInfo.InvariantCulture, $"  {r.Name + " (router)",-24} {F(r.Mean)}\n");
			sb.Append(CultureInfo.InvariantCulture, $"\nrouter vs oracle: {F(-r.RegretVsOracle)} (perfect routing would add {F(r.RegretVsOracle)})\n");
			sb.Append(
				CultureInfo.InvariantCulture,
				$"router vs best single target ({report.BestSingle}): {(r.GainOverBestSingle >= 0 ? "+" : "")}{F(r.GainOverBestSingle)}\n"
			);
			if (r.Judged > 0)
				sb.Append(CultureInfo.InvariantCulture, $"wrong mode chosen for {r.WrongChoices} of {r.Judged} checkable queries\n");
			sb.Append("routed by mode:\n");
			foreach (var (mode, queries, mean) in r.ByMode)
				sb.Append(CultureInfo.InvariantCulture, $"  {mode,-10} {queries,5} queries  {F(mean)}\n");
		}

		sb.Append("\nby query length (best target, and the oracle for that group)\n");
		foreach (var b in report.Buckets)
		{
			sb.Append(CultureInfo.InvariantCulture, $"  {b.Bucket,-9} {b.Queries,4} queries");
			foreach (var (name, mean) in b.Means)
				sb.Append(CultureInfo.InvariantCulture, $"  {name} {F(mean)}{(name == b.Best ? "*" : "")}");
			sb.Append(CultureInfo.InvariantCulture, $"  oracle {F(b.Oracle)}\n");
		}

		foreach (var note in report.Notes)
			sb.Append("\nnote: ").Append(note).Append('\n');
		return sb.ToString();
	}
}

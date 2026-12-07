using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Advising;

/// <summary>One set run against one target, as <c>judy status</c> reports it.</summary>
/// <param name="Set">The set's name.</param>
/// <param name="SetPath">The set file as the person named it, for the commands.</param>
/// <param name="Target">The target's name.</param>
/// <param name="Queries">How many queries the set has.</param>
/// <param name="Metrics">The scorecard's means, by metric name.</param>
/// <param name="Triage">What triage makes of the run, or null when the run failed.</param>
/// <param name="PendingGrades">How many model grades nobody has reviewed.</param>
/// <param name="GatesFailed">How many gates this run breaks.</param>
/// <param name="Error">Why the run failed, or null.</param>
public sealed record StatusCell(
	string Set,
	string SetPath,
	string Target,
	int Queries,
	IReadOnlyDictionary<string, double> Metrics,
	TriageResult? Triage,
	int PendingGrades,
	int GatesFailed,
	string? Error
);

/// <summary>Shows every set against every target that applies to it, and what makes the numbers untrustworthy.</summary>
public static class StatusReport
{
	/// <summary>One line of health: what is wrong with how far to trust a cell, and the command that fixes it.</summary>
	public sealed record Health(string Set, string Target, string Problem, string Command);

	/// <summary>The problems in the cells, worst first: failed runs, broken gates, stale queries, unjudged results, pending grades.</summary>
	public static IReadOnlyList<Health> HealthOf(IReadOnlyList<StatusCell> cells, string? configPath)
	{
		var config = configPath is null ? "" : " --config " + ShellWords.Quote(configPath);
		List<Health> health = [];
		HashSet<string> reviewed = [];
		foreach (var cell in cells)
		{
			var set = ShellWords.Quote(cell.SetPath);
			var target = ShellWords.Quote(cell.Target);
			if (cell.Error is not null)
			{
				health.Add(new Health(cell.Set, cell.Target, "the run failed: " + cell.Error, $"judy run {set} --target {target}{config}"));
				continue;
			}

			var triage = cell.Triage!;
			if (cell.Queries == 0)
			{
				health.Add(
					new Health(
						cell.Set,
						cell.Target,
						"the set has no queries",
						$"judy import queries LOG --name {ShellWords.Quote(cell.Set)}  (or judy synthesize, to have a model write them)"
					)
				);
				continue;
			}

			// queries but no rated page: nothing can be scored, and no miss shows. Judging comes first.
			if (triage.Scorable == 0 && triage.ReturnedHits > 0)
			{
				health.Add(
					new Health(
						cell.Set,
						cell.Target,
						$"none of the {cell.Queries} queries has a relevant page rated, so there is no score yet",
						$"judy judge {set} --target {target}{config} --dry-run"
					)
				);
				continue;
			}

			if (cell.GatesFailed > 0)
				health.Add(new Health(cell.Set, cell.Target, $"{cell.GatesFailed} gate(s) are not met", $"judy run {set} --target {target}{config}"));
			var stale = triage.In(MissKind.Stale).Count;
			if (stale > 0)
				health.Add(
					new Health(cell.Set, cell.Target, $"{stale} stale queries: their pages are not in the index", $"judy run {set} --target {target}{config}")
				);
			// a high unjudged share only matters when it can turn a miss into a hit: a set of exact titles has one right page, so
			// the pages around it are unrated by design
			var unjudgedMisses = triage.In(MissKind.UnjudgedAbove).Count;
			if (unjudgedMisses > 0 && triage.UnjudgedShare > TriageReport.UnreliableShare)
				health.Add(
					new Health(
						cell.Set,
						cell.Target,
						string.Create(
							CultureInfo.InvariantCulture,
							$"{unjudgedMisses} misses have unrated pages above the first relevant one ({triage.UnjudgedShare * 100:0}% of returned top results are unjudged), so they may be false"
						),
						$"judy judge {set} --target {target}{config} --dry-run"
					)
				);
			// grades belong to the set, not the target, so say it once per set
			if (cell.PendingGrades > 0 && reviewed.Add(cell.Set))
				health.Add(new Health(cell.Set, cell.Target, $"{cell.PendingGrades} model grades are waiting for review", $"judy review {set}"));
		}

		return health;
	}

	/// <summary>The report for a person: a table, then the health lines.</summary>
	/// <param name="cells">The runs.</param>
	/// <param name="metric">The metric shown beside success@1, such as ndcg@10.</param>
	/// <param name="configPath">The <c>--config</c> to repeat in the commands.</param>
	public static string Text(IReadOnlyList<StatusCell> cells, string metric, string? configPath)
	{
		var sb = new StringBuilder();
		var rows = cells.Select(c => Row(c, metric)).ToList();
		string[] header = ["set", "target", "queries", "success@1", metric, "unjudged", "misses: stale/pend/unj/notret/low"];
		var widths = header.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
		sb.AppendLine(Line(header, widths));
		foreach (var row in rows)
			sb.AppendLine(Line(row, widths));

		var health = HealthOf(cells, configPath);
		sb.AppendLine();
		if (health.Count == 0)
		{
			sb.AppendLine("health: nothing makes these numbers untrustworthy.");
			sb.AppendLine("next: pick the set with the most misses and run judy triage on it, or compare a change against the baseline with judy compare.");
			return sb.ToString();
		}

		sb.AppendLine("health:");
		foreach (var h in health)
		{
			sb.Append("  ").Append(h.Set).Append(" on ").Append(h.Target).Append(": ").AppendLine(h.Problem);
			sb.Append("      ").AppendLine(h.Command);
		}

		sb.AppendLine();
		sb.AppendLine("next: fix the first of these, then run judy status again. judy triage SET --target TARGET shows the misses of one cell.");
		return sb.ToString();
	}

	/// <summary>The report for a program.</summary>
	public static JsonObject Json(IReadOnlyList<StatusCell> cells, string metric, string? configPath)
	{
		var rows = new JsonArray();
		foreach (var c in cells)
		{
			var row = new JsonObject
			{
				["set"] = c.Set,
				["target"] = c.Target,
				["queries"] = c.Queries,
				["error"] = c.Error,
				["gates_failed"] = c.GatesFailed,
				["pending_grades"] = c.PendingGrades,
			};
			if (c.Triage is { } t)
			{
				row["success@1"] = c.Metrics.TryGetValue("success@1", out var s) ? Math.Round(s, 4) : null;
				row[metric] = c.Metrics.TryGetValue(metric, out var m) ? Math.Round(m, 4) : null;
				row["unjudged_share"] = Math.Round(t.UnjudgedShare, 4);
				row["misses"] = new JsonObject
				{
					["stale"] = t.In(MissKind.Stale).Count,
					["pending"] = t.In(MissKind.Pending).Count,
					["unjudged_above"] = t.In(MissKind.UnjudgedAbove).Count,
					["not_retrieved"] = t.In(MissKind.NotRetrieved).Count,
					["ranked_low"] = t.In(MissKind.RankedLow).Count,
				};
			}

			rows.Add((JsonNode)row);
		}

		var health = new JsonArray();
		foreach (var h in HealthOf(cells, configPath))
			health.Add((JsonNode)new JsonObject { ["set"] = h.Set, ["target"] = h.Target, ["problem"] = h.Problem, ["command"] = h.Command });
		return new JsonObject { ["metric"] = metric, ["cells"] = rows, ["health"] = health };
	}

	private static string[] Row(StatusCell c, string metric)
	{
		if (c.Error is not null || c.Triage is not { } t)
			return [c.Set, c.Target, c.Queries.ToString(CultureInfo.InvariantCulture), "error", "error", "-", "-"];

		string Metric(string name) => c.Metrics.TryGetValue(name, out var v) ? v.ToString("0.000", CultureInfo.InvariantCulture) : "-";

		var misses = string.Join(
			"/",
			new[] { MissKind.Stale, MissKind.Pending, MissKind.UnjudgedAbove, MissKind.NotRetrieved, MissKind.RankedLow }.Select(
				k => t.In(k).Count.ToString(CultureInfo.InvariantCulture)
			)
		);
		return [
			c.Set,
			c.Target,
			c.Queries.ToString(CultureInfo.InvariantCulture),
			Metric("success@1"),
			Metric(metric),
			(t.UnjudgedShare * 100).ToString("0", CultureInfo.InvariantCulture) + "%",
			misses,
		];
	}

	private static string Line(string[] cells, int[] widths) => string.Join("  ", cells.Select((c, i) => c.PadRight(widths[i]))).TrimEnd();
}

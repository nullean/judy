using System.Globalization;
using System.Text;
using Nullean.Judy.Comparing;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Reporting;

/// <summary>Renders scorecards and comparisons as plain text or Markdown. Text carries no colour and no absolute paths.</summary>
public static class ReportWriter
{
	/// <summary>A scorecard as plain text.</summary>
	public static string Text(
		ResultsData results,
		IReadOnlyList<GateResult> gates,
		IReadOnlyList<ResultItem> misses,
		int maxMisses = 10,
		RequiredRankResult? ranks = null
	)
	{
		var sb = new StringBuilder();
		sb.Append("set ").Append(results.Set).Append("  target ").Append(results.Target).Append("  labels ").Append(results.Labels).Append('\n');
		sb.Append("queries ").Append(results.Queries).Append(" (").Append(results.Scorable).Append(" scorable");
		if (results.Errors > 0)
			sb.Append(", ").Append(results.Errors).Append(" FAILED");
		sb.Append(")\n\n");
		Table(sb, "all", results.Scorecard, results.HumanScorecard);
		foreach (var (tag, means) in results.ByTag)
			Table(sb, "tag " + tag, means, null);

		if (gates.Count > 0)
		{
			sb.Append("gates\n");
			foreach (var g in gates)
				sb
					.Append(g.Passed ? "  ok   " : "  FAIL ")
					.Append(g.Gate.Metric.Name)
					.Append(' ')
					.Append(Fmt(g.Actual))
					.Append(g.Passed ? " >= " : " < ")
					.Append(Fmt(g.Gate.Min))
					.Append('\n');
			sb.Append('\n');
		}

		var required = ranks ?? RequiredRankResult.Evaluate(results.Items);
		if (required.Checked > 0 || required.Errors > 0 || required.Unjudged > 0)
		{
			sb.Append("required ranks: ").Append(required.Misses.Count).Append(" of ").Append(required.Checked).Append(" queries missed");
			if (required.Errors > 0)
				sb.Append(" (").Append(required.Errors).Append(" not checked: the search failed)");
			if (required.Unjudged > 0)
				sb.Append(" (").Append(required.Unjudged).Append(" not checked: nothing is judged relevant)");
			sb.Append('\n');
			foreach (var miss in required.Misses.Take(maxMisses))
				sb
					.Append("  MISS ")
					.Append(miss.Q)
					.Append(": needs rank ")
					.Append(miss.RequiredRank)
					.Append(", ")
					.Append(miss.FoundRank is { } found ? "found at rank " + found : "not found")
					.Append('\n');
			if (required.Misses.Count > maxMisses)
				sb.Append("  ... and ").Append(required.Misses.Count - maxMisses).Append(" more\n");
			sb.Append('\n');
		}

		if (results.Errors > 0)
		{
			sb.Append("failed searches\n");
			foreach (var item in results.Items.Where(i => i.Error is not null).Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append(": ").Append(item.Error).Append('\n');
			sb.Append('\n');
		}

		var ranked = misses.Where(m => !m.Stale).ToList();
		var stale = misses.Where(m => m.Stale).ToList();
		if (ranked.Count > 0)
		{
			sb.Append("misses: no relevant result in the top ").Append(results.K).Append(" (").Append(ranked.Count).Append(")\n");
			foreach (var item in ranked.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append('\n');
			if (ranked.Count > maxMisses)
				sb.Append("  ... and ").Append(ranked.Count - maxMisses).Append(" more\n");
		}

		if (stale.Count > 0)
		{
			if (ranked.Count > 0)
				sb.Append('\n');
			sb.Append("stale judgements: every relevant page is missing from the index (").Append(stale.Count).Append(")\n");
			foreach (var item in stale.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append('\n');
			if (stale.Count > maxMisses)
				sb.Append("  ... and ").Append(stale.Count - maxMisses).Append(" more\n");
		}

		return sb.ToString();
	}

	/// <summary>A scorecard as Markdown, for a GitHub step summary.</summary>
	public static string Markdown(
		ResultsData results,
		IReadOnlyList<GateResult> gates,
		IReadOnlyList<ResultItem> misses,
		int maxMisses = 10,
		RequiredRankResult? ranks = null
	)
	{
		var sb = new StringBuilder();
		sb.Append("### ").Append(results.Set).Append(" on ").Append(results.Target).Append("\n\n");
		sb.Append(results.Queries).Append(" queries, ").Append(results.Scorable).Append(" scorable, labels: ").Append(results.Labels);
		if (results.Errors > 0)
			sb.Append(", **").Append(results.Errors).Append(" failed**");
		sb.Append("\n\n| metric | all |");
		foreach (var (tag, _) in results.ByTag)
			sb.Append(" `").Append(tag).Append("` |");
		sb.Append("\n|---|---|");
		foreach (var _ in results.ByTag)
			sb.Append("---|");
		sb.Append('\n');
		foreach (var (metric, value) in results.Scorecard)
		{
			sb.Append("| ").Append(metric).Append(" | ").Append(Fmt(value)).Append(" |");
			foreach (var (_, means) in results.ByTag)
				sb.Append(' ').Append(means.TryGetValue(metric, out var v) ? Fmt(v) : "-").Append(" |");
			sb.Append('\n');
		}

		if (gates.Count > 0)
		{
			sb.Append("\n| gate | value | minimum | |\n|---|---|---|---|\n");
			foreach (var g in gates)
				sb
					.Append("| ")
					.Append(g.Gate.Metric.Name)
					.Append(" | ")
					.Append(Fmt(g.Actual))
					.Append(" | ")
					.Append(Fmt(g.Gate.Min))
					.Append(" | ")
					.Append(g.Passed ? "pass" : "**FAIL**")
					.Append(" |\n");
		}

		var required = ranks ?? RequiredRankResult.Evaluate(results.Items);
		if (required.Checked > 0 || required.Errors > 0 || required.Unjudged > 0)
		{
			sb.Append("\nrequired ranks: **").Append(required.Misses.Count).Append(" of ").Append(required.Checked).Append(" queries missed**");
			if (required.Errors > 0)
				sb.Append(" (").Append(required.Errors).Append(" not checked: the search failed)");
			if (required.Unjudged > 0)
				sb.Append(" (").Append(required.Unjudged).Append(" not checked: nothing is judged relevant)");
			sb.Append('\n');
			if (required.Misses.Count > 0)
			{
				sb.Append("\n| query | required rank | found |\n|---|---|---|\n");
				foreach (var miss in required.Misses.Take(maxMisses))
					sb
						.Append("| ")
						.Append(miss.Q.Replace("|", "\\|", StringComparison.Ordinal))
						.Append(" | ")
						.Append(miss.RequiredRank)
						.Append(" | ")
						.Append(miss.FoundRank is { } found ? found.ToString(CultureInfo.InvariantCulture) : "not found")
						.Append(" |\n");
				if (required.Misses.Count > maxMisses)
					sb.Append("\n... and ").Append(required.Misses.Count - maxMisses).Append(" more\n");
			}
		}

		var ranked = misses.Where(m => !m.Stale).ToList();
		var stale = misses.Where(m => m.Stale).ToList();
		if (ranked.Count > 0)
		{
			sb
				.Append("\n<details><summary>")
				.Append(ranked.Count)
				.Append(" queries with no relevant result in the top ")
				.Append(results.K)
				.Append("</summary>\n\n");
			foreach (var item in ranked.Take(maxMisses))
				sb.Append("- ").Append(item.Q).Append('\n');
			sb.Append("\n</details>\n");
		}

		if (stale.Count > 0)
		{
			sb.Append("\n<details><summary>").Append(stale.Count).Append(" stale judgements: every relevant page is missing from the index</summary>\n\n");
			foreach (var item in stale.Take(maxMisses))
				sb.Append("- ").Append(item.Q).Append('\n');
			sb.Append("\n</details>\n");
		}

		return sb.ToString();
	}

	/// <summary>A comparison as plain text.</summary>
	public static string Text(Comparison c)
	{
		var sb = new StringBuilder();
		sb
			.Append(c.Metric)
			.Append(": ")
			.Append(c.BaselineTarget)
			.Append(" -> ")
			.Append(c.CandidateTarget)
			.Append(" over ")
			.Append(c.Paired)
			.Append(" paired queries\n");
		sb.Append("  mean ").Append(Fmt(c.BaselineMean)).Append(" -> ").Append(Fmt(c.CandidateMean)).Append("  (").Append(Signed(c.MeanDelta)).Append(")\n");
		sb.Append("  ").Append(c.Wins).Append(" better, ").Append(c.Ties).Append(" same, ").Append(c.Losses).Append(" worse");
		if (c.PValue is { } p)
			sb
				.Append("   p = ")
				.Append(p.ToString("0.####", CultureInfo.InvariantCulture))
				.Append(p < 0.05 ? " (a real difference at 5%)" : " (not distinguishable from noise)");
		sb.Append('\n');
		if (c.RequestsChanged > 0)
			sb.Append("  ").Append(c.RequestsChanged).Append(" queries were sent a different search request\n");
		if (c.Unpaired > 0)
			sb.Append("  ").Append(c.Unpaired).Append(" queries could not be paired\n");
		if (c.PartialWarning is not null)
			sb.Append("  NOTE: ").Append(c.PartialWarning).Append('\n');
		if (c.LabelsWarning is not null)
			sb.Append("  WARNING: ").Append(c.LabelsWarning).Append('\n');
		if (c.JudgedWarning is not null)
			sb.Append("  WARNING: ").Append(c.JudgedWarning).Append('\n');
		Deltas(sb, "most improved", c.Improved);
		Deltas(sb, "most regressed", c.Regressed);
		return sb.ToString();
	}

	/// <summary>A comparison as Markdown.</summary>
	public static string Markdown(Comparison c)
	{
		var sb = new StringBuilder();
		sb.Append("### ").Append(c.Metric).Append(": ").Append(c.BaselineTarget).Append(" → ").Append(c.CandidateTarget).Append("\n\n");
		sb
			.Append("mean **")
			.Append(Fmt(c.BaselineMean))
			.Append(" → ")
			.Append(Fmt(c.CandidateMean))
			.Append("** (")
			.Append(Signed(c.MeanDelta))
			.Append(") over ")
			.Append(c.Paired)
			.Append(" queries: ")
			.Append(c.Wins)
			.Append(" better, ")
			.Append(c.Ties)
			.Append(" same, ")
			.Append(c.Losses)
			.Append(" worse");
		if (c.PValue is { } p)
			sb.Append("; p = ").Append(p.ToString("0.####", CultureInfo.InvariantCulture));
		sb.Append('\n');
		if (c.PartialWarning is not null)
			sb.Append("\n> **Note:** ").Append(c.PartialWarning).Append('\n');
		if (c.LabelsWarning is not null)
			sb.Append("\n> **Warning:** ").Append(c.LabelsWarning).Append('\n');
		if (c.JudgedWarning is not null)
			sb.Append("\n> **Warning:** ").Append(c.JudgedWarning).Append('\n');
		foreach (var (title, list) in new[] { ("Most improved", c.Improved), ("Most regressed", c.Regressed) })
		{
			if (list.Count == 0)
				continue;
			sb.Append("\n**").Append(title).Append("**\n\n| query | baseline | candidate | Δ |\n|---|---|---|---|\n");
			foreach (var d in list)
				sb
					.Append("| ")
					.Append(d.Q.Replace("|", "\\|", StringComparison.Ordinal))
					.Append(" | ")
					.Append(Fmt(d.Baseline))
					.Append(" | ")
					.Append(Fmt(d.Candidate))
					.Append(" | ")
					.Append(Signed(d.Delta))
					.Append(" |\n");
		}

		return sb.ToString();
	}

	private static void Table(StringBuilder sb, string title, IReadOnlyDictionary<string, double> means, IReadOnlyDictionary<string, double>? human)
	{
		sb.Append(title).Append('\n');
		var width = means.Keys.Select(k => k.Length).DefaultIfEmpty(0).Max();
		foreach (var (metric, value) in means)
		{
			sb.Append("  ").Append(metric.PadRight(width)).Append("  ").Append(Fmt(value));
			if (human is not null && human.TryGetValue(metric, out var h))
				sb.Append("   (human labels only: ").Append(Fmt(h)).Append(')');
			sb.Append('\n');
		}

		sb.Append('\n');
	}

	private static void Deltas(StringBuilder sb, string title, IReadOnlyList<QueryDelta> all)
	{
		// a change that rounds to 0.000 is rank-order drift between runs, and a list of them reads as a real change
		var list = all.Where(d => Math.Abs(d.Delta) >= 0.0005).ToList();
		if (list.Count == 0)
			return;
		sb.Append('\n').Append(title).Append('\n');
		foreach (var d in list)
			sb
				.Append("  ")
				.Append(Signed(d.Delta).PadLeft(7))
				.Append("  ")
				.Append(Fmt(d.Baseline))
				.Append(" -> ")
				.Append(Fmt(d.Candidate))
				.Append("  ")
				.Append(d.Q)
				.Append('\n');
	}

	private static string Fmt(double? value) => value is { } v ? v.ToString("0.000", CultureInfo.InvariantCulture) : "n/a";

	private static string Signed(double value) => (value >= 0 ? "+" : "") + value.ToString("0.000", CultureInfo.InvariantCulture);
}

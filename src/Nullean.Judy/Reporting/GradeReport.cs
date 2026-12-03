using System.Globalization;
using System.Text;
using Nullean.Judy.Grading;

namespace Nullean.Judy.Reporting;

/// <summary>Renders the answers checked by <c>judy grade</c> as plain text or Markdown. Text carries no colour and no absolute paths.</summary>
public static class GradeReport
{
	/// <summary>The checks as plain text.</summary>
	public static string Text(GradeResults results, IReadOnlyList<AnswerGateResult> gates, int maxMisses = 10)
	{
		var sb = new StringBuilder();
		sb.Append("set ").Append(results.Set).Append("  target ").Append(results.Target);
		if (results.Model is not null)
			sb.Append("  model ").Append(results.Model);
		sb.Append('\n').Append("queries ").Append(results.Queries);
		if (results.Errors > 0)
			sb.Append(" (").Append(results.Errors).Append(" FAILED)");
		sb.Append("\n\n");
		Table(sb, "all", results.Scorecard);
		foreach (var (tag, means) in results.ByTag)
			Table(sb, "tag " + tag, means);

		if (gates.Count > 0)
		{
			sb.Append("gates\n");
			foreach (var g in gates)
				sb
					.Append(g.Passed ? "  ok   " : "  FAIL ")
					.Append(g.Gate.Metric)
					.Append(' ')
					.Append(Fmt(g.Actual))
					.Append(g.Passed ? " >= " : " < ")
					.Append(Fmt(g.Gate.Min))
					.Append('\n');
			sb.Append('\n');
		}

		var missing = results.Items.Where(i => i.Missing.Count > 0).ToList();
		if (missing.Count > 0)
		{
			sb.Append("relevant documents missing from the context (").Append(missing.Count).Append(" queries)\n");
			foreach (var item in missing.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append(": ").Append(string.Join(", ", item.Missing)).Append('\n');
			More(sb, missing.Count, maxMisses);
			sb.Append('\n');
		}

		var bad = results.Items.Where(i => i.BadCitations.Count > 0).ToList();
		if (bad.Count > 0)
		{
			sb.Append("citations that are not in the context (").Append(bad.Count).Append(" queries)\n");
			foreach (var item in bad.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append(": ").Append(string.Join(", ", item.BadCitations)).Append('\n');
			More(sb, bad.Count, maxMisses);
			sb.Append('\n');
		}

		var facts = results.Items.Where(i => i.MissingFacts.Count > 0).ToList();
		if (facts.Count > 0)
		{
			sb.Append("facts the answer does not state (").Append(facts.Count).Append(" queries)\n");
			foreach (var item in facts.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append(": ").Append(string.Join("; ", item.MissingFacts)).Append('\n');
			More(sb, facts.Count, maxMisses);
			sb.Append('\n');
		}

		var claims = results.Items.Where(i => i.ForbiddenClaims.Count > 0).ToList();
		if (claims.Count > 0)
		{
			sb.Append("claims the answer makes and must not (").Append(claims.Count).Append(" queries)\n");
			foreach (var item in claims.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append(": ").Append(string.Join("; ", item.ForbiddenClaims)).Append('\n');
			More(sb, claims.Count, maxMisses);
			sb.Append('\n');
		}

		var answered = results.Items.Where(i => i.Declined == false).ToList();
		if (answered.Count > 0)
		{
			sb.Append("unanswerable queries that got an answer (").Append(answered.Count).Append(")\n");
			foreach (var item in answered.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append('\n');
			More(sb, answered.Count, maxMisses);
			sb.Append('\n');
		}

		var ungrounded = results.Items.Where(i => i.Grounded == false).ToList();
		if (ungrounded.Count > 0)
		{
			sb.Append("answers that the context does not fully support (").Append(ungrounded.Count).Append(")\n");
			foreach (var item in ungrounded.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append('\n');
			More(sb, ungrounded.Count, maxMisses);
			sb.Append('\n');
		}

		var unsupported = results.Items.Where(i => i.UnsupportedCitations.Count > 0).ToList();
		if (unsupported.Count > 0)
		{
			sb.Append("citations that do not support their sentence (").Append(unsupported.Count).Append(" queries)\n");
			foreach (var item in unsupported.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append(": ").Append(string.Join("; ", item.UnsupportedCitations)).Append('\n');
			More(sb, unsupported.Count, maxMisses);
			sb.Append('\n');
		}

		if (results.Incomplete.Count > 0)
		{
			var ungraded = results.Items.Count(i => i.Ungraded.Count > 0);
			sb
				.Append("not graded yet: ")
				.Append(string.Join(", ", results.Incomplete))
				.Append(" (")
				.Append(ungraded)
				.Append(
					" queries). The means leave them out, and a gate on these metrics fails because a mean over part of the queries is no value for it. Run judy grade again, with a higher --max-calls if that capped it.\n\n"
				);
		}

		var errors = results.Items.Where(i => i.Error is not null).ToList();
		if (errors.Count > 0)
		{
			sb.Append("errors, left out of every mean (").Append(errors.Count).Append(")\n");
			foreach (var item in errors.Take(maxMisses))
				sb.Append("  ").Append(item.Q).Append(": ").Append(item.Error).Append('\n');
			More(sb, errors.Count, maxMisses);
		}

		return sb.ToString();
	}

	/// <summary>The checks as Markdown, for a GitHub step summary.</summary>
	public static string Markdown(GradeResults results, IReadOnlyList<AnswerGateResult> gates, int maxMisses = 10)
	{
		var sb = new StringBuilder();
		sb.Append("### ").Append(results.Set).Append(" answers from ").Append(results.Target).Append("\n\n");
		sb.Append(results.Queries).Append(" queries");
		if (results.Model is not null)
			sb.Append(", model: ").Append(results.Model);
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
					.Append(g.Gate.Metric)
					.Append(" | ")
					.Append(Fmt(g.Actual))
					.Append(" | ")
					.Append(Fmt(g.Gate.Min))
					.Append(" | ")
					.Append(g.Passed ? "pass" : "**FAIL**")
					.Append(" |\n");
		}

		Details(
			sb,
			"queries with a relevant document missing from the context",
			[.. results.Items.Where(i => i.Missing.Count > 0).Select(i => (i.Q, string.Join(", ", i.Missing)))],
			maxMisses
		);
		Details(
			sb,
			"queries with a citation that is not in the context",
			[.. results.Items.Where(i => i.BadCitations.Count > 0).Select(i => (i.Q, string.Join(", ", i.BadCitations)))],
			maxMisses
		);
		Details(
			sb,
			"queries with a fact the answer does not state",
			[.. results.Items.Where(i => i.MissingFacts.Count > 0).Select(i => (i.Q, string.Join("; ", i.MissingFacts)))],
			maxMisses
		);
		Details(
			sb,
			"queries with a claim the answer must not make",
			[.. results.Items.Where(i => i.ForbiddenClaims.Count > 0).Select(i => (i.Q, string.Join("; ", i.ForbiddenClaims)))],
			maxMisses
		);
		Details(sb, "unanswerable queries that got an answer", [.. results.Items.Where(i => i.Declined == false).Select(i => (i.Q, "answered"))], maxMisses);
		Details(
			sb,
			"answers that the context does not fully support",
			[.. results.Items.Where(i => i.Grounded == false).Select(i => (i.Q, "not grounded"))],
			maxMisses
		);
		Details(
			sb,
			"queries with a citation that does not support its sentence",
			[.. results.Items.Where(i => i.UnsupportedCitations.Count > 0).Select(i => (i.Q, string.Join("; ", i.UnsupportedCitations)))],
			maxMisses
		);
		if (results.Incomplete.Count > 0)
			sb
				.Append("\nNot graded yet: ")
				.Append(string.Join(", ", results.Incomplete))
				.Append(". The means leave them out, and a gate on these metrics fails.\n");
		Details(sb, "errors, left out of every mean", [.. results.Items.Where(i => i.Error is not null).Select(i => (i.Q, i.Error!))], maxMisses);
		return sb.ToString();
	}

	private static void Details(StringBuilder sb, string title, List<(string Q, string Text)> rows, int max)
	{
		if (rows.Count == 0)
			return;
		sb.Append("\n<details><summary>").Append(rows.Count).Append(' ').Append(title).Append("</summary>\n\n");
		foreach (var (q, text) in rows.Take(max))
			sb.Append("- ").Append(q).Append(": ").Append(text).Append('\n');
		if (rows.Count > max)
			sb.Append("- ... and ").Append(rows.Count - max).Append(" more\n");
		sb.Append("\n</details>\n");
	}

	private static void More(StringBuilder sb, int count, int max)
	{
		if (count > max)
			sb.Append("  ... and ").Append(count - max).Append(" more\n");
	}

	private static void Table(StringBuilder sb, string title, IReadOnlyDictionary<string, double> means)
	{
		sb.Append(title).Append('\n');
		var width = means.Keys.Select(k => k.Length).DefaultIfEmpty(0).Max();
		foreach (var (metric, value) in means)
			sb.Append("  ").Append(metric.PadRight(width)).Append("  ").Append(Fmt(value)).Append('\n');
		sb.Append('\n');
	}

	private static string Fmt(double? value) => value is { } v ? v.ToString("0.000", CultureInfo.InvariantCulture) : "n/a";
}

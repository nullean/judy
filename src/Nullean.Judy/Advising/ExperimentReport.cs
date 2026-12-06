using System.Globalization;
using System.Text;
using Nullean.Judy.Comparing;

namespace Nullean.Judy.Advising;

/// <summary>One set on one target, before and after a change.</summary>
/// <param name="Set">The set's name.</param>
/// <param name="Target">The target spec.</param>
/// <param name="Comparison">The paired comparison, or null when either run failed.</param>
/// <param name="Error">Why there is no comparison, or null.</param>
/// <param name="GateBroke">True when a gate held before the change and fails after it.</param>
public sealed record CellChange(string Set, string Target, Comparison? Comparison, string? Error, bool GateBroke);

/// <summary>Reads the cells of an experiment into a verdict and writes it for a person and for the journal.</summary>
public static class ExperimentReport
{
	/// <summary>A drop is significant when the randomization test says it is unlikely to be noise.</summary>
	public const double Significance = 0.05;

	/// <summary>True when the mean got worse and the paired test says the drop is not noise.</summary>
	public static bool IsRegression(Comparison c) => c.MeanDelta < 0 && c.PValue is { } p && p < Significance;

	/// <summary>True when the mean got better and the paired test says the gain is not noise.</summary>
	public static bool IsImprovement(Comparison c) => c.MeanDelta > 0 && c.PValue is { } p && p < Significance;

	/// <summary>What stops the change being adopted: failed runs, broken gates and significant drops.</summary>
	public static IReadOnlyList<string> Problems(IReadOnlyList<CellChange> changes)
	{
		List<string> problems = [];
		foreach (var c in changes)
		{
			if (c.Error is not null)
				problems.Add($"{c.Set} on {c.Target}: could not be compared: {c.Error}");
			else if (c.GateBroke)
				problems.Add($"{c.Set} on {c.Target}: a gate that held before the change fails now");
			if (c.Comparison is { } cmp && IsRegression(cmp))
				problems.Add(
					string.Create(
						CultureInfo.InvariantCulture,
						$"{c.Set} on {c.Target}: {cmp.Metric} fell {cmp.BaselineMean:0.000} to {cmp.CandidateMean:0.000} (p={cmp.PValue:0.000}), {cmp.Losses} queries worse"
					)
				);
		}

		return problems;
	}

	/// <summary>The verdict as text: the cells that moved, the problems and what to run next.</summary>
	public static string Text(string title, string metric, IReadOnlyList<CellChange> changes, string? configPath)
	{
		var sb = new StringBuilder();
		sb.Append("experiment: ").AppendLine(title);
		string[] header = ["set", "target", metric + " before", "after", "better/same/worse", "p", "verdict"];
		var rows = changes.Select(Row).ToList();
		var widths = header.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
		sb.AppendLine(Line(header, widths));
		foreach (var row in rows)
			sb.AppendLine(Line(row, widths));

		var problems = Problems(changes);
		sb.AppendLine();
		var config = configPath is null ? "" : " --config " + ShellWords.Quote(configPath);
		if (problems.Count == 0)
		{
			var better = changes.Count(c => c.Comparison is { } x && IsImprovement(x));
			sb.AppendLine(
				string.Create(
					CultureInfo.InvariantCulture,
					$"verdict: nothing got significantly worse; {better} of {changes.Count} cells got significantly better."
				)
			);
			sb.AppendLine("next: judy experiment adopt --note \"why this is right\" keeps the change and writes the journal.");
			return sb.ToString();
		}

		sb.AppendLine("verdict: do not adopt yet.");
		foreach (var p in problems)
			sb.Append("  ").AppendLine(p);
		sb.AppendLine();
		sb
			.Append("next: judy compare on the worst cell shows which queries moved. To drop the change, judy experiment reject --note \"why it failed\"")
			.Append(config)
			.AppendLine(".");
		return sb.ToString();
	}

	/// <summary>One journal entry: what was tried, what was decided and the evidence.</summary>
	public static string JournalEntry(DateTimeOffset when, string decision, string title, string? note, string evidence)
	{
		var sb = new StringBuilder();
		sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"## {when:yyyy-MM-dd} {decision}: {title}"));
		sb.AppendLine();
		if (!string.IsNullOrWhiteSpace(note))
		{
			sb.AppendLine(note.Trim());
			sb.AppendLine();
		}

		sb.AppendLine("```text");
		sb.Append(evidence.TrimEnd());
		sb.AppendLine();
		sb.AppendLine("```");
		sb.AppendLine();
		return sb.ToString();
	}

	private static string[] Row(CellChange c)
	{
		if (c.Comparison is not { } x)
			return [c.Set, c.Target, "-", "-", "-", "-", "error"];
		var verdict = IsRegression(x) ? "WORSE" : IsImprovement(x) ? "better" : "same";
		if (c.GateBroke)
			verdict += ", gate broke";
		return [
			c.Set,
			c.Target,
			x.BaselineMean.ToString("0.000", CultureInfo.InvariantCulture),
			x.CandidateMean.ToString("0.000", CultureInfo.InvariantCulture),
			string.Create(CultureInfo.InvariantCulture, $"{x.Wins}/{x.Ties}/{x.Losses}"),
			x.PValue is { } p ? p.ToString("0.000", CultureInfo.InvariantCulture) : "-",
			verdict,
		];
	}

	private static string Line(string[] cells, int[] widths) => string.Join("  ", cells.Select((c, i) => c.PadRight(widths[i]))).TrimEnd();
}

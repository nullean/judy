using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Advising;

/// <summary>What kind of query a miss is, by how it is written. A cheap stand-in for "what the queries have in common".</summary>
public enum QueryShape
{
	/// <summary>Has a token such as <c>indices.put_mapping</c>, <c>v8.1</c> or <c>_source</c>: a name, not language.</summary>
	Identifier,

	/// <summary>Ends with a question mark or starts with a question word.</summary>
	Question,

	/// <summary>One word.</summary>
	OneWord,

	/// <summary>Two or three words.</summary>
	ShortPhrase,

	/// <summary>Four or more words that are not a question.</summary>
	LongPhrase,
}

/// <summary>A miss in one set on one target.</summary>
/// <param name="Set">The set's name.</param>
/// <param name="SetPath">The set file as the person named it.</param>
/// <param name="Target">The target spec.</param>
/// <param name="Query">The triaged query.</param>
public sealed record Miss(string Set, string SetPath, string Target, TriagedQuery Query);

/// <summary>Real misses that share a cause and a shape, with how much fixing them would be worth.</summary>
/// <param name="Kind">NotRetrieved or RankedLow.</param>
/// <param name="Shape">How the queries are written.</param>
/// <param name="Misses">Every miss in the group.</param>
/// <param name="Impact">The sum over the misses of how far the first relevant page is from rank 1, counting a page that is not retrieved as ten ranks away.</param>
public sealed record Issue(MissKind Kind, QueryShape Shape, IReadOnlyList<Miss> Misses, int Impact)
{
	/// <summary>The sets and targets the group touches.</summary>
	public IReadOnlyList<(string Set, string Target)> Cells => [.. Misses.Select(m => (m.Set, m.Target)).Distinct()];
}

/// <summary>Groups the real misses of every cell into issues and ranks them by impact. No model: the groups are by cause and by shape.</summary>
public static class IssuesReport
{
	/// <summary>How far away a relevant page that is not returned counts as being.</summary>
	public const int NotRetrievedGap = 10;

	private static readonly string[] QuestionWords = ["what", "why", "how", "when", "where", "who", "which", "can", "does", "do", "is", "are", "should",];

	/// <summary>The shape of a query.</summary>
	public static QueryShape ShapeOf(string query)
	{
		var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
		if (words.Any(IsIdentifier))
			return QueryShape.Identifier;
		if (query.TrimEnd().EndsWith('?') || (words.Length > 1 && QuestionWords.Contains(words[0], StringComparer.OrdinalIgnoreCase)))
			return QueryShape.Question;
		return words.Length switch
		{
			<= 1 => QueryShape.OneWord,
			<= 3 => QueryShape.ShortPhrase,
			_ => QueryShape.LongPhrase,
		};
	}

	/// <summary>A word with an underscore, a dot inside it, or digits mixed with letters.</summary>
	private static bool IsIdentifier(string word)
	{
		var trimmed = word.Trim('.', ',', ';', ':', '?', '"', '\'', '(', ')');
		return trimmed.Length > 1 &&
			(trimmed.Contains('_', StringComparison.Ordinal) || trimmed.Contains('.', StringComparison.Ordinal) ||
				(trimmed.Any(char.IsDigit) && trimmed.Any(char.IsLetter)));
	}

	/// <summary>The real misses (not retrieved, ranked low) of every cell, grouped by cause and shape, the costliest first.</summary>
	public static IReadOnlyList<Issue> Group(IEnumerable<Miss> misses) =>
		[
			.. misses
				.Where(m => m.Query.Kind is MissKind.NotRetrieved or MissKind.RankedLow)
				.GroupBy(m => (m.Query.Kind, Shape: ShapeOf(m.Query.Q)))
				.Select(g => new Issue(g.Key.Kind, g.Key.Shape, [.. g], g.Sum(m => Gap(m.Query))))
				.OrderByDescending(i => i.Impact)
				.ThenByDescending(i => i.Misses.Count)
				.ThenBy(i => i.Kind)
				.ThenBy(i => i.Shape),
		];

	private static int Gap(TriagedQuery q) => q.FirstTrustedRank is { } rank ? rank - 1 : NotRetrievedGap;

	/// <summary>The report for a person.</summary>
	/// <param name="issues">The grouped issues.</param>
	/// <param name="notReal">How many misses are not real yet: stale, pending review or unjudged above.</param>
	/// <param name="configPath">The <c>--config</c> to repeat in the commands.</param>
	/// <param name="maxIssues">How many issues to list.</param>
	public static string Text(IReadOnlyList<Issue> issues, int notReal, string? configPath, int maxIssues = 8)
	{
		var sb = new StringBuilder();
		var config = configPath is null ? "" : " --config " + ShellWords.Quote(configPath);
		if (issues.Count == 0)
		{
			sb.AppendLine("issues: no real misses. Every miss is either answered or not trustworthy yet.");
			if (notReal > 0)
				sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{notReal} misses are stale, pending review or have unrated pages above them."));
			sb.Append("next: judy status").Append(config).AppendLine(" says which sets to judge or review first.");
			return sb.ToString();
		}

		var real = issues.Sum(i => i.Misses.Count);
		sb.AppendLine(
			string.Create(
				CultureInfo.InvariantCulture,
				$"issues: {real} real misses in {issues.Count} groups, costliest first (impact = ranks from the top, summed)"
			)
		);
		if (notReal > 0)
			sb.AppendLine(
				string.Create(
					CultureInfo.InvariantCulture,
					$"{notReal} more misses are not real yet (stale, pending review or unrated above): judy status says how to settle them."
				)
			);
		sb.AppendLine();
		var n = 0;
		foreach (var issue in issues.Take(maxIssues))
		{
			n++;
			var cells = issue.Cells;
			sb.AppendLine(
				string.Create(
					CultureInfo.InvariantCulture,
					$"{n}. {Kind(issue.Kind)}, {Shape(issue.Shape)}: {issue.Misses.Count} queries in {cells.Count} cells, impact {issue.Impact}"
				)
			);
			foreach (var (set, target) in cells.Take(4))
				sb.Append("     ").Append(set).Append(" on ").AppendLine(target);
			if (cells.Count > 4)
				sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"     … {cells.Count - 4} more cells"));
			foreach (var m in issue.Misses.OrderByDescending(m => Gap(m.Query)).Take(3))
				sb.Append("     e.g. \"").Append(m.Query.Q).AppendLine("\"");
			sb.Append("     ").AppendLine(Diagnose(issue, config));
		}

		if (issues.Count > maxIssues)
			sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"… {issues.Count - maxIssues} smaller groups (--max-issues to see them)"));
		sb.AppendLine();
		sb.AppendLine(
			"next: run the first command above, without --dry-run once the count looks right. The model sees the group's queries together, which says more than one query at a time."
		);
		return sb.ToString();
	}

	/// <summary>The report for a program.</summary>
	public static JsonObject Json(IReadOnlyList<Issue> issues, int notReal, string? configPath)
	{
		var list = new JsonArray();
		foreach (var issue in issues)
		{
			var queries = new JsonArray();
			foreach (var m in issue.Misses)
				queries.Add((JsonNode)new JsonObject { ["set"] = m.Set, ["target"] = m.Target, ["id"] = m.Query.Id, ["q"] = m.Query.Q });
			list.Add(
				(JsonNode)new JsonObject
				{
					["kind"] = issue.Kind == MissKind.NotRetrieved ? "not_retrieved" : "ranked_low",
					["shape"] = Shape(issue.Shape),
					["impact"] = issue.Impact,
					["queries"] = queries,
					["diagnose"] = Diagnose(issue, configPath is null ? "" : " --config " + ShellWords.Quote(configPath)),
				}
			);
		}

		return new JsonObject { ["issues"] = list, ["not_real"] = notReal };
	}

	/// <summary>The diagnose command for the issue's costliest cell: its worst queries together.</summary>
	private static string Diagnose(Issue issue, string config)
	{
		var (set, target) = issue.Misses.GroupBy(m => (m.Set, m.Target)).OrderByDescending(g => g.Sum(m => Gap(m.Query))).First().Key;
		var cell = issue.Misses.Where(m => m.Set == set && m.Target == target).OrderByDescending(m => Gap(m.Query)).Take(5).ToList();
		var ids = string.Join(" ", cell.Select(m => "--query " + ShellWords.Quote(m.Query.Id)));
		return $"judy diagnose {ShellWords.Quote(cell[0].SetPath)} --target {ShellWords.Quote(target)}{config} {ids} --dry-run";
	}

	private static string Kind(MissKind kind) => kind == MissKind.NotRetrieved ? "not retrieved (matching)" : "ranked low (ranking)";

	private static string Shape(QueryShape shape) => shape switch
	{
		QueryShape.Identifier => "names and identifiers",
		QueryShape.Question => "questions",
		QueryShape.OneWord => "one word",
		QueryShape.ShortPhrase => "two or three words",
		_ => "long phrases",
	};
}

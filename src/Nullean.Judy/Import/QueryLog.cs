using System.Globalization;

namespace Nullean.Judy.Import;

/// <summary>A query from a log and how often it was searched.</summary>
/// <param name="Text">The query as first written, with whitespace collapsed.</param>
/// <param name="Count">How many times it appeared, or the count the log gave.</param>
public sealed record LoggedQuery(string Text, long Count);

/// <summary>Reads a query log: one query per line, optionally with a count (<c>query&lt;TAB&gt;count</c> or <c>query,count</c>).</summary>
public static class QueryLog
{
	/// <summary>Queries longer than this are pasted text, not searches.</summary>
	public const int MaxLength = 200;

	/// <summary>
	/// Reads the log, merges queries that differ only in case or spacing (adding their counts), drops those under
	/// <paramref name="minCount"/>, and returns the most searched first, then in order of appearance.
	/// </summary>
	/// <param name="text">The log.</param>
	/// <param name="minCount">The fewest searches a query needs.</param>
	/// <param name="max">The most queries to return, or 0 for all.</param>
	public static IReadOnlyList<LoggedQuery> Parse(string text, long minCount = 1, int max = 0)
	{
		var seen = new Dictionary<string, (string Text, long Count, int Order)>(StringComparer.OrdinalIgnoreCase);
		var order = 0;
		foreach (var raw in text.Split('\n'))
		{
			var (query, count) = Split(raw.Trim('\r', ' ', '\t'));
			query = string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
			if (query.Length is 0 or > MaxLength)
				continue;
			seen[query] = seen.TryGetValue(query, out var existing) ? (existing.Text, existing.Count + count, existing.Order) : (query, count, order++);
		}

		var ranked = seen
			.Values
			.Where(v => v.Count >= minCount)
			.OrderByDescending(v => v.Count)
			.ThenBy(v => v.Order)
			.Select(v => new LoggedQuery(v.Text, v.Count));
		return [.. max > 0 ? ranked.Take(max) : ranked];
	}

	private static (string Query, long Count) Split(string line)
	{
		var tab = line.LastIndexOf('\t');
		if (tab > 0 && long.TryParse(line[(tab + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var tabbed))
			return (line[..tab], tabbed);
		var comma = line.LastIndexOf(',');
		if (comma > 0 && long.TryParse(line[(comma + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var csv))
			return (line[..comma].Trim().Trim('"'), csv);
		return (line.Trim('"'), 1);
	}
}

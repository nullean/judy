using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Nullean.Judy.Metrics;
using Nullean.Judy.Model;

namespace Nullean.Judy.Import;

/// <summary>
/// Converts the two earlier relevance harnesses' judgement lists into judgement sets. Both counted a hit on any listed
/// page as success, so every listed page becomes a top-grade rating: Success and MRR then behave as before, while nDCG and
/// recall now also reward returning all of the equally valid pages.
/// </summary>
public static class Importers
{
	/// <summary>The grade given to every page the old formats listed.</summary>
	public const int ImportedGrade = 3;

	/// <summary>
	/// Reads one docs-builder relevance set (<c>{name, description, floors, queries[{q, urls}]}</c>). A floor per search path
	/// becomes gates named after the path: <c>first</c> is Success@1 and <c>top3</c> is Success@3. The queries carry no tags: the
	/// set's name is already on the set and on every result, so tagging each query with it would only repeat it.
	/// </summary>
	/// <exception cref="FormatException">The JSON is not a relevance set.</exception>
	public static JudgementSet FromDocsBuilder(string json, string fallbackName)
	{
		JsonNode root;
		try
		{
			root = JsonNode.Parse(json) ?? throw new FormatException("The file is empty.");
		}
		catch (System.Text.Json.JsonException e)
		{
			throw new FormatException($"The file is not valid JSON: {e.Message}", e);
		}

		var name = root["name"]?.GetValue<string>() ?? fallbackName;
		List<Gate> gates = [];
		if (root["floors"] is JsonObject floors)
		{
			foreach (var (path, floor) in floors)
			{
				if (floor?["first"] is { } first)
					gates.Add(new Gate(path, new MetricSpec(MetricKind.Success, 1), first.GetValue<double>()));
				if (floor?["top3"] is { } top3)
					gates.Add(new Gate(path, new MetricSpec(MetricKind.Success, 3), top3.GetValue<double>()));
			}
		}

		List<JudgedQuery> queries = [];
		HashSet<string> seen = [with(StringComparer.Ordinal)];
		foreach (var item in root["queries"]?.AsArray() ?? throw new FormatException("The set has no queries."))
		{
			var q = item?["q"]?.GetValue<string>() ?? throw new FormatException("A query has no q.");
			if (!seen.Add(q))
				continue;
			List<KeyValuePair<string, int>> ratings = [];
			foreach (var url in item["urls"]?.AsArray() ?? [])
				ratings.Add(new(url!.GetValue<string>(), ImportedGrade));
			queries.Add(new JudgedQuery { Id = q, Q = q, Ratings = ratings });
		}

		return new JudgementSet { Name = name, Description = root["description"]?.GetValue<string>(), Gates = gates, Queries = queries, };
	}

	/// <summary>
	/// Reads website-search's <c>judgements.csv</c> (<c>query, expected_path, alternate_paths, source, mode, required_rank</c>;
	/// columns are found by header name). The expected path and the pipe-separated alternates are all top-grade. The source and mode
	/// become tags, as <c>source:gsc-top-url</c> and <c>surface:typeahead</c>, and a required rank becomes the query's <c>required_rank</c>.
	/// The mode column names the search surface, so its tag is <c>surface:</c>: the <c>mode:</c> tags are judy's own and name the retrieval mode.
	/// </summary>
	/// <exception cref="FormatException">The CSV has no header with query and expected_path columns.</exception>
	public static JudgementSet FromWebsiteSearch(string csv, string name)
	{
		var rows = ParseCsv(csv);
		if (rows.Count == 0)
			throw new FormatException("The file is empty.");
		var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();

		int Col(string h) => header.IndexOf(h);

		var q = Col("query");
		var expected = Col("expected_path");
		if (q < 0 || expected < 0)
			throw new FormatException("The header needs query and expected_path columns.");
		var alternates = Col("alternate_paths");
		var source = Col("source");
		var mode = Col("mode");
		var rank = Col("required_rank");

		string Cell(List<string> row, int col) => col >= 0 && col < row.Count ? row[col].Trim() : "";

		List<JudgedQuery> queries = [];
		Dictionary<string, int> idCount = [with(StringComparer.Ordinal)];
		foreach (var row in rows.Skip(1).Where(r => r.Any(c => c.Length > 0)))
		{
			var text = Cell(row, q);
			if (text.Length == 0)
				continue;
			// the same query can appear on several rows (different expected pages): keep each, with a distinct id
			idCount[text] = idCount.GetValueOrDefault(text) + 1;
			var id = idCount[text] == 1 ? text : $"{text} #{idCount[text]}";
			List<KeyValuePair<string, int>> ratings = [new(Cell(row, expected), ImportedGrade)];
			foreach (var alt in Cell(row, alternates).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				if (ratings.All(r => r.Key != alt))
					ratings.Add(new(alt, ImportedGrade));
			}

			List<string> tags = [];
			if (Cell(row, source) is { Length: > 0 } s)
				tags.Add("source:" + s);
			if (Cell(row, mode) is { Length: > 0 } m)
				tags.Add("surface:" + m);
			int? requiredRank = null;
			if (Cell(row, rank) is { Length: > 0 } r)
				requiredRank = int.TryParse(r, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1
					? n
					: throw new FormatException($"The required_rank '{r}' of query '{text}' must be a whole number of 1 or more.");
			queries.Add(new JudgedQuery { Id = id, Q = text, Tags = tags, RequiredRank = requiredRank, Ratings = ratings });
		}

		return new JudgementSet
		{
			Name = name,
			Description = "Imported from website-search judgements.csv.",
			K = Math.Max(10, queries.Select(x => x.RequiredRank ?? 0).DefaultIfEmpty(0).Max()),
			Queries = queries
		};
	}

	/// <summary>Reads CSV with quoted fields, doubled quotes and newlines inside quotes.</summary>
	public static List<List<string>> ParseCsv(string text)
	{
		List<List<string>> rows = [];
		List<string> row = [];
		var field = new StringBuilder();
		var inQuotes = false;
		for (var i = 0; i < text.Length; i++)
		{
			var c = text[i];
			if (inQuotes)
			{
				if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
				{
					field.Append('"');
					i++;
				}
				else if (c == '"')
				{
					inQuotes = false;
				}
				else
				{
					field.Append(c);
				}

				continue;
			}

			switch (c)
			{
				case '"':
					inQuotes = true;
					break;
				case ',':
					row.Add(field.ToString());
					field.Clear();
					break;
				case '\r':
					break;
				case '\n':
					row.Add(field.ToString());
					field.Clear();
					rows.Add(row);
					row = [];
					break;
				default:
					field.Append(c);
					break;
			}
		}

		if (inQuotes)
			throw new FormatException("A quoted field is never closed.");
		if (field.Length > 0 || row.Count > 0)
		{
			row.Add(field.ToString());
			rows.Add(row);
		}

		return rows;
	}

	/// <summary>A file-name-safe version of a set name.</summary>
	public static string FileStem(string name)
	{
		var sb = new StringBuilder();
		foreach (var c in name.ToLowerInvariant())
			sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-');
		return sb.ToString().Trim('-') is { Length: > 0 } stem ? stem : "set";
	}

	internal static string Format(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}

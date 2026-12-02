using System.Globalization;
using System.Text;
using Nullean.Judy.Model;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Trec;

/// <summary>Reads and writes TREC files, so a run can be checked with trec_eval or ranx and old qrels imported.</summary>
public static class TrecFormats
{
	/// <summary>Reads topics, one per line: the query id, then whitespace, then the query text. Blank lines and lines starting with # are skipped.</summary>
	public static IReadOnlyList<KeyValuePair<string, string>> ReadTopics(string text)
	{
		var topics = new List<KeyValuePair<string, string>>();
		foreach (var raw in Lines(text))
		{
			var split = raw.IndexOfAny([' ', '\t']);
			if (split <= 0)
				throw new FormatException($"A topic line needs a query id and the query text: '{Clip(raw)}'.");
			topics.Add(new(raw[..split], raw[(split + 1)..].Trim()));
		}

		return topics;
	}

	/// <summary>Reads qrels: <c>query-id iteration doc-id grade</c>.</summary>
	public static IReadOnlyList<(string Query, string Doc, int Grade)> ReadQrels(string text)
	{
		var list = new List<(string, string, int)>();
		foreach (var raw in Lines(text))
		{
			var parts = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length != 4 || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var grade))
				throw new FormatException($"A qrels line is 'query-id iteration doc-id grade': '{Clip(raw)}'.");
			list.Add((parts[0], parts[2], grade));
		}

		return list;
	}

	/// <summary>Builds a judgement set from topics and qrels. Judged queries missing from the topics keep their id as the text.</summary>
	public static JudgementSet ToSet(string name, string topics, string qrels, int k = 10)
	{
		var text = ReadTopics(topics).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
		var byQuery = ReadQrels(qrels).GroupBy(r => r.Query, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
		var queries = new List<JudgedQuery>();
		foreach (var id in text.Keys.Concat(byQuery.Keys).Distinct(StringComparer.Ordinal))
		{
			var ratings = new List<KeyValuePair<string, int>>();
			foreach (var (_, doc, grade) in byQuery.GetValueOrDefault(id) ?? [])
				ratings.Add(new(doc, grade));
			queries.Add(new JudgedQuery { Id = id, Q = text.GetValueOrDefault(id) ?? id, Ratings = ratings });
		}

		return new JudgementSet { Name = name, K = k, Queries = queries };
	}

	/// <summary>Writes the set's topics: <c>id TAB query</c>.</summary>
	public static string WriteTopics(JudgementSet set) => string.Concat(set.Queries.Select(q => $"{q.Id}\t{q.Q.ReplaceLineEndings(" ")}\n"));

	/// <summary>Writes the set's qrels.</summary>
	public static string WriteQrels(JudgementSet set) =>
		string.Concat(set.Queries.SelectMany(q => q.Ratings.Select(r => $"{q.Id} 0 {r.Key} {r.Value.ToString(CultureInfo.InvariantCulture)}\n")));

	/// <summary>Writes a run in trec_eval's format: <c>query-id Q0 doc-id rank score tag</c>. A missing engine score becomes a descending one so the order is kept.</summary>
	public static string WriteRun(RunResult run, string tag)
	{
		var sb = new StringBuilder();
		foreach (var query in run.Queries)
		{
			for (var i = 0; i < query.Hits.Count; i++)
			{
				var hit = query.Hits[i];
				var score = hit.Score ?? (query.Hits.Count - i);
				sb
					.Append(query.Query.Id)
					.Append(" Q0 ")
					.Append(hit.Id)
					.Append(' ')
					.Append(i + 1)
					.Append(' ')
					.Append(score.ToString("0.######", CultureInfo.InvariantCulture))
					.Append(' ')
					.Append(tag)
					.Append('\n');
			}
		}

		return sb.ToString();
	}

	/// <summary>Writes the run behind a results file, taking document ids from its marks.</summary>
	public static string WriteRun(ResultsData results, string tag)
	{
		var sb = new StringBuilder();
		foreach (var item in results.Items)
		{
			for (var i = 0; i < item.Hits.Count; i++)
			{
				var mark = item.Hits[i];
				var id = mark[(mark.IndexOf(' ', StringComparison.Ordinal) + 1)..];
				sb
					.Append(item.Id)
					.Append(" Q0 ")
					.Append(id)
					.Append(' ')
					.Append(i + 1)
					.Append(' ')
					.Append((item.Hits.Count - i).ToString(CultureInfo.InvariantCulture))
					.Append(' ')
					.Append(tag)
					.Append('\n');
			}
		}

		return sb.ToString();
	}

	/// <summary>Reads a run: the documents per query id in rank order. Ranks and scores order them; equal ranks keep file order.</summary>
	public static IReadOnlyDictionary<string, IReadOnlyList<Hit>> ReadRun(string text)
	{
		Dictionary<string, List<(int Rank, double Score, int Line, Hit Hit)>> raw = [with(StringComparer.Ordinal)];
		var line = 0;
		foreach (var row in Lines(text))
		{
			line++;
			var parts = row.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
			if (
				parts.Length < 5 || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rank) ||
				!double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
			)
				throw new FormatException($"A run line is 'query-id Q0 doc-id rank score tag': '{Clip(row)}'.");
			if (!raw.TryGetValue(parts[0], out var list))
				raw[parts[0]] = list = [];
			list.Add((rank, score, line, new Hit(parts[2], null, null, score)));
		}

		Dictionary<string, IReadOnlyList<Hit>> result = [with(StringComparer.Ordinal)];
		foreach (var (query, list) in raw)
			result[query] = [.. list.OrderBy(e => e.Rank).ThenByDescending(e => e.Score).ThenBy(e => e.Line).Select(e => e.Hit)];
		return result;
	}

	private static IEnumerable<string> Lines(string text) =>
		text.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#');

	private static string Clip(string text) => text.Length <= 80 ? text : text[..80] + "...";
}

/// <summary>A target that answers from a TREC run file instead of searching: score judgements offline, or replay an earlier run.</summary>
public sealed class RunFileTarget(string name, IReadOnlyDictionary<string, IReadOnlyList<Hit>> run) : ISearchTarget
{
	/// <inheritdoc />
	public string Name { get; } = name;

	/// <summary>Loads a run file.</summary>
	public static RunFileTarget Load(string name, string path) => new(name, TrecFormats.ReadRun(File.ReadAllText(path)));

	/// <inheritdoc />
	public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
	{
		var id = request.QueryId ?? request.Query;
		IReadOnlyList<Hit> hits = run.TryGetValue(id, out var found) ? found : [];
		return Task.FromResult(new SearchOutcome(hits, null));
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

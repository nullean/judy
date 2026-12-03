using Nullean.Judy.Running;
using Nullean.Judy.Yaml;

namespace Nullean.Judy.Scoring;

/// <summary>One query in a results file.</summary>
/// <param name="Id">The query id.</param>
/// <param name="Q">The query text.</param>
/// <param name="RequestHash">A short hash of the search request, when the target exposed it.</param>
/// <param name="Error">Why the search failed, if it did.</param>
/// <param name="FirstRelevantRank">The rank of the first relevant document, or null.</param>
/// <param name="Metrics">The query's metrics by name.</param>
/// <param name="Mode">How the query was retrieved: lexical, semantic, hybrid or unknown.</param>
/// <param name="Hits">The returned documents as marks, such as <c>3 /docs/a</c>.</param>
/// <param name="Stale">True when every relevant document of the query is missing from the index.</param>
/// <param name="RequiredRank">The rank the first relevant document must reach, or null when the query is not checked.</param>
/// <param name="Unjudged">True when the query has a required rank but nothing is judged relevant for it, so the rank cannot be checked.</param>
public sealed record ResultItem(
	string Id,
	string Q,
	string? RequestHash,
	string? Error,
	int? FirstRelevantRank,
	IReadOnlyDictionary<string, double> Metrics,
	IReadOnlyList<string> Hits,
	string? Mode = null,
	bool Stale = false,
	int? RequiredRank = null,
	bool Unjudged = false
);

/// <summary>A run in the form of <c>{set}.{target}.results.yaml</c>: the run artifact, the baseline for a comparison and the file to snapshot.</summary>
public sealed class ResultsData
{
	/// <summary>The set's name.</summary>
	public required string Set { get; init; }

	/// <summary>The target's name.</summary>
	public required string Target { get; init; }

	/// <summary>The depth.</summary>
	public required int K { get; init; }

	/// <summary>Which labels were in force: <c>human</c> or <c>human+llm</c>.</summary>
	public required string Labels { get; init; }

	/// <summary>The number of queries.</summary>
	public required int Queries { get; init; }

	/// <summary>The number of queries that counted in the means.</summary>
	public required int Scorable { get; init; }

	/// <summary>The number of queries whose search failed.</summary>
	public required int Errors { get; init; }

	/// <summary>The number of queries whose relevant documents are all missing from the index. They still count in the means.</summary>
	public int Stale { get; init; }

	/// <summary>The overall means by metric name.</summary>
	public required IReadOnlyDictionary<string, double> Scorecard { get; init; }

	/// <summary>The same means for the human labels alone, present when LLM labels were in force.</summary>
	public IReadOnlyDictionary<string, double>? HumanScorecard { get; init; }

	/// <summary>The means per tag, with the query count under <c>queries</c>.</summary>
	public IReadOnlyList<KeyValuePair<string, IReadOnlyDictionary<string, double>>> ByTag { get; init; } = [];

	/// <summary>True when the run covered only some queries of the set, because a filter chose them. Its means and counts are not those of the whole set.</summary>
	public bool Partial { get; init; }

	/// <summary>Each query.</summary>
	public required IReadOnlyList<ResultItem> Items { get; init; }

	/// <summary>Builds the data from a scored run. <paramref name="human"/> is the scorecard over human labels alone, when <paramref name="card"/> used more.</summary>
	public static ResultsData From(RunResult run, Scorecard card, string labels, Scorecard? human = null) => From(run, card, labels, human, false);

	/// <summary>Builds the data from a scored run, marking it <paramref name="partial"/> when a filter chose its queries.</summary>
	public static ResultsData From(RunResult run, Scorecard card, string labels, Scorecard? human, bool partial) =>
		new()
		{
			Set = run.SetName,
			Target = run.TargetName,
			K = run.K,
			Labels = labels,
			Queries = card.Queries.Count,
			Scorable = card.Queries.Count - card.Unscorable,
			Errors = card.Errors,
			Stale = card.Queries.Count(q => q.Run.Stale),
			Scorecard = card.Overall.Means,
			HumanScorecard = human?.Overall.Means,
			Partial = partial,
			ByTag = [.. card.ByTag.Select(t => new KeyValuePair<string, IReadOnlyDictionary<string, double>>(t.Key, t.Value.Means))],
			Items =
			[
				.. card.Queries.Select(
					s => new ResultItem(
						s.Run.Query.Id,
						s.Run.Query.Q,
						s.Run.RequestHash,
						s.Run.Error,
						s.FirstRelevantRank,
						s.Metrics,
						s.Marks,
						s.Run.Mode,
						s.Run.Stale,
						s.RequiredRank,
						s.RequiredRank is not null && !s.Scorable
					)
				),
			],
		};

	/// <summary>The same run restricted to some queries, for comparing a part of a set (the means in <see cref="Scorecard"/> are left as they were).</summary>
	public ResultsData Only(IReadOnlySet<string> ids) =>
		new()
		{
			Set = Set,
			Target = Target,
			K = K,
			Labels = Labels,
			Queries = Items.Count(i => ids.Contains(i.Id)),
			Scorable = Scorable,
			Errors = Errors,
			Stale = Items.Count(i => ids.Contains(i.Id) && i.Stale),
			Partial = Partial,
			Scorecard = Scorecard,
			HumanScorecard = HumanScorecard,
			ByTag = ByTag,
			Items = [.. Items.Where(i => ids.Contains(i.Id))],
		};

	/// <summary>Writes the results as YAML.</summary>
	public string ToYaml()
	{
		var root = new YamlMap()
			.Add("set", Set)
			.Add("target", Target)
			.Add("k", K)
			.Add("labels", Labels)
			.Add("queries", Queries)
			.Add("scorable", Scorable)
			.Add("errors", Errors);
		if (Partial)
			root.Add("filtered", true);
		if (Stale > 0)
			root.Add("stale", Stale);
		root.Add("scorecard", Means(Scorecard));
		if (HumanScorecard is not null)
			root.Add("scorecard_human", Means(HumanScorecard));
		if (ByTag.Count > 0)
		{
			var tags = new YamlMap();
			foreach (var (tag, means) in ByTag)
				tags.Add(tag, Means(means));
			root.Add("by_tag", tags);
		}

		var items = new YamlSeq();
		foreach (var item in Items)
		{
			var map = new YamlMap().Add("id", item.Id);
			if (item.Id != item.Q)
				map.Add("q", item.Q);
			if (item.RequestHash is not null)
				map.Add("request", item.RequestHash);
			if (item.Mode is not null)
				map.Add("mode", item.Mode);
			if (item.Error is not null)
				map.Add("error", item.Error);
			if (item.Stale)
				map.Add("stale", true);
			if (item.RequiredRank is { } required)
				map.Add("required_rank", required);
			if (item.Unjudged)
				map.Add("unjudged", true);
			if (item.FirstRelevantRank is { } first)
				map.Add("first", first);
			map.Add("metrics", Means(item.Metrics));
			var hits = new YamlSeq();
			foreach (var hit in item.Hits)
				hits.Add(hit);
			map.Add("hits", hits);
			items.Add(map);
		}

		root.Add("results", items);
		return YamlText.Write(root);
	}

	/// <summary>Reads a results file.</summary>
	/// <exception cref="FormatException">The text is not a results file.</exception>
	public static ResultsData Parse(string yaml)
	{
		var root = YamlText.Parse(yaml).AsMap("The results file") ?? throw new FormatException("The results file is empty.");

		// a grade results file has no depth: it has the shape of the results of judy grade, which compare reads the same way
		if (root["k"] is null && root["labels"] is null)
			return Grading.GradeResults.Parse(yaml).ToResultsData();

		string Need(string key) => root[key].AsString(key) ?? throw new FormatException($"The results file has no '{key}'.");

		int NeedInt(string key) => root[key].AsInt(key) ?? throw new FormatException($"The results file has no '{key}'.");

		var tags = new List<KeyValuePair<string, IReadOnlyDictionary<string, double>>>();
		foreach (var (tag, node) in root["by_tag"].AsMap("by_tag")?.Entries ?? [])
			tags.Add(new(tag, ReadMeans(node, $"by_tag.{tag}")));

		var items = new List<ResultItem>();
		foreach (var node in root["results"].AsSeq("results")?.Items ?? [])
		{
			var map = node.AsMap("A result") ?? throw new FormatException("A result is empty.");
			var id = map["id"].AsString("id") ?? throw new FormatException($"A result on line {map.Line} has no id.");
			items.Add(
				new ResultItem(
					id,
					map["q"].AsString("q") ?? id,
					map["request"].AsString("request"),
					map["error"].AsString("error"),
					map["first"].AsInt("first"),
					ReadMeans(map["metrics"], "metrics"),
					map["hits"].AsStringList("hits"),
					map["mode"].AsString("mode"),
					map["stale"].AsBool("stale") ?? false,
					ReadRequiredRank(map["required_rank"], id, map.Line),
					map["unjudged"].AsBool("unjudged") ?? false
				)
			);
		}

		return new ResultsData
		{
			Set = Need("set"),
			Target = Need("target"),
			K = NeedInt("k"),
			Labels = Need("labels"),
			Queries = NeedInt("queries"),
			Scorable = NeedInt("scorable"),
			Errors = NeedInt("errors"),
			Stale = root["stale"].AsInt("stale") ?? 0,
			Partial = root["filtered"].AsBool("filtered") ?? false,
			Scorecard = ReadMeans(root["scorecard"], "scorecard"),
			HumanScorecard = root["scorecard_human"] is { } human ? ReadMeans(human, "scorecard_human") : null,
			ByTag = tags,
			Items = items,
		};
	}

	/// <summary>Reads a results file from disk.</summary>
	public static ResultsData Load(string path)
	{
		try
		{
			return Parse(File.ReadAllText(path));
		}
		catch (FormatException e)
		{
			throw new FormatException($"{path}: {e.Message}", e);
		}
	}

	private static int? ReadRequiredRank(YamlNode? node, string id, int line)
	{
		var rank = node.AsInt("required_rank");
		return rank is < 1 ? throw new FormatException($"The result '{id}' (line {line}) has a required_rank of {rank}; it must be 1 or more.") : rank;
	}

	private static YamlMap Means(IReadOnlyDictionary<string, double> values)
	{
		var map = new YamlMap();
		foreach (var (name, value) in values)
			map.Add(name, value);
		return map;
	}

	private static Dictionary<string, double> ReadMeans(YamlNode? node, string what)
	{
		Dictionary<string, double> result = [with(StringComparer.Ordinal)];
		foreach (var (name, value) in node.AsMap(what)?.Entries ?? [])
		{
			if (value.AsDouble($"{what}.{name}") is { } number)
				result[name] = number;
		}

		return result;
	}
}

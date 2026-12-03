using System.Globalization;
using Nullean.Judy.Metrics;
using Nullean.Judy.Yaml;

namespace Nullean.Judy.Model;

/// <summary>A minimum a metric must reach on a target for a run to pass.</summary>
/// <param name="Target">The target name the gate applies to, or <c>*</c> for every target.</param>
/// <param name="Metric">The metric, such as <c>ndcg@10</c>.</param>
/// <param name="Min">The lowest acceptable value.</param>
public sealed record Gate(string Target, MetricSpec Metric, double Min);

/// <summary>A query with the documents people judged relevant to it.</summary>
public sealed class JudgedQuery
{
	/// <summary>A stable key; defaults to the query text.</summary>
	public required string Id { get; init; }

	/// <summary>What the user typed.</summary>
	public required string Q { get; init; }

	/// <summary>What the user wanted, for the LLM judge. Never sent to the search target.</summary>
	public string? Intent { get; init; }

	/// <summary>Labels the metrics are also reported by, such as <c>tuned</c> and <c>held-out</c>.</summary>
	public IReadOnlyList<string> Tags { get; init; } = [];

	/// <summary>The rank the first relevant result must reach, or null to fall back to the set's <see cref="JudgementSet.RequiredRank"/>.</summary>
	public int? RequiredRank { get; init; }

	/// <summary>Document id to grade, in the order written.</summary>
	public IReadOnlyList<KeyValuePair<string, int>> Ratings { get; init; } = [];
}

/// <summary>A set of judged queries: <c>*.judgements.yaml</c>.</summary>
public sealed class JudgementSet
{
	/// <summary>The set's name.</summary>
	public required string Name { get; init; }

	/// <summary>What the set measures and how it was made.</summary>
	public string? Description { get; init; }

	/// <summary>The depth metrics are cut off at, and how many results a target is asked for.</summary>
	public int K { get; init; } = 10;

	/// <summary>The lowest grade that counts as relevant for the binary metrics.</summary>
	public int Threshold { get; init; } = RankingMetrics.DefaultThreshold;

	/// <summary>The highest grade on the scale.</summary>
	public int MaxGrade { get; init; } = RankingMetrics.DefaultMaxGrade;

	/// <summary>The metrics to report; the defaults for <see cref="K"/> when empty.</summary>
	public IReadOnlyList<MetricSpec> Metrics { get; init; } = [];

	/// <summary>The rank the first relevant result of every query must reach, unless the query sets its own. Null means queries are not checked.</summary>
	public int? RequiredRank { get; init; }

	/// <summary>Minimums per target.</summary>
	public IReadOnlyList<Gate> Gates { get; init; } = [];

	/// <summary>The queries.</summary>
	public required IReadOnlyList<JudgedQuery> Queries { get; init; }

	/// <summary>The file the set was read from, if any.</summary>
	public string? SourcePath { get; init; }

	/// <summary>The metrics to report: the set's own, or the defaults for its depth.</summary>
	public IReadOnlyList<MetricSpec> EffectiveMetrics => Metrics.Count > 0 ? Metrics : MetricSpec.Defaults(K);

	/// <summary>The same set with only the queries that pass <paramref name="keep"/>, in their order. The name, depth, metrics, gates, required rank and source path stay.</summary>
	public JudgementSet Subset(Func<JudgedQuery, bool> keep) =>
		new()
		{
			Name = Name,
			Description = Description,
			K = K,
			Threshold = Threshold,
			MaxGrade = MaxGrade,
			Metrics = Metrics,
			RequiredRank = RequiredRank,
			Gates = Gates,
			Queries = [.. Queries.Where(keep)],
			SourcePath = SourcePath,
		};

	/// <summary>Reads a set from a file.</summary>
	/// <exception cref="FormatException">The file is not a valid set; the message names the file and line.</exception>
	public static JudgementSet Load(string path)
	{
		try
		{
			return Parse(File.ReadAllText(path), path);
		}
		catch (FormatException e) when (!e.Message.StartsWith(path, StringComparison.Ordinal))
		{
			throw new FormatException($"{path}: {e.Message}", e);
		}
	}

	/// <summary>Reads a set from YAML text.</summary>
	/// <exception cref="FormatException">The text is not a valid set.</exception>
	public static JudgementSet Parse(string yaml, string? sourcePath = null)
	{
		var root = YamlText.Parse(yaml).AsMap("The judgement set") ?? throw new FormatException("The judgement set is empty.");
		var k = root["k"].AsInt("k") ?? 10;
		if (k < 1)
			throw new FormatException("k must be at least 1.");

		var maxGrade = 3;
		var scale = root["scale"].AsMap("scale");
		if (scale is not null)
		{
			foreach (var entry in scale.Entries)
			{
				if (!int.TryParse(entry.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var grade))
					throw new FormatException($"scale keys must be grades (whole numbers); '{entry.Key}' is not one.");
				maxGrade = Math.Max(maxGrade, grade);
			}
		}

		var requiredRank = ReadRequiredRank(root["required_rank"], "required_rank", k);

		var metrics = new List<MetricSpec>();
		foreach (var text in root["metrics"].AsStringList("metrics"))
			metrics.Add(MetricSpec.Parse(text));

		var gates = new List<Gate>();
		if (root["gates"].AsMap("gates") is { } gateMap)
		{
			foreach (var (target, node) in gateMap.Entries)
			{
				foreach (var (metric, min) in node.AsMap($"gates.{target}")?.Entries ?? [])
				{
					gates.Add(
						new Gate(
							target,
							MetricSpec.Parse(metric),
							min.AsDouble($"gates.{target}.{metric}") ?? throw new FormatException($"gates.{target}.{metric} needs a number.")
						)
					);
				}
			}
		}

		var queries = new List<JudgedQuery>();
		HashSet<string> ids = [with(StringComparer.Ordinal)];
		var list = root["queries"].AsSeq("queries") ?? throw new FormatException("The set has no queries.");
		foreach (var item in list.Items)
		{
			var map = item.AsMap("A query") ?? throw new FormatException("A query is empty.");
			var q = map["q"].AsString("q") ?? throw new FormatException($"A query on line {map.Line} has no q.");
			var id = map["id"].AsString("id") ?? q;
			if (!ids.Add(id))
				throw new FormatException($"The query id '{id}' (line {map.Line}) is used twice; give each query a distinct id.");

			var ratings = new List<KeyValuePair<string, int>>();
			HashSet<string> seen = [with(StringComparer.Ordinal)];
			if (map["ratings"].AsMap("ratings") is { } ratingMap)
			{
				foreach (var (doc, grade) in ratingMap.Entries)
				{
					var value = grade.AsInt($"ratings.{doc}") ?? throw new FormatException($"The rating for '{doc}' (line {map.Line}) needs a grade.");
					if (value < 0)
						throw new FormatException($"The rating for '{doc}' (line {map.Line}) is negative.");
					maxGrade = Math.Max(maxGrade, value);
					ratings.Add(new(doc, value));
					seen.Add(doc);
				}
			}

			foreach (var doc in map["relevant"].AsStringList("relevant"))
			{
				if (seen.Add(doc))
					ratings.Add(new(doc, RankingMetrics.DefaultThreshold));
			}

			queries.Add(new JudgedQuery
			{
				Id = id,
				Q = q,
				Intent = map["intent"].AsString("intent"),
				Tags = map["tags"].AsStringList("tags"),
				RequiredRank = ReadRequiredRank(map["required_rank"], $"required_rank of query '{id}'", k),
				Ratings = ratings,
			});
		}

		return new JudgementSet
		{
			Name = root["name"].AsString("name") ?? Path.GetFileNameWithoutExtension(sourcePath ?? "judgements"),
			Description = root["description"].AsString("description"),
			K = k,
			Threshold = root["threshold"].AsInt("threshold") ?? RankingMetrics.DefaultThreshold,
			MaxGrade = maxGrade,
			RequiredRank = requiredRank,
			Metrics = metrics,
			Gates = gates,
			Queries = queries,
			SourcePath = sourcePath,
		};
	}

	/// <summary>The first query whose required rank is beyond <paramref name="k"/>, as a message, or null when every query can meet its required rank at that depth.</summary>
	/// <param name="k">The depth a run asks the target for.</param>
	public string? RequiredRankBeyond(int k)
	{
		foreach (var query in Queries)
		{
			if ((query.RequiredRank ?? RequiredRank) is { } rank && rank > k)
				return $"The required_rank of query '{query.Id}' is {rank}, but the run uses k = {k}. A query cannot be found beyond k; raise k or lower required_rank.";
		}

		return null;
	}

	private static int? ReadRequiredRank(YamlNode? node, string what, int k)
	{
		if (node is null)
			return null;
		var where = node.Line > 0 ? $"{what} (line {node.Line})" : what;
		var rank = node.AsInt(what) ?? throw new FormatException($"{where} needs a whole number of 1 or more.");
		if (rank < 1)
			throw new FormatException($"{where} must be 1 or more; it is {rank}.");
		if (rank > k)
			throw new FormatException($"{where} is {rank} but k is {k}: a query cannot be found beyond k; raise k or lower required_rank.");
		return rank;
	}

	/// <summary>Writes the set as YAML, in the shape <see cref="Parse"/> reads.</summary>
	public string ToYaml()
	{
		var root = new YamlMap().Add("name", Name);
		if (Description is not null)
			root.Add("description", Description);
		root.Add("k", K);
		if (RequiredRank is { } required)
			root.Add("required_rank", required);
		if (Metrics.Count > 0)
		{
			var seq = new YamlSeq();
			foreach (var metric in Metrics)
				seq.Add(metric.Name);
			root.Add("metrics", seq);
		}

		if (Gates.Count > 0)
		{
			var gates = new YamlMap();
			foreach (var group in Gates.GroupBy(g => g.Target))
			{
				var inner = new YamlMap();
				foreach (var gate in group)
					inner.Add(gate.Metric.Name, gate.Min);
				gates.Add(group.Key, inner);
			}

			root.Add("gates", gates);
		}

		var queries = new YamlSeq();
		foreach (var query in Queries)
		{
			var map = new YamlMap();
			if (query.Id != query.Q)
				map.Add("id", query.Id);
			map.Add("q", query.Q);
			if (query.Intent is not null)
				map.Add("intent", query.Intent);
			if (query.Tags.Count > 0)
			{
				var tags = new YamlSeq();
				foreach (var tag in query.Tags)
					tags.Add(tag);
				map.Add("tags", tags);
			}

			if (query.RequiredRank is { } queryRank)
				map.Add("required_rank", queryRank);
			var ratings = new YamlMap();
			foreach (var (doc, grade) in query.Ratings)
				ratings.Add(doc, grade);
			map.Add("ratings", ratings);
			queries.Add(map);
		}

		root.Add("queries", queries);
		return YamlText.Write(root);
	}
}

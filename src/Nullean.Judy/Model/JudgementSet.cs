using System.Globalization;
using Nullean.Judy.Metrics;
using Nullean.Judy.Yaml;

namespace Nullean.Judy.Model;

/// <summary>A minimum a metric must reach on a target for a run to pass.</summary>
/// <param name="Target">The target name the gate applies to, or <c>*</c> for every target.</param>
/// <param name="Metric">The metric, such as <c>ndcg@10</c>.</param>
/// <param name="Min">The lowest acceptable value.</param>
public sealed record Gate(string Target, MetricSpec Metric, double Min);

/// <summary>
/// A minimum an answer metric must reach for the answers of a target, checked by <c>judy grade</c>. <c>judy run</c> ignores it.
/// </summary>
/// <param name="Target">The target name the gate applies to, or <c>*</c> for every target.</param>
/// <param name="Metric">The answer metric, one of <see cref="AnswerMetrics.All"/>.</param>
/// <param name="Min">The lowest acceptable value.</param>
public sealed record AnswerGate(string Target, string Metric, double Min);

/// <summary>The metrics computed from recorded answers, and the names a gate uses for them. <c>recall</c> and <c>citations</c> need no model; the others need an LLM grader.</summary>
public static class AnswerMetrics
{
	/// <summary>The share of a query's relevant documents that were in the context sent to the model.</summary>
	public const string Recall = "recall";

	/// <summary>1 when every cited document was in the context, else 0.</summary>
	public const string Citations = "citations";

	/// <summary>The mean share of a query's <c>must_include</c> facts that the answer states. Needs the LLM grader.</summary>
	public const string Facts = "facts";

	/// <summary>1 when the answer makes none of the query's <c>must_not</c> claims, else 0. Needs the LLM grader.</summary>
	public const string Clean = "clean";

	/// <summary>1 when the answer to a query with <c>answerable: false</c> declines, else 0. Needs the LLM grader.</summary>
	public const string Abstain = "abstain";

	/// <summary>1 when the context supports every claim of the answer, else 0. Needs the LLM grader and context passages with text.</summary>
	public const string Grounded = "grounded";

	/// <summary>The mean share of an answer's citations whose passage supports the sentence that cites it. Needs the LLM grader, markers in the answer and context passages with text.</summary>
	public const string Cited = "cited";

	/// <summary>Every answer metric, in report order.</summary>
	public static IReadOnlyList<string> All { get; } = [Recall, Citations, Facts, Clean, Abstain, Grounded, Cited];

	/// <summary>The metrics that only the LLM grader can compute.</summary>
	public static IReadOnlyList<string> Graded { get; } = [Facts, Clean, Abstain, Grounded, Cited];

	/// <summary>True when <paramref name="metric"/> needs the LLM grader.</summary>
	public static bool NeedsGrader(string metric) => Graded.Contains(metric, StringComparer.Ordinal);

	/// <summary>The canonical name when <paramref name="text"/> names an answer metric (case-insensitive, no cut-off), else null.</summary>
	public static string? TryName(string text) => All.FirstOrDefault(m => string.Equals(m, text, StringComparison.OrdinalIgnoreCase));
}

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

	/// <summary>Facts a good answer states. The LLM grader checks each one against the answer.</summary>
	public IReadOnlyList<string> MustInclude { get; init; } = [];

	/// <summary>Claims a good answer never makes. The LLM grader checks each one against the answer.</summary>
	public IReadOnlyList<string> MustNot { get; init; } = [];

	/// <summary>False when the documents hold no answer, so a good system declines. Such a query has no relevant document.</summary>
	public bool Answerable { get; init; } = true;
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

	/// <summary>Minimums per target for ranking metrics, checked by <c>judy run</c>.</summary>
	public IReadOnlyList<Gate> Gates { get; init; } = [];

	/// <summary>Minimums per target for answer metrics, checked by <c>judy grade</c>.</summary>
	public IReadOnlyList<AnswerGate> AnswerGates { get; init; } = [];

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
			AnswerGates = AnswerGates,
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
		var answerGates = new List<AnswerGate>();
		if (root["gates"].AsMap("gates") is { } gateMap)
		{
			foreach (var (target, node) in gateMap.Entries)
			{
				foreach (var (metric, min) in node.AsMap($"gates.{target}")?.Entries ?? [])
				{
					var minimum = min.AsDouble($"gates.{target}.{metric}") ?? throw new FormatException($"gates.{target}.{metric} needs a number.");
					if (AnswerMetrics.TryName(metric) is { } answerMetric)
						answerGates.Add(new AnswerGate(target, answerMetric, minimum));
					else
						gates.Add(new Gate(target, ParseGateMetric(metric), minimum));
				}
			}
		}

		var threshold = root["threshold"].AsInt("threshold") ?? RankingMetrics.DefaultThreshold;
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

			var answerable = map["answerable"].AsBool("answerable") ?? true;
			if (!answerable && ratings.FirstOrDefault(r => r.Value >= threshold) is { Key: not null } relevant)
				throw new FormatException(
					$"The query '{id}' (line {map.Line}) says answerable: false but rates '{relevant.Key}' {relevant.Value}, at or above the threshold {threshold}. An unanswerable query has no relevant document; remove the rating or the answerable key."
				);

			queries.Add(new JudgedQuery
			{
				Id = id,
				Q = q,
				Intent = map["intent"].AsString("intent"),
				Tags = map["tags"].AsStringList("tags"),
				RequiredRank = ReadRequiredRank(map["required_rank"], $"required_rank of query '{id}'", k),
				Ratings = ratings,
				MustInclude = ReadTexts(map["must_include"], "must_include", id),
				MustNot = ReadTexts(map["must_not"], "must_not", id),
				Answerable = answerable,
			});
		}

		return new JudgementSet
		{
			Name = root["name"].AsString("name") ?? Path.GetFileNameWithoutExtension(sourcePath ?? "judgements"),
			Description = root["description"].AsString("description"),
			K = k,
			Threshold = threshold,
			MaxGrade = maxGrade,
			RequiredRank = requiredRank,
			Metrics = metrics,
			Gates = gates,
			AnswerGates = answerGates,
			Queries = queries,
			SourcePath = sourcePath,
		};
	}

	private static MetricSpec ParseGateMetric(string metric)
	{
		try
		{
			return MetricSpec.Parse(metric);
		}
		catch (FormatException e) when (!metric.Contains('@', StringComparison.Ordinal))
		{
			throw new FormatException($"{e.Message} A gate may also name an answer metric: {string.Join(" or ", AnswerMetrics.All)}.", e);
		}
	}

	/// <summary>Reads a list of non-empty strings, such as <c>must_include</c>, naming the query and line of an empty one.</summary>
	private static List<string> ReadTexts(YamlNode? node, string key, string id)
	{
		List<string> texts = [];
		if (node is null or YamlScalar { IsNull: true })
			return texts;
		var items = node is YamlSeq seq ? seq.Items : [node];
		foreach (var item in items)
		{
			var text = item.AsString($"{key} of query '{id}'");
			if (string.IsNullOrWhiteSpace(text))
				throw new FormatException(
					$"{key} of query '{id}' (line {(item.Line > 0 ? item.Line : node.Line)}) has an empty entry; write the text, or leave the entry out."
				);
			texts.Add(text);
		}

		return texts;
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
		if (Threshold != RankingMetrics.DefaultThreshold)
			root.Add("threshold", Threshold);
		if (RequiredRank is { } required)
			root.Add("required_rank", required);
		if (Metrics.Count > 0)
		{
			var seq = new YamlSeq();
			foreach (var metric in Metrics)
				seq.Add(metric.Name);
			root.Add("metrics", seq);
		}

		if (Gates.Count > 0 || AnswerGates.Count > 0)
		{
			var gates = new YamlMap();
			foreach (var target in Gates.Select(g => g.Target).Concat(AnswerGates.Select(g => g.Target)).Distinct(StringComparer.Ordinal))
			{
				var inner = new YamlMap();
				foreach (var gate in Gates.Where(g => g.Target == target))
					inner.Add(gate.Metric.Name, gate.Min);
				foreach (var gate in AnswerGates.Where(g => g.Target == target))
					inner.Add(gate.Metric, gate.Min);
				gates.Add(target, inner);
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
			if (!query.Answerable)
				map.Add("answerable", false);
			AddTexts(map, "must_include", query.MustInclude);
			AddTexts(map, "must_not", query.MustNot);
			var ratings = new YamlMap();
			foreach (var (doc, grade) in query.Ratings)
				ratings.Add(doc, grade);
			map.Add("ratings", ratings);
			queries.Add(map);
		}

		root.Add("queries", queries);
		return YamlText.Write(root);
	}

	private static void AddTexts(YamlMap map, string key, IReadOnlyList<string> texts)
	{
		if (texts.Count == 0)
			return;
		var seq = new YamlSeq();
		foreach (var text in texts)
			seq.Add(text);
		map.Add(key, seq);
	}
}

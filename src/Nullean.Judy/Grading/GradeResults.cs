using Nullean.Judy.Yaml;

namespace Nullean.Judy.Grading;

/// <summary>One query in a grade results file.</summary>
/// <param name="Id">The query id.</param>
/// <param name="Q">The query text.</param>
/// <param name="Tags">The groups the query is reported in: its own tags and its <c>words:N</c> group.</param>
/// <param name="Metrics">The answer metrics defined for the query, by name. Empty for an error.</param>
/// <param name="Missing">The relevant document ids the context did not hold, normalised.</param>
/// <param name="BadCitations">The cited ids that are not in the context, normalised.</param>
/// <param name="Error">Why the query has no grade: no answer was recorded, or generation failed.</param>
/// <param name="MissingFacts">The <c>must_include</c> facts that the answer does not state.</param>
/// <param name="ForbiddenClaims">The <c>must_not</c> claims that the answer makes.</param>
/// <param name="Declined">For a query with <c>answerable: false</c>, whether the answer declined. Null when the query was not graded for it.</param>
/// <param name="Ungraded">The checks of the query that have no grade yet, such as after <c>--max-calls</c> or a failed call.</param>
/// <param name="Grounded">False when the grader found a claim that the context does not support, true when it found none. Null when the query was not graded for it.</param>
/// <param name="UnsupportedCitations">The citations whose passage does not support the sentence, each written as the sentence and the document id in square brackets.</param>
public sealed record GradeItem(
	string Id,
	string Q,
	IReadOnlyList<string> Tags,
	IReadOnlyDictionary<string, double> Metrics,
	IReadOnlyList<string> Missing,
	IReadOnlyList<string> BadCitations,
	string? Error,
	IReadOnlyList<string>? MissingFacts = null,
	IReadOnlyList<string>? ForbiddenClaims = null,
	bool? Declined = null,
	IReadOnlyList<string>? Ungraded = null,
	bool? Grounded = null,
	IReadOnlyList<string>? UnsupportedCitations = null
)
{
	/// <summary>The <c>must_include</c> facts that the answer does not state.</summary>
	public IReadOnlyList<string> MissingFacts { get; } = MissingFacts ?? [];

	/// <summary>The <c>must_not</c> claims that the answer makes.</summary>
	public IReadOnlyList<string> ForbiddenClaims { get; } = ForbiddenClaims ?? [];

	/// <summary>The checks of the query that have no grade yet.</summary>
	public IReadOnlyList<string> Ungraded { get; } = Ungraded ?? [];

	/// <summary>The citations whose passage does not support the sentence.</summary>
	public IReadOnlyList<string> UnsupportedCitations { get; } = UnsupportedCitations ?? [];
}

/// <summary>
/// The answers checked without a model, in the form of <c>{set}.{target}.grade.results.yaml</c>.
/// Means count only the queries where the metric is defined, and never an error.
/// </summary>
public sealed class GradeResults
{
	/// <summary>The set's name.</summary>
	public required string Set { get; init; }

	/// <summary>The system that wrote the answers.</summary>
	public required string Target { get; init; }

	/// <summary>The generating model, when the answers file says.</summary>
	public string? Model { get; init; }

	/// <summary>The number of queries.</summary>
	public required int Queries { get; init; }

	/// <summary>The number of queries with no grade: no answer recorded, or generation failed.</summary>
	public required int Errors { get; init; }

	/// <summary>True when only some queries of the set were graded, because a filter chose them. Its means are not those of the whole set.</summary>
	public bool Partial { get; init; }

	/// <summary>The means over every graded query, by metric name. A metric is left out when no query defines it.</summary>
	public required IReadOnlyDictionary<string, double> Scorecard { get; init; }

	/// <summary>The means per tag, in first-seen order.</summary>
	public IReadOnlyList<KeyValuePair<string, IReadOnlyDictionary<string, double>>> ByTag { get; init; } = [];

	/// <summary>Each query, in set order.</summary>
	public required IReadOnlyList<GradeItem> Items { get; init; }

	/// <summary>The query ids in the answers that the set does not have. They are ignored, and not written to the file.</summary>
	public IReadOnlyList<string> Ignored { get; init; } = [];

	/// <summary>The model-graded metrics that some query still lacks a grade for. A gate on one of them is not checked.</summary>
	public IReadOnlyList<string> Incomplete => [.. Items.SelectMany(i => i.Ungraded).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

	/// <summary>Writes the results as YAML.</summary>
	public string ToYaml()
	{
		var root = new YamlMap().Add("set", Set).Add("target", Target);
		if (Model is not null)
			root.Add("model", Model);
		root.Add("queries", Queries).Add("errors", Errors);
		if (Partial)
			root.Add("filtered", true);
		root.Add("scorecard", Means(Scorecard));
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
			if (item.Tags.Count > 0)
				map.Add("tags", Texts(item.Tags));
			if (item.Error is not null)
				map.Add("error", item.Error);
			map.Add("metrics", Means(item.Metrics));
			if (item.Missing.Count > 0)
				map.Add("missing", Texts(item.Missing));
			if (item.BadCitations.Count > 0)
				map.Add("bad_citations", Texts(item.BadCitations));
			if (item.MissingFacts.Count > 0)
				map.Add("missing_facts", Texts(item.MissingFacts));
			if (item.ForbiddenClaims.Count > 0)
				map.Add("claims_made", Texts(item.ForbiddenClaims));
			if (item.Declined is { } declined)
				map.Add("declined", declined);
			if (item.Grounded is { } grounded)
				map.Add("grounded", grounded);
			if (item.UnsupportedCitations.Count > 0)
				map.Add("unsupported_citations", Texts(item.UnsupportedCitations));
			if (item.Ungraded.Count > 0)
				map.Add("ungraded", Texts(item.Ungraded));
			items.Add(map);
		}

		root.Add("results", items);
		return YamlText.Write(root);
	}

	/// <summary>Reads a grade results file.</summary>
	/// <exception cref="FormatException">The text is not a grade results file.</exception>
	public static GradeResults Parse(string yaml)
	{
		var root = YamlText.Parse(yaml).AsMap("The grade results file") ?? throw new FormatException("The grade results file is empty.");

		string Need(string key) => root[key].AsString(key) ?? throw new FormatException($"The grade results file has no '{key}'.");

		var tags = new List<KeyValuePair<string, IReadOnlyDictionary<string, double>>>();
		foreach (var (tag, node) in root["by_tag"].AsMap("by_tag")?.Entries ?? [])
			tags.Add(new(tag, ReadMeans(node, $"by_tag.{tag}")));

		var items = new List<GradeItem>();
		foreach (var node in root["results"].AsSeq("results")?.Items ?? [])
		{
			var map = node.AsMap("A result") ?? throw new FormatException("A result is empty.");
			var id = map["id"].AsString("id") ?? throw new FormatException($"A result on line {map.Line} has no id.");
			items.Add(
				new GradeItem(
					id,
					map["q"].AsString("q") ?? id,
					map["tags"].AsStringList("tags"),
					ReadMeans(map["metrics"], "metrics"),
					map["missing"].AsStringList("missing"),
					map["bad_citations"].AsStringList("bad_citations"),
					map["error"].AsString("error"),
					map["missing_facts"].AsStringList("missing_facts"),
					map["claims_made"].AsStringList("claims_made"),
					map["declined"].AsBool("declined"),
					map["ungraded"].AsStringList("ungraded"),
					map["grounded"].AsBool("grounded"),
					map["unsupported_citations"].AsStringList("unsupported_citations")
				)
			);
		}

		return new GradeResults
		{
			Set = Need("set"),
			Target = Need("target"),
			Model = root["model"].AsString("model"),
			Queries = root["queries"].AsInt("queries") ?? throw new FormatException("The grade results file has no 'queries'."),
			Errors = root["errors"].AsInt("errors") ?? throw new FormatException("The grade results file has no 'errors'."),
			Partial = root["filtered"].AsBool("filtered") ?? false,
			Scorecard = ReadMeans(root["scorecard"], "scorecard"),
			ByTag = tags,
			Items = items,
		};
	}

	/// <summary>
	/// The results in the form of a run's results file, so that <c>judy compare</c> can pair the queries of two graded answer sets. Rank and hits are
	/// empty, and the labels are <c>answers</c>.
	/// </summary>
	public Scoring.ResultsData ToResultsData() =>
		new()
		{
			Set = Set,
			Target = Target,
			K = 0,
			Labels = "answers",
			Queries = Queries,
			Scorable = Queries - Errors,
			Errors = Errors,
			Scorecard = Scorecard,
			ByTag = ByTag,
			Partial = Partial,
			Items = [.. Items.Select(i => new Scoring.ResultItem(i.Id, i.Q, null, i.Error, null, i.Metrics, []))],
		};

	private static YamlSeq Texts(IReadOnlyList<string> values)
	{
		var seq = new YamlSeq();
		foreach (var value in values)
			seq.Add(value);
		return seq;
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

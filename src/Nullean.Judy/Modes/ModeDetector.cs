using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nullean.Judy.Modes;

/// <summary>How a query was retrieved.</summary>
public static class QueryModes
{
	/// <summary>Term matching only (BM25, query strings).</summary>
	public const string Lexical = "lexical";

	/// <summary>Vector or sparse-vector retrieval only.</summary>
	public const string Semantic = "semantic";

	/// <summary>Both, in one request (a hybrid query, or a reciprocal rank fusion of the two).</summary>
	public const string Hybrid = "hybrid";

	/// <summary>judy cannot tell: the target hides its request, or the request has no recognisable retrieval clause.</summary>
	public const string Unknown = "unknown";

	/// <summary>The <c>words:N</c> tag every query gets: 1, 2 or 3+ whitespace-separated words, so results can be read by query length.</summary>
	public static string WordsTag(string query)
	{
		var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
		return words <= 1 ? "words:1" : words == 2 ? "words:2" : "words:3+";
	}
}

/// <summary>
/// Works out from the request judy ran whether a query was retrieved lexically, semantically or both. A <c>match</c> on a
/// <c>semantic_text</c> field is a semantic search that looks like a lexical one, so fields known to be semantic are given
/// in <c>modes.semantic_fields</c>; a query builder can also state its mode outright, which always wins.
/// </summary>
public static partial class ModeDetector
{
	private static readonly HashSet<string> SemanticKeys = [with(StringComparer.Ordinal), "semantic", "knn", "sparse_vector", "text_expansion", "rank_vectors"];
	private static readonly HashSet<string> FieldKeyed = [with(StringComparer.Ordinal), "match", "match_phrase", "match_phrase_prefix", "match_bool_prefix"];
	private static readonly HashSet<string> FieldListed =
	[
		with(StringComparer.Ordinal),
		"multi_match",
		"combined_fields",
		"query_string",
		"simple_query_string"
	];

	/// <summary>The mode of a request, or <see cref="QueryModes.Unknown"/>.</summary>
	/// <param name="requestJson">The request as judy recorded it: a Query DSL body, or <c>{"query": "FROM ..."}</c> for ES|QL.</param>
	/// <param name="semanticFields">Fields that hold semantic_text or vectors, so matching them is semantic.</param>
	public static string Detect(string? requestJson, IReadOnlySet<string>? semanticFields = null)
	{
		if (string.IsNullOrWhiteSpace(requestJson))
			return QueryModes.Unknown;
		JsonNode? node;
		try
		{
			node = JsonNode.Parse(requestJson);
		}
		catch (System.Text.Json.JsonException)
		{
			return QueryModes.Unknown;
		}

		var semantic = false;
		var lexical = false;
		if (node is JsonObject { } obj && obj["query"] is JsonValue text && text.TryGetValue<string>(out var esql))
			Esql(esql, semanticFields ?? EmptyFields, ref semantic, ref lexical);
		else
			Walk(node, semanticFields ?? EmptyFields, ref semantic, ref lexical);
		return semantic && lexical ? QueryModes.Hybrid : semantic ? QueryModes.Semantic : lexical ? QueryModes.Lexical : QueryModes.Unknown;
	}

	private static readonly HashSet<string> EmptyFields = [];

	private static void Walk(JsonNode? node, IReadOnlySet<string> semanticFields, ref bool semantic, ref bool lexical)
	{
		switch (node)
		{
			case JsonObject obj:
				foreach (var (key, value) in obj)
				{
					if (SemanticKeys.Contains(key))
						semantic = true;
					else if (FieldKeyed.Contains(key) && value is JsonObject fieldMap)
					{
						foreach (var (field, _) in fieldMap)
							Classify(field, semanticFields, ref semantic, ref lexical);
					}
					else if (FieldListed.Contains(key) && value is JsonObject options)
					{
						var fields = Fields(options);
						if (fields.Count == 0)
							lexical = true;
						foreach (var field in fields)
							Classify(field, semanticFields, ref semantic, ref lexical);
					}
					else if (key == "intervals")
						lexical = true;

					Walk(value, semanticFields, ref semantic, ref lexical);
				}

				break;
			case JsonArray array:
				foreach (var item in array)
					Walk(item, semanticFields, ref semantic, ref lexical);
				break;
		}
	}

	private static List<string> Fields(JsonObject options)
	{
		List<string> fields = [];
		if (options["fields"] is JsonArray array)
		{
			foreach (var f in array)
			{
				if (f is JsonValue v && v.TryGetValue<string>(out var name))
					fields.Add(StripBoost(name));
			}
		}

		if (options["default_field"] is JsonValue d && d.TryGetValue<string>(out var df))
			fields.Add(df);
		return fields;
	}

	private static string StripBoost(string field) =>
		field.Contains('^', StringComparison.Ordinal) ? field[..field.IndexOf('^', StringComparison.Ordinal)] : field;

	private static void Classify(string field, IReadOnlySet<string> semanticFields, ref bool semantic, ref bool lexical)
	{
		if (semanticFields.Contains(field))
			semantic = true;
		else
			lexical = true;
	}

	private static void Esql(string query, IReadOnlySet<string> semanticFields, ref bool semantic, ref bool lexical)
	{
		if (SemanticFunction().IsMatch(query))
			semantic = true;
		if (LexicalFunction().IsMatch(query))
			lexical = true;
		foreach (Match m in MatchFunction().Matches(query))
			Classify(m.Groups[1].Value.Trim('`'), semanticFields, ref semantic, ref lexical);
		if (Fuse().IsMatch(query) && !semantic && !lexical)
		{
			semantic = true;
			lexical = true;
		}
	}

	[GeneratedRegex(@"\b(KNN|TEXT_EMBEDDING|SPARSE_VECTOR)\s*\(", RegexOptions.IgnoreCase)]
	private static partial Regex SemanticFunction();

	[GeneratedRegex(@"\b(QSTR|KQL)\s*\(", RegexOptions.IgnoreCase)]
	private static partial Regex LexicalFunction();

	[GeneratedRegex(@"\b(?:MATCH|MATCH_PHRASE)\s*\(\s*([`\w.]+)", RegexOptions.IgnoreCase)]
	private static partial Regex MatchFunction();

	[GeneratedRegex(@"\|\s*FUSE\b", RegexOptions.IgnoreCase)]
	private static partial Regex Fuse();
}

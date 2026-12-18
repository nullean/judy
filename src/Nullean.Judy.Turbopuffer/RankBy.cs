using System.Text.Json.Nodes;
using Nullean.Judy.Modes;

namespace Nullean.Judy.Turbopuffer;

/// <summary>One scoring clause of a request: a label for a table and the expression Turbopuffer can score on its own.</summary>
/// <param name="Label">For example <c>title BM25</c> or <c>title BM25 x3</c>.</param>
/// <param name="Expression">The <c>rank_by</c> expression of the clause, as <c>compute_attributes</c> takes it.</param>
internal sealed record RankClause(string Label, JsonNode Expression);

/// <summary>Reads the <c>rank_by</c> of a Turbopuffer request: which clauses score, and how the request retrieves.</summary>
internal static class RankBy
{
	/// <summary>The BM25 clauses of the request, in order, each with a label that is unique in the list. Vector clauses are not listed: judy cannot score them alone.</summary>
	public static IReadOnlyList<RankClause> Clauses(JsonNode body)
	{
		List<RankClause> clauses = [];
		var queries = Queries(body);
		for (var i = 0; i < queries.Count; i++)
		{
			var prefix = queries.Count > 1 ? $"q{i + 1} " : "";
			foreach (var clause in Walk(queries[i]["rank_by"]))
				clauses.Add(clause with { Label = prefix + clause.Label });
		}

		return Unique(clauses);
	}

	/// <summary>
	/// The whole <c>rank_by</c> when it is a single expression of BM25 clauses (<c>Sum</c>, <c>Max</c>, <c>Product</c>), which Turbopuffer can score for any
	/// document. Null for vector, hybrid and multi-query requests.
	/// </summary>
	public static JsonNode? Total(JsonNode body)
	{
		if (body["queries"] is not null || body["rank_by"] is not JsonArray rank)
			return null;
		return Kinds(rank) is { Count: > 0 } kinds && kinds.All(k => k == "BM25") ? rank : null;
	}

	/// <summary>How the request retrieves: lexical for BM25 only, semantic for vectors only, hybrid for both, unknown for neither.</summary>
	public static string Mode(JsonNode body)
	{
		HashSet<string> kinds = [];
		foreach (var query in Queries(body))
		{
			if (query["rank_by"] is JsonArray rank)
				kinds.UnionWith(Kinds(rank));
		}

		var lexical = kinds.Contains("BM25");
		var semantic = kinds.Contains("Vector");
		return (lexical, semantic) switch
		{
			(true, true) => QueryModes.Hybrid,
			(true, false) => QueryModes.Lexical,
			(false, true) => QueryModes.Semantic,
			_ => QueryModes.Unknown,
		};
	}

	/// <summary>The request itself, or each of its <c>queries</c> for a multi-query request.</summary>
	private static List<JsonNode> Queries(JsonNode body) => body["queries"] is JsonArray subqueries ? [.. subqueries.OfType<JsonNode>()] : [body];

	private static IEnumerable<RankClause> Walk(JsonNode? node)
	{
		if (node is not JsonArray expr || expr.Count < 2)
			yield break;
		if (Leaf(expr) is { } leaf)
		{
			// a vector clause has no score judy can take apart
			if (leaf.Kind == "BM25")
				yield return new RankClause($"{leaf.Field} BM25", expr);
			yield break;
		}

		switch (expr[0] is JsonValue op && op.TryGetValue<string>(out var name) ? name : null)
		{
			case "Sum" or "Max" when expr[1] is JsonArray parts:
				foreach (var part in parts)
				{
					foreach (var clause in Walk(part))
						yield return clause;
				}

				break;
			case "Product" when expr.Count >= 3 && expr[1] is JsonValue weight && expr[2] is JsonArray inner && Leaf(inner) is { Kind: "BM25" } weighted:
				yield return new RankClause($"{weighted.Field} BM25 x{weight.ToJsonString()}", expr);
				break;
		}
	}

	/// <summary>The kinds of leaf clause under an expression: <c>BM25</c> and <c>Vector</c>.</summary>
	private static HashSet<string> Kinds(JsonArray expr)
	{
		HashSet<string> kinds = [];
		if (Leaf(expr) is { } leaf)
		{
			kinds.Add(leaf.Kind == "BM25" ? "BM25" : "Vector");
			return kinds;
		}

		foreach (var child in expr)
		{
			if (child is JsonArray array)
				kinds.UnionWith(Kinds(array));
		}

		return kinds;
	}

	/// <summary>A leaf is <c>[field, "BM25" | "ANN" | "kNN" | "VectorDist" | "SparseKNN", value, ...]</c>.</summary>
	private static (string Field, string Kind)? Leaf(JsonArray expr) =>
		expr.Count >= 3 && expr[0] is JsonValue f && f.TryGetValue<string>(out var field) && expr[1] is JsonValue k && k.TryGetValue<string>(out var kind) &&
			kind is "BM25" or "ANN" or "kNN" or "VectorDist" or "SparseKNN" ? (field, kind) : null;

	private static List<RankClause> Unique(List<RankClause> clauses)
	{
		var seen = new Dictionary<string, int>(StringComparer.Ordinal);
		List<RankClause> unique = [];
		foreach (var clause in clauses)
		{
			seen[clause.Label] = seen.GetValueOrDefault(clause.Label) + 1;
			unique.Add(seen[clause.Label] == 1 ? clause : clause with { Label = $"{clause.Label} #{seen[clause.Label]}" });
		}

		return unique;
	}
}

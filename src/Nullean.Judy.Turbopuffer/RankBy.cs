using System.Text.Json.Nodes;
using Nullean.Judy.Modes;

namespace Nullean.Judy.Turbopuffer;

/// <summary>One scoring clause of a request: a label for a table and the expression Turbopuffer can score on its own.</summary>
/// <param name="Label">For example <c>title BM25</c> or <c>title BM25 x3</c>.</param>
/// <param name="Expression">The <c>rank_by</c> expression of the clause, as <c>compute_attributes</c> takes it.</param>
internal sealed record RankClause(string Label, JsonNode Expression);

/// <summary>How a multi-query request fuses its lists: <c>score = sum of weight / (RankConstant + rank)</c> over the queries a document appears in.</summary>
/// <param name="Weights">The weight of each query, in order. Missing weights are 1.</param>
/// <param name="RankConstant">The constant added to the rank. Turbopuffer's default is 60.</param>
internal sealed record Fusion(IReadOnlyList<double> Weights, int RankConstant)
{
	/// <summary>The weight of query <paramref name="index"/>.</summary>
	public double Weight(int index) => index < Weights.Count ? Weights[index] : 1.0;
}

/// <summary>Reads the <c>rank_by</c> of a Turbopuffer request: which clauses score, and how the request retrieves.</summary>
internal static class RankBy
{
	private const int DefaultRankConstant = 60;

	/// <summary>The fusion of a <c>queries</c> request with <c>rerank_by: ["RRF"]</c>, or null for any other request.</summary>
	public static Fusion? FusionOf(JsonNode body)
	{
		if (body["queries"] is not JsonArray || body["rerank_by"] is not JsonArray { Count: > 0 } rerank || Text(rerank[0]) != "RRF")
			return null;
		var options = rerank.Count > 1 ? rerank[1] as JsonObject : null;
		List<double> weights = [];
		if (options?["weights"] is JsonArray listed)
		{
			foreach (var weight in listed)
				weights.Add(weight is JsonValue v && v.TryGetValue<double>(out var w) ? w : 1.0);
		}

		var constant = options?["rank_constant"] is JsonValue c && c.TryGetValue<int>(out var k) ? k : DefaultRankConstant;
		return new Fusion(weights, constant);
	}

	/// <summary>The queries of a request: each of its <c>queries</c>, or the request itself.</summary>
	public static IReadOnlyList<JsonNode> Subqueries(JsonNode body) => Queries(body);

	/// <summary>A short label for a query: its first leaf clause, such as <c>title BM25</c> or <c>embedding ANN</c>.</summary>
	public static string Describe(JsonNode query) => query["rank_by"] is JsonArray rank && FirstLeaf(rank) is { } leaf ? $"{leaf.Field} {leaf.Kind}" : "query";

	/// <summary>The <c>rank_by</c> of a request that is one vector clause and nothing else (<c>ANN</c> or <c>kNN</c>), or null.</summary>
	public static JsonArray? VectorLeaf(JsonNode body) =>
		body["queries"] is null && body["rank_by"] is JsonArray rank && Leaf(rank) is { Kind: "ANN" or "kNN" } ? rank : null;

	private static (string Field, string Kind)? FirstLeaf(JsonArray expr)
	{
		if (Leaf(expr) is { } leaf)
			return leaf;
		foreach (var child in expr)
		{
			if (child is JsonArray array && FirstLeaf(array) is { } found)
				return found;
		}

		return null;
	}

	private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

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

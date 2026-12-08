using System.Text.Json.Nodes;

namespace Nullean.Judy.Explain;

/// <summary>The part of a search request that <c>_explain</c> can explain, and what it leaves out.</summary>
/// <param name="Query">The <c>query</c> of the request, or null when the request has none to explain.</param>
/// <param name="Notes">What the explanation does not cover, in words for the reader.</param>
public sealed record ExplainableQuery(JsonNode? Query, IReadOnlyList<string> Notes);

/// <summary>Finds the query to explain in the request judy sent.</summary>
public static class ExplainRequest
{
	/// <summary>The request keys that change the ranking or the result set outside the <c>query</c>, so an explanation of the query alone is thin.</summary>
	private static readonly string[] Outside = ["knn", "rescore", "post_filter", "min_score", "collapse", "retriever", "rank", "sub_searches"];

	/// <summary>
	/// Takes the <c>query</c> of a Query DSL request, or the query of a <c>standard</c> retriever when the request has no <c>query</c>. The
	/// notes name what <c>_explain</c> cannot see: vector or sparse retrieval, rank fusion, a rescore, a post filter.
	/// </summary>
	public static ExplainableQuery From(string? requestJson)
	{
		if (string.IsNullOrWhiteSpace(requestJson))
			return new ExplainableQuery(null, ["the target did not record its request, so there is no query to explain"]);
		JsonNode? root;
		try
		{
			root = JsonNode.Parse(requestJson);
		}
		catch (System.Text.Json.JsonException)
		{
			return new ExplainableQuery(null, ["the recorded request is not JSON, so there is no query to explain"]);
		}

		if (root is not JsonObject body)
			return new ExplainableQuery(null, ["the recorded request is not a JSON object"]);

		List<string> notes = [];
		var query = body["query"];
		if (query is null && FindStandard(body["retriever"]) is { } standard)
		{
			query = standard;
			notes.Add("the request uses a retriever; only the query of its standard retriever is explained");
		}

		if (query is null)
		{
			notes.Add("the request has no query to explain (it retrieves with a knn search or a retriever without a standard query)");
			return new ExplainableQuery(null, notes);
		}

		foreach (var key in Outside)
		{
			if (body.ContainsKey(key) && !(key == "retriever" && notes.Count > 0))
				notes.Add($"the request also has {key}, which _explain does not explain; the score of a hit can include it");
		}

		return new ExplainableQuery(query.DeepClone(), notes);
	}

	private static JsonNode? FindStandard(JsonNode? retriever)
	{
		if (retriever is not JsonObject o)
			return null;
		if (o["standard"]?["query"] is { } query)
			return query;
		foreach (var (_, value) in o)
		{
			if (FindStandard(value) is { } found)
				return found;
		}

		if (o["retrievers"] is JsonArray list)
		{
			foreach (var item in list)
			{
				if (FindStandard(item) is { } found)
					return found;
			}
		}

		return null;
	}

	/// <summary>True for a mode where the explanation is thin: the score comes from vectors or from a fusion, not from term statistics.</summary>
	public static bool IsThin(string? mode) => mode is "semantic" or "hybrid";
}

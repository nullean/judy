using System.Text.Json.Nodes;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;

namespace Nullean.Judy.Elasticsearch;

/// <summary>Explains a query for one document with <c>_explain</c>, finding the document's Elasticsearch <c>_id</c> by the target's id field.</summary>
public static class EsExplain
{
	/// <summary>The most documents a lookup by id reads; more than one means the id is shared, as passages of one page share a url.</summary>
	private const int LookupSize = 5;

	/// <summary>Looks the document up with a <c>term</c> query on the id field, then calls <c>_explain</c> on the concrete index it is in.</summary>
	/// <param name="client">The cluster.</param>
	/// <param name="index">The index, alias or pattern the target searches.</param>
	/// <param name="fields">The configured id field.</param>
	/// <param name="query">The <c>query</c> of the request the target ran.</param>
	/// <param name="docId">The id as the index holds it.</param>
	/// <param name="cancellationToken">Cancels the calls.</param>
	public static async Task<DocExplanation> ExplainAsync(
		EsClient client,
		string index,
		DocFields fields,
		JsonNode query,
		string docId,
		CancellationToken cancellationToken
	)
	{
		var lookup = new JsonObject
		{
			["size"] = LookupSize,
			["_source"] = false,
			["query"] = new JsonObject { ["term"] = new JsonObject { [fields.Id] = docId } },
		};
		var found = await client.PostAsync($"/{Uri.EscapeDataString(index)}/_search", lookup, cancellationToken).ConfigureAwait(false);
		var hits = found["hits"]?["hits"]?.AsArray() ?? [];
		if (hits.Count == 0 || hits[0] is not JsonObject first)
			return new DocExplanation(docId, false, null, null, null, null);

		var esId = first["_id"]?.GetValue<string>();
		var concrete = first["_index"]?.GetValue<string>() ?? index;
		if (esId is null)
			return new DocExplanation(docId, false, null, null, null, null);
		var detail = hits.Count > 1 ? $"{hits.Count} documents have this id (such as passages of one page); the first was explained" : null;
		try
		{
			var body = new JsonObject { ["query"] = query.DeepClone() };
			var path = $"/{Uri.EscapeDataString(concrete)}/_explain/{Uri.EscapeDataString(esId)}";
			var answer = await client.PostAsync(path, body, cancellationToken).ConfigureAwait(false);
			var matched = answer["matched"] is JsonValue m && m.TryGetValue<bool>(out var b) ? b : (bool?)null;
			return new DocExplanation(docId, true, concrete, esId, matched, answer, detail);
		}
		catch (HttpRequestException e)
		{
			// a query _explain cannot run (a knn clause, a script that needs the search context) is a finding, not a crash
			return new DocExplanation(docId, true, concrete, esId, null, null, $"_explain failed: {e.Message}");
		}
	}
}

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;

namespace Nullean.Judy.Elasticsearch;

/// <summary>Runs a request judy built, in Query DSL or ES|QL, and turns Elasticsearch's answer into hits. Shared by the template and builder targets.</summary>
public static partial class EsExecutor
{
	/// <summary>Runs a Query DSL body against an index. If the body sets no <c>size</c>, the request's size is added.</summary>
	/// <returns>The outcome, with the body as the recorded request.</returns>
	public static async Task<SearchOutcome> RunDslAsync(
		EsClient client,
		string index,
		JsonObject body,
		int size,
		DocFields fields,
		CancellationToken cancellationToken
	)
	{
		if (!body.ContainsKey("size"))
			body["size"] = size;
		var response = await client.PostAsync($"/{Uri.EscapeDataString(index)}/_search", body, cancellationToken).ConfigureAwait(false);
		List<Hit> hits = [];
		foreach (var raw in response["hits"]?["hits"]?.AsArray() ?? [])
		{
			if (raw is null)
				continue;
			// one flat document: _source, then fields (arrays of one), then the hit's own _id and _index
			JsonObject doc = [];
			foreach (var (key, value) in raw["_source"] as JsonObject ?? [])
				doc[key] = value?.DeepClone();
			foreach (var (key, value) in raw["fields"] as JsonObject ?? [])
				doc.TryAdd(key, value?.DeepClone());
			doc["_id"] = raw["_id"]?.DeepClone();
			doc["_index"] = raw["_index"]?.DeepClone();
			double? score = raw["_score"] is JsonValue s && s.TryGetValue<double>(out var d) ? d : null;
			if (fields.ToHit(doc, score) is { } hit)
				hits.Add(hit);
		}

		return new SearchOutcome(hits, body.ToJsonString());
	}

	/// <summary>
	/// Runs an ES|QL query with named parameters. Only parameters the query text actually uses (<c>?name</c>) are sent, so a
	/// template need not use every tuning parameter. Rows become documents by column name; a <c>_score</c> column is the hit's score.
	/// </summary>
	public static async Task<SearchOutcome> RunEsqlAsync(
		EsClient client,
		string query,
		IReadOnlyList<KeyValuePair<string, JsonNode?>> parameters,
		DocFields fields,
		CancellationToken cancellationToken
	)
	{
		var used = new HashSet<string>(UsedParameters(query), StringComparer.Ordinal);
		JsonArray sent = [];
		foreach (var (name, value) in parameters)
		{
			if (!used.Contains(name))
				continue;
			JsonNode entry = new JsonObject { [name] = value?.DeepClone() };
			sent.Add(entry);
		}

		var body = new JsonObject { ["query"] = query };
		if (sent.Count > 0)
			body["params"] = sent;
		var response = await client.PostAsync("/_query?format=json", body, cancellationToken).ConfigureAwait(false);

		var columns = (response["columns"]?.AsArray() ?? []).Select(c => c?["name"]?.GetValue<string>() ?? "").ToList();
		List<Hit> hits = [];
		foreach (var row in response["values"]?.AsArray() ?? [])
		{
			if (row is not JsonArray cells)
				continue;
			JsonObject doc = [];
			for (var i = 0; i < Math.Min(columns.Count, cells.Count); i++)
				doc[columns[i]] = cells[i]?.DeepClone();
			double? score = doc["_score"] is JsonValue s && s.TryGetValue<double>(out var d) ? d : null;
			if (fields.ToHit(doc, score) is { } hit)
				hits.Add(hit);
		}

		return new SearchOutcome(hits, body.ToJsonString());
	}

	/// <summary>The names of the named parameters (<c>?name</c> and <c>??name</c>) a query text uses.</summary>
	public static IEnumerable<string> UsedParameters(string query) =>
		NamedParameter().Matches(query).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal);

	/// <summary>The parameters an ES|QL request carries: the query text, the size, then every tuning parameter as its JSON type.</summary>
	public static List<KeyValuePair<string, JsonNode?>> Parameters(SearchRequest request)
	{
		List<KeyValuePair<string, JsonNode?>> list = [new("query", JsonValue.Create(request.Query)), new("size", JsonValue.Create(request.Size)),];
		foreach (var (key, value) in request.Params)
			list.Add(new(key, JsonTemplate.Typed(value)));
		return list;
	}

	// ?name or ??name, but not a ? inside a quoted string literal the regex cannot see: such text is rare in a search template
	[GeneratedRegex(@"\?{1,2}([A-Za-z_][A-Za-z0-9_]*)")]
	private static partial Regex NamedParameter();
}

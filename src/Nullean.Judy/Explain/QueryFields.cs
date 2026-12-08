using System.Text.Json.Nodes;

namespace Nullean.Judy.Explain;

/// <summary>One piece of query text that the request matches against one field.</summary>
/// <param name="Field">The field name, without a boost.</param>
/// <param name="Text">The text the query gives that field.</param>
public sealed record QueryTerm(string Field, string Text);

/// <summary>The fields and text a request's query uses, and what judy could not resolve.</summary>
/// <param name="Terms">The field and text pairs, each once.</param>
/// <param name="Skipped">Fields or clauses judy leaves out, in words.</param>
public sealed record QueryFieldsResult(IReadOnlyList<QueryTerm> Terms, IReadOnlyList<string> Skipped);

/// <summary>Reads the fields and the text out of a Query DSL query: <c>match</c>, <c>multi_match</c>, <c>query_string</c> and their relatives.</summary>
public static class QueryFields
{
	private static readonly HashSet<string> FieldKeyed = [with(StringComparer.Ordinal), "match", "match_phrase", "match_phrase_prefix", "match_bool_prefix"];

	private static readonly HashSet<string> FieldListed =
	[
		with(StringComparer.Ordinal),
		"multi_match",
		"combined_fields",
		"query_string",
		"simple_query_string"
	];

	/// <summary>Collects every field and text pair in the query.</summary>
	public static QueryFieldsResult From(JsonNode? query)
	{
		List<QueryTerm> terms = [];
		List<string> skipped = [];
		Walk(query, terms, skipped);
		return new QueryFieldsResult([.. terms.DistinctBy(t => (t.Field, t.Text))], [.. skipped.Distinct(StringComparer.Ordinal)]);
	}

	private static void Walk(JsonNode? node, List<QueryTerm> terms, List<string> skipped)
	{
		switch (node)
		{
			case JsonObject o:
				foreach (var (key, value) in o)
				{
					if (FieldKeyed.Contains(key) && value is JsonObject keyed)
						ReadFieldKeyed(keyed, terms);
					else if (FieldListed.Contains(key) && value is JsonObject listed)
						ReadFieldListed(key, listed, terms, skipped);
					else
						Walk(value, terms, skipped);
				}

				break;
			case JsonArray a:
				foreach (var item in a)
					Walk(item, terms, skipped);
				break;
		}
	}

	private static void ReadFieldKeyed(JsonObject clause, List<QueryTerm> terms)
	{
		foreach (var (field, value) in clause)
		{
			var text = value switch
			{
				JsonValue v when v.TryGetValue<string>(out var s) => s,
				JsonObject o when o["query"] is JsonValue q && q.TryGetValue<string>(out var s) => s,
				_ => null,
			};
			if (!string.IsNullOrWhiteSpace(text))
				terms.Add(new QueryTerm(field, text));
		}
	}

	private static void ReadFieldListed(string kind, JsonObject clause, List<QueryTerm> terms, List<string> skipped)
	{
		var text = clause["query"] is JsonValue q && q.TryGetValue<string>(out var s) ? s : null;
		if (string.IsNullOrWhiteSpace(text))
			return;
		List<string> fields = [];
		foreach (var f in clause["fields"] as JsonArray ?? [])
		{
			if (f is JsonValue v && v.TryGetValue<string>(out var name))
				fields.Add(name);
		}

		if (clause["default_field"] is JsonValue d && d.TryGetValue<string>(out var df))
			fields.Add(df);
		if (fields.Count == 0)
			skipped.Add($"a {kind} clause names no fields, so it uses the index default fields, which judy does not resolve");
		foreach (var raw in fields)
		{
			var field = raw.Contains('^', StringComparison.Ordinal) ? raw[..raw.IndexOf('^', StringComparison.Ordinal)] : raw;
			if (field.Contains('*', StringComparison.Ordinal))
				skipped.Add($"the wildcard field {field} is not expanded");
			else
				terms.Add(new QueryTerm(field, text));
		}
	}
}

using System.Text.Json.Nodes;

namespace Nullean.Judy.Explain;

/// <summary>The tokens of the query text in one field, set against the terms indexed for one document.</summary>
/// <param name="Field">The field.</param>
/// <param name="Text">The query text.</param>
/// <param name="Tokens">The tokens the field's search analyzer makes of the text.</param>
/// <param name="Present">The tokens that are among the document's indexed terms.</param>
/// <param name="Absent">The tokens that are not.</param>
public sealed record TokenCheck(string Field, string Text, IReadOnlyList<string> Tokens, IReadOnlyList<string> Present, IReadOnlyList<string> Absent)
{
	/// <summary>True when the query has tokens and none is among the indexed terms: the field cannot match the document.</summary>
	public bool NoneMatch => Tokens.Count > 0 && Present.Count == 0;
}

/// <summary>Reads <c>_analyze</c> and <c>_termvectors</c> answers and compares them. These are pure functions of the JSON.</summary>
public static class IndexedTerms
{
	/// <summary>The tokens in the answer of <c>_analyze</c>, in order, each once.</summary>
	public static IReadOnlyList<string> Tokens(JsonNode? analyze)
	{
		List<string> tokens = [];
		foreach (var t in analyze?["tokens"] as JsonArray ?? [])
		{
			if (t?["token"] is JsonValue v && v.TryGetValue<string>(out var token) && !tokens.Contains(token, StringComparer.Ordinal))
				tokens.Add(token);
		}

		return tokens;
	}

	/// <summary>The terms indexed for a field of a document, from the answer of <c>_termvectors</c>. Null when the document or the field has no term vector.</summary>
	public static IReadOnlySet<string>? Terms(JsonNode? termVectors, string field)
	{
		if (termVectors?["found"] is JsonValue f && f.TryGetValue<bool>(out var found) && !found)
			return null;
		if (termVectors?["term_vectors"]?[field]?["terms"] is not JsonObject terms)
			return null;
		return terms.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
	}

	/// <summary>Sorts the query tokens into those the document has and those it lacks.</summary>
	public static TokenCheck Compare(string field, string text, IReadOnlyList<string> tokens, IReadOnlySet<string> indexed) =>
		new(field, text, tokens, [.. tokens.Where(indexed.Contains)], [.. tokens.Where(t => !indexed.Contains(t))]);

	/// <summary>One line per check, in words.</summary>
	public static string Describe(TokenCheck c)
	{
		var present = c.Present.Count == 0 ? "none" : string.Join(", ", c.Present);
		var absent = c.Absent.Count == 0 ? "none" : string.Join(", ", c.Absent);
		var line = $"{c.Field}: present {present}; absent {absent}";
		return c.NoneMatch ? line + " (no query token is indexed for this document, so this field cannot match it)" : line;
	}

	/// <summary>The Lucene rewrite in the answer of <c>_validate/query</c>, or the error it reports. Null when the answer has neither.</summary>
	public static string? Rewrite(JsonNode? validate)
	{
		var parts = new List<string>();
		foreach (var e in validate?["explanations"] as JsonArray ?? [])
		{
			if (e?["explanation"] is JsonValue x && x.TryGetValue<string>(out var text))
				parts.Add(text);
			else if (e?["error"] is JsonValue err && err.TryGetValue<string>(out var message))
				parts.Add("invalid: " + message);
		}

		if (parts.Count == 0 && validate?["valid"] is JsonValue v && v.TryGetValue<bool>(out var valid) && !valid)
			return "invalid: " + (validate["error"]?.GetValue<string>() ?? "no reason given");
		return parts.Count == 0 ? null : string.Join("\n", parts.Distinct(StringComparer.Ordinal).Take(3));
	}
}

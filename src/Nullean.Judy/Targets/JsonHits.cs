using System.Globalization;
using System.Text.Json.Nodes;
using Nullean.Judy.Running;

namespace Nullean.Judy.Targets;

/// <summary>How to read documents out of a JSON response or an Elasticsearch <c>_source</c>: which field is the id, the title and the text.</summary>
/// <param name="Id">The field holding the document id; <c>_id</c> reads an Elasticsearch hit's id.</param>
/// <param name="Title">The field holding the title.</param>
/// <param name="Text">The fields holding the text, joined with blank lines.</param>
public sealed record DocFields(string Id, string? Title, IReadOnlyList<string> Text)
{
	/// <summary>Reads one document object into a <see cref="Hit"/>; null when it has no id.</summary>
	public Hit? ToHit(JsonNode? doc, double? score)
	{
		var id = JsonHits.Scalar(JsonHits.Path(doc, Id));
		if (id is null)
			return null;
		var title = Title is null ? null : JsonHits.Scalar(JsonHits.Path(doc, Title));
		string? text = null;
		if (Text.Count > 0)
		{
			var parts = Text.Select(t => JsonHits.Scalar(JsonHits.Path(doc, t))).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
			if (parts.Count > 0)
				text = string.Join("\n\n", parts);
		}

		return new Hit(id, title, text, score);
	}
}

/// <summary>Small helpers for walking JSON with dotted paths.</summary>
public static class JsonHits
{
	/// <summary>Follows a dotted path (<c>data.items</c>, with an optional leading <c>$.</c>) through objects, and numeric segments through arrays.</summary>
	public static JsonNode? Path(JsonNode? node, string path)
	{
		var trimmed = path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path == "$" ? "" : path;
		if (trimmed.Length == 0)
			return node;
		var current = node;
		foreach (var segment in trimmed.Split('.'))
		{
			current = current switch
			{
				JsonObject obj => obj[segment],
				JsonArray array when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < array.Count => array[i],
				_ => null,
			};
			if (current is null)
				return null;
		}

		return current;
	}

	/// <summary>A JSON scalar as text, or null for null, objects and arrays; a one-element array of scalars reads as its element (Elasticsearch <c>fields</c>).</summary>
	public static string? Scalar(JsonNode? node) => node switch
	{
		JsonArray { Count: 1 } single => Scalar(single[0]),
		JsonValue value => value.TryGetValue<string>(out var text) ? text : value.ToJsonString(),
		_ => null,
	};
}

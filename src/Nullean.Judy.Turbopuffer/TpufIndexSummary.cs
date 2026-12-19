using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Turbopuffer;

/// <summary>One attribute of a namespace schema.</summary>
/// <param name="Name">The attribute name.</param>
/// <param name="Type">The Turbopuffer type, such as <c>string</c>, <c>uint</c> or <c>[1536]f32</c>.</param>
/// <param name="FullText">Whether the attribute is full-text searchable.</param>
/// <param name="Vector">Whether the attribute is a vector with an ANN index.</param>
/// <param name="Settings">The full-text settings as written, such as <c>stemming=true</c>.</param>
/// <param name="Embeds">Whether Turbopuffer embeds this string attribute into a vector, so <c>["Embed", text]</c> can search it.</param>
internal sealed record TpufAttribute(string Name, string Type, bool FullText, bool Vector, IReadOnlyList<string> Settings, bool Embeds = false);

/// <summary>Reads a namespace's metadata response and says what text search can do on it.</summary>
internal static class TpufIndexSummary
{
	/// <summary>The attributes in the <c>schema</c> of a metadata response. A schema entry is a type name or an object with <c>type</c>.</summary>
	public static IReadOnlyList<TpufAttribute> Attributes(JsonNode metadata)
	{
		List<TpufAttribute> attributes = [];
		if (metadata["schema"] is not JsonObject schema)
			return attributes;
		foreach (var (name, node) in schema)
		{
			var definition = node as JsonObject;
			var type = node is JsonValue v && v.TryGetValue<string>(out var shorthand) ? shorthand : definition?["type"]?.GetValue<string>() ?? "unknown";
			var fts = definition?["full_text_search"];
			List<string> settings = [];
			if (fts is JsonObject options)
			{
				foreach (var (key, value) in options)
					settings.Add($"{key}={value?.ToJsonString().Trim('"')}");
			}

			var fullText = fts is JsonObject || (fts is JsonValue flag && flag.TryGetValue<bool>(out var on) && on);
			var vector = type.StartsWith('[') && type.Contains(']', StringComparison.Ordinal) &&
				definition?["ann"] is not null && definition["ann"]?.ToJsonString() != "false";
			var embeds = definition?["embed"] is { } embed && embed is JsonObject or JsonValue;
			attributes.Add(new TpufAttribute(name, type, fullText, vector, settings, embeds));
		}

		return attributes;
	}

	/// <summary>The approximate number of rows in the namespace, or null when the metadata does not say.</summary>
	public static long? RowCount(JsonNode metadata) =>
		(metadata["approx_row_count"] ?? metadata["approx_num_rows"]) is JsonValue v && v.TryGetValue<long>(out var rows) ? rows : null;

	/// <summary>The type of the <c>id</c> attribute: <c>uint</c>, <c>uuid</c> or <c>string</c>. A schema that does not say reads as <c>string</c>.</summary>
	public static string IdType(JsonNode metadata) => Attributes(metadata).FirstOrDefault(a => a.Name == "id")?.Type ?? "string";

	/// <summary>A compact text summary for an advisor: the row count, the searchable attributes with their settings, and the vector attributes.</summary>
	public static string Summarize(string ns, JsonNode metadata)
	{
		var sb = new StringBuilder();
		var rows = (metadata["approx_row_count"] ?? metadata["approx_num_rows"])?.ToJsonString();
		sb.Append("Turbopuffer namespace ").Append(ns);
		if (rows is not null)
			sb.Append(" (about ").Append(rows).Append(" rows)");
		sb.AppendLine(".");
		if (metadata["index"]?["status"]?.GetValue<string>() is { } status)
			sb.Append("Index status: ").Append(status).AppendLine(".");
		var attributes = Attributes(metadata);
		foreach (var a in attributes)
		{
			sb.Append("- ").Append(a.Name).Append(": ").Append(a.Type);
			if (a.FullText)
				sb.Append(", full-text search").Append(a.Settings.Count > 0 ? " (" + string.Join(", ", a.Settings) + ")" : " (defaults)");
			if (a.Vector)
				sb.Append(", ANN index");
			sb.AppendLine();
		}

		if (!attributes.Any(a => a.FullText))
			sb.AppendLine("No attribute has full-text search, so BM25 cannot rank anything.");
		sb.AppendLine(
			"BM25 scores each full-text attribute on its own; a request combines them with Sum, Max and Product. A document with a zero score is not returned."
		);
		return sb.ToString();
	}

	/// <summary>The number as text, without a locale.</summary>
	internal static string Number(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}

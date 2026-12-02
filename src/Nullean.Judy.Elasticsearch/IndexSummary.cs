using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Elasticsearch;

/// <summary>
/// Condenses <c>GET {index}/_mapping</c> and <c>GET {index}/_settings</c> into the text an advisor needs: one line per field with its
/// type and analysis, and the settings that change scoring. The raw responses carry a lot of noise (uuids, dates, versions).
/// </summary>
public static class IndexSummary
{
	/// <summary>The most indices described; a pattern can match hundreds.</summary>
	private const int MaxIndices = 3;

	/// <summary>The most characters in a summary.</summary>
	public const int MaxChars = 8000;

	private static readonly string[] SettingKeys =
	[
		"analysis",
		"similarity",
		"number_of_shards",
		"default_pipeline",
		"final_pipeline",
		"sort",
		"query",
		"max_ngram_diff",
		"max_shingle_diff"
	];

	/// <summary>Fetches and summarizes the mapping and settings of an index, alias, data stream or pattern.</summary>
	public static async Task<string> FetchAsync(EsClient client, string index, CancellationToken cancellationToken)
	{
		var path = Uri.EscapeDataString(index).Replace("%2C", ",", StringComparison.Ordinal);
		var mapping = await client.GetAsync($"/{path}/_mapping", cancellationToken).ConfigureAwait(false);
		var settings = await client.GetAsync($"/{path}/_settings", cancellationToken).ConfigureAwait(false);
		return Summarize(mapping, settings);
	}

	/// <summary>Summarizes parsed <c>_mapping</c> and <c>_settings</c> responses, which are objects keyed by index name.</summary>
	public static string Summarize(JsonNode mapping, JsonNode settings)
	{
		var sb = new StringBuilder();
		var names = (mapping as JsonObject)?.Select(p => p.Key).Order(StringComparer.Ordinal).ToList() ?? [];
		foreach (var name in names.Take(MaxIndices))
		{
			sb.Append("Index ").AppendLine(name);
			var mappings = mapping[name]?["mappings"];
			if (mappings?["dynamic"] is { } dynamic)
				sb.Append("  dynamic: ").AppendLine(dynamic.ToJsonString());
			sb.AppendLine("  fields:");
			var any = false;
			if (mappings?["properties"] is JsonObject properties)
				any = AppendFields(sb, properties, "    ", "");
			if (!any)
				sb.AppendLine("    (none)");
			AppendSettings(sb, settings[name]?["settings"]?["index"]);
		}

		if (names.Count > MaxIndices)
			sb.Append('(').Append(names.Count - MaxIndices).AppendLine(" more indices match; only the first three are shown)");
		return Clip(sb.ToString().TrimEnd());
	}

	private static bool AppendFields(StringBuilder sb, JsonObject properties, string indent, string prefix)
	{
		var any = false;
		foreach (var (field, node) in properties)
		{
			if (node is not JsonObject definition)
				continue;
			any = true;
			var path = prefix + field;
			var type = definition["type"]?.GetValue<string>() ?? "object";
			sb.Append(indent).Append(path).Append(": ").Append(type);
			foreach (var (key, value) in definition)
			{
				if (key is "type" or "properties" or "fields" or "meta" || value is null)
					continue;
				sb.Append(' ').Append(key).Append('=').Append(Compact(value));
			}

			sb.AppendLine();
			if (definition["fields"] is JsonObject multi)
				AppendFields(sb, multi, indent, path + ".");
			if (definition["properties"] is JsonObject nested)
				AppendFields(sb, nested, indent, path + ".");
		}

		return any;
	}

	private static void AppendSettings(StringBuilder sb, JsonNode? index)
	{
		if (index is not JsonObject settings)
			return;
		var lines = new List<string>();
		foreach (var key in SettingKeys)
		{
			if (settings[key] is { } value)
				lines.Add($"    {key}: {Compact(value, 1500)}");
		}

		if (lines.Count == 0)
			return;
		sb.AppendLine("  settings:");
		foreach (var line in lines)
			sb.AppendLine(line);
	}

	private static string Compact(JsonNode value, int max = 240)
	{
		var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();
		return text.Length <= max ? text : string.Create(CultureInfo.InvariantCulture, $"{text[..max]}...");
	}

	private static string Clip(string text) =>
		text.Length <= MaxChars ? text : text[..MaxChars] + "\n(the summary was cut at " + MaxChars.ToString(CultureInfo.InvariantCulture) + " characters)";
}

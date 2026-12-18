using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Elasticsearch;

/// <summary>What <c>judy init</c> proposes for an index.</summary>
/// <param name="ConfigYaml">A <c>judy.yaml</c>.</param>
/// <param name="Templates">Query DSL templates by file name, relative to the configuration.</param>
/// <param name="Notes">What judy found and assumed, for the person to check.</param>
public sealed record Starter(string ConfigYaml, IReadOnlyDictionary<string, string> Templates, IReadOnlyList<string> Notes);

/// <summary>Reads an index mapping and proposes a starting configuration. It guesses; the notes say what.</summary>
public static class StarterConfig
{
	private static readonly string[] TitleNames = ["title", "name", "headline", "subject", "product_name"];
	/// <summary>Fields that hold what a page says, best first. A field not named like one of these is searched only after them.</summary>
	private static readonly string[] BodyNames = ["description", "summary", "abstract", "body", "content", "text"];
	private static readonly string[] IdNames = ["id", "sku", "url", "slug", "path", "product_id"];

	/// <summary>Proposes a configuration from a <c>_mapping</c> response (an object keyed by index name).</summary>
	/// <param name="mapping">The parsed response.</param>
	/// <param name="index">The index the person named.</param>
	/// <param name="clusterName">The cluster's name in the configuration.</param>
	/// <param name="url">The URL setting, such as <c>env:ES_URL</c>.</param>
	/// <param name="apiKey">The API key setting, such as <c>env:ES_API_KEY</c>.</param>
	public static Starter Propose(JsonNode mapping, string index, string clusterName, string url, string apiKey)
	{
		List<string> notes = [];
		var first = (mapping as JsonObject)?.FirstOrDefault().Value;
		if (first?["mappings"]?["properties"] is not JsonObject properties)
			throw new FormatException($"'{index}' has no mapped fields, so there is nothing to search yet. Index some documents first.");

		List<(string Path, string Type)> fields = [];
		Flatten(properties, "", fields);
		var texts = fields.Where(f => f.Type == "text").Select(f => f.Path).ToList();
		var semantic = fields.Where(f => f.Type == "semantic_text").Select(f => f.Path).ToList();
		if (texts.Count == 0)
			throw new FormatException($"'{index}' has no text field to search (fields: {string.Join(", ", fields.Select(f => f.Path + ":" + f.Type))}).");

		var title = texts.FirstOrDefault(t => TitleNames.Contains(t, StringComparer.OrdinalIgnoreCase));
		var body = texts.Where(t => t != title).OrderBy(BodyRank).Take(3).ToList();
		var idField = fields.FirstOrDefault(f => f.Type == "keyword" && IdNames.Contains(f.Path, StringComparer.OrdinalIgnoreCase)).Path;
		if (title is null)
			notes.Add(
				$"No field is named like a title ({string.Join(", ", TitleNames)}), so every text field has the same weight. If one holds titles, name it under docs.title."
			);
		if (idField is null)
			notes.Add("No keyword field is named like an id, so documents are identified by _id. Name a stable id field under docs.id if one exists.");
		notes.Add($"Text fields searched: {string.Join(", ", title is null ? body : [title, .. body])}.");

		List<string> searchFields = title is null ? [.. body] : [$"{title}^{{{{params.title_boost}}}}", .. body];
		List<string> sourceFields = [];
		if (title is not null)
			sourceFields.Add(title);
		sourceFields.AddRange(body);
		if (idField is not null)
			sourceFields.Add(idField);
		var source = FieldArray(sourceFields);
		var lexical = Template(
			source,
			new JsonObject { ["multi_match"] = new JsonObject { ["query"] = "{{query}}", ["type"] = "best_fields", ["fields"] = FieldArray(searchFields) } }
		);
		Dictionary<string, string> templates = new() { ["queries/lexical.json"] = lexical + "\n" };

		var config = new StringBuilder();
		config.AppendLine("connections:");
		config.Append("  ").Append(clusterName).Append(": {backend: elasticsearch, url: ").Append(url).Append(", api_key: ").Append(apiKey).AppendLine("}");
		config.AppendLine("targets:");
		config.Append("  lexical:").AppendLine();
		config.Append("    dsl: {connection: ").Append(clusterName).Append(", index: ").Append(index).AppendLine(", file: queries/lexical.json}");
		if (title is not null)
		{
			config.AppendLine("    params: {title_boost: 3}");
			config.AppendLine("    knobs: {title_boost: [1, 2, 3, 5, 8]}");
		}
		else
		{
			// the template has no parameter to tune without a title field
			config.AppendLine("    params: {}");
		}

		if (semantic.Count > 0)
		{
			var semanticTemplate = Template(source, new JsonObject { ["semantic"] = new JsonObject { ["field"] = semantic[0], ["query"] = "{{query}}" } });
			templates["queries/semantic.json"] = semanticTemplate + "\n";
			config.AppendLine("  semantic:");
			config.Append("    dsl: {connection: ").Append(clusterName).Append(", index: ").Append(index).AppendLine(", file: queries/semantic.json}");
			notes.Add($"A semantic_text field ({semantic[0]}) exists, so there is a semantic target beside the lexical one. Compare them with judy modes.");
			config.AppendLine("modes: {semantic_fields: [" + string.Join(", ", semantic) + "]}");
		}

		config.Append("docs: {id: ").Append(idField ?? "_id");
		if (title is not null)
			config.Append(", title: ").Append(title);
		config.Append(", text: [").Append(string.Join(", ", body.Count == 0 && title is not null ? [title] : body)).AppendLine("]}");
		config.AppendLine("judge: {provider: anthropic, model: claude-haiku-5-5}");
		return new Starter(config.ToString(), templates, notes);
	}

	private static int BodyRank(string field)
	{
		var index = Array.FindIndex(BodyNames, n => string.Equals(n, field, StringComparison.OrdinalIgnoreCase));
		return index < 0 ? BodyNames.Length : index;
	}

	private static JsonArray FieldArray(IEnumerable<string> values)
	{
		var array = new JsonArray();
		foreach (var v in values)
			array.Add((JsonNode)JsonValue.Create(v));
		return array;
	}

	private static string Template(JsonArray source, JsonObject query) =>
		new JsonObject
		{
			["size"] = "{{size}}",
			["_source"] = JsonNode.Parse(source.ToJsonString()),
			["query"] = query
		}.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

	private static void Flatten(JsonObject properties, string prefix, List<(string Path, string Type)> into)
	{
		foreach (var (name, node) in properties)
		{
			if (node is not JsonObject definition)
				continue;
			if (definition["properties"] is JsonObject nested)
				Flatten(nested, prefix + name + ".", into);
			else if (definition["type"]?.GetValue<string>() is { } type)
				into.Add((prefix + name, type));
		}
	}
}

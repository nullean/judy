using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Turbopuffer;

/// <summary>What <c>judy init</c> proposes for a namespace.</summary>
/// <param name="ConfigYaml">A <c>judy.yaml</c>.</param>
/// <param name="Templates">Request templates by file name, relative to the configuration.</param>
/// <param name="Notes">What judy found and assumed, for the person to check.</param>
public sealed record TpufStart(string ConfigYaml, IReadOnlyDictionary<string, string> Templates, IReadOnlyList<string> Notes);

/// <summary>Reads a namespace's metadata and proposes a starting configuration. It guesses; the notes say what.</summary>
public static class TpufStarter
{
	private static readonly string[] TitleNames = ["title", "name", "headline", "subject", "product_name"];
	private static readonly string[] BodyNames = ["description", "summary", "abstract", "body", "content", "text"];

	/// <summary>Proposes a configuration from a metadata response.</summary>
	/// <param name="metadata">The parsed <c>GET /v1/namespaces/{ns}/metadata</c> response.</param>
	/// <param name="ns">The namespace the person named.</param>
	/// <param name="connectionName">The connection's name in the configuration.</param>
	/// <param name="region">The region setting, such as <c>env:TURBOPUFFER_REGION</c>.</param>
	/// <param name="apiKey">The API key setting, such as <c>env:TURBOPUFFER_API_KEY</c>.</param>
	/// <exception cref="FormatException">The namespace has no full-text attribute to search.</exception>
	public static TpufStart Propose(JsonNode metadata, string ns, string connectionName, string region, string apiKey)
	{
		var attributes = TpufIndexSummary.Attributes(metadata);
		var texts = attributes.Where(a => a.FullText && a.Type is "string" or "[]string").Select(a => a.Name).ToList();
		if (texts.Count == 0)
			throw new FormatException(
				$"'{ns}' has no attribute with full-text search ({(attributes.Count == 0 ? "it has no schema yet" : string.Join(", ", attributes.Select(a => a.Name + ":" + a.Type)))}). " +
					"Set full_text_search on the attributes to search, then run init again."
			);

		List<string> notes = [];
		var title = texts.FirstOrDefault(t => TitleNames.Contains(t, StringComparer.OrdinalIgnoreCase));
		var body = texts.Where(t => t != title).OrderBy(BodyRank).Take(3).ToList();
		if (title is null)
			notes.Add(
				$"No attribute is named like a title ({string.Join(", ", TitleNames)}), so every searched attribute has the same weight. If one holds titles, name it under docs.title."
			);
		notes.Add($"Attributes searched with BM25: {string.Join(", ", title is null ? body : [title, .. body])}.");
		notes.Add("Documents are identified by their Turbopuffer id. Name an attribute under docs.id if your judgements use another one.");
		var embedded = attributes.FirstOrDefault(a => a.Embeds);
		if (embedded is not null)
			notes.Add(
				$"{embedded.Name} is embedded by Turbopuffer, so a semantic target searches it with [\"{embedded.Name}\", \"ANN\", [\"Embed\", \"{{{{query}}}}\"]] and a hybrid target fuses that with the BM25 request using RRF. Check that it holds the text people search for."
			);
		else if (attributes.FirstOrDefault(a => a.Vector) is { } vector)
			notes.Add(
				$"The attribute {vector.Name} has an ANN index, but Turbopuffer does not embed text into it, so judy cannot make a query vector and writes no semantic target. Add one with a vector of your own in the rank_by, or enable embed on a text attribute."
			);

		List<JsonNode> clauses = [];
		if (title is not null)
			clauses.Add(new JsonArray("Product", "{{params.title_boost}}", new JsonArray(title, "BM25", "{{query}}")));
		clauses.AddRange(body.Select(b => (JsonNode)new JsonArray(b, "BM25", "{{query}}")));
		JsonNode rankBy = clauses.Count == 1 ? clauses[0] : new JsonArray("Sum", new JsonArray([.. clauses]));
		List<string> include = [.. title is null ? body : [title, .. body]];
		var template = new JsonObject
		{
			["rank_by"] = rankBy,
			["limit"] = "{{size}}",
			["include_attributes"] = new JsonArray([.. include.Select(i => (JsonNode)JsonValue.Create(i))]),
		}.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

		var config = new StringBuilder();
		config.AppendLine("connections:");
		config
			.Append("  ")
			.Append(connectionName)
			.Append(": {backend: turbopuffer, region: ")
			.Append(region)
			.Append(", api_key: ")
			.Append(apiKey)
			.AppendLine("}");
		config.AppendLine("targets:");
		config.AppendLine("  lexical:");
		config.Append("    tpuf: {connection: ").Append(connectionName).Append(", namespace: ").Append(ns).AppendLine(", file: queries/lexical.json}");
		if (title is not null)
		{
			config.AppendLine("    params: {title_boost: 3}");
			config.AppendLine("    knobs: {title_boost: [1, 2, 3, 5, 8]}");
		}
		else
			config.AppendLine("    params: {}");

		if (embedded is not null)
		{
			config
				.Append("  semantic:\n    tpuf: {connection: ")
				.Append(connectionName)
				.Append(", namespace: ")
				.Append(ns)
				.AppendLine(", file: queries/semantic.json}");
			config
				.Append("  hybrid:\n    tpuf: {connection: ")
				.Append(connectionName)
				.Append(", namespace: ")
				.Append(ns)
				.AppendLine(", file: queries/hybrid.json}");
			if (title is not null)
			{
				config.AppendLine("    params: {title_boost: 3}");
				config.AppendLine("    knobs: {title_boost: [1, 2, 3, 5, 8]}");
			}
			else
				config.AppendLine("    params: {}");
		}

		config.Append("docs: {id: _id");
		if (title is not null)
			config.Append(", title: ").Append(title);
		config.Append(", text: [").Append(string.Join(", ", body.Count == 0 && title is not null ? [title] : body)).AppendLine("]}");
		config.AppendLine("judge: {provider: anthropic, model: claude-haiku-5-5}");
		Dictionary<string, string> templates = new() { ["queries/lexical.json"] = template + "\n" };
		if (embedded is not null)
		{
			JsonNode Ann() => new JsonArray(embedded.Name, "ANN", new JsonArray("Embed", "{{query}}"));

			JsonArray Attributes() => [.. include.Select(i => (JsonNode)JsonValue.Create(i))];

			var options = new JsonSerializerOptions { WriteIndented = true };
			templates["queries/semantic.json"] = new JsonObject
			{
				["rank_by"] = Ann(),
				["limit"] = "{{size}}",
				["include_attributes"] = Attributes()
			}.ToJsonString(options) + "\n";
			templates["queries/hybrid.json"] = new JsonObject
			{
				["queries"] = new JsonArray(
					new JsonObject { ["rank_by"] = rankBy.DeepClone(), ["limit"] = "{{size}}", ["include_attributes"] = Attributes() },
					new JsonObject { ["rank_by"] = Ann(), ["limit"] = "{{size}}", ["include_attributes"] = Attributes() }
				),
				["rerank_by"] = new JsonArray("RRF"),
			}.ToJsonString(options) + "\n";
		}

		return new TpufStart(config.ToString(), templates, notes);
	}

	private static int BodyRank(string field)
	{
		var index = Array.FindIndex(BodyNames, n => string.Equals(n, field, StringComparison.OrdinalIgnoreCase));
		return index < 0 ? BodyNames.Length : index;
	}
}

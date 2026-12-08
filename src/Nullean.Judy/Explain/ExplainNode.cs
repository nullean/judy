using System.Globalization;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Explain;

/// <summary>One node of an Elasticsearch <c>_explain</c> tree: a value, what produced it and the parts it is made of.</summary>
/// <param name="Value">The score contribution of the node.</param>
/// <param name="Description">What Elasticsearch says the node is, such as <c>weight(title:shoes in 4)</c>.</param>
/// <param name="Details">The parts of the node.</param>
public sealed record ExplainNode(double Value, string Description, IReadOnlyList<ExplainNode> Details)
{
	/// <summary>The number of nodes in the tree, this one included.</summary>
	public int Count => 1 + Details.Sum(d => d.Count);

	/// <summary>The number of levels below this node; a leaf has depth 0.</summary>
	public int Depth => Details.Count == 0 ? 0 : 1 + Details.Max(d => d.Depth);

	/// <summary>
	/// Reads an explanation object (<c>value</c>, <c>description</c>, <c>details</c>). A response from <c>_explain</c> holds that object under
	/// <c>explanation</c>; <see cref="FromResponse"/> reads it from there.
	/// </summary>
	/// <returns>The tree, or null when <paramref name="node"/> is not an explanation object.</returns>
	public static ExplainNode? Parse(JsonNode? node)
	{
		if (node is not JsonObject o || o["description"] is null)
			return null;
		var value = o["value"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0;
		var description = o["description"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : "";
		List<ExplainNode> details = [];
		foreach (var child in o["details"] as JsonArray ?? [])
		{
			if (Parse(child) is { } parsed)
				details.Add(parsed);
		}

		return new ExplainNode(value, description, details);
	}

	/// <summary>Reads the tree from the answer of <c>_explain</c>.</summary>
	public static ExplainNode? FromResponse(JsonNode? response) => Parse(response?["explanation"]);

	/// <summary>The value as judy prints it: four decimals, invariant culture.</summary>
	public static string Number(double value) => value.ToString("F4", CultureInfo.InvariantCulture);
}

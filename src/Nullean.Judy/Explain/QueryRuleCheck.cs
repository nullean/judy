using System.Globalization;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Explain;

/// <summary>A <c>rule</c> query in a request: the rulesets it applies and the criteria it sends.</summary>
/// <param name="Rulesets">The ruleset ids.</param>
/// <param name="Criteria">The <c>match_criteria</c> object.</param>
public sealed record RuleQuery(IReadOnlyList<string> Rulesets, JsonObject Criteria);

/// <summary>Finds query rules and synonym sets that a request or an index references, and checks them against the query. Pure functions of the JSON.</summary>
public static class QueryRuleCheck
{
	/// <summary>Finds each <c>rule</c> (or <c>rule_query</c>) clause with <c>match_criteria</c> in the query.</summary>
	public static IReadOnlyList<RuleQuery> Find(JsonNode? query)
	{
		List<RuleQuery> found = [];
		Walk(query, found);
		return found;
	}

	private static void Walk(JsonNode? node, List<RuleQuery> found)
	{
		switch (node)
		{
			case JsonObject o:
				foreach (var (key, value) in o)
				{
					if (key is "rule" or "rule_query" && value is JsonObject rule && rule["match_criteria"] is JsonObject criteria)
					{
						List<string> ids = [];
						foreach (var id in rule["ruleset_ids"] as JsonArray ?? [])
						{
							if (id is JsonValue v && v.TryGetValue<string>(out var s))
								ids.Add(s);
						}

						if (rule["ruleset_id"] is JsonValue one && one.TryGetValue<string>(out var single))
							ids.Add(single);
						if (ids.Count > 0)
							found.Add(new RuleQuery(ids, criteria));
					}

					Walk(value, found);
				}

				break;
			case JsonArray a:
				foreach (var item in a)
					Walk(item, found);
				break;
		}
	}

	/// <summary>
	/// Says which rules of a ruleset match the criteria, and whether one pins or excludes the document. Criteria of type
	/// <c>always</c>, <c>exact</c>, <c>contains</c>, <c>prefix</c> and <c>suffix</c> are checked, as written and case-sensitive. The other types
	/// are reported as not checked.
	/// </summary>
	/// <param name="ruleset">The answer of <c>GET _query_rules/{id}</c>.</param>
	/// <param name="criteria">The <c>match_criteria</c> of the request.</param>
	/// <param name="esId">The Elasticsearch <c>_id</c> of the document, or null when it has none.</param>
	public static IReadOnlyList<string> Describe(JsonNode? ruleset, JsonObject criteria, string? esId)
	{
		List<string> lines = [];
		foreach (var rule in ruleset?["rules"] as JsonArray ?? [])
		{
			if (rule is not JsonObject r)
				continue;
			var verdict = Matches(r["criteria"], criteria);
			if (verdict == Verdict.No)
				continue;
			var id = r["rule_id"]?.GetValue<string>() ?? "?";
			var type = r["type"]?.GetValue<string>() ?? "?";
			var ids = DocIds(r["actions"]);
			var touches = esId is not null && ids.Contains(esId, StringComparer.Ordinal);
			var effect = touches ? $" and it {(type == "exclude" ? "EXCLUDES" : "PINS")} this document" : "";
			var unsure = verdict == Verdict.Unknown ? " (a criterion type judy does not check, so it may not match)" : "";
			lines.Add($"rule {id} ({type}, {ids.Count} documents) matches the criteria{effect}{unsure}");
		}

		if (lines.Count == 0)
			lines.Add("no rule of this ruleset matches the criteria");
		return lines;
	}

	private static List<string> DocIds(JsonNode? actions)
	{
		List<string> ids = [];
		foreach (var id in actions?["ids"] as JsonArray ?? [])
			ids.Add(id?.ToString() ?? "");
		foreach (var doc in actions?["docs"] as JsonArray ?? [])
		{
			if (doc?["_id"] is JsonValue v && v.TryGetValue<string>(out var s))
				ids.Add(s);
		}

		return ids;
	}

	private enum Verdict
	{
		Yes,
		No,
		Unknown
	}

	private static Verdict Matches(JsonNode? ruleCriteria, JsonObject sent)
	{
		var all = Verdict.Yes;
		foreach (var c in ruleCriteria as JsonArray ?? (ruleCriteria is JsonObject ? [ruleCriteria.DeepClone()] : []))
		{
			var type = c?["type"]?.GetValue<string>();
			if (type == "always")
				continue;
			var metadata = c?["metadata"]?.GetValue<string>();
			if (metadata is null || sent[metadata] is not { } sentValue)
				return Verdict.No;
			if (type is not ("exact" or "contains" or "prefix" or "suffix"))
			{
				all = Verdict.Unknown;
				continue;
			}

			var text = Convert.ToString(
				sentValue is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : sentValue.ToString(),
				CultureInfo.InvariantCulture
			) ?? "";
			var any = (c!["values"] as JsonArray ?? []).Any(v =>
			{
				var value = v is JsonValue vv && vv.TryGetValue<string>(out var vs) ? vs : v?.ToString() ?? "";
				return type switch
				{
					"exact" => text == value,
					"contains" => text.Contains(value, StringComparison.Ordinal),
					"prefix" => text.StartsWith(value, StringComparison.Ordinal),
					_ => text.EndsWith(value, StringComparison.Ordinal),
				};
			});
			if (!any)
				return Verdict.No;
		}

		return all;
	}

	/// <summary>The names of the <c>synonyms_set</c> a synonym or synonym_graph filter uses, from the answer of <c>GET {index}/_settings</c>.</summary>
	public static IReadOnlyList<string> SynonymSets(JsonNode? settings)
	{
		HashSet<string> sets = [with(StringComparer.Ordinal)];
		foreach (var (_, index) in settings as JsonObject ?? [])
		{
			foreach (var (_, filter) in index?["settings"]?["index"]?["analysis"]?["filter"] as JsonObject ?? [])
			{
				if (
					filter?["type"]?.GetValue<string>() is "synonym" or "synonym_graph" && filter["synonyms_set"] is JsonValue v && v.TryGetValue<string>(
						out var set
					)
				)
					sets.Add(set);
			}
		}

		return [.. sets.Order(StringComparer.Ordinal)];
	}

	/// <summary>The rules of a synonym set that mention one of the words, as <c>id: rule</c>, at most <paramref name="max"/>.</summary>
	public static IReadOnlyList<string> SynonymRulesFor(JsonNode? set, IEnumerable<string> words, int max = 10)
	{
		var wanted = words.Select(w => w.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
		List<string> rules = [];
		foreach (var rule in set?["synonyms_set"] as JsonArray ?? [])
		{
			var text = rule?["synonyms"]?.GetValue<string>() ?? "";
			var parts = text.Split([',', '='], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(
				p => p.TrimStart('>').Trim().ToLowerInvariant()
			);
			if (parts.Any(p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(wanted.Contains)))
				rules.Add($"{rule?["id"]?.ToString() ?? "?"}: {text}");
			if (rules.Count == max)
				break;
		}

		return rules;
	}
}

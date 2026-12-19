using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nullean.Judy.Advising;

/// <summary>One proposed replacement for the request template.</summary>
/// <param name="Name">A short slug, unique within the answer.</param>
/// <param name="Rationale">Why the model thinks it helps.</param>
/// <param name="Template">A Query DSL body as JSON text, or an ES|QL query.</param>
public sealed record Variant(string Name, string Rationale, string Template);

/// <summary>The model's answer did not hold usable variants.</summary>
public sealed class SuggestFormatException(string message) : Exception(message);

/// <summary>Asks an LLM for variants of a query template, which judy then runs and compares; it never trusts a variant's own claims.</summary>
public static partial class Suggester
{
	/// <summary>The instructions.</summary>
	public static string SystemPrompt(string kind) => kind switch
	{
		"esql" => EsqlPrompt + CommonPrompt,
		"tpuf" => TpufPrompt + TpufCommonPrompt,
		_ => DslPrompt + CommonPrompt,
	};

	private const string TpufPrompt =
		"""
		You are a search relevance engineer improving a Turbopuffer query request. You are given the current request, queries that rank their relevant documents badly, what the engine returned and what is missing. Relevance labels are human or reviewed: grade 3 perfect, 2 relevant, 1 related, 0 irrelevant, ? unjudged.
		The request is a JSON object. Its "rank_by" expression scores documents and its optional "filters" decide which documents are eligible; they are separate. The expressions are: ["field","BM25","{{query}}"] for full-text search on an attribute that has full_text_search; ["Sum",[expr,...]] and ["Max",[expr,...]] to combine scores; ["Product",weight,expr] to weight one clause; ["attr","ANN",["Embed","{{query}}"]] for vector search on an embedded attribute; and, for hybrid, a top-level "queries" array of requests with "rerank_by":["RRF"] (or ["RRF",{"weights":[2,1]}]). A filter written inside rank_by, such as ["Product",2,["in_stock","Eq",true]], boosts the documents it matches. A BM25 clause takes a fourth element of options: ["field","BM25","{{query}}",{"last_as_prefix":true}] matches the last token of the query as a prefix, so a query typed halfway ("bookc", "wooden bed fr") still finds "bookcase" and "frame". A document that scores zero is not returned.
		Keep the placeholders "{{query}}" for the user's text and "{{size}}" for the number of results (as the value of "limit"); they are replaced for every query. Keep "include_attributes" as it is.
		Answer with a JSON array and nothing else: [{"name": "short-slug", "rationale": "one or two sentences", "template": {the whole request as a JSON object}}]
		""";

	private const string TpufCommonPrompt =
		"""

		Propose variants that you expect to improve those queries without hurting the others. Change one idea per variant (a weight, a field added or removed, a clause moved into or out of a filter, the weights of an RRF fusion) so the effect can be told apart. Only use attributes that appear in the current request, the namespace schema or the documents shown, and respect what the schema says about each: an attribute without full_text_search cannot be searched with BM25, an embedded attribute is searched with ANN and Embed, and the stemming, language and stop word settings decide which terms match. The variants are run against a labelled set and kept only if they measurably help, so be specific and do not hedge.
		""";

	private const string DslPrompt =
		"""
		You are a search relevance engineer improving an Elasticsearch Query DSL search body. You are given the current template, queries that rank their relevant documents badly, what the engine returned and what is missing. Relevance labels are human or reviewed: grade 3 perfect, 2 relevant, 1 related, 0 irrelevant, ? unjudged.
		Keep the placeholders "{{query}}" for the user's text and "{{size}}" for the number of results; they are replaced for every query.
		If the template has a top-level "_judy_retries" array, those requests are sent in order only while the previous one returned no results; keep the key, and change a retry only if you mean to.
		Answer with a JSON array and nothing else: [{"name": "short-slug", "rationale": "one or two sentences", "template": {the whole search body as a JSON object}}]
		""";

	private const string EsqlPrompt =
		"""
		You are a search relevance engineer improving an Elasticsearch ES|QL query. You are given the current query, queries that rank their relevant documents badly, what the engine returned and what is missing. Relevance labels are human or reviewed: grade 3 perfect, 2 relevant, 1 related, 0 irrelevant, ? unjudged.
		Keep the named parameters ?query for the user's text and ?size for the number of results.
		Answer with a JSON array and nothing else: [{"name": "short-slug", "rationale": "one or two sentences", "template": "the whole ES|QL query as a string"}]
		""";

	private const string CommonPrompt =
		"""

		Propose variants that you expect to improve those queries without hurting the others. Change one idea per variant (a boost, a field, a phrase or minimum_should_match clause, a rescore) so the effect can be told apart. Only use fields that appear in the current template, the index mapping or the documents shown, and respect what the mapping says about each: a keyword field is not analysed, a semantic_text field needs a semantic query, and an analyzer decides which terms can match. The variants are run against a labelled set and kept only if they measurably help, so be specific and do not hedge.
		""";

	/// <summary>Builds the user prompt.</summary>
	public static string BuildPrompt(
		string kind,
		string template,
		string metric,
		double mean,
		IReadOnlyList<FailedQuery> failures,
		int variants,
		string? indexInfo = null
	)
	{
		var sb = new StringBuilder();
		sb
			.Append("Current ")
			.Append(kind switch
			{
				"esql" => "ES|QL query",
				"tpuf" => "Turbopuffer request template",
				_ => "search body template",
			})
			.AppendLine(":")
			.AppendLine("```")
			.AppendLine(template)
			.AppendLine("```");
		sb.Append("Mean ").Append(metric).Append(" over the set: ").AppendLine(mean.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
		sb.Append("Propose ").Append(variants).AppendLine(" variants.");
		Diagnoser.AppendIndex(sb, indexInfo);
		Diagnoser.AppendFailures(sb, failures);
		return sb.ToString();
	}

	/// <summary>
	/// The first JSON array of objects in the answer. A model often writes a sentence before or after the array, and the sentence may hold
	/// brackets of its own, so every <c>[</c> is tried and only the first complete value is read.
	/// </summary>
	private static JsonArray FindVariantArray(string answer)
	{
		string? firstError = null;
		for (var start = answer.IndexOf('['); start >= 0; start = answer.IndexOf('[', start + 1))
		{
			try
			{
				var reader = new System.Text.Json.Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(answer[start..]));
				if (JsonNode.Parse(ref reader) is JsonArray array && array.Count > 0 && array.All(i => i is JsonObject))
					return array;
			}
			catch (System.Text.Json.JsonException e)
			{
				firstError ??= e.Message;
			}
		}

		throw new SuggestFormatException(
			firstError is null ? "The answer holds no JSON array of variants." : $"The answer holds no valid JSON array of variants: {firstError}"
		);
	}

	/// <summary>Reads the model's answer and drops variants that cannot be run or do not use the query.</summary>
	/// <param name="answer">The model's text, a JSON array possibly in a code fence.</param>
	/// <param name="kind">dsl, esql or tpuf (the template derived from a builder is dsl).</param>
	/// <param name="current">The current template, so a variant identical to it is dropped.</param>
	/// <param name="rejected">Why each dropped variant was dropped.</param>
	/// <exception cref="SuggestFormatException">The answer holds no JSON array of variants.</exception>
	public static IReadOnlyList<Variant> Parse(string answer, string kind, string current, out IReadOnlyList<string> rejected)
	{
		var array = FindVariantArray(answer);

		List<Variant> variants = [];
		List<string> why = [];
		var currentNormalized = Normalize(kind, current);
		foreach (var item in array)
		{
			var name = Slug(item?["name"] is JsonValue n && n.TryGetValue<string>(out var nameText) ? nameText : null, variants.Count + why.Count + 1);
			var reason = item?["rationale"] is JsonValue r && r.TryGetValue<string>(out var rationale) ? rationale : "";
			string? template = item?["template"] switch
			{
				JsonValue v when v.TryGetValue<string>(out var s) => s,
				JsonObject o => o.ToJsonString(),
				_ => null,
			};
			if (template is null)
			{
				why.Add($"{name}: no template");
				continue;
			}

			var problem = Check(kind, template);
			if (problem is null && Normalize(kind, template) == currentNormalized)
				problem = "identical to the current template";
			if (problem is null && variants.Any(v => v.Name == name))
				name = $"{name}-{variants.Count + 1}";
			if (problem is not null)
			{
				why.Add($"{name}: {problem}");
				continue;
			}

			variants.Add(new Variant(name, reason, kind == "esql" ? template.Trim() : JsonNode.Parse(template)!.ToJsonString(Pretty)));
		}

		rejected = why;
		return variants;
	}

	private static readonly System.Text.Json.JsonSerializerOptions Pretty = new() { WriteIndented = true };

	/// <summary>Why a template cannot be run, or null when it can.</summary>
	public static string? Check(string kind, string template)
	{
		if (kind == "esql")
		{
			if (!EsqlStart().IsMatch(template))
				return "an ES|QL query must start with FROM";
			if (!template.Contains("?query", StringComparison.Ordinal))
				return "it never uses ?query";
			return null;
		}

		JsonNode? node;
		try
		{
			node = JsonNode.Parse(template);
		}
		catch (System.Text.Json.JsonException e)
		{
			return $"not valid JSON ({e.Message})";
		}

		if (node is not JsonObject obj)
			return "a search body must be a JSON object";
		if (kind == "tpuf")
		{
			if (obj["rank_by"] is not JsonArray && obj["queries"] is not JsonArray)
				return "it has no rank_by expression or queries array";
			if (
				obj["queries"] is JsonArray subqueries &&
				(subqueries.Count < 2 || subqueries.Any(q => q is not JsonObject { } sq || sq["rank_by"] is not JsonArray))
			)
				return "queries needs at least two requests, each with a rank_by expression";
		}
		else if (!obj.ContainsKey("query") && !obj.ContainsKey("retriever"))
			return "it has no query or retriever";
		if (!template.Contains("{{query}}", StringComparison.Ordinal) && !template.Contains("{{ query }}", StringComparison.Ordinal))
			return "it never uses {{query}}";
		foreach (Match m in Placeholder().Matches(template))
		{
			var name = m.Groups[1].Value.Trim();
			if (name is not ("query" or "size") && !name.StartsWith("params.", StringComparison.Ordinal))
				return $"unknown placeholder {{{{{name}}}}}";
		}

		return null;
	}

	private static string Normalize(string kind, string text)
	{
		if (kind == "esql")
			return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
		try
		{
			return JsonNode.Parse(text)?.ToJsonString() ?? "";
		}
		catch (System.Text.Json.JsonException)
		{
			return text;
		}
	}

	private static string Slug(string? raw, int position)
	{
		var sb = new StringBuilder();
		foreach (var c in (raw ?? "").ToLowerInvariant())
			sb.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
		var slug = Dashes().Replace(sb.ToString(), "-").Trim('-');
		return slug.Length == 0 ? $"variant-{position}" : slug.Length > 40 ? slug[..40].TrimEnd('-') : slug;
	}

	[GeneratedRegex("-+")]
	private static partial Regex Dashes();

	[GeneratedRegex(@"^\s*FROM\s", RegexOptions.IgnoreCase)]
	private static partial Regex EsqlStart();

	[GeneratedRegex(@"\{\{\s*([^{}]+?)\s*\}\}")]
	private static partial Regex Placeholder();
}

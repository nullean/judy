using System.Text;
using System.Text.Json.Nodes;
using Nullean.Judy.Explain;
using Nullean.Judy.Running;

namespace Nullean.Judy.Elasticsearch;

/// <summary>
/// Gathers the evidence behind "why does the query not match": <c>_analyze</c> for the fields the query uses, <c>_termvectors</c> for the
/// document, <c>_validate/query</c> for the Lucene rewrite, and the query rules and synonym sets the request or the index names. Each call
/// fails on its own: a refusal becomes a note.
/// </summary>
public static class EsEvidence
{
	/// <summary>The most characters of a Lucene rewrite shown.</summary>
	private const int MaxRewrite = 2000;

	/// <summary>Runs the calls and writes the report.</summary>
	/// <param name="client">The cluster.</param>
	/// <param name="index">The index, alias or pattern the target searches.</param>
	/// <param name="query">The <c>query</c> of the request.</param>
	/// <param name="doc">What <c>_explain</c> found for the document.</param>
	/// <param name="options">What to gather.</param>
	/// <param name="cancellationToken">Cancels the calls.</param>
	public static async Task<string> GatherAsync(
		EsClient client,
		string index,
		JsonNode query,
		DocExplanation? doc,
		EvidenceOptions options,
		CancellationToken cancellationToken
	)
	{
		var sb = new StringBuilder();
		List<string> notes = [];
		var concrete = doc?.Index ?? index;
		var fields = QueryFields.From(query);
		var tokensByWord = new List<string>();
		if (options.Analyze)
		{
			var used = fields.Terms.Take(options.MaxFields).ToList();
			foreach (var skipped in fields.Skipped)
				notes.Add(skipped);
			if (fields.Terms.Count > used.Count)
				notes.Add($"{fields.Terms.Count - used.Count} more field and text pairs are not analyzed (--max-fields {options.MaxFields})");
			if (used.Count == 0)
				notes.Add("the query has no match, multi_match or query_string clause with named fields, so there is nothing to analyze");

			List<(QueryTerm Term, IReadOnlyList<string> Tokens)> analyzed = [];
			foreach (var term in used)
			{
				var body = new JsonObject { ["field"] = term.Field, ["text"] = term.Text };
				var answer = await Safe(
					$"_analyze of {term.Field}",
					() => client.PostAsync($"/{Uri.EscapeDataString(concrete)}/_analyze", body, cancellationToken),
					notes
				).ConfigureAwait(false);
				if (answer is not null)
					analyzed.Add((term, IndexedTerms.Tokens(answer)));
			}

			if (analyzed.Count > 0)
			{
				sb.AppendLine(
					"The query text as the search analyzer of each field reads it (_analyze with the field; Elasticsearch picks the field's search analyzer):"
				);
				foreach (var (term, tokens) in analyzed)
				{
					sb.AppendLine(
						System.Globalization.CultureInfo.InvariantCulture,
						$"  {term.Field}: \"{term.Text}\" -> {(tokens.Count == 0 ? "no tokens" : string.Join(", ", tokens))}"
					);
					tokensByWord.AddRange(tokens);
				}

				sb.AppendLine();
			}

			if (doc is { InIndex: true, EsId: { } esId } && analyzed.Count > 0)
			{
				var names = string.Join(",", analyzed.Select(a => a.Term.Field).Distinct(StringComparer.Ordinal));
				var path =
					$"/{Uri.EscapeDataString(concrete)}/_termvectors/{Uri.EscapeDataString(esId)}?fields={Uri.EscapeDataString(names).Replace("%2C", ",", StringComparison.Ordinal)}&term_statistics=false&positions=false&offsets=false&payloads=false";
				var vectors = await Safe("_termvectors of the document", () => client.GetAsync(path, cancellationToken), notes).ConfigureAwait(false);
				if (vectors is not null)
				{
					sb.AppendLine("The query tokens against the terms indexed for the document (_termvectors):");
					foreach (var (term, tokens) in analyzed)
					{
						var indexed = IndexedTerms.Terms(vectors, term.Field);
						sb.AppendLine(
							"  " +
								(indexed is null
									? $"{term.Field}: the document has no terms for this field (empty, not indexed, or not a text field)"
									: IndexedTerms.Describe(IndexedTerms.Compare(term.Field, term.Text, tokens, indexed)))
						);
					}

					sb.AppendLine();
				}
			}
			else if (doc is { InIndex: false })
				notes.Add("the document is not in the index, so its terms were not read");

			var validate = await Safe(
				"_validate/query",
				() => client.PostAsync(
					$"/{Uri.EscapeDataString(index)}/_validate/query?explain=true&rewrite=true",
					new JsonObject { ["query"] = query.DeepClone() },
					cancellationToken
				),
				notes
			).ConfigureAwait(false);
			if (IndexedTerms.Rewrite(validate) is { } rewrite)
			{
				sb.AppendLine("What the query rewrites to (_validate/query, the Lucene query that runs):");
				sb.AppendLine("  " + (rewrite.Length > MaxRewrite ? rewrite[..MaxRewrite] + "..." : rewrite).ReplaceLineEndings("\n  "));
				sb.AppendLine();
			}
		}

		await RulesAsync(client, query, doc, sb, notes, cancellationToken).ConfigureAwait(false);
		await SynonymsAsync(client, index, QueryFields.From(query).Terms, tokensByWord, sb, notes, cancellationToken).ConfigureAwait(false);

		if (notes.Count > 0)
		{
			sb.AppendLine("Not checked or refused:");
			foreach (var note in notes.Distinct(StringComparer.Ordinal))
				sb.AppendLine("  - " + note);
		}

		return sb.ToString();
	}

	private static async Task RulesAsync(
		EsClient client,
		JsonNode query,
		DocExplanation? doc,
		StringBuilder sb,
		List<string> notes,
		CancellationToken cancellationToken
	)
	{
		foreach (var rule in QueryRuleCheck.Find(query))
		{
			foreach (var set in rule.Rulesets)
			{
				var answer = await Safe(
					$"query ruleset {set}",
					() => client.GetAsync($"/_query_rules/{Uri.EscapeDataString(set)}", cancellationToken),
					notes,
					"needs the manage_search_query_rules privilege"
				).ConfigureAwait(false);
				if (answer is null)
					continue;
				sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Query ruleset {set} against the criteria {rule.Criteria.ToJsonString()}:");
				foreach (var line in QueryRuleCheck.Describe(answer, rule.Criteria, doc?.EsId))
					sb.AppendLine("  " + line);
				sb.AppendLine();
			}
		}
	}

	private static async Task SynonymsAsync(
		EsClient client,
		string index,
		IReadOnlyList<QueryTerm> terms,
		List<string> analyzedTokens,
		StringBuilder sb,
		List<string> notes,
		CancellationToken cancellationToken
	)
	{
		var settings = await Safe(
			"index settings (for synonym sets)",
			() => client.GetAsync($"/{Uri.EscapeDataString(index)}/_settings", cancellationToken),
			notes,
			"needs view_index_metadata"
		).ConfigureAwait(false);
		var sets = QueryRuleCheck.SynonymSets(settings);
		if (sets.Count == 0)
			return;
		var words = terms
			.SelectMany(t => t.Text.Split([' ', '\t', '-', ',', '.'], StringSplitOptions.RemoveEmptyEntries))
			.Concat(analyzedTokens)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();
		foreach (var set in sets)
		{
			var answer = await Safe(
				$"synonym set {set}",
				() => client.GetAsync($"/_synonyms/{Uri.EscapeDataString(set)}?size=1000", cancellationToken),
				notes,
				"needs the manage_search_synonyms privilege"
			).ConfigureAwait(false);
			if (answer is null)
				continue;
			var rules = QueryRuleCheck.SynonymRulesFor(answer, words);
			sb
				.Append("Synonym set ")
				.Append(set)
				.Append(": ")
				.AppendLine(rules.Count == 0 ? "no rule mentions a word of the query" : "rules that mention a word of the query");
			foreach (var r in rules)
				sb.AppendLine("  " + r);
			sb.AppendLine();
		}
	}

	/// <summary>Runs one call. A refusal or an error becomes a note, never an exception.</summary>
	private static async Task<JsonNode?> Safe(string what, Func<Task<JsonNode>> call, List<string> notes, string? hint = null)
	{
		try
		{
			return await call().ConfigureAwait(false);
		}
		catch (HttpRequestException e)
		{
			notes.Add($"{what}: {e.Message}{(hint is null ? "" : " (" + hint + ")")}");
			return null;
		}
	}
}

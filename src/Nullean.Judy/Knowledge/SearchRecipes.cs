namespace Nullean.Judy.Knowledge;

/// <summary>One way to write a search request, with when it helps. The request is a template: the model swaps the example fields for the person's.</summary>
/// <param name="Name">A short slug.</param>
/// <param name="When">When this recipe tends to help, and what to watch for.</param>
/// <param name="Request">A Query DSL request with <c>{{query}}</c> and <c>{{size}}</c> placeholders.</param>
public sealed record SearchRecipe(string Name, string When, string Request);

/// <summary>
/// What judy knows about writing a first search request, shipped inside the tool so the guide needs no network and no consent to give advice.
/// It is a starting set of ideas, not a verdict: the guide measures every one on the person's own queries before it keeps any.
/// </summary>
public static class SearchRecipes
{
	/// <summary>The recipes, simplest first. Fields are examples.</summary>
	public static IReadOnlyList<SearchRecipe> All { get; } =
	[
		new(
			"title-boost",
			"Pages have a title and body text. Matching the title is a stronger sign of relevance than matching the body, so give it a boost (2 to 5). The safest first change.",
			"""{"size":"{{size}}","query":{"multi_match":{"query":"{{query}}","type":"best_fields","fields":["title^3","body"]}}}"""
		),
		new(
			"cross-fields",
			"The words of a query can match different fields (a product name in the title, a brand in another field). cross_fields treats the fields as one, so each word needs to match in any of them. Helps short, multi-word queries over several short fields.",
			"""{"size":"{{size}}","query":{"multi_match":{"query":"{{query}}","type":"cross_fields","operator":"and","fields":["title^2","brand","category"]}}}"""
		),
		new(
			"phrase-boost",
			"People often type a phrase that should appear as written. Add a phrase match in a should clause so pages with the words together rank above pages with the words apart.",
			"""{"size":"{{size}}","query":{"bool":{"must":[{"multi_match":{"query":"{{query}}","fields":["title^3","body"]}}],"should":[{"match_phrase":{"title":{"query":"{{query}}","boost":2}}}]}}}"""
		),
		new(
			"typo-tolerance",
			"Queries contain typos or word variants. fuzziness AUTO accepts small spelling errors. It can add noise on short or technical words, so measure it.",
			"""{"size":"{{size}}","query":{"multi_match":{"query":"{{query}}","fields":["title^3","body"],"fuzziness":"AUTO","prefix_length":1}}}"""
		),
		new(
			"semantic",
			"The index has a semantic_text field. A semantic query matches meaning, so it finds pages that use other words for the same idea. It is weaker on exact names, codes and rare terms.",
			"""{"size":"{{size}}","query":{"semantic":{"field":"semantic_body","query":"{{query}}"}}}"""
		),
		new(
			"hybrid-rrf",
			"The index has a semantic_text field and queries are a mix of exact terms and natural questions. Reciprocal rank fusion combines a lexical and a semantic ranking, so each covers the other's weakness. Usually the strongest start, and the most work to tune.",
			"""{"size":"{{size}}","retriever":{"rrf":{"rank_window_size":50,"retrievers":[{"standard":{"query":{"multi_match":{"query":"{{query}}","fields":["title^3","body"]}}}},{"standard":{"query":{"semantic":{"field":"semantic_body","query":"{{query}}"}}}}]}}}"""
		),
	];

	/// <summary>The recipes as text for a prompt: each with when it helps and its request.</summary>
	public static string ForPrompt() =>
		string.Join("\n\n", All.Select(r => $"Recipe {r.Name}\nWhen: {r.When}\nRequest: {r.Request}")) +
			"\n\nA recipe is an idea, not a rule. The fields in the recipes are examples: use only the fields of the current request. Skip a recipe that needs a field the index does not have (a semantic query needs a semantic_text field).";
}

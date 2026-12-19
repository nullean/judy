using Nullean.Judy.Cli.Ui;

namespace Nullean.Judy.Cli;

/// <summary>
/// The reasons a person can tick when they say a page of results is good or bad, in plain words for someone who has never judged a search.
/// Each reason carries the rule it implies, written as an instruction to the LLM judge. The ticked rules and the person's own words become
/// the query's <c>intent</c>, so the grades follow what the person said.
/// </summary>
internal static class ExampleReasons
{
	/// <summary>One tickable reason.</summary>
	/// <param name="Label">The short name shown in the menu.</param>
	/// <param name="Example">A line that says what it looks like in a page of results.</param>
	/// <param name="Rule">The rule it implies, as the judge reads it.</param>
	/// <param name="FirstPlace">True when the reason means the best result must come first.</param>
	internal sealed record Reason(string Label, string Example, string Rule, bool FirstPlace = false);

	public static IReadOnlyList<Reason> Good { get; } =
	[
		new("The results are what I meant", "most of them are the kind of thing I was looking for", "Results should be the kind of thing the searcher means."),
		new("The best answer is near the top", "I would not have to scroll to find it", "The best result should be near the top.", FirstPlace: true),
		new(
			"It covers what I might mean",
			"different readings of a short query all show up",
			"A short query may mean several things, and each reading should have a result."
		),
		new("Each title tells me what it is", "I can tell results apart without opening them", "A result is better when its title says what it is."),
	];

	public static IReadOnlyList<Reason> Bad { get; } =
	[
		new("The right result is missing", "I know it exists, and it is not on the page", "The right result must appear in the list."),
		new("The right result is there, but too low", "it is on the page, below things that matter less", "The best result must come first.", FirstPlace: true),
		new(
			"Many results are the wrong kind of thing",
			"I asked for one thing and got another",
			"A result of the wrong kind of thing is not relevant, however well it matches the words."
		),
		new(
			"They match a word, not what I meant",
			"the word is in the text, but the result is about something else",
			"A result that only shares a word with the query, and not its meaning, is not relevant."
		),
		new(
			"Too many near-duplicates",
			"the same thing again and again",
			"Near-duplicate results add nothing: a result is worth less when an earlier one covers the same thing."
		),
		new("Old or minor things come first", "the main, current thing is further down", "The main, current thing ranks above old or minor ones."),
	];

	/// <summary>The menu for a verdict, with a last entry that asks for the person's own words.</summary>
	public static IReadOnlyList<Choice> Menu(bool good) =>
		[
			.. (good ? Good : Bad).Select(r => new Choice(r.Label, r.Example, good ? "green" : "red")),
			new Choice("Something else", "I will say it in my own words"),
		];

	/// <summary>
	/// The intent a person's answers make: the rules of the ticked reasons, then their own words. Null when there is nothing to say.
	/// <paramref name="ticked"/> holds the menu positions; the last position, one past the reasons, is "something else" and adds no rule.
	/// </summary>
	public static (string? Intent, bool FirstPlace) Compose(bool good, IReadOnlyList<int> ticked, string? words)
	{
		var reasons = good ? Good : Bad;
		var chosen = ticked.Where(i => i >= 0 && i < reasons.Count).Distinct().Order().Select(i => reasons[i]).ToList();
		var parts = chosen.Select(r => r.Rule).ToList();
		if (!string.IsNullOrWhiteSpace(words))
			parts.Add(words.Trim());
		return (parts.Count == 0 ? null : string.Join(" ", parts.Select(p => p.EndsWith('.') ? p : p + ".")), chosen.Any(r => r.FirstPlace));
	}
}

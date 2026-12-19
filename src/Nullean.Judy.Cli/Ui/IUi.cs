using Nullean.Judy.Running;

namespace Nullean.Judy.Cli.Ui;

/// <summary>One choice in <see cref="IUi.ChooseAsync"/>: what the person sees, and what picking it buys them.</summary>
/// <param name="Label">The short name, such as <c>EIS</c>.</param>
/// <param name="Benefit">One line in plain words on what this choice gives, or what it costs.</param>
/// <param name="Colour">A Spectre colour for the label, such as <c>green</c>. Null for the default.</param>
public sealed record Choice(string Label, string Benefit, string? Colour = null);

/// <summary>What the live explorer needs to search while a person types.</summary>
/// <param name="Prompt">What to ask, such as <c>A single letter someone types first</c>.</param>
/// <param name="Note">A line under the prompt, such as that the search matches word starts. Null for none.</param>
/// <param name="Search">Runs the search for a query and a number of results. It is called again, with a bigger number, when the person pages past the end.</param>
/// <param name="PageSize">Rows per page.</param>
/// <param name="InitialPool">How many results the first search asks for.</param>
/// <param name="MaxPool">The most results any search asks for.</param>
/// <param name="PickMode">False to look: Enter in the query says "I have seen enough". True to pick: the query is fixed to <paramref name="Query"/> at the start and Enter on a row chooses it.</param>
/// <param name="Query">The query to start with. Empty to start typing.</param>
internal sealed record ExplorerRequest(
	string Prompt,
	string? Note,
	Func<string, int, CancellationToken, Task<IReadOnlyList<Hit>>> Search,
	int PageSize,
	int InitialPool,
	int MaxPool,
	bool PickMode = false,
	string Query = ""
);

/// <summary>What the person did in the live explorer.</summary>
/// <param name="Query">The query as it stood when they chose or left.</param>
/// <param name="Picked">The row they chose, or null when they left without one.</param>
/// <param name="Hits">The results they were looking at.</param>
internal sealed record ExplorerOutcome(string Query, Hit? Picked, IReadOnlyList<Hit>? Hits = null);

/// <summary>
/// How the guided commands talk to a person: say things, ask one question at a time, and show a table. There are two forms. The rich form
/// uses colour, selection lists and a spinner on a terminal. The plain form is text, line by line, for pipes, CI, <c>NO_COLOR</c>
/// and tests. Both ask the same questions in the same order, so a scripted answer works with either.
/// </summary>
internal interface IUi
{
	/// <summary>True when a person can answer questions right now.</summary>
	bool Interactive { get; }

	/// <summary>A heading for a stage.</summary>
	void Heading(string text);

	/// <summary>A line of explanation.</summary>
	void Say(string text);

	/// <summary>An explanation set apart from the questions: a titled box on a terminal, an indented paragraph in the plain form.</summary>
	void Panel(string title, string body);

	/// <summary>Something the person should not miss: a warning or a fact that changes what they will do.</summary>
	void Warn(string text);

	/// <summary>What to do next, as the <c>next:</c> line of the other commands.</summary>
	void Hint(string text);

	/// <summary>A table. Rows have as many cells as there are headers.</summary>
	void Table(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows);

	/// <summary>
	/// Asks for a line of text. The answer is trimmed. An empty answer returns <paramref name="fallback"/>. With <paramref name="validate"/>,
	/// an answer that gets a problem back is refused, the problem is shown and the question is asked again.
	/// </summary>
	Task<string> AskAsync(string question, string? fallback, CancellationToken cancellationToken, Func<string, Task<string?>>? validate = null);

	/// <summary>
	/// Asks for a line of text and offers <paramref name="candidates"/> to pick from (filterable on a terminal, numbered in the plain form).
	/// Any other text is accepted too, and checked by <paramref name="validate"/> as in <see cref="AskAsync"/>.
	/// </summary>
	Task<string> PickOrAskAsync(
		string question,
		IReadOnlyList<string> candidates,
		string? fallback,
		CancellationToken cancellationToken,
		Func<string, Task<string?>>? validate = null
	);

	/// <summary>
	/// Asks yes or no. An empty answer returns <paramref name="fallback"/>. A question that <paramref name="spends"/> (model calls, text sent
	/// outside the machine, a change to the request) is answered no when nobody can answer, so an unattended run never spends.
	/// </summary>
	Task<bool> ConfirmAsync(string question, bool fallback, CancellationToken cancellationToken, bool spends = false);

	/// <summary>Asks the person to pick one. Returns the index of the choice. An empty answer returns <paramref name="fallback"/>.</summary>
	Task<int> ChooseAsync(string question, IReadOnlyList<Choice> choices, int fallback, CancellationToken cancellationToken);

	/// <summary>
	/// Lets a person type a query and watch its results change, page through them and choose a row. Returns null when this form cannot do it
	/// (the plain form), and the caller asks with <see cref="AskAsync"/> instead.
	/// </summary>
	Task<ExplorerOutcome?> ExploreAsync(ExplorerRequest request, CancellationToken cancellationToken);

	/// <summary>
	/// Asks the person to tick any number of choices. Returns their positions, empty when they tick none. The plain form takes numbers such as
	/// <c>1,3</c>; a terminal shows a list to tick with the space bar.
	/// </summary>
	Task<IReadOnlyList<int>> ChooseManyAsync(string question, IReadOnlyList<Choice> choices, CancellationToken cancellationToken);

	/// <summary>
	/// Shows the review form: the verdict, the reasons, the person's own words and the best result on one screen, which the person can move through,
	/// go back in and change before they submit. Returns null when this form cannot do it (the plain form), and the caller asks the questions one by one.
	/// </summary>
	Task<ReviewAction?> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken);

	/// <summary>
	/// Shows answers the person has already given, one per row: the query, the verdict on its page, the best result and the reason. Quiet and
	/// borderless, so it reads as a record and not as a question.
	/// </summary>
	void Summary(string title, IReadOnlyList<IReadOnlyList<string>> rows);

	/// <summary>Runs work that takes a while, such as a search or a model call, and shows that it is running.</summary>
	Task<T> WorkAsync<T>(string what, Func<Task<T>> work);
}

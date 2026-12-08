namespace Nullean.Judy.Cli.Ui;

/// <summary>One choice in <see cref="IUi.ChooseAsync"/>: what the person sees, and what picking it buys them.</summary>
/// <param name="Label">The short name, such as <c>EIS</c>.</param>
/// <param name="Benefit">One line in plain words on what this choice gives, or what it costs.</param>
public sealed record Choice(string Label, string Benefit);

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

	/// <summary>Runs work that takes a while, such as a search or a model call, and shows that it is running.</summary>
	Task<T> WorkAsync<T>(string what, Func<Task<T>> work);
}

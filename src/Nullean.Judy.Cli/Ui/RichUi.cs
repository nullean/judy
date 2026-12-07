using Spectre.Console;

namespace Nullean.Judy.Cli.Ui;

/// <summary>
/// The rich form of <see cref="IUi"/>, for a person at a terminal: colour, a list to pick from and a spinner. It uses Spectre.Console
/// and is chosen only by <see cref="UiDetector"/>.
/// </summary>
internal sealed class RichUi(IAnsiConsole console) : IUi
{
	/// <inheritdoc />
	public bool Interactive => true;

	/// <inheritdoc />
	public void Heading(string text)
	{
		console.WriteLine();
		console.Write(new Rule($"[bold]{Markup.Escape(text)}[/]").LeftJustified());
	}

	/// <inheritdoc />
	public void Say(string text) => console.MarkupLine(Markup.Escape(text));

	/// <inheritdoc />
	public void Warn(string text) => console.MarkupLine("[yellow]warning:[/] " + Markup.Escape(text));

	/// <inheritdoc />
	public void Hint(string text) => console.MarkupLine("[grey]next:[/] " + Markup.Escape(text));

	/// <inheritdoc />
	public void Table(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows)
	{
		var table = new Table().Border(TableBorder.Rounded);
		foreach (var header in headers)
			table.AddColumn(new TableColumn($"[bold]{Markup.Escape(header)}[/]"));
		foreach (var row in rows)
			table.AddRow([.. row.Select(c => new Markup(Markup.Escape(c)))]);
		console.Write(table);
	}

	/// <inheritdoc />
	public Task<string> AskAsync(string question, string? fallback, CancellationToken cancellationToken)
	{
		var prompt = new TextPrompt<string>(Markup.Escape(question)).AllowEmpty();
		if (fallback is not null)
			prompt.DefaultValue(fallback).ShowDefaultValue();
		return prompt.ShowAsync(console, cancellationToken);
	}

	/// <inheritdoc />
	public Task<bool> ConfirmAsync(string question, bool fallback, CancellationToken cancellationToken) =>
		new ConfirmationPrompt(Markup.Escape(question)) { DefaultValue = fallback }.ShowAsync(console, cancellationToken);

	/// <inheritdoc />
	public async Task<int> ChooseAsync(string question, IReadOnlyList<Choice> choices, int fallback, CancellationToken cancellationToken)
	{
		var labels = choices.Select((c, i) => $"{c.Label}: {c.Benefit}").ToList();
		var prompt = new SelectionPrompt<string>().Title(Markup.Escape(question)).AddChoices(labels.Select(Markup.Escape));
		var picked = await prompt.ShowAsync(console, cancellationToken).ConfigureAwait(false);
		var index = labels.FindIndex(l => Markup.Escape(l) == picked);
		return index < 0 ? fallback : index;
	}

	/// <inheritdoc />
	public async Task<T> WorkAsync<T>(string what, Func<Task<T>> work)
	{
		T result = default!;
		await console.Status().StartAsync(Markup.Escape(what), async _ => result = await work().ConfigureAwait(false)).ConfigureAwait(false);
		return result;
	}
}

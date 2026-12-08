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
		console.Write(new Rule($"[bold blue]{Markup.Escape(text)}[/]").LeftJustified().RuleStyle("blue"));
		console.WriteLine();
	}

	/// <inheritdoc />
	public void Say(string text) => console.MarkupLine(Markup.Escape(text));

	/// <inheritdoc />
	public void Panel(string title, string body) =>
		console.Write(new Panel(new Markup(Markup.Escape(body)))
		{
			Header = new PanelHeader($"[bold]{Markup.Escape(title)}[/]"),
			Border = BoxBorder.Rounded,
			Padding = new Padding(1, 0, 1, 0),
		});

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
	public async Task<string> AskAsync(string question, string? fallback, CancellationToken cancellationToken, Func<string, Task<string?>>? validate = null)
	{
		while (true)
		{
			var prompt = new TextPrompt<string>("[bold]" + Markup.Escape(question) + "[/]").AllowEmpty();
			if (fallback is not null)
				prompt.DefaultValue(fallback).ShowDefaultValue();
			var answer = (await prompt.ShowAsync(console, cancellationToken).ConfigureAwait(false)).Trim();
			var value = answer.Length == 0 ? fallback ?? "" : answer;
			var problem = validate is null || value.Length == 0 ? null : await validate(value).ConfigureAwait(false);
			if (problem is null)
			{
				console.MarkupLine("[green]\u2713[/] [grey]" + Markup.Escape(value) + "[/]");
				return value;
			}

			console.MarkupLine("[red]" + Markup.Escape(problem) + "[/]");
		}
	}

	/// <inheritdoc />
	public async Task<string> PickOrAskAsync(
		string question,
		IReadOnlyList<string> candidates,
		string? fallback,
		CancellationToken cancellationToken,
		Func<string, Task<string?>>? validate = null
	)
	{
		if (candidates.Count == 0)
			return await AskAsync(question, fallback, cancellationToken, validate).ConfigureAwait(false);
		const string other = "Type another name...";
		while (true)
		{
			var prompt = new SelectionPrompt<string>()
				.Title("[bold]" + Markup.Escape(question) + "[/]")
				.PageSize(10)
				.EnableSearch()
				.SearchPlaceholderText("Type to filter")
				.AddChoices(candidates.Select(Markup.Escape).Append(other));
			var picked = await prompt.ShowAsync(console, cancellationToken).ConfigureAwait(false);
			if (picked == other)
				return await AskAsync(question, fallback, cancellationToken, validate).ConfigureAwait(false);
			var value = candidates.First(c => Markup.Escape(c) == picked);
			var problem = validate is null ? null : await validate(value).ConfigureAwait(false);
			if (problem is null)
			{
				console.MarkupLine("[green]\u2713[/] [grey]" + Markup.Escape(value) + "[/]");
				return value;
			}

			console.MarkupLine("[red]" + Markup.Escape(problem) + "[/]");
		}
	}

	/// <inheritdoc />
	public Task<bool> ConfirmAsync(string question, bool fallback, CancellationToken cancellationToken, bool spends = false) =>
		new ConfirmationPrompt("[bold]" + Markup.Escape(question) + "[/]") { DefaultValue = fallback }.ShowAsync(console, cancellationToken);

	/// <inheritdoc />
	public async Task<int> ChooseAsync(string question, IReadOnlyList<Choice> choices, int fallback, CancellationToken cancellationToken)
	{
		var labels = choices.Select((c, i) => $"{c.Label}: {c.Benefit}").ToList();
		var prompt = new SelectionPrompt<string>().Title("[bold]" + Markup.Escape(question) + "[/]").AddChoices(labels.Select(Markup.Escape));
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

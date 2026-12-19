using Nullean.Judy.Running;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Nullean.Judy.Cli.Ui;

/// <summary>
/// The rich form of <see cref="IUi"/>, for a person at a terminal: colour, a list to pick from and a spinner. It uses Spectre.Console
/// and is chosen only by <see cref="UiDetector"/>.
/// </summary>
internal sealed class RichUi(IAnsiConsole console) : IUi
{
	static RichUi() =>
		// Ctrl+C always quits, wherever the person is. It is not an error: the guide reads its files and carries on later, so the exit code is 0
		Console.CancelKeyPress += (_, e) =>
		{
			e.Cancel = true;
			Quit();
		};

	private static void Quit()
	{
		// show the cursor again, which a live display hides
		Console.Out.Write("\e[?25h\n");
		Console.Out.Write("Stopped. Run judy guide again to carry on where you left off.\n");
		Console.Out.Flush();
		Environment.Exit(0);
	}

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
	public void Say(string text)
	{
		foreach (var line in Wrap(text, Math.Min(console.Profile.Width, ReadableWidth)))
			console.MarkupLine(Markup.Escape(line));
	}

	/// <summary>A paragraph is easier to read at about this many columns, however wide the terminal is.</summary>
	private const int ReadableWidth = 84;

	/// <summary>Breaks text at spaces so no line is longer than <paramref name="width"/>. Existing line breaks stay.</summary>
	internal static IEnumerable<string> Wrap(string text, int width)
	{
		foreach (var paragraph in text.Split('\n'))
		{
			var line = "";
			foreach (var word in paragraph.Split(' '))
			{
				if (line.Length > 0 && line.Length + 1 + word.Length > width)
				{
					yield return line;
					line = word;
				}
				else
					line = line.Length == 0 ? word : line + " " + word;
			}

			yield return line;
		}
	}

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
	public void Hint(string text)
	{
		var lines = Wrap(text, Math.Min(console.Profile.Width, ReadableWidth) - 6).ToList();
		for (var i = 0; i < lines.Count; i++)
			console.MarkupLine((i == 0 ? "[grey]next:[/] " : "      ") + Markup.Escape(lines[i]));
	}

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
	public async Task<ReviewAction?> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken)
	{
		var model = new ReviewModel(request);
		ReviewAction? outcome = null;

		string Mark(bool on, string glyphOn, string glyphOff, string colour) => on ? $"[bold {Hue(colour)}]{glyphOn}[/]" : $"[grey]{glyphOff}[/]";

		IRenderable Render()
		{
			var state = model.State;
			var rows = model.Rows();
			var current = rows[Math.Min(model.Cursor, rows.Count - 1)];

			bool At(ReviewRowKind kind, int index = 0) => current.Kind == kind && current.Index == index;

			string Pointer(bool here) => here ? "[bold cyan]›[/]" : " ";

			var lines = new List<string>
			{
				$"[bold cyan]▸ Judge this page of results for[/] [bold]“{Markup.Escape(request.Query)}”[/]",
				"",
				"[bold]1[/] [bold]Is this a good page?[/]",
			};
			for (var i = 0; i < ReviewModel.Verdicts.Count; i++)
			{
				var v = ReviewModel.Verdicts[i];
				var on = state.Verdict == i;
				lines.Add(
					$"  {Pointer(At(ReviewRowKind.Verdict, i))} {Mark(on, "◉", "○", v.Colour ?? "white")} [bold {Hue(v.Colour)}]{Markup.Escape(v.Label)}[/] [grey]{Markup.Escape(v.Benefit)}[/]"
				);
			}

			lines.Add("");
			if (model.Menu.Count == 0)
				lines.Add("[grey]2 Answer the first question and the reasons appear here.[/]");
			else
			{
				var good = state.Verdict == 0;
				lines.Add($"[bold]2[/] [bold]{(good ? "What makes it good?" : "What is wrong with it?")}[/] [grey](Enter or Space ticks, as many as apply)[/]");
				for (var i = 0; i < model.Menu.Count; i++)
				{
					var reason = model.Menu[i];
					var on = state.Ticked.Contains(i);
					lines.Add(
						$"  {Pointer(At(ReviewRowKind.Reason, i))} {Mark(on, "✅", "⬜", good ? "green" : "red")} {(on ? "[bold]" : "")}{Markup.Escape(reason.Label)}{(on ? "[/]" : "")} [grey]{Markup.Escape(reason.Benefit)}[/]"
					);
				}

				lines.Add("");
				var here = At(ReviewRowKind.Words);
				lines.Add("[bold]3[/] [bold]In your own words[/] [grey](optional)[/]");
				lines.Add(
					$"  {Pointer(here)} [cyan]{Markup.Escape(state.Words)}[/]{(here ? "[slowblink invert] [/]" : state.Words.Length == 0 ? "[grey]what should this search return?[/]" : "")}"
				);
				if (state.Verdict == 0)
				{
					lines.Add("");
					lines.Add("[bold]4[/] [bold]The best result[/] [grey](optional)[/]");
					lines.Add(
						$"  {Pointer(At(ReviewRowKind.Best))} " +
							(state.BestId is null
								? "[grey]none chosen. Enter opens the results to choose one.[/]"
								: $"[green]✓[/] [bold]{Markup.Escape(state.BestId)}[/] {Markup.Escape(state.BestTitle ?? "")} [grey](Enter to change, Backspace to clear)[/]")
					);
				}
			}

			lines.Add("");
			var submit = At(ReviewRowKind.Submit);
			lines.Add($"  {Pointer(submit)} " + (submit ? "[bold black on green] Submit answers [/]" : "[green]Submit answers[/]"));
			lines.Add("");
			lines.Add(model.Message.Length > 0 ? $"[yellow]{Markup.Escape(model.Message)}[/]" : "");
			lines.Add(
				string.Join(
					"   ",
					Key("↑/↓", "move"),
					Key("Enter", "choose"),
					Key("Space", "tick"),
					Key("Shift+Tab", "back"),
					Key("Esc", "skip this example", "red")
				)
			);
			return new Markup(string.Join("\n", lines));
		}

		await console
			.Live(Render())
			.AutoClear(true)
			.StartAsync(async context =>
			{
				context.UpdateTarget(Render());
				context.Refresh();
				while (!cancellationToken.IsCancellationRequested && outcome is null)
				{
					var redraw = false;
					while (console.Input.IsKeyAvailable())
					{
						var key = console.Input.ReadKey(true);
						if (key is null)
							break;
						if (key.Value.KeyChar == '\u0003' || (key.Value.Key == ConsoleKey.C && key.Value.Modifiers.HasFlag(ConsoleModifiers.Control)))
							Quit();
						outcome = model.OnKey(key.Value);
						redraw = true;
						if (outcome is not null)
							break;
					}

					if (redraw)
						context.UpdateTarget(Render());
					await Task.Delay(30, cancellationToken).ConfigureAwait(false);
				}
			})
			.ConfigureAwait(false);
		return outcome;
	}

	/// <summary>
	/// A colour that reads well on light and dark themes. The plain ANSI red and green are dim or muddy in many terminal themes, so the two that carry meaning
	/// (good and bad) are fixed RGB values. Anything else passes through.
	/// </summary>
	private static string Hue(string? colour) => colour switch
	{
		"red" => "#ff5f5f",
		"green" => "#5fd75f",
		null => "default",
		_ => colour,
	};

	private static string Key(string key, string what, string colour = "cyan") => $"[bold {colour}]{Markup.Escape(key)}[/] [grey]{Markup.Escape(what)}[/]";

	/// <inheritdoc />
	public void Summary(string title, IReadOnlyList<IReadOnlyList<string>> rows)
	{
		console.MarkupLine($"[bold green]✓[/] [bold]{Markup.Escape(title)}[/]");
		var table = new Table().Border(TableBorder.None).HideHeaders().Collapse();
		table.AddColumn(new TableColumn("q").PadLeft(2));
		table.AddColumn("verdict");
		table.AddColumn("best");
		table.AddColumn("why");
		foreach (var row in rows)
		{
			var verdict = row[1] == "good" ? $"[bold {Hue("green")}]👍 good[/]" : row[1] == "bad" ? $"[bold {Hue("red")}]👎 bad[/]" : Markup.Escape(row[1]);
			table.AddRow(
				new Markup($"[bold cyan]{Markup.Escape(row[0])}[/]"),
				new Markup(verdict),
				new Markup(row[2].Length == 0 ? "[grey]no pick[/]" : $"best: [bold]{Markup.Escape(row[2])}[/]"),
				new Markup($"[grey]{Markup.Escape(row[3])}[/]")
			);
		}

		console.Write(table);
		console.WriteLine();
	}

	/// <inheritdoc />
	public async Task<string> AskAsync(string question, string? fallback, CancellationToken cancellationToken, Func<string, Task<string?>>? validate = null)
	{
		while (true)
		{
			var prompt = new TextPrompt<string>("[bold]" + Markup.Escape(question) + "[/]").AllowEmpty();
			if (!string.IsNullOrEmpty(fallback))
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
		var labels = choices.Select(c => $"[bold {Hue(c.Colour)}]{Markup.Escape(c.Label)}[/] [grey]{Markup.Escape(c.Benefit)}[/]").ToList();
		var prompt = new SelectionPrompt<string>().Title("[bold]" + Markup.Escape(question) + "[/]").AddChoices(labels);
		var picked = await prompt.ShowAsync(console, cancellationToken).ConfigureAwait(false);
		var index = labels.IndexOf(picked);
		return index < 0 ? fallback : index;
	}

	/// <inheritdoc />
	public async Task<T> WorkAsync<T>(string what, Func<Task<T>> work)
	{
		T result = default!;
		await console.Status().StartAsync(Markup.Escape(what), async _ => result = await work().ConfigureAwait(false)).ConfigureAwait(false);
		return result;
	}

	/// <inheritdoc />
	public Task<IReadOnlyList<int>> ChooseManyAsync(string question, IReadOnlyList<Choice> choices, CancellationToken cancellationToken)
	{
		var labels = choices.Select(c => $"[{Hue(c.Colour)}]{Markup.Escape(c.Label)}[/] [grey]({Markup.Escape(c.Benefit)})[/]").ToList();
		var prompt = new MultiSelectionPrompt<string>()
			.Title("[bold]" + Markup.Escape(question) + "[/]")
			.NotRequired()
			.InstructionsText("[grey](space to tick, enter to go on)[/]")
			.AddChoices(labels.Select(l => l));
		var picked = console.Prompt(prompt);
		IReadOnlyList<int> result = [.. labels.Select((l, i) => (l, i)).Where(x => picked.Contains(x.l)).Select(x => x.i)];
		console.MarkupLine(
			"[green]\u2713[/] [grey]" + Markup.Escape(result.Count == 0 ? "none" : string.Join(", ", result.Select(i => choices[i].Label))) + "[/]"
		);
		return Task.FromResult(result);
	}

	private static readonly TimeSpan SearchPause = TimeSpan.FromMilliseconds(250);

	/// <inheritdoc />
	public async Task<ExplorerOutcome?> ExploreAsync(ExplorerRequest request, CancellationToken cancellationToken)
	{
		var model = new ExplorerModel(request.PageSize, lookOnly: !request.PickMode, fixedQuery: request.PickMode);
		var pool = request.InitialPool;
		var status = "Type to search.";
		var version = 0;
		var dirty = false;
		var changed = DateTime.UtcNow;
		if (request.Query.Length > 0)
		{
			// a query to start with: search at once, and in pick mode go straight to the rows
			model.Start(request.Query, request.PickMode ? ExplorerFocus.Table : ExplorerFocus.Query);
			dirty = true;
			changed = DateTime.UtcNow - SearchPause;
			status = "searching…";
		}

		Task<(int Version, IReadOnlyList<Hit> Hits, bool More, string? Error)>? running = null;
		var result = default(ExplorerOutcome);
		var skipped = false;

		IRenderable Render(bool frozen = false)
		{
			var busy = running is not null || dirty;
			var spinner = Spinner.Known.Dots.Frames[(int)(Environment.TickCount64 / 80 % Spinner.Known.Dots.Frames.Count)];
			var head = new Markup(
				$"[bold cyan]▸ {Markup.Escape(request.Prompt)}[/]" + (request.Note is null ? "" : $"\n  [grey italic]{Markup.Escape(request.Note)}[/]")
			);
			var cursor = !frozen && model.Focus == ExplorerFocus.Query ? "[slowblink invert] [/]" : "";
			var query = new Panel(new Markup($"[bold green]Query ›[/] [bold cyan]{Markup.Escape(model.Query)}[/]{cursor}"))
			{
				Border = BoxBorder.Rounded,
				BorderStyle = new Style(frozen ? Color.Grey : Color.Green),
				Expand = true,
			};
			var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
			if (model.Hits.Count > 0)
			{
				var (headers, rows) = ExampleColumns.Build(model.Hits, model.From, request.PageSize, Math.Max(40, console.Profile.Width - 6));
				foreach (var header in headers)
					table.AddColumn(new TableColumn($"[bold cyan]{Markup.Escape(header)}[/]"));
				for (var r = 0; r < rows.Count; r++)
				{
					var highlighted = !frozen && model.Focus == ExplorerFocus.Table && r == model.Selected;
					table.AddRow([.. rows[r].Select(c => new Markup(highlighted ? "[black on cyan]" + Markup.Escape(c) + "[/]" : Markup.Escape(c)))]);
				}
			}

			var more = !model.Exhausted && model.Page == model.PageCount - 1 ? "+" : "";
			string line;
			if (frozen)
				line = model.Hits.Count == 0
					? "[grey]no results[/]"
					: $"[green]{model.Hits.Count}{(model.Exhausted ? "" : "+")} results[/] [grey]· page {model.Page + 1} of {model.PageCount}{more}[/]";
			else if (busy)
				line = $"[yellow]{spinner}[/] [yellow]{Markup.Escape(status.TrimEnd('…'))}[/]" +
					(model.Hits.Count > 0 ? $" [grey]· page {model.Page + 1} of {model.PageCount}{more}[/]" : "");
			else if (model.Hits.Count == 0)
				line = $"[grey]{Markup.Escape(status)}[/]";
			else
				line = $"[green]{Markup.Escape(status)}[/] [grey]· page {model.Page + 1} of {model.PageCount}{more}[/]";
			var keys = frozen
				? ""
				: !request.PickMode
					? string.Join(
						"   ",
						Key("type", "to search"),
						Key("←/→", "page"),
						Key(
							"Enter",
							model.Query.Trim().Length == 0 ? "skip this example" : "judge these results",
							model.Query.Trim().Length == 0 ? "grey" : "green"
						),
						Key("Esc", "skip", "red")
					)
					: string.Join("   ", Key("↑/↓", "move"), Key("←/→", "page"), Key("Enter", "pick", "green"), Key("Esc", "none of these", "red"));
			return new Rows(head, query, model.Hits.Count > 0 ? table : new Text(""), new Markup(line), new Markup(keys));
		}

		Task<(int, IReadOnlyList<Hit>, bool, string?)> Start(int forVersion, string query, int size, bool more)
		{
			return Task.Run<(int, IReadOnlyList<Hit>, bool, string?)>(
				async () =>
				{
					try
					{
						return (forVersion, await request.Search(query, size, cancellationToken).ConfigureAwait(false), more, null);
					}
					catch (Exception e) when (e is not OperationCanceledException)
					{
						return (forVersion, [], more, e.Message);
					}
				},
				cancellationToken
			);
		}

		await console
			.Live(Render())
			.AutoClear(false)
			.StartAsync(async context =>
			{
				context.UpdateTarget(Render());
				context.Refresh();
				while (!cancellationToken.IsCancellationRequested)
				{
					var redraw = false;
					while (console.Input.IsKeyAvailable())
					{
						var key = console.Input.ReadKey(true);
						if (key is null)
							break;
						if (key.Value.KeyChar == '\u0003' || (key.Value.Key == ConsoleKey.C && key.Value.Modifiers.HasFlag(ConsoleModifiers.Control)))
							Quit();
						var action = model.OnKey(key.Value);
						redraw = true;
						if (action is ExplorerAction.Pick or ExplorerAction.Skip or ExplorerAction.Done)
						{
							dirty = false;
							running = null;
							result = new ExplorerOutcome(model.Query, action == ExplorerAction.Pick ? model.Picked : null, model.Hits);
							skipped = action == ExplorerAction.Skip;
							context.UpdateTarget(Render(frozen: true));
							return;
						}

						if (action == ExplorerAction.Search)
						{
							version++;
							dirty = true;
							changed = DateTime.UtcNow;
							pool = request.InitialPool;
							status = "…";
						}
						else if (action == ExplorerAction.More && running is null)
						{
							pool = Math.Min(request.MaxPool, pool * 3);
							status = "fetching more…";
							running = Start(version, model.Query, pool, more: true);
						}
					}

					if (dirty && DateTime.UtcNow - changed >= SearchPause && running is null)
					{
						dirty = false;
						if (model.Query.Trim().Length == 0)
						{
							model.SetHits([], true);
							status = "Type to search.";
						}
						else
						{
							status = "searching…";
							running = Start(version, model.Query, pool, more: false);
						}

						redraw = true;
					}

					if (running is { IsCompleted: true })
					{
						var (forVersion, hits, more, error) = await running.ConfigureAwait(false);
						running = null;
						if (forVersion == version)
						{
							if (error is not null)
								status = "the search failed: " + error;
							else
							{
								model.SetHits(hits, hits.Count < pool || pool >= request.MaxPool, more);
								status = hits.Count == 0 ? "no results" : $"{hits.Count}{(model.Exhausted ? "" : "+")} results";
							}
						}

						redraw = true;
					}

					if (redraw || running is not null || dirty)
						context.UpdateTarget(Render());
					await Task.Delay(30, cancellationToken).ConfigureAwait(false);
				}
			})
			.ConfigureAwait(false);

		if (result is { Picked: { } picked })
			console.MarkupLine("[green]\u2713[/] [grey]" + Markup.Escape($"{result.Query} → {picked.Id} {picked.Title}".Trim()) + "[/]");
		else if (result is not null && (skipped || request.PickMode || result.Query.Length == 0))
			console.MarkupLine("[grey]" + Markup.Escape(request.PickMode ? "none of these" : "skipped") + "[/]");
		// leaving the query empty or with Esc is "skip", whatever was typed
		if (skipped && !request.PickMode)
			result = new ExplorerOutcome("", null, result?.Hits);
		return result;
	}
}

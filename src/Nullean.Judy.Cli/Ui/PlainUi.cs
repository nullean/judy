using System.Globalization;

namespace Nullean.Judy.Cli.Ui;

/// <summary>
/// The plain form of <see cref="IUi"/>: text, one question per line. It is what runs when output is piped, in CI, under <c>NO_COLOR</c> and
/// in tests. Answers come from <paramref name="input"/>; when it ends, every question returns its fallback, and
/// <see cref="InputEnded"/> says so.
/// </summary>
internal sealed class PlainUi(TextWriter output, TextReader input, bool interactive = false) : IUi
{
	/// <summary>True once a question found no more input.</summary>
	public bool InputEnded { get; private set; }

	/// <inheritdoc />
	public bool Interactive { get; } = interactive;

	/// <inheritdoc />
	public void Heading(string text)
	{
		output.WriteLine();
		output.WriteLine(text);
		output.WriteLine(new string('-', Math.Min(text.Length, 78)));
	}

	/// <inheritdoc />
	public void Say(string text) => output.WriteLine(text);

	/// <inheritdoc />
	public void Warn(string text) => output.WriteLine("warning: " + text);

	/// <inheritdoc />
	public void Hint(string text) => output.WriteLine("next: " + text);

	/// <inheritdoc />
	public void Table(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows)
	{
		var widths = headers.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();

		string Line(IReadOnlyList<string> cells) => string.Join("  ", cells.Select((c, i) => c.PadRight(widths[i]))).TrimEnd();

		output.WriteLine(Line(headers));
		foreach (var row in rows)
			output.WriteLine(Line(row));
	}

	private string? ReadAnswer()
	{
		var line = input.ReadLine();
		if (line is null)
			InputEnded = true;
		return line?.Trim();
	}

	/// <inheritdoc />
	public Task<string> AskAsync(string question, string? fallback, CancellationToken cancellationToken)
	{
		output.Write(fallback is null ? $"{question} " : $"{question} [{fallback}] ");
		var answer = ReadAnswer();
		if (answer is null)
			output.WriteLine();
		return Task.FromResult(string.IsNullOrEmpty(answer) ? fallback ?? "" : answer);
	}

	/// <inheritdoc />
	public Task<bool> ConfirmAsync(string question, bool fallback, CancellationToken cancellationToken)
	{
		while (true)
		{
			output.Write($"{question} [{(fallback ? "Y/n" : "y/N")}] ");
			var answer = ReadAnswer();
			if (answer is null)
			{
				output.WriteLine();
				return Task.FromResult(fallback);
			}

			if (answer.Length == 0)
				return Task.FromResult(fallback);
			if (answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase))
				return Task.FromResult(true);
			if (answer.Equals("n", StringComparison.OrdinalIgnoreCase) || answer.Equals("no", StringComparison.OrdinalIgnoreCase))
				return Task.FromResult(false);
			output.WriteLine("Answer y or n.");
		}
	}

	/// <inheritdoc />
	public Task<int> ChooseAsync(string question, IReadOnlyList<Choice> choices, int fallback, CancellationToken cancellationToken)
	{
		output.WriteLine(question);
		for (var i = 0; i < choices.Count; i++)
			output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {i + 1}) {choices[i].Label}: {choices[i].Benefit}"));
		while (true)
		{
			output.Write(string.Create(CultureInfo.InvariantCulture, $"Choose 1-{choices.Count} [{fallback + 1}] "));
			var answer = ReadAnswer();
			if (answer is null)
			{
				output.WriteLine();
				return Task.FromResult(fallback);
			}

			if (answer.Length == 0)
				return Task.FromResult(fallback);
			if (int.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= choices.Count)
				return Task.FromResult(number - 1);
			var byName = choices.ToList().FindIndex(c => c.Label.StartsWith(answer, StringComparison.OrdinalIgnoreCase));
			if (byName >= 0)
				return Task.FromResult(byName);
			output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Answer a number from 1 to {choices.Count}."));
		}
	}

	/// <inheritdoc />
	public async Task<T> WorkAsync<T>(string what, Func<Task<T>> work)
	{
		output.WriteLine(what + "...");
		return await work().ConfigureAwait(false);
	}
}

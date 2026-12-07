using AwesomeAssertions;
using Nullean.Judy.Cli.Ui;

namespace Nullean.Judy.Tests;

/// <summary>The plain form asks the same questions as the rich one, from text; the detector picks between them.</summary>
public class UiTests
{
	private static (PlainUi Ui, StringWriter Out) Plain(string answers)
	{
		var output = new StringWriter();
		return (new PlainUi(output, new StringReader(answers)), output);
	}

	private static readonly Choice[] Judges = [new("EIS", "uses the model on your cluster"), new("Anthropic", "needs ANTHROPIC_API_KEY")];

	[Test]
	public async Task A_choice_is_picked_by_number_or_by_the_start_of_its_name_and_an_empty_answer_takes_the_default()
	{
		var (ui, _) = Plain("2\nan\n\n");

		(await ui.ChooseAsync("Judge?", Judges, 0, CancellationToken.None)).Should().Be(1);
		(await ui.ChooseAsync("Judge?", Judges, 0, CancellationToken.None)).Should().Be(1);
		(await ui.ChooseAsync("Judge?", Judges, 0, CancellationToken.None)).Should().Be(0);
	}

	[Test]
	public async Task A_choice_shows_what_each_option_buys_and_asks_again_after_a_bad_answer()
	{
		var (ui, output) = Plain("9\nx\n1\n");

		var picked = await ui.ChooseAsync("Judge?", Judges, 1, CancellationToken.None);

		picked.Should().Be(0);
		output.ToString().Should().Contain("1) EIS: uses the model on your cluster").And.Contain("2) Anthropic: needs ANTHROPIC_API_KEY");
		output.ToString().Should().Contain("Answer a number from 1 to 2.");
	}

	[Test]
	public async Task Yes_and_no_are_read_in_either_case_and_a_bad_answer_is_asked_again()
	{
		var (ui, output) = Plain("Y\nno\nmaybe\ny\n\n");

		(await ui.ConfirmAsync("Go?", false, CancellationToken.None)).Should().BeTrue();
		(await ui.ConfirmAsync("Go?", true, CancellationToken.None)).Should().BeFalse();
		(await ui.ConfirmAsync("Go?", false, CancellationToken.None)).Should().BeTrue();
		output.ToString().Should().Contain("Answer y or n.");
		(await ui.ConfirmAsync("Go?", true, CancellationToken.None)).Should().BeTrue("an empty answer takes the default");
	}

	[Test]
	public async Task When_the_input_ends_every_question_returns_its_default_and_says_so()
	{
		var (ui, _) = Plain("");

		(await ui.AskAsync("Index?", "products", CancellationToken.None)).Should().Be("products");
		(await ui.ConfirmAsync("Go?", false, CancellationToken.None)).Should().BeFalse();
		(await ui.ChooseAsync("Judge?", Judges, 1, CancellationToken.None)).Should().Be(1);
		ui.InputEnded.Should().BeTrue();
	}

	[Test]
	public async Task A_text_answer_is_trimmed_and_an_empty_one_takes_the_default()
	{
		var (ui, output) = Plain("  my index  \n\n");

		(await ui.AskAsync("Index?", "products", CancellationToken.None)).Should().Be("my index");
		(await ui.AskAsync("Index?", "products", CancellationToken.None)).Should().Be("products");
		output.ToString().Should().Contain("Index? [products]");
	}

	[Test]
	public void The_plain_table_lines_up_its_columns_and_leaves_no_trailing_spaces()
	{
		var (ui, output) = Plain("");

		ui.Table(["set", "success@1"], [["wands", "0.806"], ["a", "1"]]);

		output.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Should().Be("set    success@1\nwands  0.806\na      1\n");
	}

	[Test]
	public async Task Work_says_what_it_is_doing_and_returns_the_result()
	{
		var (ui, output) = Plain("");

		var result = await ui.WorkAsync("Searching", () => Task.FromResult(42));

		result.Should().Be(42);
		output.ToString().Should().Contain("Searching...");
	}

	[Test]
	[Arguments(false, false, false, null, null, null, true)]
	[Arguments(true, false, false, null, null, null, false)]
	[Arguments(false, true, false, null, null, null, false)]
	[Arguments(false, false, true, null, null, null, false)]
	[Arguments(false, false, false, "1", null, null, false)]
	[Arguments(false, false, false, null, "true", null, false)]
	[Arguments(false, false, false, null, null, "dumb", false)]
	[Arguments(false, false, false, "", "", "xterm-256color", true)]
	public void The_rich_form_runs_only_for_a_person_at_a_terminal_who_did_not_ask_for_plain(
		bool outputRedirected,
		bool inputRedirected,
		bool plain,
		string? noColor,
		string? ci,
		string? term,
		bool expected
	)
	{
		string? Env(string name) => name switch
		{
			"NO_COLOR" => noColor,
			"CI" => ci,
			"TERM" => term,
			_ => null
		};

		UiDetector.UseRich(outputRedirected, inputRedirected, plain, Env).Should().Be(expected);
	}
}

using AwesomeAssertions;
using Nullean.Judy.Advising;
using Nullean.Judy.Cli;
using Nullean.Judy.Cli.Ui;

namespace Nullean.Judy.Tests;

/// <summary>The guide's polish: answers are trimmed and validated, candidates can be picked, a step that spends is never taken unattended, and the score is read in words.</summary>
public class GuidePolishTests
{
	private static (PlainUi Ui, StringWriter Out) Plain(string answers)
	{
		var output = new StringWriter();
		return (new PlainUi(output, new StringReader(answers)), output);
	}

	[Test]
	public async Task An_answer_is_trimmed()
	{
		var (ui, _) = Plain("  docs-index \n");

		(await ui.AskAsync("Index?", null, CancellationToken.None)).Should().Be("docs-index");
	}

	[Test]
	public async Task An_invalid_answer_is_refused_with_its_problem_and_asked_again()
	{
		var (ui, output) = Plain("missing\nreal\n");

		var answer = await ui.AskAsync("Index?", null, CancellationToken.None, a => Task.FromResult(a == "real" ? null : $"No index named '{a}'."));

		answer.Should().Be("real");
		output.ToString().Should().Contain("No index named 'missing'.");
	}

	[Test]
	public async Task Candidates_are_listed_and_picked_by_number_and_a_typed_name_is_still_validated()
	{
		var (ui, output) = Plain("2\n");
		var picked = await ui.PickOrAskAsync("Index?", ["alpha", "beta"], null, CancellationToken.None);
		picked.Should().Be("beta");
		output.ToString().Should().Contain("1) alpha").And.Contain("2) beta");

		var (ui2, output2) = Plain("nope\n1\n");
		var checkedAnswer = await ui2.PickOrAskAsync(
			"Index?",
			["alpha", "beta"],
			null,
			CancellationToken.None,
			a => Task.FromResult(a == "alpha" ? null : $"No '{a}'.")
		);
		checkedAnswer.Should().Be("alpha");
		output2.ToString().Should().Contain("No 'nope'.");
	}

	[Test]
	public async Task A_step_that_spends_is_answered_no_when_nobody_answers_and_a_free_one_takes_its_default()
	{
		var (ui, _) = Plain("");

		(await ui.ConfirmAsync("Send model calls?", true, CancellationToken.None, spends: true)).Should().BeFalse();
		(await ui.ConfirmAsync("Go on?", true, CancellationToken.None)).Should().BeTrue();
	}

	[Test]
	public async Task A_person_who_just_presses_Enter_on_a_step_that_spends_goes_ahead()
	{
		var (ui, _) = Plain("\n");

		(await ui.ConfirmAsync("Send model calls?", true, CancellationToken.None, spends: true)).Should().BeTrue();
	}

	private static StatusCell Cell(double success, int queries, int returned, int unjudged, int pending = 0) =>
		new(
			"s",
			"s.judgements.yaml",
			"lexical",
			queries,
			new Dictionary<string, double> { ["success@1"] = success },
			new TriageResult(queries, 0, [], 0, unjudged, returned),
			pending,
			0,
			null
		);

	[Test]
	public void A_score_with_mostly_unrated_pages_is_not_trusted_and_the_next_step_is_to_rate_them()
	{
		var verdict = GuideVerdict.Of([Cell(0.393, 28, 280, 260)]);

		verdict.Headline.Should().Contain("39%").And.Contain("fair");
		verdict.Trust.Should().Contain("93%").And.Contain("never been rated");
		verdict.Action.Should().Be(GuideAction.Judge);
		verdict.UnratedPages.Should().Be(260);
	}

	[Test]
	public void Pending_grades_come_before_improving_and_a_rated_set_goes_on_to_improve()
	{
		GuideVerdict.Of([Cell(0.8, 10, 100, 5, pending: 4)]).Action.Should().Be(GuideAction.Review);

		var rated = GuideVerdict.Of([Cell(0.8, 10, 100, 5)]);
		rated.Action.Should().Be(GuideAction.Improve);
		rated.Headline.Should().Contain("strong");
		rated.Trust.Should().Contain("trust");
	}

	[Test]
	[Arguments(0.1, "poor")]
	[Arguments(0.3, "fair")]
	[Arguments(0.6, "good")]
	[Arguments(0.9, "strong")]
	public void The_bands_name_the_score(double value, string band) => GuideVerdict.Band(value).Should().Be(band);

	[Test]
	public void The_bar_fills_in_proportion()
	{
		GuideVerdict.Bar(0.5, 10).Should().Be("█████░░░░░");
		GuideVerdict.Bar(2, 4).Should().Be("████");
	}
}

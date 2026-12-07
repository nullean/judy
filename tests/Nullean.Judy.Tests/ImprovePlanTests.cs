using AwesomeAssertions;
using Nullean.Judy.Advising;

namespace Nullean.Judy.Tests;

public class ImprovePlanTests
{
	private static StatusCell Cell(string set, string target, IReadOnlyList<TriagedQuery> misses, int unjudged, int returned, int pending = 0) =>
		new(
			set,
			set + ".judgements.yaml",
			target,
			10,
			new Dictionary<string, double>(),
			new TriageResult(10, 10 - misses.Count, misses, 0, unjudged, returned),
			pending,
			0,
			null
		);

	private static TriagedQuery Q(string id, MissKind kind, int? rank = 2) => new(id, "query " + id, kind, rank, 0, 0);

	[Test]
	public async Task Untrustworthy_numbers_are_settled_before_anything_is_tuned()
	{
		await Task.CompletedTask;
		var cells = new[]
		{
			Cell("a", "full", [Q("1", MissKind.UnjudgedAbove), Q("2", MissKind.UnjudgedAbove), Q("3", MissKind.RankedLow)], 6, 12, pending: 2),
		};

		var steps = ImprovePlan.Build(cells, new HashSet<string>(), null, "judy.yaml");
		var commands = steps.Select(s => s.Command.Split(' ').Take(2).Aggregate((x, y) => x + " " + y)).ToList();

		commands.Should().StartWith(["judy review", "judy judge", "judy judge"]);
		steps[0].Cost.Should().Be(StepCost.Person);
		steps[1].Command.Should().EndWith("--dry-run");
		steps[1].Cost.Should().Be(StepCost.Model);
		steps[2].Command.Should().Contain("--max-calls N");
		commands.IndexOf("judy issues").Should().BeGreaterThan(commands.IndexOf("judy review"));
	}

	[Test]
	public async Task The_plan_diagnoses_the_biggest_group_then_tunes_when_knobs_exist_then_runs_an_experiment_with_people_at_the_decisions()
	{
		await Task.CompletedTask;
		var cells = new[] { Cell("a", "full", [Q("1", MissKind.NotRetrieved, null), Q("2", MissKind.NotRetrieved, null)], 0, 20) };

		var steps = ImprovePlan.Build(cells, new HashSet<string> { "full" }, "relevance", "judy.yaml");
		var text = string.Join("\n", steps.Select(s => s.Command));

		text.Should().Contain("judy issues relevance --config judy.yaml");
		text.Should().Contain("judy diagnose a.judgements.yaml --target full --config judy.yaml --query 1 --query 2 --dry-run");
		text.IndexOf("judy tune", StringComparison.Ordinal).Should().BeLessThan(text.IndexOf("judy experiment start", StringComparison.Ordinal));
		text.IndexOf("judy experiment check", StringComparison.Ordinal).Should().BeLessThan(text.IndexOf("judy experiment adopt", StringComparison.Ordinal));
		steps.Last().Cost.Should().Be(StepCost.Person);
		steps.Single(s => s.Command.StartsWith("(make the change", StringComparison.Ordinal)).Cost.Should().Be(StepCost.Person);
	}

	[Test]
	public async Task Without_knobs_there_is_no_tune_step_and_without_real_misses_the_plan_says_to_look_again()
	{
		await Task.CompletedTask;
		var misses = new[] { Cell("a", "full", [Q("1", MissKind.RankedLow)], 0, 20) };
		var clean = new[] { Cell("a", "full", [], 0, 20) };

		ImprovePlan
			.Build(misses, new HashSet<string>(), null, null)
			.Select(s => s.Command)
			.Should()
			.NotContain(c => c.StartsWith("judy tune", StringComparison.Ordinal));
		var steps = ImprovePlan.Build(clean, new HashSet<string>(), null, null);

		steps.Should().ContainSingle().Which.Command.Should().Be("judy status");
		ImprovePlan.Text(steps).Should().Contain("nothing below has run");
	}

	[Test]
	public async Task A_project_with_many_problems_gets_a_short_plan_that_starts_with_the_worst_and_points_to_status()
	{
		await Task.CompletedTask;
		var cells = Enumerable
			.Range(0, 8)
			.Select(i => Cell("s" + i, "full", Enumerable.Range(0, i + 1).Select(n => Q("q" + n, MissKind.UnjudgedAbove)).ToList(), 9, 10))
			.ToList();

		var steps = ImprovePlan.Build(cells, new HashSet<string>(), null, null);

		steps
			.Where(s => s.Command.StartsWith("judy judge", StringComparison.Ordinal) && s.Command.EndsWith("--dry-run", StringComparison.Ordinal))
			.Should()
			.HaveCount(ImprovePlan.MaxSettleSteps);
		steps[0].Command.Should().Contain("s7.judgements.yaml");
		steps.Should().Contain(s => s.Command == "judy status" && s.Why.Contains("5 more problems"));
		steps.Count.Should().BeLessThan(12);
	}

	[Test]
	public void Runnable_is_the_free_steps_up_to_the_first_one_that_is_not()
	{
		PlanStep Step(string command, StepCost cost) => new(command, "why", cost);

		PlanStep[] steps =
		[
			Step("judy run a.yaml --target t", StepCost.Free),
			Step("judy status", StepCost.Free),
			Step("judy judge a.yaml --target t --dry-run", StepCost.Model),
			Step("judy issues", StepCost.Free),
		];

		ImprovePlan.Runnable(steps).Select(s => s.Command).Should().Equal("judy run a.yaml --target t", "judy status");
		ImprovePlan.Runnable([Step("judy experiment start \"what you change\"", StepCost.Free), Step("judy status", StepCost.Free)]).Should().BeEmpty();
		ImprovePlan.Runnable([Step("(make the change)", StepCost.Free)]).Should().BeEmpty();
	}

	[Test]
	public void Split_reads_what_Quote_writes_and_quoted_words()
	{
		string[] words = ["a b", "it's", "plain", ""];

		ShellWords.Split(string.Join(" ", words.Select(ShellWords.Quote))).Should().Equal(words);
		ShellWords.Split("judy tune 'my set.yaml' --note \"two words\"").Should().Equal("judy", "tune", "my set.yaml", "--note", "two words");
		Action unclosed = () => ShellWords.Split("a 'b");
		unclosed.Should().Throw<FormatException>();
	}

	[Test]
	public void The_same_status_step_is_not_listed_twice_when_no_real_misses_are_left()
	{
		var cells = Enumerable.Range(0, ImprovePlan.MaxSettleSteps + 2).Select(n => Cell("set" + n, "t", [], 0, 10, pending: 1)).ToList();

		var steps = ImprovePlan.Build(cells, new HashSet<string>(), null, null);

		steps.Count(s => s.Command == "judy status").Should().Be(1);
	}

	[Test]
	public void A_set_with_queries_and_no_rated_page_is_judged_before_anything_else()
	{
		var cell = new StatusCell(
			"wands",
			"wands.judgements.yaml",
			"lexical",
			20,
			new Dictionary<string, double>(),
			new TriageResult(0, 0, [], 0, 100, 100),
			0,
			0,
			null
		);

		var steps = ImprovePlan.Build([cell], new HashSet<string>(), null, null);

		steps[0].Command.Should().Be("judy judge wands.judgements.yaml --target lexical --dry-run");
		steps[0].Cost.Should().Be(StepCost.Model);
		steps[0].Why.Should().Contain("no score yet");
		steps.Select(s => s.Command).Should().NotContain(c => c.StartsWith("judy issues", StringComparison.Ordinal));
	}

	[Test]
	public void A_set_with_no_queries_asks_a_person_to_add_some()
	{
		var cell = new StatusCell(
			"empty",
			"empty.judgements.yaml",
			"lexical",
			0,
			new Dictionary<string, double>(),
			new TriageResult(0, 0, [], 0, 0, 0),
			0,
			0,
			null
		);

		var steps = ImprovePlan.Build([cell], new HashSet<string>(), null, null);

		steps[0].Command.Should().StartWith("judy import queries LOG --name empty");
		steps[0].Cost.Should().Be(StepCost.Person);
		ImprovePlan.Runnable(steps).Should().BeEmpty();
	}
}

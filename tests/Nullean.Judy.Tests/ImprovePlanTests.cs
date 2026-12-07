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
}

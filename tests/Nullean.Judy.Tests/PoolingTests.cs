using AwesomeAssertions;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

public class PoolingTests
{
	private static QueryRun Run(string[] ids, string? error = null) =>
		new(new JudgedQuery { Id = "q1", Q = "q" }, [.. ids.Select(i => new Hit(i, i, null, null))], null, null, error);

	private static RunResult Result(string target, params QueryRun[] queries) => new("s", target, 5, queries);

	[Test]
	public void Merge_takes_turns_by_rank_and_keeps_a_document_once()
	{
		var merged = Pooling.Merge([Result("a", Run(["x", "y", "z"])), Result("b", Run(["y", "w"]))]);

		merged.Queries[0].Hits.Select(h => h.Id).Should().Equal("x", "y", "w", "z");
		merged.TargetName.Should().Be("a+b");
	}

	[Test]
	public void Merge_keeps_the_results_of_a_target_that_worked_and_fails_only_when_all_failed()
	{
		var partial = Pooling.Merge([Result("a", Run([], "down")), Result("b", Run(["y"]))]);
		var failed = Pooling.Merge([Result("a", Run([], "down")), Result("b", Run([], "down"))]);

		partial.Queries[0].Error.Should().BeNull();
		partial.Queries[0].Hits.Select(h => h.Id).Should().Equal("y");
		failed.Queries[0].Error.Should().Be("down");
	}

	[Test]
	public void Merge_of_one_run_is_that_run()
	{
		var run = Result("a", Run(["x"]));

		Pooling.Merge([run]).Should().BeSameAs(run);
	}
}

using AwesomeAssertions;
using Nullean.Judy.Advising;

namespace Nullean.Judy.Tests;

public class IssuesTests
{
	[Test]
	[Arguments("indices.put_mapping", QueryShape.Identifier)]
	[Arguments("how to use _source", QueryShape.Identifier)]
	[Arguments("version 8x upgrade", QueryShape.Identifier)]
	[Arguments("what is a shard", QueryShape.Question)]
	[Arguments("rollups?", QueryShape.Question)]
	[Arguments("bulk", QueryShape.OneWord)]
	[Arguments("flush ml job", QueryShape.ShortPhrase)]
	[Arguments("how", QueryShape.OneWord)]
	[Arguments("search relevance tuning for logs", QueryShape.LongPhrase)]
	public async Task A_query_has_the_shape_of_how_it_is_written(string query, QueryShape expected)
	{
		await Task.CompletedTask;

		IssuesReport.ShapeOf(query).Should().Be(expected);
	}

	private static Miss M(string set, string target, string id, string q, MissKind kind, int? rank) =>
		new(set, set + ".judgements.yaml", target, new TriagedQuery(id, q, kind, rank, 0, 0));

	[Test]
	public async Task Only_real_misses_are_grouped_and_the_costliest_group_comes_first()
	{
		await Task.CompletedTask;
		Miss[] misses =
		[
			M("a", "full", "1", "bulk", MissKind.RankedLow, 2),
			M("a", "full", "2", "scroll", MissKind.RankedLow, 3),
			M("b", "nav", "3", "indices.put_mapping", MissKind.NotRetrieved, null),
			M("b", "nav", "4", "what is a shard", MissKind.UnjudgedAbove, 4),
			M("b", "nav", "5", "gone", MissKind.Stale, null),
			M("b", "nav", "6", "wait", MissKind.Pending, 2),
		];

		var issues = IssuesReport.Group(misses);

		issues.Should().HaveCount(2);
		issues[0].Shape.Should().Be(QueryShape.Identifier);
		issues[0].Impact.Should().Be(IssuesReport.NotRetrievedGap);
		issues[1].Impact.Should().Be(1 + 2);
		issues[1].Misses.Should().HaveCount(2);
	}

	[Test]
	public async Task The_text_gives_the_examples_the_cells_and_a_diagnose_command_for_the_worst_cell()
	{
		await Task.CompletedTask;
		Miss[] misses =
		[
			M("a", "full", "1", "bulk", MissKind.RankedLow, 2),
			M("a", "full", "2", "scroll", MissKind.RankedLow, 6),
			M("b", "nav", "3", "flush", MissKind.RankedLow, 2)
		];

		var text = IssuesReport.Text(IssuesReport.Group(misses), 4, "judy.yaml");

		text.Should().Contain("3 real misses in 1 groups").And.Contain("4 more misses are not real yet");
		text.Should().Contain("a on full").And.Contain("b on nav").And.Contain("e.g. \"scroll\"");
		text.Should().Contain("judy diagnose a.judgements.yaml --target full --config judy.yaml --query 2 --query 1 --dry-run");
	}

	[Test]
	public async Task No_real_misses_points_to_status()
	{
		await Task.CompletedTask;

		var text = IssuesReport.Text([], 3, null);

		text.Should().Contain("no real misses").And.Contain("3 misses are stale").And.Contain("judy status");
	}
}

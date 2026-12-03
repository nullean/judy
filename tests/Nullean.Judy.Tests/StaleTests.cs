using AwesomeAssertions;
using Nullean.Judy.Model;
using Nullean.Judy.Reporting;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Tests;

public class StaleTests
{
	private static JudgementSet Set() =>
		JudgementSet.Parse(
			"""
			name: s
			k: 3
			queries:
			  - {q: gone, id: a, ratings: {/gone: 3}}
			  - {q: here, id: b, ratings: {/here: 3}}
			  - {q: half, id: c, ratings: {/gone: 3, /here: 1}}
			"""
		);

	private static DelegateTarget Target() =>
		new("t", (r, _) => Task.FromResult(new SearchOutcome([new Hit(r.QueryId == "b" ? "/here" : "/other", null, null, null)], null)));

	private static Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlySet<string>>> OnlyHere =>
		(_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "/here" });

	private static async Task<(RunResult Run, Scorecard Card, ResultsData Data)> RunAsync(bool presence)
	{
		var set = Set();
		var run = await SetRunner.RunAsync(
			set,
			Target(),
			IdNormalizer.None,
			new RunOptions { Presence = presence ? OnlyHere : null },
			CancellationToken.None
		);
		var card = Scorecard.Compute(set, run, LabelBook.Create(set, IdNormalizer.None, null, false));
		return (run, card, ResultsData.From(run, card, "human"));
	}

	[Test]
	public async Task A_query_whose_relevant_pages_are_all_absent_is_marked_stale()
	{
		var (run, _, data) = await RunAsync(true);

		run.Queries.Select(q => q.Stale).Should().Equal(true, false, false);
		data.Stale.Should().Be(1);
	}

	[Test]
	public async Task A_stale_query_still_counts_as_a_miss_in_every_mean()
	{
		var (_, withPresence, _) = await RunAsync(true);
		var (_, without, _) = await RunAsync(false);

		withPresence.Overall.Queries.Should().Be(3);
		withPresence.Overall.Means["success@1"].Should().Be(without.Overall.Means["success@1"]);
		withPresence.Overall.Means["success@1"].Should().BeApproximately(1.0 / 3, 1e-9);
		withPresence.Queries[0].Scorable.Should().BeTrue();
	}

	[Test]
	public async Task Without_a_presence_function_nothing_is_stale()
	{
		var (run, _, data) = await RunAsync(false);

		run.Queries.Should().OnlyContain(q => !q.Stale);
		data.Stale.Should().Be(0);
	}

	[Test]
	public async Task Stale_survives_the_results_file_and_a_clean_run_writes_no_stale_keys()
	{
		var (_, _, data) = await RunAsync(true);
		var yaml = data.ToYaml();

		yaml.Should().Contain("stale: 1").And.Contain("stale: true");
		var back = ResultsData.Parse(yaml);
		back.Stale.Should().Be(1);
		back.Items.Select(i => i.Stale).Should().Equal(true, false, false);

		var (_, _, clean) = await RunAsync(false);
		clean.ToYaml().Should().NotContain("stale");
	}

	[Test]
	public async Task The_report_lists_stale_judgements_apart_from_ranked_misses()
	{
		var (_, _, data) = await RunAsync(true);
		var misses = data.Items.Where(i => i.Error is null && i.FirstRelevantRank is null && i.Metrics.Count > 0).ToList();

		var text = ReportWriter.Text(data, [], misses);

		text.Should().Contain("misses: no relevant result in the top 3 (1)");
		text.Should().Contain("stale judgements: every relevant page is missing from the index (1)");
		var stale = text[text.IndexOf("stale judgements", StringComparison.Ordinal)..];
		stale.Should().Contain("gone").And.NotContain("half");
		PlainWords.Scorecard(data, [], misses).Should().Contain(l => l.Contains("not in the index", StringComparison.Ordinal));
	}

	[Test]
	public async Task The_presence_function_for_a_lookup_asks_in_chunks_and_returns_what_it_finds()
	{
		var calls = new List<int>();
		var lookup = new FakeLookup(calls);
		var ids = Enumerable.Range(0, DocPresence.ChunkSize * 2 + 1).Select(i => "/p" + i).ToList();

		var found = await DocPresence.For(lookup)(ids, CancellationToken.None);

		calls.Should().Equal(DocPresence.ChunkSize, DocPresence.ChunkSize, 1);
		found.Should().BeEquivalentTo(ids.Where(i => i.EndsWith('0') || i.EndsWith('5')));
	}

	private sealed class FakeLookup(List<int> calls) : IDocLookup
	{
		public Task<IReadOnlyList<Hit>> LookupAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
		{
			calls.Add(ids.Count);
			return Task.FromResult<IReadOnlyList<Hit>>([.. ids.Where(i => i.EndsWith('0') || i.EndsWith('5')).Select(i => new Hit(i, null, null, null))]);
		}
	}
}

using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Configuration;
using Nullean.Judy.Import;
using Nullean.Judy.Model;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

/// <summary>Adding one query to a set: as text that keeps the file's comments, with the pages checked against the index first.</summary>
public class AddTests
{
	private const string Set =
		"""
		# the first set of the shop
		name: shop
		k: 5
		queries:
		  # a hand-picked one
		  - q: red shoes
		    id: q1
		    ratings: {/shoes/red: 3}
		""";

	private const string Config = "targets:\n  lexical: {run: {file: x.run}}\n  semantic: {run: {file: x.run}}\ndocs: {id: id}\n";

	private sealed class Index(string name, string[] returns, params string[] present) : ISearchTarget, IDocLookup
	{
		public string Name { get; } = name;

		public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
			Task.FromResult(new SearchOutcome([.. returns.Select(r => new Hit(r, "Title of " + r, null, null))], null));

		public Task<IReadOnlyList<Hit>> LookupAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<Hit>>([.. ids.Where(present.Contains).Select(i => new Hit(i, null, null, null))]);

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	private sealed class Scratch : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-add-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();

		public Scratch()
		{
			File.WriteAllText(Path.Combine(Dir, "shop.judgements.yaml"), Set);
			File.WriteAllText(Path.Combine(Dir, "judy.yaml"), Config);
		}

		public string SetText => File.ReadAllText(Path.Combine(Dir, "shop.judgements.yaml"));

		public JudyCli Cli() =>
			new(
				Out,
				Err,
				Dir,
				_ => null,
				(_, t) => t.Name == "lexical"
					? new Index("lexical", ["/shoes/blue", "/shoes/red"], "/shoes/red", "/shoes/blue")
					: new Index("semantic", ["/shoes/red", "/boots/red"], "/shoes/red", "/boots/red")
			);

		public void Dispose() => Directory.Delete(Dir, true);
	}

	[Test]
	public void A_query_is_appended_as_text_so_the_comments_stay()
	{
		var result = SetAppender.Append(Set, new JudgedQuery { Id = "blue hat", Q = "blue hat", Ratings = [new("/hats/blue", 3)] });

		result.Should().StartWith("# the first set of the shop").And.Contain("# a hand-picked one");
		var set = JudgementSet.Parse(result);
		set.Queries.Select(q => q.Q).Should().Equal("red shoes", "blue hat");
		set.Queries[1].Ratings.Select(r => (r.Key, r.Value)).Should().Equal(("/hats/blue", 3));
	}

	[Test]
	public void A_query_the_set_already_has_is_refused_by_id_or_by_text()
	{
		var sameText = () => SetAppender.Append(Set, new JudgedQuery { Id = "other", Q = "Red Shoes" });
		var sameId = () => SetAppender.Append(Set, new JudgedQuery { Id = "q1", Q = "green shoes" });

		sameText.Should().Throw<FormatException>().WithMessage("*already has*");
		sameId.Should().Throw<FormatException>().WithMessage("*already has*");
	}

	[Test]
	public void An_empty_queries_list_is_filled()
	{
		var result = SetAppender.Append("name: s\nk: 5\nqueries: []\n", new JudgedQuery { Id = "a b", Q = "a b" });

		JudgementSet.Parse(result).Queries.Select(q => q.Q).Should().Equal("a b");
	}

	[Test]
	public void A_file_whose_queries_are_not_last_is_refused_rather_than_damaged()
	{
		var text = "name: s\nk: 5\nqueries:\n  - q: one\n    id: one\n    ratings: {}\ngates:\n  lexical: {success@1: 0.5}\n";

		var act = () => SetAppender.Append(text, new JudgedQuery { Id = "two", Q = "two" });

		act.Should().Throw<FormatException>();
	}

	[Test]
	public async Task Why_becomes_the_intent_and_first_the_required_rank_of_a_new_query()
	{
		using var s = new Scratch();

		var code = await s.Cli().AddAsync(
			"blue shoes",
			"shop",
			["/shoes/blue"],
			null,
			null,
			null,
			5,
			false,
			CancellationToken.None,
			why: "Wants the blue pair",
			first: true
		);

		code.Should().Be(ExitCode.Ok);
		var added = JudgementSet.Parse(s.SetText).Queries.Single(q => q.Q == "blue shoes");
		added.Intent.Should().Be("Wants the blue pair");
		added.RequiredRank.Should().Be(1);
		added.Ratings.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, int>("/shoes/blue", 3));
		s.Out.ToString().Should().Contain("which must be first");
	}

	[Test]
	public async Task Why_and_first_are_added_to_a_query_that_was_waiting_for_its_page_and_keep_its_own_intent()
	{
		using var s = new Scratch();
		await s.Cli().AddAsync("crimson shoes", "shop", null, null, null, null, 5, false, CancellationToken.None);
		var text = s.SetText.Replace("  - q: crimson shoes", "  - q: crimson shoes\n    intent: Looks for the dark red ones", StringComparison.Ordinal);
		File.WriteAllText(Path.Combine(s.Dir, "shop.judgements.yaml"), text);

		var code = await s.Cli().AddAsync(
			"crimson shoes",
			"shop",
			["/shoes/red"],
			null,
			null,
			null,
			5,
			false,
			CancellationToken.None,
			why: "Red is the closest",
			first: true
		);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var query = JudgementSet.Parse(s.SetText).Queries.Single(q => q.Q == "crimson shoes");
		query.Intent.Should().Be("Looks for the dark red ones. Red is the closest");
		query.RequiredRank.Should().Be(1);
		query.Ratings.Should().ContainSingle();
	}

	[Test]
	public async Task First_without_a_page_is_refused_but_why_alone_is_kept_as_the_intent_of_an_unrated_query()
	{
		using var s = new Scratch();

		var refused = await s.Cli().AddAsync("blue shoes", "shop", null, null, null, null, 5, false, CancellationToken.None, first: true);
		var kept = await s.Cli().AddAsync("blue shoes", "shop", null, null, null, null, 5, false, CancellationToken.None, why: "Blue ones, any style");

		refused.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("--first").And.Contain("--match");
		kept.Should().Be(ExitCode.Ok);
		var query = JudgementSet.Parse(s.SetText).Queries.Single(q => q.Q == "blue shoes");
		query.Intent.Should().Be("Blue ones, any style");
		query.Ratings.Should().BeEmpty();
	}

	[Test]
	public async Task A_page_that_exists_is_rated_3_and_the_comments_survive()
	{
		using var s = new Scratch();

		var code = await s.Cli().AddAsync("blue shoes", "shop", ["/shoes/blue"], null, null, null, 5, false, CancellationToken.None);

		code.Should().Be(ExitCode.Ok);
		s.SetText.Should().Contain("# a hand-picked one").And.Contain("/shoes/blue: 3");
		JudgementSet.Parse(s.SetText).Queries.Should().HaveCount(2);
	}

	[Test]
	public async Task A_page_that_is_not_in_the_index_is_refused_and_nothing_is_written()
	{
		using var s = new Scratch();

		var code = await s.Cli().AddAsync("blue shoes", "shop", ["/shoes/blue", "/shoes/typo"], null, null, null, 5, false, CancellationToken.None);

		code.Should().NotBe(ExitCode.Ok);
		s.Err.ToString().Should().Contain("/shoes/typo");
		s.SetText.Should().Be(Set);
	}

	[Test]
	public async Task With_no_page_named_the_pooled_results_are_listed_with_each_targets_rank()
	{
		using var s = new Scratch();

		var code = await s.Cli().AddAsync("crimson shoes", "shop", null, null, null, null, 5, false, CancellationToken.None);

		code.Should().Be(ExitCode.Ok);
		var text = s.Out.ToString();
		text.Should().Contain("/shoes/red  Title of /shoes/red  [lexical:#2 semantic:#1]");
		text.Should().Contain("/boots/red");
		text.Should().Contain("not here").And.Contain("--match <id>");
		var added = JudgementSet.Parse(s.SetText).Queries[^1];
		added.Q.Should().Be("crimson shoes");
		added.Ratings.Should().BeEmpty();
	}

	[Test]
	public async Task A_duplicate_query_is_refused_through_the_command()
	{
		using var s = new Scratch();

		var code = await s.Cli().AddAsync("red shoes", "shop", null, null, null, null, 5, false, CancellationToken.None);

		code.Should().NotBe(ExitCode.Ok);
		s.SetText.Should().Be(Set);
	}

	[Test]
	public async Task A_query_added_with_no_page_is_rated_by_a_second_add_with_match()
	{
		using var s = new Scratch();
		await s.Cli().AddAsync("crimson shoes", "shop", null, null, null, null, 5, false, CancellationToken.None);

		var code = await s.Cli().AddAsync("crimson shoes", "shop", ["/shoes/red"], null, null, null, 5, false, CancellationToken.None);

		code.Should().Be(ExitCode.Ok);
		var set = JudgementSet.Parse(s.SetText);
		set.Queries.Should().HaveCount(2);
		set.Queries[1].Ratings.Select(r => (r.Key, r.Value)).Should().Equal(("/shoes/red", 3));
		s.SetText.Should().Contain("# a hand-picked one");
	}

	[Test]
	public void Rating_a_hand_formatted_query_is_refused_not_rewritten()
	{
		var text = "name: s\nk: 5\nqueries:\n  - {q: one, id: one, ratings: {}}\n";

		var act = () => SetAppender.Rate(text, "one", ["/a"]);

		act.Should().Throw<FormatException>().WithMessage("*by hand*");
	}

	[Test]
	public async Task A_set_that_does_not_exist_is_refused_with_the_flag_that_starts_one_and_created_with_it()
	{
		using var s = new Scratch();

		var refused = await s.Cli().AddAsync("blue shoes", "fresh", ["/shoes/blue"], null, null, null, 5, false, CancellationToken.None);
		var made = await s.Cli().AddAsync(
			"blue shoes",
			"fresh",
			["/shoes/blue"],
			null,
			null,
			null,
			5,
			false,
			CancellationToken.None,
			why: "The blue pair",
			create: true
		);

		refused.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("No set at fresh.judgements.yaml. Add --create to start one.");
		made.Should().Be(ExitCode.Ok);
		var set = JudgementSet.Parse(File.ReadAllText(Path.Combine(s.Dir, "fresh.judgements.yaml")));
		set.Name.Should().Be("fresh");
		set.K.Should().Be(10);
		set.Queries.Should().ContainSingle().Which.Intent.Should().Be("The blue pair");
		s.Out.ToString().Should().Contain("created, named fresh");
	}
}

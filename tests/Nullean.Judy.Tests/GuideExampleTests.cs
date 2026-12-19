using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Cli.Ui;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

/// <summary>
/// The guide asks for example queries, shows the hits, and records the document a person says should be first as a rating they made
/// themselves, with the reason as intent. Scripted answers stand in for the person; a fake index stands in for the search.
/// </summary>
public class GuideExampleTests
{
	private const string Config =
		"clusters:\n  live: {url: \"env:ES_URL\"}\ntargets:\n  lexical:\n    dsl: {cluster: live, index: docs, file: queries/lexical.json}\ndocs: {id: _id, title: title, text: [body]}\njudge: {provider: anthropic}\n";

	private sealed class Index(Func<string, string[]> returns, params string[] present) : ISearchTarget, IDocLookup, IPrefixSearch
	{
		public List<(string Query, int Size)> Searches { get; } = [];
		public List<(string Query, int Size)> PrefixSearches { get; } = [];
		public Func<string, string[]>? Prefixed { get; init; }
		public string Name => "lexical";

		public Func<SearchRequest, CancellationToken, Task<SearchOutcome>>? PrefixSearch =>
			Prefixed is null
				? null
				: (request, _) =>
				{
					PrefixSearches.Add((request.Query, request.Size));
					return Task.FromResult(
						new SearchOutcome([.. Prefixed(request.Query).Take(request.Size).Select(r => new Hit(r, "Title of " + r, null, null))], null)
					);
				};

		public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
		{
			Searches.Add((request.Query, request.Size));
			return Task.FromResult(
				new SearchOutcome([.. returns(request.Query).Take(request.Size).Select(r => new Hit(r, "Title of " + r, null, null))], null)
			);
		}

		public Task<IReadOnlyList<Hit>> LookupAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<Hit>>([.. ids.Where(present.Contains).Select(i => new Hit(i, null, null, null))]);

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	private sealed class Project : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-examples-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();
		public Index Search { get; }

		public Project(Func<string, string[]> returns, params string[] present) : this(new Index(returns, present))
		{ }

		public Project(Index search)
		{
			Search = search;
			File.WriteAllText(Path.Combine(Dir, "judy.yaml"), Config);
		}

		public JudyCli Cli() => new(Out, Err, Dir, _ => null, (_, _) => Search);

		public PlainUi Ui(string answers) => new(Out, new StringReader(answers));

		public JudgementSet Set() => JudgementSet.Load(Path.Combine(Dir, "queries.judgements.yaml"));

		public void Dispose() => Directory.Delete(Dir, true);
	}

	private static string[] Docs(int count) => [.. Enumerable.Range(1, count).Select(i => $"d{i}")];

	[Test]
	public async Task A_pick_by_number_becomes_a_rating_of_3_with_the_reason_as_intent_and_a_required_rank_of_1()
	{
		using var p = new Project(_ => Docs(3));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n2\nElasticsearch is the most installed product\ny\n"), p.Dir, CancellationToken.None);
		await p.Cli().WriteExamplesAsync(p.Ui(""), picks, p.Dir, CancellationToken.None);

		picks.Should().ContainSingle().Which.Should().Be(new JudyCli.ExamplePick("b", "d2", "Elasticsearch is the most installed product", true));
		var query = p.Set().Queries.Should().ContainSingle().Which;
		query.Q.Should().Be("b");
		query.Ratings.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, int>("d2", 3));
		query.Intent.Should().Be("Elasticsearch is the most installed product");
		query.RequiredRank.Should().Be(1);
		query.Tags.Should().Contain("bootstrap");
		p.Search.Searches.Should().ContainSingle().Which.Should().Be(("b", 30));
	}

	[Test]
	public async Task Declining_the_first_place_leaves_the_required_rank_off()
	{
		using var p = new Project(_ => Docs(3));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n\nn\n"), p.Dir, CancellationToken.None);
		await p.Cli().WriteExamplesAsync(p.Ui(""), picks, p.Dir, CancellationToken.None);

		var query = p.Set().Queries.Single();
		query.RequiredRank.Should().BeNull();
		query.Intent.Should().BeNull();
	}

	[Test]
	public async Task Paging_with_n_and_p_reaches_the_eleventh_hit_and_back()
	{
		using var p = new Project(_ => Docs(25));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("bulk\nn\nn\np\n11\n\ny\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("d11");
		var shown = p.Out.ToString();
		shown.Should().Contain("(1 of 3)").And.Contain("(3 of 3)").And.Contain("d11");
		// the pages shown in order are 1, 2, 3 and then 2 again after p
		System.Text.RegularExpressions.Regex.Matches(shown, @"\((\d) of 3\)").Select(m => m.Groups[1].Value).Should().Equal("1", "2", "3", "2");
	}

	[Test]
	public async Task Another_document_is_named_with_id_and_checked_against_the_index()
	{
		using var p = new Project(_ => Docs(3), "zz-9");

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\nid nope\nid zz-9\n\ny\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("zz-9");
		p.Out.ToString().Should().Contain("No document has the id nope");
	}

	[Test]
	public async Task A_bare_id_outside_the_rows_is_taken_when_the_document_exists_and_a_reason_typed_there_is_refused()
	{
		using var p = new Project(_ => Docs(3), "98");

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n98 it starts with b\n98\n\ny\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("98");
		p.Out.ToString().Should().Contain("Type a row number");
	}

	[Test]
	public async Task A_query_that_finds_nothing_still_records_the_document_it_should_find()
	{
		using var p = new Project(_ => [], "bulk-api");

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\nbulk-api\nMost installed\ny\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("bulk-api");
		p.Out.ToString().Should().Contain("Nothing came back for \"b\"").And.Contain("matches whole words");
	}

	[Test]
	public async Task A_number_outside_the_list_and_a_word_are_asked_again_not_taken()
	{
		using var p = new Project(_ => Docs(3));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n9\nfoo\n3\n\ny\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("d3");
		p.Out.ToString().Should().Contain("Type a row number");
	}

	[Test]
	public async Task Blank_answers_and_no_input_record_nothing_and_write_no_file()
	{
		using var none = new Project(_ => Docs(3));
		var picks = await none.Cli().GuideExamplesAsync(none.Ui(""), none.Dir, CancellationToken.None);
		picks.Should().BeEmpty();
		none.Search.Searches.Should().BeEmpty();
		Directory.GetFiles(none.Dir, "*.judgements.yaml").Should().BeEmpty();

		using var skipped = new Project(_ => Docs(3));
		(await skipped.Cli().GuideExamplesAsync(skipped.Ui("b\n\n\nx\n"), skipped.Dir, CancellationToken.None)).Should().BeEmpty();
	}

	[Test]
	public async Task The_same_query_given_twice_is_asked_about_once()
	{
		using var p = new Project(_ => Docs(3));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n\ny\nB\n"), p.Dir, CancellationToken.None);

		picks.Should().ContainSingle();
		p.Out.ToString().Should().Contain("You already gave");
	}

	[Test]
	public async Task The_picks_are_asked_first_and_written_into_the_set_the_next_step_makes()
	{
		using var p = new Project(q => q == "b" ? ["x", "d2"] : Docs(2));
		// kind 1: b, pick row 2, a reason, first; kinds 2 to 4: skip; source 3: I type them; one more query, then Enter
		var answers = "b\n2\nMost installed\ny\n\n\n\n3\nred shoes\n\n";

		var ok = await p.Cli().GuideQueriesAsync(p.Ui(answers), p.Dir, CancellationToken.None);

		ok.Should().BeTrue();
		var set = p.Set();
		set.Queries.Select(q => q.Q).Should().Equal("red shoes", "b");
		set.Queries.Single(q => q.Q == "b").Ratings.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, int>("d2", 3));
		set.Queries.Single(q => q.Q == "red shoes").Ratings.Should().BeEmpty();
	}

	[Test]
	public async Task Only_picks_and_no_other_query_still_make_a_set()
	{
		using var p = new Project(_ => Docs(2));

		var ok = await p.Cli().GuideQueriesAsync(p.Ui("b\n1\n\ny\n\n\n\n3\n\n"), p.Dir, CancellationToken.None);

		ok.Should().BeTrue();
		p.Set().Queries.Should().ContainSingle();
	}

	private sealed class RecordingChat : IChatClient
	{
		public List<string> Prompts { get; } = [];
		public string Model => "fake";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
		{
			Prompts.Add(user);
			return Task.FromResult("[{\"doc\":\"d1\",\"grade\":2,\"reason\":\"close\"}]");
		}
	}

	[Test]
	public async Task The_judge_is_not_asked_about_the_picked_document_and_reads_the_reason_for_the_others()
	{
		using var p = new Project(_ => Docs(2));
		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n2\nMost installed product\ny\n"), p.Dir, CancellationToken.None);
		await p.Cli().WriteExamplesAsync(p.Ui(""), picks, p.Dir, CancellationToken.None);
		var set = p.Set();
		var run = await SetRunner.RunAsync(
			set,
			p.Search,
			IdNormalizer.None,
			new RunOptions { Params = new Dictionary<string, string>() },
			CancellationToken.None
		);
		var chat = new RecordingChat();

		var report = await JudgeRunner.RunAsync(set, run, IdNormalizer.None, new JudgeCache(), new LlmJudge(chat), 10, false, 1, CancellationToken.None);

		report.Planned.Should().Be(1, "d2 is rated by the person, so only d1 goes to the model");
		var prompt = chat.Prompts.Should().ContainSingle().Which;
		prompt.Should().Contain("Intent: Most installed product").And.Contain("Title of d1").And.NotContain("Title of d2");
	}

	[Test]
	public async Task A_letter_and_the_start_of_a_word_are_searched_by_prefix_and_a_whole_word_is_not()
	{
		var index = new Index(_ => ["whole-1"]) { Prefixed = q => [$"prefix-{q}-1", $"prefix-{q}-2"] };
		using var p = new Project(index);

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n2\n\ny\nbulk ind\n1\n\ny\nelastic\n1\n\ny\n"), p.Dir, CancellationToken.None);

		picks.Select(x => x.Id).Should().Equal("prefix-b-2", "prefix-bulk ind-1", "whole-1");
		index.PrefixSearches.Select(s => s.Query).Should().Equal("b", "bulk ind");
		index.Searches.Select(s => s.Query).Should().Equal("elastic");
		p.Out.ToString().Should().Contain("START with \"b\"");
	}

	[Test]
	public async Task A_target_with_nothing_to_prefix_falls_back_to_the_normal_search_without_saying_prefix()
	{
		using var p = new Project(_ => Docs(2));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n\ny\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("d1");
		p.Out.ToString().Should().NotContain("START with");
	}

	[Test]
	public async Task More_than_thirty_hits_are_fetched_when_the_person_goes_past_the_last_page()
	{
		using var p = new Project(_ => Docs(100));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("bulk\nn\nn\nn\n31\n\ny\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("d31");
		p.Search.Searches.Select(s => s.Size).Should().Equal(30, 90);
		p.Out.ToString().Should().Contain("+)");
	}

	[Test]
	public async Task The_end_of_the_matches_is_said_not_looped()
	{
		using var p = new Project(_ => Docs(35));

		await p.Cli().GuideExamplesAsync(p.Ui("bulk\nn\nn\nn\nn\nn\n\n"), p.Dir, CancellationToken.None);

		p.Search.Searches.Select(s => s.Size).Should().Equal(30, 90);
	}

	[Test]
	public async Task Words_without_a_pick_are_recorded_as_the_intent_of_an_unrated_query()
	{
		using var p = new Project(_ => Docs(3));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n\nProducts starting with b, the most installed one first\n"), p.Dir, CancellationToken.None);
		await p.Cli().WriteExamplesAsync(p.Ui(""), picks, p.Dir, CancellationToken.None);

		picks.Single().Id.Should().BeNull();
		var query = p.Set().Queries.Single();
		query.Intent.Should().Be("Products starting with b, the most installed one first");
		query.Ratings.Should().BeEmpty();
		query.RequiredRank.Should().BeNull();
		query.Tags.Should().Contain("bootstrap");
	}

	[Test]
	public async Task No_pick_and_no_words_records_nothing()
	{
		using var p = new Project(_ => Docs(3));

		(await p.Cli().GuideExamplesAsync(p.Ui("b\n\n\n"), p.Dir, CancellationToken.None)).Should().BeEmpty();
	}

	/// <summary>A form that can explore: the scripted outcomes stand for what a person did with the live table.</summary>
	private sealed class ExploringUi(PlainUi inner, params Func<ExplorerRequest, Task<ExplorerOutcome>>[] scripts) : IUi
	{
		private int _next;
		public List<ExplorerRequest> Requests { get; } = [];
		public bool Interactive => true;
		public void Heading(string text) => inner.Heading(text);
		public void Say(string text) => inner.Say(text);
		public void Panel(string title, string body) => inner.Panel(title, body);
		public void Warn(string text) => inner.Warn(text);
		public void Hint(string text) => inner.Hint(text);
		public void Table(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows) => inner.Table(headers, rows);
		public Task<string> AskAsync(string question, string? fallback, CancellationToken cancellationToken, Func<string, Task<string?>>? validate = null) =>
			inner.AskAsync(question, fallback, cancellationToken, validate);
		public Task<string> PickOrAskAsync(
			string question,
			IReadOnlyList<string> candidates,
			string? fallback,
			CancellationToken cancellationToken,
			Func<string, Task<string?>>? validate = null
		) => inner.PickOrAskAsync(question, candidates, fallback, cancellationToken, validate);
		public Task<bool> ConfirmAsync(string question, bool fallback, CancellationToken cancellationToken, bool spends = false) =>
			inner.ConfirmAsync(question, fallback, cancellationToken, spends);
		public Task<int> ChooseAsync(string question, IReadOnlyList<Choice> choices, int fallback, CancellationToken cancellationToken) =>
			inner.ChooseAsync(question, choices, fallback, cancellationToken);
		public Task<T> WorkAsync<T>(string what, Func<Task<T>> work) => inner.WorkAsync(what, work);

		public async Task<ExplorerOutcome?> ExploreAsync(ExplorerRequest request, CancellationToken cancellationToken)
		{
			Requests.Add(request);
			return _next < scripts.Length ? await scripts[_next++](request).ConfigureAwait(false) : new ExplorerOutcome("", null);
		}
	}

	private static Func<ExplorerRequest, Task<ExplorerOutcome>> Typed(string query, int pick) =>
		async request =>
		{
			var hits = await request.Search(query, request.InitialPool, CancellationToken.None);
			return new ExplorerOutcome(query, pick < 0 ? null : hits[pick]);
		};

	[Test]
	public async Task The_live_explorer_replaces_the_typed_query_and_pick_and_the_reason_is_still_asked()
	{
		var index = new Index(_ => ["whole-1"]) { Prefixed = q => [$"p-{q}-1", $"p-{q}-2"] };
		using var p = new Project(index);
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("Most installed\ny\n")), Typed("b", 1));

		var picks = await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		picks.Should().ContainSingle().Which.Should().Be(new JudyCli.ExamplePick("b", "p-b-2", "Most installed", true));
		ui.Requests.Should().HaveCount(4, "one explorer for each of the four kinds");
		ui.Requests[0].Note.Should().Contain("START");
		ui.Requests[2].Note.Should().BeNull();
		index.PrefixSearches.Should().NotBeEmpty();
		p.Out.ToString().Should().NotContain("Enter to skip):", "the query is typed in the explorer, not asked");
	}

	[Test]
	public async Task A_query_left_without_a_row_is_asked_for_in_words_and_an_empty_query_is_skipped()
	{
		using var p = new Project(_ => Docs(3));
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("Anything that starts with b\n")), Typed("b", -1));

		var picks = await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		picks.Should().ContainSingle().Which.Should().Be(new JudyCli.ExamplePick("b", null, "Anything that starts with b", false));
	}

	[Test]
	public async Task The_same_query_in_the_explorer_twice_is_asked_about_once()
	{
		using var p = new Project(_ => Docs(3));
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("\ny\n")), Typed("b", 0), Typed("B", 0));

		var picks = await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		picks.Should().ContainSingle();
		p.Out.ToString().Should().Contain("You already gave");
	}
}

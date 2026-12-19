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

	// one example in the typed flow: the query, then (only when there are several pages) the paging answers, then the verdict (1 good, 2 bad, 3 not sure),
	// the ticked reasons, the person's own words, and the best result

	private const string GoodRule = "Results should be the kind of thing the searcher means.";
	private const string TopRule = "The best result should be near the top.";

	[Test]
	public async Task A_good_page_with_ticked_reasons_and_a_best_result_is_recorded_as_a_rating_a_rubric_and_a_required_rank()
	{
		using var p = new Project(_ => Docs(3));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n1,2\nMost installed\n2\n"), p.Dir, CancellationToken.None);
		await p.Cli().WriteExamplesAsync(p.Ui(""), picks, p.Dir, CancellationToken.None);

		picks.Should().ContainSingle().Which.Should().Be(new JudyCli.ExamplePick("b", "d2", $"{GoodRule} {TopRule} Most installed.", true, "good"));
		var query = p.Set().Queries.Should().ContainSingle().Which;
		query.Q.Should().Be("b");
		query.Ratings.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, int>("d2", 3));
		query.Intent.Should().Be($"{GoodRule} {TopRule} Most installed.");
		query.RequiredRank.Should().Be(1);
		query.Tags.Should().BeEquivalentTo(["bootstrap", "page-good"]);
		p.Search.Searches.Should().ContainSingle().Which.Should().Be(("b", 30));
	}

	[Test]
	public async Task A_bad_page_with_no_best_result_is_recorded_as_a_rubric_on_an_unrated_query()
	{
		using var p = new Project(_ => Docs(3));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n2\n3\n\n\n"), p.Dir, CancellationToken.None);
		await p.Cli().WriteExamplesAsync(p.Ui(""), picks, p.Dir, CancellationToken.None);

		picks
			.Should()
			.ContainSingle()
			.Which
			.Should()
			.Be(new JudyCli.ExamplePick("b", null, "A result of the wrong kind of thing is not relevant, however well it matches the words.", false, "bad"));
		var query = p.Set().Queries.Single();
		query.Ratings.Should().BeEmpty();
		query.RequiredRank.Should().BeNull();
		query.Tags.Should().BeEquivalentTo(["bootstrap", "page-bad"]);
	}

	[Test]
	public async Task A_bad_page_is_never_asked_for_a_best_result_even_when_the_reasons_say_it_is_too_low()
	{
		using var p = new Project(_ => Docs(5));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n2\n2\n\n4\n"), p.Dir, CancellationToken.None);

		var pick = picks.Single();
		pick.Id.Should().BeNull("the person says what is wrong, not which result is best");
		pick.Why.Should().Be("The best result must come first.");
		pick.First.Should().BeFalse("with no result named there is nothing to require first");
		p.Out.ToString().Should().NotContain("Which is the best result");
	}

	[Test]
	public async Task Not_sure_and_a_page_with_nothing_to_say_record_nothing()
	{
		using var unsure = new Project(_ => Docs(3));
		(await unsure.Cli().GuideExamplesAsync(unsure.Ui("b\n3\n1\nsome words\n1\n"), unsure.Dir, CancellationToken.None)).Should().BeEmpty(
			"not sure skips the example even if more answers follow"
		);
		(await unsure.Cli().GuideExamplesAsync(unsure.Ui("b\n\n"), unsure.Dir, CancellationToken.None)).Should().BeEmpty("Enter is not sure");

		using var nothing = new Project(_ => Docs(3));
		(await nothing.Cli().GuideExamplesAsync(nothing.Ui("b\n1\n\n\n\n"), nothing.Dir, CancellationToken.None)).Should().BeEmpty(
			"a good page with no reason and no best result teaches nothing"
		);

		using var none = new Project(_ => Docs(3));
		(await none.Cli().GuideExamplesAsync(none.Ui(""), none.Dir, CancellationToken.None)).Should().BeEmpty();
		none.Search.Searches.Should().BeEmpty();
		Directory.GetFiles(none.Dir, "*.judgements.yaml").Should().BeEmpty();
	}

	[Test]
	public async Task The_person_pages_through_the_results_before_the_verdict_and_reaches_the_eleventh_hit()
	{
		using var p = new Project(_ => Docs(25));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("bulk\nn\nn\np\n\n1\n\nlooks right\n11\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("d11");
		var shown = p.Out.ToString();
		System.Text.RegularExpressions.Regex.Matches(shown, @"\((\d) of 3\)").Select(m => m.Groups[1].Value).Take(4).Should().Equal("1", "2", "3", "2");
	}

	[Test]
	public async Task More_than_thirty_hits_are_fetched_when_the_person_goes_past_the_last_page()
	{
		using var p = new Project(_ => Docs(100));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("bulk\nn\nn\nn\n\n1\n\nok\nn\nn\nn\n31\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("d31");
		p.Search.Searches.Select(s => s.Size).Should().Equal(30, 90, 90);
	}

	[Test]
	public async Task The_end_of_the_matches_is_said_not_looped()
	{
		using var p = new Project(_ => Docs(35));

		await p.Cli().GuideExamplesAsync(p.Ui("bulk\nn\nn\nn\nn\nn\n\n"), p.Dir, CancellationToken.None);

		p.Search.Searches.Select(s => s.Size).Should().Equal(30, 90);
	}

	[Test]
	public async Task The_best_result_can_be_named_by_a_bare_id_that_exists_and_a_row_typed_wrongly_is_asked_again()
	{
		using var p = new Project(_ => Docs(3), "98");

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n1\n\n98 it starts with b\n98\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("98");
		p.Out.ToString().Should().Contain("Type a row number");
	}

	[Test]
	public async Task An_unknown_id_is_refused_with_its_name()
	{
		using var p = new Project(_ => Docs(3), "zz-9");

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n1\n\nid nope\nid zz-9\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("zz-9");
		p.Out.ToString().Should().Contain("No document has the id nope");
	}

	[Test]
	public async Task A_query_that_finds_nothing_is_a_bad_page_with_the_reason_recorded()
	{
		using var p = new Project(_ => [], "bulk-api");

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n2\n1\n\n"), p.Dir, CancellationToken.None);

		p.Out.ToString().Should().Contain("Nothing came back for \"b\"").And.Contain("An empty page is a bad page");
		picks.Single().Should().Be(new JudyCli.ExamplePick("b", null, "The right result must appear in the list.", false, "bad"));
	}

	[Test]
	public async Task The_same_query_given_twice_is_asked_about_once()
	{
		using var p = new Project(_ => Docs(3));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n1\n\n1\nB\n\n\n"), p.Dir, CancellationToken.None);

		picks.Should().ContainSingle();
		p.Out.ToString().Should().Contain("You already gave");
	}

	[Test]
	public async Task A_letter_and_the_start_of_a_word_are_searched_by_prefix_and_a_whole_word_is_not()
	{
		var index = new Index(_ => ["whole-1"]) { Prefixed = q => [$"prefix-{q}-1", $"prefix-{q}-2"] };
		using var p = new Project(index);

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n1\n\n2\nbulk ind\n1\n1\n\n1\nelastic\n1\n1\n\n1\n"), p.Dir, CancellationToken.None);

		picks.Select(x => x.Id).Should().Equal("prefix-b-2", "prefix-bulk ind-1", "whole-1");
		index.PrefixSearches.Select(s => s.Query).Should().Equal("b", "bulk ind");
		index.Searches.Select(s => s.Query).Should().Equal("elastic");
		p.Out.ToString().Should().Contain("START with \"b\"");
	}

	[Test]
	public async Task A_target_with_nothing_to_prefix_falls_back_to_the_normal_search_without_saying_prefix()
	{
		using var p = new Project(_ => Docs(2));

		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n1\n\n1\n"), p.Dir, CancellationToken.None);

		picks.Single().Id.Should().Be("d1");
		p.Out.ToString().Should().NotContain("START with");
	}

	[Test]
	public async Task The_picks_are_asked_first_and_written_into_the_set_the_next_step_makes()
	{
		using var p = new Project(q => q == "b" ? ["x", "d2"] : Docs(2));
		// kind 1: b, good, tick one, no words, best row 2; kinds 2 to 4 skipped; source 3 (I type them): one more query, then Enter
		var answers = "b\n1\n1\n\n2\n\n\n\n3\nred shoes\n\n";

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

		var ok = await p.Cli().GuideQueriesAsync(p.Ui("b\n1\n1\n\n1\n\n\n\n3\n\n"), p.Dir, CancellationToken.None);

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
	public async Task The_judge_is_not_asked_about_the_best_result_and_reads_the_rubric_for_the_others()
	{
		using var p = new Project(_ => Docs(2));
		var picks = await p.Cli().GuideExamplesAsync(p.Ui("b\n1\n\nMost installed product\n2\n"), p.Dir, CancellationToken.None);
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
		prompt.Should().Contain("Intent: Most installed product.").And.Contain("Title of d1").And.NotContain("Title of d2");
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
		public Queue<Func<ReviewState, ReviewAction>> Reviews { get; } = new();
		public Task<ReviewAction?> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken) =>
			Task.FromResult<ReviewAction?>(Reviews.Count == 0 ? null : Reviews.Dequeue()(request.State));
		public void Hint(string text) => inner.Hint(text);
		public void Summary(string title, IReadOnlyList<IReadOnlyList<string>> rows) => inner.Summary(title, rows);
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
		public Task<IReadOnlyList<int>> ChooseManyAsync(string question, IReadOnlyList<Choice> choices, CancellationToken cancellationToken) =>
			inner.ChooseManyAsync(question, choices, cancellationToken);
		public Task<T> WorkAsync<T>(string what, Func<Task<T>> work) => inner.WorkAsync(what, work);

		public async Task<ExplorerOutcome?> ExploreAsync(ExplorerRequest request, CancellationToken cancellationToken)
		{
			Requests.Add(request);
			return _next < scripts.Length ? await scripts[_next++](request).ConfigureAwait(false) : new ExplorerOutcome("", null);
		}
	}

	private static Func<ExplorerRequest, Task<ExplorerOutcome>> Look(string query) =>
		async request => new ExplorerOutcome(query, null, await request.Search(query, request.InitialPool, CancellationToken.None));

	private static Func<ExplorerRequest, Task<ExplorerOutcome>> PickRow(int row) =>
		async request =>
		{
			var hits = await request.Search(request.Query, request.InitialPool, CancellationToken.None);
			return new ExplorerOutcome(request.Query, row < 0 ? null : hits[row], hits);
		};

	[Test]
	public async Task The_live_explorer_looks_first_then_picks_the_best_result_after_the_reasons()
	{
		var index = new Index(_ => ["whole-1"]) { Prefixed = q => [$"p-{q}-1", $"p-{q}-2"] };
		using var p = new Project(index);
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("1\n2\nMost installed\n")), Look("b"), PickRow(1));

		var picks = await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		picks.Should().ContainSingle().Which.Should().Be(new JudyCli.ExamplePick("b", "p-b-2", $"{TopRule} Most installed.", true, "good"));
		ui.Requests.Should().HaveCount(5, "kind 1 looks and picks, kinds 2 to 4 only look");
		ui.Requests[0].PickMode.Should().BeFalse();
		ui.Requests[0].Note.Should().Contain("START");
		ui.Requests[1].PickMode.Should().BeTrue();
		ui.Requests[1].Query.Should().Be("b");
		ui.Requests[3].Note.Should().BeNull();
		index.PrefixSearches.Should().NotBeEmpty();
		p.Out.ToString().Should().NotContain("Enter to skip):", "the query is typed in the explorer, not asked");
	}

	[Test]
	public async Task Leaving_the_pick_without_a_row_on_a_good_page_still_records_the_reasons()
	{
		using var p = new Project(_ => Docs(3));
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("1\n1\nAnything that starts with b\n")), Look("b"), PickRow(-1));

		var picks = await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		picks
			.Should()
			.ContainSingle()
			.Which
			.Should()
			.Be(new JudyCli.ExamplePick("b", null, "Results should be the kind of thing the searcher means. Anything that starts with b.", false, "good"));
	}

	[Test]
	public async Task The_explorer_does_not_ask_for_a_pick_on_a_bad_page()
	{
		using var p = new Project(_ => Docs(3));
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("2\n1\n\n")), Look("b"));

		await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		ui.Requests.Should().OnlyContain(r => !r.PickMode);
	}

	[Test]
	public async Task The_same_query_in_the_explorer_twice_is_asked_about_once()
	{
		using var p = new Project(_ => Docs(3));
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("1\n1\n\n")), Look("b"), PickRow(0), Look("B"));

		var picks = await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		picks.Should().ContainSingle();
		p.Out.ToString().Should().Contain("You already gave");
	}

	[Test]
	public async Task The_plain_form_asks_for_numbers_and_refuses_what_is_not_one()
	{
		var ui = new PlainUi(new StringWriter(), new StringReader("9\n1,3\n\n"));
		Choice[] choices = [new("a", "x"), new("b", "y"), new("c", "z")];

		(await ui.ChooseManyAsync("Tick", choices, CancellationToken.None)).Should().Equal(0, 2);
		(await ui.ChooseManyAsync("Tick", choices, CancellationToken.None)).Should().BeEmpty();
		(await ui.ChooseManyAsync("Tick", choices, CancellationToken.None)).Should().BeEmpty("no input at all ticks nothing");
	}

	[Test]
	public void The_reasons_become_rules_for_the_judge_followed_by_the_persons_own_words()
	{
		var (intent, first) = ExampleReasons.Compose(good: false, [5, 3, 6, 3], "Beds before benches");

		intent.Should().Be(
			"A result that only shares a word with the query, and not its meaning, is not relevant. The main, current thing ranks above old or minor ones. Beds before benches."
		);
		first.Should().BeFalse();
		ExampleReasons.Compose(good: true, [], "  ").Should().Be((null, false));
		ExampleReasons.Compose(good: true, [1], null).Intent.Should().Be("The best result should be near the top.");
		ExampleReasons.Menu(good: true).Should().HaveCount(5).And.Subject.Last().Label.Should().Be("Something else");
	}

	[Test]
	public async Task Each_example_has_a_heading_and_shows_the_locked_in_answers_without_clearing_the_screen()
	{
		using var p = new Project(_ => Docs(3));
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("1\n1\n\n")), Look("b"), PickRow(0));

		await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		var shown = p.Out.ToString();
		shown.Should().Contain("Example 2 of 4").And.Contain("Locked in so far").And.Contain("good");
	}

	[Test]
	public void An_empty_query_in_look_mode_skips_on_Enter()
	{
		var model = new ExplorerModel(10, lookOnly: true);

		model.OnKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)).Should().Be(ExplorerAction.Skip);
	}

	[Test]
	public async Task The_review_form_can_leave_to_pick_the_best_result_and_come_back_to_submit()
	{
		using var p = new Project(_ => Docs(3));
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("")), Look("b"), PickRow(1));
		ui.Reviews.Enqueue(state =>
		{
			state.Verdict = 0;
			state.Ticked.Add(1);
			state.Words = "Most installed";
			return ReviewAction.Pick;
		});
		ui.Reviews.Enqueue(state =>
		{
			state.BestId.Should().Be("d2", "the pick is kept when the form comes back");
			state.Words.Should().Be("Most installed", "so are the answers given before it");
			return ReviewAction.Submit;
		});

		var picks = await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		picks.Should().ContainSingle().Which.Should().Be(new JudyCli.ExamplePick("b", "d2", $"{TopRule} Most installed.", true, "good"));
		ui.Requests.Count(r => r.PickMode).Should().Be(1);
	}

	[Test]
	public async Task A_bad_review_never_opens_the_pick_and_a_skipped_review_records_nothing()
	{
		using var p = new Project(_ => Docs(3));
		var ui = new ExploringUi(new PlainUi(p.Out, new StringReader("")), Look("b"), Look("bul"));
		ui.Reviews.Enqueue(state =>
		{
			state.Verdict = 1;
			state.Ticked.Add(0);
			return ReviewAction.Submit;
		});
		ui.Reviews.Enqueue(state =>
		{
			state.Skipped = true;
			return ReviewAction.Skip;
		});

		var picks = await p.Cli().GuideExamplesAsync(ui, p.Dir, CancellationToken.None);

		picks.Should().ContainSingle().Which.Should().Be(new JudyCli.ExamplePick("b", null, "The right result must appear in the list.", false, "bad"));
		ui.Requests.Should().OnlyContain(r => !r.PickMode);
	}
}

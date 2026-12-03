using System.Text.Json.Nodes;
using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Cli;
using Nullean.Judy.Grading;
using Nullean.Judy.Model;

namespace Nullean.Judy.Tests;

/// <summary>The grounded and cited checks: sentences, pairs, what the grader sees, keys, metrics, gates and the CLI.</summary>
public class GroundedCitedTests
{
	private const string Set =
		"""
		name: rag
		k: 5
		gates:
		  candidate: {grounded: 1, cited: 0.9}
		queries:
		  - {q: how to install, id: g1, tags: [how-to], intent: a developer, ratings: {/docs/a: 3}}
		  - {q: pricing, id: g2, tags: [billing]}
		""";

	private const string Passages = "context: [{id: /docs/a, text: PASSAGE-A-TEXT}, {id: /docs/b, text: PASSAGE-B-TEXT}]";

	private static string AnswerBody(
		string g1Answer = "Install it with the tool [1]. It needs no root [2][1].",
		string g1Context = Passages,
		string g1Citations = "[/docs/a, /docs/b]"
	) =>
		"  - query: g1\n" + $"    answer: \"{g1Answer}\"\n" + $"    citations: {g1Citations}\n" + $"    {g1Context}\n" +
			"  - query: g2\n    answer: Pricing is flat.\n    context: [{id: /docs/p}]\n";

	private static JudgementSet Parsed(string yaml = Set) => JudgementSet.Parse(yaml, "/x/rag.judgements.yaml");

	private static AnswerSet Answers(string? body = null) => AnswerSet.Parse("target: candidate\nmodel: gen-model-7\nanswers:\n" + (body ?? AnswerBody()));

	private static Task<GradeRunReport> Run(
		FakeGraderChat chat,
		GradeCache cache,
		AnswerSet? answers = null,
		int maxCalls = 100,
		bool dryRun = false,
		IdNormalizer? normalizer = null
	) => AnswerGradeRunner.RunAsync(Parsed(), answers ?? Answers(), cache, new AnswerGrader(chat), maxCalls, dryRun, 3, CancellationToken.None, normalizer);

	private static GradeItem Evaluate(GradeCache cache, AnswerSet? answers = null, string id = "g1", IdNormalizer? normalizer = null)
	{
		var set = Parsed();
		var a = answers ?? Answers();
		var book = AnswerGradeRunner.Resolve(set, a, cache, "grader-1", normalizer);
		return AnswerChecks.Evaluate(set, a, normalizer ?? IdNormalizer.None, false, book).Items.Single(i => i.Id == id);
	}

	// ---- sentences

	[Test]
	public void A_marker_belongs_to_the_sentence_it_sits_in_or_follows()
	{
		var sentences = CitedSentences.Split("Alpha is first [1]. Beta is second. [2] Gamma [1, 3] is third.\nDelta[2][3]\n[4]\nEpsilon without a marker.");

		sentences
			.Select(s => (s.Text, string.Join(",", s.Markers)))
			.Should()
			.Equal(("Alpha is first.", "1"), ("Beta is second.", "2"), ("Gamma is third.", "1,3"), ("Delta", "2,3"), ("Epsilon without a marker.", ""));
	}

	[Test]
	public void A_full_stop_inside_a_number_or_a_word_does_not_end_a_sentence_and_wide_stops_do()
	{
		CitedSentences.Split("Version 3.5 is out. It is fine?! Yes.").Select(s => s.Text).Should().Equal("Version 3.5 is out.", "It is fine?!", "Yes.");
		CitedSentences.Split("安装工具[1]。无需根权限[2]！").Select(s => (s.Text, string.Join(",", s.Markers))).Should().Equal(("安装工具。", "1"), ("无需根权限！", "2"));
	}

	[Test]
	public void Splitting_sentences_with_random_markers_keeps_every_sentence_and_marker()
	{
		var word = Gen.Char["abc"].Array[1, 4].Select(c => new string(c));
		var sentence = Gen.Select(word.List[1, 4], Gen.Int[1, 9].List[0, 3]).Select((words, marks) => (Text: string.Join(" ", words) + ".", Marks: marks));
		sentence.List[1, 5].Sample(
			sentences =>
			{
				var raw = string.Join(" ", sentences.Select(s => s.Text + string.Concat(s.Marks.Select(m => $"[{m}]"))));
				var split = CitedSentences.Split(raw);
				return split.Count == sentences.Count && split.Zip(sentences).All(
					p => p.First.Text == p.Second.Text && p.First.Markers.SequenceEqual(p.Second.Marks.Distinct())
				);
			},
			iter: 500
		);
	}

	[Test]
	public void A_marker_names_the_nth_citation_and_a_pair_needs_a_context_passage_with_text()
	{
		var entry = Answers().Answers[0];
		CitedSentences
			.Pairs(entry)
			.Select(p => (p.Sentence, p.DocumentId, p.Passage))
			.Should()
			.Equal(
				("Install it with the tool.", "/docs/a", "PASSAGE-A-TEXT"),
				("It needs no root.", "/docs/b", "PASSAGE-B-TEXT"),
				("It needs no root.", "/docs/a", "PASSAGE-A-TEXT")
			);

		// a marker past the end of citations, a citation outside the context, and a passage without text are all left out
		var odd = Answers(AnswerBody("One [3]. Two [2]. Three [1].", "context: [{id: /docs/a}, {id: /docs/c, text: C}]", "[/docs/a, /docs/b]")).Answers[0];
		CitedSentences.Pairs(odd).Should().BeEmpty();
		CitedSentences.Pairs(Answers(AnswerBody("No markers here.")).Answers[0]).Should().BeEmpty();
	}

	[Test]
	public void The_ids_pass_through_the_normaliser_and_one_pair_is_listed_once()
	{
		var normalizer = new IdNormalizer(["strip-fragment"]);
		var entry = Answers(AnswerBody("Same [1][2][1].", "context: [{id: '/docs/a#x', text: PASSAGE-A-TEXT}]", "['/docs/a#x', /docs/a]")).Answers[0];

		CitedSentences.Pairs(entry).Should().ContainSingle().Which.DocumentId.Should().Be("/docs/a#x");
		var pairs = CitedSentences.Pairs(entry, normalizer);
		pairs.Should().ContainSingle().Which.Item.Should().Be("Same. [/docs/a]");
	}

	// ---- keys

	[Test]
	public void A_grounded_key_covers_the_answer_the_context_the_model_and_the_prompt_and_a_cited_key_the_sentence_and_the_passage()
	{
		var grounded = AnswerGrader.KeyFor("grounded", "m", AnswerGrader.GroundedInputs("answer", "context"));
		AnswerGrader.KeyFor("grounded", "m", AnswerGrader.GroundedInputs("answer", "context")).Should().Be(grounded);
		AnswerGrader.KeyFor("grounded", "m", AnswerGrader.GroundedInputs("other", "context")).Should().NotBe(grounded);
		AnswerGrader.KeyFor("grounded", "m", AnswerGrader.GroundedInputs("answer", "other")).Should().NotBe(grounded);
		AnswerGrader.KeyFor("grounded", "m2", AnswerGrader.GroundedInputs("answer", "context")).Should().NotBe(grounded);
		AnswerGrader.KeyFor("cited", "m", AnswerGrader.GroundedInputs("answer", "context")).Should().NotBe(grounded);

		var cited = AnswerGrader.KeyFor("cited", "m", AnswerGrader.CitedInputs("sentence", "passage"));
		AnswerGrader.KeyFor("cited", "m", AnswerGrader.CitedInputs("other", "passage")).Should().NotBe(cited);
		AnswerGrader.KeyFor("cited", "m", AnswerGrader.CitedInputs("sentence", "other")).Should().NotBe(cited);
		AnswerGrader.KeyFor("cited", "m2", AnswerGrader.CitedInputs("sentence", "passage")).Should().NotBe(cited);
	}

	[Test]
	public async Task Changing_one_context_passage_regrades_the_grounded_check_and_only_the_citations_of_that_passage()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		await Run(chat, cache);
		var before = chat.Calls.Count;
		before.Should().Be(1 + 3);

		// the same answer and passages cost nothing
		await Run(chat, cache);
		chat.Calls.Count.Should().Be(before);

		// passage b changes: the grounded check sees the whole context, and one citation sees passage b
		var changed = Answers(AnswerBody(g1Context: Passages.Replace("PASSAGE-B-TEXT", "PASSAGE-B-NEW")));
		var report = await Run(chat, cache, changed);

		report.Calls.Should().Be(2);
		chat.Calls.Skip(before).Select(c => c.System.Contains("grounded in passages")).Should().BeEquivalentTo([true, false]);
		chat.Calls.Skip(before).Last().User.Should().Contain("PASSAGE-B-NEW");
	}

	// ---- what the grader sees

	[Test]
	public async Task The_grounded_grader_sees_the_answer_and_the_passages_and_the_cited_grader_one_sentence_and_one_passage()
	{
		var chat = new FakeGraderChat();

		await Run(chat, new GradeCache());

		var grounded = chat.Calls.Single(c => c.System.Contains("grounded in passages"));
		grounded.User.Should().Be("Passages:\n[p1] PASSAGE-A-TEXT\n\n[p2] PASSAGE-B-TEXT\n\nAnswer:\nInstall it with the tool [1]. It needs no root [2][1].\n");
		var cited = chat.Calls.Where(c => c.System.Contains("one citation")).Select(c => c.User).ToList();
		cited.Should().Equal(
			"Sentence:\nInstall it with the tool.\n\nPassage:\nPASSAGE-A-TEXT\n",
			"Sentence:\nIt needs no root.\n\nPassage:\nPASSAGE-B-TEXT\n",
			"Sentence:\nIt needs no root.\n\nPassage:\nPASSAGE-A-TEXT\n"
		);
		foreach (var (system, user) in chat.Calls)
		{
			foreach (var word in new[]
			{
				"/docs/",
				"how to install",
				"developer",
				"candidate",
				"gen-model-7",
				"grader-1",
				"how-to",
				"ndcg",
				"rank",
				"score",
				"pricing",
				"must_"
			})
			{
				user.Should().NotContainEquivalentOf(word);
				system.Should().NotContainEquivalentOf(word == "rank" || word == "score" ? "\u0000" : word);
			}
		}
	}

	// ---- verdicts and metrics

	[Test]
	public async Task A_grounded_answer_scores_1_an_ungrounded_one_0_and_the_citations_are_a_share()
	{
		var chat = new FakeGraderChat { Verdict = (_, user) => !user.Contains("PASSAGE-B-TEXT\n") };
		var cache = new GradeCache();
		await Run(chat, cache);

		var item = Evaluate(cache);

		// grounded: the context holds passage b, so the verdict is false. cited: two of three pairs show passage a, and one shows b.
		item.Metrics[AnswerMetrics.Grounded].Should().Be(0);
		item.Grounded.Should().BeFalse();
		item.Metrics[AnswerMetrics.Cited].Should().BeApproximately(2.0 / 3, 1e-9);
		item.UnsupportedCitations.Should().Equal("It needs no root. [/docs/b]");
		item.Ungraded.Should().BeEmpty();

		var ok = new FakeGraderChat();
		var good = new GradeCache();
		await Run(ok, good);
		var all = Evaluate(good);
		all.Metrics[AnswerMetrics.Grounded].Should().Be(1);
		all.Metrics[AnswerMetrics.Cited].Should().Be(1);
		all.Grounded.Should().BeTrue();
		all.UnsupportedCitations.Should().BeEmpty();
	}

	[Test]
	public async Task The_cited_share_is_the_supported_pairs_over_all_pairs_for_any_verdicts()
	{
		var entry = Answers().Answers[0];
		var pairs = CitedSentences.Pairs(entry);
		await Gen
			.Bool
			.List[pairs.Count, pairs.Count]
			.SampleAsync(
				async verdicts =>
				{
					var chat = new FakeGraderChat();
					var next = 0;
					chat.Verdict = (system, _) => !system.Contains("one citation") || verdicts[Interlocked.Increment(ref next) - 1];
					var cache = new GradeCache();
					await AnswerGradeRunner.RunAsync(Parsed(), Answers(), cache, new AnswerGrader(chat), 100, false, 1, CancellationToken.None);
					return Evaluate(cache).Metrics[AnswerMetrics.Cited] == verdicts.Count(v => v) / (double)verdicts.Count;
				},
				iter: 40
			);
	}

	[Test]
	public void A_verdict_passes_exactly_when_the_context_supports_the_answer_or_the_passage_supports_the_sentence()
	{
		GradeChecks.Passes(GradeChecks.Grounded, true).Should().BeTrue();
		GradeChecks.Passes(GradeChecks.Grounded, false).Should().BeFalse();
		GradeChecks.Passes(GradeChecks.Cited, true).Should().BeTrue();
		GradeChecks.Passes(GradeChecks.Cited, false).Should().BeFalse();
	}

	[Test]
	public async Task An_answer_with_no_context_text_or_no_markers_skips_the_check_and_leaves_the_metric_out()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		await Run(chat, cache, Answers(AnswerBody("No markers at all.", "context: [{id: /docs/a}]")));

		chat.Calls.Should().BeEmpty();
		var item = Evaluate(cache, Answers(AnswerBody("No markers at all.", "context: [{id: /docs/a}]")));
		item.Metrics.Should().NotContainKey(AnswerMetrics.Grounded).And.NotContainKey(AnswerMetrics.Cited);
		item.Ungraded.Should().BeEmpty();

		// text but no markers: grounded runs, cited does not
		var report = await Run(chat, cache, Answers(AnswerBody("No markers at all.")));
		report.Calls.Should().Be(1);
	}

	[Test]
	public async Task The_calls_are_one_for_grounded_and_one_for_each_citation_and_a_dry_run_sends_none()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();

		var dry = await Run(chat, cache, dryRun: true);

		dry.Planned.Should().Be(4);
		dry.Calls.Should().Be(4);
		chat.Calls.Should().BeEmpty();
		cache.Entries.Should().BeEmpty();

		// a cap of 3 cannot fit the four calls of the query: grounded takes one call, the three citations need three more
		var capped = await Run(chat, cache, maxCalls: 3);
		capped.Graded.Should().Be(1);
		capped.OverBudget.Should().Be(1);
		Evaluate(cache).Ungraded.Should().Equal("cited");

		var rest = await Run(chat, cache, maxCalls: 3);
		rest.Graded.Should().Be(3);
		chat.Calls.Should().HaveCount(4);
		Evaluate(cache).Ungraded.Should().BeEmpty();
	}

	[Test]
	public async Task A_human_verdict_on_a_citation_is_kept_when_the_model_or_the_prompt_changes_and_not_when_the_sentence_does()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		await Run(chat, cache);
		var index = cache.Entries.ToList().FindIndex(e => e.Check == GradeChecks.Cited);
		cache.Replace(index, cache.Entries[index] with { Pass = false, Status = GradeStatus.Overridden });
		var calls = chat.Calls.Count;

		var other = new FakeGraderChat("grader-2");
		var report = await Run(other, cache);

		// the other model regrades grounded and the two other citations; the overridden citation stays human
		report.Calls.Should().Be(3);
		cache.Find("g1", GradeChecks.Cited, cache.Entries[index].Item, "nope", cache.Entries[index].InputKey)!.Pass.Should().BeFalse();
		calls.Should().Be(4);

		var edited = await Run(other, cache, Answers(AnswerBody("Install it with the tool carefully [1]. It needs no root [2][1].")));
		edited.Calls.Should().Be(2);
	}

	// ---- results file, report and gates

	[Test]
	public async Task The_results_file_round_trips_grounded_and_unsupported_citations_and_reports_them_per_tag_and_in_gates()
	{
		var chat = new FakeGraderChat { Verdict = (_, user) => !user.Contains("PASSAGE-B-TEXT\n") };
		var cache = new GradeCache();
		await Run(chat, cache);
		var set = Parsed();
		var answers = Answers();
		var book = AnswerGradeRunner.Resolve(set, answers, cache, "grader-1");

		var results = AnswerChecks.Evaluate(set, answers, IdNormalizer.None, false, book);

		results.Scorecard[AnswerMetrics.Grounded].Should().Be(0);
		results.ByTag.Single(t => t.Key == "how-to").Value[AnswerMetrics.Grounded].Should().Be(0);
		results.ByTag.Single(t => t.Key == "billing").Value.Should().NotContainKey(AnswerMetrics.Grounded);
		var gates = AnswerChecks.EvaluateGates(set, results, "candidate");
		gates.Single(g => g.Gate.Metric == "grounded").Passed.Should().BeFalse();
		gates.Single(g => g.Gate.Metric == "cited").Passed.Should().BeFalse();

		var yaml = results.ToYaml();
		yaml.Should().Contain("grounded: false").And.Contain("unsupported_citations:");
		var back = GradeResults.Parse(yaml);
		back.Items.Single(i => i.Id == "g1").Grounded.Should().BeFalse();
		back.Items.Single(i => i.Id == "g1").UnsupportedCitations.Should().Equal("It needs no root. [/docs/b]");
		back.ToResultsData().Scorecard.Should().ContainKey(AnswerMetrics.Cited);
		AnswerMetrics.TryName("Grounded").Should().Be("grounded");
	}

	// ---- the command

	private static string Squash(string text) => System.Text.RegularExpressions.Regex.Replace(text, " +", " ");

	private sealed class Scratch : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-g3-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();
		public FakeGraderChat Chat { get; } = new();

		public Scratch(string? answers = null)
		{
			File.WriteAllText(Path.Combine(Dir, "rag.judgements.yaml"), Set);
			File.WriteAllText(Path.Combine(Dir, "rag.candidate.answers.yaml"), "target: candidate\nmodel: gen-model-7\nanswers:\n" + (answers ?? AnswerBody()));
		}

		public JudyCli Cli() => new(Out, Err, Dir, _ => null, createGrader: (_, _, _) => Chat);

		public int Grade(string format = "text", bool noLlm = false, bool dryRun = false, int maxCalls = 200) =>
			Cli()
				.GradeAsync("rag.judgements.yaml", null, null, null, format, null, null, noLlm, dryRun, maxCalls, null, null, 4, CancellationToken.None)
				.GetAwaiter()
				.GetResult();

		public void Dispose() => Directory.Delete(Dir, true);
	}

	[Test]
	public void Grade_prints_grounded_and_cited_gates_them_and_notes_the_answers_it_skipped()
	{
		using var s = new Scratch();

		var code = s.Grade();

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		Squash(s.Out.ToString())
			.Should()
			.Contain("grounded 1.000")
			.And
			.Contain("cited 1.000")
			.And
			.Contain("ok grounded 1.000 >= 1.000")
			.And
			.Contain("ok cited 1.000 >= 0.900");
		s.Chat.Calls.Should().HaveCount(4);
		s
			.Err
			.ToString()
			.Should()
			.Contain("graded 4 of 4 items")
			.And
			.Contain("note: grounded is skipped for 1 of 2 answers")
			.And
			.Contain("note: cited is skipped for 1 of 2 answers");
	}

	[Test]
	public void A_cap_a_dry_run_and_no_llm_behave_as_for_the_other_checks()
	{
		using (var s = new Scratch())
		{
			s.Grade(dryRun: true).Should().Be(ExitCode.Ok);
			s.Out.ToString().Should().Contain("4 facts, claims, questions, answers and citations need a grade, which takes up to 4 calls");
			s.Chat.Calls.Should().BeEmpty();
			File.Exists(Path.Combine(s.Dir, "rag.grades.yaml")).Should().BeFalse();
		}

		using (var s = new Scratch())
		{
			s.Grade(noLlm: true).Should().Be(ExitCode.Ok);
			s.Chat.Calls.Should().BeEmpty();
			Squash(s.Out.ToString()).Should().NotContain("grounded 1.000");
		}

		using (var s = new Scratch())
		{
			s.Grade(maxCalls: 2).Should().Be(ExitCode.Failed);
			s.Err.ToString().Should().Contain("--max-calls 2 was reached");
			s.Out.ToString().Should().Contain("not graded yet: cited");
			s.Out.ToString().Should().Contain("FAIL cited n/a < 0.900");
		}
	}

	[Test]
	public void An_unsupported_citation_and_an_ungrounded_answer_fail_their_gates_and_are_listed_in_every_format()
	{
		using var s = new Scratch();
		s.Chat.Verdict = (_, user) => !user.Contains("PASSAGE-B-TEXT\n");

		s.Grade("text").Should().Be(ExitCode.Failed);
		var text = s.Out.ToString();
		Squash(text).Should().Contain("FAIL grounded 0.000 < 1.000").And.Contain("FAIL cited 0.667 < 0.900");
		text.Should().Contain("answers that the context does not fully support (1)").And.Contain("how to install: It needs no root. [/docs/b]");

		s.Out.GetStringBuilder().Clear();
		s.Grade("md").Should().Be(ExitCode.Failed);
		s
			.Out
			.ToString()
			.Should()
			.Contain("1 answers that the context does not fully support")
			.And
			.Contain("1 queries with a citation that does not support its sentence");

		s.Out.GetStringBuilder().Clear();
		s.Grade("json").Should().Be(ExitCode.Failed);
		var json = JsonNode.Parse(s.Out.ToString())!;
		json["not_grounded"]!.AsArray().Should().HaveCount(1);
		json["unsupported_citations"]![0]!["citations"]![0]!.GetValue<string>().Should().Be("It needs no root. [/docs/b]");
		json["scorecard"]!["cited"]!.GetValue<double>().Should().BeApproximately(2.0 / 3, 1e-9);
	}

	[Test]
	public void Review_shows_a_citation_with_its_sentence_and_an_override_changes_the_metric()
	{
		using var s = new Scratch();
		s.Grade().Should().Be(ExitCode.Ok);
		var calls = s.Chat.Calls.Count;

		// the grades in file order: grounded, then the three citations. Override the first citation, quit.
		s.Cli().Review("rag.judgements.yaml", null, new StringReader("s\no\nq\n")).Should().Be(ExitCode.Ok);

		var shown = s.Out.ToString();
		shown.Should().Contain("check:  grounded").And.Contain("the context supports every claim").And.Contain("citation: Install it with the tool. [/docs/a]");
		shown.Should().Contain("the passage supports the sentence");
		s.Out.GetStringBuilder().Clear();
		s.Grade().Should().Be(ExitCode.Failed);
		s.Chat.Calls.Should().HaveCount(calls);
		Squash(s.Out.ToString()).Should().Contain("cited 0.667");
	}

	[Test]
	public void Compare_pairs_the_queries_of_two_grade_results_on_cited()
	{
		using var s = new Scratch();
		s.Grade().Should().Be(ExitCode.Ok);
		File.Copy(Path.Combine(s.Dir, "rag.candidate.grade.results.yaml"), Path.Combine(s.Dir, "base.grade.results.yaml"));
		s.Chat.Verdict = (_, user) => !user.Contains("PASSAGE-B-NEW");
		File.WriteAllText(
			Path.Combine(s.Dir, "rag.candidate.answers.yaml"),
			"target: candidate\nanswers:\n" + AnswerBody(g1Context: Passages.Replace("PASSAGE-B-TEXT", "PASSAGE-B-NEW"))
		);
		s.Grade();
		s.Out.GetStringBuilder().Clear();

		var code = s
			.Cli()
			.CompareAsync(
				null,
				"base.grade.results.yaml",
				"rag.candidate.grade.results.yaml",
				null,
				"cited",
				"all",
				null,
				"text",
				1,
				CancellationToken.None,
				false
			)
			.GetAwaiter()
			.GetResult();

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		s.Out.ToString().Should().Contain("cited: candidate").And.Contain("1 worse");
	}
}

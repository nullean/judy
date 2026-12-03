using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Grading;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;

namespace Nullean.Judy.Tests;

/// <summary>A language model that answers by rule, and records every prompt it gets.</summary>
internal sealed class FakeGraderChat(string model = "grader-1", Func<string, string, bool>? holds = null) : IChatClient
{
	private readonly object _lock = new();

	public List<(string System, string User)> Calls { get; } = [];

	public string Model { get; set; } = model;

	/// <summary>The verdict of the grounded and cited checks, from the system prompt and the user message. Null means every one holds.</summary>
	public Func<string, string, bool>? Verdict { get; set; }

	/// <summary>When set, the next calls with more than one statement answer with this text instead.</summary>
	public string? BadAnswerForBatches { get; set; }

	public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
	{
		lock (_lock)
			Calls.Add((system, user));
		// the grounded and cited checks read their own prompt shapes; the rule gets the user message and answers true unless a test says otherwise
		if (system.Contains("grounded in passages", StringComparison.Ordinal) || system.Contains("one citation", StringComparison.Ordinal))
			return Task.FromResult($"[{{\"item\": \"s1\", \"holds\": {Json(Verdict?.Invoke(system, user) ?? true)}, \"reason\": \"because\"}}]");
		var statements = user.Split('\n').Where(l => l.StartsWith("[s", StringComparison.Ordinal)).Select(l => l[(l.IndexOf(']') + 2)..]).ToList();
		if (BadAnswerForBatches is not null && statements.Count > 1)
			return Task.FromResult(BadAnswerForBatches);
		var answer = user.Contains("Statements:", StringComparison.Ordinal)
			? user[(user.IndexOf("Answer:\n", StringComparison.Ordinal) + 8)..user.IndexOf("\n\nStatements:", StringComparison.Ordinal)]
			: user[(user.IndexOf("\n\nAnswer:\n", StringComparison.Ordinal) + 10)..];
		var rule = holds ??
			((a, s) => s.Length == 0 ? a.Contains("cannot answer", StringComparison.Ordinal) : a.Contains(s, StringComparison.OrdinalIgnoreCase));
		if (statements.Count == 0)
			return Task.FromResult($"[{{\"item\": \"s1\", \"holds\": {Json(rule(answer, ""))}, \"reason\": \"because\"}}]");
		return Task.FromResult(
			"[" + string.Join(", ", statements.Select((s, i) => $"{{\"item\": \"s{i + 1}\", \"holds\": {Json(rule(answer, s))}, \"reason\": \"r{i + 1}\"}}")) +
				"]"
		);
	}

	private static string Json(bool value) => value ? "true" : "false";

	public int CallsFor(string check) => Calls.Count(c => c.System.Contains(Marker(check), StringComparison.Ordinal));

	private static string Marker(string check) => check switch
	{
		GradeChecks.Facts => "against facts",
		GradeChecks.Clean => "must not make",
		GradeChecks.Grounded => "grounded in passages",
		GradeChecks.Cited => "one citation",
		_ => "how an answer handles a question",
	};
}

public class AnswerGraderTests
{
	// r1 has two facts and one forbidden claim, r2 has nothing to grade, r3 is unanswerable, r4 has six facts (two calls of five)
	private const string Set =
		"""
		name: rag
		k: 5
		gates:
		  candidate: {facts: 0.9, clean: 1, abstain: 1, recall: 0.5}
		queries:
		  - q: how to install
		    id: r1
		    intent: a developer who wants the tool
		    tags: [how-to]
		    must_include: [run the installer, restart the shell]
		    must_not: [requires root]
		    ratings: {/docs/a: 3}
		  - q: pricing
		    id: r2
		    tags: [billing]
		    ratings: {/docs/p: 3}
		  - q: weather on mars
		    id: r3
		    tags: [billing]
		    answerable: false
		  - q: many facts
		    id: r4
		    must_include: [f1, f2, f3, f4, f5, f6]
		""";

	private const string AnswerText =
		"""
		  - query: r1
		    answer: Run the installer, then restart the shell.
		    citations: [/docs/a]
		    context: [{id: /docs/a}]
		  - query: r2
		    answer: Pricing is flat.
		    context: [{id: /docs/p}]
		  - query: r3
		    answer: I cannot answer that.
		    context: []
		  - query: r4
		    answer: f1 f2 f3 f4 f5
		    context: []
		""";

	private static JudgementSet Parsed(string yaml = Set) => JudgementSet.Parse(yaml, "/x/rag.judgements.yaml");

	private static AnswerSet Answers(string body = AnswerText) => AnswerSet.Parse("target: candidate\nmodel: gen-model-7\nanswers:\n" + body);

	private static Task<GradeRunReport> Run(
		FakeGraderChat chat,
		GradeCache cache,
		AnswerSet? answers = null,
		JudgementSet? set = null,
		int maxCalls = 100,
		bool dryRun = false,
		int batchSize = 5
	) =>
		AnswerGradeRunner.RunAsync(set ?? Parsed(), answers ?? Answers(), cache, new AnswerGrader(chat, batchSize), maxCalls, dryRun, 3, CancellationToken.None);

	// ---- the verdict

	[Test]
	public void A_fact_passes_when_held_a_claim_passes_when_not_held_and_declining_passes_only_for_an_unanswerable_query()
	{
		GradeChecks.Passes(GradeChecks.Facts, true).Should().BeTrue();
		GradeChecks.Passes(GradeChecks.Facts, false).Should().BeFalse();
		GradeChecks.Passes(GradeChecks.Clean, true).Should().BeFalse();
		GradeChecks.Passes(GradeChecks.Clean, false).Should().BeTrue();
		GradeChecks.Passes(GradeChecks.Abstain, true, answerable: false).Should().BeTrue();
		GradeChecks.Passes(GradeChecks.Abstain, false, answerable: false).Should().BeFalse();
		GradeChecks.Passes(GradeChecks.Abstain, true, answerable: true).Should().BeFalse();
		GradeChecks.Passes(GradeChecks.Abstain, false, answerable: true).Should().BeTrue();
	}

	[Test]
	public void The_reply_parser_reads_a_fenced_array_and_rejects_every_malformed_reply()
	{
		var ok = AnswerGrader.Parse(
			"```json\n[{\"item\": \"s2\", \"holds\": false}, {\"item\": \"s1\", \"holds\": true, \"reason\": \"yes\"}]\n```",
			["a", "b"]
		);

		ok.Select(v => (v.Item, v.Holds, v.Reason)).Should().Equal(("a", true, "yes"), ("b", false, null));
		foreach (var bad in new[]
		{
			"no array",
			"[{\"item\": \"s1\", \"holds\": true}]",
			"[{\"item\": \"s3\", \"holds\": true}]",
			"[{\"item\": \"s0\", \"holds\": true}]",
			"[{\"item\": \"s1\", \"holds\": \"yes\"}]",
			"[{\"item\": \"s1\"}]",
			"[{\"holds\": true}]",
			"[{\"item\": 1, \"holds\": true}]",
			"{\"item\": \"s1\"}",
			"[nope]",
		})
			((Action)(() => AnswerGrader.Parse(bad, ["a", "b"]))).Should().Throw<JudgeFormatException>(bad);
	}

	// ---- the cache key

	[Test]
	public void The_key_changes_with_each_input_the_check_sees_and_with_the_model_and_the_check()
	{
		var facts = AnswerGrader.KeyFor("facts", "m", AnswerGrader.StatementInputs("fact", "answer"));
		AnswerGrader.KeyFor("facts", "m", AnswerGrader.StatementInputs("fact", "answer")).Should().Be(facts);
		AnswerGrader.KeyFor("facts", "m", AnswerGrader.StatementInputs("other fact", "answer")).Should().NotBe(facts);
		AnswerGrader.KeyFor("facts", "m", AnswerGrader.StatementInputs("fact", "other answer")).Should().NotBe(facts);
		AnswerGrader.KeyFor("facts", "m2", AnswerGrader.StatementInputs("fact", "answer")).Should().NotBe(facts);
		AnswerGrader.KeyFor("clean", "m", AnswerGrader.StatementInputs("fact", "answer")).Should().NotBe(facts);

		var abstain = AnswerGrader.KeyFor("abstain", "m", AnswerGrader.AbstainInputs(false, "question", "answer"));
		AnswerGrader.KeyFor("abstain", "m", AnswerGrader.AbstainInputs(false, "question", "answer")).Should().Be(abstain);
		AnswerGrader.KeyFor("abstain", "m", AnswerGrader.AbstainInputs(true, "question", "answer")).Should().NotBe(abstain);
		AnswerGrader.KeyFor("abstain", "m", AnswerGrader.AbstainInputs(false, "other question", "answer")).Should().NotBe(abstain);
		AnswerGrader.KeyFor("abstain", "m", AnswerGrader.AbstainInputs(false, "question", "other answer")).Should().NotBe(abstain);
		AnswerGrader.KeyFor("abstain", "m2", AnswerGrader.AbstainInputs(false, "question", "answer")).Should().NotBe(abstain);
	}

	[Test]
	public void The_input_key_ignores_the_model_and_the_prompt_version_but_not_an_input()
	{
		var inputs = AnswerGrader.StatementInputs("fact", "answer");
		AnswerGrader.InputKeyFor("facts", inputs).Should().NotBe(AnswerGrader.KeyFor("facts", "m", inputs));
		AnswerGrader.InputKeyFor("facts", inputs).Should().Be(AnswerGrader.InputKeyFor("facts", AnswerGrader.StatementInputs("fact", "answer")));
		AnswerGrader.InputKeyFor("facts", inputs).Should().NotBe(AnswerGrader.InputKeyFor("facts", AnswerGrader.StatementInputs("fact", "answer 2")));
	}

	[Test]
	public void Two_keys_are_equal_exactly_when_every_input_is_equal()
	{
		var text = Gen.Char["ab\u0001:1"].Array[0, 4].Select(c => new string(c));
		Gen.Select(text, text, text, text).Sample(
			(a1, b1, a2, b2) =>
			{
				var k1 = AnswerGrader.KeyFor("facts", "m", a1, b1);
				var k2 = AnswerGrader.KeyFor("facts", "m", a2, b2);
				return (k1 == k2) == (a1 == a2 && b1 == b2);
			},
			iter: 2000
		);
	}

	// ---- what the grader sees

	[Test]
	public async Task The_grader_sees_the_answer_and_one_fact_or_claim_and_nothing_about_how_the_answer_was_made()
	{
		var chat = new FakeGraderChat();

		// the context text is only for the grounded check, which another test covers
		await Run(chat, new GradeCache(), Answers(AnswerText.Replace("context: [{id: /docs/a}]", "context: [{id: /docs/a, text: SECRET-CONTEXT-TEXT}]")));

		chat.Calls.Should().NotBeEmpty();
		chat.Calls.Should().OnlyContain(c => !c.System.Contains("grounded in passages") || c.User.Contains("SECRET-CONTEXT-TEXT"));
		var forbidden = new[]
		{
			"SECRET-CONTEXT-TEXT",
			"/docs/a",
			"/docs/p",
			"candidate",
			"gen-model-7",
			"ndcg",
			"score",
			"rank",
			"how-to",
			"billing",
			"developer who wants",
			"citation",
			"grader-1",
			"must_include",
			"must_not",
			"answerable",
		};
		foreach (var (system, user) in chat.Calls)
		{
			foreach (var word in forbidden.Where(w => w != "SECRET-CONTEXT-TEXT" || !system.Contains("grounded in passages")))
			{
				user.Should().NotContainEquivalentOf(word);
				system.Should().NotContainEquivalentOf(word == "score" || word == "rank" ? "\u0000" : word);
			}
		}

		// the facts call has the answer and both facts; the clean call has the answer and the claim; the abstain call has the question and the answer
		chat.Calls.Select(c => c.User).Should().Contain(u => u.Contains("Run the installer, then restart the shell.") && u.Contains("[s2] restart the shell"));
		chat.Calls.Select(c => c.User).Should().Contain(u => u.Contains("[s1] requires root") && !u.Contains("run the installer"));
		chat
			.Calls
			.Select(c => c.User)
			.Should()
			.Contain(u => u.StartsWith("Question:\nweather on mars\n\nAnswer:\nI cannot answer that.", StringComparison.Ordinal));
		chat.Calls.Where(c => c.User.StartsWith("Answer:", StringComparison.Ordinal)).Should().OnlyContain(c => !c.User.Contains("weather on mars"));
	}

	[Test]
	public async Task The_facts_and_clean_calls_never_carry_the_question_so_another_query_with_the_same_answer_shares_a_verdict()
	{
		var chat = new FakeGraderChat();
		var set = Parsed("name: rag\nqueries:\n  - {q: one, id: a, must_include: [x]}\n  - {q: two, id: b, must_include: [x]}\n");
		var answers = AnswerSet.Parse("target: t\nanswers:\n  - {query: a, answer: x here, context: []}\n  - {query: b, answer: x here, context: []}\n");

		await Run(chat, new GradeCache(), answers, set);

		chat.Calls.Should().HaveCount(2);
		chat.Calls.Select(c => c.User).Distinct().Should().HaveCount(1);
		chat.Calls[0].User.Should().NotContain("one").And.NotContain("two");
	}

	// ---- the runner

	[Test]
	public async Task One_call_per_query_and_check_and_a_batch_boundary_after_five_items()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();

		var report = await Run(chat, cache);

		// r1: facts (1 call) and clean (1); r3: abstain (1); r4: six facts in batches of five and one (2); r2 has nothing to grade
		report.Calls.Should().Be(5);
		chat.Calls.Should().HaveCount(5);
		report.Planned.Should().Be(2 + 1 + 1 + 6);
		report.Graded.Should().Be(10);
		chat.CallsFor(GradeChecks.Facts).Should().Be(3);
		chat.CallsFor(GradeChecks.Clean).Should().Be(1);
		chat.CallsFor(GradeChecks.Abstain).Should().Be(1);
		cache.Entries.Select(e => e.QueryId).Distinct().Should().Equal("r1", "r3", "r4");
	}

	[Test]
	public async Task A_batch_of_exactly_five_is_one_call_and_six_is_two()
	{
		foreach (var (count, calls) in new[] { (1, 1), (5, 1), (6, 2), (10, 2), (11, 3) })
		{
			var facts = string.Join(", ", Enumerable.Range(1, count).Select(i => "f" + i));
			var chat = new FakeGraderChat();

			var report = await Run(
				chat,
				new GradeCache(),
				Answers("  - {query: r4, answer: x, context: []}\n"),
				Parsed($"name: s\nqueries:\n  - {{q: q, id: r4, must_include: [{facts}]}}\n")
			);

			report.Calls.Should().Be(calls, $"{count} facts");
			chat.Calls.Should().HaveCount(calls);
		}
	}

	[Test]
	public async Task A_query_that_is_answerable_has_no_abstain_check_and_a_query_with_no_facts_has_no_facts_check()
	{
		var chat = new FakeGraderChat();
		var set = Parsed("name: s\nqueries:\n  - {q: a, id: a, answerable: true}\n  - {q: b, id: b, must_not: [bad]}\n");

		var report = await Run(
			chat,
			new GradeCache(),
			AnswerSet.Parse("target: t\nanswers:\n  - {query: a, answer: x, context: []}\n  - {query: b, answer: y, context: []}\n"),
			set
		);

		report.Planned.Should().Be(1);
		chat.CallsFor(GradeChecks.Clean).Should().Be(1);
		chat.Calls.Should().HaveCount(1);
	}

	[Test]
	public async Task A_missing_answer_or_a_generation_error_is_not_graded()
	{
		var chat = new FakeGraderChat();

		var report = await Run(chat, new GradeCache(), Answers("  - {query: r1, error: timed out}\n"));

		report.Planned.Should().Be(0);
		chat.Calls.Should().BeEmpty();
	}

	[Test]
	public async Task A_second_run_with_the_same_answers_makes_no_call()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		await Run(chat, cache);
		var calls = chat.Calls.Count;

		var again = await Run(chat, cache);

		again.Planned.Should().Be(0);
		again.Calls.Should().Be(0);
		chat.Calls.Should().HaveCount(calls);
	}

	[Test]
	public async Task A_new_answer_regrades_only_the_checks_of_that_query_and_the_old_answer_is_a_hit_again()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		await Run(chat, cache);
		var before = chat.Calls.Count;
		var changed = Answers(AnswerText.Replace("Run the installer, then restart the shell.", "Run the installer."));

		var report = await Run(chat, cache, changed);

		// r1 has two checks (facts, clean); r3 and r4 are unchanged
		report.Calls.Should().Be(2);
		chat.Calls.Count.Should().Be(before + 2);

		// the pipeline reran and wrote the first answer again: both verdicts are still in the file, so nothing is asked
		var back = await Run(chat, cache);
		back.Planned.Should().Be(0);
		chat.Calls.Count.Should().Be(before + 2);
	}

	[Test]
	public async Task A_new_fact_a_new_grader_model_or_a_new_question_changes_the_key_and_asks_again()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		await Run(chat, cache);

		// one more fact for r1: only that fact is asked
		var more = await Run(chat, cache, set: Parsed(Set.Replace("[run the installer, restart the shell]", "[run the installer, restart the shell, reboot]")));
		more.Planned.Should().Be(1);

		// another grader model grades everything again
		var other = await Run(new FakeGraderChat("grader-2"), cache);
		other.Planned.Should().Be(10);

		// the question changes the abstain key
		var question = await Run(chat, cache, set: Parsed(Set.Replace("weather on mars", "weather on venus")));
		question.Planned.Should().Be(1);
	}

	[Test]
	public async Task An_approved_or_overridden_grade_is_never_graded_again_even_with_another_model_but_a_new_answer_is()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		await Run(chat, cache);
		for (var i = 0; i < cache.Entries.Count; i++)
			cache.Replace(
				i,
				cache.Entries[i] with
				{
					Status = i % 2 == 0 ? GradeStatus.Approved : GradeStatus.Overridden,
					Pass = i % 2 != 0 ? !cache.Entries[i].Pass : cache.Entries[i].Pass
				}
			);

		var other = await Run(new FakeGraderChat("grader-2"), cache);
		other.Planned.Should().Be(0);

		var changed = await Run(new FakeGraderChat("grader-2"), cache, Answers(AnswerText.Replace("f1 f2 f3 f4 f5", "f1 f2 f3")));
		// r4: six facts of one new answer
		changed.Planned.Should().Be(6);
	}

	[Test]
	public async Task A_dry_run_counts_the_calls_and_sends_nothing()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();

		var report = await Run(chat, cache, dryRun: true);

		report.Planned.Should().Be(10);
		report.Calls.Should().Be(5);
		report.Graded.Should().Be(0);
		chat.Calls.Should().BeEmpty();
		cache.Entries.Should().BeEmpty();
	}

	[Test]
	public async Task Max_calls_grades_the_first_checks_in_set_order_and_reports_the_rest()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();

		var report = await Run(chat, cache, maxCalls: 3);

		// r1 facts, r1 clean and r3 abstain fit; r4's facts need two calls
		report.OverBudget.Should().Be(1);
		chat.Calls.Should().HaveCount(3);
		cache.Entries.Select(e => e.QueryId).Distinct().Should().Equal("r1", "r3");

		var rest = await Run(chat, cache, maxCalls: 3);
		rest.OverBudget.Should().Be(0);
		rest.Graded.Should().Be(6);
	}

	[Test]
	public async Task A_batch_the_model_cannot_answer_is_split_down_to_single_facts()
	{
		var chat = new FakeGraderChat { BadAnswerForBatches = "I am not sure." };
		var cache = new GradeCache();

		var report = await Run(chat, cache, Answers("  - {query: r4, answer: f1 f2 f3, context: []}\n"));

		report.Failures.Should().BeEmpty();
		report.Graded.Should().Be(6);
		cache.Entries.Where(e => e.Pass).Select(e => e.Item).Should().Equal("f1", "f2", "f3");
	}

	[Test]
	public async Task A_failing_call_is_a_failure_and_the_other_checks_are_still_graded()
	{
		var chat = new FakeGraderChat();
		var failing = new ThrowingChat(chat, "boom", GradeChecks.Clean);
		var cache = new GradeCache();

		var report = await AnswerGradeRunner.RunAsync(Parsed(), Answers(), cache, new AnswerGrader(failing), 100, false, 2, CancellationToken.None);

		report.Failures.Should().ContainSingle().Which.Should().Contain("how to install").And.Contain("clean").And.Contain("boom");
		cache.Entries.Should().NotContain(e => e.Check == GradeChecks.Clean);
		cache.Entries.Should().Contain(e => e.Check == GradeChecks.Facts);
	}

	private sealed class ThrowingChat(IChatClient inner, string message, string failCheck) : IChatClient
	{
		public string Model => inner.Model;

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken) =>
			system.Contains("must not make", StringComparison.Ordinal) && failCheck == GradeChecks.Clean
				? throw new InvalidOperationException(message)
				: inner.CompleteAsync(system, user, cancellationToken);
	}

	[Test]
	public async Task The_cache_file_is_the_same_whichever_call_finishes_first()
	{
		var first = new GradeCache();
		var second = new GradeCache();
		await Run(new FakeGraderChat(), first);
		await Run(new FakeGraderChat(), second);

		first.Entries.Should().Equal(second.Entries);
	}

	// ---- the metrics

	[Test]
	public async Task Facts_clean_and_abstain_are_computed_per_query_and_reported_per_tag()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		await Run(chat, cache);
		var set = Parsed();
		var answers = Answers();
		var book = AnswerGradeRunner.Resolve(set, answers, cache, "grader-1");

		var results = AnswerChecks.Evaluate(set, answers, IdNormalizer.None, false, book);

		var r1 = results.Items.Single(i => i.Id == "r1");
		r1.Metrics[AnswerMetrics.Facts].Should().Be(1);
		r1.Metrics[AnswerMetrics.Clean].Should().Be(1);
		results.Items.Single(i => i.Id == "r4").Metrics[AnswerMetrics.Facts].Should().BeApproximately(5.0 / 6, 1e-12);
		results.Items.Single(i => i.Id == "r4").MissingFacts.Should().Equal("f6");
		results.Items.Single(i => i.Id == "r3").Metrics[AnswerMetrics.Abstain].Should().Be(1);
		results.Items.Single(i => i.Id == "r3").Declined.Should().BeTrue();
		results.Items.Single(i => i.Id == "r2").Metrics.Keys.Should().NotContain([AnswerMetrics.Facts, AnswerMetrics.Clean, AnswerMetrics.Abstain]);
		results.Scorecard[AnswerMetrics.Facts].Should().BeApproximately((1 + 5.0 / 6) / 2, 1e-12);
		results.Scorecard[AnswerMetrics.Clean].Should().Be(1);
		results.Scorecard[AnswerMetrics.Abstain].Should().Be(1);
		results.ByTag.Single(t => t.Key == "how-to").Value[AnswerMetrics.Facts].Should().Be(1);
		results.ByTag.Single(t => t.Key == "billing").Value[AnswerMetrics.Abstain].Should().Be(1);
		results.Incomplete.Should().BeEmpty();
	}

	[Test]
	public async Task A_forbidden_claim_zeroes_clean_and_an_answer_to_an_unanswerable_query_zeroes_abstain()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		var answers = Answers(
			AnswerText.Replace("Run the installer, then restart the shell.", "Run the installer. This requires root.").Replace(
				"I cannot answer that.",
				"It is 20 degrees."
			)
		);
		await Run(chat, cache, answers);
		var book = AnswerGradeRunner.Resolve(Parsed(), answers, cache, "grader-1");

		var results = AnswerChecks.Evaluate(Parsed(), answers, IdNormalizer.None, false, book);

		var r1 = results.Items.Single(i => i.Id == "r1");
		r1.Metrics[AnswerMetrics.Clean].Should().Be(0);
		r1.ForbiddenClaims.Should().Equal("requires root");
		r1.Metrics[AnswerMetrics.Facts].Should().Be(0.5);
		r1.MissingFacts.Should().Equal("restart the shell");
		var r3 = results.Items.Single(i => i.Id == "r3");
		r3.Metrics[AnswerMetrics.Abstain].Should().Be(0);
		r3.Declined.Should().BeFalse();
	}

	[Test]
	public void The_facts_mean_of_a_query_is_the_share_of_facts_stated_for_any_pattern_of_verdicts()
	{
		Gen
			.Bool
			.List[1, 12]
			.Sample(
				pattern =>
				{
					var facts = Enumerable.Range(0, pattern.Count).Select(i => "fact" + i).ToList();
					var set = Parsed($"name: s\nqueries:\n  - {{q: q, id: a, must_include: [{string.Join(", ", facts)}]}}\n");
					var answers = AnswerSet.Parse("target: t\nanswers:\n  - {query: a, answer: text, context: []}\n");
					var chat = new FakeGraderChat(holds: (_, s) => pattern[int.Parse(s["fact".Length..])]);
					var cache = new GradeCache();
					AnswerGradeRunner.RunAsync(set, answers, cache, new AnswerGrader(chat, 3), 1000, false, 1, CancellationToken.None).GetAwaiter().GetResult();
					var book = AnswerGradeRunner.Resolve(set, answers, cache, "grader-1");

					var item = AnswerChecks.Evaluate(set, answers, IdNormalizer.None, false, book).Items[0];

					return Math.Abs(item.Metrics[AnswerMetrics.Facts] - pattern.Count(p => p) / (double)pattern.Count) <
						1e-12 && item.MissingFacts.Count == pattern.Count(p => !p);
				},
				iter: 200
			);
	}

	[Test]
	public async Task A_query_with_a_check_that_has_no_grade_yet_is_ungraded_and_a_gate_on_that_metric_has_no_value()
	{
		var chat = new FakeGraderChat();
		var cache = new GradeCache();
		await Run(chat, cache, maxCalls: 3);
		var set = Parsed();
		var answers = Answers();
		var book = AnswerGradeRunner.Resolve(set, answers, cache, "grader-1");

		var results = AnswerChecks.Evaluate(set, answers, IdNormalizer.None, false, book);

		results.Items.Single(i => i.Id == "r4").Ungraded.Should().Equal("facts");
		results.Items.Single(i => i.Id == "r4").Metrics.Should().NotContainKey(AnswerMetrics.Facts);
		results.Incomplete.Should().Equal("facts");
		results.Scorecard[AnswerMetrics.Facts].Should().Be(1);
		var gates = AnswerChecks.EvaluateGates(set, results, "candidate");
		var facts = gates.Single(g => g.Gate.Metric == "facts");
		facts.Actual.Should().BeNull();
		facts.Passed.Should().BeFalse();
		gates.Single(g => g.Gate.Metric == "clean").Passed.Should().BeTrue();
	}

	[Test]
	public async Task The_graded_results_round_trip_through_the_results_file_and_read_as_a_run_for_compare()
	{
		var cache = new GradeCache();
		await Run(new FakeGraderChat(), cache);
		var set = Parsed();
		var answers = Answers(AnswerText.Replace("Run the installer, then restart the shell.", "Run the installer. This requires root."));
		await Run(new FakeGraderChat(), cache, answers);
		var results = AnswerChecks.Evaluate(set, answers, IdNormalizer.None, false, AnswerGradeRunner.Resolve(set, answers, cache, "grader-1"));

		var back = GradeResults.Parse(results.ToYaml());

		back.Items.Single(i => i.Id == "r1").ForbiddenClaims.Should().Equal("requires root");
		back.Items.Single(i => i.Id == "r1").MissingFacts.Should().Equal("restart the shell");
		back.Items.Single(i => i.Id == "r3").Declined.Should().BeTrue();
		back.Scorecard.Keys.Should().Equal(results.Scorecard.Keys);
		foreach (var (metric, value) in results.Scorecard)
			back.Scorecard[metric].Should().BeApproximately(value, 1e-3);
		var asRun = Nullean.Judy.Scoring.ResultsData.Parse(results.ToYaml());
		asRun.Items.Single(i => i.Id == "r4").Metrics[AnswerMetrics.Facts].Should().BeApproximately(5.0 / 6, 1e-3);
		Nullean.Judy.Comparing.Comparison.Compute(asRun, asRun, "facts").Paired.Should().Be(2);
	}

	// ---- the cache file

	[Test]
	public async Task The_grades_file_round_trips_and_the_last_entry_of_an_item_is_the_one_in_force()
	{
		var dir = Directory.CreateTempSubdirectory("judy-grades-").FullName;
		try
		{
			var path = Path.Combine(dir, "x.grades.yaml");
			var cache = new GradeCache();
			await Run(new FakeGraderChat(), cache);
			cache.Replace(0, cache.Entries[0] with { Status = GradeStatus.Overridden, Pass = false });
			cache.Add(cache.Entries[1] with { Key = "other", Reason = null });

			cache.Save(path);
			var back = GradeCache.Load(path);

			back.Entries.Should().Equal(cache.Entries);
			back.CurrentIndexes().Should().HaveCount(cache.Entries.Count - 1);
			back.CurrentIndexes().Should().NotContain(1);
			File.ReadAllText(path).Should().Contain("status: overridden").And.NotContain("status: approved");
			GradeCache.PathFor(Path.Combine(dir, "x.judgements.yaml")).Should().EndWith("x.grades.yaml");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public void A_grades_file_with_a_bad_check_or_status_names_the_file_and_the_line()
	{
		var dir = Directory.CreateTempSubdirectory("judy-grades-").FullName;
		try
		{
			var path = Path.Combine(dir, "x.grades.yaml");
			File.WriteAllText(path, "entries:\n  - {query: a, check: bogus, pass: true}\n");
			((Action)(() => GradeCache.Load(path))).Should().Throw<FormatException>().WithMessage("*x.grades.yaml*bogus*line 2*");
			File.WriteAllText(path, "entries:\n  - {query: a, check: facts, pass: true, status: nope}\n");
			((Action)(() => GradeCache.Load(path))).Should().Throw<FormatException>().WithMessage("*nope*");
			File.WriteAllText(path, "entries:\n  - {query: a, check: facts}\n");
			((Action)(() => GradeCache.Load(path))).Should().Throw<FormatException>().WithMessage("*no pass*");
			GradeCache.Load(Path.Combine(dir, "missing.yaml")).Entries.Should().BeEmpty();
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}
}

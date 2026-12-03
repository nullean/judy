using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Configuration;
using Nullean.Judy.Grading;
using Nullean.Judy.Judging;

namespace Nullean.Judy.Tests;

/// <summary>Drives <c>judy grade</c> and <c>judy review</c> with the LLM grader, end to end, with a fake chat.</summary>
public class GradeLlmCliTests
{
	private const string Set =
		"""
		name: rag
		k: 5
		gates:
		  candidate: {facts: 0.9, clean: 1, abstain: 1}
		queries:
		  - {q: how to install, id: r1, tags: [how-to], must_include: [run the installer, restart the shell], must_not: [requires root], ratings: {/docs/a: 3}}
		  - {q: weather on mars, id: r3, answerable: false}
		""";

	private const string Answers =
		"""
		set: rag
		target: candidate
		model: gen-model
		answers:
		  - {query: r1, answer: "Run the installer, then restart the shell.", citations: [/docs/a], context: [{id: /docs/a}]}
		  - {query: r3, answer: I cannot answer that, context: []}
		""";

	private sealed class Scratch : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-grade-llm-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();
		public FakeGraderChat Chat { get; set; } = new();
		public int Created { get; private set; }

		public Scratch(string set = Set, string answers = Answers, string? config = null)
		{
			File.WriteAllText(Path.Combine(Dir, "rag.judgements.yaml"), set);
			File.WriteAllText(Path.Combine(Dir, "rag.candidate.answers.yaml"), answers);
			if (config is not null)
				File.WriteAllText(Path.Combine(Dir, "judy.yaml"), config);
		}

		public JudyCli Cli() =>
			new(Out, Err, Dir, _ => null, createGrader: (_, _, _) =>
			{
				Created++;
				return Chat;
			});

		public int Grade(string format = "text", bool noLlm = false, bool dryRun = false, int maxCalls = 200, string? model = null, string[]? query = null) =>
			Cli()
				.GradeAsync("rag.judgements.yaml", null, null, null, format, null, query, noLlm, dryRun, maxCalls, null, model, 4, CancellationToken.None)
				.GetAwaiter()
				.GetResult();

		public string Read(string name) => File.ReadAllText(Path.Combine(Dir, name));

		public bool Has(string name) => File.Exists(Path.Combine(Dir, name));

		public void Dispose() => Directory.Delete(Dir, true);
	}

	[Test]
	public void Grade_calls_the_grader_prints_the_model_graded_metrics_and_writes_both_files()
	{
		using var s = new Scratch();

		var code = s.Grade();

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var text = s.Out.ToString();
		text.Should().Contain("facts      1.000").And.Contain("clean      1.000").And.Contain("abstain    1.000").And.Contain("ok   facts 1.000 >= 0.900");
		s.Chat.Calls.Should().HaveCount(3);
		s.Err.ToString().Should().Contain("graded 4 of 4 items with grader-1 (v1); wrote rag.grades.yaml");
		s.Has("rag.grades.yaml").Should().BeTrue();
		s.Read("rag.candidate.grade.results.yaml").Should().Contain("facts:").And.Contain("abstain:");
	}

	[Test]
	public void A_second_grade_is_served_from_the_cache_and_prints_the_same_numbers()
	{
		using var s = new Scratch();
		s.Grade().Should().Be(ExitCode.Ok);
		var first = s.Out.ToString();
		s.Out.GetStringBuilder().Clear();

		s.Grade().Should().Be(ExitCode.Ok);

		s.Chat.Calls.Should().HaveCount(3);
		s.Out.ToString().Should().Be(first);
	}

	[Test]
	public void A_missed_fact_and_a_forbidden_claim_fail_their_gates_and_are_listed()
	{
		using var s = new Scratch(answers: Answers.Replace("Run the installer, then restart the shell.", "Run the installer. It requires root."));

		var code = s.Grade();

		code.Should().Be(ExitCode.Failed);
		var text = s.Out.ToString();
		text.Should().Contain("FAIL facts 0.500 < 0.900").And.Contain("FAIL clean 0.000 < 1.000");
		text.Should().Contain("facts the answer does not state (1 queries)").And.Contain("how to install: restart the shell");
		text.Should().Contain("claims the answer makes and must not (1 queries)").And.Contain("how to install: requires root");
	}

	[Test]
	public void An_answer_to_an_unanswerable_query_is_listed()
	{
		using var s = new Scratch(answers: Answers.Replace("I cannot answer that", "It is cold."));

		var code = s.Grade();

		code.Should().Be(ExitCode.Failed);
		s.Out.ToString().Should().Contain("unanswerable queries that got an answer (1)").And.Contain("weather on mars");
	}

	[Test]
	public void No_llm_makes_no_call_leaves_out_the_gates_on_graded_metrics_and_says_so()
	{
		using var s = new Scratch();

		var code = s.Grade(noLlm: true);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		s.Created.Should().Be(0);
		s.Out.ToString().Should().NotContain("facts").And.NotContain("gates\n");
		s.Err.ToString().Should().Contain("--no-llm leaves out the gates on facts, clean, abstain");
		s.Has("rag.grades.yaml").Should().BeFalse();
	}

	[Test]
	public void A_dry_run_counts_the_calls_sends_nothing_and_writes_nothing()
	{
		using var s = new Scratch();

		var code = s.Grade(dryRun: true);

		code.Should().Be(ExitCode.Ok);
		s
			.Out
			.ToString()
			.Should()
			.Contain("4 facts, claims, questions, answers and citations need a grade, which takes up to 3 calls to grader-1. Nothing was sent.");
		s.Chat.Calls.Should().BeEmpty();
		s.Has("rag.grades.yaml").Should().BeFalse();
		s.Has("rag.candidate.grade.results.yaml").Should().BeFalse();
	}

	[Test]
	public void Max_calls_leaves_checks_ungraded_and_a_gate_on_an_incomplete_metric_fails()
	{
		using var s = new Scratch();

		var code = s.Grade(maxCalls: 2);

		code.Should().Be(ExitCode.Failed);
		s.Chat.Calls.Should().HaveCount(2);
		s.Err.ToString().Should().Contain("1 query checks were left ungraded because --max-calls 2 was reached");
		s.Out.ToString().Should().Contain("not graded yet: abstain").And.Contain("FAIL abstain n/a");

		// the rest is graded by the next run, and the items that have a grade are not asked about twice
		s.Err.GetStringBuilder().Clear();
		s.Grade(maxCalls: 2).Should().Be(ExitCode.Ok, s.Err.ToString());
		s.Chat.Calls.Should().HaveCount(3);
	}

	[Test]
	public void The_grader_that_is_the_generating_model_gets_a_warning()
	{
		using var s = new Scratch();
		s.Chat = new FakeGraderChat("GEN-model");

		s.Grade().Should().Be(ExitCode.Ok, s.Err.ToString());

		s.Err.ToString().Should().Contain("warning: the grader model (GEN-model) is the model that generated the answers");
	}

	[Test]
	public void Another_grader_model_gets_no_warning()
	{
		using var s = new Scratch();

		s.Grade();

		s.Err.ToString().Should().NotContain("warning");
	}

	[Test]
	public void A_failing_grader_call_exits_three_and_names_the_query_and_check()
	{
		using var s = new Scratch();
		s.Chat = new FakeGraderChat(holds: (_, _) => throw new InvalidOperationException("model is down"));

		var code = s.Grade();

		code.Should().Be(ExitCode.Io);
		s.Err.ToString().Should().Contain("failed: how to install (facts): model is down");
		s.Out.ToString().Should().Contain("not graded yet");
	}

	[Test]
	public void A_set_with_nothing_to_grade_needs_no_grader_and_no_configuration()
	{
		using var s = new Scratch(
			"name: rag\nqueries:\n  - {q: pricing, id: r2, ratings: {/docs/p: 3}}\n",
			"target: candidate\nanswers:\n  - {query: r2, answer: flat, context: [{id: /docs/p}]}\n"
		);

		var code = s.Grade();

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		s.Created.Should().Be(0);
		s.Has("rag.grades.yaml").Should().BeFalse();
	}

	[Test]
	public void Without_a_configuration_the_real_grader_asks_for_a_provider()
	{
		using var s = new Scratch();

		var code = new JudyCli(s.Out, s.Err, s.Dir, _ => null)
			.GradeAsync("rag.judgements.yaml", null, null, null, "text", null, null, false, false, 200, null, null, 4, CancellationToken.None)
			.GetAwaiter()
			.GetResult();

		code.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("No judge is configured").And.Contain("--provider");
	}

	[Test]
	public void The_filter_grades_only_the_chosen_queries_and_writes_a_partial_file()
	{
		using var s = new Scratch();

		s.Grade(query: ["r3"]).Should().Be(ExitCode.Ok);

		s.Chat.Calls.Should().ContainSingle();
		s.Has("rag.candidate.partial.grade.results.yaml").Should().BeTrue();
	}

	[Test]
	public void The_json_format_carries_the_graded_metrics_and_the_misses()
	{
		using var s = new Scratch(answers: Answers.Replace("Run the installer, then restart the shell.", "Run the installer. It requires root."));

		s.Grade(format: "json").Should().Be(ExitCode.Failed);

		var json = JsonNode.Parse(s.Out.ToString())!;
		json["scorecard"]!["facts"]!.GetValue<double>().Should().Be(0.5);
		json["scorecard"]!["clean"]!.GetValue<double>().Should().Be(0);
		json["missing_facts"]![0]!["facts"]![0]!.GetValue<string>().Should().Be("restart the shell");
		json["claims_made"]![0]!["claims"]![0]!.GetValue<string>().Should().Be("requires root");
		json["ungraded"]!.AsArray().Should().BeEmpty();
	}

	// ---- review

	[Test]
	public void Review_approves_or_overrides_grades_and_an_overridden_grade_changes_the_metric_and_is_never_asked_again()
	{
		using var s = new Scratch();
		s.Grade().Should().Be(ExitCode.Ok);
		var calls = s.Chat.Calls.Count;

		// the grades in file order: r1 fact, r1 fact, r1 claim, r3 abstain. Approve the first, override the second, skip the third, quit.
		var code = s.Cli().Review("rag.judgements.yaml", null, new StringReader("a\no\ns\nq\n"));

		code.Should().Be(ExitCode.Ok);
		var shown = s.Out.ToString();
		shown
			.Should()
			.Contain("[1/4] query: how to install")
			.And
			.Contain("fact:   run the installer")
			.And
			.Contain("grader-1 says PASS: the answer states the fact");
		shown.Should().Contain("[a]pprove  [o]verride  [s]kip  [q]uit");
		var file = s.Read("rag.grades.yaml");
		file.Should().Contain("status: approved").And.Contain("status: overridden");
		var loaded = GradeCache.Load(Path.Combine(s.Dir, "rag.grades.yaml"));
		loaded.Entries.Select(e => e.Status).Should().Equal(GradeStatus.Approved, GradeStatus.Overridden, GradeStatus.Pending, GradeStatus.Pending);
		loaded.Entries[1].Pass.Should().BeFalse();

		// the overridden fact now fails, and nothing is graded again
		s.Out.GetStringBuilder().Clear();
		s.Grade().Should().Be(ExitCode.Failed);
		s.Chat.Calls.Should().HaveCount(calls);
		s.Out.ToString().Should().Contain("facts      0.500").And.Contain("restart the shell");
	}

	[Test]
	public void Review_walks_through_labels_and_grades_in_one_count_and_says_when_nothing_is_left()
	{
		using var s = new Scratch();
		s.Grade();

		s.Cli().Review("rag.judgements.yaml", null, new StringReader("a\na\na\na\n")).Should().Be(ExitCode.Ok);
		s.Out.GetStringBuilder().Clear();
		s.Cli().Review("rag.judgements.yaml", null, new StringReader("")).Should().Be(ExitCode.Ok);

		s.Out.ToString().Should().Be("nothing to review\n".ReplaceLineEndings());
		GradeCache.Load(Path.Combine(s.Dir, "rag.grades.yaml")).Entries.Should().OnlyContain(e => e.Status == GradeStatus.Approved);
		s.Has("rag.llm.yaml").Should().BeFalse();
	}

	[Test]
	public void An_approved_grade_of_an_old_answer_does_not_hold_for_a_new_answer()
	{
		using var s = new Scratch();
		s.Grade();
		s.Cli().Review("rag.judgements.yaml", null, new StringReader("a\na\na\na\n"));
		var calls = s.Chat.Calls.Count;
		File.WriteAllText(Path.Combine(s.Dir, "rag.candidate.answers.yaml"), Answers.Replace("then restart the shell", "and nothing else"));

		s.Grade().Should().Be(ExitCode.Failed);

		// r1's facts and claim are graded again for the new answer; the abstain grade stays
		s.Chat.Calls.Count.Should().Be(calls + 2);
	}

	// ---- compare

	[Test]
	public void Compare_reads_two_grade_results_files_and_pairs_the_queries_on_a_graded_metric()
	{
		using var s = new Scratch();
		s.Grade().Should().Be(ExitCode.Ok);
		File.Copy(Path.Combine(s.Dir, "rag.candidate.grade.results.yaml"), Path.Combine(s.Dir, "base.grade.results.yaml"));
		File.WriteAllText(Path.Combine(s.Dir, "rag.candidate.answers.yaml"), Answers.Replace("then restart the shell", "and nothing else"));
		s.Grade();
		s.Out.GetStringBuilder().Clear();

		var code = s
			.Cli()
			.CompareAsync(
				null,
				"base.grade.results.yaml",
				"rag.candidate.grade.results.yaml",
				null,
				"facts",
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
		s.Out.ToString().Should().Contain("facts: candidate").And.Contain("1 worse");
	}

	// ---- configuration

	[Test]
	public void The_grade_section_is_read_and_the_judge_section_is_the_fallback()
	{
		var both = JudyConfig.Parse(
			"judge: {provider: anthropic, model: judge-model}\ngrade: {provider: openai, model: grade-model, base_url: \"http://localhost:1/v1\", batch_size: 8}\n",
			"."
		);
		both.Grade!.Provider.Should().Be("openai");
		both.Grade.BatchSize.Should().Be(8);
		both.Judge!.Model.Should().Be("judge-model");
		Factories.CreateGrader(both, null, null).Model.Should().Be("grade-model");
		Factories.CreateGrader(both, null, "override").Model.Should().Be("override");

		var onlyJudge = JudyConfig.Parse("judge: {provider: openai, model: judge-model, base_url: \"http://localhost:1/v1\"}\n", ".");
		onlyJudge.Grade.Should().BeNull();
		Factories.CreateGrader(onlyJudge, null, null).Model.Should().Be("judge-model");
	}

	[Test]
	public void The_batch_size_of_the_grade_section_sets_the_facts_per_call_and_the_judge_section_is_the_fallback()
	{
		using var grade = new Scratch(
			config: "grade: {provider: openai, model: g, base_url: \"http://localhost:1/v1\", batch_size: 1}\njudge: {provider: openai, model: j, base_url: \"http://localhost:1/v1\", batch_size: 5}\n"
		);
		grade.Grade(dryRun: true).Should().Be(ExitCode.Ok, grade.Err.ToString());
		grade.Out.ToString().Should().Contain("up to 4 calls");

		using var judge = new Scratch(config: "judge: {provider: openai, model: j, base_url: \"http://localhost:1/v1\", batch_size: 1}\n");
		judge.Grade(dryRun: true).Should().Be(ExitCode.Ok, judge.Err.ToString());
		judge.Out.ToString().Should().Contain("up to 4 calls");

		using var none = new Scratch();
		none.Grade(dryRun: true).Should().Be(ExitCode.Ok);
		none.Out.ToString().Should().Contain("up to 3 calls");
	}

	[Test]
	public void The_grade_section_names_itself_in_its_errors_and_never_prints_a_secret()
	{
		var config = JudyConfig.Parse("grade: {provider: anthropic, api_key: \"env:JUDY_TEST_NO_SUCH_KEY\"}\n", ".");

		var error = ((Action)(() => Factories.CreateGrader(config, null, null))).Should().Throw<FormatException>().Which;

		error.Message.Should().Contain("grade.api_key").And.Contain("JUDY_TEST_NO_SUCH_KEY").And.NotContain("judge.");
		((Action)(() => JudyConfig.Parse("grade: {model: x}\n", "."))).Should().Throw<FormatException>().WithMessage("*grade.provider is required*");
		((Action)(() => JudyConfig.Parse("grade: {provider: nope}\n", "."))).Should().Throw<FormatException>().WithMessage("*grade.provider 'nope'*");
	}
}

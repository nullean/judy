using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Cli;

namespace Nullean.Judy.Tests;

/// <summary>Drives <c>judy grade</c> end to end in a scratch folder.</summary>
public class GradeCliTests
{
	private const string Set =
		"""
		name: rag
		k: 5
		gates:
		  candidate: {recall: 0.7, citations: 0.5, ndcg@5: 0.99}
		queries:
		  - {q: how to install, id: r1, tags: [how-to], ratings: {/docs/a: 3, /docs/b: 2}}
		  - {q: pricing, id: r2, tags: [billing], ratings: {/docs/p: 3}}
		  - {q: weather on mars, id: r3, answerable: false}
		""";

	private const string Answers =
		"""
		set: rag
		target: candidate
		model: m-1
		answers:
		  - {query: r1, answer: x, citations: [/docs/a, /docs/q], context: [{id: /docs/a}, {id: /docs/b}]}
		  - {query: r2, answer: y, citations: [/docs/p], context: [{id: /docs/p}]}
		  - {query: r3, answer: I do not know, context: []}
		""";

	private sealed class Scratch : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-grade-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();

		public Scratch(string set = Set, string? answers = Answers, string answersName = "rag.candidate.answers.yaml")
		{
			File.WriteAllText(Path.Combine(Dir, "rag.judgements.yaml"), set);
			if (answers is not null)
				File.WriteAllText(Path.Combine(Dir, answersName), answers);
		}

		public JudyCli Cli(Func<string, string?>? env = null) => new(Out, Err, Dir, env ?? (_ => null));

		public int Grade(
			string? answers = "rag.candidate.answers.yaml",
			string format = "text",
			string[]? tags = null,
			string[]? query = null,
			string? config = null,
			string? output = null,
			bool noLlm = true
		) =>
			Cli()
				.GradeAsync("rag.judgements.yaml", answers, config, output, format, tags, query, noLlm, false, 200, null, null, 4, CancellationToken.None)
				.GetAwaiter()
				.GetResult();

		public string Read(string name) => File.ReadAllText(Path.Combine(Dir, name));

		public bool Has(string name) => File.Exists(Path.Combine(Dir, name));

		public void Dispose() => Directory.Delete(Dir, true);
	}

	[Test]
	public void Grade_prints_the_means_and_the_misses_and_writes_the_results_file()
	{
		using var s = new Scratch();

		var code = s.Grade(noLlm: true);

		// recall: r1 1, r2 1; citations: r1 0.5 is not a share: r1 cites /docs/q outside the context, so 0, and r2 1. Mean 0.5 meets the gate of 0.5
		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var text = s.Out.ToString();
		text.Should().StartWith("set rag  target candidate  model m-1\nqueries 3\n").And.Contain("recall     1.000").And.Contain("citations  0.500");
		text.Should().Contain("tag how-to").And.Contain("ok   recall 1.000 >= 0.700").And.Contain("ok   citations 0.500 >= 0.500");
		text.Should().Contain("citations that are not in the context (1 queries)").And.Contain("how to install: /docs/q");
		// the ranking gate on ndcg@5 is not looked at
		text.Should().NotContain("ndcg");
		s.Has("rag.candidate.grade.results.yaml").Should().BeTrue();
		s.Read("rag.candidate.grade.results.yaml").Should().Contain("bad_citations:").And.NotContain("filtered");
		s.Err.ToString().Should().Contain("wrote rag.candidate.grade.results.yaml");
	}

	[Test]
	public void A_breached_answer_gate_exits_one()
	{
		using var s = new Scratch(Set.Replace("citations: 0.5", "citations: 0.9"));

		var code = s.Grade();

		code.Should().Be(ExitCode.Failed);
		s.Out.ToString().Should().Contain("FAIL citations 0.500 < 0.900");
	}

	[Test]
	public void A_missing_answer_or_a_generation_error_exits_three_and_wins_over_a_gate()
	{
		using var missing = new Scratch(
			Set.Replace("citations: 0.5", "citations: 0.99"),
			"target: candidate\nanswers:\n  - {query: r1, answer: x, context: [{id: /docs/a}]}\n  - {query: r3, error: timed out}\n"
		);

		var code = missing.Grade();

		code.Should().Be(ExitCode.Io);
		missing.Out.ToString().Should().Contain("queries 3 (2 FAILED)").And.Contain("pricing: no answer recorded").And.Contain("weather on mars: timed out");
		missing.Read("rag.candidate.grade.results.yaml").Should().Contain("errors: 2");
	}

	[Test]
	public void An_invalid_answers_file_or_usage_exits_two()
	{
		using var s = new Scratch(answers: "target: candidate\nanswers:\n  - {query: r1}\n");

		s.Grade().Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("rag.candidate.answers.yaml").And.Contain("line 3");
		s.Grade(answers: "nope.yaml").Should().Be(ExitCode.Usage);
		s.Grade(format: "xml").Should().Be(ExitCode.Usage);
		s.Grade(tags: ["no-such-tag"]).Should().Be(ExitCode.Usage);
		s.Grade(config: "none.yaml").Should().Be(ExitCode.Usage);
	}

	[Test]
	public void The_answers_file_is_inferred_when_exactly_one_sits_beside_the_set()
	{
		using var s = new Scratch();

		s.Grade(answers: null).Should().Be(ExitCode.Ok, s.Err.ToString());

		s.Err.ToString().Should().Contain("note: using rag.candidate.answers.yaml");
	}

	[Test]
	public void Without_an_answers_file_or_with_several_the_usage_error_names_them()
	{
		using var none = new Scratch(answers: null);
		none.Grade(answers: null).Should().Be(ExitCode.Usage);
		none.Err.ToString().Should().Contain("--answers is needed").And.Contain("rag.<target>.answers.yaml");

		using var two = new Scratch();
		File.WriteAllText(Path.Combine(two.Dir, "rag.baseline.answers.yaml"), Answers.Replace("candidate", "baseline"));
		File.WriteAllText(Path.Combine(two.Dir, "other.candidate.answers.yaml"), Answers);
		two.Grade(answers: null).Should().Be(ExitCode.Usage);
		two.Err.ToString().Should().Contain("rag.baseline.answers.yaml").And.Contain("rag.candidate.answers.yaml").And.NotContain("other.candidate");
	}

	[Test]
	public void A_filtered_grade_writes_a_partial_file_checks_no_gates_and_leaves_the_full_file_alone()
	{
		using var s = new Scratch();
		s.Grade().Should().Be(ExitCode.Ok);
		var full = s.Read("rag.candidate.grade.results.yaml");
		s.Out.GetStringBuilder().Clear();
		s.Err.GetStringBuilder().Clear();

		// r1 alone has citations 0, which would breach the gate of 0.5 on a full run
		var code = s.Grade(query: ["r1"]);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		s.Read("rag.candidate.grade.results.yaml").Should().Be(full);
		s.Read("rag.candidate.partial.grade.results.yaml").Should().Contain("filtered: true").And.Contain("id: r1").And.NotContain("id: r2");
		s.Err.ToString().Should().Contain("filtered: 1 of 3 queries").And.Contain("gates hold for the whole set").And.Contain("a partial run");
		s.Out.ToString().Should().NotContain("gates\n");
	}

	[Test]
	public void A_tag_filter_works_and_an_answer_outside_the_filter_is_not_called_unknown()
	{
		using var s = new Scratch();

		var code = s.Grade(tags: ["billing"]);

		code.Should().Be(ExitCode.Ok);
		s.Err.ToString().Should().NotContain("ignored");
		s.Read("rag.candidate.partial.grade.results.yaml").Should().Contain("id: r2").And.NotContain("id: r1");
	}

	[Test]
	public void An_answer_for_an_unknown_query_is_ignored_with_a_note()
	{
		using var s = new Scratch(answers: Answers + "\n  - {query: ghost, answer: z, context: []}\n");

		var code = s.Grade(format: "json");

		code.Should().Be(ExitCode.Ok);
		JsonNode.Parse(s.Out.ToString())!["ignored"]!.AsArray().Select(i => i!.GetValue<string>()).Should().Equal("ghost");
		s.Err.ToString().Should().Contain("note: 1 answer names a query that is not in the set and ignored: ghost");
		s.Read("rag.candidate.grade.results.yaml").Should().NotContain("ghost");
	}

	[Test]
	public void The_output_goes_to_the_output_folder_and_the_config_normalises_ids()
	{
		using var s = new Scratch(
			answers: Answers.Replace("/docs/a, /docs/q", "/docs/a/, /docs/q/").Replace("[{id: /docs/a}", "[{id: \"https://x.org/docs/a\"}")
		);
		File.WriteAllText(Path.Combine(s.Dir, "judy.yaml"), "docs:\n  normalize: [strip-host, trailing-slash]\n");

		var code = s.Grade(output: "out");

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		File.Exists(Path.Combine(s.Dir, "out", "rag.candidate.grade.results.yaml")).Should().BeTrue();
		s.Has("rag.candidate.grade.results.yaml").Should().BeFalse();
		// /docs/a/ and https://x.org/docs/a meet /docs/a: r1's only bad citation is /docs/q
		s.Out.ToString().Should().Contain("how to install: /docs/q").And.NotContain("/docs/a,");
	}

	[Test]
	public void The_json_format_carries_the_means_gates_and_reasons()
	{
		using var s = new Scratch(
			answers: "target: candidate\nmodel: m-1\nanswers:\n  - {query: r1, answer: x, citations: [/docs/q], context: [{id: /docs/a}]}\n  - {query: r2, error: boom}\n"
		);

		var code = s.Grade(format: "json");

		code.Should().Be(ExitCode.Io);
		var json = JsonNode.Parse(s.Out.ToString())!;
		json["set"]!.GetValue<string>().Should().Be("rag");
		json["target"]!.GetValue<string>().Should().Be("candidate");
		json["model"]!.GetValue<string>().Should().Be("m-1");
		json["errors"]!.GetValue<int>().Should().Be(2);
		json["scorecard"]!["recall"]!.GetValue<double>().Should().Be(0.5);
		json["scorecard"]!["citations"]!.GetValue<double>().Should().Be(0);
		json["by_tag"]!["how-to"]!["recall"]!.GetValue<double>().Should().Be(0.5);
		json["gates"]!.AsArray().Select(g => g!["metric"]!.GetValue<string>()).Should().Equal("recall", "citations");
		json["gates"]![0]!["passed"]!.GetValue<bool>().Should().BeFalse();
		json["missing"]![0]!["missing"]![0]!.GetValue<string>().Should().Be("/docs/b");
		json["bad_citations"]![0]!["bad_citations"]![0]!.GetValue<string>().Should().Be("/docs/q");
		json["error_items"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).Should().Equal("r2", "r3");
		json["ignored"]!.AsArray().Should().BeEmpty();
	}

	[Test]
	public void The_markdown_format_goes_to_the_step_summary_too()
	{
		using var s = new Scratch();
		var summary = Path.Combine(s.Dir, "summary.md");

		var code = s
			.Cli(n => n == "GITHUB_STEP_SUMMARY" ? summary : null)
			.GradeAsync("rag.judgements.yaml", null, null, null, "md", null, null, true, false, 200, null, null, 4, CancellationToken.None)
			.GetAwaiter()
			.GetResult();

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		s.Out.ToString().Should().Contain("### rag answers from candidate").And.Contain("| recall |").And.Contain("| gate |");
		File.ReadAllText(summary).Should().Contain("| recall |");
	}

	[Test]
	public void Gates_for_another_target_are_not_checked()
	{
		using var s = new Scratch(Set.Replace("candidate: {", "someone-else: {"));

		var code = s.Grade();

		code.Should().Be(ExitCode.Ok);
		s.Out.ToString().Should().NotContain("gates\n");
	}

	// ---- run ignores answer gates

	[Test]
	public async Task Run_ignores_gates_on_answer_metrics_and_behaves_exactly_as_without_them()
	{
		const string withoutGate = "name: rag\nk: 5\ngates:\n  baseline: {ndcg@5: 0.1}\nqueries:\n  - {q: how to install, id: r1, ratings: {/docs/a: 3}}\n";
		const string withGate =
			"name: rag\nk: 5\ngates:\n  baseline: {ndcg@5: 0.1, recall: 0.99, citations: 1}\n  \"*\": {recall: 1}\nqueries:\n  - {q: how to install, id: r1, ratings: {/docs/a: 3}}\n";
		var texts = new List<string>();
		var errs = new List<string>();
		var yamls = new List<string>();
		var codes = new List<int>();
		foreach (var set in new[] { withoutGate, withGate })
		{
			using var dir = new Scratch(set, null);
			File.WriteAllText(Path.Combine(dir.Dir, "base.run"), "r1 Q0 /docs/a 1 9 b\n");
			File.WriteAllText(Path.Combine(dir.Dir, "judy.yaml"), "targets:\n  baseline: {run: {file: base.run}}\n");
			codes.Add(await dir.Cli().RunAsync("rag.judgements.yaml", "baseline", null, null, "text", "all", null, 1, CancellationToken.None));
			texts.Add(dir.Out.ToString());
			errs.Add(dir.Err.ToString());
			yamls.Add(dir.Read("rag.baseline.results.yaml"));
		}

		codes.Should().Equal(ExitCode.Ok, ExitCode.Ok);
		texts[1].Should().Be(texts[0]).And.NotContain("recall 0.99").And.NotContain("citations");
		errs[1].Should().Be(errs[0]);
		yamls[1].Should().Be(yamls[0]);
	}

	[Test]
	public async Task A_filtered_run_does_not_note_gates_that_are_all_on_answer_metrics()
	{
		using var s = new Scratch(
			"name: rag\nk: 5\ngates:\n  baseline: {recall: 0.5}\nqueries:\n  - {q: a, id: r1, ratings: {/docs/a: 3}}\n  - {q: b, id: r2, ratings: {/docs/a: 3}}\n",
			null
		);
		File.WriteAllText(Path.Combine(s.Dir, "base.run"), "r1 Q0 /docs/a 1 9 b\nr2 Q0 /docs/a 1 9 b\n");
		File.WriteAllText(Path.Combine(s.Dir, "judy.yaml"), "targets:\n  baseline: {run: {file: base.run}}\n");

		var code = await s.Cli().RunAsync("rag.judgements.yaml", "baseline", null, null, "text", "all", null, 1, CancellationToken.None, true, null, ["r1"]);

		code.Should().Be(ExitCode.Ok);
		s.Err.ToString().Should().NotContain("gates hold");
	}
}

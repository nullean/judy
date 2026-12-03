using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Grading;
using Nullean.Judy.Model;
using Nullean.Judy.Reporting;

namespace Nullean.Judy.Tests;

public class AnswerGradingTests
{
	// r1: two relevant (3, 2) and one not; r2: one relevant; r3: unanswerable, nothing relevant; r4: one relevant, three words
	private const string Set =
		"""
		name: rag
		k: 5
		gates:
		  candidate: {ndcg@5: 0.5, recall: 0.7, citations: 1}
		  "*": {recall: 0.1}
		  other: {citations: 0.9}
		queries:
		  - q: how to install
		    id: r1
		    tags: [how-to]
		    must_include: [run the installer, restart the shell]
		    must_not: [requires root]
		    ratings: {/docs/a: 3, /docs/b: 2, /docs/c: 0}
		  - q: pricing
		    id: r2
		    tags: [billing]
		    ratings: {/docs/p: 3}
		  - q: weather on mars
		    id: r3
		    answerable: false
		    ratings: {/docs/x: 0}
		  - q: three word query
		    id: r4
		    tags: [how-to]
		    ratings: {/docs/d: 1}
		""";

	private static JudgementSet Parsed(string yaml = Set) => JudgementSet.Parse(yaml, "/x/rag.judgements.yaml");

	private static AnswerSet Answers(string body, string head = "target: candidate\nmodel: m-1\n") => AnswerSet.Parse(head + "answers:\n" + body);

	private const string FullAnswers =
		"""
		  - query: r1
		    answer: Run the installer.
		    citations: [/docs/a, /docs/c]
		    context: [{id: /docs/a}, {id: /docs/c, text: some text}]
		  - query: r2
		    answer: Pricing is flat.
		    citations: [/docs/p]
		    context: [{id: /docs/p}]
		  - query: r3
		    answer: I do not know.
		    context: [{id: /docs/y}]
		  - query: r4
		    answer: x
		    citations: [/docs/d, /docs/z]
		    context: [{id: /docs/d}]
		""";

	// ---- set keys

	[Test]
	public void The_answer_keys_parse_and_default_for_old_sets()
	{
		var set = Parsed();

		var r1 = set.Queries[0];
		r1.MustInclude.Should().Equal("run the installer", "restart the shell");
		r1.MustNot.Should().Equal("requires root");
		r1.Answerable.Should().BeTrue();
		set.Queries[2].Answerable.Should().BeFalse();
		set.Queries[1].MustInclude.Should().BeEmpty();
		set.Queries[1].MustNot.Should().BeEmpty();
	}

	[Test]
	public void The_answer_keys_round_trip_and_are_left_out_when_default()
	{
		var set = Parsed();

		var yaml = set.ToYaml();
		var back = JudgementSet.Parse(yaml);

		back.ToYaml().Should().Be(yaml);
		back.Queries[0].MustInclude.Should().Equal(set.Queries[0].MustInclude);
		back.Queries[0].MustNot.Should().Equal(set.Queries[0].MustNot);
		back.Queries[2].Answerable.Should().BeFalse();
		// r2 carries none of the keys
		var r2 = yaml[yaml.IndexOf("id: r2", StringComparison.Ordinal)..yaml.IndexOf("id: r3", StringComparison.Ordinal)];
		r2.Should().NotContain("must_include").And.NotContain("must_not").And.NotContain("answerable");
		yaml.Should().Contain("answerable: false");
	}

	[Test]
	public void A_set_without_the_keys_writes_as_it_did_before()
	{
		var old = JudgementSet.Parse("name: o\nk: 5\ngates:\n  t: {ndcg@5: 0.5}\nqueries:\n  - {q: a, id: a, ratings: {/a: 3}}\n");

		old.ToYaml().Should().Be("name: o\nk: 5\ngates:\n  t:\n    ndcg@5: 0.5\nqueries:\n  - q: a\n    ratings:\n      /a: 3\n");
	}

	[Test]
	[Arguments("must_include: [\"\"]", "must_include of query 'a' (line 4) has an empty entry")]
	[Arguments("must_not: [\"  \"]", "must_not of query 'a' (line 4) has an empty entry")]
	[Arguments("must_include: {a: b}", "must_include of query 'a' (line 4) must be a value")]
	[Arguments("answerable: maybe", "answerable (line 4) must be true or false")]
	public void An_empty_entry_or_a_wrong_type_is_rejected_with_its_line(string key, string message)
	{
		var yaml = "name: s\nqueries:\n  - id: a\n    " + key + "\n    q: a\n    ratings: {/a: 0}\n";

		var act = () => JudgementSet.Parse(yaml);

		act.Should().Throw<FormatException>().WithMessage($"*{message}*");
	}

	[Test]
	public void An_unanswerable_query_with_a_relevant_rating_is_rejected_by_name_and_line()
	{
		var yaml =
			"name: s\nthreshold: 2\nqueries:\n  - {q: fine, id: ok, answerable: false, ratings: {/a: 1}}\n  - q: bad\n    id: b1\n    answerable: false\n    ratings: {/a: 0, /b: 2}\n";

		var act = () => JudgementSet.Parse(yaml);

		// the first query rates 1, below the threshold of 2, so only the second contradicts
		act.Should().Throw<FormatException>().WithMessage("*'b1' (line 5)*answerable: false*'/b'*threshold 2*");
	}

	[Test]
	public void A_relevant_shorthand_also_contradicts_unanswerable()
	{
		var act = () => JudgementSet.Parse("name: s\nqueries:\n  - {q: a, id: a, answerable: false, relevant: [/a]}\n");

		act.Should().Throw<FormatException>().WithMessage("*'a'*answerable: false*");
	}

	[Test]
	public void An_unanswerable_query_may_have_no_ratings_at_all()
	{
		var set = JudgementSet.Parse("name: s\nqueries:\n  - {q: a, id: a, answerable: false}\n");

		set.Queries[0].Answerable.Should().BeFalse();
	}

	[Test]
	public void A_subset_keeps_the_answer_keys_and_gates()
	{
		var set = Parsed();

		var subset = set.Subset(q => q.Id is "r1" or "r3");

		subset.Queries.Select(q => q.Id).Should().Equal("r1", "r3");
		subset.Queries[0].MustInclude.Should().Equal("run the installer", "restart the shell");
		subset.Queries[0].MustNot.Should().Equal("requires root");
		subset.Queries[1].Answerable.Should().BeFalse();
		subset.AnswerGates.Should().Equal(set.AnswerGates);
		subset.Gates.Should().Equal(set.Gates);
	}

	// ---- gates

	[Test]
	public void A_gate_may_name_a_ranking_metric_or_an_answer_metric()
	{
		var set = Parsed();

		set.Gates.Select(g => (g.Target, g.Metric.Name)).Should().Equal(("candidate", "ndcg@5"));
		set
			.AnswerGates
			.Select(g => (g.Target, g.Metric, g.Min))
			.Should()
			.Equal(("candidate", "recall", 0.7), ("candidate", "citations", 1.0), ("*", "recall", 0.1), ("other", "citations", 0.9));
		JudgementSet.Parse(set.ToYaml()).AnswerGates.Should().Equal(set.AnswerGates);
	}

	[Test]
	public void An_unknown_plain_gate_name_is_rejected_and_names_the_answer_metrics()
	{
		var act = () => JudgementSet.Parse("name: s\ngates:\n  t: {fidelity: 0.5}\nqueries:\n  - {q: a, id: a}\n");

		act.Should().Throw<FormatException>().WithMessage("*'fidelity' is not a metric*recall or citations*");
	}

	[Test]
	public void An_answer_metric_with_a_cut_off_is_not_an_answer_metric()
	{
		// recall@5 is the ranking metric and stays one
		var set = JudgementSet.Parse("name: s\ngates:\n  t: {recall@5: 0.5, recall: 0.4}\nqueries:\n  - {q: a, id: a}\n");

		set.Gates.Select(g => g.Metric.Name).Should().Equal("recall@5");
		set.AnswerGates.Select(g => g.Metric).Should().Equal("recall");
	}

	[Test]
	public void Gates_for_answer_metrics_are_evaluated_for_the_answers_target_only()
	{
		var set = Parsed();
		var results = AnswerChecks.Evaluate(set, Answers(FullAnswers), IdNormalizer.None);

		var gates = AnswerChecks.EvaluateGates(set, results, "candidate");

		// recall: r1 0.5, r2 1, r4 1 (r3 defines none); citations: r1 1, r2 1, r4 0 (r3 cites nothing)
		gates.Select(g => (g.Gate.Target, g.Gate.Metric)).Should().Equal(("candidate", "recall"), ("candidate", "citations"), ("*", "recall"));
		results.Scorecard["recall"].Should().BeApproximately((0.5 + 1 + 1) / 3, 1e-9);
		results.Scorecard["citations"].Should().BeApproximately(2.0 / 3, 1e-9);
		gates[0].Passed.Should().BeTrue();
		gates[1].Passed.Should().BeFalse();
		gates[1].Actual.Should().BeApproximately(2.0 / 3, 1e-9);
		gates[2].Passed.Should().BeTrue();
	}

	[Test]
	public void A_gate_on_a_metric_nobody_defines_fails_with_no_actual()
	{
		var set = Parsed("name: s\ngates:\n  t: {citations: 0.5}\nqueries:\n  - {q: a, id: a, ratings: {/a: 3}}\n");
		var results = AnswerChecks.Evaluate(set, Answers("  - {query: a, answer: x, context: [{id: /a}]}\n", "target: t\n"), IdNormalizer.None);

		var gate = AnswerChecks.EvaluateGates(set, results, "t").Single();

		gate.Actual.Should().BeNull();
		gate.Passed.Should().BeFalse();
	}

	// ---- answers file

	[Test]
	public void An_answers_file_round_trips()
	{
		var answers = AnswerSet.Parse(
			"""
			set: rag
			target: candidate
			model: claude-x
			answers:
			  - query: r1
			    answer: "Line one.\nLine two: with a colon."
			    citations: [/docs/a, "/docs/b#heading"]
			    context:
			      - {id: /docs/a, text: "A passage"}
			      - {id: /docs/b}
			    meta: {latency_ms: 1200, input_tokens: 900, cost: 0.002}
			  - query: r2
			    error: the model timed out
			  - query: r3
			    answer: none
			    context: []
			"""
		);

		var yaml = answers.ToYaml();
		var back = AnswerSet.Parse(yaml);

		back.ToYaml().Should().Be(yaml);
		back.Set.Should().Be("rag");
		back.Target.Should().Be("candidate");
		back.Model.Should().Be("claude-x");
		back.Answers[0].Answer.Should().Be("Line one.\nLine two: with a colon.");
		back.Answers[0].Citations.Should().Equal("/docs/a", "/docs/b#heading");
		back.Answers[0].Context.Should().Equal(new ContextPassage("/docs/a", "A passage"), new ContextPassage("/docs/b"));
		back.Answers[0].Meta.Select(m => (m.Key, m.Value)).Should().Equal(("latency_ms", 1200.0), ("input_tokens", 900.0), ("cost", 0.002));
		back.Answers[1].Answer.Should().BeNull();
		back.Answers[1].Error.Should().Be("the model timed out");
		back.Answers[2].Context.Should().BeEmpty();
		yaml.Should().NotContain("set: null");
	}

	[Test]
	[Arguments("answers:\n  - {query: a, answer: x, context: []}\n", "no target")]
	[Arguments("target: t\n", "has no answers")]
	[Arguments("target: t\nextra: 1\nanswers: []\n", "Unknown key 'extra' in the answers file (line 2)")]
	[Arguments("target: t\nanswers:\n  - {answer: x, context: []}\n", "answer on line 3 has no query")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x, context: []}\n  - {query: a, answer: y, context: []}\n", "'a' (line 4) has two answers")]
	[Arguments("target: t\nanswers:\n  - {query: a, context: []}\n", "no text")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: \"  \", context: []}\n", "no text")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x}\n", "has no context")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x, context: [], extra: 1}\n", "Unknown key 'extra' in the answer on line 3")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x, context: [], citations: /docs/a}\n", "citations of query 'a' (line 3) must be a list")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x, context: [], citations: [\"\"]}\n", "citations of query 'a' (line 3) has an empty id")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x, context: [/docs/a]}\n", "context passage of query 'a' (line 3) must be a mapping")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x, context: [{text: t}]}\n", "context passage of query 'a' (line 3) has no id")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x, context: [{id: /a, tag: t}]}\n", "Unknown key 'tag' in a context passage")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x, context: [], meta: {latency_ms: slow}}\n", "meta.latency_ms of query 'a' (line 3) must be a number")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: x, context: [], meta: [1]}\n", "meta of query 'a' (line 3) must be a mapping")]
	[Arguments("target: t\nanswers:\n  - {query: a, answer: [x], context: []}\n", "answer (line 3) must be a value")]
	[Arguments("target: t\nanswers:\n  - {query: a, error: \"\"}\n", "error of query 'a'")]
	[Arguments("target: t\nanswers: x\n", "answers (line 2) must be a list")]
	[Arguments("", "is empty")]
	public void An_invalid_answers_file_is_rejected_with_its_line(string yaml, string message)
	{
		var act = () => AnswerSet.Parse(yaml);

		act.Should().Throw<FormatException>().WithMessage($"*{message}*");
	}

	[Test]
	public void A_failed_answer_needs_no_context_and_load_names_the_file()
	{
		var answers = AnswerSet.Parse("target: t\nanswers:\n  - {query: a, error: boom}\n");
		var path = Path.Combine(Directory.CreateTempSubdirectory("judy-").FullName, "bad.answers.yaml");
		File.WriteAllText(path, "target: t\n");

		var act = () => AnswerSet.Load(path);

		answers.Answers[0].Context.Should().BeEmpty();
		act.Should().Throw<FormatException>().WithMessage($"{path}: *has no answers*");
	}

	[Test]
	public void The_answers_file_sits_beside_the_set()
	{
		// Path.GetDirectoryName writes the platform's separator, so the expectation is built the same way.
		AnswerSet
			.PathFor("/data/rag.judgements.yaml", "candidate")
			.Should()
			.Be(Path.Combine(Path.GetDirectoryName("/data/rag.judgements.yaml")!, "rag.candidate.answers.yaml"));
		AnswerSet.PathFor("rag.yaml", "baseline").Should().Be("rag.baseline.answers.yaml");
	}

	// ---- the checks

	private static GradeItem Item(GradeResults results, string id) => results.Items.Single(i => i.Id == id);

	[Test]
	public void Recall_and_citations_are_computed_per_query_with_the_reasons()
	{
		var results = AnswerChecks.Evaluate(Parsed(), Answers(FullAnswers), IdNormalizer.None);

		// r1: relevant a and b, context a and c: recall 1/2, b missing; cites a and c, both in the context
		var r1 = Item(results, "r1");
		r1.Metrics["recall"].Should().Be(0.5);
		r1.Missing.Should().Equal("/docs/b");
		r1.Metrics["citations"].Should().Be(1);
		r1.BadCitations.Should().BeEmpty();
		// r2: full recall, one citation in the context
		Item(results, "r2").Metrics.Should().Equal(new Dictionary<string, double> { ["recall"] = 1, ["citations"] = 1 });
		// r3: nothing relevant, nothing cited: no metric at all, not a zero
		Item(results, "r3").Metrics.Should().BeEmpty();
		Item(results, "r3").Error.Should().BeNull();
		// r4: recall 1, but one cited id is outside the context
		var r4 = Item(results, "r4");
		r4.Metrics["recall"].Should().Be(1);
		r4.Metrics["citations"].Should().Be(0);
		r4.BadCitations.Should().Equal("/docs/z");
		results.Errors.Should().Be(0);
	}

	[Test]
	public void Recall_is_none_partial_or_full()
	{
		var set = Parsed("name: s\nqueries:\n  - {q: a, id: a, ratings: {/1: 3, /2: 3, /3: 1, /4: 0}}\n");

		double Recall(string context) =>
			AnswerChecks.Evaluate(
				set,
				Answers($"  - {{query: a, answer: x, context: [{context}]}}\n", "target: t\n"),
				IdNormalizer.None
			).Items[0].Metrics["recall"];

		Recall("").Should().Be(0);
		Recall("{id: /4}, {id: /9}").Should().Be(0);
		Recall("{id: /1}").Should().BeApproximately(1.0 / 3, 1e-9);
		Recall("{id: /1}, {id: /3}, {id: /9}").Should().BeApproximately(2.0 / 3, 1e-9);
		Recall("{id: /1}, {id: /2}, {id: /3}").Should().Be(1);
	}

	[Test]
	public void A_query_with_nothing_relevant_has_no_recall_and_one_with_no_citations_has_no_citations_metric()
	{
		var set = Parsed("name: s\nqueries:\n  - {q: a, id: a, ratings: {/1: 0}}\n  - {q: b, id: b, ratings: {/1: 3}}\n");

		var results = AnswerChecks.Evaluate(
			set,
			Answers("  - {query: a, answer: x, citations: [/1], context: [{id: /1}]}\n  - {query: b, answer: y, context: [{id: /1}]}\n", "target: t\n"),
			IdNormalizer.None
		);

		results.Items[0].Metrics.Keys.Should().Equal("citations");
		results.Items[1].Metrics.Keys.Should().Equal("recall");
		// each mean counts only the query that defines it
		results.Scorecard.Should().Equal(new Dictionary<string, double> { ["recall"] = 1, ["citations"] = 1 });
	}

	[Test]
	public void A_missing_answer_and_a_generation_error_are_errors_not_zeros()
	{
		var answers = Answers(
			"""
			  - query: r1
			    answer: ok
			    context: [{id: /docs/a}, {id: /docs/b}]
			  - query: r2
			    error: rate limited
			""",
			"target: candidate\n"
		);

		var results = AnswerChecks.Evaluate(Parsed(), answers, IdNormalizer.None);

		results.Errors.Should().Be(3);
		Item(results, "r2").Error.Should().Be("rate limited");
		Item(results, "r2").Metrics.Should().BeEmpty();
		Item(results, "r3").Error.Should().Be("no answer recorded");
		Item(results, "r4").Error.Should().Be("no answer recorded");
		// only r1 counts: its recall of 1 is not dragged down by the errors
		results.Scorecard["recall"].Should().Be(1);
		results.ByTag.Single(t => t.Key == "how-to").Value["recall"].Should().Be(1);
		results.ByTag.Single(t => t.Key == "billing").Value.Should().BeEmpty();
	}

	[Test]
	public void An_answer_for_a_query_the_set_lacks_is_ignored_and_reported()
	{
		var answers = Answers("  - {query: nope, answer: x, context: []}\n  - {query: r2, answer: y, context: [{id: /docs/p}]}\n", "target: t\n");

		var results = AnswerChecks.Evaluate(Parsed(), answers, IdNormalizer.None);

		results.Ignored.Should().Equal("nope");
		results.Items.Select(i => i.Id).Should().Equal("r1", "r2", "r3", "r4");
		Item(results, "r2").Metrics["recall"].Should().Be(1);
	}

	[Test]
	public void Ids_are_normalised_like_the_judgements()
	{
		var set = Parsed("name: s\nqueries:\n  - {q: a, id: a, ratings: {/Docs/A/: 3, \"https://www.example.com/docs/b\": 3}}\n");
		var normalizer = new IdNormalizer(["strip-host", "trailing-slash", "lowercase"]);
		var answers = Answers(
			"  - query: a\n    answer: x\n    citations: [\"https://www.example.com/docs/a/\", /docs/b]\n    context: [{id: /docs/a}, {id: \"https://example.org/docs/b/\"}]\n",
			"target: t\n"
		);

		var results = AnswerChecks.Evaluate(set, answers, normalizer);

		var item = results.Items[0];
		// strip-host strips every host here, so every form meets in /docs/a and /docs/b
		item.Metrics["recall"].Should().Be(1);
		item.Metrics["citations"].Should().Be(1);
		item.Missing.Should().BeEmpty();
		// without the rules the same ids do not meet
		var plain = AnswerChecks.Evaluate(set, answers, IdNormalizer.None).Items[0];
		plain.Metrics["recall"].Should().Be(0);
		plain.Metrics["citations"].Should().Be(0);
	}

	[Test]
	public void A_host_list_keeps_other_hosts_distinct()
	{
		var set = Parsed("name: s\nqueries:\n  - {q: a, id: a, ratings: {/docs/a: 3}}\n");
		var normalizer = new IdNormalizer(["strip-host:www.example.com"]);
		var answers = Answers(
			"  - {query: a, answer: x, citations: [\"https://other.org/docs/a\"], context: [{id: \"https://www.example.com/docs/a\"}]}\n",
			"target: t\n"
		);

		var item = AnswerChecks.Evaluate(set, answers, normalizer).Items[0];

		item.Metrics["recall"].Should().Be(1);
		item.BadCitations.Should().Equal("https://other.org/docs/a");
	}

	[Test]
	public void Means_are_reported_per_tag_with_the_words_group()
	{
		var results = AnswerChecks.Evaluate(Parsed(), Answers(FullAnswers), IdNormalizer.None);

		var tags = results.ByTag.ToDictionary(t => t.Key, t => t.Value);

		// how-to is r1 and r4: recall (0.5 + 1) / 2, citations (1 + 0) / 2
		tags["how-to"]["recall"].Should().BeApproximately(0.75, 1e-9);
		tags["how-to"]["citations"].Should().BeApproximately(0.5, 1e-9);
		tags["billing"]["recall"].Should().Be(1);
		// words:3+ is r1 ("how to install") and r4 ("three word query"); words:1 is r2 ("pricing")
		tags["words:3+"]["recall"].Should().BeApproximately(0.75, 1e-9);
		tags["words:1"]["recall"].Should().Be(1);
		// r3 has three words ("weather on mars") but defines no metric; r2 has no tag-level citations mean beyond its own
		tags["words:1"]["citations"].Should().Be(1);
	}

	[Test]
	public void The_grade_results_file_round_trips()
	{
		var results = AnswerChecks.Evaluate(
			Parsed(),
			Answers(FullAnswers + "\n  - {query: ghost, answer: x, context: []}\n"),
			IdNormalizer.None,
			partial: true
		);

		var yaml = results.ToYaml();
		var back = GradeResults.Parse(yaml);

		back.ToYaml().Should().Be(yaml);
		back.Partial.Should().BeTrue();
		back.Model.Should().Be("m-1");
		back.Items.Select(i => i.Id).Should().Equal("r1", "r2", "r3", "r4");
		back.Items[0].Missing.Should().Equal("/docs/b");
		back.Items[3].BadCitations.Should().Equal("/docs/z");
		back.Items[0].Tags.Should().Equal("how-to", "words:3+");
		yaml.Should().Contain("filtered: true").And.NotContain("ghost");
	}

	[Test]
	public void The_report_lists_means_gates_misses_and_errors_and_caps_the_lists()
	{
		var set = Parsed();
		var results = AnswerChecks.Evaluate(set, Answers(FullAnswers.Replace("  - query: r2", "  - query: r2x")), IdNormalizer.None);
		var gates = AnswerChecks.EvaluateGates(set, results, "candidate");

		var text = GradeReport.Text(results, gates);
		var md = GradeReport.Markdown(results, gates);

		text.Should().StartWith("set rag  target candidate  model m-1\nqueries 4 (1 FAILED)\n");
		text
			.Should()
			.Contain("tag how-to")
			.And
			.Contain("  FAIL citations")
			.And
			.Contain("how to install: /docs/b")
			.And
			.Contain("three word query: /docs/z")
			.And
			.Contain("pricing: no answer recorded");
		md.Should().Contain("| recall |").And.Contain("**FAIL**").And.Contain("<details><summary>1 queries with a citation");
		GradeReport.Text(results, gates, maxMisses: 0).Should().Contain("  ... and 1 more");
	}

	// ---- properties

	private static JudgementSet OneQuery(IEnumerable<int> relevant) =>
		new()
		{
			Name = "p",
			Queries =
			[
				new JudgedQuery
				{
					Id = "q",
					Q = "q",
					Ratings = [.. relevant.Distinct().Select(i => new KeyValuePair<string, int>("/d" + i, 3)), new("/other", 0)]
				}
			],
		};

	private static AnswerSet OneAnswer(IEnumerable<int> context, IEnumerable<int> cited) =>
		new()
		{
			Target = "t",
			Answers =
			[
				new AnswerEntry
				{
					Query = "q",
					Answer = "a",
					Context = [.. context.Select(i => new ContextPassage("/d" + i))],
					Citations = [.. cited.Select(i => "/d" + i)]
				}
			],
		};

	private static readonly Gen<List<int>> Ids = Gen.Int[0, 7].List[0, 8];

	[Test]
	public void Recall_stays_between_zero_and_one_and_a_relevant_document_in_the_context_never_lowers_it()
	{
		Gen.Select(Ids, Ids, Gen.Int[0, 7]).Sample((relevant, context, extra) =>
		{
			var set = OneQuery(relevant);
			var before = AnswerChecks.Evaluate(set, OneAnswer(context, []), IdNormalizer.None).Items[0].Metrics;
			var after = AnswerChecks.Evaluate(set, OneAnswer(context.Append(extra), []), IdNormalizer.None).Items[0].Metrics;
			if (relevant.Count == 0)
				return !before.ContainsKey("recall") && !after.ContainsKey("recall");
			// the extra document is a relevant one or not; recall may only rise, and only when it is relevant
			var rises = after["recall"] >= before["recall"] - 1e-12;
			var inRange = before["recall"] is >= 0 and <= 1 && after["recall"] is >= 0 and <= 1;
			var onlyRelevantRaisesIt = relevant.Contains(extra) || Math.Abs(after["recall"] - before["recall"]) < 1e-12;
			return rises && inRange && onlyRelevantRaisesIt;
		});
	}

	[Test]
	public void Citations_is_one_exactly_when_every_cited_id_is_in_the_context()
	{
		Gen.Select(Ids, Ids).Sample((context, cited) =>
		{
			var metrics = AnswerChecks.Evaluate(OneQuery([1]), OneAnswer(context, cited), IdNormalizer.None).Items[0].Metrics;
			if (cited.Count == 0)
				return !metrics.ContainsKey("citations");
			return metrics["citations"] == 1 == cited.All(context.Contains);
		});
	}
}

using System.Text.Json.Nodes;
using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Advising;
using Nullean.Judy.Cli;
using Nullean.Judy.Explain;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

public class ShardStatsTests
{
	private static JsonObject N(double value, string description, params JsonObject[] details) =>
		new() { ["value"] = value, ["description"] = description, ["details"] = new JsonArray([.. details.Select(d => (JsonNode?)d)]) };

	/// <summary>A BM25 term clause shaped like Elasticsearch 8 output: boost * idf * tf, with N and n under the idf.</summary>
	private static JsonObject Clause(string clause, double total, double withTerm, double tf = 0.5, double boost = 2)
	{
		var idf = Math.Log(1 + ((total - withTerm + 0.5) / (withTerm + 0.5)));
		var value = boost * idf * tf;
		return N(
			value,
			$"weight({clause} in 7) [PerFieldSimilarity], result of:",
			N(
				value,
				"score(freq=1.0), computed as boost * idf * tf from:",
				N(boost, "boost"),
				N(
					idf,
					"idf, computed as log(1 + (N - n + 0.5) / (n + 0.5)) from:",
					N(withTerm, "n, number of documents containing term"),
					N(total, "N, total number of documents with field")
				),
				N(tf, "tf, computed as freq / (freq + k1 * (1 - b + b * dl / avgdl)) from:", N(1, "freq, occurrences of term within document"))
			)
		);
	}

	private static ExplainNode Tree(params JsonObject[] clauses) => ExplainNode.Parse(N(clauses.Sum(c => (double)c["value"]!), "sum of:", clauses))!;

	private static string[] Lines(string? text) => (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

	[Test]
	public void Equal_statistics_give_no_note_even_when_the_scores_differ()
	{
		var doc = Tree(Clause("title:update", 4000, 100, tf: 0.4), Clause("title:cluster", 4000, 30));
		var against = Tree(Clause("title:update", 4000, 100, tf: 0.6), Clause("title:cluster", 4000, 30));

		ShardStats.Note(doc, against).Should().BeNull();
	}

	[Test]
	public void A_different_N_is_reported_with_both_documents_statistics_and_the_idf_share_of_the_gap()
	{
		var doc = Tree(Clause("title:cluster", 3219, 29));
		var against = Tree(Clause("title:cluster", 4276, 29));

		var note = ShardStats.Note(doc, against);

		var lines = Lines(note);
		lines[0].Should().Be("Shard statistics differ between the two documents:");
		lines[1].Should().Contain("title:cluster: doc N 3219, n 29").And.Contain("against N 4276, n 29");
		// same tf and boost, so the whole clause gap is the idf: the share equals the gap
		var gap = against.Details[0].Value - doc.Details[0].Value;
		lines[1].Should().Contain($"the idf alone gives against +{gap:0.0000} of this clause's +{gap:0.0000} gap");
		lines[^1].Should().Contain("per shard").And.Contain("search_type=dfs_query_then_fetch");
	}

	[Test]
	public void A_different_n_alone_is_reported()
	{
		var note = ShardStats.Note(Tree(Clause("title:a", 1000, 10)), Tree(Clause("title:a", 1000, 12)));

		Lines(note)[1].Should().Contain("doc N 1000, n 10").And.Contain("against N 1000, n 12");
	}

	[Test]
	public void The_share_is_exact_for_the_counterfactual_and_smaller_than_the_gap_when_tf_also_differs()
	{
		var doc = Tree(Clause("title:a", 3000, 20, tf: 0.5));
		var against = Tree(Clause("title:a", 4000, 20, tf: 0.8));
		var idfDoc = Math.Log(1 + ((3000 - 20 + 0.5) / (20 + 0.5)));
		var idfAgainst = Math.Log(1 + ((4000 - 20 + 0.5) / (20 + 0.5)));
		var againstClause = against.Details[0].Value;
		var expected = againstClause * (1 - (idfDoc / idfAgainst));

		var line = Lines(ShardStats.Note(doc, against))[1];

		line.Should().Contain($"gives against +{expected:0.0000} of this clause's +{againstClause - doc.Details[0].Value:0.0000} gap");
		expected.Should().BeLessThan(againstClause - doc.Details[0].Value);
	}

	[Test]
	public void A_clause_only_one_tree_has_and_non_bm25_nodes_are_ignored()
	{
		var doc = Tree(Clause("title:a", 1000, 10));
		var against = Tree(Clause("title:b", 2000, 10), N(3, "ConstantScore(tags:x)"), N(1.5, "function score, product of:", N(1.5, "field value function")));

		ShardStats.Note(doc, against).Should().BeNull();
		ShardStats.Note(against, against).Should().BeNull();
	}

	[Test]
	public void A_clause_without_an_exact_boost_idf_tf_formula_reports_the_facts_without_a_share()
	{
		var odd = N(
			2,
			"weight(title:a in 7) [PerFieldSimilarity], result of:",
			N(
				2,
				"score(freq=1.0), product of:",
				N(
					1.5,
					"idf, computed as log(1 + (N - n + 0.5) / (n + 0.5)) from:",
					N(10, "n, number of documents containing term"),
					N(1000, "N, total number of documents with field")
				)
			)
		);

		var note = ShardStats.Note(ExplainNode.Parse(odd)!, Tree(Clause("title:a", 2000, 10)));

		Lines(note)[1].Should().Contain("doc N 1000").And.NotContain("the idf alone");
	}

	[Test]
	public void Many_clauses_are_capped_and_counted()
	{
		var docs = Tree([.. Enumerable.Range(1, 8).Select(i => Clause($"title:t{i}", 1000, 10))]);
		var against = Tree([.. Enumerable.Range(1, 8).Select(i => Clause($"title:t{i}", 1500, 10))]);

		var lines = Lines(ShardStats.Note(docs, against, 3));

		lines.Count(l => l.Contains("doc N 1000", StringComparison.Ordinal)).Should().Be(3);
		lines.Should().Contain("  ... and 5 more clauses");
	}

	[Test]
	public void Property_the_note_is_empty_exactly_when_every_shared_clause_has_equal_statistics()
	{
		var stat = Gen.Select(Gen.Int[100, 120], Gen.Int[5, 8]);
		Gen.Select(stat, stat).Sample((d, a) =>
		{
			var doc = Tree(Clause("f:t", d.Item1, d.Item2));
			var against = Tree(Clause("f:t", a.Item1, a.Item2));

			var note = ShardStats.Note(doc, against);

			(note is null).Should().Be(d == a);
		});
	}

	[Test]
	public void The_prompt_has_the_note_as_a_measured_fact_and_leaves_it_out_when_there_is_none()
	{
		WhyContext Context(string? note) => new("q", null, null, "/a", 3, "s", null, "/b", 0, "s", null, null, [], null, null, note);

		var with = WhyAdvisor.BuildPrompt(Context("Shard statistics differ between the two documents:\n  f:t: doc N 1"));
		var without = WhyAdvisor.BuildPrompt(Context(null));

		with.Should().Contain("Measured from the two explanations").And.Contain("Shard statistics differ").And.Contain("doc N 1");
		without.Should().NotContain("Measured from the two explanations");
		WhyAdvisor.SystemPrompt.Should().Contain("do not guess at corpus sizes");
	}

	// ---- the command ----

	private sealed class Target(JsonObject docTree, JsonObject againstTree) : ISearchTarget, IDocExplain
	{
		public string Name => "t";

		public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
			Task.FromResult(new SearchOutcome([new Hit("/bad", "T", "x", 2), new Hit("/good", "T", "x", 1)], """{"query":{"match":{"body":"red shoes"}}}"""));

		public Task<DocExplanation> ExplainAsync(JsonNode query, string docId, CancellationToken cancellationToken)
		{
			var tree = docId == "/good" ? docTree : againstTree;
			return Task.FromResult(new DocExplanation(docId, true, "i", "es", true, new JsonObject { ["matched"] = true, ["explanation"] = tree.DeepClone() }));
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	private sealed class Chat : IChatClient
	{
		public List<string> Users { get; } = [];

		public string Model => "scripted";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
		{
			Users.Add(user);
			return Task.FromResult("answer");
		}
	}

	private static async Task<(string Out, Chat Chat)> Run(JsonObject doc, JsonObject against, bool llm = false)
	{
		var dir = Directory.CreateTempSubdirectory("judy-why-shard-").FullName;
		try
		{
			File.WriteAllText(
				Path.Combine(dir, "judy.yaml"),
				"clusters: {c: {url: \"http://es.test\"}}\ntargets: {t: {dsl: {cluster: c, index: i, file: q.json}}}\n"
			);
			File.WriteAllText(Path.Combine(dir, "q.json"), """{"query":{"match":{"body":"{{query}}"}}}""");
			File.WriteAllText(
				Path.Combine(dir, "s.judgements.yaml"),
				"name: s\nk: 3\nqueries:\n  - q: red shoes\n    id: q1\n    ratings: {/good: 3, /bad: 0}\n"
			);
			var chat = new Chat();
			StringWriter o = new(), e = new();
			var cli = new JudyCli(o, e, dir, _ => null, (_, _) => new Target(doc, against), null, (_, _, _, _) => chat);
			var code = await cli.WhyAsync(
				"s.judgements.yaml",
				"t",
				null,
				"q1",
				null,
				null,
				null,
				false,
				llm,
				true,
				null,
				null,
				null,
				false,
				CancellationToken.None
			);
			code.Should().Be(ExitCode.Ok, e.ToString());
			return (o.ToString(), chat);
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public async Task The_note_prints_below_the_clause_table_and_goes_to_the_model()
	{
		var (output, chat) = await Run(N(1, "sum of:", Clause("body:shoes", 3219, 29)), N(2, "sum of:", Clause("body:shoes", 4276, 31)), llm: true);

		var lines = Lines(output);
		var table = Array.FindIndex(lines, l => l.Contains("Clauses that score the two differently", StringComparison.Ordinal));
		var note = Array.FindIndex(lines, l => l.Contains("Shard statistics differ", StringComparison.Ordinal));
		table.Should().BeGreaterThan(0);
		note.Should().BeGreaterThan(table);
		output.Should().Contain("doc N 3219, n 29").And.Contain("against N 4276, n 31");
		chat.Users.Should().ContainSingle().Which.Should().Contain("Shard statistics differ").And.Contain("doc N 3219");
	}

	[Test]
	public async Task Equal_statistics_print_nothing_and_send_nothing()
	{
		var (output, chat) = await Run(
			N(1, "sum of:", Clause("body:shoes", 3219, 29, tf: 0.4)),
			N(2, "sum of:", Clause("body:shoes", 3219, 29, tf: 0.7)),
			llm: true
		);

		output.Should().NotContain("Shard statistics");
		chat.Users.Single().Should().NotContain("Shard statistics").And.NotContain("Measured from");
	}
}

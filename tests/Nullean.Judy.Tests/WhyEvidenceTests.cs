using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Cli;
using Nullean.Judy.Elasticsearch;
using Nullean.Judy.Explain;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

public class WhyEvidenceTests
{
	// ---- fixtures shaped like the answers in the Elasticsearch REST API reference ----

	private const string Analyze =
		"""{"tokens":[{"token":"bed","start_offset":0,"end_offset":4,"type":"<ALPHANUM>","position":0},{"token":"led","start_offset":10,"end_offset":14,"type":"<ALPHANUM>","position":2}]}""";

	private const string TermVectors =
		"""
		{"_index":"docs-000001","_id":"es1","_version":1,"found":true,"took":2,
		 "term_vectors":{"body":{"field_statistics":{"sum_doc_freq":120,"doc_count":40,"sum_ttf":300},
		  "terms":{"bed":{"term_freq":1},"frame":{"term_freq":2}}}}}
		""";

	private const string Validate =
		"""{"_shards":{"total":1,"successful":1,"failed":0},"valid":true,"explanations":[{"index":"docs-000001","valid":true,"explanation":"+body:bed +body:led #*:*"}]}""";

	private const string Ruleset =
		"""
		{"ruleset_id":"shop","rules":[
		 {"rule_id":"pin-beds","type":"pinned","criteria":[{"type":"contains","metadata":"user_query","values":["bed"]}],"actions":{"ids":["es1","es2"]}},
		 {"rule_id":"drop-old","type":"exclude","criteria":[{"type":"exact","metadata":"user_query","values":["old beds"]}],"actions":{"docs":[{"_index":"docs-000001","_id":"es1"}]}},
		 {"rule_id":"fuzzy","type":"pinned","criteria":[{"type":"fuzzy","metadata":"user_query","values":["bd"]}],"actions":{"ids":["es9"]}}]}
		""";

	private const string Settings =
		"""{"docs-000001":{"settings":{"index":{"number_of_shards":"1","analysis":{"filter":{"syn":{"type":"synonym_graph","synonyms_set":"shop-syn"},"stem":{"type":"stemmer"}}}}}}}""";

	private const string Synonyms =
		"""{"count":2,"synonyms_set":[{"id":"r1","synonyms":"led, light emitting diode"},{"id":"r2","synonyms":"couch => sofa"}]}""";

	private static JsonNode J(string json) => JsonNode.Parse(json)!;

	// ---- the fields and text of a query ----

	[Test]
	public void The_fields_and_text_come_from_match_multi_match_and_query_string_clauses_inside_a_bool()
	{
		var query = J(
			"""
			{"bool":{"should":[{"match":{"title":{"query":"beds that have leds","boost":2}}},
			 {"multi_match":{"query":"beds","fields":["body^2","tags*","title"]}},
			 {"query_string":{"query":"led","default_field":"body"}},
			 {"match":{"title":"beds that have leds"}}],"filter":[{"term":{"lang":"en"}}]}}
			"""
		);

		var result = QueryFields.From(query);

		result.Terms.Select(t => $"{t.Field}|{t.Text}").Should().Equal("title|beds that have leds", "body|beds", "title|beds", "body|led");
		result.Skipped.Should().ContainSingle().Which.Should().Contain("tags*");
		QueryFields.From(J("""{"multi_match":{"query":"x"}}""")).Skipped.Should().ContainSingle().Which.Should().Contain("default fields");
	}

	// ---- tokens against indexed terms ----

	[Test]
	public void Query_tokens_are_sorted_into_present_and_absent_and_a_field_with_none_present_cannot_match()
	{
		var tokens = IndexedTerms.Tokens(J(Analyze));
		var indexed = IndexedTerms.Terms(J(TermVectors), "body")!;

		var check = IndexedTerms.Compare("body", "beds leds", tokens, indexed);

		tokens.Should().Equal("bed", "led");
		check.Present.Should().Equal("bed");
		check.Absent.Should().Equal("led");
		check.NoneMatch.Should().BeFalse();
		IndexedTerms.Describe(check).Should().Be("body: present bed; absent led");
		var none = IndexedTerms.Compare("body", "x", ["led"], indexed);
		none.NoneMatch.Should().BeTrue();
		IndexedTerms.Describe(none).Should().Contain("cannot match");
	}

	[Test]
	public void Terms_are_null_for_a_missing_document_or_field_and_tokens_ignore_repeats()
	{
		IndexedTerms.Terms(J("""{"_index":"d","_id":"1","found":false}"""), "body").Should().BeNull();
		IndexedTerms.Terms(J(TermVectors), "title").Should().BeNull();
		IndexedTerms.Tokens(J("""{"tokens":[{"token":"a"},{"token":"a"},{"token":"b"}]}""")).Should().Equal("a", "b");
		IndexedTerms.Tokens(null).Should().BeEmpty();
	}

	[Test]
	public void Property_present_and_absent_split_the_tokens_and_present_ones_are_indexed()
	{
		var word = Gen.Char['a', 'e'].Array[1, 2].Select(c => new string(c));
		Gen.Select(word.List[0, 8], word.List[0, 8]).Sample((tokens, indexed) =>
		{
			var distinct = tokens.Distinct().ToList();
			var set = indexed.ToHashSet(StringComparer.Ordinal);

			var check = IndexedTerms.Compare("f", "t", distinct, set);

			check.Present.Concat(check.Absent).Order().Should().Equal(distinct.Order());
			check.Present.Should().OnlyContain(t => set.Contains(t));
			check.Absent.Should().OnlyContain(t => !set.Contains(t));
		});
	}

	[Test]
	public void The_rewrite_is_read_from_the_validate_answer_and_an_invalid_query_says_why()
	{
		IndexedTerms.Rewrite(J(Validate)).Should().Be("+body:bed +body:led #*:*");
		IndexedTerms.Rewrite(J("""{"valid":false,"error":"bad"}""")).Should().Be("invalid: bad");
		IndexedTerms
			.Rewrite(J("""{"valid":false,"explanations":[{"index":"d","valid":false,"error":"no such field"}]}"""))
			.Should()
			.Be("invalid: no such field");
		IndexedTerms.Rewrite(J("""{"valid":true}""")).Should().BeNull();
	}

	// ---- query rules and synonyms ----

	[Test]
	public void A_rule_query_is_found_and_the_rules_that_match_say_whether_they_pin_or_exclude_the_document()
	{
		var query = J("""{"rule":{"organic":{"match":{"title":"old beds"}},"match_criteria":{"user_query":"old beds"},"ruleset_ids":["shop"]}}""");

		var rule = QueryRuleCheck.Find(query).Should().ContainSingle().Subject;
		var lines = QueryRuleCheck.Describe(J(Ruleset), rule.Criteria, "es1");

		rule.Rulesets.Should().Equal("shop");
		lines.Should().HaveCount(3);
		lines[0].Should().Contain("pin-beds").And.Contain("PINS this document");
		lines[1].Should().Contain("drop-old").And.Contain("EXCLUDES this document");
		lines[2].Should().Contain("fuzzy").And.Contain("does not check").And.NotContain("PINS");
		QueryRuleCheck.Describe(J(Ruleset), J("""{"user_query":"sofa"}""").AsObject(), "es1").Should().ContainSingle().Which.Should().Contain("may not match");
		QueryRuleCheck.Describe(J("""{"rules":[]}"""), rule.Criteria, "es1").Should().ContainSingle().Which.Should().Contain("no rule of this ruleset matches");
		QueryRuleCheck.Describe(J(Ruleset), rule.Criteria, "other")[0].Should().NotContain("PINS");
		QueryRuleCheck.Find(J("""{"match":{"title":"x"}}""")).Should().BeEmpty();
	}

	[Test]
	public void Synonym_sets_are_found_in_the_settings_and_rules_are_matched_by_word()
	{
		QueryRuleCheck.SynonymSets(J(Settings)).Should().Equal("shop-syn");
		QueryRuleCheck
			.SynonymSets(J("""{"d":{"settings":{"index":{"analysis":{"filter":{"s":{"type":"synonym","synonyms":["a, b"]}}}}}}}"""))
			.Should()
			.BeEmpty();

		var rules = QueryRuleCheck.SynonymRulesFor(J(Synonyms), ["LED", "bed"]);

		rules.Should().ContainSingle().Which.Should().Be("r1: led, light emitting diode");
		QueryRuleCheck.SynonymRulesFor(J(Synonyms), ["sofa"]).Should().ContainSingle().Which.Should().StartWith("r2");
	}

	// ---- the calls, against a fake server ----

	private sealed class Fake(Func<string, string, HttpMethod, (HttpStatusCode, string)> answer) : HttpMessageHandler
	{
		public List<(string Method, string Path, string Body)> Calls { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			var path = request.RequestUri!.PathAndQuery;
			Calls.Add((request.Method.Method, path, body));
			var (status, text) = answer(path, body, request.Method);
			return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
		}
	}

	private static EsClient Client(Fake fake) => new("http://es.test:9200", null, null, null, handler: fake);

	private static readonly DocExplanation Doc = new("/good", true, "docs-000001", "es1", true, null);

	private static (HttpStatusCode, string) Ok(string path) => path switch
	{
		_ when path.Contains("_analyze", StringComparison.Ordinal) => (HttpStatusCode.OK, Analyze),
		_ when path.Contains("_termvectors", StringComparison.Ordinal) => (HttpStatusCode.OK, TermVectors),
		_ when path.Contains("_validate", StringComparison.Ordinal) => (HttpStatusCode.OK, Validate),
		_ when path.EndsWith("/_settings", StringComparison.Ordinal) => (HttpStatusCode.OK, Settings),
		_ when path.StartsWith("/_synonyms/", StringComparison.Ordinal) => (HttpStatusCode.OK, Synonyms),
		_ when path.StartsWith("/_query_rules/", StringComparison.Ordinal) => (HttpStatusCode.OK, Ruleset),
		_ => (HttpStatusCode.NotFound, """{"error":{"type":"resource_not_found_exception","reason":"nope"}}"""),
	};

	private static readonly JsonNode BodyQuery = J("""{"match":{"body":"beds leds"}}""");

	[Test]
	public async Task The_analyzer_of_the_named_field_reads_the_text_and_the_document_terms_say_which_tokens_are_absent()
	{
		var fake = new Fake((path, _, _) => Ok(path));

		var text = await EsEvidence.GatherAsync(Client(fake), "docs", BodyQuery, Doc, new EvidenceOptions(), CancellationToken.None);

		var analyze = fake.Calls.Single(c => c.Path.Contains("_analyze", StringComparison.Ordinal));
		analyze.Path.Should().Be("/docs-000001/_analyze");
		J(analyze.Body)["field"]!.GetValue<string>().Should().Be("body");
		J(analyze.Body)["text"]!.GetValue<string>().Should().Be("beds leds");
		var vectors = fake.Calls.Single(c => c.Path.Contains("_termvectors", StringComparison.Ordinal));
		vectors.Method.Should().Be("GET");
		vectors.Path.Should().StartWith("/docs-000001/_termvectors/es1?fields=body").And.Contain("term_statistics=false");
		var validate = fake.Calls.Single(c => c.Path.Contains("_validate", StringComparison.Ordinal));
		validate.Path.Should().Be("/docs/_validate/query?explain=true&rewrite=true");
		J(validate.Body)["query"]!.ToJsonString().Should().Be(BodyQuery.ToJsonString());
		text.Should().Contain("body: \"beds leds\" -> bed, led");
		text.Should().Contain("body: present bed; absent led");
		text.Should().Contain("+body:bed +body:led #*:*");
	}

	[Test]
	public async Task A_call_the_cluster_refuses_is_a_note_and_the_other_evidence_still_prints()
	{
		var fake = new Fake(
			(path, _, _) => path.Contains("_termvectors", StringComparison.Ordinal)
				? (HttpStatusCode.Forbidden, """{"error":"security_exception: no read"}""")
				: Ok(path)
		);

		var text = await EsEvidence.GatherAsync(Client(fake), "docs", BodyQuery, Doc, new EvidenceOptions(), CancellationToken.None);

		text.Should().Contain("Not checked or refused:").And.Contain("_termvectors of the document");
		text.Should().Contain("-> bed, led").And.Contain("+body:bed +body:led");
		text.Should().NotContain("present bed");
	}

	[Test]
	public async Task Every_call_can_fail_with_a_404_and_the_report_is_only_notes()
	{
		var fake = new Fake((_, _, _) => (HttpStatusCode.NotFound, """{"error":{"type":"index_not_found_exception","reason":"no such index"}}"""));
		var query = J("""{"rule":{"organic":{"match":{"body":"beds"}},"match_criteria":{"user_query":"beds"},"ruleset_ids":["shop"]}}""");

		var text = await EsEvidence.GatherAsync(Client(fake), "docs", query, Doc, new EvidenceOptions(), CancellationToken.None);

		text.Should().Contain("Not checked or refused:").And.Contain("_analyze of body").And.Contain("_validate/query").And.Contain("query ruleset shop");
		text.Should().Contain("manage_search_query_rules");
	}

	[Test]
	public async Task No_analyze_skips_the_three_calls_and_a_cap_limits_the_fields()
	{
		var off = new Fake((path, _, _) => Ok(path));
		var capped = new Fake((path, _, _) => Ok(path));
		var query = J("""{"multi_match":{"query":"beds","fields":["title","body","tags"]}}""");

		await EsEvidence.GatherAsync(Client(off), "docs", query, Doc, new EvidenceOptions(false), CancellationToken.None);
		var text = await EsEvidence.GatherAsync(Client(capped), "docs", query, Doc, new EvidenceOptions(true, 2), CancellationToken.None);

		off
			.Calls
			.Should()
			.NotContain(
				c => c.Path.Contains("_analyze", StringComparison.Ordinal) || c.Path.Contains("_termvectors", StringComparison.Ordinal) || c.Path.Contains(
					"_validate",
					StringComparison.Ordinal
				)
			);
		capped.Calls.Count(c => c.Path.Contains("_analyze", StringComparison.Ordinal)).Should().Be(2);
		text.Should().Contain("1 more field and text pairs are not analyzed (--max-fields 2)");
	}

	[Test]
	public async Task A_document_that_is_not_in_the_index_has_no_terms_but_the_query_is_still_analyzed_and_rewritten()
	{
		var fake = new Fake((path, _, _) => Ok(path));

		var text = await EsEvidence.GatherAsync(
			Client(fake),
			"docs",
			BodyQuery,
			new DocExplanation("/gone", false, null, null, null, null),
			new EvidenceOptions(),
			CancellationToken.None
		);

		fake.Calls.Should().NotContain(c => c.Path.Contains("_termvectors", StringComparison.Ordinal));
		fake.Calls.Single(c => c.Path.Contains("_analyze", StringComparison.Ordinal)).Path.Should().Be("/docs/_analyze");
		text.Should().Contain("-> bed, led").And.Contain("the document is not in the index");
	}

	[Test]
	public async Task A_rule_query_and_a_synonym_set_the_request_and_settings_name_are_fetched_and_checked()
	{
		var fake = new Fake((path, _, _) => Ok(path));
		var query = J("""{"rule":{"organic":{"match":{"body":"beds leds"}},"match_criteria":{"user_query":"old beds"},"ruleset_ids":["shop"]}}""");

		var text = await EsEvidence.GatherAsync(Client(fake), "docs", query, Doc, new EvidenceOptions(), CancellationToken.None);

		fake.Calls.Select(c => c.Path).Should().Contain("/_query_rules/shop").And.Contain("/_synonyms/shop-syn?size=1000");
		text.Should().Contain("Query ruleset shop").And.Contain("pin-beds").And.Contain("PINS this document");
		text.Should().Contain("Synonym set shop-syn: rules that mention a word of the query").And.Contain("r1: led, light emitting diode");
	}

	[Test]
	public async Task A_query_with_no_rule_and_no_synonym_set_fetches_neither()
	{
		var fake = new Fake(
			(path, _, _) => path.EndsWith("/_settings", StringComparison.Ordinal) ? (HttpStatusCode.OK, """{"d":{"settings":{"index":{}}}}""") : Ok(path)
		);

		await EsEvidence.GatherAsync(Client(fake), "docs", BodyQuery, Doc, new EvidenceOptions(false), CancellationToken.None);

		fake
			.Calls
			.Should()
			.NotContain(c => c.Path.Contains("_query_rules", StringComparison.Ordinal) || c.Path.Contains("_synonyms", StringComparison.Ordinal));
	}

	// ---- the command ----

	private sealed class EvidenceTarget(string? evidence) : ISearchTarget, IDocExplain, IDocEvidence
	{
		public EvidenceOptions? Options { get; private set; }

		public string Name => "t";

		public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
			Task.FromResult(new SearchOutcome([new Hit("/bad", "T", "x", 2), new Hit("/good", "T", "x", 1)], """{"query":{"match":{"body":"red shoes"}}}"""));

		public Task<DocExplanation> ExplainAsync(JsonNode query, string docId, CancellationToken cancellationToken) =>
			Task.FromResult(
				new DocExplanation(
					docId,
					true,
					"i",
					"es-" + docId,
					true,
					J("""{"matched":true,"explanation":{"value":1,"description":"weight(body:x in 1)","details":[]}}""")
				)
			);

		public Task<string> GatherAsync(JsonNode query, DocExplanation? doc, EvidenceOptions options, CancellationToken cancellationToken)
		{
			Options = options;
			return Task.FromResult(evidence ?? "");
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

	private static async Task<(int Code, string Out, string Err, EvidenceTarget Target, Chat Chat)> RunWhy(
		string? evidence,
		bool llm = false,
		bool noAnalyze = false,
		int maxFields = 4
	)
	{
		var dir = Directory.CreateTempSubdirectory("judy-why-ev-").FullName;
		try
		{
			File.WriteAllText(
				Path.Combine(dir, "judy.yaml"),
				"clusters: {c: {url: \"http://es.test\", api_key: \"env:SECRET_KEY\"}}\ntargets: {t: {dsl: {cluster: c, index: i, file: q.json}}}\n"
			);
			File.WriteAllText(Path.Combine(dir, "q.json"), """{"query":{"match":{"body":"{{query}}"}}}""");
			File.WriteAllText(
				Path.Combine(dir, "s.judgements.yaml"),
				"name: s\nk: 3\nqueries:\n  - q: red shoes\n    id: q1\n    ratings: {/good: 3, /bad: 0}\n"
			);
			var target = new EvidenceTarget(evidence);
			var chat = new Chat();
			StringWriter o = new(), e = new();
			var cli = new JudyCli(o, e, dir, _ => null, (_, _) => target, null, (_, _, _, _) => chat);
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
				CancellationToken.None,
				noAnalyze,
				maxFields
			);
			return (code, o.ToString(), e.ToString(), target, chat);
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public async Task The_evidence_prints_without_a_model_and_the_flags_reach_the_target()
	{
		var (code, output, error, target, chat) = await RunWhy("body: present bed; absent led", noAnalyze: true, maxFields: 2);

		code.Should().Be(ExitCode.Ok, error);
		output.Should().Contain("Evidence for the wanted document:").And.Contain("body: present bed; absent led");
		target.Options.Should().Be(new EvidenceOptions(false, 2));
		chat.Users.Should().BeEmpty();
	}

	[Test]
	public async Task The_prompt_carries_the_evidence_and_nothing_else_from_the_cluster()
	{
		var (_, _, _, _, chat) = await RunWhy("body: present bed; absent led", llm: true);

		var user = chat.Users.Should().ContainSingle().Subject;
		user.Should().Contain("Evidence read from the cluster").And.Contain("absent led");
		user.Should().NotContain("SECRET_KEY").And.NotContain("es.test");
	}

	[Test]
	public async Task A_target_with_no_evidence_adds_no_section_to_the_output_or_the_prompt()
	{
		var (_, output, _, _, chat) = await RunWhy("", llm: true);

		output.Should().NotContain("Evidence for the wanted document");
		chat.Users[0].Should().NotContain("Evidence read from the cluster");
	}
}

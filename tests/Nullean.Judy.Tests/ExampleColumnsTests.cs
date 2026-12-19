using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

/// <summary>Which columns the guide shows for search hits: only the ones that help a person tell the documents apart.</summary>
public class ExampleColumnsTests
{
	private static Hit H(string id, string? title = null, string? text = null, double? score = null) => new(id, title, text, score);

	private static IReadOnlyList<string> Headers(params Hit[] hits) => ExampleColumns.Build(hits, 0, 10, 100).Headers;

	[Test]
	public void A_distinct_long_title_is_shown_alone()
	{
		Headers(H("1", "a long and distinct title of one document"), H("2", "another long and distinct title for a second one"))
			.Should()
			.Equal("#", "id", "title");
	}

	[Test]
	public void A_score_is_shown_when_it_differs_and_hidden_when_it_is_the_same_or_missing()
	{
		Headers(H("1", "a long and distinct title of one document", score: 2.5), H("2", "another long and distinct title for a second one", score: 1.25))
			.Should()
			.Contain("score");
		Headers(H("1", "a long and distinct title of one document", score: 1), H("2", "another long and distinct title for a second one", score: 1))
			.Should()
			.NotContain("score");
		Headers(H("1", "a long and distinct title of one document"), H("2", "another long and distinct title for a second one")).Should().NotContain("score");
	}

	[Test]
	public void A_repeated_title_gets_the_text_beside_it_to_tell_the_documents_apart()
	{
		var same = "Annual report for the whole company";
		Headers(H("1", same, "revenue grew"), H("2", same, "costs fell")).Should().Equal("#", "id", "title", "text");
	}

	[Test]
	public void A_short_title_gets_the_text_beside_it()
	{
		Headers(H("1", "chair", "oak dining chair"), H("2", "table", "round table")).Should().Equal("#", "id", "title", "text");
	}

	[Test]
	public void With_no_text_a_repeated_title_stays_alone()
	{
		Headers(H("1", "chair"), H("2", "chair")).Should().Equal("#", "id", "title");
	}

	[Test]
	public void A_title_that_only_repeats_the_id_is_replaced_by_the_text()
	{
		var hits = new[] { H("/docs/a", "/docs/a", "How to index"), H("/docs/b", "/docs/b", "How to search") };

		var (headers, rows) = ExampleColumns.Build(hits, 0, 10, 100);

		headers.Should().Equal("#", "id", "text");
		rows[0][2].Should().Be("How to index");
	}

	[Test]
	public void Hits_with_neither_title_nor_text_still_show_the_id()
	{
		var (headers, rows) = ExampleColumns.Build([H("a"), H("b")], 0, 10, 100);

		headers.Should().Equal("#", "id");
		rows.Select(r => r[1]).Should().Equal("a", "b");
	}

	[Test]
	public void The_columns_are_decided_once_for_all_hits_and_the_page_is_a_slice()
	{
		var hits = Enumerable.Range(1, 25).Select(i => H($"id{i}", $"a long and distinct title of the document number {i}")).ToList();

		var first = ExampleColumns.Build(hits, 0, 10, 100);
		var third = ExampleColumns.Build(hits, 20, 10, 100);

		third.Headers.Should().Equal(first.Headers);
		first.Rows.Should().HaveCount(10);
		third.Rows.Should().HaveCount(5);
		third.Rows[0][0].Should().Be("21");
	}

	[Test]
	public void Text_is_cut_to_fit_the_width_and_a_long_id_is_cut_in_the_middle()
	{
		var uuid = "123e4567-e89b-12d3-a456-426614174000";
		var hits = new[] { H(uuid, new string('x', 300), score: 1), H("2", "short", score: 2) };

		var (_, rows) = ExampleColumns.Build(hits, 0, 10, 80);

		rows[0][1].Should().HaveLength(24).And.Contain("…").And.StartWith("123e4567").And.EndWith("4000");
		rows[0][3].Should().EndWith("...");
		string.Join("  ", rows[0]).Length.Should().BeLessThanOrEqualTo(80);
	}

	[Test]
	public void Whitespace_in_a_title_is_collapsed()
	{
		var (_, rows) = ExampleColumns.Build([H("1", "a\n  b\t c and a long enough title to stay alone")], 0, 10, 100);

		rows[0][2].Should().Be("a b c and a long enough title to stay alone");
	}

	[Test]
	public void Turbopuffer_bm25_clauses_get_last_as_prefix_and_other_clauses_are_left_alone()
	{
		var template =
			System
				.Text
				.Json
				.Nodes
				.JsonNode
				.Parse("""{"rank_by":["Sum",[["Product",3,["title","BM25","{{query}}"]],["body","BM25","{{query}}",{"k":1}],["vec","ANN",[1]]]]}""")!;

		var prefixed = Nullean.Judy.Turbopuffer.TpufTarget.WithPrefix(template)!;

		prefixed
			.ToJsonString()
			.Should()
			.Be(
				"""{"rank_by":["Sum",[["Product",3,["title","BM25","{{query}}",{"last_as_prefix":true}]],["body","BM25","{{query}}",{"k":1,"last_as_prefix":true}],["vec","ANN",[1]]]]}"""
			);
		template.ToJsonString().Should().NotContain("last_as_prefix", "the configured template is not changed");
		Nullean.Judy.Turbopuffer.TpufTarget.WithPrefix(System.Text.Json.Nodes.JsonNode.Parse("""{"rank_by":["vec","ANN",[1]]}""")!).Should().BeNull();
	}

	[Test]
	public void Elasticsearch_multi_match_becomes_bool_prefix_and_match_becomes_match_bool_prefix()
	{
		var template =
			System
				.Text
				.Json
				.Nodes
				.JsonNode
				.Parse(
					"""{"query":{"bool":{"should":[{"multi_match":{"query":"{{query}}","type":"best_fields","fields":["title"]}},{"match":{"body":{"query":"{{query}}"}}},{"term":{"x":1}}]}}}"""
				)!;

		var prefixed = Nullean.Judy.Elasticsearch.DslTarget.WithPrefix(template)!;

		var text = prefixed.ToJsonString();
		text.Should().Contain("\"type\":\"bool_prefix\"").And.NotContain("best_fields").And.Contain("match_bool_prefix").And.Contain("\"term\"");
		template.ToJsonString().Should().Contain("best_fields", "the configured template is not changed");
		Nullean.Judy.Elasticsearch.DslTarget.WithPrefix(System.Text.Json.Nodes.JsonNode.Parse("""{"query":{"term":{"x":1}}}""")!).Should().BeNull();
	}
}

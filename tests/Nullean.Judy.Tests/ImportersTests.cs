using AwesomeAssertions;
using Nullean.Judy.Import;
using Nullean.Judy.Metrics;
using Nullean.Judy.Model;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Tests;

public class ImportersTests
{
	/// <summary>The head of elastic/docs-builder's <c>author-written-questions.json</c> at main (bcdd39411): its name, description, floors and the first three queries, unchanged.</summary>
	private const string DocsBuilderSet =
		"""
		{
		 "name": "author-written-questions",
		 "description": "98 natural-language questions I wrote from page titles and summaries. The weights were chosen on this set.",
		 "floors": {
		  "full": { "first": 0.56, "top3": 0.73 },
		  "navigation": { "first": 0.54, "top3": 0.72 }
		 },
		 "queries": [
		  { "q": "how do I create an Elasticsearch API key", "urls": ["/docs/deploy-manage/api-keys/elasticsearch-api-keys", "/docs/deploy-manage/api-keys"] },
		  { "q": "how to reindex data from one index to another", "urls": ["/docs/manage-data/migrate/migrate-data-using-reindex-api"] },
		  { "q": "what is the difference between runtime fields and indexed fields", "urls": ["/docs/manage-data/data-store/mapping/explore-data-with-runtime-fields", "/docs/explore-analyze/find-and-organize/data-views/runtime-fields", "/docs/manage-data/data-store/mapping/map-runtime-field"] }
		 ]
		}
		""";

	[Test]
	public void A_website_search_mode_column_becomes_a_surface_tag_never_a_mode_tag()
	{
		const string csv = "query,expected_path,alternate_paths,source,mode,required_rank\n" +
			"apm agent,/docs/apm,/docs/apm/agent|/docs/apm/other,gsc-top-url,typeahead,5\n" + "esql,/docs/esql,,gsc-top-url,both,\n";

		var set = Importers.FromWebsiteSearch(csv, "ws");

		set.Queries[0].Tags.Should().Contain(["source:gsc-top-url", "surface:typeahead"]);
		set.Queries[0].RequiredRank.Should().Be(5);
		set.Queries.SelectMany(q => q.Tags).Should().NotContain(t => t.StartsWith("rank:", StringComparison.Ordinal));
		set.Queries[1].Tags.Should().Contain("surface:both");
		set.Queries.SelectMany(q => q.Tags).Should().NotContain(t => t.StartsWith("mode:", StringComparison.Ordinal));
	}

	[Test]
	public void A_docs_builder_set_keeps_its_name_and_description()
	{
		var set = Importers.FromDocsBuilder(DocsBuilderSet, "fallback");

		set.Name.Should().Be("author-written-questions");
		set.Description.Should().StartWith("98 natural-language questions");
		set.Queries.Should().HaveCount(3);
	}

	[Test]
	public void The_floors_become_gates_named_after_the_search_path()
	{
		var gates = Importers.FromDocsBuilder(DocsBuilderSet, "x").Gates;

		gates
			.Select(g => (g.Target, g.Metric.Name, g.Min))
			.Should()
			.Equal(("full", "success@1", 0.56), ("full", "success@3", 0.73), ("navigation", "success@1", 0.54), ("navigation", "success@3", 0.72));
	}

	[Test]
	public void Every_listed_page_is_rated_top_grade_and_the_query_text_is_its_id_and_the_set_its_tag()
	{
		var set = Importers.FromDocsBuilder(DocsBuilderSet, "x");

		var first = set.Queries[0];
		first.Id.Should().Be("how do I create an Elasticsearch API key");
		first.Tags.Should().Equal("author-written-questions");
		first
			.Ratings
			.Select(r => (r.Key, r.Value))
			.Should()
			.Equal(("/docs/deploy-manage/api-keys/elasticsearch-api-keys", 3), ("/docs/deploy-manage/api-keys", 3));
		set.Queries[2].Ratings.Should().HaveCount(3).And.OnlyContain(r => r.Value == Importers.ImportedGrade);
	}

	[Test]
	public void The_name_falls_back_when_the_file_has_none_and_a_repeated_query_is_kept_once()
	{
		// synthetic: the real sets hold no repeated query, but the old harness never forbade one
		var set = Importers.FromDocsBuilder("""{"queries":[{"q":"a","urls":["/1"]},{"q":"a","urls":["/2"]},{"q":"b","urls":["/3"]}]}""", "from-the-file-name");

		set.Name.Should().Be("from-the-file-name");
		set.Gates.Should().BeEmpty();
		set.Queries.Select(q => q.Id).Should().Equal("a", "b");
		set.Queries[0].Ratings.Select(r => r.Key).Should().Equal("/1");
	}

	[Test]
	[Arguments("not json")]
	[Arguments("")]
	[Arguments("""{"name":"x"}""")]
	[Arguments("""{"queries":[{"urls":["/1"]}]}""")]
	public void A_file_that_is_not_a_relevance_set_is_a_format_error(string json)
	{
		var act = () => Importers.FromDocsBuilder(json, "x");

		act.Should().Throw<FormatException>();
	}

	[Test]
	public void The_imported_set_survives_the_yaml_round_trip_that_judy_import_writes()
	{
		var set = Importers.FromDocsBuilder(DocsBuilderSet, "x");

		var back = JudgementSet.Parse(set.ToYaml());

		back.Gates.Select(g => (g.Target, g.Metric.Name, g.Min)).Should().Equal(set.Gates.Select(g => (g.Target, g.Metric.Name, g.Min)));
		back
			.Queries
			.Select(q => (q.Id, string.Join(",", q.Ratings.Select(r => r.Key + "=" + r.Value))))
			.Should()
			.Equal(set.Queries.Select(q => (q.Id, string.Join(",", q.Ratings.Select(r => r.Key + "=" + r.Value)))));
	}

	[Test]
	public async Task A_gate_named_after_a_path_applies_to_the_target_of_that_name_and_to_no_other()
	{
		var set = Importers.FromDocsBuilder(DocsBuilderSet, "x");
		var hits = new Dictionary<string, string[]>
		{
			// first query: right at rank 1; second: at rank 2; third: not returned
			["how do I create an Elasticsearch API key"] = ["/docs/deploy-manage/api-keys"],
			["how to reindex data from one index to another"] = ["/x", "/docs/manage-data/migrate/migrate-data-using-reindex-api"],
			["what is the difference between runtime fields and indexed fields"] = ["/x", "/y"],
		};

		async Task<Scorecard> Score(string target)
		{
			var run = await SetRunner.RunAsync(
				set,
				new DelegateTarget(target, (r, _) => Task.FromResult(new SearchOutcome([.. hits[r.Query].Select(h => new Hit(h, null, null, null))], null))),
				IdNormalizer.None,
				new RunOptions(),
				CancellationToken.None
			);
			return Scorecard.Compute(set, run, LabelBook.Create(set, IdNormalizer.None, null, false));
		}

		var full = (await Score("full")).Evaluate(set, "full");
		var other = (await Score("other")).Evaluate(set, "other");

		// success@1 = 1/3 and success@3 = 2/3 against the floors 0.56 and 0.73: both fail on "full"
		full.Should().HaveCount(2).And.OnlyContain(g => !g.Passed && g.Gate.Target == "full");
		full.Select(g => g.Gate.Metric).Should().Equal(new MetricSpec(MetricKind.Success, 1), new MetricSpec(MetricKind.Success, 3));
		full[0].Actual.Should().BeApproximately(1.0 / 3, 1e-9);
		full[1].Actual.Should().BeApproximately(2.0 / 3, 1e-9);
		other.Should().BeEmpty();
	}
}

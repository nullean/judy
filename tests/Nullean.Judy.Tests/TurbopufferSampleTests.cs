using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;
using Nullean.Judy.Turbopuffer;

namespace Nullean.Judy.Tests;

/// <summary>Reading a spread of documents from a Turbopuffer namespace, for <c>judy synthesize --index</c>, against a fake server.</summary>
public class TurbopufferSampleTests
{
	private static string Metadata(string idType) =>
		"""{"approx_row_count":1000,"schema":{"id":{"type":"IDTYPE"},"title":{"type":"string","full_text_search":true}}}""".Replace(
			"IDTYPE",
			idType,
			StringComparison.Ordinal
		);

	private sealed class Fake(string idType, Func<JsonNode?, string> rows) : HttpMessageHandler
	{
		public List<JsonNode> Queries { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var text = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			var path = request.RequestUri!.AbsolutePath;
			string reply;
			if (path.EndsWith("/metadata", StringComparison.Ordinal))
				reply = Metadata(idType);
			else
			{
				var body = JsonNode.Parse(text)!;
				lock (Queries)
					Queries.Add(body);
				reply = rows(body);
			}

			return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
		}
	}

	private static TpufTarget Target(Fake fake) =>
		new("t", new TpufClient("https://r.turbopuffer.test", "k", handler: fake), "docs", new JsonObject(), new DocFields("id", "title", []));

	/// <summary>An index of ids 1000..1999 in steps of ten: the first row at or after the id asked for, or the lowest or highest.</summary>
	private static string Numeric(JsonNode? body)
	{
		var order = body!["rank_by"]![1]!.GetValue<string>();
		var ids = Enumerable.Range(0, 100).Select(i => 1000 + (i * 10)).ToList();
		IEnumerable<int> found = ids;
		if (body["filters"] is JsonArray f && f[1]!.GetValue<string>() == "Gte")
			found = ids.Where(i => (ulong)i >= f[2]!.GetValue<ulong>());
		if (order == "desc")
			found = found.OrderByDescending(i => i);
		var take = found.Take(body["limit"]!.GetValue<int>()).Select(i => $$"""{"id":{{i}},"title":"doc {{i}}"}""");
		return $$"""{"rows":[{{string.Join(",", take)}}]}""";
	}

	[Test]
	public async Task Numeric_ids_are_sampled_across_the_range_one_probe_at_a_time()
	{
		var fake = new Fake("uint", Numeric);

		var sample = await Target(fake).SampleAsync(10, CancellationToken.None);

		sample.Total.Should().Be(1000);
		sample.Docs.Select(d => d.Title).Should().HaveCount(10);
		var ids = sample.Docs.Select(d => int.Parse(d.Id)).Order().ToList();
		ids.First().Should().Be(1000);
		ids.Last().Should().BeGreaterThan(1800, "the probes run from the lowest id to near the highest, not only the first rows");
		ids.Zip(ids.Skip(1), (a, b) => b - a).Should().OnlyContain(gap => gap >= 50, "the documents are spread out");
		fake.Queries.Count(q => q["filters"] is not null).Should().Be(10);
	}

	[Test]
	public async Task The_same_index_gives_the_same_sample()
	{
		var a = await Target(new Fake("uint", Numeric)).SampleAsync(8, CancellationToken.None);
		var b = await Target(new Fake("uint", Numeric)).SampleAsync(8, CancellationToken.None);

		a.Docs.Select(d => d.Id).Order().Should().Equal(b.Docs.Select(d => d.Id).Order());
	}

	[Test]
	public async Task A_text_id_reads_the_first_rows_by_id_in_one_query_with_the_title_attribute()
	{
		var fake = new Fake("string", _ => """{"rows":[{"id":"a","title":"x"},{"id":"b","title":"y"}]}""");

		var sample = await Target(fake).SampleAsync(2, CancellationToken.None);

		sample.Docs.Select(d => d.Id).Should().Equal("a", "b");
		var query = fake.Queries.Should().ContainSingle().Which;
		query["limit"]!.GetValue<int>().Should().Be(2);
		query["include_attributes"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Contain("title");
	}

	[Test]
	public async Task A_namespace_with_no_more_rows_than_asked_is_read_whole_and_the_target_is_a_sampler()
	{
		var fake = new Fake("uint", _ => """{"rows":[{"id":1,"title":"x"}]}""");
		ISearchTarget target = Target(fake);

		var sample = await ((IDocSample)target).SampleAsync(2000, CancellationToken.None);

		sample.Docs.Should().ContainSingle();
		fake.Queries.Should().ContainSingle("no probing when the namespace holds fewer rows than asked");
	}
}

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;
using Nullean.Judy.Turbopuffer;

namespace Nullean.Judy.Tests;

/// <summary>
/// Trying index settings on a Turbopuffer branch, against a fake server. These pin the requests judy sends and the waiting logic; whether
/// Turbopuffer accepts them and how long a rebuild takes needs a live account (validation/turbopuffer/tune-schema.sh).
/// </summary>
public class TurbopufferSchemaTests
{
	private const string Metadata =
		"""
		{"schema":{"id":{"type":"uint"},"title":{"type":"string","filterable":false,"full_text_search":{"k1":1.2,"b":0.75,"stemming":false,"language":"english"}},"tag":{"type":"string","filterable":true}}}
		""";

	private sealed class Fake(Func<HttpRequestMessage, JsonNode?, (HttpStatusCode, string)> answer) : HttpMessageHandler
	{
		public List<(string Method, string Path, JsonNode? Body)> Calls { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var text = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			var body = text.Length == 0 ? null : JsonNode.Parse(text);
			Calls.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
			var (status, reply) = answer(request, body);
			return new HttpResponseMessage(status) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
		}
	}

	private static TpufTarget Target(Fake fake) =>
		new(
			"t",
			new TpufClient("https://r.turbopuffer.test", "k", handler: fake),
			"docs",
			JsonNode.Parse("""{"rank_by":["title","BM25","{{query}}"]}""")!,
			new DocFields("id", "title", [])
		)
		{ Delay = (_, _) => Task.CompletedTask, SettlePoll = TimeSpan.FromSeconds(5), };

	private static readonly SearchRequest[] Probes = [new("tables", 10, new Dictionary<string, string>())];

	/// <summary>A server where queries on the branch answer with the old ranking for the first <paramref name="oldAnswers"/> polls, then the new one.</summary>
	private static Fake Server(int oldAnswers, Func<HttpRequestMessage, (HttpStatusCode, string)?>? special = null)
	{
		var queries = 0;
		return new Fake((request, _) =>
		{
			if (special?.Invoke(request) is { } over)
				return over;
			var path = request.RequestUri!.AbsolutePath;
			if (path.EndsWith("/metadata", StringComparison.Ordinal))
				return (HttpStatusCode.OK, Metadata);
			if (path.EndsWith("/query", StringComparison.Ordinal))
				return (HttpStatusCode.OK, ++queries <= oldAnswers ? """{"rows":[{"id":1,"$dist":8.6}]}""" : """{"rows":[{"id":2,"$dist":3.5}]}""");
			return (HttpStatusCode.OK, """{"status":"OK"}""");
		});
	}

	[Test]
	public async Task A_branch_is_made_from_the_live_namespace_changed_searched_and_deleted()
	{
		var fake = Server(oldAnswers: 2);

		var branch = await Target(fake).BranchWithAsync(
			new Dictionary<string, string> { ["title.stemming"] = "true" },
			Probes,
			TimeSpan.FromSeconds(60),
			CancellationToken.None
		);
		await branch.DisposeAsync();

		var calls = fake.Calls;
		calls[0].Method.Should().Be("POST");
		calls[0].Path.Should().StartWith("/v2/namespaces/judy-tune-").And.NotContain("docs");
		calls[0].Body!["branch_from_namespace"]!.GetValue<string>().Should().Be("docs");
		var branchNs = calls[0].Path["/v2/namespaces/".Length..];
		var schema = calls.Single(c => c.Path.EndsWith("/schema", StringComparison.Ordinal));
		schema.Path.Should().Be($"/v1/namespaces/{branchNs}/schema");
		schema.Body!.ToJsonString().Should().Be("""{"title":{"type":"string","full_text_search":{"stemming":true}}}""");
		calls.Where(c => c.Path.Contains("/docs", StringComparison.Ordinal) && c.Method != "GET").Should().BeEmpty("the live namespace is never written");
		calls[^1].Method.Should().Be("DELETE");
		calls[^1].Path.Should().Be($"/v2/namespaces/{branchNs}");
		branch.Note.Should().BeNull();
	}

	[Test]
	public async Task Disposing_a_branch_leaves_the_client_usable_for_the_next_branch()
	{
		var fake = Server(oldAnswers: 1);
		var target = Target(fake);
		var settings = new Dictionary<string, string> { ["title.stemming"] = "true" };

		await (await target.BranchWithAsync(settings, Probes, TimeSpan.FromSeconds(60), CancellationToken.None)).DisposeAsync();
		await (await target.BranchWithAsync(settings, Probes, TimeSpan.FromSeconds(60), CancellationToken.None)).DisposeAsync();

		fake.Calls.Count(c => c.Method == "DELETE").Should().Be(2);
	}

	[Test]
	public async Task A_change_that_never_shows_in_the_probe_searches_is_reported_and_not_trusted()
	{
		var fake = Server(oldAnswers: int.MaxValue);

		await using var branch = await Target(fake).BranchWithAsync(
			new Dictionary<string, string> { ["title.k1"] = "0.9" },
			Probes,
			TimeSpan.FromSeconds(30),
			CancellationToken.None
		);

		branch.Note.Should().Contain("no probe search changed within 30s");
	}

	[Test]
	public async Task A_result_that_keeps_changing_is_reported_as_a_partly_rebuilt_index()
	{
		var n = 0;
		var fake = new Fake(
			(request, _) => request.RequestUri!.AbsolutePath.EndsWith("/metadata", StringComparison.Ordinal)
				? (HttpStatusCode.OK, Metadata)
				: request.RequestUri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal)
					? (HttpStatusCode.OK, $$"""{"rows":[{"id":{{++n}},"$dist":1}]}""")
					: (HttpStatusCode.OK, """{"status":"OK"}""")
		);

		await using var branch = await Target(fake).BranchWithAsync(
			new Dictionary<string, string> { ["title.k1"] = "0.9" },
			Probes,
			TimeSpan.FromSeconds(30),
			CancellationToken.None
		);

		branch.Note.Should().Contain("still changing after 30s");
	}

	[Test]
	public async Task The_branch_is_deleted_when_the_schema_change_is_refused()
	{
		var fake = Server(
			0,
			request => request.RequestUri!.AbsolutePath.EndsWith("/schema", StringComparison.Ordinal)
				? (HttpStatusCode.BadRequest, """{"status":"error","error":"invalid schema"}""")
				: null
		);

		var act =
			async () => await Target(fake).BranchWithAsync(
				new Dictionary<string, string> { ["title.k1"] = "0.9" },
				Probes,
				TimeSpan.FromSeconds(30),
				CancellationToken.None
			);

		(await act.Should().ThrowAsync<HttpRequestException>()).WithMessage("*invalid schema*");
		fake.Calls[^1].Method.Should().Be("DELETE");
	}

	[Test]
	public async Task A_failed_delete_names_the_branch_that_is_still_billed()
	{
		var fake = Server(0, request => request.Method == HttpMethod.Delete ? (HttpStatusCode.InternalServerError, """{"error":"boom"}""") : null);
		var branch = await Target(fake).BranchWithAsync(
			new Dictionary<string, string> { ["title.stemming"] = "true" },
			Probes,
			TimeSpan.FromSeconds(30),
			CancellationToken.None
		);

		var act = async () => await branch.DisposeAsync();

		(await act.Should().ThrowAsync<HttpRequestException>()).WithMessage("*judy-tune-*was not deleted and is billed*boom*");
	}

	[Test]
	public async Task Current_settings_read_the_schema_and_say_off_for_a_setting_the_attribute_does_not_use()
	{
		var fake = Server(0);

		var current = await Target(fake).CurrentSettingsAsync(["title.stemming", "title.k1", "tag.filterable", "tag.stemming"], CancellationToken.None);

		current.Should().BeEquivalentTo(new Dictionary<string, string>
		{
			["title.stemming"] = "false",
			["title.k1"] = "1.2",
			["tag.filterable"] = "true",
			["tag.stemming"] = "off"
		});
	}

	[Test]
	public async Task Current_settings_name_an_attribute_that_does_not_exist()
	{
		var act = async () => await Target(Server(0)).CurrentSettingsAsync(["nope.stemming"], CancellationToken.None);

		(await act.Should().ThrowAsync<FormatException>()).WithMessage("*no attribute 'nope'*");
	}

	[Test]
	public async Task Apply_changes_the_live_namespace_with_the_attribute_type_kept_and_filterable_on_the_attribute()
	{
		var fake = Server(0);

		await Target(fake).ApplyAsync(
			new Dictionary<string, string> { ["title.language"] = "french", ["tag.filterable"] = "false", ["title.b"] = "0.5" },
			CancellationToken.None
		);

		var write = fake.Calls.Single(c => c.Method == "POST");
		write.Path.Should().Be("/v1/namespaces/docs/schema");
		write.Body!
			.ToJsonString()
			.Should()
			.Be("""{"title":{"type":"string","full_text_search":{"language":"french","b":0.5}},"tag":{"type":"string","filterable":false}}""");
	}

	[Test]
	[Arguments("8", "8.0", true)]
	[Arguments("True", "true", true)]
	[Arguments("1.2", "0.9", false)]
	[Arguments("english", "french", false)]
	public async Task Setting_values_compare_numbers_as_numbers_and_text_ignoring_case(string a, string b, bool same)
	{
		TpufSchemaSettings.Same(a, b).Should().Be(same);
		await Task.CompletedTask;
	}
}

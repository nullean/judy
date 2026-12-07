using System.Net;
using System.Text;
using AwesomeAssertions;
using Nullean.Judy.Docs;

namespace Nullean.Judy.Tests;

/// <summary>The docs client: what it reads from the real service's shapes, and that it never fails the caller when the service does.</summary>
public class ElasticDocsTests
{
	private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
	{
		public List<string> Seen { get; } = [];
		public List<string> Bodies { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Seen.Add(request.Method + " " + request.RequestUri!.AbsoluteUri);
			Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
			return await answer(request, cancellationToken);
		}
	}

	private static HttpResponseMessage Text(string body, HttpStatusCode status = HttpStatusCode.OK, string type = "application/json") =>
		new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

	private static ElasticDocs Docs(Handler handler, int shortMs = 2000, int askMs = 2000) =>
		new(new HttpClient(handler), new ElasticDocsOptions("https://docs.test/docs", TimeSpan.FromMilliseconds(shortMs), TimeSpan.FromMilliseconds(askMs)));

	private const string Complete = "event: message\ndata: {\"type\":\"search_tool_call\",\"searchQuery\":\"x\"}\n\n" +
		"data: {\"type\":\"message_chunk\",\"content\":\"Use a \"}\n\n" + "data: {\"type\":\"message_chunk\",\"content\":\"multi_match.\"}\n\n" +
		"data: {\"type\":\"message_complete\"}\n\n";

	private sealed class BreakingStream(string head) : Stream
	{
		private int _sent;
		private readonly byte[] _bytes = Encoding.UTF8.GetBytes(head);

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush()
		{ }
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		public override int Read(byte[] buffer, int offset, int count)
		{
			if (_sent >= _bytes.Length)
				throw new IOException("Received chunk header length could not be parsed: ''.");
			var n = Math.Min(count, _bytes.Length - _sent);
			Array.Copy(_bytes, _sent, buffer, offset, n);
			_sent += n;
			return n;
		}
	}

	[Test]
	public async Task An_answer_with_no_text_is_asked_once_more_and_then_reported()
	{
		var calls = 0;
		var handler = new Handler(
			(_, _) => Task.FromResult(Text(++calls == 1 ? "data: {\"type\":\"search_tool_call\"}\n\n" : Complete, type: "text/event-stream"))
		);

		var answer = await Docs(handler).AskAsync("q", CancellationToken.None);

		answer.Value.Should().Be("Use a multi_match.");
		calls.Should().Be(2);

		var empty = new Handler((_, _) => Task.FromResult(Text("data: {\"type\":\"search_tool_call\"}\n\n", type: "text/event-stream")));
		var none = await Docs(empty).AskAsync("q", CancellationToken.None);
		none.Available.Should().BeFalse();
		empty.Seen.Should().HaveCount(2);
	}

	[Test]
	public async Task A_connection_that_breaks_in_the_middle_gives_the_text_so_far_as_a_partial_answer_not_a_crash()
	{
		var handler = new Handler(
			(_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StreamContent(new BreakingStream("data: {\"type\":\"message_chunk\",\"content\":\"Use multi_match\"}\n\n"))
			})
		);

		var answer = await Docs(handler).AskAsync("q", CancellationToken.None);

		answer.Available.Should().BeTrue();
		answer.Value.Should().Be("Use multi_match");
		answer.Partial.Should().BeTrue();
	}

	[Test]
	public async Task Every_call_names_the_tool_because_the_service_refuses_a_request_with_no_user_agent()
	{
		List<string> agents = [];
		var handler = new Handler((r, _) =>
		{
			agents.Add(r.Headers.UserAgent.ToString());
			return Task.FromResult(
				Text(r.Method == HttpMethod.Post ? Complete : "{\"results\":[]}", type: r.Method == HttpMethod.Post ? "text/event-stream" : "application/json")
			);
		});
		var docs = Docs(handler);

		await docs.AskAsync("q", CancellationToken.None);
		await docs.SearchAsync("q", 3, CancellationToken.None);
		await docs.ReadAsync("/docs/x", CancellationToken.None);

		agents.Should().HaveCount(3).And.OnlyContain(a => a == "judy");
	}

	[Test]
	public async Task The_answer_is_the_chunks_up_to_the_terminal_event()
	{
		var handler = new Handler((_, _) => Task.FromResult(Text(Complete, type: "text/event-stream")));

		var answer = await Docs(handler).AskAsync("How do I search two fields?", CancellationToken.None);

		answer.Available.Should().BeTrue();
		answer.Value.Should().Be("Use a multi_match.");
		answer.Partial.Should().BeFalse();
		handler.Seen.Single().Should().Be("POST https://docs.test/docs/_api/v1/ask-ai/stream");
		handler.Bodies.Single().Should().Contain("How do I search two fields?").And.Contain("conversationId");
	}

	[Test]
	public async Task A_stream_that_ends_in_the_middle_gives_the_text_so_far_marked_partial()
	{
		var cut =
			"data: {\"type\":\"message_chunk\",\"content\":\"Half an \"}\n\ndata: {\"type\":\"message_chunk\",\"content\":\"answer\"}\n\ndata: {\"type\":\"mess";
		var handler = new Handler((_, _) => Task.FromResult(Text(cut, type: "text/event-stream")));

		var answer = await Docs(handler).AskAsync("q", CancellationToken.None);

		answer.Value.Should().Be("Half an answer");
		answer.Partial.Should().BeTrue();
	}

	[Test]
	public async Task The_last_event_is_read_when_no_blank_line_follows_it()
	{
		// the elastic/cli client drops this event: its buffer is never flushed
		var body = "data: {\"type\":\"message_chunk\",\"content\":\"All of it\"}\n\ndata: {\"type\":\"message_complete\"}";
		var read = await AskEvents.ReadAsync(new StringReader(body), CancellationToken.None);
		var last = await AskEvents.ReadAsync(new StringReader("data: {\"type\":\"message_chunk\",\"content\":\"Tail\"}"), CancellationToken.None);

		read.Text.Should().Be("All of it");
		read.Complete.Should().BeTrue("the final event has no blank line after it, and still counts");
		last.Text.Should().Be("Tail", "a chunk at the very end of the stream is kept");
		last.Complete.Should().BeFalse();
	}

	[Test]
	public async Task A_line_that_is_not_json_and_an_unknown_event_are_skipped()
	{
		var body = "data: not json\n\ndata: {\"type\":\"surprise\"}\n\ndata: {\"type\":\"message_chunk\",\"content\":\"ok\"}\n\nevent: done\ndata: {}\n\n";

		var result = await AskEvents.ReadAsync(new StringReader(body), CancellationToken.None);

		result.Text.Should().Be("ok");
		result.Complete.Should().BeTrue("an event named done ends the stream");
	}

	[Test]
	[Arguments(500)]
	[Arguments(404)]
	[Arguments(429)]
	public async Task A_service_that_answers_with_an_error_is_a_result_not_a_crash(int status)
	{
		var handler = new Handler((_, _) => Task.FromResult(Text("nope", (HttpStatusCode)status)));
		var docs = Docs(handler);

		var ask = await docs.AskAsync("q", CancellationToken.None);
		var search = await docs.SearchAsync("q", 3, CancellationToken.None);
		var read = await docs.ReadAsync("/docs/x", CancellationToken.None);

		ask.Available.Should().BeFalse();
		ask.Unavailable.Should().Contain(status.ToString());
		search.Available.Should().BeFalse();
		read.Available.Should().BeFalse();
	}

	[Test]
	public async Task A_service_that_is_too_slow_is_unavailable_and_the_caller_is_not_cancelled()
	{
		var handler = new Handler(async (_, ct) =>
		{
			await Task.Delay(TimeSpan.FromSeconds(10), ct);
			return Text("late");
		});

		var answer = await Docs(handler, shortMs: 100, askMs: 100).AskAsync("q", CancellationToken.None);
		var search = await Docs(handler, shortMs: 100, askMs: 100).SearchAsync("q", 3, CancellationToken.None);

		answer.Unavailable.Should().Contain("too long");
		search.Unavailable.Should().Contain("too long");
	}

	[Test]
	public async Task A_dropped_connection_is_tried_once_more_and_then_reported()
	{
		var calls = 0;
		var flaky = new Handler((_, _) =>
		{
			calls++;
			return calls == 1 ? throw new HttpRequestException("reset") : Task.FromResult(Text(Complete, type: "text/event-stream"));
		});
		var dead = new Handler((_, _) => throw new HttpRequestException("no route"));

		var recovered = await Docs(flaky).AskAsync("q", CancellationToken.None);
		var down = await Docs(dead).AskAsync("q", CancellationToken.None);

		recovered.Value.Should().Be("Use a multi_match.");
		calls.Should().Be(2);
		down.Available.Should().BeFalse();
		dead.Seen.Should().HaveCount(2, "one try and one retry, no more");
	}

	[Test]
	public async Task A_question_over_the_limit_is_not_sent()
	{
		var handler = new Handler((_, _) => Task.FromResult(Text(Complete, type: "text/event-stream")));

		var answer = await Docs(handler).AskAsync(new string('a', ElasticDocs.MaxQuestionLength + 1), CancellationToken.None);

		answer.Available.Should().BeFalse();
		handler.Seen.Should().BeEmpty();
	}

	[Test]
	public async Task A_caller_that_cancels_is_not_told_the_service_was_down()
	{
		using var cts = new CancellationTokenSource();
		var handler = new Handler(async (_, ct) =>
		{
			await cts.CancelAsync();
			await Task.Delay(TimeSpan.FromSeconds(5), ct);
			return Text("x");
		});

		var act = async () => await Docs(handler).AskAsync("q", cts.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
	}

	[Test]
	public async Task A_search_reads_the_pages_and_asks_for_relevance()
	{
		var handler = new Handler(
			(_, _) => Task.FromResult(
				Text("""{"results":[{"url":"/docs/a","title":"A","description":"about a","score":1},{"title":"no url"}],"totalResults":2}""")
			)
		);

		var search = await Docs(handler).SearchAsync("multi match", 3, CancellationToken.None);

		search.Value.Should().BeEquivalentTo([new DocsPage("/docs/a", "A", "about a")]);
		handler.Seen.Single().Should().Be("GET https://docs.test/docs/_api/v1/search?q=multi%20match&page=1&size=3&sort=relevance");
	}

	[Test]
	public async Task A_search_result_has_its_highlight_marks_and_entities_removed()
	{
		var handler = new Handler(
			(_, _) => Task.FromResult(
				Text("""{"results":[{"url":"/docs/a","title":"A <mark>box</mark>","description":"the <mark>multi_match</mark> query &quot;x&quot;"}]}""")
			)
		);

		var search = await Docs(handler).SearchAsync("q", 1, CancellationToken.None);

		search.Value!.Single().Should().Be(new DocsPage("/docs/a", "A box", "the multi_match query \"x\""));
	}

	[Test]
	[Arguments("/docs/reference/x", "https://www.elastic.co/docs/reference/x.md")]
	[Arguments("/docs/reference/x.md", "https://www.elastic.co/docs/reference/x.md")]
	[Arguments("https://www.elastic.co/docs/a", "https://www.elastic.co/docs/a.md")]
	[Arguments("/reference/x", "https://docs.test/docs/reference/x.md")]
	public async Task A_page_is_read_as_markdown_from_a_path_or_a_url(string path, string expected)
	{
		var handler = new Handler((_, _) => Task.FromResult(Text("# Title", type: "text/markdown")));

		var read = await Docs(handler).ReadAsync(path, CancellationToken.None);

		read.Value.Should().Be("# Title");
		handler.Seen.Single().Should().Be("GET " + expected);
	}
}

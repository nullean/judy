using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Docs;

/// <summary>How long each kind of call may take, and where the docs are.</summary>
/// <param name="BaseUrl">The docs site, without a trailing slash.</param>
/// <param name="ShortTimeout">The most a search or a page read may take.</param>
/// <param name="AskTimeout">The most a question to the assistant may take, from the request to the last byte.</param>
public sealed record ElasticDocsOptions(string BaseUrl, TimeSpan ShortTimeout, TimeSpan AskTimeout)
{
	/// <summary>The public docs, with 10 seconds for a search or a read and 45 for a question.</summary>
	public static ElasticDocsOptions Default { get; } = new("https://www.elastic.co/docs", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(45));
}

/// <summary>
/// <see cref="IElasticDocs"/> over HTTP. Every call has a timeout and returns a <see cref="DocsOutcome{T}"/>; a connection error is retried
/// once, anything else is not. The questions are public text, so nothing here reads the project.
/// </summary>
public sealed partial class ElasticDocs(HttpClient http, ElasticDocsOptions? options = null) : IElasticDocs
{
	private readonly ElasticDocsOptions _options = options ?? ElasticDocsOptions.Default;
	private readonly HttpClient _http = WithUserAgent(http);

	/// <summary>
	/// The docs service answers 403 to a request with no User-Agent (seen on 2026-12-07), so the client names itself. It sends the name of the
	/// tool and nothing about the person or the project.
	/// </summary>
	private static HttpClient WithUserAgent(HttpClient client)
	{
		if (client.DefaultRequestHeaders.UserAgent.Count == 0)
			client.DefaultRequestHeaders.UserAgent.ParseAdd("judy");
		return client;
	}

	/// <summary>The longest question the assistant is sent.</summary>
	public const int MaxQuestionLength = 600;

	/// <inheritdoc />
	public async Task<DocsOutcome<IReadOnlyList<DocsPage>>> SearchAsync(string query, int size, CancellationToken cancellationToken)
	{
		var url = $"{_options.BaseUrl}/_api/v1/search?q={Uri.EscapeDataString(query)}&page=1&size={size}&sort=relevance";
		var body = await GetAsync(url, "docs search", cancellationToken).ConfigureAwait(false);
		if (!body.Available)
			return DocsOutcome.Down<IReadOnlyList<DocsPage>>(body.Unavailable!);
		try
		{
			var pages = (JsonNode.Parse(body.Value!)?["results"] as JsonArray ?? [])
				.OfType<JsonObject>()
				.Select(
					r => new DocsPage(
						r["url"]?.GetValue<string>() ?? "",
						Clean(r["title"]?.GetValue<string>() ?? ""),
						Clean(r["description"]?.GetValue<string>() ?? "")
					)
				)
				.Where(p => p.Url.Length > 0)
				.ToList();
			return DocsOutcome.Ok<IReadOnlyList<DocsPage>>(pages);
		}
		catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
		{
			return DocsOutcome.Down<IReadOnlyList<DocsPage>>("docs search answered with something that is not JSON");
		}
	}

	/// <summary>The search marks hits with <c>&lt;mark&gt;</c> and escapes entities; a person and a model want the plain text.</summary>
	private static string Clean(string text) => WebUtility.HtmlDecode(Tags().Replace(text, "")).Trim();

	[System.Text.RegularExpressions.GeneratedRegex("<[^>]+>")]
	private static partial System.Text.RegularExpressions.Regex Tags();

	/// <inheritdoc />
	public async Task<DocsOutcome<string>> ReadAsync(string path, CancellationToken cancellationToken)
	{
		var trimmed = path.EndsWith(".md", StringComparison.Ordinal) ? path[..^3] : path;
		var url = trimmed.StartsWith("https://", StringComparison.Ordinal)
			? trimmed
			: trimmed.StartsWith("/docs", StringComparison.Ordinal) ? "https://www.elastic.co" + trimmed : $"{_options.BaseUrl}/{trimmed.TrimStart('/')}";
		return await GetAsync(url + ".md", "docs page", cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<DocsOutcome<string>> AskAsync(string question, CancellationToken cancellationToken)
	{
		if (question.Length > MaxQuestionLength)
			return DocsOutcome.Down<string>($"the question is longer than {MaxQuestionLength} characters, so it was not sent");
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(_options.AskTimeout);
		var partial = new StringBuilder();
		try
		{
			for (var attempt = 0; ; attempt++)
			{
				try
				{
					using var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.BaseUrl}/_api/v1/ask-ai/stream")
					{
						Content = new StringContent(
							new JsonObject { ["message"] = question, ["conversationId"] = Guid.NewGuid().ToString() }.ToJsonString(),
							Encoding.UTF8,
							"application/json"
						),
					};
					request.Headers.Accept.ParseAdd("text/event-stream");
					using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
					if (!response.IsSuccessStatusCode)
						return DocsOutcome.Down<string>($"the docs assistant answered {(int)response.StatusCode}");
					await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
					using var reader = new StreamReader(stream, Encoding.UTF8);
					var result = await AskEvents.ReadAsync(reader, timeout.Token).ConfigureAwait(false);
					// the assistant sometimes ends the stream after its search with no text (seen on 2026-12-07, for a question that it answers on the next try)
					if (result.Text.Length == 0 && attempt == 0)
						continue;
					if (result.Text.Length == 0)
						return DocsOutcome.Down<string>("the docs assistant sent no answer");
					return DocsOutcome.Ok<string>(result.Text, !result.Complete);
				}
				catch (HttpRequestException e) when (attempt == 0 && e.StatusCode is null)
				{
					// one retry for a dropped connection
				}
			}
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return DocsOutcome.Down<string>("the docs assistant took too long");
		}
		catch (HttpRequestException e)
		{
			return DocsOutcome.Down<string>("the docs assistant could not be reached: " + e.Message);
		}
	}

	private async Task<DocsOutcome<string>> GetAsync(string url, string what, CancellationToken cancellationToken)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(_options.ShortTimeout);
		try
		{
			for (var attempt = 0; ; attempt++)
			{
				try
				{
					using var response = await _http.GetAsync(url, timeout.Token).ConfigureAwait(false);
					if (response.StatusCode == HttpStatusCode.NotFound)
						return DocsOutcome.Down<string>($"{what} not found ({url})");
					if (!response.IsSuccessStatusCode)
						return DocsOutcome.Down<string>($"{what} answered {(int)response.StatusCode}");
					return DocsOutcome.Ok<string>(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
				}
				catch (HttpRequestException e) when (attempt == 0 && e.StatusCode is null)
				{
					// one retry for a dropped connection
				}
			}
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return DocsOutcome.Down<string>($"{what} took too long");
		}
		catch (HttpRequestException e)
		{
			return DocsOutcome.Down<string>($"{what} could not be reached: {e.Message}");
		}
	}
}

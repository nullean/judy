using System.Text;
using System.Text.Json.Nodes;
using Nullean.Judy.Running;

namespace Nullean.Judy.Targets;

/// <summary>Configuration of a black-box HTTP search endpoint.</summary>
/// <param name="Url">The URL, with <c>{{query}}</c>, <c>{{size}}</c> and <c>{{params.x}}</c> placeholders; values are URL-escaped.</param>
/// <param name="Method">GET or POST.</param>
/// <param name="Headers">Extra request headers; values must already be resolved.</param>
/// <param name="Body">A JSON body template for POST requests.</param>
/// <param name="HitsPath">The dotted path of the array of results in the response.</param>
/// <param name="Fields">Where to find the id, title and text in each result.</param>
/// <param name="ScorePath">The field holding a score, if there is one.</param>
public sealed record HttpTargetOptions(
	string Url,
	string Method,
	IReadOnlyDictionary<string, string> Headers,
	JsonNode? Body,
	string HitsPath,
	DocFields Fields,
	string? ScorePath = null
);

/// <summary>
/// A search endpoint judy knows nothing about but its URL and the shape of its answer. judy cannot see the search request
/// the system builds behind it, so results carry no request hash.
/// </summary>
public sealed class HttpTarget(string name, HttpTargetOptions options, HttpClient client) : ISearchTarget
{
	/// <inheritdoc />
	public string Name { get; } = name;

	/// <inheritdoc />
	public async Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
	{
		var url = JsonTemplate.RenderText(options.Url, request, Uri.EscapeDataString);
		using var message = new HttpRequestMessage(new HttpMethod(options.Method), url);
		foreach (var (key, value) in options.Headers)
			message.Headers.TryAddWithoutValidation(key, value);
		if (options.Body is { } body)
			message.Content = new StringContent(JsonTemplate.Render(body, request).ToJsonString(), Encoding.UTF8, "application/json");

		using var response = await client.SendAsync(message, cancellationToken).ConfigureAwait(false);
		var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
			throw new HttpRequestException($"{options.Method} {Redact(url)} returned {(int)response.StatusCode}: {Truncate(text)}");

		var root = JsonNode.Parse(text);
		if (JsonHits.Path(root, options.HitsPath) is not JsonArray results)
			throw new FormatException($"The response has no array at '{options.HitsPath}'.");
		var hits = new List<Hit>();
		foreach (var item in results)
		{
			double? score = options.ScorePath is null
				? null
				: JsonHits.Scalar(JsonHits.Path(item, options.ScorePath)) is { } s && double.TryParse(
					s,
					System.Globalization.CultureInfo.InvariantCulture,
					out var d
				) ? d : null;
			if (options.Fields.ToHit(item, score) is { } hit)
				hits.Add(hit);
		}

		return new SearchOutcome(hits, null);
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync()
	{
		client.Dispose();
		return ValueTask.CompletedTask;
	}

	private static string Truncate(string text) => text.Length <= 300 ? text : text[..300] + "...";

	// the query string can hold tokens; show the endpoint only
	private static string Redact(string url) => url.Contains('?', StringComparison.Ordinal) ? url[..url.IndexOf('?', StringComparison.Ordinal)] + "?..." : url;
}

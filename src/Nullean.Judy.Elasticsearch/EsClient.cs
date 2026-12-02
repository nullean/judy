using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Elasticsearch;

/// <summary>A minimal Elasticsearch HTTP client: JSON in, JSON out, errors that say what Elasticsearch said.</summary>
public sealed class EsClient(HttpClient http, string baseUrl, string? apiKey, string? username, string? password) : IDisposable
{
	private readonly string _baseUrl = baseUrl.TrimEnd('/');

	/// <summary>The cluster URL, without a trailing slash.</summary>
	public string BaseUrl => _baseUrl;

	/// <summary>Sends a POST with a JSON body and returns the parsed JSON response.</summary>
	/// <exception cref="HttpRequestException">The cluster answered with an error; the message has Elasticsearch's reason.</exception>
	public async Task<JsonNode> PostAsync(string path, JsonNode body, CancellationToken cancellationToken)
	{
		var text = await PostTextAsync(path, body, cancellationToken).ConfigureAwait(false);
		return JsonNode.Parse(text) ?? throw new HttpRequestException($"POST {path} returned an empty body.");
	}

	/// <summary>Sends a GET and returns the parsed JSON response.</summary>
	/// <exception cref="HttpRequestException">The cluster answered with an error; the message has Elasticsearch's reason.</exception>
	public async Task<JsonNode> GetAsync(string path, CancellationToken cancellationToken)
	{
		using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
		var text = await SendAsync(request, path, cancellationToken).ConfigureAwait(false);
		return JsonNode.Parse(text) ?? throw new HttpRequestException($"GET {path} returned an empty body.");
	}

	/// <summary>Sends a POST with a JSON body and returns the response text.</summary>
	public async Task<string> PostTextAsync(string path, JsonNode body, CancellationToken cancellationToken)
	{
		using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path)
		{
			Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
		};
		return await SendAsync(request, path, cancellationToken).ConfigureAwait(false);
	}

	private async Task<string> SendAsync(HttpRequestMessage request, string path, CancellationToken cancellationToken)
	{
		if (apiKey is not null)
			request.Headers.Authorization = new AuthenticationHeaderValue("ApiKey", apiKey);
		else if (username is not null)
			request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

		using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
		var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
			throw new HttpRequestException($"{request.Method.Method} {path} returned {(int)response.StatusCode}: {Reason(text)}");
		return text;
	}

	/// <summary>Elasticsearch's own explanation from an error body, or the start of the body.</summary>
	private static string Reason(string body)
	{
		try
		{
			var error = JsonNode.Parse(body)?["error"];
			if (error is JsonValue v && v.TryGetValue<string>(out var plain))
				return plain;
			var root = error?["root_cause"]?[0]?["reason"]?.GetValue<string>() ?? error?["reason"]?.GetValue<string>();
			var type = error?["type"]?.GetValue<string>();
			if (root is not null)
				return type is null ? root : $"{type}: {root}";
		}
		catch (System.Text.Json.JsonException)
		{
			// not JSON: fall through to the raw text
		}

		return body.Length <= 400 ? body : body[..400] + "...";
	}

	/// <inheritdoc />
	public void Dispose() => http.Dispose();
}

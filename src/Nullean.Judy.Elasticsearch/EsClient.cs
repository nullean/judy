using System.Text.Json.Nodes;
using Elastic.Transport;
using Elastic.Transport.Products.Elasticsearch;
using HttpMethod = Elastic.Transport.HttpMethod;

namespace Nullean.Judy.Elasticsearch;

/// <summary>
/// A minimal Elasticsearch client on Elastic.Transport: JSON in, JSON out, errors that say what Elasticsearch said. The transport
/// does the connection handling, authentication and diagnostics; the bodies stay text, so nothing here needs a serializer.
/// </summary>
public sealed class EsClient : IDisposable
{
	private readonly string _baseUrl;
	private readonly DistributedTransport _transport;

	/// <summary>Creates a client for one cluster.</summary>
	/// <param name="baseUrl">The cluster URL.</param>
	/// <param name="apiKey">An API key, or null.</param>
	/// <param name="username">A user name for basic authentication, or null.</param>
	/// <param name="password">The password for <paramref name="username"/>.</param>
	/// <param name="timeout">How long a request may take. Defaults to 60 seconds.</param>
	/// <param name="handler">A replacement HTTP handler, for tests.</param>
	public EsClient(string baseUrl, string? apiKey, string? username, string? password, TimeSpan? timeout = null, HttpMessageHandler? handler = null)
	{
		_baseUrl = baseUrl.TrimEnd('/');
		IRequestInvoker invoker = handler is null ? new HttpRequestInvoker() : new HttpRequestInvoker((_, _) => handler);
		var configuration = new TransportConfigurationDescriptor(
			new SingleNodePool(new Uri(_baseUrl + "/")),
			invoker,
			null,
			new ElasticsearchProductRegistration(typeof(EsClient))
		).RequestTimeout(timeout ?? TimeSpan.FromSeconds(60)).EnableHttpCompression(false);
		if (apiKey is not null)
			configuration = configuration.Authentication(new ApiKey(apiKey));
		else if (username is not null)
			configuration = configuration.Authentication(new BasicAuthentication(username, password ?? ""));
		_transport = new DistributedTransport(configuration);
	}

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
		var text = await SendAsync(HttpMethod.GET, path, null, null, cancellationToken).ConfigureAwait(false);
		return JsonNode.Parse(text) ?? throw new HttpRequestException($"GET {path} returned an empty body.");
	}

	/// <summary>Sends a POST with a JSON body and returns the response text.</summary>
	/// <param name="path">The path and query.</param>
	/// <param name="body">The JSON body.</param>
	/// <param name="cancellationToken">Cancels the request.</param>
	/// <param name="accept">The media type to ask for when it is not JSON, such as <c>text/event-stream</c>. The transport otherwise drops a body of another type.</param>
	public Task<string> PostTextAsync(string path, JsonNode body, CancellationToken cancellationToken, string? accept = null) =>
		SendAsync(HttpMethod.POST, path, body.ToJsonString(), null, cancellationToken, accept);

	/// <summary>Sends a POST with no body, as <c>_refresh</c> wants.</summary>
	public async Task PostEmptyAsync(string path, CancellationToken cancellationToken) =>
		await SendAsync(HttpMethod.POST, path, null, null, cancellationToken).ConfigureAwait(false);

	/// <summary>Sends a PUT with a JSON body and returns the parsed JSON response.</summary>
	public async Task<JsonNode> PutAsync(string path, JsonNode body, CancellationToken cancellationToken)
	{
		var text = await SendAsync(HttpMethod.PUT, path, body.ToJsonString(), null, cancellationToken).ConfigureAwait(false);
		return JsonNode.Parse(text) ?? throw new HttpRequestException($"PUT {path} returned an empty body.");
	}

	/// <summary>Sends a newline-delimited JSON body, as the bulk API wants, and returns the parsed response.</summary>
	public async Task<JsonNode> PostNdjsonAsync(string path, string ndjson, CancellationToken cancellationToken)
	{
		var text = await SendAsync(HttpMethod.POST, path, ndjson, "application/x-ndjson", cancellationToken).ConfigureAwait(false);
		return JsonNode.Parse(text) ?? throw new HttpRequestException($"POST {path} returned an empty body.");
	}

	/// <summary>Sends a DELETE.</summary>
	public async Task DeleteAsync(string path, CancellationToken cancellationToken) =>
		await SendAsync(HttpMethod.DELETE, path, null, null, cancellationToken).ConfigureAwait(false);

	/// <summary>Whether a resource exists (a HEAD request answers 200), as opposed to a 404.</summary>
	/// <exception cref="HttpRequestException">The cluster answered with anything but 200 or 404.</exception>
	public async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken)
	{
		var response = await _transport.RequestAsync<StringResponse>(
			new EndpointPath(HttpMethod.HEAD, path),
			null,
			null,
			null,
			cancellationToken
		).ConfigureAwait(false);
		return response.ApiCallDetails.HttpStatusCode switch
		{
			200 => true,
			404 => false,
			_ => throw Failure(HttpMethod.HEAD, path, response),
		};
	}

	private async Task<string> SendAsync(
		HttpMethod method,
		string path,
		string? body,
		string? contentType,
		CancellationToken cancellationToken,
		string? accept = null
	)
	{
		var configuration = contentType is null && accept is null
			? null
			: new RequestConfiguration
			{
				ContentType = contentType ?? "application/json",
				Accept = accept ?? "application/json",
				EnableHttpCompression = contentType is not null,
			};
		var response = await _transport.RequestAsync<StringResponse>(
			new EndpointPath(method, path),
			body is null ? null : PostData.String(body),
			null,
			configuration,
			cancellationToken
		).ConfigureAwait(false);
		if (!response.ApiCallDetails.HasSuccessfulStatusCode)
			throw Failure(method, path, response);
		return response.Body;
	}

	private static HttpRequestException Failure(HttpMethod method, string path, StringResponse response)
	{
		var details = response.ApiCallDetails;
		if (details.HttpStatusCode is not { } status)
			return new HttpRequestException(
				$"{method} {path} could not reach the cluster: {details.OriginalException?.Message ?? "no response"}",
				details.OriginalException
			);
		return new HttpRequestException($"{method} {path} returned {status}: {Reason(response.Body)}");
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
	public void Dispose()
	{
		// the transport owns the HttpClient it created and has no Dispose of its own in this version
	}
}

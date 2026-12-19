using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Turbopuffer;

/// <summary>
/// A minimal Turbopuffer client on <see cref="HttpClient"/>: JSON in, JSON out, errors that say what Turbopuffer said. The API key goes
/// in the <c>Authorization</c> header and never in a message.
/// </summary>
public sealed class TpufClient : IDisposable
{
	private readonly HttpClient _http;
	private readonly string _apiKey;

	/// <summary>Creates a client for one region.</summary>
	/// <param name="baseUrl">The API host, such as <c>https://gcp-us-central1.turbopuffer.com</c>; see <see cref="BaseUrlFor"/>.</param>
	/// <param name="apiKey">The API key.</param>
	/// <param name="timeout">How long a request may take. Defaults to 60 seconds.</param>
	/// <param name="handler">A replacement HTTP handler, for tests.</param>
	public TpufClient(string baseUrl, string apiKey, TimeSpan? timeout = null, HttpMessageHandler? handler = null)
	{
		BaseUrl = baseUrl.TrimEnd('/');
		_apiKey = apiKey;
		_http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
		_http.Timeout = timeout ?? TimeSpan.FromSeconds(60);
	}

	/// <summary>The API host, without a trailing slash.</summary>
	public string BaseUrl { get; }

	/// <summary>The API host of a region.</summary>
	public static string BaseUrlFor(string region) => $"https://{region}.turbopuffer.com";

	/// <summary>Runs a query: <c>POST /v2/namespaces/{ns}/query</c>.</summary>
	/// <exception cref="HttpRequestException">Turbopuffer answered with an error; the message has its reason.</exception>
	public Task<JsonNode> QueryAsync(string ns, JsonNode body, CancellationToken cancellationToken) =>
		SendJsonAsync(HttpMethod.Post, $"/v2/namespaces/{Escape(ns)}/query", body, cancellationToken);

	/// <summary>Asks for the plan of a query: <c>POST /v2/namespaces/{ns}/explain_query</c>. The answer is text.</summary>
	/// <exception cref="HttpRequestException">Turbopuffer answered with an error, or the endpoint is not there.</exception>
	public async Task<string> ExplainQueryAsync(string ns, JsonNode body, CancellationToken cancellationToken)
	{
		var response = await SendJsonAsync(HttpMethod.Post, $"/v2/namespaces/{Escape(ns)}/explain_query", body, cancellationToken).ConfigureAwait(false);
		return response["plan_text"]?.GetValue<string>() ?? throw new HttpRequestException("explain_query answered with no plan_text.");
	}

	/// <summary>Reads the namespace metadata, which holds the schema: <c>GET /v1/namespaces/{ns}/metadata</c>.</summary>
	/// <exception cref="HttpRequestException">Turbopuffer answered with an error.</exception>
	public Task<JsonNode> MetadataAsync(string ns, CancellationToken cancellationToken) =>
		SendJsonAsync(HttpMethod.Get, $"/v1/namespaces/{Escape(ns)}/metadata", null, cancellationToken);

	/// <summary>Writes rows or a schema: <c>POST /v2/namespaces/{ns}</c>.</summary>
	/// <exception cref="HttpRequestException">Turbopuffer answered with an error; the message has its reason.</exception>
	public Task<JsonNode> WriteAsync(string ns, JsonNode body, CancellationToken cancellationToken) =>
		SendJsonAsync(HttpMethod.Post, $"/v2/namespaces/{Escape(ns)}", body, cancellationToken, allowEmpty: true);

	/// <summary>Makes an instant copy-on-write clone of a namespace: <c>POST /v2/namespaces/{ns}</c> with <c>branch_from_namespace</c>.</summary>
	/// <exception cref="HttpRequestException">Turbopuffer answered with an error; the message has its reason.</exception>
	public Task<JsonNode> BranchAsync(string source, string ns, CancellationToken cancellationToken) =>
		SendJsonAsync(
			HttpMethod.Post,
			$"/v2/namespaces/{Escape(ns)}",
			new JsonObject { ["branch_from_namespace"] = source },
			cancellationToken,
			allowEmpty: true
		);

	/// <summary>Changes the schema: <c>POST /v1/namespaces/{ns}/schema</c>. Full-text settings rebuild the index in the background.</summary>
	/// <exception cref="HttpRequestException">Turbopuffer answered with an error; the message has its reason.</exception>
	public Task<JsonNode> SchemaAsync(string ns, JsonNode schema, CancellationToken cancellationToken) =>
		SendJsonAsync(HttpMethod.Post, $"/v1/namespaces/{Escape(ns)}/schema", schema, cancellationToken);

	/// <summary>Measures ANN recall on a sample of stored vectors: <c>POST /v1/namespaces/{ns}/_debug/recall</c>.</summary>
	/// <exception cref="HttpRequestException">Turbopuffer answered with an error; the message has its reason.</exception>
	public Task<JsonNode> RecallAsync(string ns, JsonNode body, CancellationToken cancellationToken) =>
		SendJsonAsync(HttpMethod.Post, $"/v1/namespaces/{Escape(ns)}/_debug/recall", body, cancellationToken);

	/// <summary>Deletes a namespace and everything in it: <c>DELETE /v2/namespaces/{ns}</c>.</summary>
	/// <exception cref="HttpRequestException">Turbopuffer answered with an error; the message has its reason.</exception>
	public async Task DeleteNamespaceAsync(string ns, CancellationToken cancellationToken) =>
		await SendJsonAsync(HttpMethod.Delete, $"/v2/namespaces/{Escape(ns)}", null, cancellationToken, allowEmpty: true).ConfigureAwait(false);

	/// <summary>Whether the namespace exists: its metadata answers, or answers 404.</summary>
	/// <exception cref="HttpRequestException">Turbopuffer answered with anything but success or 404.</exception>
	public async Task<bool> ExistsAsync(string ns, CancellationToken cancellationToken)
	{
		try
		{
			await MetadataAsync(ns, cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
		{
			return false;
		}
	}

	private async Task<JsonNode> SendJsonAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken, bool allowEmpty = false)
	{
		using var message = new HttpRequestMessage(method, BaseUrl + path);
		message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _apiKey);
		message.Headers.TryAddWithoutValidation("Accept", "application/json");
		if (body is not null)
			message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

		HttpResponseMessage response;
		try
		{
			response = await _http.SendAsync(message, cancellationToken).ConfigureAwait(false);
		}
		catch (HttpRequestException e)
		{
			throw new HttpRequestException($"{method} {path} could not reach Turbopuffer: {e.Message}", e);
		}

		using (response)
		{
			var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
				throw new HttpRequestException($"{method} {path} returned {(int)response.StatusCode}: {Reason(text)}", null, response.StatusCode);
			if (allowEmpty && string.IsNullOrWhiteSpace(text))
				return new JsonObject();
			return JsonNode.Parse(text) ?? throw new HttpRequestException($"{method} {path} returned an empty body.");
		}
	}

	private static string Escape(string ns) => Uri.EscapeDataString(ns);

	/// <summary>Turbopuffer's own explanation from an error body (<c>{"status":"error","error":"..."}</c>), or the start of the body.</summary>
	internal static string Reason(string body)
	{
		try
		{
			if (JsonNode.Parse(body)?["error"] is JsonValue v && v.TryGetValue<string>(out var message))
				return message;
		}
		catch (JsonException)
		{
			// not JSON: fall through to the raw text
		}

		return body.Length <= 400 ? body : body[..400] + "...";
	}

	/// <inheritdoc />
	public void Dispose() => _http.Dispose();
}

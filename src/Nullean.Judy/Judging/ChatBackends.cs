using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Judging;

/// <summary>Shared plumbing for the HTTP chat backends: POST JSON, retry the transient failures, never echo credentials.</summary>
public static class ChatHttp
{
	/// <summary>Posts <paramref name="body"/> and returns the response text. 429 and 5xx are retried with backoff, honouring Retry-After.</summary>
	/// <exception cref="HttpRequestException">The request failed; the message has the status and the start of the body, never a header.</exception>
	public static async Task<string> PostAsync(
		HttpClient client,
		string url,
		IReadOnlyDictionary<string, string> headers,
		JsonNode body,
		CancellationToken cancellationToken,
		int attempts = 4,
		TimeSpan? baseDelay = null
	)
	{
		var delay = baseDelay ?? TimeSpan.FromSeconds(1);
		for (var attempt = 1; ; attempt++)
		{
			using var message = new HttpRequestMessage(HttpMethod.Post, url)
			{
				Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
			};
			foreach (var (key, value) in headers)
				message.Headers.TryAddWithoutValidation(key, value);
			using var response = await client.SendAsync(message, cancellationToken).ConfigureAwait(false);
			var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
			if (response.IsSuccessStatusCode)
				return text;
			var status = (int)response.StatusCode;
			if ((status == 429 || status >= 500) && attempt < attempts)
			{
				var wait = response.Headers.RetryAfter?.Delta ?? delay;
				await Task.Delay(wait > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : wait, cancellationToken).ConfigureAwait(false);
				delay *= 2;
				continue;
			}

			throw new HttpRequestException(
				$"POST {new Uri(url).GetLeftPart(UriPartial.Path)} returned {status}: {(text.Length <= 400 ? text : text[..400] + "...")}"
			);
		}
	}
}

/// <summary>The Anthropic Messages API, called directly over HTTP.</summary>
public sealed class AnthropicChat(
	HttpClient client,
	string apiKey,
	string model,
	string baseUrl = "https://api.anthropic.com",
	string? effort = null,
	int maxTokens = 2048,
	TimeSpan? retryDelay = null
) : IChatClient
{
	/// <inheritdoc />
	public string Model { get; } = model;

	/// <inheritdoc />
	public async Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
	{
		// No temperature: current Claude models reject non-default sampling parameters.
		var body = new JsonObject
		{
			["model"] = Model,
			["max_tokens"] = maxTokens,
			["system"] = system,
			["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = user }),
		};
		if (effort is not null)
			body["output_config"] = new JsonObject { ["effort"] = effort };

		var text = await ChatHttp.PostAsync(
			client,
			baseUrl.TrimEnd('/') + "/v1/messages",
			new Dictionary<string, string> { ["x-api-key"] = apiKey, ["anthropic-version"] = "2023-06-01" },
			body,
			cancellationToken,
			baseDelay: retryDelay
		).ConfigureAwait(false);

		return ReadAnswer(text);
	}

	/// <summary>Reads a Messages API response: the text blocks, after checking the stop reason.</summary>
	public static string ReadAnswer(string responseJson)
	{
		var root = JsonNode.Parse(responseJson) ?? throw new JudgeFormatException("The response is empty.");
		switch (root["stop_reason"]?.GetValue<string>())
		{
			case "refusal":
				throw new JudgeRefusalException(
					"The model declined to answer: " + (root["stop_details"]?["category"]?.GetValue<string>() ?? "no category given") + "."
				);
			case "max_tokens":
				throw new JudgeTruncatedException("The model's answer was cut off by max_tokens.");
		}

		var sb = new StringBuilder();
		foreach (var block in root["content"]?.AsArray() ?? [])
		{
			if (block?["type"]?.GetValue<string>() == "text")
				sb.Append(block["text"]?.GetValue<string>());
		}

		return sb.Length > 0 ? sb.ToString() : throw new JudgeFormatException("The response has no text block.");
	}
}

/// <summary>Any endpoint that speaks the OpenAI chat completions protocol: OpenAI, Azure's compatible endpoint, Ollama, vLLM.</summary>
public sealed class OpenAiChat(
	HttpClient client,
	string? apiKey,
	string model,
	string baseUrl = "https://api.openai.com/v1",
	int maxTokens = 2048,
	TimeSpan? retryDelay = null
) : IChatClient
{
	/// <inheritdoc />
	public string Model { get; } = model;

	/// <inheritdoc />
	public async Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
	{
		var body = new JsonObject
		{
			["model"] = Model,
			["temperature"] = 0,
			["max_tokens"] = maxTokens,
			["messages"] = new JsonArray(
				new JsonObject { ["role"] = "system", ["content"] = system },
				new JsonObject { ["role"] = "user", ["content"] = user }
			),
		};
		Dictionary<string, string> headers = [];
		if (apiKey is not null)
			headers["Authorization"] = "Bearer " + apiKey;
		var text = await ChatHttp.PostAsync(
			client,
			baseUrl.TrimEnd('/') + "/chat/completions",
			headers,
			body,
			cancellationToken,
			baseDelay: retryDelay
		).ConfigureAwait(false);
		return ReadAnswer(text);
	}

	/// <summary>Reads a chat completions response.</summary>
	public static string ReadAnswer(string responseJson)
	{
		var root = JsonNode.Parse(responseJson) ?? throw new JudgeFormatException("The response is empty.");
		var choice = root["choices"]?[0] ?? throw new JudgeFormatException("The response has no choices.");
		if (choice["finish_reason"]?.GetValue<string>() == "length")
			throw new JudgeTruncatedException("The model's answer was cut off by the token limit.");
		return choice["message"]?["content"]?.GetValue<string>() ?? throw new JudgeFormatException("The response has no message content.");
	}
}

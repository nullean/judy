using System.Text;
using System.Text.Json.Nodes;
using Nullean.Judy.Judging;

namespace Nullean.Judy.Elasticsearch;

/// <summary>An LLM reached through the Elastic Inference Service on a cluster: <c>POST _inference/chat_completion/{id}/_stream</c>.</summary>
public sealed class EisChat(EsClient client, string inferenceId, string model, int maxTokens = 2048) : IChatClient
{
	/// <inheritdoc />
	public string Model { get; } = model;

	/// <inheritdoc />
	public async Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
	{
		var body = new JsonObject
		{
			["messages"] = new JsonArray(
				new JsonObject { ["role"] = "system", ["content"] = system },
				new JsonObject { ["role"] = "user", ["content"] = user }
			),
			["temperature"] = 0,
			["max_completion_tokens"] = maxTokens,
		};
		var text = await client.PostTextAsync(
			$"/_inference/chat_completion/{Uri.EscapeDataString(inferenceId)}/_stream",
			body,
			cancellationToken,
			"text/event-stream"
		).ConfigureAwait(false);
		return ReadStream(text);
	}

	/// <summary>Joins the content of a server-sent-event stream of chat completion chunks.</summary>
	/// <exception cref="JudgeTruncatedException">A chunk finished with reason <c>length</c>.</exception>
	/// <exception cref="JudgeFormatException">The stream carried no content.</exception>
	public static string ReadStream(string stream)
	{
		var sb = new StringBuilder();
		foreach (var raw in stream.ReplaceLineEndings("\n").Split('\n'))
		{
			if (!raw.StartsWith("data:", StringComparison.Ordinal))
				continue;
			var data = raw["data:".Length..].Trim();
			if (data is "" or "[DONE]")
				continue;
			JsonNode? chunk;
			try
			{
				chunk = JsonNode.Parse(data);
			}
			catch (System.Text.Json.JsonException)
			{
				continue;
			}

			// a final usage chunk has an empty choices array
			var choice = chunk?["choices"] is JsonArray { Count: > 0 } choices ? choices[0] : null;
			if (choice is null)
				continue;
			if (choice["delta"]?["content"] is JsonValue d && d.TryGetValue<string>(out var delta))
				sb.Append(delta);
			else if (choice["message"]?["content"] is JsonValue m && m.TryGetValue<string>(out var whole))
				sb.Append(whole);
			if (choice["finish_reason"]?.GetValue<string>() == "length")
				throw new JudgeTruncatedException("The model's answer was cut off by the token limit.");
		}

		return sb.Length > 0 ? sb.ToString() : throw new JudgeFormatException("The inference stream carried no content.");
	}
}

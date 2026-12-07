using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Docs;

/// <summary>Reads the server-sent events of the docs assistant into its answer.</summary>
public static class AskEvents
{
	/// <summary>The answer text and whether the stream ended with a terminal event.</summary>
	/// <param name="Text">The text of every <c>message_chunk</c>, joined.</param>
	/// <param name="Complete">True when <c>message_complete</c>, <c>conversation_end</c> or an event named <c>done</c> arrived.</param>
	public sealed record Result(string Text, bool Complete);

	/// <summary>
	/// Reads events until a terminal event or the end of the stream. A line that is not JSON is skipped. An event that ends the stream with no blank
	/// line after it is still read. Lines are read whole, so a network chunk that splits a line cannot split an event.
	/// </summary>
	public static async Task<Result> ReadAsync(TextReader reader, CancellationToken cancellationToken)
	{
		var text = new StringBuilder();
		var data = new List<string>();
		var eventName = "";

		bool Dispatch()
		{
			var name = eventName;
			var payload = data.Count == 0 ? null : string.Join('\n', data);
			data.Clear();
			eventName = "";
			if (name == "done")
				return true;
			if (payload is null)
				return false;
			JsonNode? node;
			try
			{
				node = JsonNode.Parse(payload);
			}
			catch (System.Text.Json.JsonException)
			{
				return false;
			}

			var type = node?["type"]?.GetValue<string>();
			if (type is "message_complete" or "conversation_end")
				return true;
			if (type == "message_chunk" && node?["content"] is JsonValue content && content.TryGetValue<string>(out var chunk))
				text.Append(chunk);
			return false;
		}

		// a connection that breaks in the middle (a bad chunk header, a reset) ends the stream: the text so far is the partial answer
		async Task<string?> NextLineAsync()
		{
			try
			{
				return await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (IOException)
			{
				return null;
			}
		}

		while (await NextLineAsync().ConfigureAwait(false) is { } line)
		{
			if (line.Length == 0)
			{
				if (Dispatch())
					return new Result(text.ToString(), true);
			}
			else if (line.StartsWith("event:", StringComparison.Ordinal))
				eventName = line[6..].Trim();
			else if (line.StartsWith("data:", StringComparison.Ordinal))
				data.Add(line[5..].TrimStart());
		}

		// the stream ended with an event that has no blank line after it
		var finished = Dispatch();
		return new Result(text.ToString(), finished);
	}
}

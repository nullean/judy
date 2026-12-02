using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Judging;

/// <summary>A document to grade: its id, and what a reader would see.</summary>
/// <param name="Id">The document id.</param>
/// <param name="Title">The title.</param>
/// <param name="Text">The text; the judge reads only the start of it.</param>
public sealed record JudgeDoc(string Id, string? Title, string? Text);

/// <summary>One grade for one document.</summary>
/// <param name="DocId">The document graded.</param>
/// <param name="Grade">0 to 3.</param>
/// <param name="Rationale">The model's one-sentence reason.</param>
public sealed record JudgeVerdict(string DocId, int Grade, string? Rationale);

/// <summary>A language model reached through some API: system and user text in, text out.</summary>
public interface IChatClient
{
	/// <summary>The model's name, recorded with every label it gives.</summary>
	string Model { get; }

	/// <summary>Sends one prompt and returns the model's text answer.</summary>
	/// <exception cref="JudgeTruncatedException">The answer was cut off by the output limit.</exception>
	Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken);
}

/// <summary>The model's answer was cut off, so a batch should be split and asked again.</summary>
public sealed class JudgeTruncatedException(string message) : Exception(message);

/// <summary>The model gave an answer that is not the requested JSON.</summary>
public sealed class JudgeFormatException(string message) : Exception(message);

/// <summary>The model declined to answer.</summary>
public sealed class JudgeRefusalException(string message) : Exception(message);

/// <summary>
/// Grades documents for a query with a language model. It sees the query, the optional intent and the documents' text, and
/// nothing about how the documents were found: no search request, no score, no rank.
/// </summary>
public sealed class LlmJudge(IChatClient chat, int batchSize = 5)
{
	/// <summary>The version of the prompt; part of every cache key, so changing the prompt relabels instead of mixing.</summary>
	public const string PromptVersion = "v1";

	/// <summary>The most text of one document the model reads.</summary>
	public const int MaxTextChars = 1500;

	/// <summary>The model's name.</summary>
	public string Model => chat.Model;

	/// <summary>The instructions: the 0-3 scale and the answer format.</summary>
	public const string SystemPrompt =
		"""
		You are a search relevance assessor. For a user's search query you judge how well each candidate document answers what the user needs. Grade each document on this scale:
		3 = perfectly relevant: the document is dedicated to the query and answers it fully.
		2 = highly relevant: it answers the query, but with gaps or a lot of unrelated content.
		1 = related: it touches the topic but does not answer what the user needs.
		0 = irrelevant: it has nothing to do with the query.
		Judge only from the query, the stated intent if there is one, and the document text. Do not consider where or how the document was found.
		Answer with ONLY a JSON array with one object per document, in the order given: [{"doc": "d1", "grade": 2, "reason": "one short sentence"}]. No markdown and no other text.
		""";

	/// <summary>Builds the user message for a query and a batch of documents.</summary>
	public static string UserPrompt(string query, string? intent, IReadOnlyList<JudgeDoc> docs)
	{
		var sb = new StringBuilder();
		sb.Append("Query: ").Append(query).Append('\n');
		if (!string.IsNullOrWhiteSpace(intent))
			sb.Append("Intent: ").Append(intent).Append('\n');
		sb.Append("\nDocuments:\n");
		for (var i = 0; i < docs.Count; i++)
		{
			sb.Append("\n[d").Append(i + 1).Append("]\n");
			if (!string.IsNullOrWhiteSpace(docs[i].Title))
				sb.Append("Title: ").Append(docs[i].Title).Append('\n');
			var text = docs[i].Text ?? "";
			sb.Append("Text: ").Append(text.Length <= MaxTextChars ? text : text[..MaxTextChars] + "...").Append('\n');
		}

		return sb.ToString();
	}

	/// <summary>
	/// Grades <paramref name="docs"/>. A batch the model cannot answer completely (cut off, or not valid JSON) is split in
	/// half and asked again, down to single documents; a single document that still fails throws.
	/// </summary>
	/// <exception cref="JudgeFormatException">A single document's answer was not usable.</exception>
	/// <exception cref="JudgeTruncatedException">A single document's answer was cut off.</exception>
	public async Task<IReadOnlyList<JudgeVerdict>> JudgeAsync(string query, string? intent, IReadOnlyList<JudgeDoc> docs, CancellationToken cancellationToken)
	{
		List<JudgeVerdict> all = [];
		for (var i = 0; i < docs.Count; i += batchSize)
			all.AddRange(await JudgeBatchAsync(query, intent, [.. docs.Skip(i).Take(batchSize)], cancellationToken).ConfigureAwait(false));
		return all;
	}

	private async Task<IReadOnlyList<JudgeVerdict>> JudgeBatchAsync(
		string query,
		string? intent,
		IReadOnlyList<JudgeDoc> docs,
		CancellationToken cancellationToken
	)
	{
		try
		{
			var answer = await chat.CompleteAsync(SystemPrompt, UserPrompt(query, intent, docs), cancellationToken).ConfigureAwait(false);
			return Parse(answer, docs);
		}
		catch (Exception e) when (e is JudgeTruncatedException or JudgeFormatException && docs.Count > 1)
		{
			var half = docs.Count / 2;
			List<JudgeVerdict> both = [];
			both.AddRange(await JudgeBatchAsync(query, intent, [.. docs.Take(half)], cancellationToken).ConfigureAwait(false));
			both.AddRange(await JudgeBatchAsync(query, intent, [.. docs.Skip(half)], cancellationToken).ConfigureAwait(false));
			return both;
		}
	}

	/// <summary>Reads the model's answer: a JSON array (possibly inside a code fence) with a grade for every document asked about.</summary>
	/// <exception cref="JudgeFormatException">The answer is not JSON, misses a document, or has a grade outside 0-3.</exception>
	public static IReadOnlyList<JudgeVerdict> Parse(string answer, IReadOnlyList<JudgeDoc> docs)
	{
		var start = answer.IndexOf('[', StringComparison.Ordinal);
		var end = answer.LastIndexOf(']');
		if (start < 0 || end <= start)
			throw new JudgeFormatException("The answer holds no JSON array.");
		JsonNode? node;
		try
		{
			node = JsonNode.Parse(answer[start..(end + 1)]);
		}
		catch (System.Text.Json.JsonException e)
		{
			throw new JudgeFormatException($"The answer is not valid JSON: {e.Message}");
		}

		if (node is not JsonArray array)
			throw new JudgeFormatException("The answer is not a JSON array.");
		Dictionary<string, JudgeVerdict> byLabel = [with(StringComparer.Ordinal)];
		foreach (var item in array)
		{
			var label = item?["doc"]?.GetValue<string>();
			if (label is null || !label.StartsWith('d') || !int.TryParse(label.AsSpan(1), out var n) || n < 1 || n > docs.Count)
				throw new JudgeFormatException($"The answer refers to an unknown document '{label}'.");
			int grade;
			try
			{
				grade = item!["grade"]!.GetValue<int>();
			}
			catch (Exception e) when (e is InvalidOperationException or FormatException or NullReferenceException)
			{
				throw new JudgeFormatException($"The grade for {label} is not a whole number.");
			}

			if (grade is < 0 or > 3)
				throw new JudgeFormatException($"The grade for {label} is {grade}; it must be 0 to 3.");
			var reason = item["reason"] is JsonValue r && r.TryGetValue<string>(out var text) ? text : null;
			byLabel[label] = new JudgeVerdict(docs[n - 1].Id, grade, reason);
		}

		List<JudgeVerdict> result = [];
		for (var i = 0; i < docs.Count; i++)
		{
			if (!byLabel.TryGetValue($"d{i + 1}", out var verdict))
				throw new JudgeFormatException($"The answer has no grade for d{i + 1}.");
			result.Add(verdict);
		}

		return result;
	}
}

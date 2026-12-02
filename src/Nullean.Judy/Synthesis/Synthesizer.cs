using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Running;

namespace Nullean.Judy.Synthesis;

/// <summary>A query the model wrote for a document.</summary>
/// <param name="Text">The query text.</param>
/// <param name="Style">keyword (a few words, as typed in a search box) or question (a full sentence).</param>
public sealed record SyntheticQuery(string Text, string Style);

/// <summary>The model's answer did not hold usable queries.</summary>
public sealed class SynthesisFormatException(string message) : Exception(message);

/// <summary>
/// Builds a judgement set from a corpus by asking an LLM what a user would type to find each document. The document it was
/// written for is the perfect (grade 3) answer. This is the doc-to-query approach: cheap and useful for a first look, but the
/// queries lean toward the document's own words and other relevant documents stay unjudged, so run <c>judy judge</c> to fill those.
/// </summary>
public static class Synthesizer
{
	/// <summary>The most characters of a document the model reads.</summary>
	public const int MaxTextChars = 3000;

	/// <summary>The instructions.</summary>
	public const string SystemPrompt =
		"""
		You write realistic search queries for a search relevance test set. You are shown one document. Write queries that a real user, who has not seen the document, would type into a search box when this document is the page they need.
		Mix two styles: "keyword" queries of one to four words as people type them into a search box (no punctuation, sometimes a product or feature name only), and "question" queries written as a natural sentence or question. Vary the wording: do not copy the title or whole sentences from the text, use the words and synonyms a user would use for the need. Every query must be answered best by this document.
		Answer with a JSON array and nothing else: [{"q": "the query", "style": "keyword"}, {"q": "the query", "style": "question"}]
		""";

	/// <summary>Builds the prompt for one document.</summary>
	public static string BuildPrompt(Hit doc, int count)
	{
		var sb = new StringBuilder();
		sb.Append("Write ").Append(count).AppendLine(" queries for this document, with at least one of each style when you write two or more.");
		if (doc.Title is not null)
			sb.Append("Title: ").AppendLine(doc.Title);
		var text = doc.Text is null ? "" : doc.Text.ReplaceLineEndings(" ").Trim();
		sb.Append("Text: ").AppendLine(text.Length <= MaxTextChars ? text : text[..MaxTextChars]);
		return sb.ToString();
	}

	/// <summary>Reads the model's answer, dropping queries that are empty, too long, repeated, or just the title.</summary>
	/// <exception cref="SynthesisFormatException">The answer holds no JSON array.</exception>
	public static IReadOnlyList<SyntheticQuery> Parse(string answer, Hit doc)
	{
		var start = answer.IndexOf('[', StringComparison.Ordinal);
		var end = answer.LastIndexOf(']');
		if (start < 0 || end <= start)
			throw new SynthesisFormatException("The answer holds no JSON array.");
		JsonArray array;
		try
		{
			array = JsonNode.Parse(answer[start..(end + 1)]) as JsonArray ?? throw new SynthesisFormatException("The answer is not a JSON array.");
		}
		catch (System.Text.Json.JsonException e)
		{
			throw new SynthesisFormatException($"The answer is not valid JSON: {e.Message}");
		}

		List<SyntheticQuery> queries = [];
		HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];
		foreach (var item in array)
		{
			var text = item?["q"] is JsonValue q && q.TryGetValue<string>(out var t) ? t.Trim() : null;
			if (string.IsNullOrWhiteSpace(text) || text.Length > 200)
				continue;
			if (string.Equals(text, doc.Title?.Trim(), StringComparison.OrdinalIgnoreCase))
				continue;
			var style = item?["style"] is JsonValue s && s.TryGetValue<string>(out var st) && string.Equals(
				st.Trim(),
				"question",
				StringComparison.OrdinalIgnoreCase
			) ? "question" : "keyword";
			if (seen.Add(text))
				queries.Add(new SyntheticQuery(text, style));
		}

		return queries;
	}

	/// <summary>Chooses up to <paramref name="max"/> documents by a hash of the id, so the same corpus gives the same sample.</summary>
	public static IReadOnlyList<Hit> Sample(IEnumerable<Hit> docs, int max) =>
		[
			.. docs
				.OrderBy(d => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(d.Id))), StringComparer.Ordinal)
				.Take(max)
				.OrderBy(d => d.Id, StringComparer.Ordinal)
		];

	/// <summary>Asks the model for queries for every document and builds the set. A document the model fails on is reported, not fatal.</summary>
	/// <param name="chat">The model.</param>
	/// <param name="docs">The documents, already sampled.</param>
	/// <param name="name">The set's name.</param>
	/// <param name="perDoc">How many queries to ask for per document.</param>
	/// <param name="k">The set's depth.</param>
	/// <param name="concurrency">How many documents are asked about at once.</param>
	/// <param name="failures">One message per document that gave no usable queries.</param>
	/// <param name="cancellationToken">Cancels the calls.</param>
	public static async Task<JudgementSet> BuildAsync(
		IChatClient chat,
		IReadOnlyList<Hit> docs,
		string name,
		int perDoc,
		int k,
		int concurrency,
		List<string> failures,
		CancellationToken cancellationToken
	)
	{
		var results = new IReadOnlyList<SyntheticQuery>[docs.Count];
		var errors = new string?[docs.Count];
		using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
		await Task.WhenAll(docs.Select(async (doc, i) =>
		{
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				results[i] = Parse(await chat.CompleteAsync(SystemPrompt, BuildPrompt(doc, perDoc), cancellationToken).ConfigureAwait(false), doc);
				if (results[i].Count == 0)
					errors[i] = "no usable queries";
			}
			catch (Exception e) when (e is SynthesisFormatException or JudgeTruncatedException or JudgeFormatException)
			{
				results[i] = [];
				errors[i] = e.Message;
			}
			finally
			{
				gate.Release();
			}
		})).ConfigureAwait(false);

		// the same text asked for two documents is one query with both documents as perfect answers
		Dictionary<string, (string Text, string Style, List<KeyValuePair<string, int>> Ratings)> byText = [with(StringComparer.OrdinalIgnoreCase)];
		List<string> order = [];
		for (var i = 0; i < docs.Count; i++)
		{
			if (errors[i] is { } error)
				failures.Add($"{docs[i].Id}: {error}");
			foreach (var q in results[i])
			{
				if (!byText.TryGetValue(q.Text, out var entry))
				{
					entry = (q.Text, q.Style, []);
					byText[q.Text] = entry;
					order.Add(q.Text);
				}

				if (entry.Ratings.All(r => r.Key != docs[i].Id))
					entry.Ratings.Add(new(docs[i].Id, 3));
			}
		}

		var queries = order.Select((text, n) =>
		{
			var (original, style, ratings) = byText[text];
			return new JudgedQuery { Id = $"s{n + 1}", Q = original, Tags = [$"style:{style}"], Ratings = ratings };
		}).ToList();
		return new JudgementSet
		{
			Name = name,
			Description =
				$"Synthetic: an LLM ({chat.Model}) wrote queries for each document, which is its grade 3 answer. Other relevant documents are unjudged.",
			K = k,
			Queries = queries,
		};
	}
}

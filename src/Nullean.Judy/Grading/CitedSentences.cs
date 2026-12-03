using System.Globalization;
using System.Text.RegularExpressions;
using Nullean.Judy.Model;

namespace Nullean.Judy.Grading;

/// <summary>A sentence of an answer, with the citation numbers that it carries.</summary>
/// <param name="Text">The sentence, with the markers taken out and the white space collapsed.</param>
/// <param name="Markers">The numbers of its markers, such as 1 and 2 for <c>[1][2]</c> or <c>[1, 2]</c>, in order and without duplicates.</param>
public sealed record AnswerSentence(string Text, IReadOnlyList<int> Markers);

/// <summary>One citation to grade: a sentence and the passage that one of its markers points at.</summary>
/// <param name="Sentence">The sentence, with no markers.</param>
/// <param name="DocumentId">The cited document id, normalised.</param>
/// <param name="Passage">The text of the cited passage, from the answer's context.</param>
public sealed record CitedPair(string Sentence, string DocumentId, string Passage)
{
	/// <summary>The text that names the pair in the grades file and in reports: the sentence and the id in square brackets.</summary>
	public string Item => $"{Sentence} [{DocumentId}]";
}

/// <summary>
/// Finds the sentences of an answer that cite a passage. A marker <c>[n]</c> in the answer means the n-th id of the entry's <c>citations</c>
/// list, counted from 1, and a sentence carries the markers that sit inside it or right after its closing punctuation.
/// </summary>
public static partial class CitedSentences
{
	[GeneratedRegex(@"\s*\[(\d+(?:\s*,\s*\d+)*)\]")]
	private static partial Regex MarkerRegex();

	[GeneratedRegex(@"\G\s*\[\d+(?:\s*,\s*\d+)*\]")]
	private static partial Regex TrailingMarkerRegex();

	private static bool IsTerminator(char c) => c is '.' or '!' or '?' or '。' or '！' or '？';

	private static bool IsWideTerminator(char c) => c is '。' or '！' or '？';

	/// <summary>
	/// Splits <paramref name="answer"/> into sentences. A sentence ends after <c>.</c>, <c>!</c> or <c>?</c> that is followed by white space, a marker or the
	/// end, after <c>。</c>, <c>！</c> or <c>？</c>, and at a line break. Markers that follow the closing punctuation belong to that sentence.
	/// A sentence with no text, such as a line that holds only a marker, is dropped.
	/// </summary>
	public static IReadOnlyList<AnswerSentence> Split(string answer)
	{
		List<AnswerSentence> sentences = [];
		foreach (var line in answer.ReplaceLineEndings("\n").Split('\n'))
		{
			var start = 0;
			var i = 0;
			while (i < line.Length)
			{
				if (!IsTerminator(line[i]))
				{
					i++;
					continue;
				}

				var j = i + 1;
				while (j < line.Length && IsTerminator(line[j]))
					j++;
				var end = j;
				while (TrailingMarkerRegex().Match(line, end) is { Success: true } m)
					end = m.Index + m.Length;
				if (IsWideTerminator(line[i]) || end > j || j == line.Length || char.IsWhiteSpace(line[j]))
				{
					Add(sentences, line[start..end]);
					start = end;
					i = end;
				}
				else
					i = j;
			}

			if (start < line.Length)
				Add(sentences, line[start..]);
		}

		return sentences;
	}

	private static void Add(List<AnswerSentence> sentences, string raw)
	{
		List<int> markers = [];
		foreach (Match m in MarkerRegex().Matches(raw))
		{
			foreach (var part in m.Groups[1].Value.Split(','))
			{
				if (int.TryParse(part.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && !markers.Contains(n))
					markers.Add(n);
			}
		}

		var text = string.Join(' ', MarkerRegex().Replace(raw, "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
		if (text.Length > 0)
			sentences.Add(new AnswerSentence(text, markers));
	}

	/// <summary>
	/// The citations to grade for an answer: each sentence paired with each passage that its markers name, once. A marker is left out when it
	/// names no entry of <c>citations</c>, when the cited document is not in the context, or when its context passage has no text. The pure
	/// <c>citations</c> check reports ids that are not in the context.
	/// </summary>
	public static IReadOnlyList<CitedPair> Pairs(AnswerEntry entry, IdNormalizer? normalizer = null)
	{
		if (string.IsNullOrWhiteSpace(entry.Answer) || entry.Citations.Count == 0)
			return [];
		var normalize = normalizer ?? IdNormalizer.None;
		var passages = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var passage in entry.Context)
		{
			var id = normalize.Normalize(passage.Id);
			if (!string.IsNullOrWhiteSpace(passage.Text) && !passages.ContainsKey(id))
				passages[id] = passage.Text;
		}

		List<CitedPair> pairs = [];
		HashSet<(string, string)> seen = [];
		foreach (var sentence in Split(entry.Answer))
		{
			foreach (var marker in sentence.Markers)
			{
				if (marker < 1 || marker > entry.Citations.Count)
					continue;
				var id = normalize.Normalize(entry.Citations[marker - 1]);
				if (passages.TryGetValue(id, out var text) && seen.Add((sentence.Text, id)))
					pairs.Add(new CitedPair(sentence.Text, id, text));
			}
		}

		return pairs;
	}

	/// <summary>The text of the context passages that have text, in order, or an empty list when none has.</summary>
	public static IReadOnlyList<string> ContextTexts(AnswerEntry entry) =>
		[.. entry.Context.Where(p => !string.IsNullOrWhiteSpace(p.Text)).Select(p => p.Text!)];
}

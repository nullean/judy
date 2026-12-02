using Nullean.Judy.Judging;
using Nullean.Judy.Model;

namespace Nullean.Judy.Scoring;

/// <summary>Where a grade came from. Earlier members take precedence.</summary>
public enum LabelSource
{
	/// <summary>Written in the judgement set.</summary>
	Human,

	/// <summary>An LLM label a person approved.</summary>
	Approved,

	/// <summary>An LLM label nobody has reviewed.</summary>
	Llm,
}

/// <summary>A grade and where it came from.</summary>
public readonly record struct Label(int Grade, LabelSource Source);

/// <summary>
/// The grades in force for a set: human ratings first, then approved LLM labels, then unreviewed ones. Rejected labels
/// are ignored. Document ids are compared after normalisation.
/// </summary>
public sealed class LabelBook
{
	private readonly Dictionary<string, Dictionary<string, Label>> _byQuery = [with(StringComparer.Ordinal)];

	private LabelBook()
	{ }

	/// <summary>Builds the book. Unreviewed LLM labels are included only when <paramref name="includeLlm"/> is true; approved ones always are.</summary>
	public static LabelBook Create(JudgementSet set, IdNormalizer normalizer, JudgeCache? llm, bool includeLlm)
	{
		var book = new LabelBook();
		foreach (var query in set.Queries)
		{
			Dictionary<string, Label> docs = [with(StringComparer.Ordinal)];
			foreach (var (doc, grade) in query.Ratings)
				docs[normalizer.Normalize(doc)] = new Label(grade, LabelSource.Human);
			book._byQuery[query.Id] = docs;
		}

		if (llm is not null)
		{
			foreach (var entry in llm.Entries)
			{
				if (!book._byQuery.TryGetValue(entry.QueryId, out var docs))
					continue;
				var current = llm.Current(entry.QueryId, entry.DocId);
				if (current is null || current != entry)
					continue;
				var id = normalizer.Normalize(entry.DocId);
				if (docs.TryGetValue(id, out var existing) && existing.Source == LabelSource.Human)
					continue;
				switch (current.Status)
				{
					case LabelStatus.Rejected:
						continue;
					case LabelStatus.Approved:
						docs[id] = new Label(current.Grade, LabelSource.Approved);
						break;
					default:
						if (includeLlm)
							docs[id] = new Label(current.Grade, LabelSource.Llm);
						break;
				}
			}
		}

		return book;
	}

	/// <summary>The grade in force for a document, or null if nobody has judged it.</summary>
	public Label? Get(string queryId, string docId) => _byQuery.TryGetValue(queryId, out var docs) && docs.TryGetValue(docId, out var label) ? label : null;

	/// <summary>Every grade known for the query, judged documents the engine did not return included.</summary>
	public IReadOnlyCollection<int> Pool(string queryId) => _byQuery.TryGetValue(queryId, out var docs) ? docs.Values.Select(l => l.Grade).ToList() : [];

	/// <summary>Whether any LLM-sourced label (approved or not) is part of the book.</summary>
	public bool HasLlmLabels => _byQuery.Values.Any(d => d.Values.Any(l => l.Source != LabelSource.Human));
}

using Nullean.Judy.Model;

namespace Nullean.Judy.Grading;

/// <summary>The grades in force for the answers of a set, found by query, check and item.</summary>
public sealed class GradeBook
{
	private readonly Dictionary<(string, string, string), GradeEntry> _grades = [];

	internal void Add(GradeEntry entry) => _grades[(entry.QueryId, entry.Check, entry.Item)] = entry;

	/// <summary>The grade of an item, or null when it has none yet.</summary>
	public GradeEntry? Get(string queryId, string check, string item) => _grades.TryGetValue((queryId, check, item), out var e) ? e : null;
}

/// <summary>What a grading pass did, or would do.</summary>
/// <param name="Planned">Facts, claims, questions, answers and citations that need a grade.</param>
/// <param name="Calls">Model calls the pass takes: one per batch of up to the batch size for facts and clean, and one per item for the other checks.</param>
/// <param name="Graded">Items graded.</param>
/// <param name="Failures">Query checks whose grading failed, with the reason. The others were still graded.</param>
/// <param name="OverBudget">Query checks left ungraded because the call budget was used up. That is the cap doing its job, not a failure.</param>
public sealed record GradeRunReport(int Planned, int Calls, int Graded, IReadOnlyList<string> Failures, int OverBudget = 0);

/// <summary>Finds the facts, claims, questions, answers and citations of recorded answers that have no grade and has the model grade them, filling the cache.</summary>
public static class AnswerGradeRunner
{
	private const int AnswerSnippetChars = 600;

	/// <summary>
	/// The items a check grades for a query: its <c>must_include</c> facts, its <c>must_not</c> claims, the abstain question when
	/// <c>answerable</c> is false, one item for the <c>grounded</c> check when the context has text, or one item for each sentence and cited
	/// passage of the <c>cited</c> check. Empty when the check does not apply. Duplicate texts are one item. The <c>grounded</c> and <c>cited</c>
	/// checks need the answer <paramref name="entry"/> and are empty without it.
	/// </summary>
	public static IReadOnlyList<string> ItemsOf(JudgedQuery query, string check, AnswerEntry? entry = null, IdNormalizer? normalizer = null) =>
		[.. Plan(query, check, entry?.Answer ?? "", entry, normalizer).Select(p => p.Item)];

	/// <summary>What the grader sees for one item, and the item.</summary>
	private sealed record Planned(string Item, string[] Inputs);

	private static List<Planned> Plan(JudgedQuery query, string check, string answer, AnswerEntry? entry, IdNormalizer? normalizer)
	{
		switch (check)
		{
			case GradeChecks.Facts:
				return [.. query.MustInclude.Distinct(StringComparer.Ordinal).Select(i => new Planned(i, AnswerGrader.StatementInputs(i, answer)))];
			case GradeChecks.Clean:
				return [.. query.MustNot.Distinct(StringComparer.Ordinal).Select(i => new Planned(i, AnswerGrader.StatementInputs(i, answer)))];
			case GradeChecks.Abstain:
				return query.Answerable ? [] : [new Planned("", AnswerGrader.AbstainInputs(query.Answerable, query.Q, answer))];
			case GradeChecks.Grounded:
				{
					var texts = entry is null ? [] : CitedSentences.ContextTexts(entry);
					return texts.Count == 0 || string.IsNullOrWhiteSpace(answer)
						? []
						: [new Planned("", AnswerGrader.GroundedInputs(answer, AnswerGrader.ContextText(texts)))];
				}
			case GradeChecks.Cited:
				return entry is null
					? []
					: [.. CitedSentences.Pairs(entry, normalizer).Select(p => new Planned(p.Item, AnswerGrader.CitedInputs(p.Sentence, p.Passage)))];
			default:
				throw new ArgumentOutOfRangeException(nameof(check), check, "The check is facts, clean, abstain, grounded or cited.");
		}
	}

	private sealed record Pending(string Item, string Key, string InputKey, string[] Inputs);

	private sealed record Unit(JudgedQuery Query, string Check, string Answer, List<Pending> Items, int Calls);

	private static IEnumerable<(JudgedQuery Query, AnswerEntry Entry)> Answered(JudgementSet set, AnswerSet answers)
	{
		var byQuery = new Dictionary<string, AnswerEntry>(StringComparer.Ordinal);
		foreach (var entry in answers.Answers)
			byQuery[entry.Query] = entry;
		foreach (var query in set.Queries)
		{
			if (byQuery.TryGetValue(query.Id, out var entry) && entry.Error is null && !string.IsNullOrWhiteSpace(entry.Answer))
				yield return (query, entry);
		}
	}

	/// <summary>The grades in <paramref name="cache"/> that fit the answers and the grader <paramref name="model"/>. Nothing is sent.</summary>
	public static GradeBook Resolve(JudgementSet set, AnswerSet answers, GradeCache cache, string model, IdNormalizer? normalizer = null)
	{
		var book = new GradeBook();
		foreach (var (query, entry) in Answered(set, answers))
		{
			foreach (var check in GradeChecks.All)
			{
				foreach (var (item, inputs) in Plan(query, check, entry.Answer!, entry, normalizer))
				{
					var found = cache.Find(query.Id, check, item, AnswerGrader.KeyFor(check, model, inputs), AnswerGrader.InputKeyFor(check, inputs));
					if (found is not null)
						book.Add(found);
				}
			}
		}

		return book;
	}

	/// <summary>
	/// Grades the items of <paramref name="answers"/> that the cache has no grade for. Approved and overridden grades are never graded again, a
	/// model grade is reused when its key matches, and an answer identical to one graded before costs no call. With <paramref name="dryRun"/> nothing is sent.
	/// </summary>
	public static async Task<GradeRunReport> RunAsync(
		JudgementSet set,
		AnswerSet answers,
		GradeCache cache,
		AnswerGrader grader,
		int maxCalls,
		bool dryRun,
		int concurrency,
		CancellationToken cancellationToken,
		IdNormalizer? normalizer = null
	)
	{
		List<Unit> work = [];
		foreach (var (query, entry) in Answered(set, answers))
		{
			var answer = entry.Answer!;
			foreach (var check in GradeChecks.All)
			{
				List<Pending> missing = [];
				foreach (var (item, inputs) in Plan(query, check, answer, entry, normalizer))
				{
					var key = AnswerGrader.KeyFor(check, grader.Model, inputs);
					var inputKey = AnswerGrader.InputKeyFor(check, inputs);
					if (cache.Find(query.Id, check, item, key, inputKey) is null)
						missing.Add(new Pending(item, key, inputKey, inputs));
				}

				if (missing.Count > 0)
					work.Add(new Unit(query, check, answer, missing, CallsFor(check, missing.Count, grader.BatchSize)));
			}
		}

		var planned = work.Sum(w => w.Items.Count);
		var calls = work.Sum(w => w.Calls);
		if (dryRun)
			return new GradeRunReport(planned, calls, 0, [], 0);

		// the budget goes to the units in order, so a capped run is the same run every time
		var budget = maxCalls;
		var overBudget = 0;
		List<Unit> allowed = [];
		foreach (var unit in work)
		{
			if (budget < unit.Calls)
			{
				overBudget++;
				continue;
			}

			budget -= unit.Calls;
			allowed.Add(unit);
		}

		var graded = 0;
		List<string> failures = [];
		var lockObject = new Lock();
		using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
		// entries are added in unit order after the calls end, so the file does not depend on which call finished first
		var produced = new List<GradeEntry>?[allowed.Count];
		await Task.WhenAll(allowed.Select(async (unit, index) =>
		{
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				List<GradeEntry> entries = [];
				try
				{
					IReadOnlyList<GradeVerdict> verdicts = unit.Check is GradeChecks.Facts or GradeChecks.Clean
						? await grader.CheckAsync(unit.Check, unit.Answer, [.. unit.Items.Select(i => i.Item)], cancellationToken).ConfigureAwait(false)
						: [];
					for (var i = 0; i < unit.Items.Count; i++)
					{
						// each call of a one-call check ends before the next starts, so a failure keeps the grades made before it
						var verdict = i < verdicts.Count
							? verdicts[i]
							: await GradeOneAsync(grader, unit, unit.Items[i], cancellationToken).ConfigureAwait(false);
						var p = unit.Items[i];
						entries.Add(
							new GradeEntry(
								unit.Query.Id,
								unit.Check,
								p.Item,
								GradeChecks.Passes(unit.Check, verdict.Holds, unit.Query.Answerable),
								grader.Model,
								AnswerGrader.PromptVersion,
								p.Key,
								p.InputKey,
								verdict.Reason,
								Snippet(unit.Answer)
							)
						);
					}
				}
				catch (Exception e) when (e is not OperationCanceledException)
				{
					lock (lockObject)
						failures.Add($"{unit.Query.Q} ({unit.Check}): {e.Message}");
				}
				finally
				{
					lock (lockObject)
					{
						produced[index] = entries;
						graded += entries.Count;
					}
				}
			}
			finally
			{
				gate.Release();
			}
		})).ConfigureAwait(false);

		foreach (var entries in produced)
		{
			foreach (var entry in entries ?? [])
				cache.Add(entry);
		}

		return new GradeRunReport(planned, calls, graded, failures, overBudget);
	}

	private static Task<GradeVerdict> GradeOneAsync(AnswerGrader grader, Unit unit, Pending item, CancellationToken cancellationToken) => unit.Check switch
	{
		GradeChecks.Abstain => grader.AbstainAsync(unit.Query.Q, unit.Answer, cancellationToken),
		GradeChecks.Grounded => grader.GroundedAsync(item.Inputs[0], item.Inputs[1], cancellationToken),
		_ => grader.CitedAsync(item.Inputs[0], item.Inputs[1], cancellationToken),
	};

	// facts and clean batch their statements, and every other check is one call for each item
	private static int CallsFor(string check, int items, int batchSize) =>
		check is GradeChecks.Facts or GradeChecks.Clean ? (items + batchSize - 1) / batchSize : items;

	private static string Snippet(string answer) =>
		answer.ReplaceLineEndings(" ").Trim() is var t && t.Length <= AnswerSnippetChars ? t : t[..AnswerSnippetChars] + "...";
}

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
/// <param name="Planned">Facts, claims and questions that need a grade.</param>
/// <param name="Calls">Model calls the pass takes: one per batch of up to the batch size, for each query and check.</param>
/// <param name="Graded">Items graded.</param>
/// <param name="Failures">Query checks whose grading failed, with the reason. The others were still graded.</param>
/// <param name="OverBudget">Query checks left ungraded because the call budget was used up. That is the cap doing its job, not a failure.</param>
public sealed record GradeRunReport(int Planned, int Calls, int Graded, IReadOnlyList<string> Failures, int OverBudget = 0);

/// <summary>Finds the facts, claims and questions of recorded answers that have no grade and has the model grade them, filling the cache.</summary>
public static class AnswerGradeRunner
{
	private const int AnswerSnippetChars = 600;

	/// <summary>
	/// The items a check grades for a query: its <c>must_include</c> facts, its <c>must_not</c> claims, or the abstain question when
	/// <c>answerable</c> is false. Empty when the check does not apply to the query. Duplicate texts are one item.
	/// </summary>
	public static IReadOnlyList<string> ItemsOf(JudgedQuery query, string check) => check switch
	{
		GradeChecks.Facts => [.. query.MustInclude.Distinct(StringComparer.Ordinal)],
		GradeChecks.Clean => [.. query.MustNot.Distinct(StringComparer.Ordinal)],
		GradeChecks.Abstain => query.Answerable ? [] : [""],
		_ => throw new ArgumentOutOfRangeException(nameof(check), check, "The check is facts, clean or abstain."),
	};

	private static string[] Inputs(JudgedQuery query, string check, string item, string answer) =>
		check == GradeChecks.Abstain ? AnswerGrader.AbstainInputs(query.Answerable, query.Q, answer) : AnswerGrader.StatementInputs(item, answer);

	private sealed record Pending(string Item, string Key, string InputKey);

	private sealed record Unit(JudgedQuery Query, string Check, string Answer, List<Pending> Items, int Calls);

	private static IEnumerable<(JudgedQuery Query, string Answer)> Answered(JudgementSet set, AnswerSet answers)
	{
		var byQuery = new Dictionary<string, AnswerEntry>(StringComparer.Ordinal);
		foreach (var entry in answers.Answers)
			byQuery[entry.Query] = entry;
		foreach (var query in set.Queries)
		{
			if (byQuery.TryGetValue(query.Id, out var entry) && entry.Error is null && !string.IsNullOrWhiteSpace(entry.Answer))
				yield return (query, entry.Answer);
		}
	}

	/// <summary>The grades in <paramref name="cache"/> that fit the answers and the grader <paramref name="model"/>. Nothing is sent.</summary>
	public static GradeBook Resolve(JudgementSet set, AnswerSet answers, GradeCache cache, string model)
	{
		var book = new GradeBook();
		foreach (var (query, answer) in Answered(set, answers))
		{
			foreach (var check in GradeChecks.All)
			{
				foreach (var item in ItemsOf(query, check))
				{
					var inputs = Inputs(query, check, item, answer);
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
		CancellationToken cancellationToken
	)
	{
		List<Unit> work = [];
		foreach (var (query, answer) in Answered(set, answers))
		{
			foreach (var check in GradeChecks.All)
			{
				List<Pending> missing = [];
				foreach (var item in ItemsOf(query, check))
				{
					var inputs = Inputs(query, check, item, answer);
					var key = AnswerGrader.KeyFor(check, grader.Model, inputs);
					var inputKey = AnswerGrader.InputKeyFor(check, inputs);
					if (cache.Find(query.Id, check, item, key, inputKey) is null)
						missing.Add(new Pending(item, key, inputKey));
				}

				if (missing.Count > 0)
					work.Add(
						new Unit(query, check, answer, missing, check == GradeChecks.Abstain ? 1 : (missing.Count + grader.BatchSize - 1) / grader.BatchSize)
					);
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
				IReadOnlyList<GradeVerdict> verdicts = unit.Check == GradeChecks.Abstain
					? [await grader.AbstainAsync(unit.Query.Q, unit.Answer, cancellationToken).ConfigureAwait(false)]
					: await grader.CheckAsync(unit.Check, unit.Answer, [.. unit.Items.Select(i => i.Item)], cancellationToken).ConfigureAwait(false);
				List<GradeEntry> entries = [];
				for (var i = 0; i < verdicts.Count; i++)
				{
					var p = unit.Items[i];
					entries.Add(
						new GradeEntry(
							unit.Query.Id,
							unit.Check,
							p.Item,
							GradeChecks.Passes(unit.Check, verdicts[i].Holds, unit.Query.Answerable),
							grader.Model,
							AnswerGrader.PromptVersion,
							p.Key,
							p.InputKey,
							verdicts[i].Reason,
							Snippet(unit.Answer)
						)
					);
				}

				lock (lockObject)
				{
					produced[index] = entries;
					graded += entries.Count;
				}
			}
			catch (Exception e) when (e is not OperationCanceledException)
			{
				lock (lockObject)
					failures.Add($"{unit.Query.Q} ({unit.Check}): {e.Message}");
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

	private static string Snippet(string answer) =>
		answer.ReplaceLineEndings(" ").Trim() is var t && t.Length <= AnswerSnippetChars ? t : t[..AnswerSnippetChars] + "...";
}

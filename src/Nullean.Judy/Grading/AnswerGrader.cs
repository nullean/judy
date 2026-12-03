using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Nullean.Judy.Judging;

namespace Nullean.Judy.Grading;

/// <summary>The names of the checks that an LLM grader makes.</summary>
public static class GradeChecks
{
	/// <summary>The answer states one <c>must_include</c> fact.</summary>
	public const string Facts = "facts";

	/// <summary>The answer makes one <c>must_not</c> claim.</summary>
	public const string Clean = "clean";

	/// <summary>The answer declines to answer.</summary>
	public const string Abstain = "abstain";

	/// <summary>Every check, in report order.</summary>
	public static IReadOnlyList<string> All { get; } = [Facts, Clean, Abstain];

	/// <summary>
	/// Whether an answer passes a check, given what the grader observed. A fact passes when the answer states it. A forbidden claim
	/// passes when the answer does not make it. Declining passes for an unanswerable query, and answering passes for an answerable one.
	/// </summary>
	/// <param name="check">The check.</param>
	/// <param name="holds">True when the answer states the fact, makes the claim, or declines.</param>
	/// <param name="answerable">False for a query that has no answer in the documents. Only the abstain check reads it.</param>
	public static bool Passes(string check, bool holds, bool answerable = true) => check switch
	{
		Facts => holds,
		Clean => !holds,
		Abstain => answerable ? !holds : holds,
		_ => throw new ArgumentOutOfRangeException(nameof(check), check, "The check is facts, clean or abstain."),
	};
}

/// <summary>What the grader observed about one statement.</summary>
/// <param name="Item">The fact or claim, or an empty text for the abstain check.</param>
/// <param name="Holds">True when the answer states the fact, makes the claim, or declines.</param>
/// <param name="Reason">The model's one-sentence reason.</param>
public sealed record GradeVerdict(string Item, bool Holds, string? Reason);

/// <summary>
/// Grades a recorded answer with a language model. It sees only the inputs its check names: the answer and one fact or claim for
/// <c>facts</c> and <c>clean</c>, and the question and the answer for <c>abstain</c>. It never sees the context, the citations, the
/// ranks, the scores, the other checks or the system that wrote the answer. The method signatures hold that line: nothing else can be passed in.
/// </summary>
public sealed class AnswerGrader(IChatClient chat, int batchSize = 5)
{
	/// <summary>The version of the prompts. Part of every cache key, so changing a prompt regrades instead of mixing.</summary>
	public const string PromptVersion = "v1";

	/// <summary>The grader model's name.</summary>
	public string Model => chat.Model;

	/// <summary>Statements per model call.</summary>
	public int BatchSize => Math.Max(1, batchSize);

	private const string Format =
		"""
		Answer with ONLY a JSON array with one object per statement, in the order given: [{"item": "s1", "holds": true, "reason": "one short sentence"}]. No markdown and no other text.
		""";

	/// <summary>The instructions for a check.</summary>
	public static string SystemPrompt(string check) => check switch
	{
		GradeChecks.Facts =>
			"You check an answer against facts. For each fact, decide whether the answer states it. A paraphrase counts, in any language. " +
				"A fact that the answer only hints at does not count. Judge only from the answer and the facts.\n" +
				"\"holds\" is true when the answer states the fact.\n" + Format,
		GradeChecks.Clean =>
			"You check an answer against claims that it must not make. For each claim, decide whether the answer asserts it as true, in any words and in any language. " +
				"An answer that denies the claim, or that does not mention it, does not make it. Judge only from the answer and the claims.\n" +
				"\"holds\" is true when the answer makes the claim.\n" + Format,
		GradeChecks.Abstain =>
			"You check how an answer handles a question. Decide whether the answer declines to answer: it says that it cannot answer, that it has no information, or that the documents do not cover the question. " +
				"An answer that gives an answer to the question, even a hedged one, does not decline. Judge only from the question and the answer.\n" +
				"\"holds\" is true when the answer declines. Use one object, with the item s1.\n" + Format,
		_ => throw new ArgumentOutOfRangeException(nameof(check), check, "The check is facts, clean or abstain."),
	};

	/// <summary>The user message for a batch of facts or claims about one answer.</summary>
	public static string UserPrompt(string answer, IReadOnlyList<string> statements)
	{
		var sb = new StringBuilder();
		sb.Append("Answer:\n").Append(answer).Append("\n\nStatements:\n");
		for (var i = 0; i < statements.Count; i++)
			sb.Append("[s").Append(i + 1).Append("] ").Append(statements[i]).Append('\n');
		return sb.ToString();
	}

	/// <summary>The user message of the abstain check.</summary>
	public static string UserPrompt(string question, string answer) => $"Question:\n{question}\n\nAnswer:\n{answer}\n";

	/// <summary>The hash of everything a check sees plus the grader model and the prompt version. A verdict is reused when this matches.</summary>
	/// <param name="check">The check name.</param>
	/// <param name="model">The grader model.</param>
	/// <param name="inputs">What the check sees, in a fixed order: for facts and clean the fact or claim and the answer, for abstain the answerable flag, the question and the answer.</param>
	public static string KeyFor(string check, string model, params string[] inputs) => Hash([check, .. inputs, model, PromptVersion]);

	/// <summary>The hash of what the check sees, without the model and prompt version. A human verdict is reused when this matches.</summary>
	public static string InputKeyFor(string check, params string[] inputs) => Hash([check, .. inputs]);

	/// <summary>The inputs of the facts and clean checks, in key order.</summary>
	public static string[] StatementInputs(string statement, string answer) => [statement, answer];

	/// <summary>The inputs of the abstain check, in key order.</summary>
	public static string[] AbstainInputs(bool answerable, string question, string answer) => [answerable ? "answerable" : "unanswerable", question, answer];

	// each part carries its length, so no two lists of parts write the same text
	private static string Hash(IEnumerable<string> parts) =>
		Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(parts.Select(p => p.Length + ":" + p + "\u0001")))))[..16];

	/// <summary>
	/// Checks <paramref name="statements"/> against <paramref name="answer"/>, up to <see cref="BatchSize"/> to a call. A batch that the model
	/// cannot answer completely is split in half and asked again, down to one statement.
	/// </summary>
	/// <param name="check">Facts or clean.</param>
	/// <param name="answer">The recorded answer.</param>
	/// <param name="statements">The facts or claims.</param>
	/// <param name="cancellationToken">Cancellation.</param>
	public async Task<IReadOnlyList<GradeVerdict>> CheckAsync(
		string check,
		string answer,
		IReadOnlyList<string> statements,
		CancellationToken cancellationToken
	)
	{
		if (check is not (GradeChecks.Facts or GradeChecks.Clean))
			throw new ArgumentOutOfRangeException(nameof(check), check, "Only facts and clean take statements.");
		List<GradeVerdict> all = [];
		for (var i = 0; i < statements.Count; i += BatchSize)
			all.AddRange(await BatchAsync(check, answer, [.. statements.Skip(i).Take(BatchSize)], cancellationToken).ConfigureAwait(false));
		return all;
	}

	/// <summary>Checks whether <paramref name="answer"/> declines to answer <paramref name="question"/>.</summary>
	public async Task<GradeVerdict> AbstainAsync(string question, string answer, CancellationToken cancellationToken)
	{
		var text = await chat.CompleteAsync(SystemPrompt(GradeChecks.Abstain), UserPrompt(question, answer), cancellationToken).ConfigureAwait(false);
		return Parse(text, [""])[0];
	}

	private async Task<IReadOnlyList<GradeVerdict>> BatchAsync(
		string check,
		string answer,
		IReadOnlyList<string> statements,
		CancellationToken cancellationToken
	)
	{
		try
		{
			var text = await chat.CompleteAsync(SystemPrompt(check), UserPrompt(answer, statements), cancellationToken).ConfigureAwait(false);
			return Parse(text, statements);
		}
		catch (Exception e) when (e is JudgeTruncatedException or JudgeFormatException && statements.Count > 1)
		{
			var half = statements.Count / 2;
			List<GradeVerdict> both = [];
			both.AddRange(await BatchAsync(check, answer, [.. statements.Take(half)], cancellationToken).ConfigureAwait(false));
			both.AddRange(await BatchAsync(check, answer, [.. statements.Skip(half)], cancellationToken).ConfigureAwait(false));
			return both;
		}
	}

	/// <summary>Reads the model's answer: a JSON array, possibly inside a code fence, with a verdict for every statement.</summary>
	/// <exception cref="JudgeFormatException">The answer is not JSON, names an unknown statement, or misses one.</exception>
	public static IReadOnlyList<GradeVerdict> Parse(string answer, IReadOnlyList<string> statements)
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
		Dictionary<int, GradeVerdict> byNumber = [];
		foreach (var item in array)
		{
			var label = item?["item"] is JsonValue l && l.TryGetValue<string>(out var text) ? text : null;
			if (label is null || !label.StartsWith('s') || !int.TryParse(label.AsSpan(1), out var n) || n < 1 || n > statements.Count)
				throw new JudgeFormatException($"The answer refers to an unknown statement '{label}'.");
			if (item!["holds"] is not JsonValue h || !h.TryGetValue<bool>(out var holds))
				throw new JudgeFormatException($"The verdict for {label} is not true or false.");
			var reason = item["reason"] is JsonValue r && r.TryGetValue<string>(out var why) ? why : null;
			byNumber[n] = new GradeVerdict(statements[n - 1], holds, reason);
		}

		List<GradeVerdict> result = [];
		for (var i = 1; i <= statements.Count; i++)
		{
			if (!byNumber.TryGetValue(i, out var verdict))
				throw new JudgeFormatException($"The answer has no verdict for s{i}.");
			result.Add(verdict);
		}

		return result;
	}
}

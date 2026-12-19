namespace Nullean.Judy.Cli.Ui;

/// <summary>What the person has answered in the review form. It outlives one run of the form, so they can leave to pick a result and come back.</summary>
internal sealed class ReviewState
{
	/// <summary>0 for a good page, 1 for a bad page, 2 for not sure, null before an answer.</summary>
	public int? Verdict { get; set; }

	/// <summary>The positions ticked in the reason menu of the verdict.</summary>
	public SortedSet<int> Ticked { get; } = [];

	/// <summary>The person's own words.</summary>
	public string Words { get; set; } = "";

	/// <summary>The id of the best result, when they chose one.</summary>
	public string? BestId { get; set; }

	/// <summary>The title of the best result, for display.</summary>
	public string? BestTitle { get; set; }

	/// <summary>True when the person left the form without submitting.</summary>
	public bool Skipped { get; set; }
}

/// <summary>What the review form asks of its caller.</summary>
internal enum ReviewAction
{
	/// <summary>The person submitted the answers.</summary>
	Submit,

	/// <summary>The person wants to choose the best result from the list: show it, then show the form again.</summary>
	Pick,

	/// <summary>The person left without answering.</summary>
	Skip,
}

/// <summary>One row of the form.</summary>
internal enum ReviewRowKind
{
	/// <summary>A choice of verdict.</summary>
	Verdict,

	/// <summary>A reason to tick.</summary>
	Reason,

	/// <summary>The box for the person's own words.</summary>
	Words,

	/// <summary>The row that opens the list of results to choose the best one.</summary>
	Best,

	/// <summary>The button that submits.</summary>
	Submit,
}

/// <summary>A row and, for a verdict or a reason, its position in the menu.</summary>
internal readonly record struct ReviewRow(ReviewRowKind Kind, int Index);

/// <summary>What the review form needs.</summary>
/// <param name="Query">The query the person has just looked at.</param>
/// <param name="State">The answers, edited by the form.</param>
/// <param name="GoodMenu">The reasons offered on a good page. The last entry asks for the person's own words.</param>
/// <param name="BadMenu">The reasons offered on a bad page.</param>
internal sealed record ReviewRequest(string Query, ReviewState State, IReadOnlyList<Choice> GoodMenu, IReadOnlyList<Choice> BadMenu);

/// <summary>
/// The rules of the review form, with no terminal in it. The rows run from the verdict through the reasons, the words box and the best result
/// to the Submit row. Up and Down (or Shift+Tab and Tab) move between rows, so the person can go back and change an answer before they submit.
/// </summary>
internal sealed class ReviewModel(ReviewRequest request)
{
	/// <summary>The three verdicts, in the order of <see cref="ReviewState.Verdict"/>.</summary>
	public static IReadOnlyList<Choice> Verdicts { get; } =
	[
		new("👍 good", "the results are what someone typing this would want", "green"),
		new("👎 bad", "something is wrong with them, even if you cannot say what yet", "red"),
		new("🤷 not sure", "skip this example", "grey"),
	];

	/// <summary>The answers.</summary>
	public ReviewState State => request.State;

	/// <summary>The row that has the cursor.</summary>
	public int Cursor { get; private set; }

	/// <summary>A line to show when a key could not do what it asks, such as submitting before a verdict. Empty otherwise.</summary>
	public string Message { get; private set; } = "";

	/// <summary>The reason menu for the verdict, or empty before one is chosen.</summary>
	public IReadOnlyList<Choice> Menu => State.Verdict switch
	{
		0 => request.GoodMenu,
		1 => request.BadMenu,
		_ => [],
	};

	/// <summary>The rows the form shows now.</summary>
	public IReadOnlyList<ReviewRow> Rows()
	{
		var rows = new List<ReviewRow>();
		for (var i = 0; i < 3; i++)
			rows.Add(new ReviewRow(ReviewRowKind.Verdict, i));
		for (var i = 0; i < Menu.Count; i++)
			rows.Add(new ReviewRow(ReviewRowKind.Reason, i));
		if (State.Verdict is 0 or 1)
			rows.Add(new ReviewRow(ReviewRowKind.Words, 0));
		if (State.Verdict == 0)
			rows.Add(new ReviewRow(ReviewRowKind.Best, 0));
		rows.Add(new ReviewRow(ReviewRowKind.Submit, 0));
		return rows;
	}

	/// <summary>The row that has the cursor.</summary>
	public ReviewRow Current => Rows()[Math.Min(Cursor, Rows().Count - 1)];

	/// <summary>Applies one key. Returns what the caller must do, or null to keep going.</summary>
	public ReviewAction? OnKey(ConsoleKeyInfo key)
	{
		Message = "";
		var rows = Rows();
		Cursor = Math.Min(Cursor, rows.Count - 1);
		var row = rows[Cursor];
		switch (key.Key)
		{
			case ConsoleKey.Escape:
				State.Skipped = true;
				return ReviewAction.Skip;
			case ConsoleKey.UpArrow:
				Cursor = Math.Max(0, Cursor - 1);
				return null;
			case ConsoleKey.DownArrow:
				Cursor = Math.Min(rows.Count - 1, Cursor + 1);
				return null;
			case ConsoleKey.Tab:
				Cursor = key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? Math.Max(0, Cursor - 1) : Math.Min(rows.Count - 1, Cursor + 1);
				return null;
			case ConsoleKey.Backspace:
				if (row.Kind == ReviewRowKind.Words && State.Words.Length > 0)
					State.Words = State.Words[..^1];
				else if (row.Kind == ReviewRowKind.Best)
				{
					State.BestId = null;
					State.BestTitle = null;
				}

				return null;
			case ConsoleKey.Enter:
			case ConsoleKey.Spacebar when row.Kind != ReviewRowKind.Words:
				return Activate(row, key.Key == ConsoleKey.Enter);
		}

		if (row.Kind == ReviewRowKind.Words && !char.IsControl(key.KeyChar) && key.KeyChar != '\0')
			State.Words += key.KeyChar;
		return null;
	}

	private ReviewAction? Activate(ReviewRow row, bool enter)
	{
		switch (row.Kind)
		{
			case ReviewRowKind.Verdict:
				if (State.Verdict != row.Index)
				{
					State.Verdict = row.Index;
					// the reasons belong to the verdict, and the best result only to a good page
					State.Ticked.Clear();
					if (row.Index != 0)
					{
						State.BestId = null;
						State.BestTitle = null;
					}
				}

				if (enter)
					// on to the reasons, or, for "not sure", straight to Submit
					Cursor = row.Index == 2 ? Rows().Count - 1 : 3;
				return null;
			case ReviewRowKind.Reason:
				if (!State.Ticked.Add(row.Index))
					State.Ticked.Remove(row.Index);
				return null;
			case ReviewRowKind.Words:
				Cursor = Math.Min(Rows().Count - 1, Cursor + 1);
				return null;
			case ReviewRowKind.Best:
				return ReviewAction.Pick;
			default:
				if (State.Verdict is null)
				{
					Message = "Say whether the page is good or bad first.";
					Cursor = 0;
					return null;
				}

				return ReviewAction.Submit;
		}
	}
}

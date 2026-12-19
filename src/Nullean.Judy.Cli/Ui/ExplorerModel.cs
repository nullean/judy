using Nullean.Judy.Running;

namespace Nullean.Judy.Cli.Ui;

/// <summary>Where the keys go in the live explorer.</summary>
internal enum ExplorerFocus
{
	/// <summary>The person is typing the query.</summary>
	Query,

	/// <summary>The person is moving through the rows.</summary>
	Table,
}

/// <summary>What the caller of <see cref="ExplorerModel.OnKey"/> must do next.</summary>
internal enum ExplorerAction
{
	/// <summary>Redraw only.</summary>
	None,

	/// <summary>The query changed: search again after a short pause.</summary>
	Search,

	/// <summary>The person paged past the last fetched result: fetch more.</summary>
	More,

	/// <summary>A row was chosen: <see cref="ExplorerModel.Picked"/> holds it.</summary>
	Pick,

	/// <summary>The person has seen enough of the results for the query (look mode).</summary>
	Done,

	/// <summary>The person gave up on this example.</summary>
	Skip,
}

/// <summary>
/// The state and the keys of the live explorer, with no terminal in it, so the rules can be tested. Typing edits the query. Tab or Down moves to the rows,
/// Up and Down move the highlight, Left and Right (or PageUp and PageDown) change the page, Enter on a row picks it, and Esc goes back to the query,
/// or skips the example from the query.
/// </summary>
internal sealed class ExplorerModel(int pageSize, bool lookOnly = false, bool fixedQuery = false)
{
	/// <summary>The query as typed so far.</summary>
	public string Query { get; private set; } = "";

	/// <summary>Where the keys go.</summary>
	public ExplorerFocus Focus { get; private set; } = ExplorerFocus.Query;

	/// <summary>The page shown, from 0.</summary>
	public int Page { get; private set; }

	/// <summary>The highlighted row on the page, from 0.</summary>
	public int Selected { get; private set; }

	/// <summary>Everything fetched for the query so far.</summary>
	public IReadOnlyList<Hit> Hits { get; private set; } = [];

	/// <summary>True when the search has no more than <see cref="Hits"/>.</summary>
	public bool Exhausted { get; private set; } = true;

	/// <summary>The row the person chose, after <see cref="ExplorerAction.Pick"/>.</summary>
	public Hit? Picked { get; private set; }

	/// <summary>How many pages the fetched hits make.</summary>
	public int PageCount => Math.Max(1, (Hits.Count + pageSize - 1) / pageSize);

	/// <summary>The index of the first hit on the page.</summary>
	public int From => Page * pageSize;

	/// <summary>How many rows the page has.</summary>
	public int RowsOnPage => Math.Max(0, Math.Min(pageSize, Hits.Count - From));

	/// <summary>Starts with a query already typed, for picking among its results.</summary>
	public void Start(string query, ExplorerFocus focus)
	{
		Query = query;
		Focus = focus;
	}

	/// <summary>Takes the results of a search. <paramref name="more"/> keeps the person's place and moves to the next page, as paging past the end asked.</summary>
	public void SetHits(IReadOnlyList<Hit> hits, bool exhausted, bool more = false)
	{
		var grew = hits.Count > Hits.Count;
		Hits = hits;
		Exhausted = exhausted;
		if (!more)
		{
			Page = 0;
			Selected = 0;
			return;
		}

		if (grew)
			Page = Math.Min(PageCount - 1, Page + 1);
		Selected = Math.Min(Selected, Math.Max(0, RowsOnPage - 1));
	}

	/// <summary>Applies one key.</summary>
	public ExplorerAction OnKey(ConsoleKeyInfo key)
	{
		if (fixedQuery)
		{
			// the query is set and only the rows are chosen from: Esc means none of them, and nothing edits the query
			Focus = ExplorerFocus.Table;
			if (key.Key == ConsoleKey.Escape)
				return ExplorerAction.Skip;
			if (
				key.Key is ConsoleKey.Tab or ConsoleKey.Backspace ||
				(!char.IsControl(key.KeyChar) && key.KeyChar != '\0' &&
					key.Key is not (ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.PageUp or ConsoleKey.PageDown or ConsoleKey.Enter))
			)
				return ExplorerAction.None;
		}

		switch (key.Key)
		{
			case ConsoleKey.Escape:
				if (Focus == ExplorerFocus.Table)
				{
					Focus = ExplorerFocus.Query;
					return ExplorerAction.None;
				}

				return ExplorerAction.Skip;
			case ConsoleKey.Tab:
				Focus = !lookOnly && Focus == ExplorerFocus.Query && Hits.Count > 0 ? ExplorerFocus.Table : ExplorerFocus.Query;
				return ExplorerAction.None;
			case ConsoleKey.Enter:
				if (lookOnly)
					return Query.Trim().Length > 0 ? ExplorerAction.Done : ExplorerAction.None;
				if (Focus == ExplorerFocus.Query)
				{
					// Enter in the query box locks the query and moves to the rows
					if (Hits.Count > 0)
						Focus = ExplorerFocus.Table;
					return ExplorerAction.None;
				}

				if (RowsOnPage == 0)
					return ExplorerAction.None;
				Picked = Hits[From + Selected];
				return ExplorerAction.Pick;
			case ConsoleKey.LeftArrow or ConsoleKey.PageUp:
				return Move(-1);
			case ConsoleKey.RightArrow or ConsoleKey.PageDown:
				return Move(1);
			case ConsoleKey.DownArrow:
				if (Focus == ExplorerFocus.Query)
				{
					if (Hits.Count > 0 && !lookOnly)
						Focus = ExplorerFocus.Table;
					return ExplorerAction.None;
				}

				if (Selected < RowsOnPage - 1)
				{
					Selected++;
					return ExplorerAction.None;
				}

				return Move(1);
			case ConsoleKey.UpArrow:
				if (Focus == ExplorerFocus.Query)
					return ExplorerAction.None;
				if (Selected > 0)
				{
					Selected--;
					return ExplorerAction.None;
				}

				if (Page == 0)
				{
					if (!fixedQuery)
						Focus = ExplorerFocus.Query;
					return ExplorerAction.None;
				}

				Move(-1);
				Selected = Math.Max(0, RowsOnPage - 1);
				return ExplorerAction.None;
			case ConsoleKey.Backspace:
				Focus = ExplorerFocus.Query;
				if (Query.Length == 0)
					return ExplorerAction.None;
				Query = Query[..^1];
				return ExplorerAction.Search;
		}

		if (key.KeyChar == '\u0015')
		{
			Query = "";
			Focus = ExplorerFocus.Query;
			return ExplorerAction.Search;
		}

		if (char.IsControl(key.KeyChar) || key.KeyChar == '\0')
			return ExplorerAction.None;
		// typing from the rows goes back to the query
		Focus = ExplorerFocus.Query;
		Query += key.KeyChar;
		return ExplorerAction.Search;
	}

	private ExplorerAction Move(int pages)
	{
		if (pages > 0 && Page >= PageCount - 1)
			return !Exhausted && Hits.Count > 0 ? ExplorerAction.More : ExplorerAction.None;
		Page = Math.Clamp(Page + pages, 0, PageCount - 1);
		Selected = Math.Min(Selected, Math.Max(0, RowsOnPage - 1));
		if (pages > 0 && Focus == ExplorerFocus.Table)
			Selected = 0;
		return ExplorerAction.None;
	}
}

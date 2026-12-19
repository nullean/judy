using AwesomeAssertions;
using Nullean.Judy.Cli.Ui;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

/// <summary>The keys of the live explorer, without a terminal: typing, Tab, arrows, paging, Enter and Esc.</summary>
public class ExplorerModelTests
{
	private static ConsoleKeyInfo K(ConsoleKey key, char c = '\0') => new(c, key, false, false, false);

	private static ConsoleKeyInfo Ch(char c) => K(ConsoleKey.A, c);

	private static List<Hit> Hits(int n) => [.. Enumerable.Range(1, n).Select(i => new Hit($"d{i}", "t" + i, null, null))];

	private static ExplorerModel Loaded(int hits, bool exhausted = true, int pageSize = 10)
	{
		var model = new ExplorerModel(pageSize);
		model.OnKey(Ch('b'));
		model.SetHits(Hits(hits), exhausted);
		return model;
	}

	[Test]
	public void Typing_edits_the_query_and_asks_for_a_new_search_and_backspace_removes_a_character()
	{
		var model = new ExplorerModel(10);

		model.OnKey(Ch('b')).Should().Be(ExplorerAction.Search);
		model.OnKey(Ch('u')).Should().Be(ExplorerAction.Search);
		model.Query.Should().Be("bu");
		model.OnKey(K(ConsoleKey.Backspace, '\b')).Should().Be(ExplorerAction.Search);
		model.Query.Should().Be("b");
		model.OnKey(K(ConsoleKey.Backspace, '\b'));
		model.OnKey(K(ConsoleKey.Backspace, '\b')).Should().Be(ExplorerAction.None, "there is nothing left to remove");
	}

	[Test]
	public void Ctrl_U_clears_the_query()
	{
		var model = Loaded(3);
		model.OnKey(Ch('u'));

		model.OnKey(K(ConsoleKey.U, '\u0015')).Should().Be(ExplorerAction.Search);

		model.Query.Should().BeEmpty();
	}

	[Test]
	public void Tab_and_Enter_in_the_query_move_to_the_rows_only_when_there_are_rows()
	{
		var empty = new ExplorerModel(10);
		empty.OnKey(Ch('b'));
		empty.OnKey(K(ConsoleKey.Tab, '\t'));
		empty.Focus.Should().Be(ExplorerFocus.Query);

		var tab = Loaded(3);
		tab.OnKey(K(ConsoleKey.Tab, '\t')).Should().Be(ExplorerAction.None);
		tab.Focus.Should().Be(ExplorerFocus.Table);

		var enter = Loaded(3);
		enter.OnKey(K(ConsoleKey.Enter, '\r')).Should().Be(ExplorerAction.None, "Enter in the query locks it and does not pick");
		enter.Focus.Should().Be(ExplorerFocus.Table);
		enter.Picked.Should().BeNull();
	}

	[Test]
	public void Enter_on_a_row_picks_the_highlighted_hit_and_the_arrows_move_the_highlight()
	{
		var model = Loaded(5);
		model.OnKey(K(ConsoleKey.Tab, '\t'));
		model.OnKey(K(ConsoleKey.DownArrow));
		model.OnKey(K(ConsoleKey.DownArrow));
		model.OnKey(K(ConsoleKey.UpArrow));

		model.OnKey(K(ConsoleKey.Enter, '\r')).Should().Be(ExplorerAction.Pick);

		model.Picked!.Id.Should().Be("d2");
	}

	[Test]
	public void The_arrows_page_through_the_hits_and_pick_from_the_page_shown()
	{
		var model = Loaded(25);
		model.OnKey(K(ConsoleKey.RightArrow));
		model.OnKey(K(ConsoleKey.RightArrow));
		model.Page.Should().Be(2);
		model.OnKey(K(ConsoleKey.LeftArrow));
		model.Page.Should().Be(1);
		model.OnKey(K(ConsoleKey.Tab, '\t'));

		model.OnKey(K(ConsoleKey.Enter, '\r'));

		model.Picked!.Id.Should().Be("d11");
	}

	[Test]
	public void Down_past_the_last_row_goes_to_the_next_page_and_Up_past_the_first_goes_back()
	{
		var model = Loaded(25);
		model.OnKey(K(ConsoleKey.Tab, '\t'));
		for (var i = 0; i < 10; i++)
			model.OnKey(K(ConsoleKey.DownArrow));
		model.Page.Should().Be(1);
		model.Selected.Should().Be(0);

		model.OnKey(K(ConsoleKey.UpArrow));

		model.Page.Should().Be(0);
		model.Selected.Should().Be(9);
	}

	[Test]
	public void Paging_past_the_last_fetched_page_asks_for_more_unless_the_search_is_exhausted()
	{
		var more = Loaded(30, exhausted: false);
		more.OnKey(K(ConsoleKey.RightArrow));
		more.OnKey(K(ConsoleKey.RightArrow));
		more.OnKey(K(ConsoleKey.RightArrow)).Should().Be(ExplorerAction.More);

		more.SetHits(Hits(90), exhausted: false, more: true);
		more.Page.Should().Be(3);

		var done = Loaded(30);
		done.OnKey(K(ConsoleKey.RightArrow));
		done.OnKey(K(ConsoleKey.RightArrow));
		done.OnKey(K(ConsoleKey.RightArrow)).Should().Be(ExplorerAction.None);
		done.Page.Should().Be(2);
	}

	[Test]
	public void Esc_goes_from_the_rows_to_the_query_and_from_the_query_skips()
	{
		var model = Loaded(3);
		model.OnKey(K(ConsoleKey.Tab, '\t'));

		model.OnKey(K(ConsoleKey.Escape)).Should().Be(ExplorerAction.None);
		model.Focus.Should().Be(ExplorerFocus.Query);
		model.OnKey(K(ConsoleKey.Escape)).Should().Be(ExplorerAction.Skip);
	}

	[Test]
	public void Typing_from_the_rows_returns_to_the_query_and_searches_again()
	{
		var model = Loaded(3);
		model.OnKey(K(ConsoleKey.Tab, '\t'));

		model.OnKey(Ch('x')).Should().Be(ExplorerAction.Search);

		model.Focus.Should().Be(ExplorerFocus.Query);
		model.Query.Should().Be("bx");
	}

	[Test]
	public void Up_from_the_first_row_of_the_first_page_returns_to_the_query()
	{
		var model = Loaded(3);
		model.OnKey(K(ConsoleKey.Tab, '\t'));

		model.OnKey(K(ConsoleKey.UpArrow));

		model.Focus.Should().Be(ExplorerFocus.Query);
	}

	[Test]
	public void New_hits_for_a_new_query_start_on_the_first_page()
	{
		var model = Loaded(25);
		model.OnKey(K(ConsoleKey.RightArrow));
		model.OnKey(Ch('u'));

		model.SetHits(Hits(12), exhausted: true);

		model.Page.Should().Be(0);
		model.Selected.Should().Be(0);
	}

	[Test]
	public void In_look_mode_Enter_says_the_person_has_seen_enough_and_Tab_does_not_move_to_the_rows()
	{
		var model = new ExplorerModel(10, lookOnly: true);
		model.OnKey(K(ConsoleKey.Enter, '\r')).Should().Be(ExplorerAction.Skip, "there is no query yet");
		model.OnKey(Ch('b'));
		model.SetHits(Hits(3), exhausted: true);

		model.OnKey(K(ConsoleKey.Tab, '\t'));
		model.Focus.Should().Be(ExplorerFocus.Query);
		model.OnKey(K(ConsoleKey.DownArrow));
		model.Focus.Should().Be(ExplorerFocus.Query);
		model.OnKey(K(ConsoleKey.RightArrow));
		model.OnKey(K(ConsoleKey.Enter, '\r')).Should().Be(ExplorerAction.Done);
		model.Picked.Should().BeNull();
	}

	[Test]
	public void A_model_started_with_a_query_and_the_rows_in_focus_picks_with_Enter()
	{
		var model = new ExplorerModel(10);
		model.Start("bulk", ExplorerFocus.Table);
		model.SetHits(Hits(4), exhausted: true);
		model.OnKey(K(ConsoleKey.DownArrow));

		model.OnKey(K(ConsoleKey.Enter, '\r')).Should().Be(ExplorerAction.Pick);

		model.Query.Should().Be("bulk");
		model.Picked!.Id.Should().Be("d2");
	}

	[Test]
	public void With_a_fixed_query_Esc_means_none_and_typing_never_changes_the_query()
	{
		var model = new ExplorerModel(10, fixedQuery: true);
		model.Start("bulk", ExplorerFocus.Table);
		model.SetHits(Hits(3), exhausted: true);

		model.OnKey(Ch('x')).Should().Be(ExplorerAction.None);
		model.OnKey(K(ConsoleKey.Backspace, '\b')).Should().Be(ExplorerAction.None);
		model.OnKey(K(ConsoleKey.Tab, '\t')).Should().Be(ExplorerAction.None);
		model.OnKey(K(ConsoleKey.UpArrow)).Should().Be(ExplorerAction.None);
		model.Query.Should().Be("bulk");
		model.Focus.Should().Be(ExplorerFocus.Table);

		model.OnKey(K(ConsoleKey.DownArrow));
		model.OnKey(K(ConsoleKey.Enter, '\r')).Should().Be(ExplorerAction.Pick);
		model.Picked!.Id.Should().Be("d2");
		model.OnKey(K(ConsoleKey.Escape)).Should().Be(ExplorerAction.Skip);
	}

	[Test]
	public void Paragraphs_wrap_at_the_width_and_keep_their_line_breaks()
	{
		RichUi.Wrap("one two three four five\nsix", 12).Should().Equal("one two", "three four", "five", "six");
		RichUi.Wrap("short", 40).Should().Equal("short");
	}
}

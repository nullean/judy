using AwesomeAssertions;
using Nullean.Judy.Yaml;

namespace Nullean.Judy.Tests;

public class YamlTests
{
	[Test]
	public void Parses_maps_lists_and_scalars_with_lines()
	{
		var root = (YamlMap)YamlText.Parse("a: 1\nb:\n  - x\n  - y\nc:\n  d: true\n");

		root["a"].AsInt("a").Should().Be(1);
		root["b"].AsStringList("b").Should().Equal("x", "y");
		root["c"].AsMap("c")!["d"].AsBool("d").Should().BeTrue();
		root["b"]!.Line.Should().Be(3); // a block sequence starts at its first dash
	}

	[Test]
	public void Quoted_scalars_stay_strings_and_null_is_null()
	{
		var root = (YamlMap)YamlText.Parse("a: \"1\"\nb: ~\nc:\n");

		((YamlScalar)root["a"]!).IsString.Should().BeTrue();
		root["b"].AsString("b").Should().BeNull();
		root["c"].AsString("c").Should().BeNull();
	}

	[Test]
	public void A_repeated_key_is_an_error_naming_the_line() =>
		new Action(() => YamlText.Parse("a: 1\nb: 2\na: 3\n")).Should().Throw<FormatException>().WithMessage("*'a'*line 3*");

	[Test]
	public void A_wrong_type_names_the_field_and_line()
	{
		var root = (YamlMap)YamlText.Parse("k: ten\n");
		new Action(() => root["k"].AsInt("k")).Should().Throw<FormatException>().WithMessage("k (line 1) must be an integer.");
	}

	[Test]
	public void Anchors_and_aliases_resolve()
	{
		var root = (YamlMap)YamlText.Parse("a: &x [1, 2]\nb: *x\n");
		root["b"].AsStringList("b").Should().Equal("1", "2");
	}

	[Test]
	public void Writes_and_reads_back_the_same_tree()
	{
		var tricky = new[]
		{
			"plain",
			"has: colon",
			"with \"quotes\"",
			"multi\nline",
			"true",
			"123",
			"",
			"  padded ",
			"#hash",
			"/docs/a-b_c",
			"ndcg@10",
			"ünïcode"
		};
		var seq = new YamlSeq();
		foreach (var value in tricky)
			seq.Add(value);
		var root = new YamlMap()
			.Add("list", seq)
			.Add("number", 0.7123456)
			.Add("flag", true)
			.Add("nested", new YamlMap().Add("ndcg@10", 0.5).Add("empty-list", new YamlSeq()))
			.Add("items", new YamlSeq().Add(new YamlMap().Add("id", "a").Add("n", 1)).Add(new YamlMap().Add("id", "b").Add("n", 2)));

		var text = YamlText.Write(root);
		var back = (YamlMap)YamlText.Parse(text);

		back["list"].AsStringList("list").Should().Equal(tricky);
		back["number"].AsDouble("number").Should().Be(0.7123);
		back["flag"].AsBool("flag").Should().BeTrue();
		back["nested"].AsMap("nested")!["ndcg@10"].AsDouble("x").Should().Be(0.5);
		back["items"].AsSeq("items")!.Items.Select(i => i.AsMap("i")!["id"].AsString("id")).Should().Equal("a", "b");
	}

	[Test]
	public void Strings_that_look_like_other_types_are_quoted()
	{
		var text = YamlText.Write(new YamlMap().Add("a", "true").Add("b", "123").Add("c", "null"));
		text.Should().Contain("a: \"true\"").And.Contain("b: \"123\"").And.Contain("c: \"null\"");
	}
}

using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Import;
using Nullean.Judy.Model;

namespace Nullean.Judy.Tests;

public class WandsTests
{
	private const string Queries = "query_id\tquery\tquery_class\n0\tsalon chair\tMassage Chairs\n1\tsmart coffee table\tCoffee & Cocktail Tables\n";
	private const string Labels = "id\tquery_id\tproduct_id\tlabel\n0\t0\t25434\tExact\n1\t0\t12088\tIrrelevant\n2\t0\t7\tPartial\n3\t1\t7\tExact\n";

	[Test]
	public void Labels_become_grades_3_1_and_0_keyed_by_product_id()
	{
		var set = Wands.ToSet(Queries, Labels);

		set.Queries.Select(q => q.Id).Should().Equal("0", "1");
		set.Queries[0].Q.Should().Be("salon chair");
		set.Queries[0].Ratings.Select(r => (r.Key, r.Value)).Should().Equal(("25434", 3), ("12088", 0), ("7", 1));
		set.Queries[1].Ratings.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, int>("7", 3));
		set.Description.Should().Contain("MIT");
	}

	[Test]
	public void A_product_labelled_twice_for_a_query_collapses_to_the_higher_grade_in_either_order()
	{
		var a = Wands.ToSet(
			Queries,
			"id\tquery_id\tproduct_id\tlabel\n0\t0\t5\tPartial\n1\t0\t5\tExact\n2\t0\t6\tExact\n3\t0\t6\tExact\n",
			out var dupA,
			out var confA
		);
		var b = Wands.ToSet(Queries, "id\tquery_id\tproduct_id\tlabel\n0\t0\t5\tExact\n1\t0\t5\tPartial\n", out _, out var confB);

		a.Queries[0].Ratings.Select(r => (r.Key, r.Value)).Should().Equal(("5", 3), ("6", 3));
		(dupA, confA).Should().Be((2, 1));
		b.Queries[0].Ratings.Should().ContainSingle().Which.Value.Should().Be(3);
		confB.Should().Be(1);
	}

	[Test]
	public void The_set_survives_a_yaml_round_trip_with_numeric_ids_as_keys()
	{
		var set = Wands.ToSet(Queries, Labels);

		var back = JudgementSet.Parse(set.ToYaml());

		back.Queries.Select(q => q.Id).Should().Equal("0", "1");
		back.Queries[0].Ratings.Select(r => (r.Key, r.Value)).Should().Equal(("25434", 3), ("12088", 0), ("7", 1));
	}

	[Test]
	public void Bad_input_is_reported_with_the_file_and_line()
	{
		var unknown = () => Wands.ToSet(Queries, "id\tquery_id\tproduct_id\tlabel\n0\t0\t1\tMaybe\n");
		unknown.Should().Throw<FormatException>().WithMessage("*Maybe*");
		var columns = () => Wands.ToSet(Queries, "id\tquery_id\tproduct_id\tlabel\n0\t0\t1\n");
		columns.Should().Throw<FormatException>().WithMessage("label.csv line 2*expected 4*found 3*");
		var orphan = () => Wands.ToSet(Queries, "id\tquery_id\tproduct_id\tlabel\n0\t99\t1\tExact\n");
		orphan.Should().Throw<FormatException>().WithMessage("*query 99*");
	}

	[Test]
	public void Products_become_bulk_actions_with_numbers_and_empty_fields_left_out()
	{
		var products = "product_id\tproduct_name\tproduct_class\tcategory hierarchy\tproduct_description\tproduct_features\trating_count\taverage_rating\treview_count\n" +
			"0\tsolid wood bed\tBeds\tFurniture / Beds & Headboards\tgood \"sleep\"\t\t12.0\t4.5\t3.0\n" + "1\tlamp\t\t\t\t\t\t\t\n";

		var lines = Wands.ToBulk(products).ToList();

		lines.Should().HaveCount(4);
		lines[0].Should().Be("""{"index":{"_id":"0"}}""");
		var doc = JsonNode.Parse(lines[1])!;
		doc["product_id"]!.GetValue<string>().Should().Be("0");
		doc["category_hierarchy"]!.GetValue<string>().Should().Be("Furniture / Beds & Headboards");
		doc["product_description"]!.GetValue<string>().Should().Be("good \"sleep\"");
		doc["average_rating"]!.GetValue<double>().Should().Be(4.5);
		((JsonObject)doc).ContainsKey("product_features").Should().BeFalse();
		var bare = JsonNode.Parse(lines[3])!.AsObject();
		bare.Select(p => p.Key).Should().Equal("product_id", "product_name");
	}

	[Test]
	public void The_import_command_writes_the_set_and_the_bulk_file()
	{
		var dir = Directory.CreateTempSubdirectory("judy-wands-").FullName;
		try
		{
			File.WriteAllText(Path.Combine(dir, "query.csv"), Queries);
			File.WriteAllText(Path.Combine(dir, "label.csv"), Labels);
			File.WriteAllText(
				Path.Combine(dir, "product.csv"),
				"product_id\tproduct_name\tproduct_class\tcategory hierarchy\tproduct_description\tproduct_features\trating_count\taverage_rating\treview_count\n7\tchair\tChairs\t\t\t\t1\t2\t3\n"
			);
			var output = new StringWriter();

			var code = new JudyCli(output, new StringWriter(), dir, _ => null).ImportWands(".", "out");

			code.Should().Be(ExitCode.Ok);
			output.ToString().Should().Contain("2 queries, 4 judgements").And.Contain("1 products");
			File.ReadAllLines(Path.Combine(dir, "out", "wands.products.ndjson")).Should().HaveCount(2);
			JudgementSet.Load(Path.Combine(dir, "out", "wands.judgements.yaml")).Queries.Should().HaveCount(2);

			var missing = new JudyCli(output, new StringWriter(), dir, _ => null).ImportWands("nowhere", null);
			missing.Should().Be(ExitCode.Usage);
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}
}

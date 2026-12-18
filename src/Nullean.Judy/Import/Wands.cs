using System.Globalization;
using System.Text.Json;
using Nullean.Judy.Model;

namespace Nullean.Judy.Import;

/// <summary>
/// Reads WANDS, Wayfair's product search relevance dataset (MIT licensed): tab-separated <c>query.csv</c>, <c>label.csv</c> and
/// <c>product.csv</c>. Exact becomes grade 3, Partial grade 1 and Irrelevant grade 0, so an ideal ranking puts exact matches first.
/// </summary>
public static class Wands
{
	/// <summary>The WANDS commit judy was built against, so a download gives the same data every time.</summary>
	public const string DefaultCommit = "3b74dcf4ba29ab8ff3e6a50b5b09fc627cb882b5";

	/// <summary>The three files of the dataset, as text.</summary>
	/// <param name="Queries">query.csv.</param>
	/// <param name="Labels">label.csv.</param>
	/// <param name="Products">product.csv.</param>
	public sealed record Source(string Queries, string Labels, string Products);

	/// <summary>Where a dataset file lives for a commit, tag or branch.</summary>
	public static string Url(string commit, string file) => $"https://raw.githubusercontent.com/wayfair/WANDS/{commit}/dataset/{file}";

	/// <summary>Downloads query.csv, label.csv and product.csv at a commit (a SHA, tag or branch).</summary>
	/// <exception cref="FormatException">The commit is not a plausible git ref, or the dataset has no such commit.</exception>
	/// <exception cref="HttpRequestException">GitHub could not be reached or answered with an error.</exception>
	public static async Task<Source> DownloadAsync(HttpClient http, string commit, CancellationToken cancellationToken)
	{
		if (commit.Length == 0 || !commit.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/'))
			throw new FormatException($"'{commit}' is not a git commit, tag or branch name.");

		async Task<string> Get(string file)
		{
			using var response = await http.GetAsync(Url(commit, file), cancellationToken).ConfigureAwait(false);
			if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
				throw new FormatException($"WANDS has no {file} at '{commit}'. Pass --commit with a commit, tag or branch of github.com/wayfair/WANDS.");
			response.EnsureSuccessStatusCode();
			return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		}

		var queries = Get("query.csv");
		var labels = Get("label.csv");
		var products = Get("product.csv");
		return new Source(await queries.ConfigureAwait(false), await labels.ConfigureAwait(false), await products.ConfigureAwait(false));
	}

	/// <summary>The grade for a label.</summary>
	/// <exception cref="FormatException">The label is not Exact, Partial or Irrelevant.</exception>
	public static int Grade(string label) => label switch
	{
		"Exact" => 3,
		"Partial" => 1,
		"Irrelevant" => 0,
		_ => throw new FormatException($"Unknown WANDS label '{label}'; expected Exact, Partial or Irrelevant."),
	};

	/// <summary>Builds the judgement set from the query and label files. Ratings are keyed by the product id.</summary>
	/// <exception cref="FormatException">A row does not have the expected columns.</exception>
	public static JudgementSet ToSet(string queries, string labels, string name = "wands", int k = 10) => ToSet(queries, labels, out _, out _, name, k);

	/// <summary>
	/// Builds the judgement set, collapsing a product labelled more than once for the same query. The real files contain such
	/// repeats, a few with different labels; the higher grade is kept so the result does not depend on row order.
	/// </summary>
	/// <param name="queries">query.csv.</param>
	/// <param name="labels">label.csv.</param>
	/// <param name="duplicates">How many repeated (query, product) pairs were collapsed.</param>
	/// <param name="conflicts">How many of those carried different grades.</param>
	/// <param name="name">The set's name.</param>
	/// <param name="k">The depth to measure at.</param>
	public static JudgementSet ToSet(string queries, string labels, out int duplicates, out int conflicts, string name = "wands", int k = 10)
	{
		var text = new Dictionary<string, string>(StringComparer.Ordinal);
		List<string> order = [];
		foreach (var (line, row) in Rows(queries, 3, "query.csv"))
		{
			if (row[0] == "query_id")
				continue;
			text[row[0]] = row[1];
			order.Add(row[0]);
		}

		var ratings = order.ToDictionary(id => id, _ => new List<KeyValuePair<string, int>>(), StringComparer.Ordinal);
		var position = new Dictionary<(string Query, string Product), int>();
		duplicates = 0;
		conflicts = 0;
		foreach (var (line, row) in Rows(labels, 4, "label.csv"))
		{
			if (row[0] == "id")
				continue;
			if (!ratings.TryGetValue(row[1], out var list))
				throw new FormatException($"label.csv line {line}: query {row[1]} is not in query.csv.");
			var grade = Grade(row[3]);
			if (position.TryGetValue((row[1], row[2]), out var at))
			{
				duplicates++;
				if (list[at].Value != grade)
					conflicts++;
				list[at] = new(row[2], Math.Max(list[at].Value, grade));
				continue;
			}

			position[(row[1], row[2])] = list.Count;
			list.Add(new(row[2], grade));
		}

		return new JudgementSet
		{
			Name = name,
			Description = "WANDS, the Wayfair ANnotation Dataset (MIT). Exact is grade 3, Partial grade 1, Irrelevant grade 0.",
			K = k,
			Queries = [.. order.Select(id => new JudgedQuery { Id = id, Q = text[id], Ratings = ratings[id] })],
		};
	}

	private const string SourceFields = "[\"product_id\",\"product_name\",\"product_class\",\"product_description\"]";
	private const string TextQuery =
		"{\"multi_match\":{\"query\":\"{{query}}\",\"fields\":[\"product_name^3\",\"product_class^2\",\"category_hierarchy\",\"product_description\",\"product_features\"]}}";
	private const string SemanticQuery = "{\"semantic\":{\"field\":\"product_semantic\",\"query\":\"{{query}}\"}}";

	/// <summary>The files that let judy run the WANDS example on a Turbopuffer namespace: a <c>judy.yaml</c> with a lexical target and its request.</summary>
	/// <param name="ns">The namespace the products are loaded into.</param>
	/// <param name="semantic">Whether the namespace has the embedded <c>product_semantic</c> attribute, which adds a semantic and a hybrid target.</param>
	public static IReadOnlyList<(string Path, string Content)> TurbopufferStarterFiles(string ns, bool semantic = false)
	{
		var yaml = new System.Text.StringBuilder();
		yaml.AppendLine("# judy's configuration for the WANDS example (github.com/wayfair/WANDS, MIT), written by `judy import wands --backend turbopuffer`.");
		yaml.AppendLine("# Set TURBOPUFFER_REGION and TURBOPUFFER_API_KEY for the namespace the products were loaded into, then run: judy improve --run");
		yaml.AppendLine("connections:");
		yaml.AppendLine("  live: {backend: turbopuffer, region: \"env:TURBOPUFFER_REGION\", api_key: \"env:TURBOPUFFER_API_KEY\"}");
		yaml.AppendLine("targets:");
		yaml.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  lexical: {{tpuf: {{connection: live, namespace: {ns}, file: queries/lexical.json}}}}"));
		if (semantic)
		{
			yaml.AppendLine(
				string.Create(CultureInfo.InvariantCulture, $"  semantic: {{tpuf: {{connection: live, namespace: {ns}, file: queries/semantic.json}}}}")
			);
			yaml.AppendLine(
				string.Create(CultureInfo.InvariantCulture, $"  hybrid: {{tpuf: {{connection: live, namespace: {ns}, file: queries/hybrid.json}}}}")
			);
		}

		yaml.AppendLine("docs: {id: _id, title: product_name, text: [product_description]}");
		const string attributes = "\"include_attributes\":[\"product_name\",\"product_description\"]";
		const string ann = "[\"product_semantic\",\"ANN\",[\"Embed\",\"{{query}}\"]]";
		const string request = "{\"rank_by\":[\"Sum\",[[\"Product\",3,[\"product_name\",\"BM25\",\"{{query}}\"]],[\"Product\",2,[\"product_class\",\"BM25\",\"{{query}}\"]]," +
			"[\"category_hierarchy\",\"BM25\",\"{{query}}\"],[\"product_description\",\"BM25\",\"{{query}}\"],[\"product_features\",\"BM25\",\"{{query}}\"]]]," +
			"\"limit\":\"{{size}}\",\"include_attributes\":[\"product_name\",\"product_description\"]}\n";
		List<(string, string)> files = [("judy.yaml", yaml.ToString()), ("queries/lexical.json", request)];
		if (semantic)
		{
			files.Add(("queries/semantic.json", $"{{\"rank_by\":{ann},\"limit\":\"{{{{size}}}}\",{attributes}}}\n"));
			var lexical = request[request.IndexOf("\"rank_by\":", StringComparison.Ordinal)..request.IndexOf(",\"limit\"", StringComparison.Ordinal)];
			files.Add(
				("queries/hybrid.json", $"{{\"queries\":[{{{lexical},\"limit\":\"{{{{size}}}}\",{attributes}}},{{\"rank_by\":{ann},\"limit\":\"{{{{size}}}}\",{attributes}}}],\"rerank_by\":[\"RRF\"]}}\n")
			);
		}

		return files;
	}

	/// <summary>The files that let judy run the WANDS example the moment it is loaded: a <c>judy.yaml</c> and the request of each target.</summary>
	/// <param name="index">The index the products are loaded into.</param>
	/// <param name="semantic">Whether the index has the <c>product_semantic</c> field, which adds a semantic and a hybrid target.</param>
	/// <returns>Each file's path, relative to the folder it is written to, and its content.</returns>
	public static IReadOnlyList<(string Path, string Content)> StarterFiles(string index, bool semantic)
	{
		var yaml = new System.Text.StringBuilder();
		yaml.AppendLine("# judy's configuration for the WANDS example (github.com/wayfair/WANDS, MIT), written by `judy import wands`.");
		yaml.AppendLine("# Set ES_URL and ES_API_KEY to the cluster the products were loaded into, then run: judy improve --run");
		yaml.AppendLine("connections:");
		yaml.AppendLine("  live: {backend: elasticsearch, url: \"env:ES_URL\", api_key: \"env:ES_API_KEY\"}");
		yaml.AppendLine("targets:");
		yaml.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  lexical: {{dsl: {{connection: live, index: {index}, file: queries/lexical.json}}}}"));
		if (semantic)
		{
			yaml.AppendLine(
				string.Create(CultureInfo.InvariantCulture, $"  semantic: {{dsl: {{connection: live, index: {index}, file: queries/semantic.json}}}}")
			);
			yaml.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  hybrid: {{dsl: {{connection: live, index: {index}, file: queries/hybrid.json}}}}"));
		}

		yaml.AppendLine("docs: {id: product_id, title: product_name, text: [product_description]}");
		if (semantic)
			yaml.AppendLine("modes: {semantic_fields: [product_semantic]}");

		List<(string, string)> files =
		[
			("judy.yaml", yaml.ToString()),
			("queries/lexical.json", $"{{\"size\":\"{{{{size}}}}\",\"_source\":{SourceFields},\"query\":{TextQuery}}}\n"),
		];
		if (semantic)
		{
			files.Add(("queries/semantic.json", $"{{\"size\":\"{{{{size}}}}\",\"_source\":{SourceFields},\"query\":{SemanticQuery}}}\n"));
			files.Add(
				("queries/hybrid.json", $"{{\"size\":\"{{{{size}}}}\",\"_source\":{SourceFields},\"retriever\":{{\"rrf\":{{\"rank_window_size\":50,\"retrievers\":[{{\"standard\":{{\"query\":{TextQuery}}}}},{{\"standard\":{{\"query\":{SemanticQuery}}}}}]}}}}}}\n")
			);
		}

		return files;
	}

	/// <summary>
	/// Converts product.csv to the Elasticsearch bulk format, one <c>index</c> action per product with <c>_id</c> the product id.
	/// Empty fields are left out and the numeric ones become numbers.
	/// </summary>
	public static IEnumerable<string> ToBulk(string products)
	{
		foreach (var (line, row) in Rows(products, 9, "product.csv"))
		{
			if (row[0] == "product_id")
				continue;
			yield return $"{{\"index\":{{\"_id\":\"{row[0]}\"}}}}";
			using var stream = new MemoryStream();
			using (var json = new Utf8JsonWriter(stream))
			{
				json.WriteStartObject();
				json.WriteString("product_id", row[0]);
				Text(json, "product_name", row[1]);
				Text(json, "product_class", row[2]);
				Text(json, "category_hierarchy", row[3]);
				Text(json, "product_description", row[4]);
				Text(json, "product_features", row[5]);
				Number(json, "rating_count", row[6], line);
				Number(json, "average_rating", row[7], line);
				Number(json, "review_count", row[8], line);
				json.WriteEndObject();
			}

			yield return System.Text.Encoding.UTF8.GetString(stream.ToArray());
		}
	}

	/// <summary>
	/// Converts product.csv to rows for an engine that takes JSON rows with a numeric <c>id</c> (Turbopuffer): the product id, and the five text fields.
	/// Empty fields are left out.
	/// </summary>
	/// <param name="products">The content of product.csv.</param>
	/// <param name="semantic">Add <c>product_semantic</c>, the name, class and description joined, which the engine embeds. It mirrors the Elasticsearch field of the same name.</param>
	public static IEnumerable<System.Text.Json.Nodes.JsonObject> ToRows(string products, bool semantic = false)
	{
		foreach (var (line, row) in Rows(products, 9, "product.csv"))
		{
			if (row[0] == "product_id")
				continue;
			if (!long.TryParse(row[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
				throw new FormatException($"product.csv line {line}: the product id '{row[0]}' is not a whole number.");
			var doc = new System.Text.Json.Nodes.JsonObject { ["id"] = id };
			string[] names = ["product_name", "product_class", "category_hierarchy", "product_description", "product_features"];
			for (var i = 0; i < names.Length; i++)
			{
				if (!string.IsNullOrWhiteSpace(row[i + 1]))
					doc[names[i]] = row[i + 1].Trim();
			}

			if (semantic)
			{
				var text = string.Join(". ", new[] { row[1], row[2], row[4] }.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()));
				if (text.Length > 0)
					doc["product_semantic"] = text;
			}

			yield return doc;
		}
	}

	private static void Text(Utf8JsonWriter json, string name, string value)
	{
		if (!string.IsNullOrWhiteSpace(value))
			json.WriteString(name, value.Trim());
	}

	private static void Number(Utf8JsonWriter json, string name, string value, int line)
	{
		if (string.IsNullOrWhiteSpace(value))
			return;
		if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
			throw new FormatException($"product.csv line {line}: {name} '{value}' is not a number.");
		json.WriteNumber(name, number);
	}

	private static IEnumerable<(int Line, string[] Row)> Rows(string text, int columns, string file)
	{
		var number = 0;
		foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
		{
			number++;
			if (line.Length == 0)
				continue;
			var row = line.Split('\t');
			if (row.Length != columns)
				throw new FormatException($"{file} line {number}: expected {columns} tab-separated columns but found {row.Length}.");
			yield return (number, row);
		}
	}
}

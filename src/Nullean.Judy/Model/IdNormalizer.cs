namespace Nullean.Judy.Model;

/// <summary>
/// Makes document ids comparable between a judgement list and what a target returns, for ids that are URLs or paths.
/// It is applied to both sides, so what is judged and what is returned meet in the same form.
/// </summary>
public sealed class IdNormalizer
{
	/// <summary>Leaves ids as they are.</summary>
	public static IdNormalizer None { get; } = new([]);

	private readonly HashSet<string> _rules;

	/// <summary>Creates a normaliser from rule names: <c>lowercase</c>, <c>trailing-slash</c> and <c>strip-host</c>.</summary>
	/// <exception cref="FormatException">A rule name is not known.</exception>
	public IdNormalizer(IEnumerable<string> rules)
	{
		_rules = [with(StringComparer.Ordinal)];
		foreach (var rule in rules)
		{
			if (rule is not ("lowercase" or "trailing-slash" or "strip-host"))
				throw new FormatException($"'{rule}' is not an id normalisation rule; use lowercase, trailing-slash or strip-host.");
			_rules.Add(rule);
		}
	}

	/// <summary>The id in its normal form.</summary>
	public string Normalize(string id)
	{
		var value = id.Trim();
		if (_rules.Contains("strip-host") && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
			value = uri.PathAndQuery;
		if (_rules.Contains("trailing-slash") && value.Length > 1 && value.EndsWith('/'))
			value = value.TrimEnd('/');
		if (_rules.Contains("lowercase"))
			value = value.ToLowerInvariant();
		return value;
	}
}

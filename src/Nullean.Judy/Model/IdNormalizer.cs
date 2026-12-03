namespace Nullean.Judy.Model;

/// <summary>
/// Makes document ids comparable between a judgement list and what a target returns, for ids that are URLs or paths.
/// It is applied to both sides, so what is judged and what is returned meet in the same form.
/// </summary>
public sealed class IdNormalizer
{
	/// <summary>Leaves ids as they are.</summary>
	public static IdNormalizer None { get; } = new([]);

	private const string StripHost = "strip-host";
	private const string StripHostPrefix = "strip-host:";

	private readonly HashSet<string> _rules;
	private readonly HashSet<string> _siteHosts = [with(StringComparer.OrdinalIgnoreCase)];
	private readonly bool _stripAllHosts;
	private readonly bool _stripFragment;

	/// <summary>
	/// Creates a normaliser from rule names: <c>lowercase</c>, <c>trailing-slash</c>, <c>strip-fragment</c>,
	/// <c>strip-host</c> and <c>strip-host:host1,host2</c>. The rule <c>strip-fragment</c> cuts the id at the first
	/// <c>#</c>, so a passage id such as <c>/docs/a#install</c> meets the page id <c>/docs/a</c>. The bare <c>strip-host</c> strips every http(s) host. With a host list, it strips only
	/// those hosts and keeps other absolute URLs as <c>scheme://host/path?query</c>.
	/// </summary>
	/// <exception cref="FormatException">A rule name is not known, or <c>strip-host:</c> has no host.</exception>
	public IdNormalizer(IEnumerable<string> rules)
	{
		_rules = [with(StringComparer.Ordinal)];
		foreach (var rule in rules)
		{
			if (rule is "lowercase" or "trailing-slash")
				_rules.Add(rule);
			else if (rule == "strip-fragment")
				_stripFragment = true;
			else if (rule == StripHost)
				_stripAllHosts = true;
			else if (rule.StartsWith(StripHostPrefix, StringComparison.Ordinal))
			{
				var hosts = rule[StripHostPrefix.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				if (hosts.Length == 0)
					throw new FormatException($"'{rule}' names no host; write strip-host:www.example.com,example.com.");
				foreach (var host in hosts)
					_siteHosts.Add(host);
			}
			else
				throw new FormatException(
					$"'{rule}' is not an id normalisation rule; use lowercase, trailing-slash, strip-fragment, strip-host or strip-host:host1,host2."
				);
		}
	}

	/// <summary>The id in its normal form.</summary>
	public string Normalize(string id)
	{
		var value = id.Trim();
		if (_stripFragment && value.IndexOf('#') is var hash and >= 0)
			value = value[..hash];
		if ((_stripAllHosts || _siteHosts.Count > 0) && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
		{
			if (_stripAllHosts || _siteHosts.Contains(uri.Host))
				value = uri.PathAndQuery;
			else
				value = uri.GetLeftPart(UriPartial.Authority) + uri.PathAndQuery;
		}
		if (_rules.Contains("trailing-slash") && value.Length > 1 && value.EndsWith('/'))
			value = value.TrimEnd('/');
		if (_rules.Contains("lowercase"))
			value = value.ToLowerInvariant();
		return value;
	}
}

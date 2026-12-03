using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Configuration;
using Nullean.Judy.Model;

namespace Nullean.Judy.Tests;

public class IdNormalizerTests
{
	private static IdNormalizer Site => new(["lowercase", "trailing-slash", "strip-host:www.elastic.co,elastic.co"]);

	[Test]
	public void A_bare_strip_host_strips_every_http_host()
	{
		var n = new IdNormalizer(["strip-host"]);

		n.Normalize("https://youtube.com/watch?v=a").Should().Be("/watch?v=a");
		n.Normalize("http://www.elastic.co/watch?v=a").Should().Be("/watch?v=a");
		n.Normalize("/already/a/path").Should().Be("/already/a/path");
		n.Normalize("ftp://host/path").Should().Be("ftp://host/path");
	}

	[Test]
	public void A_listed_host_loses_scheme_and_host()
	{
		Site.Normalize("https://www.elastic.co/guide/en/?q=1").Should().Be("/guide/en/?q=1");
		Site.Normalize("http://elastic.co/docs/").Should().Be("/docs");
	}

	[Test]
	public void An_unlisted_host_keeps_scheme_and_host_and_the_other_rules_apply()
	{
		Site.Normalize("https://YouTube.com/Watch/").Should().Be("https://youtube.com/watch");
		new IdNormalizer(["strip-host:elastic.co"]).Normalize("https://YouTube.com/Watch/?V=A").Should().Be("https://youtube.com/Watch/?V=A");
	}

	[Test]
	public void Two_off_site_videos_stay_distinct()
	{
		var n = new IdNormalizer(["strip-host:www.elastic.co"]);

		n.Normalize("https://youtube.com/watch?v=a").Should().NotBe(n.Normalize("https://youtube.com/watch?v=b"));
		n.Normalize("https://youtube.com/watch?v=a").Should().NotBe(n.Normalize("https://www.elastic.co/watch?v=a"));
		n.Normalize("https://youtube.com/watch?v=a").Should().Be("https://youtube.com/watch?v=a");
	}

	[Test]
	public void Hosts_match_without_regard_to_case()
	{
		new IdNormalizer(["strip-host:WWW.Elastic.CO"]).Normalize("https://www.ELASTIC.co/a").Should().Be("/a");
	}

	[Test]
	[Arguments("strip-host:")]
	[Arguments("strip-host:,")]
	public void An_empty_host_list_is_rejected_naming_the_rule(string rule) =>
		new Action(() => new IdNormalizer([rule])).Should().Throw<FormatException>().WithMessage($"*'{rule}'*names no host*");

	[Test]
	public void An_unknown_rule_lists_the_rule_forms() =>
		new Action(() => new IdNormalizer(["nope"])).Should().Throw<FormatException>().WithMessage("*'nope'*strip-host:host1,host2*");

	[Test]
	public void The_yaml_setting_accepts_a_host_list()
	{
		var config = JudyConfig.Parse("docs:\n  id: url\n  normalize: [lowercase, trailing-slash, strip-host:www.elastic.co]\n", ".");

		config.Normalizer.Normalize("https://www.elastic.co/A/").Should().Be("/a");
		config.Normalizer.Normalize("https://youtube.com/A/").Should().Be("https://youtube.com/a");
	}

	[Test]
	public void Normalising_twice_changes_nothing()
	{
		var hosts = Gen.OneOf("www.elastic.co", "elastic.co", "youtube.com", "Example.ORG");
		var path = Gen.OneOf("", "/", "/a", "/A/", "/a/b/?q=1", "/watch?v=X");
		var scheme = Gen.OneOf("http", "https");
		var rules = Gen.OneOf<string[]>(
			["strip-host:www.elastic.co,elastic.co"],
			["lowercase", "trailing-slash", "strip-host:www.elastic.co"],
			["trailing-slash", "strip-host"],
			["lowercase", "strip-host:youtube.com"]
		);
		Gen.Select(scheme, hosts, path, rules).Sample((s, h, p, r) =>
		{
			var n = new IdNormalizer(r);
			var once = n.Normalize($"{s}://{h}{p}");
			n.Normalize(once).Should().Be(once);
		});
	}
}

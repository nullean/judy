namespace Nullean.Judy.Running;

/// <summary>
/// A target that can search again so that the last word of the query matches by its start, such as <c>bul</c> finding <c>bulk</c>. The
/// normal request matches whole words. The guide uses it to show what a letter or the start of a word finds. It changes nothing in the configuration.
/// </summary>
public interface IPrefixSearch
{
	/// <summary>
	/// The search with the last word matched as a prefix, or null when the target's request has nothing it can change that way.
	/// The returned search shares the target's connection, so it is valid only while the target is.
	/// </summary>
	Func<SearchRequest, CancellationToken, Task<SearchOutcome>>? PrefixSearch { get; }
}

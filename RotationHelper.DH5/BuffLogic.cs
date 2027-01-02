using System;
using System.Text.RegularExpressions;

namespace RotationHelper;

// Pure helpers with no SDK dependency, so the test project can cover them.
public static class BuffDurationParser
{
	private static readonly Regex PrefixedSeconds = new Regex(
		@"(?:Cooldown|Duration|Recast|Delay|Reuse)\s*:?\s*(\d+(?:\.\d+)?)\s*(?:seconds?|sec|s)\b",
		RegexOptions.IgnoreCase | RegexOptions.Compiled);

	private static readonly Regex PrefixedMinutes = new Regex(
		@"(?:Cooldown|Duration|Recast|Delay|Reuse)\s*:?\s*(\d+(?:\.\d+)?)\s*(?:minutes?|min|m)\b",
		RegexOptions.IgnoreCase | RegexOptions.Compiled);

	private static readonly Regex NumberThenSeconds = new Regex(
		@"(\d+(?:\.\d+)?)\s*(?:seconds?|sec|s)\s+(?:cooldown|reuse|recast|duration|timer)",
		RegexOptions.IgnoreCase | RegexOptions.Compiled);

	// Reads "Cooldown: 30 seconds", "Duration: 5 minutes", "10 second cooldown".
	// Returns milliseconds, or 0 when nothing clear is found.
	public static long ParseFromText(string text)
	{
		if (string.IsNullOrEmpty(text) || text.Length < 20)
		{
			return 0L;
		}
		Match match = PrefixedSeconds.Match(text);
		if (match.Success && double.TryParse(match.Groups[1].Value, out var seconds) && seconds > 0.0 && seconds <= 3600.0)
		{
			return (long)(seconds * 1000.0);
		}
		match = PrefixedMinutes.Match(text);
		if (match.Success && double.TryParse(match.Groups[1].Value, out var minutes) && minutes > 0.0 && minutes <= 60.0)
		{
			return (long)(minutes * 60000.0);
		}
		match = NumberThenSeconds.Match(text);
		if (match.Success && double.TryParse(match.Groups[1].Value, out var nsec) && nsec > 0.0 && nsec <= 3600.0)
		{
			return (long)(nsec * 1000.0);
		}
		return 0L;
	}
}

public static class BuffRetryPolicy
{
	public const double BaseDelaySeconds = 3.0;
	public const double MaxDelaySeconds = 30.0;

	// Wait before the next try after "fails" failed casts in a row.
	// 3 s, 6 s, 12 s, 24 s, then 30 s.
	public static double NextDelaySeconds(int fails)
	{
		if (fails < 1)
		{
			fails = 1;
		}
		double delay = BaseDelaySeconds * Math.Pow(2.0, Math.Min(fails - 1, 6));
		return Math.Min(delay, MaxDelaySeconds);
	}
}

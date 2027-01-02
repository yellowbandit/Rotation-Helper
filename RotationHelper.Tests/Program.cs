using System;
using RotationHelper;

// Small dependency-free test runner for the pure buff helpers.
// Run: dotnet run --project RotationHelper.Tests -c Release
internal static class Program
{
	private static int _failed;
	private static int _passed;

	private static void Check(bool ok, string name)
	{
		if (ok) { _passed++; }
		else { _failed++; Console.WriteLine("FAIL: " + name); }
	}

	private static int Main()
	{
		// BuffDurationParser: minutes stay minutes (the 60x bug)
		Check(BuffDurationParser.ParseFromText("Duration: 5 minutes on the caster.") == 300000L, "5 minutes -> 300000 ms");
		Check(BuffDurationParser.ParseFromText("Cooldown: 1 minute for this spell.") == 60000L, "1 minute -> 60000 ms");
		Check(BuffDurationParser.ParseFromText("Duration: 30 seconds when cast.") == 30000L, "30 seconds -> 30000 ms");
		Check(BuffDurationParser.ParseFromText("Has a 10 second cooldown after use.") == 10000L, "10 second cooldown -> 10000 ms");
		Check(BuffDurationParser.ParseFromText("Recast: 2 min in combat for this spell.") == 120000L, "2 min -> 120000 ms");
		// No match: loose numbers in unrelated text must not become a duration.
		Check(BuffDurationParser.ParseFromText("Find 3 seconds of lag in the logs.") == 0L, "loose '3 seconds' ignored");
		Check(BuffDurationParser.ParseFromText("Short text 5 s") == 0L, "short text ignored");
		Check(BuffDurationParser.ParseFromText(null) == 0L, "null text ignored");
		Check(BuffDurationParser.ParseFromText("Duration: 0 seconds on this item.") == 0L, "zero ignored");
		Check(BuffDurationParser.ParseFromText("Duration: 9999 seconds on this item.") == 0L, "over cap ignored");
		Check(BuffDurationParser.ParseFromText("A buff that lasts 90 minutes in the description.") == 0L, "over minute cap ignored");

		// BuffRetryPolicy: 3 s, 6 s, 12 s, 24 s, then cap at 30 s
		Check(BuffRetryPolicy.NextDelaySeconds(1) == 3.0, "retry 1 -> 3s");
		Check(BuffRetryPolicy.NextDelaySeconds(2) == 6.0, "retry 2 -> 6s");
		Check(BuffRetryPolicy.NextDelaySeconds(3) == 12.0, "retry 3 -> 12s");
		Check(BuffRetryPolicy.NextDelaySeconds(4) == 24.0, "retry 4 -> 24s");
		Check(BuffRetryPolicy.NextDelaySeconds(5) == 30.0, "retry 5 -> 30s cap");
		Check(BuffRetryPolicy.NextDelaySeconds(50) == 30.0, "retry 50 -> 30s cap");
		Check(BuffRetryPolicy.NextDelaySeconds(0) == 3.0, "retry 0 -> 3s");

		Console.WriteLine($"Tests: {_passed} passed, {_failed} failed");
		return (_failed == 0) ? 0 : 1;
	}
}

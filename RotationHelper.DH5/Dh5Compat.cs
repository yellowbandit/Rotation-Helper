using System;
using VoK.Sdk;
using VoK.Sdk.Ddo;

namespace RotationHelper;

internal static class Dh5Compat
{
	// SDK 5.0.0 IPartyMember has no IsValid()/Connected() member. These are
	// kept as null checks only so existing call sites compile; callers still
	// check HitPoints/MaxHitPoints before using a member.
	public static bool IsValid(this IPartyMember member) => member != null;

	public static bool Connected(this IPartyMember member) => member != null;

	public static DateTime? EffectExpiration(this IActiveEffect effect)
	{
		if (effect.Expiration.HasValue)
		{
			return effect.Expiration;
		}
		// ApplicationTimestamp is an offset from the client notification time
		// (always 0 while playing, negative for effects active at login). It is
		// NOT a Unix timestamp, so it is not used here.
		if (effect.TimerUpdatedDate.HasValue && effect.Duration.HasValue)
		{
			return effect.TimerUpdatedDate.Value.AddSeconds((double)effect.Duration.Value);
		}
		if (effect.Duration.HasValue && effect.Duration.Value > 0f)
		{
			return effect.Created.AddSeconds((double)effect.Duration.Value);
		}
		return null;
	}
}

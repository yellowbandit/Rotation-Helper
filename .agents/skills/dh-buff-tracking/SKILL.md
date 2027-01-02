---
name: dh-buff-tracking
description: "How RotationHelper tracks buffs: active EffectDid presence, duration learning, party-buff limits, recast debugging. Use when adding or changing buff rules, autocast, durations, DIDs, party buffs, or recast behavior."
---

# DH Buff Tracking

## Core rule

A buff counts as present only when the active effect with the expected `EffectDid` is currently reported. Never use "I cast it recently", the hotbar press, or the action DID. Casts fail, get blocked, or land a different effect.

Docs: `RotationHelper\DH_ADDON_BUFF_TRACKING.md`, `RotationHelper\SESSION_CONTEXT.md`.

## Which DID to store

Store the effect DID (`0x70xxxxxx`), not the spell DID and not the hotbar action DID. One spell can apply several effects, so a rule can hold several effect DIDs. Compare in hex.

## Finding EffectDIDs

1. Start with the buff not active.
2. Read the current active effect list.
3. Cast the buff.
4. Read the active effect list again.
5. The new DID(s) are the effect DID(s) for that buff.
6. Add them to the rule and retest after the buff expires.

In code: `BuffManager` captures the effect DID when the spell lands and stores spell DID -> effect DID in `GameDataCache` (`CacheEffectDid` / `GetCachedEffectDid`). Lookup order in `GetEffectRemaining`: effect DID, then spell DID (`Effect_SpellDID`), then the captured action->effect map, then the ability's `EffectDids` list. Names are never used for the pass/fail decision.

## Where the code lives

The docs name `BuffManager.cs` and `GameDataCache.cs` as reference files. In the current repo these are classes inside `RotationHelper.DH5\RotationHelperPlugin.cs`:
- `BuffManager` class: `GetEffectRemaining(spellDid, effectDid, name, extraEffectDids)`, `IsEffectActive(...)`, `TryGetDuration(did, out seconds, out startedUtc)`, `SyncFromStore()`
- `RotationAbility.EffectDids`: captured effect DIDs, filled by `RotationHelperPlugin.RememberBuffEffectDid` via `BuffManager.OnEffectDidCaptured`
- `BuffLogic.cs`: `BuffDurationParser` (description text to ms) and `BuffRetryPolicy` (failed cast backoff 3 s -> 30 s)
- `GameDataCache` class: `GetCachedEffectDid` / `CacheEffectDid`
- Effect state is rebuilt from `GetActiveEffects()` by `SyncFromStore`. Every buff check reads from that store.
- Player-only effect check helper: `IsEffectActive` style checks stay on the player.
- Party timers: `_lastPartyBuffTime`, `PartyBuffKey(refDid, memberId, abilityName)`

Extend these. Do not build a second tracker.

## Duration learning order

1. `IActiveEffect.Duration` (self-cast on the player only) - `TryGetDuration` / `TryLearnBuffDuration`
2. `BuffDurationTable` (about 40 entries, milliseconds; e.g. Greater Heroism 1200000, Mass Freedom of Movement 1200000, Death Ward 1200000, Haste 30000, Blur 300000)
3. `DetectCooldownFromDescription(did)` - scans properties for "N minutes" / "N seconds"
4. Fallback: **300 seconds** (5 min) when the table has no entry and nothing can be learned

## Party members - limits

- `GetActiveEffects()` is player-only. There is no per-entity effect API. You cannot see a party member's active effects.
- Current approach: `_lastPartyBuffTime` timer per member per buff (guarded by `_partyBuffLock`). Another player casting the same buff on a member makes the timer wrong. Timers clear when a member leaves, is seen for the first time, or the quest instance changes.
- A failed cast is retried with backoff (`BuffRetryPolicy`: 3 s, 6 s, 12 s, 24 s, cap 30 s). The failure log is limited to one line per 5 s per key.
- History to avoid: a fallback loop that picked any alive member ignoring timers caused a 5-second recast spam loop. It was removed. Do not add a fallback loop back.
- Do not describe the timer as detection. It is a timer plus a guess.

## Debugging checklist

Buff keeps recasting:
1. After the buff lands, does `GetActiveEffects()` contain the expected effect DID? (Player only.)
2. Does the rule's effect DID list contain that same DID?
3. Is the comparison numeric on the DID (hex), not a name or index?
4. Is the effect state store fresh (`SyncFromStore`)? `GetActiveEffects()` misses effects from before a DH restart.
5. For party buffs: is the timer wrong because someone else refreshed the buff, or because no duration was learned?
6. Is the duration fallback (300s) shorter than the real buff?

Buff never casts:
1. Is the rule enabled?
2. Does the rule have at least one effect DID?
3. Does the active effect list already contain a matching DID?
4. Is the target eligible (alive, in range)?
5. Is the action available and not blocked by cooldown, movement, resource, target type, or manual control?

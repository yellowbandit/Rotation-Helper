# RotationHelper Plugin - Session Context

## CRITICAL - Reference Files (MUST READ every session)
1. `H:\OPEN CODE WOW CHAT\Reference\plugin_developer_support-page-1.txt` (4406-line Discord support channel conversation)
2. `http://localhost:5138/swagger/index.html` (DDO Dat Reader API - local web service for querying game .dat files)
3. Game client files: `D:\Games\Dungeons and Dragons Online`
4. SDK docs: `http://sdk.dungeonhelper.com/`

DH4 (WinForms) is retired and archived in `archive\RotationHelper.DH4\`. All active work is in `RotationHelper.DH5\`.

## Project Files (DH5)
- `RotationHelper.DH5\RotationHelperPlugin.cs` - main plugin logic, UI, and the `BuffManager`, `GameDataCache`, `SetupSkillsForm` classes
- `RotationHelper.DH5\WorldLos.cs` - wall line-of-sight check
- `RotationHelper.DH5\BuffLogic.cs` - pure helpers: `BuffDurationParser`, `BuffRetryPolicy`
- `RotationHelper.DH5\Dh5Compat.cs` - DH5 compatibility helpers
- `RotationHelper.Tests\` - dependency-free test runner for `BuffLogic.cs`

Older docs named `BuffManager.cs`, `GameDataCache.cs` and `SetupSkillsForm.cs` as files. In DH5 they are classes inside `RotationHelperPlugin.cs` (verified: `BuffManager` and `GameDataCache`).

## Key SDK Facts (from Discord)
1. **GetActiveEffects() is PLAYER-ONLY** - returns effects on the local player's character ONLY. Does NOT return effects on party members. Confirmed by Morrikan and RabidSquirrel multiple times.
2. **No per-entity active effects** - SDK does not expose per-entity active effects. Someone requested `GetActiveEffects()` on `IPartyMembers` but it doesn't exist.
3. **EffectDid** (0x70xxxxxx) on each IActiveEffect - can look up via `provider.GetWeenieProperties(EffectDid)` to get property collection with `Effect_Duration`, `Effect_Name`, `Effect_Icon`, etc.
4. **IActiveEffect.Properties** - dictionary keyed by DdoProperty enum values (cast to uint). Contains Effect_Duration (float, seconds), Effect_Did (0x70xx), Effect_Icon, etc.
5. **GetActiveEffects is "lossy when DH restarts"** - buffs applied before DH loaded won't appear
6. **MMF workaround** - for multi-client setups, people write effects to shared memory (MMF) and read from other processes (hyperniche approach)
7. **Bardic Inspiration reference DID**: 0x70005354 (1879049556u) - from Hypermusic's code

## DDO Dat Reader API (localhost:5138)
- OpenAPI at `http://localhost:5138/swagger/v1/swagger.json`
- Cache built from `D:\Games\Dungeons and Dragons Online` game files
- Key endpoints:
  - `POST /DbProperties/Search` - search by name words (body: `{ words: ["Greater","Heroism"], maxResults: 20, matchScore: 0.7 }`)
  - `GET /DbProperties/{id}` - get property collection by DID (0x70xxxx converted to 0x79xxxx)
  - `GET /DbProperties/IdsForName?name=X` - look up IDs by exact name match
  - `GET /DbProperties/ByWeenieType/{weenieType}` - list all objects of a weenie type (e.g., 0x000A0081 = "Spell" type)
  - `GET /DbProperties/WeenieTypeCounts` - show all weenie types with counts
  - `GET /Strings/{table}/{key}` - look up string table entries
- Finding buff durations via API is unreliable - search by name returns many false positives (class profiles, crafting ingredients, etc.)
- Better approach: read `Effect_Duration` from `IActiveEffect.Duration` at runtime when the player casts on self

## Buff Tracking (current code)
- One tracker: `BuffManager._activeEffects`. Events feed it. `SyncFromStore()` reconciles it with `GetActiveEffects()` (player only). Every buff check reads from it (`GetEffectRemaining`, `IsEffectActive`).
- A buff counts as present when an active effect matches its effect DID, spell DID (`Effect_SpellDID`), the captured spell->effect map (`GameDataCache.CacheEffectDid`), or the buff's own captured `EffectDids` list. **Names are never used for the pass/fail decision.**
- `RotationAbility.EffectDids` is filled by `RotationHelperPlugin.RememberBuffEffectDid` when `BuffManager.OnEffectDidCaptured` fires. It is saved in the buff order JSON.
- `AutoBuffConfig` / `Profile.AutoBuffs` (buffs.json) is legacy and read-only for status. Active buffs are `RotationAbility` entries in `BuffOrder`. `ToggledStances` still fire stance toggles.

## Party Buff Detection (still UNSOLVED)
- We CANNOT detect if a party member has a buff (no per-entity active effects API).
- Workaround: `_lastPartyBuffTime` timer, keyed by `PartyBuffKey(refDid, memberId, abilityName)`. This is a guess, not detection.
- All timer access goes through `_partyBuffLock` helpers (`SetPartyBuffTime`, `TryGetPartyBuffTime`, `RemovePartyBuffTime`, `ClearPartyBuffTimes`).
- Timers clear when a member leaves, when a member is seen for the first time, and when the quest instance changes. Sub-areas in the same quest keep timers.
- Failed cast retry: `BuffRetryPolicy` (3 s, 6 s, 12 s, 24 s, cap 30 s). Keys are `self|<name>` and `party|<PartyBuffKey>`. The failure log is limited to one line per 5 s per key.
- History to avoid: a fallback loop selected any alive member ignoring timers -> 5-sec recast spam. Do not add a fallback loop.

## Buff Duration
- Order: `IActiveEffect.Duration` (self only, `TryGetDuration`) -> `BuffDurationTable` (~78 entries, ms) -> `BuffDurationParser.ParseFromText` for descriptions -> fallback 300 s (5 min). The self-timed path now uses the same table and 300 s fallback as the party path.
- GH = 1200s, Death Ward = 1200s.
- `SetBuffDuration` writes `DurationMinutes`, `DurationSeconds` and `BuffDurationMs`. The HUD buff bar reads minutes/seconds first.

## Emergency and UI notes
- Emergency self-heal threshold is `RotationAbility.SelfHpThreshold` (percent). `CooldownMs` is still read as a fallback and still written so old saves work.
- Unexpected SDK limit: `RequiredDebuffOnTargetDid` (~line 6590) checks the player's `GetActiveEffects()` for an effect on the selected target. That cannot work for other entities. Not fixed.

## Tests
- `dotnet run --project RotationHelper.Tests -c Release` runs 18 checks for `BuffDurationParser` and `BuffRetryPolicy`. No other tests exist.
- Known open items: decompiler residue (`goto IL_*`, ~190 catch blocks) in `RotationHelperPlugin.cs`; legacy `AutoBuffConfig` path; `BuffDurationTable` name matching; no in-game test run.

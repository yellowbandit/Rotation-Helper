---
name: rotation-helper-context
description: "Hard project limits for RotationHelper (Dungeon Helper plugin, C#). Use for almost any work in this repo: buffs, targeting, autocast, rotation, UI, SDK calls, build, deploy, logs. Read before editing code or proposing an approach."
---

# RotationHelper Project Context

These are hard limits. They do not change. Read the project docs before work.

## Read first
At the start of any relevant work, read:
- `RotationHelper\AGENTS.md` - paths and build
- `RotationHelper\SESSION_CONTEXT.md` - SDK facts and known limits
- `RotationHelper\DH_ADDON_BUFF_TRACKING.md` - buff tracking pattern

## Hard constraints - never violate or work around

1. `GetActiveEffects()` is **PLAYER-ONLY**. It returns effects on the local player only. It never returns effects on party members. Confirmed many times (Morrikan, RabidSquirrel).
2. **No per-entity active effects API exists.** No `GetActiveEffects()` on `IPartyMembers`, no per-member effect list, nothing similar.
3. **Prefer `EffectDid` (0x70xxxxxx)** for presence checks. Never match on the action DID or spell DID. Spell/action DID = what was cast. Effect DID = what lands on the character.
4. **Party buff detection is unsolved.** Current approach is a timer plus heuristics (`_lastPartyBuffTime` keyed by `PartyBuffKey(refDid, memberId, abilityName)`, plus a player-effect pre-check that assumes all alive members have it). This is a guess, not detection. Label it as a heuristic. Do not present it as reliable.
5. **DH4 and DH5 code paths stay separate.** DH4 = WinForms, `net8.0-windows`, `RotationHelper\RotationHelper\`. DH5 = `RotationHelper.DH5\` (`RotationHelperPlugin.cs`, `WorldLos.cs`). Do not merge them or copy fixes across without checking both.
6. `GetActiveEffects()` is lossy when DH restarts. Effects applied before DH loaded are missing.
7. Do not invent new "verified" behavior. If the docs or code do not show it, say "not verified".

## Paths

From `AGENTS.md` (DH4 / WinForms):
- Build: `dotnet build RotationHelper\RotationHelper\RotationHelper.csproj`
- Output: `RotationHelper\RotationHelper\bin\Debug\net8.0-windows\RotationHelper.dll`
- Deploy: copy that DLL to `C:\Users\Tanner\AppData\Roaming\Dungeon Helper\plugins\RotationHelper`
- DH install: `C:\Users\Tanner\AppData\Roaming\Dungeon Helper`

Current DH5 plugin (from the repo, verified):
- Project: `RotationHelper.DH5\RotationHelper.DH5.csproj` (`net10.0-windows`)
- Build: `dotnet build RotationHelper.DH5/RotationHelper.DH5.csproj -c Release`
- Deploy: `pwsh -NoProfile -File RotationHelper.DH5/signing/sign-and-deploy.ps1` (prints `Verified OK`)
- Deployed DLL: `C:\Users\Tanner\AppData\Local\DungeonHelperData\plugins\RotationHelper\RotationHelper.dll`

Logs and data:
- Log: `C:\Users\Tanner\AppData\Local\RotationHelper\rotation.log`
- Client files: `D:\Games\Dungeons and Dragons Online`
- SDK docs: `http://sdk.dungeonhelper.com/`

## Never invent
- No fake party effect API (no `GetActiveEffects` on party members, no per-entity effect list).
- No assuming `GetActiveEffects()` works on anyone but the player.
- No matching buffs by action DID, spell DID, name, or "I cast recently" when an `EffectDid` check is possible.
- No new SDK types, methods, or properties that are not in the project docs or code.
- No claiming party buff detection works.
- No claiming a fix works without a build and a test.

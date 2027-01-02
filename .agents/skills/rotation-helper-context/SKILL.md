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
4. **Party buff detection is unsolved.** Current approach is a per-member timer (`_lastPartyBuffTime` keyed by `PartyBuffKey(refDid, memberId, abilityName)`). This is a guess, not detection. Label it as a heuristic. Do not present it as reliable.
5. **DH4 (WinForms, `net8.0-windows`) is retired and archived in `archive\RotationHelper.DH4\`.** DH5 (`RotationHelper.DH5\`: `RotationHelperPlugin.cs`, `WorldLos.cs`, `BuffLogic.cs`) is the only active plugin. Do not build the archive. Do not copy code from it.
6. `GetActiveEffects()` is lossy when DH restarts. Effects applied before DH loaded are missing.
7. Do not invent new "verified" behavior. If the docs or code do not show it, say "not verified".

## Paths

Current DH5 plugin (`AGENTS.md`):
- Build: `dotnet build RotationHelper.DH5/RotationHelper.DH5.csproj -c Release`
- Deploy: `pwsh -NoProfile -File RotationHelper.DH5/signing/sign-and-deploy.ps1` (prints `Verified OK`)
- Tests: `dotnet run --project RotationHelper.Tests -c Release`
- Deployed DLL: `C:\Users\Tanner\AppData\Local\DungeonHelperData\plugins\RotationHelper\RotationHelper.dll`
- Log: `C:\Users\Tanner\AppData\Local\RotationHelper\rotation.log`
- Client files: `D:\Games\Dungeons and Dragons Online`
- SDK docs: `http://sdk.dungeonhelper.com/`

DH4 old paths are in `AGENTS.md` for history only.

## Never invent
- No fake party effect API (no `GetActiveEffects` on party members, no per-entity effect list).
- No assuming `GetActiveEffects()` works on anyone but the player.
- No matching buffs by action DID, spell DID, name, or "I cast recently" when an `EffectDid` check is possible.
- No new SDK types, methods, or properties that are not in the project docs or code.
- No claiming party buff detection works.
- No claiming a fix works without a build and a test.

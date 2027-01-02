# Project Context

## Current plugin: DH5
- Project: `RotationHelper.DH5\RotationHelper.DH5.csproj` (`net10.0-windows`)
- Build: `dotnet build RotationHelper.DH5/RotationHelper.DH5.csproj -c Release`
- Output: `RotationHelper.DH5\bin\Release\net10.0-windows\RotationHelper.dll`
- Deploy (signed bundle): `pwsh -NoProfile -File RotationHelper.DH5/signing/sign-and-deploy.ps1`
  - It prints `Verified OK` when the signature check passes.
  - `deploy.ps1` at the repo root forwards to this script.
- Installed plugin: `C:\Users\Tanner\AppData\Local\DungeonHelperData\plugins\RotationHelper`
- Tests: `dotnet run --project RotationHelper.Tests -c Release`

## Logs
- `C:\Users\Tanner\AppData\Local\RotationHelper\rotation.log` (shared by all clients; buff lines carry the character name)

## DH4 is retired
- DH4 (WinForms, `net8.0-windows`) is no longer used. Its code is archived in `archive\RotationHelper.DH4\`.
- Do not build, deploy, or copy fixes from the archive.
- Old DH4 locations, kept for history only:
  - Install: `C:\Users\Tanner\AppData\Roaming\Dungeon Helper`
  - Plugins: `C:\Users\Tanner\AppData\Roaming\Dungeon Helper\plugins\RotationHelper`

## Game data reference
- DDO game data, REA/Ghidra findings, SDK API and the ideas backlog: `..\Dungeon Helperefs\ddo-re\README.md` (data in `..\Dungeon Helperefs\ddo-re\data\`, raw REA output and MCP driver in `..\Dungeon Helperefs\ddo-reawea-mcp\`).

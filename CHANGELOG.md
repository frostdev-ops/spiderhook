# Changelog

## 2.1.0

Maintenance update by Frostdev for Kiln `0.2.0-dev.32.30` (Mod API `0.2.51`) and Enshrouded build `1321983`. Preserves mod id `spiderhook-kiln`, all client config fields/defaults, and keybinding id `spiderhook.hook`.

- **Fixed game layout compatibility for Enshrouded build `1321983`.** Replaced hardcoded build `26430625` byte offsets (`PlayerInput` size `1472`, `digitalInput` at `+944`, `fromClientInputMode` at `+1449`) and hardcoded `PlayerInputType` bit numbers (`43`, `50`, `53`) that shifted in December game builds (`PlayerInput` size `1480`, `digitalInput` at `+952`, `fromClientInputMode` at `+1457`, `LockCombatTarget = 44`, `RangedCombatArm = 51`, `Sprint = 54`). All `PlayerInput`, `HookShot`, and `HookShotTargeting` offsets and enum values now resolve dynamically at runtime from Kiln's `GameTypes` (`kiln.types`) reflection table and are verified against live component sizes.
- **Adopted official Kiln `0.2.51` APIs:**
  - Camera aim now uses `PlayerStates.AimOf` (`Kiln.Players`), with automatic fallback to reflected `PlayerInput.fromClient.camera` when `players.aim` is unavailable.
  - Voxel aiming now uses `Queries.RaycastVoxels` (`Kiln.Queries`) instead of chunked `Build.TryRead`/`ReadAsync` voxel loops, keeping `Build.TryRead`/`ReadAsync` as fallback when tiles are uncached or `queries.voxel_ray` is off, and optionally accepting closer non-entity static-collider hits from `Crosshair.TryGet` (`Kiln.Client`).
  - Replaced obsolete `World.TryWrite` with `World.WriteRaw` against `GameTypes`-resolved offsets for synchronous pre-step `HookShot` writes.
  - Added explicit `Capabilities.Is` guards across `Build`, `Queries`, `PlayerStates`, and `Crosshair`.
  - Temporary anchor placement passes `itemId: uint.MaxValue` and `Actor = player` to `Build.PlaceProp` so dismantling temporary anchors does not duplicate items.
- **Co-op host fix and multiplayer / dedicated server support:**
  - Co-op host now uses `Client.LocalPlayer` instead of picking `World.Find("PlayerInput")[0]`.
  - Added dedicated-server guards (client config and keybindings only register on clients), `SpiderHookServerConfig` (`spiderhook-kiln-server.json`), per-player session tracking with `PlayerLeftEvent` anchor cleanup, `/spiderhook` status command, and optional `spiderhook:main` (`Kiln.Network`, `KilnClients: none`) support for joined clients using `GameInput` and `PadInput`.
- **Modern SDK packaging and offline tests:**
  - Migrated `SpiderHook.csproj` to `<Project Sdk="Kiln.Sdk/0.2.0-dev.32.30">` with `KilnPack` (`.kiln` and `.zip`), zero compiler/analyzer warnings, and an offline `Kiln.TestKit` test suite under `tests/Offline/`.

## 2.0.0

Initial Kiln release by `notrix` (Nexus 305) for Kiln `0.2.0-dev.26` and Enshrouded client build `26430625`.

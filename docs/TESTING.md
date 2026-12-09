# Testing SpiderHook in a real game

The offline test suite (`dotnet test tests/Offline -c Release`) covers ray/sphere geometry and far-pull helper spacing (`RayMathTests`), trigger state machines for `SinglePress`, `DoublePress`, `Hold`, and gamepad chords (`TriggerLogicTests`), binary network codecs (`NetMessagesTests`), and `KilnHarness` load/reload/unload, dynamic `GameLayout` resolution against `1321983`-shaped fields, `World.WriteRaw` safety, `Crosshair` LOS validation, `ModLog` rotation, and disconnect cleanup (`GameLayoutAndModTests`).

Live game engine behavior (actual voxel raycasts, static mesh `Crosshair` hits, prop spawning/removal via `Build.PlaceProp` / `Build.RemoveProp`, `HookShot` pull physics, and two-machine `spiderhook:main` prediction) requires a real game check.

Requirements: Kiln `0.2.0-dev.32.30` or newer (with build `1321983` support via `32.30` build pack or `32.31`+) and `spiderhook-kiln-2.1.0.kiln`. Turn on `DetailedLog` if you want per-grapple trace lines in `kiln/logs/spiderhook-kiln.log`.

## A. Solo / hosted world basics

| # | Do | Expect |
|---|---|---|
| A1 | Load a solo world with SpiderHook enabled and run `/spiderhook` in chat | Reports `SpiderHook 2.1.0`, dynamic layout resolved cleanly (no layout error), `tracked anchors: 0` |
| A2 | Aim at a nearby cliff or stone wall (< 18 m) and double-press `G` (default `PullAutomatically`) | Temporary anchor spawns on the surface and pulls the player to it cleanly; anchor disappears after `RemoveAnchorAfter` seconds (3 s default) once the player moves > 2.5 m away |
| A3 | Stand next to a placed anchor (< 2.5 m) with `KeepWhileStandingOnIt: true` | Anchor stays until you step away (> 2.5 m), then cleans up cleanly |
| A4 | Attempt to dismantle a temporary anchor before it expires | No crafting items are refunded |
| A5 | Set `Mode` to `OnlyPlaceTheAnchor` in Kiln menu -> Mods -> SpiderHook, then double-press `G` on a wall | Temporary anchor appears and waits; pressing the game's normal grapple key plays the full native grapple animation and rope |
| A6 | Set `MaximumRange` to `45` m, switch back to `PullAutomatically`, aim at a cliff 35 m away, and trigger | Helper anchor spawns ~16 m out to begin pull, landing anchor spawns on the cliff, both anchors are cleaned up after landing (or if aborted mid-pull) |
| A7 | Aim at a static structure / roof / bridge within held-item reach and trigger | `Crosshair` hit supplements voxel raycast and anchors onto the structure cleanly |

## B. Triggers, gamepad, and menus

| # | Do | Expect |
|---|---|---|
| B1 | Switch `Trigger` to `SinglePress` and `Hold` (400 ms) in Kiln menu -> Mods -> SpiderHook | Settings apply immediately without restarting; single tap and hold fire as configured |
| B2 | Rebind `SpiderHook: Grapple` in Kiln menu -> Keys | New key works immediately |
| B3 | With a controller, test `Gamepad.Button` (default `Interact`) and `CombineWithSecondButton: true` (`Block` + `Interact`) | Fires cleanly in gameplay; opening the Kiln menu (`Insert`) and navigating with the controller does NOT trigger SpiderHook |

## C. Co-op and dedicated server

| # | Do | Expect |
|---|---|---|
| C1 | Start a dedicated server with `spiderhook-kiln-2.1.0.kiln` in `kiln/mods/` | Server boots cleanly with `spiderhook-kiln-server.json` generated and zero client-API errors |
| C2 | Join the dedicated server with a vanilla client or Kiln client WITHOUT SpiderHook | Player joins cleanly without being kicked or warned |
| C3 | Join with a Kiln client WITH SpiderHook enabled and grapple in `OnlyPlaceTheAnchor` and `PullAutomatically` modes | Server accepts requests within `MaximumAllowedRange`, enforces 250 ms cooldown, spawns/removes temporary anchors cleanly; check whether `PullAutomatically` pulls smoothly or rubber-bands under latency |
| C4 | Trigger a far pull and immediately disconnect or stop the server (`Ctrl+C`) | Server sweeps all temporary anchors (current + landing) before shutdown save so zero stray anchors remain after restart |

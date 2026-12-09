# SpiderHook

Aim at any wall, cliff, roof, or bridge and grapple to it with a temporary hookshot anchor, or place the anchor and grapple it yourself.

Originally created by **notrix** ([Nexus 305](https://www.nexusmods.com/enshrouded/mods/305), MIT license). Updated for Kiln `0.2.0-dev.32.30` (Mod API `0.2.51`) and Enshrouded build `1321983`, and maintained by [Frostdev](https://frostdev.io/kiln).

## What it does

- **PullAutomatically** (default): press your key or gamepad button while aiming at a surface within range to place a temporary grapple anchor (`Hookshot_Target01_PullUp_Front_Craftable`) and pull you toward it automatically.
- **OnlyPlaceTheAnchor**: places the temporary anchor at the wall and waits for you to grapple it with your normal grapple button (full animation and rope).
- **Long-range pulls** (up to 60 m): when the target wall is past the game's ~18.5 m grapple range, SpiderHook places a helper anchor 16 m along your aim line to start the pull and places a landing anchor at the wall.
- **Automatic cleanup**: temporary anchors are removed after `RemoveAnchorAfter` seconds (kept while you stand within 2.5 m when `KeepWhileStandingOnIt` is enabled). Dismantling a temporary anchor does not refund items.
- **Keyboard and gamepad triggers**: supports `SinglePress`, `DoublePress` (default), and `Hold`, plus optional two-button gamepad combos.
- **`/spiderhook` command**: prints mod version, layout resolution status, active capabilities, and tracked anchor count.

## Requirements

- **Kiln `0.2.0-dev.32.30` or later** (Mod API `0.2.51`).
- **Multiplayer (`side: both`, `clients: none`)**:
  - Solo and co-op hosts work out of the box.
  - Vanilla players and players without SpiderHook can join servers running SpiderHook without being kicked.
  - Joined players who also install SpiderHook can send grapple requests to a SpiderHook-enabled server over the optional `spiderhook:main` network channel. (Note: dedicated-server / joined-client behavior has not yet been verified in a live two-machine game session; `OnlyPlaceTheAnchor` uses standard replicated props, while server-driven `PullAutomatically` awaits live multiplayer verification.)

## Install

- **Solo or co-op host:** in the Kiln Launcher, open **Library**, import `spiderhook-kiln-2.1.0.kiln` (or `spiderhook-kiln-2.1.0.zip`), add it to your profile, and press **Play**.
- **Dedicated server:** drop `spiderhook-kiln-2.1.0.kiln` (or unzip the mod folder) into the server's `kiln/mods/` folder and restart the server.

## Controls and settings

- **Keyboard key:** open the Kiln menu (`Insert`) and go to **Keys -> `SpiderHook: Grapple`** (default `G`, shared with other mods). Controller chords (`Pad:...`) can also be bound here.
- **Client settings (`kiln/config/spiderhook-kiln-client.json`, or in the Kiln menu under Mods):**

| Setting | Default | Range / Options | Description |
|---|---|---|---|
| `Mode` | `PullAutomatically` | `PullAutomatically`, `OnlyPlaceTheAnchor` | Pull immediately or leave anchor for manual grapple |
| `RemoveAnchorAfter` | `3` | `1` to `30` s | Seconds before removing finished/unused anchor |
| `KeepWhileStandingOnIt` | `true` | `true` / `false` | Keep anchor while standing within 2.5 m |
| `MaximumRange` | `18` | `5` to `60` m | Maximum grapple target distance from character |
| `Trigger` | `DoublePress` | `SinglePress`, `DoublePress`, `Hold` | Activation gesture for key and gamepad |
| `DoublePressWindow` | `350` | `150` to `800` ms | Max gap between double-press taps |
| `HoldTime` | `400` | `150` to `1500` ms | Duration required for `Hold` trigger |
| `DetailedLog` | `false` | `true` / `false` | Write detailed trace lines to `kiln/logs/spiderhook-kiln.log` |
| `Gamepad.Button` | `Interact` | `Off`, `LockOnTarget`, `ActionSlot1`, `Interact`, `Aim`, `Block`, `SprintCrouch` | Gamepad action to trigger grapple |
| `Gamepad.CombineWithSecondButton` | `false` | `true` / `false` | Require holding a second gamepad button |
| `Gamepad.SecondButton` | `Block` | `ActionSlot1`, `Interact`, `Aim`, `Block` | Held modifier gamepad action |

- **Dedicated server settings (`kiln/config/spiderhook-kiln-server.json`, created only on dedicated servers):**

| Setting | Default | Range | Description |
|---|---|---|---|
| `AllowJoinedPlayers` | `true` | `true` / `false` | Allow joined SpiderHook clients to grapple through the server |
| `MaximumAllowedRange` | `60` | `5` to `60` m | Maximum grapple range permitted for joined clients |
| `DetailedLog` | `false` | `true` / `false` | Write detailed server trace lines to `kiln/logs/spiderhook-kiln.log` |

## Building and testing from source

Point `kiln-sdk` at the `sdk/` directory of a Kiln `0.2.0-dev.32.30` (or newer) release:

```sh
dotnet test tests/Offline -c Release
dotnet build SpiderHook.csproj -c Release -t:KilnPack -p:KilnPackageOutputPath=dist/
kiln lint bin/Release/net10.0
```

## License

MIT License. See [LICENSE](LICENSE) (`Copyright (c) 2026 notrix`).

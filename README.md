![SpiderHook](art/banner_1300x372.png)

# SpiderHook

A [Kiln](https://frostdev.io/kiln) mod for Enshrouded that lets you aim at any wall, cliff, roof, or bridge and grapple to it with a temporary hookshot anchor, or place a temporary anchor and grapple it yourself.

Originally created by **notrix** ([Nexus Mods #305](https://www.nexusmods.com/enshrouded/mods/305), MIT license). Updated for Kiln `0.2.0-dev.32.30+` (Mod API `0.2.51`) and Enshrouded build `1321983` after notrix published the source for community continuation, and maintained by [Frostdev](https://frostdev.io/kiln).

## Features

- **PullAutomatically (default):** press your bound key or gamepad trigger while aiming at any solid surface within range to spawn a temporary hookshot anchor (`Hookshot_Target01_PullUp_Front_Craftable`) and pull yourself toward it automatically.
- **OnlyPlaceTheAnchor:** places the temporary anchor on the targeted surface and waits for you to grapple it with the game's normal grapple button (full native animation and rope).
- **Long-range pulls (up to 60 m):** when a target is past the game's ~18.5 m grapple reach, SpiderHook stages a 16 m helper anchor along your aim line to start the pull and places a landing anchor on the target surface.
- **Automatic cleanup with zero item refunds:** temporary anchors remove themselves after `RemoveAnchorAfter` seconds (staying while you stand within 2.5 m when `KeepWhileStandingOnIt` is enabled), and are swept cleanly on disconnect, unload, and server shutdown so they do not linger in world saves. Dismantling a temporary anchor does not refund crafting materials.
- **Keyboard and gamepad triggers:** supports `SinglePress`, `DoublePress` (default), and `Hold`, plus optional two-button gamepad combos (`CombineWithSecondButton`). Hidden controller buttons inside Kiln menus are ignored so menu navigation never fires a grapple.
- **Dynamic build-resilient layout resolution:** resolves Enshrouded's `PlayerInput`, `HookShot`, and `HookShotTargeting` layouts dynamically through Kiln's `GameTypes` reflection metadata instead of hardcoded byte offsets, fixing the Enshrouded `1321983` `PlayerInput` expansion (`1472 -> 1480` B) and `PlayerInputType` enum shift cleanly.
- **`/spiderhook` status command:** prints the mod version, dynamic layout status, active capabilities, and currently tracked temporary anchor count.

## Install

SpiderHook `2.1.0` requires **Kiln `0.2.0-dev.32.30` or newer** (Mod API `0.2.51`).

1. **Solo or co-op host:** download `spiderhook-kiln-2.1.0.kiln` (the Nexus and GitHub `.zip` wraps that single `.kiln` file). Double-click it, drag it onto the Kiln Launcher, or add it via **Library -> Add mods**, enable it in your profile, and press **Play**.
2. **Dedicated server:** copy `spiderhook-kiln-2.1.0.kiln` into your server's `kiln/mods/` folder and restart the server.
3. **Upgrading from 2.0.0:** if you manually placed the old `spiderhook-kiln` folder in `kiln/mods/`, remove that folder before installing the `.kiln` package (a folder takes priority over a `.kiln` with the same mod ID). Your existing `spiderhook-kiln-client.json` config and `spiderhook.hook` keybinding carry over automatically.

## Multiplayer and servers

SpiderHook uses `side: "both"` and `clients: "none"`:

- **Solo and co-op hosts** work out of the box.
- **Vanilla players and clients without SpiderHook** can join servers running SpiderHook without being kicked.
- **Joined players with SpiderHook** send grapple requests to a SpiderHook-enabled server over the optional `spiderhook:main` v1 network channel, subject to server-side rate limiting, range clamping (`MaximumAllowedRange`), line-of-sight verification, and `AllowJoinedPlayers`.

> **Multiplayer check status:** `2.1.0` is verified with offline unit tests and Kiln's harness; dedicated-server and joined-client gameplay still needs a live two-machine check (`OnlyPlaceTheAnchor` uses normal replicated props, while live client prediction of server-driven `PullAutomatically` pulls should be verified in game).

## Controls and settings

- **Keyboard key:** open the Kiln menu (`Insert`) and go to **Keys -> `SpiderHook: Grapple`** (default `G`, shared). Controller chords (`Pad:...`) can also be bound there.
- **Client settings** (`kiln/config/spiderhook-kiln-client.json`, or in the Kiln menu under **Mods -> SpiderHook**):

| Setting | Default | Range / Options | Description |
|---|---|---|---|
| `Mode` | `PullAutomatically` | `PullAutomatically`, `OnlyPlaceTheAnchor` | Pull immediately or leave anchor for manual grapple |
| `RemoveAnchorAfter` | `3` | `1` to `30` s | Seconds before removing a finished or unused anchor |
| `KeepWhileStandingOnIt` | `true` | `true` / `false` | Keep the anchor while standing within 2.5 m |
| `MaximumRange` | `18` | `5` to `60` m | Maximum grapple target distance from your character |
| `Trigger` | `DoublePress` | `SinglePress`, `DoublePress`, `Hold` | Activation gesture for key and gamepad |
| `DoublePressWindow` | `350` | `150` to `800` ms | Maximum gap between double-press taps |
| `HoldTime` | `400` | `150` to `1500` ms | Hold duration required for `Hold` trigger |
| `DetailedLog` | `false` | `true` / `false` | Write trace lines to `kiln/logs/spiderhook-kiln.log` |
| `Gamepad.Button` | `Interact` | `Off`, `LockOnTarget`, `ActionSlot1`, `Interact`, `Aim`, `Block`, `SprintCrouch` | Gamepad action to trigger grapple |
| `Gamepad.CombineWithSecondButton` | `false` | `true` / `false` | Require holding a second gamepad button |
| `Gamepad.SecondButton` | `Block` | `ActionSlot1`, `Interact`, `Aim`, `Block` | Held modifier gamepad action |

- **Dedicated server settings** (`kiln/config/spiderhook-kiln-server.json`, created only on dedicated servers):

| Setting | Default | Range | Description |
|---|---|---|---|
| `AllowJoinedPlayers` | `true` | `true` / `false` | Allow joined SpiderHook clients to grapple through the server |
| `MaximumAllowedRange` | `60` | `5` to `60` m | Maximum grapple range permitted for joined clients |
| `DetailedLog` | `false` | `true` / `false` | Write detailed server trace lines to `kiln/logs/spiderhook-kiln.log` |

## Building and testing from source

You need the .NET 10 SDK. Kiln's packages are pulled automatically from Kiln `0.2.0-dev.32.30`'s public SDK feed configured in `nuget.config` (`https://frostdev.io/kiln/downloads/0.2.0-dev.32.30/sdk/feed/index.json`); all other packages come from `nuget.org`.

```sh
dotnet build -m:2 -nodeReuse:false
dotnet test tests/Offline -c Release
dotnet build SpiderHook.csproj -c Release -t:KilnPack -p:KilnPackageOutputPath=dist/
```

See [docs/TESTING.md](docs/TESTING.md) for the live in-game verification checklist.

## Credits and license

- **Original author:** **notrix** ([SpiderHook on Nexus Mods #305](https://www.nexusmods.com/enshrouded/mods/305)), who built SpiderHook and released the source under the MIT License for community continuation.
- **Maintenance and Kiln `0.2.0-dev.32.30+` port:** [Frostdev](https://frostdev.io/kiln).
- **License:** MIT License. See [LICENSE](LICENSE) (`Copyright (c) 2026 notrix`).

## Community and support

- **Discord:** Questions, bug reports, and ideas in the [Kiln Discord](https://discord.gg/7pjr8SMTfU).

[![Support Kiln and our mods on Ko-fi](https://frostdev.io/kiln/support/ko-fi-banner.png)](https://ko-fi.com/frostdev_ops)

Kiln and our mods are free. If they make your Enshrouded better, you can support us on [Ko-fi](https://ko-fi.com/frostdev_ops).

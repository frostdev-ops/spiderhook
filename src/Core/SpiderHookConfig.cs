// SPDX-License-Identifier: MIT
using Kiln;

namespace SpiderHook;

public enum HookMode { PullAutomatically, OnlyPlaceTheAnchor }

public enum TriggerStyle { SinglePress, DoublePress, Hold }

public enum GamepadButton { Off, LockOnTarget, ActionSlot1, Interact, Aim, Block, SprintCrouch }

public enum SecondGamepadButton { ActionSlot1, Interact, Aim, Block }

/// <summary>Not a real choice: shows on the settings page where the keyboard key is set.</summary>
public enum KeyHint { SetInKilnMenuUnderKeys }

/// <summary>Client settings (kiln/config/spiderhook-kiln-client.json, and the mod's page in the Kiln menu),
/// preserving the defaults shipped by SpiderHook 2.0.0. The keyboard key itself is set under Keys (default G).</summary>
public sealed class SpiderHookConfig
{
    [Comment("PullAutomatically: the key places an anchor at the wall and pulls you there. OnlyPlaceTheAnchor: the key places it, " +
        "and you grapple it yourself with the normal grapple button (full animation and rope).")]
    public HookMode Mode { get; set; } = HookMode.PullAutomatically;

    [Comment("The keyboard key is set in the Kiln menu under Keys (entry \"SpiderHook: Grapple\", default G). It is shared " +
        "with the game and other mods: they still see the press.")]
    public KeyHint KeyboardKey { get; set; } = KeyHint.SetInKilnMenuUnderKeys;

    [Comment("Remove anchor after (s): how long an anchor stays after the pull has ended. In OnlyPlaceTheAnchor mode, this is also " +
        "how long an unused anchor waits for your grapple."), Range(1, 30)]
    public int RemoveAnchorAfter { get; set; } = 3;

    [Comment("Keep while standing on it: if you are still at the anchor when the time is up, it stays until you move away.")]
    public bool KeepWhileStandingOnIt { get; set; } = true;

    [Comment("Maximum range (m): how far the wall may be from your character. Beyond about 18 m (the game's own grapple range) a " +
        "helper anchor briefly appears in the air on the aim line to start the pull, and a second anchor at the wall is there to " +
        "land on. OnlyPlaceTheAnchor always places at the wall."), Range(5, 60)]
    public int MaximumRange { get; set; } = 18;

    [Comment("How the key or button has to be pressed. Applies to both the keyboard key (Kiln menu > Keys, default G) and the " +
        "gamepad button. A double press avoids clashes with the button's normal function, also in other mods that use the same " +
        "key (a single press reaches them too and may toggle something there). Hold works with every keyboard key; on " +
        "the gamepad it needs a hold-type button (ActionSlot1, Interact, Aim, Block), otherwise double press is used.")]
    public TriggerStyle Trigger { get; set; } = TriggerStyle.DoublePress;

    [Comment("Double press window (ms): maximum time between the two presses."), Range(150, 800)]
    public int DoublePressWindow { get; set; } = 350;

    [Comment("Hold time (ms): how long the key or button must be held."), Range(150, 1500)]
    public int HoldTime { get; set; } = 400;

    [Comment("Detailed log: every press, anchor and pull in kiln/logs/spiderhook-kiln.log. Off: only startup and presses that " +
        "did nothing, with the reason. Turn it on for a bug report.")]
    public bool DetailedLog { get; set; }

    public GamepadSection Gamepad { get; set; } = new();
}

[Comment("The gamepad button, only while you play with a gamepad. On a host, the mod reacts to the game action behind the button " +
    "(the default buttons are named) and ignores it while the game offers a real anchor. On a joined client without host world access, " +
    "it checks the active controller and game action.")]
public sealed class GamepadSection
{
    [Comment("Gamepad button: LockOnTarget (R3), ActionSlot1 (D-Pad Up, hold-type), Interact (Y, hold-type; holding also " +
        "triggers area loot), Aim (LT, hold-type), Block (LB, hold-type), SprintCrouch (L3). Held Block or Aim (Hold trigger or " +
        "as the second button) only place the anchor, since the game refuses the pull in that stance; a single or double press " +
        "can still pull with good timing.")]
    public GamepadButton Button { get; set; } = GamepadButton.Interact;

    [Comment("Combine with a second gamepad button: the second button must be held while the first one triggers.")]
    public bool CombineWithSecondButton { get; set; }

    [Comment("Second gamepad button (held). Only hold-type actions work here; Aim and Block only place the anchor.")]
    public SecondGamepadButton SecondButton { get; set; } = SecondGamepadButton.Block;
}

/// <summary>Dedicated-server settings (kiln/config/spiderhook-kiln-server.json). Only registered on dedicated servers.</summary>
public sealed class SpiderHookServerConfig
{
    [Comment("Allow joined players who have SpiderHook installed to place temporary grapple anchors and grapple through this server.")]
    public bool AllowJoinedPlayers { get; set; } = true;

    [Comment("Maximum range (m) permitted for joined players on this server."), Range(5, 60)]
    public int MaximumAllowedRange { get; set; } = 60;

    [Comment("Detailed log: every grapple request, anchor and pull in kiln/logs/spiderhook-kiln.log.")]
    public bool DetailedLog { get; set; }
}

/// <summary>kiln/logs/spiderhook-kiln.log: fresh each game start, the previous one kept as .old.log. INFO lines are
/// what a player needs (startup, a press that did nothing and why); DEBUG lines are the details for testing.</summary>
internal sealed class ModLog : IDisposable
{
    private const string Tag = "spiderhook: ";
    private readonly Logger? _kiln;
    private readonly object _lock = new();
    private StreamWriter? _file;

    public bool Debug { get; set; }
    public string? Path { get; }

    public ModLog(Logger? kiln, string dataDirectory)
    {
        _kiln = kiln;
        try
        {
            var data = dataDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            var kilnDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(data));   // kiln/data/<id> -> kiln
            var dir = kilnDir is not null && Directory.Exists(System.IO.Path.Combine(kilnDir, "logs"))
                ? System.IO.Path.Combine(kilnDir, "logs") : data;
            Directory.CreateDirectory(dir);
            var path = System.IO.Path.Combine(dir, "spiderhook-kiln.log");
            if (File.Exists(path)) File.Copy(path, System.IO.Path.Combine(dir, "spiderhook-kiln.old.log"), true);
            _file = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            Path = path;
        }
        catch (Exception ex)
        {
            _kiln?.Warn($"{Tag}its own log file could not be opened, logging to kiln.log: {ex.Message}");
        }
    }

    public void Info(string m) => Write("I", m);
    public void Dbg(string m) { if (Debug) Write("D", m); }

    /// <summary>Also in kiln.log.</summary>
    public void Warn(string m)
    {
        _kiln?.Warn(Tag + m);
        Write("W", m);
    }

    private void Write(string level, string m)
    {
        lock (_lock)
        {
            if (_file is null) { if (level != "D") _kiln?.Info(Tag + m); return; }
            try { _file.WriteLine($"[{level} {DateTime.Now:HH:mm:ss.fff}] {m}"); }
            catch { _kiln?.Info(Tag + m); }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _file?.Dispose();
            _file = null;
        }
    }
}

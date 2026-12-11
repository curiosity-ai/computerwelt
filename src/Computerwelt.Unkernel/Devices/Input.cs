// Port of js/core/input.ts: the host side of kwinput
// (drivers/input/kwinput.c): a keyboard, a relative mouse and an absolute
// pointer (a tablet, like QEMU's usb-tablet) as evdev devices (event0,
// event1, event2). Absolute positions are normalised: 0..1 across the
// picture, sent as ABS_X/ABS_Y over 0..AbsMax.
//
// Events are Linux input events (type, code, value; key codes from
// <linux/input-event-codes.h>). They are queued here, IRQ 5 (IRQ_INPUT) is
// raised, and the kernel pulls them with wasm_driver_input_read() into its
// own buffer (12 bytes each: u16 device, type, code, reserved; s32 value).
// The kernel reports through wasm_driver_input_state() which devices some
// program has open. Only then are new presses and motion queued. Releases
// of keys pressed while open always go through, and when a device closes
// with keys or buttons still down, they are released, so the kernel's key
// state never sticks. No import suspends.
//
// Threads: the API is called from any thread and the imports run on the
// kernel's, so one lock guards the queue and the key state; the change
// callback runs outside it.
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text.Json.Nodes;
using Wacs.Core.Runtime;

namespace Computerwelt.Unkernel.Devices;

/// <summary>Linux input event constants (input.ts; &lt;linux/input-event-codes.h&gt;).</summary>
public static class InputCodes
{
    /// <summary>EV_SYN.</summary>
    public const int EvSyn = 0;
    /// <summary>EV_KEY: keys and buttons.</summary>
    public const int EvKey = 1;
    /// <summary>EV_REL: relative motion.</summary>
    public const int EvRel = 2;
    /// <summary>EV_ABS: absolute position.</summary>
    public const int EvAbs = 3;
    /// <summary>SYN_REPORT.</summary>
    public const int SynReport = 0;
    /// <summary>REL_X.</summary>
    public const int RelX = 0;
    /// <summary>REL_Y.</summary>
    public const int RelY = 1;
    /// <summary>REL_WHEEL.</summary>
    public const int RelWheel = 8;
    /// <summary>ABS_X.</summary>
    public const int AbsX = 0;
    /// <summary>ABS_Y.</summary>
    public const int AbsY = 1;
    /// <summary>The tablet's ABS_X/ABS_Y range is 0..AbsMax.</summary>
    public const int AbsMax = 32767;
    /// <summary>BTN_LEFT.</summary>
    public const int BtnLeft = 0x110;
    /// <summary>BTN_RIGHT.</summary>
    public const int BtnRight = 0x111;
    /// <summary>BTN_MIDDLE.</summary>
    public const int BtnMiddle = 0x112;
    /// <summary>kwinput's keyboard (event0; bit 0 of the open mask).</summary>
    public const int Keyboard = 0;
    /// <summary>kwinput's relative mouse (event1; bit 1).</summary>
    public const int Mouse = 1;
    /// <summary>kwinput's absolute pointer (event2; bit 2).</summary>
    public const int Tablet = 2;
}

/// <summary>Which kwinput devices some guest program has open (input.ts InputState).</summary>
/// <param name="Keyboard">The keyboard.</param>
/// <param name="Mouse">The relative mouse.</param>
/// <param name="Tablet">The absolute pointer.</param>
public readonly record struct InputState(bool Keyboard, bool Mouse, bool Tablet);

/// <summary>The input option (<see cref="KernelOptions.Input"/>).</summary>
public sealed record InputOptions
{
    /// <summary>The open state changed. Called on the kernel's thread: return at once.</summary>
    public Action<InputState>? OnChange { get; init; }
}

/// <summary>Counters of kwinput (input.ts InputStats).</summary>
public sealed class InputStats
{
    /// <summary>Events the kernel took.</summary>
    public long Delivered;
    /// <summary>Presses and motion dropped because no program had the device open, or the queue was full.</summary>
    public long Dropped;
}

/// <summary>
/// The host side of kwinput: the guest's keyboard, mouse and tablet (input.ts InputHost,
/// the Evdev surface). <see cref="Kernel.Input"/>; null without input.
/// </summary>
public sealed class InputDevices
{
    /// <summary>Queued events at most; further motion is dropped.</summary>
    const int MaxQueued = 4096;

    readonly record struct Ev(int Device, int Type, int Code, int Value);

    readonly Kernel _k;
    readonly InputOptions _options;
    readonly object _lock = new();
    readonly Queue<Ev> _queue = new();
    HashSet<int> _keys = [];
    HashSet<int> _buttons = [];
    HashSet<int> _tabletButtons = [];
    int _absX = -1, _absY = -1;
    volatile int _mask;

    internal InputDevices(Kernel k, InputOptions options)
    {
        _k = k;
        _options = options;
    }

    /// <summary>Did the kernel ask (wasm_driver_input_init)? False for a kernel without kwinput.</summary>
    public bool Probed { get; private set; }

    /// <summary>Counters.</summary>
    public InputStats Stats { get; } = new();

    /// <summary>The open mask: bit <see cref="InputCodes.Keyboard"/>, <see cref="InputCodes.Mouse"/>, <see cref="InputCodes.Tablet"/>.</summary>
    public int Mask => _mask;

    /// <summary>Some program has the keyboard open.</summary>
    public bool KeyboardOpen => (_mask & (1 << InputCodes.Keyboard)) != 0;

    /// <summary>Some program has the relative mouse open.</summary>
    public bool MouseOpen => (_mask & (1 << InputCodes.Mouse)) != 0;

    /// <summary>Some program has the absolute pointer (tablet) open.</summary>
    public bool TabletOpen => (_mask & (1 << InputCodes.Tablet)) != 0;

    /// <summary>The open state.</summary>
    public InputState State => new(KeyboardOpen, MouseOpen, TabletOpen);

    /// <summary>The open state changed. Raised on the kernel's thread: return at once.</summary>
    public event Action<InputState>? StateChanged;

    /// <summary>
    /// Presses (<paramref name="down"/>) or releases a key, by Linux key code (<see cref="LinuxKeys"/>).
    /// Whether the guest gets it: a press only while the keyboard is open, a release only of a key
    /// it saw pressed. Repeats of a held key are ignored (the device has no EV_REP).
    /// </summary>
    public bool Key(int code, bool down)
    {
        lock (_lock) return Press(_keys, InputCodes.Keyboard, KeyboardOpen, code, down);
    }

    /// <summary>Presses and releases a key.</summary>
    public bool Tap(int code) => Key(code, true) && Key(code, false);

    /// <summary>Presses or releases a mouse button (<see cref="InputCodes.BtnLeft"/>, ...); like <see cref="Key"/>.</summary>
    public bool Button(int code, bool down)
    {
        lock (_lock) return Press(_buttons, InputCodes.Mouse, MouseOpen, code, down);
    }

    /// <summary>Relative pointer motion in pixels (rounded); dropped while the mouse is closed.</summary>
    public bool Move(double dx, double dy)
    {
        int x = Round(dx), y = Round(dy);
        lock (_lock)
        {
            if (!MouseOpen || _queue.Count >= MaxQueued) return Drop();
            if (x == 0 && y == 0) return true;
            if (x != 0) Enqueue(InputCodes.Mouse, InputCodes.EvRel, InputCodes.RelX, x);
            if (y != 0) Enqueue(InputCodes.Mouse, InputCodes.EvRel, InputCodes.RelY, y);
            Report(InputCodes.Mouse);
        }
        _k.RaiseIrq(Kernel.IrqInput);
        return true;
    }

    /// <summary>Wheel clicks: positive = away from the user (up), as REL_WHEEL.</summary>
    public bool Wheel(double clicks) => SendWheel(InputCodes.Mouse, clicks);

    /// <summary>
    /// Moves the absolute pointer to (<paramref name="x"/>, <paramref name="y"/>), normalised: 0..1 from
    /// the left and top edges of the picture (clamped). For pixel px of a mode <c>width</c> wide,
    /// x = (px + 0.5) / width lands on it. Dropped while the tablet is closed.
    /// </summary>
    public bool MoveTo(double x, double y)
    {
        lock (_lock)
        {
            if (!TabletOpen || _queue.Count >= MaxQueued) return Drop();
            int ax = (int)Math.Min(InputCodes.AbsMax, Math.Max(0, Math.Floor(x * (InputCodes.AbsMax + 1))));
            int ay = (int)Math.Min(InputCodes.AbsMax, Math.Max(0, Math.Floor(y * (InputCodes.AbsMax + 1))));
            bool sx = ax != _absX, sy = ay != _absY;
            _absX = ax;
            _absY = ay;
            if (!sx && !sy) return true;
            if (sx) Enqueue(InputCodes.Tablet, InputCodes.EvAbs, InputCodes.AbsX, ax);
            if (sy) Enqueue(InputCodes.Tablet, InputCodes.EvAbs, InputCodes.AbsY, ay);
            Report(InputCodes.Tablet);
        }
        _k.RaiseIrq(Kernel.IrqInput);
        return true;
    }

    /// <summary>Presses or releases a button of the absolute pointer; like <see cref="Button"/>.</summary>
    public bool TabletButton(int code, bool down)
    {
        lock (_lock) return Press(_tabletButtons, InputCodes.Tablet, TabletOpen, code, down);
    }

    /// <summary>Wheel clicks on the absolute pointer; like <see cref="Wheel"/>.</summary>
    public bool TabletWheel(double clicks) => SendWheel(InputCodes.Tablet, clicks);

    /// <summary>Releases every key and button the guest saw pressed (e.g. when the host window loses focus).</summary>
    public void ReleaseAll()
    {
        lock (_lock) ReleaseAllLocked();
    }

    void ReleaseAllLocked()
    {
        foreach (int c in _keys.ToArray()) Press(_keys, InputCodes.Keyboard, KeyboardOpen, c, false);
        foreach (int b in _buttons.ToArray()) Press(_buttons, InputCodes.Mouse, MouseOpen, b, false);
        foreach (int b in _tabletButtons.ToArray()) Press(_tabletButtons, InputCodes.Tablet, TabletOpen, b, false);
    }

    static int Round(double v) => (int)Math.Clamp(Math.Round(v, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);

    bool SendWheel(int device, double clicks)
    {
        int n = Round(clicks);
        lock (_lock)
        {
            if ((_mask & (1 << device)) == 0) return Drop();
            if (n == 0) return true;
            Enqueue(device, InputCodes.EvRel, InputCodes.RelWheel, n);
            Report(device);
        }
        _k.RaiseIrq(Kernel.IrqInput);
        return true;
    }

    /// <summary>A key or button change (the lock held).</summary>
    bool Press(HashSet<int> held, int device, bool open, int code, bool down)
    {
        if (down)
        {
            if (!open) return Drop();
            if (!held.Add(code)) return true;
        }
        else if (!held.Remove(code)) return false;
        Enqueue(device, InputCodes.EvKey, code, down ? 1 : 0);
        Report(device);
        _k.RaiseIrq(Kernel.IrqInput);
        return true;
    }

    bool Drop()
    {
        Interlocked.Increment(ref Stats.Dropped);
        return false;
    }

    void Enqueue(int device, int type, int code, int value) => _queue.Enqueue(new Ev(device, type, code, value));

    void Report(int device) => _queue.Enqueue(new Ev(device, InputCodes.EvSyn, InputCodes.SynReport, 0));

    static long Ptr(in Value v) => v.Type == Wacs.Core.Types.Defs.ValType.I64 ? v.Data.Int64 : (uint)v.Data.Int32;

    internal void Register(HostImports imports)
    {
        imports.Add("unkernel", "wasm_driver_input_init", (_, r) =>
        {
            Probed = true;
            r[0] = new Value(0L);
        });
        imports.Add("unkernel", "wasm_driver_input_read", (a, r) =>
        {
            long buf = Ptr(a[0]), max = Ptr(a[1]);
            int n;
            lock (_lock)
            {
                n = (int)Math.Min(max, _queue.Count);
                if (n > 0)
                {
                    Span<byte> dst = _k.Memory.Span(buf, n * 12);
                    for (int i = 0; i < n; i++)
                    {
                        Ev e = _queue.Dequeue();
                        Span<byte> d = dst.Slice(i * 12, 12);
                        BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)e.Device);
                        BinaryPrimitives.WriteUInt16LittleEndian(d[2..], (ushort)e.Type);
                        BinaryPrimitives.WriteUInt16LittleEndian(d[4..], (ushort)e.Code);
                        BinaryPrimitives.WriteUInt16LittleEndian(d[6..], 0);
                        BinaryPrimitives.WriteInt32LittleEndian(d[8..], e.Value);
                    }
                }
            }
            if (n > 0) Interlocked.Add(ref Stats.Delivered, n);
            r[0] = new Value((long)Math.Max(n, 0));
        });
        imports.Add("unkernel", "wasm_driver_input_state", (a, _) =>
        {
            int mask = a[0].Data.Int32;
            lock (_lock)
            {
                int closed = _mask & ~mask;
                _mask = mask;
                // A device closed with keys or buttons down: release them, so the
                // kernel's key state matches (the next press must be a change).
                if ((closed & (1 << InputCodes.Keyboard)) != 0) foreach (int c in _keys.ToArray()) Press(_keys, InputCodes.Keyboard, false, c, false);
                if ((closed & (1 << InputCodes.Mouse)) != 0) foreach (int b in _buttons.ToArray()) Press(_buttons, InputCodes.Mouse, false, b, false);
                if ((closed & (1 << InputCodes.Tablet)) != 0)
                {
                    foreach (int b in _tabletButtons.ToArray()) Press(_tabletButtons, InputCodes.Tablet, false, b, false);
                    _absX = _absY = -1;
                }
            }
            Notify();
        });
    }

    void Notify()
    {
        InputState s = State;
        try
        {
            _options.OnChange?.Invoke(s);
            StateChanged?.Invoke(s);
        }
        catch (Exception e)
        {
            _k.Log($"[input] a state handler failed: {e.Message}");
        }
    }

    /// <summary>The state a snapshot keeps (input.ts InputSnapshot), or null before the driver started.</summary>
    internal JsonObject? SaveState()
    {
        if (!Probed) return null;
        lock (_lock)
        {
            var queue = new JsonArray();
            foreach (Ev e in _queue)
            {
                queue.Add(e.Device);
                queue.Add(e.Type);
                queue.Add(e.Code);
                queue.Add(e.Value);
            }
            return new JsonObject
            {
                ["mask"] = _mask,
                ["keys"] = DeviceJson.Array(_keys),
                ["buttons"] = DeviceJson.Array(_buttons),
                ["tabletButtons"] = DeviceJson.Array(_tabletButtons),
                ["queue"] = queue,
            };
        }
    }

    /// <summary>
    /// A restored snapshot: the kernel does not call init or report the open state again, so take
    /// them from the snapshot. The guest still gets the events it had not read, then a release of
    /// every key and button it saw pressed (the host's keys are not held in the new session).
    /// </summary>
    internal void RestoreState(JsonObject s)
    {
        Probed = true;
        static HashSet<int> Set(JsonNode? n)
        {
            var h = new HashSet<int>();
            if (n is JsonArray a) foreach (JsonNode? x in a) h.Add(DeviceJson.Int(x));
            return h;
        }
        lock (_lock)
        {
            _mask = DeviceJson.Int(s["mask"]);
            _queue.Clear();
            if (s["queue"] is JsonArray q)
            {
                for (int i = 0; i + 3 < q.Count && _queue.Count < MaxQueued; i += 4)
                    _queue.Enqueue(new Ev(DeviceJson.Int(q[i]), DeviceJson.Int(q[i + 1]), DeviceJson.Int(q[i + 2]), DeviceJson.Int(q[i + 3])));
            }
            _keys = Set(s["keys"]);
            _buttons = Set(s["buttons"]);
            _tabletButtons = Set(s["tabletButtons"]);
            _absX = _absY = -1;
            ReleaseAllLocked();
        }
        // (the IRQ bits were cleared by the restore; RaiseIrq before the kernel runs only sets the bit)
        lock (_lock)
        {
            if (_queue.Count > 0) _k.RaiseIrq(Kernel.IrqInput);
        }
        Notify();
    }
}

/// <summary>
/// Linux key codes by name (input.ts DOM_CODE_TO_LINUX): the names of DOM's KeyboardEvent.code
/// (the physical key of a US-layout PC keyboard: "KeyA", "Digit1", "Enter", "ArrowUp", "F5", ...),
/// and short aliases ("a", "1", "enter", "esc", "ctrl", "up", ...), case-insensitive.
/// </summary>
public static class LinuxKeys
{
    /// <summary>KEY_ESC.</summary>
    public const int Escape = 1;
    /// <summary>KEY_BACKSPACE.</summary>
    public const int Backspace = 14;
    /// <summary>KEY_TAB.</summary>
    public const int Tab = 15;
    /// <summary>KEY_ENTER.</summary>
    public const int Enter = 28;
    /// <summary>KEY_LEFTCTRL.</summary>
    public const int LeftCtrl = 29;
    /// <summary>KEY_LEFTSHIFT.</summary>
    public const int LeftShift = 42;
    /// <summary>KEY_LEFTALT.</summary>
    public const int LeftAlt = 56;
    /// <summary>KEY_SPACE.</summary>
    public const int Space = 57;
    /// <summary>KEY_A.</summary>
    public const int A = 30;
    /// <summary>KEY_UP.</summary>
    public const int Up = 103;
    /// <summary>KEY_LEFT.</summary>
    public const int Left = 105;
    /// <summary>KEY_RIGHT.</summary>
    public const int Right = 106;
    /// <summary>KEY_DOWN.</summary>
    public const int Down = 108;

    /// <summary>Linux key codes by DOM KeyboardEvent.code (exactly upstream's table).</summary>
    public static readonly FrozenDictionary<string, int> DomCodes = BuildDom();

    static readonly FrozenDictionary<string, int> s_names = BuildNames();

    static FrozenDictionary<string, int> BuildDom()
    {
        var m = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Escape"] = 1, ["Minus"] = 12, ["Equal"] = 13, ["Backspace"] = 14, ["Tab"] = 15,
            ["BracketLeft"] = 26, ["BracketRight"] = 27, ["Enter"] = 28, ["ControlLeft"] = 29,
            ["Semicolon"] = 39, ["Quote"] = 40, ["Backquote"] = 41, ["ShiftLeft"] = 42, ["Backslash"] = 43,
            ["Comma"] = 51, ["Period"] = 52, ["Slash"] = 53, ["ShiftRight"] = 54, ["NumpadMultiply"] = 55,
            ["AltLeft"] = 56, ["Space"] = 57, ["CapsLock"] = 58, ["NumLock"] = 69, ["ScrollLock"] = 70,
            ["Numpad7"] = 71, ["Numpad8"] = 72, ["Numpad9"] = 73, ["NumpadSubtract"] = 74,
            ["Numpad4"] = 75, ["Numpad5"] = 76, ["Numpad6"] = 77, ["NumpadAdd"] = 78,
            ["Numpad1"] = 79, ["Numpad2"] = 80, ["Numpad3"] = 81, ["Numpad0"] = 82, ["NumpadDecimal"] = 83,
            ["IntlBackslash"] = 86, ["F11"] = 87, ["F12"] = 88, ["IntlRo"] = 89, ["NumpadEnter"] = 96,
            ["ControlRight"] = 97, ["NumpadDivide"] = 98, ["PrintScreen"] = 99, ["AltRight"] = 100,
            ["Home"] = 102, ["ArrowUp"] = 103, ["PageUp"] = 104, ["ArrowLeft"] = 105, ["ArrowRight"] = 106,
            ["End"] = 107, ["ArrowDown"] = 108, ["PageDown"] = 109, ["Insert"] = 110, ["Delete"] = 111,
            ["AudioVolumeMute"] = 113, ["AudioVolumeDown"] = 114, ["AudioVolumeUp"] = 115,
            ["Power"] = 116, ["NumpadEqual"] = 117, ["Pause"] = 119, ["NumpadComma"] = 121,
            ["IntlYen"] = 124, ["MetaLeft"] = 125, ["MetaRight"] = 126, ["ContextMenu"] = 127,
        };
        const string digits = "1234567890";
        for (int i = 0; i < digits.Length; i++) m["Digit" + digits[i]] = 2 + i;
        foreach ((string keys, int b) in new[] { ("QWERTYUIOP", 16), ("ASDFGHJKL", 30), ("ZXCVBNM", 44) })
            for (int i = 0; i < keys.Length; i++) m["Key" + keys[i]] = b + i;
        for (int i = 1; i <= 10; i++) m["F" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = 58 + i;
        for (int i = 13; i <= 24; i++) m["F" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = 170 + i;
        return m.ToFrozenDictionary(StringComparer.Ordinal);
    }

    static FrozenDictionary<string, int> BuildNames()
    {
        var m = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach ((string k, int v) in DomCodes)
        {
            m[k] = v;
            if (k.StartsWith("Key", StringComparison.Ordinal) || k.StartsWith("Digit", StringComparison.Ordinal)) m[k[^1..]] = v;
        }
        foreach ((string alias, string dom) in new[]
        {
            ("esc", "Escape"), ("return", "Enter"), ("ctrl", "ControlLeft"), ("control", "ControlLeft"),
            ("shift", "ShiftLeft"), ("alt", "AltLeft"), ("meta", "MetaLeft"), ("super", "MetaLeft"),
            ("up", "ArrowUp"), ("down", "ArrowDown"), ("left", "ArrowLeft"), ("right", "ArrowRight"),
            ("pgup", "PageUp"), ("pgdn", "PageDown"), ("del", "Delete"), ("ins", "Insert"),
            ("-", "Minus"), ("=", "Equal"), ("[", "BracketLeft"), ("]", "BracketRight"), (";", "Semicolon"),
            ("'", "Quote"), ("`", "Backquote"), ("\\", "Backslash"), (",", "Comma"), (".", "Period"), ("/", "Slash"),
            (" ", "Space"),
        })
            m[alias] = DomCodes[dom];
        return m.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The Linux key code of a DOM KeyboardEvent.code (input.ts domCodeToLinux), or null.</summary>
    public static int? FromDomCode(string code) => DomCodes.TryGetValue(code, out int v) ? v : null;

    /// <summary>The Linux key code of a key name: a DOM code or an alias, case-insensitive; or null.</summary>
    public static int? FromName(string name) => s_names.TryGetValue(name, out int v) ? v : null;

    /// <summary>The evdev button of a DOM MouseEvent.button (0 left, 1 middle, 2 right) (input.ts domButtonToLinux), or null.</summary>
    public static int? FromDomButton(int button) => button switch
    {
        0 => InputCodes.BtnLeft,
        1 => InputCodes.BtnMiddle,
        2 => InputCodes.BtnRight,
        _ => null,
    };
}

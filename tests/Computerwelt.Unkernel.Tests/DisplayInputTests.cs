using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.Devices;

namespace Computerwelt.Unkernel.Tests;

/// <summary>One booted machine with a 320x240 display (and so input), shared by <see cref="DisplayInputTests"/>.</summary>
public sealed class DisplayMachine : IAsyncLifetime
{
    public readonly List<DisplayMode?> Modes = [];
    public readonly List<InputState> States = [];

    public LinuxSandbox Linux { get; private set; } = null!;

    public Display Display => Linux.Kernel!.Display!;

    public InputDevices Input => Linux.Kernel!.Input!;

    public async Task InitializeAsync()
    {
        Linux = DisplayInputTests.Builder()
            .WithDisplay(new DisplayOptions
            {
                Size = new DisplaySize(320, 240, 96),
                OnChange = m => { lock (Modes) Modes.Add(m); },
            })
            .WithInput(new InputOptions { OnChange = s => { lock (States) States.Add(s); } })
            .Build();
        await Linux.StartAsync();
    }

    public Task DisposeAsync() => Linux.DisposeAsync().AsTask();
}

public class DisplayInputTests(DisplayMachine machine) : IClassFixture<DisplayMachine>
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    LinuxSandbox Linux => machine.Linux;

    // 128 MiB: these machines run beside the other classes' (each guest is one managed array).
    internal static LinuxSandboxBuilder Builder() => LinuxSandbox.CreateBuilder()
        .WithMemory(128)
        .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(60), MaxOutputBytes = 1 << 20 })
        .WithLog(_ => { });

    static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("waited for " + what);
            await Task.Delay(10);
        }
    }

    static async Task<string> Sh(LinuxSandbox linux, string script)
    {
        ExecResult r = await linux.ExecAsync(script);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout.ToString();
    }

    [Fact]
    public async Task TheGuestHasAFramebufferAndThreeEvdevDevices()
    {
        string devs = await Sh(Linux, "ls /dev/fb0 /dev/input; grep -h ^N: /proc/bus/input/devices");
        Assert.Contains("/dev/fb0", devs, StringComparison.Ordinal);
        Assert.Contains("event0\nevent1\nevent2", devs, StringComparison.Ordinal);
        Assert.Contains("kwinput keyboard", devs, StringComparison.Ordinal);
        Assert.Contains("kwinput mouse", devs, StringComparison.Ordinal);
        Assert.Contains("kwinput tablet", devs, StringComparison.Ordinal);
        Assert.True(machine.Display.Probed);
        Assert.True(machine.Input.Probed);
    }

    [Fact]
    public async Task WithoutTheOptions_TheGuestHasNoDisplayAndNoInput()
    {
        await using LinuxSandbox plain = Builder().Build();
        string devs = await Sh(plain, "ls /dev/fb0 /dev/input 2>&1; echo; cat /proc/bus/input/devices");
        Assert.Contains("/dev/fb0: No such file or directory", devs, StringComparison.Ordinal);
        Assert.DoesNotContain("kwinput", devs, StringComparison.Ordinal);
        Assert.Null(plain.Kernel!.Display);
        Assert.Null(plain.Kernel!.Input);
    }

    [Fact]
    public async Task InputAlone_GivesTheDevicesWithoutAFramebuffer()
    {
        await using LinuxSandbox linux = Builder().WithInput().Build();
        string devs = await Sh(linux, "ls /dev/fb0 2>&1; ls /dev/input");
        Assert.Contains("No such file", devs, StringComparison.Ordinal);
        Assert.Contains("event2", devs, StringComparison.Ordinal);
        Assert.Null(linux.Kernel!.Display);
    }

    [Fact]
    public async Task APatternTheGuestDraws_ReachesTheHost()
    {
        Display display = machine.Display;
        long attaches = display.Stats.Attaches;
        // The guest holds the device open (the pixels exist only meanwhile; one program at a
        // time: a second open is EBUSY), waits for the pattern, draws it through that open file,
        // and keeps the picture up.
        await Sh(Linux, "rm -f /tmp/fb-go /tmp/fb-pattern");
        Task<ExecResult> guest = Linux.ExecAsync("""
            exec 3<>/dev/fb0
            while [ ! -f /tmp/fb-go ]; do usleep 10000; done
            cat /tmp/fb-pattern >&3
            cat /sys/class/graphics/fb0/virtual_size
            (: > /dev/fb0) 2>&1
            touch /tmp/fb-drawn
            while [ ! -f /tmp/fb-done ]; do usleep 10000; done
            """).AsTask();
        await Until(() => display.Mode is not null, "the guest to open /dev/fb0");
        DisplayMode mode = display.Mode!.Value;
        Assert.Equal(new DisplayMode(320, 240, 320 * 4, DisplayFormats.Xrgb8888), mode);
        Assert.True(display.Stats.Attaches > attaches);
        lock (machine.Modes) Assert.Contains(mode, machine.Modes);

        // Each pixel: B = x, G = y, R = (x + y) & 0xff.
        var pattern = new byte[mode.Stride * mode.Height];
        for (int y = 0; y < mode.Height; y++)
            for (int x = 0; x < mode.Width; x++)
            {
                int o = y * mode.Stride + x * 4;
                pattern[o] = (byte)x;
                pattern[o + 1] = (byte)y;
                pattern[o + 2] = (byte)(x + y);
            }
        await Linux.WriteFileAsync("/tmp/fb-pattern", pattern);
        await Linux.WriteFileAsync("/tmp/fb-go", "1"u8.ToArray());
        await Until(() => display.ReadFrame() is { } f && f.Pixels.AsSpan().SequenceEqual(pattern), "the pattern on the display");

        DisplayFrame frame = display.ReadFrame()!;
        Assert.Equal(0xff0c0507u, frame[7, 5]);
        byte[] rgba = frame.ToRgba();
        Assert.Equal([12, 5, 7, 255], rgba.AsSpan((5 * 320 + 7) * 4, 4).ToArray());
        byte[] again = display.ReadRgba(out DisplayMode m2)!;
        Assert.Equal(mode, m2);
        Assert.Equal(rgba, again);
        byte[] ppm = frame.ToPpm();
        Assert.StartsWith("P6\n320 240\n255\n", Encoding.ASCII.GetString(ppm, 0, 15), StringComparison.Ordinal);
        Assert.Equal(15 + 320 * 240 * 3, ppm.Length);
        var buf = new byte[mode.Stride * mode.Height];
        Assert.Equal(mode, display.ReadFrame(buf));
        Assert.Equal(pattern, buf);

        // The frame stream gives it too.
        using (var cts = new CancellationTokenSource(Wait))
        {
            await foreach (DisplayFrame f in display.FramesAsync(TimeSpan.FromMilliseconds(20), cts.Token))
            {
                Assert.Equal(pattern, f.Pixels);
                break;
            }
        }

        await Linux.WriteFileAsync("/tmp/fb-done", "1"u8.ToArray());
        ExecResult r = await guest;
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("320,240\n", r.Stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("Resource busy", r.Stdout.ToString(), StringComparison.Ordinal);
        // The last close detaches: nothing is shown.
        await Until(() => display.Mode is null, "the detach");
        Assert.Null(display.ReadFrame());
        lock (machine.Modes) Assert.Null(machine.Modes[^1]);
    }

    /// <summary>evdev's struct input_event on aarch64: a 16-byte timeval, then u16 type, u16 code, s32 value.</summary>
    static List<(int Type, int Code, int Value)> Events(ReadOnlySpan<byte> raw)
    {
        var list = new List<(int, int, int)>();
        for (int o = 0; o + 24 <= raw.Length; o += 24)
            list.Add((BinaryPrimitives.ReadUInt16LittleEndian(raw[(o + 16)..]), BinaryPrimitives.ReadUInt16LittleEndian(raw[(o + 18)..]), BinaryPrimitives.ReadInt32LittleEndian(raw[(o + 20)..])));
        return list;
    }

    async Task<List<(int Type, int Code, int Value)>> Read(string device, int events, Func<bool> open, Action send)
    {
        Task<ExecResult> reader = Linux.ExecAsync($"dd if=/dev/input/{device} bs=24 count={events} 2>/dev/null").AsTask();
        await Until(open, device + " open");
        send();
        ExecResult r = await reader.WaitAsync(Wait);
        Assert.Equal(0, r.ExitCode);
        return Events(r.Stdout.ToArray());
    }

    [Fact]
    public async Task KeysReachTheGuest_AsEvdevEvents()
    {
        InputDevices input = machine.Input;
        await Until(() => !input.KeyboardOpen, "the keyboard closed");
        long dropped = input.Stats.Dropped;
        Assert.False(input.Key(LinuxKeys.A, true));
        Assert.Equal(dropped + 1, input.Stats.Dropped);

        int b = LinuxKeys.FromName("b")!.Value;
        List<(int, int, int)> ev = await Read("event0", 4, () => input.KeyboardOpen, () =>
        {
            Assert.True(input.Tap(b));
        });
        Assert.Equal([(1, 48, 1), (0, 0, 0), (1, 48, 0), (0, 0, 0)], ev);
        lock (machine.States) Assert.Contains(machine.States, s => s.Keyboard);
    }

    [Fact]
    public async Task AKeyHeldWhenTheProgramCloses_IsReleased()
    {
        InputDevices input = machine.Input;
        await Until(() => !input.KeyboardOpen, "the keyboard closed");
        List<(int, int, int)> ev = await Read("event0", 2, () => input.KeyboardOpen, () => Assert.True(input.Key(LinuxKeys.Enter, true)));
        Assert.Equal([(1, 28, 1), (0, 0, 0)], ev);
        await Until(() => !input.KeyboardOpen, "the keyboard closed again");
        // Released by the close: a release now is of a key the guest does not hold.
        Assert.False(input.Key(LinuxKeys.Enter, false));
        // The next program sees a fresh press, not a repeat.
        ev = await Read("event0", 2, () => input.KeyboardOpen, () => Assert.True(input.Key(LinuxKeys.Enter, true)));
        Assert.Equal([(1, 28, 1), (0, 0, 0)], ev);
    }

    [Fact]
    public async Task MouseMotionAndButtons_ReachTheGuest()
    {
        InputDevices input = machine.Input;
        await Until(() => !input.MouseOpen, "the mouse closed");
        List<(int, int, int)> ev = await Read("event1", 7, () => input.MouseOpen, () =>
        {
            Assert.True(input.Move(5, -3));
            Assert.True(input.Button(InputCodes.BtnLeft, true));
            Assert.True(input.Wheel(1));
        });
        Assert.Equal([(2, 0, 5), (2, 1, -3), (0, 0, 0), (1, 0x110, 1), (0, 0, 0), (2, 8, 1), (0, 0, 0)], ev);
        await Until(() => !input.MouseOpen, "the mouse closed again");
        Assert.False(input.Button(InputCodes.BtnLeft, false));
    }

    [Fact]
    public async Task TheTablet_SendsNormalisedPositions()
    {
        InputDevices input = machine.Input;
        await Until(() => !input.TabletOpen, "the tablet closed");
        List<(int, int, int)> ev = await Read("event2", 5, () => input.TabletOpen, () =>
        {
            Assert.True(input.MoveTo(0.5, 0.25));
            Assert.True(input.MoveTo(0.5, 0.25)); // the same place: nothing sent
            Assert.True(input.MoveTo(2, 0.25));   // clamped; only X changes
        });
        Assert.Equal([(3, 0, 16384), (3, 1, 8192), (0, 0, 0), (3, 0, 32767), (0, 0, 0)], ev);
    }

    [Fact]
    public void Conversions_MatchUpstream()
    {
        // Two pixels XRGB, stride 12 (one padding pixel a row), two rows.
        var mode = new DisplayMode(2, 2, 12, DisplayFormats.Xrgb8888);
        byte[] px = [1, 2, 3, 99, 4, 5, 6, 99, 0, 0, 0, 0, 7, 8, 9, 0, 10, 11, 12, 0, 0, 0, 0, 0];
        var rgba = new byte[16];
        Display.XrgbToRgba(px, mode, rgba);
        Assert.Equal([3, 2, 1, 255, 6, 5, 4, 255, 9, 8, 7, 255, 12, 11, 10, 255], rgba);
        Display.XrgbToRgba(px, mode with { Format = DisplayFormats.Argb8888 }, rgba);
        Assert.Equal([3, 2, 1, 99, 6, 5, 4, 99, 9, 8, 7, 0, 12, 11, 10, 0], rgba);
        byte[] ppm = Display.FrameToPpm(rgba, 2, 2);
        Assert.Equal("P6\n2 2\n255\n"u8.ToArray().Concat(new byte[] { 3, 2, 1, 6, 5, 4, 9, 8, 7, 12, 11, 10 }), ppm);

        Assert.Equal(30, LinuxKeys.FromDomCode("KeyA"));
        Assert.Equal(2, LinuxKeys.FromDomCode("Digit1"));
        Assert.Equal(11, LinuxKeys.FromDomCode("Digit0"));
        Assert.Equal(59, LinuxKeys.FromDomCode("F1"));
        Assert.Equal(183, LinuxKeys.FromDomCode("F13"));
        Assert.Equal(103, LinuxKeys.FromName("up"));
        Assert.Equal(1, LinuxKeys.FromName("ESC"));
        Assert.Equal(44, LinuxKeys.FromName("Z"));
        Assert.Null(LinuxKeys.FromDomCode("a"));
        Assert.Equal(InputCodes.BtnRight, LinuxKeys.FromDomButton(2));
    }

    [Fact]
    public async Task ASnapshot_KeepsTheDisplayAndInput_AndARestoreNeedsThem()
    {
        KernelSnapshot snap;
        await using (LinuxSandbox linux = Builder().WithDisplay(new DisplayOptions { Size = new DisplaySize(256, 128, 96) }).Build())
        {
            // A program holds /dev/fb0 open across the snapshot, with a picture up. It runs
            // apart from the exec (whose vsock connection a restore resets, killing its session).
            await linux.WriteFileAsync("/tmp/holder", """
                exec 3<>/dev/fb0
                printf '\x11\x22\x33\x00' >&3
                while [ ! -f /tmp/next ]; do usleep 10000; done
                exec 3>&-
                exec 3<>/dev/fb0
                printf '\x44\x55\x66\x00' >&3
                sleep 3600
                """u8.ToArray());
            await Sh(linux, "setsid sh /tmp/holder </dev/null >/dev/null 2>&1 &");
            await Until(() => linux.Kernel!.Display!.ReadFrame() is { } f && f[0, 0] == 0xff332211u, "the picture");
            Assert.False(linux.Kernel!.Input!.Key(LinuxKeys.A, true));
            snap = await linux.SnapshotAsync(new SnapshotOptions { Stop = true });
        }
        var d = (JsonObject)snap.Devices["display"]!;
        Assert.Equal(256, (int)d["mode"]!["width"]!);
        Assert.Equal(128, (int)d["mode"]!["height"]!);
        Assert.Equal(1024, (int)d["mode"]!["stride"]!);
        Assert.Equal(DisplayFormats.Xrgb8888, (uint)d["mode"]!["format"]!);
        Assert.NotEqual(0L, (long)d["addr"]!);
        Assert.Equal(96.0, (double)d["offered"]!["dpi"]!);
        Assert.Equal(0, (int)snap.Devices["input"]!["mask"]!);

        KernelSnapshot decoded = KernelSnapshot.Decode(snap.Encode());
        var heard = new List<DisplayMode?>();
        await using (LinuxSandbox restored = Builder().FromSnapshot(decoded).WithDisplay(new DisplayOptions { OnChange = heard.Add }).Build())
        {
            await restored.StartAsync();
            Display display = restored.Kernel!.Display!;
            Assert.Equal(new DisplayMode(256, 128, 1024, DisplayFormats.Xrgb8888), display.Mode);
            Assert.Equal([display.Mode], heard);
            Assert.Equal(0xff332211u, display.ReadFrame()![0, 0]);
            // The holder still runs: it closes, opens again (a new attach) and draws.
            await Sh(restored, "touch /tmp/next");
            await Until(() => display.ReadFrame()![0, 0] == 0xff665544u, "the new picture");
        }

        Assert.Contains("the snapshot has a display device, which this machine is not given", Refusal(decoded, new KernelOptions()), StringComparison.Ordinal);
        Assert.Contains("the snapshot has a display device", Refusal(decoded, new KernelOptions { Input = new InputOptions() }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InputAlone_IsCheckedAtARestore()
    {
        KernelSnapshot snap;
        await using (LinuxSandbox linux = Builder().WithInput().Build())
        {
            await Sh(linux, "true");
            snap = await linux.SnapshotAsync(new SnapshotOptions { Stop = true });
        }
        Assert.True(snap.Devices.ContainsKey("input"));
        Assert.False(snap.Devices.ContainsKey("display"));
        Assert.Contains("the snapshot has an input device, which this machine is not given", Refusal(snap, new KernelOptions()), StringComparison.Ordinal);
        await using LinuxSandbox restored = Builder().FromSnapshot(snap).WithInput().Build();
        List<(int, int, int)> ev;
        Task<ExecResult> reader = restored.ExecAsync("dd if=/dev/input/event0 bs=24 count=2 2>/dev/null").AsTask();
        await Until(() => restored.Kernel?.Input?.KeyboardOpen == true, "the keyboard open");
        Assert.True(restored.Kernel!.Input!.Key(LinuxKeys.Space, true));
        ev = Events((await reader.WaitAsync(Wait)).Stdout.ToArray());
        Assert.Equal([(1, 57, 1), (0, 0, 0)], ev);
    }

    static string Refusal(KernelSnapshot snap, KernelOptions options)
    {
        using var k = new Kernel(options with { Restore = snap, Log = _ => { } });
        try
        {
            _ = k.BootAsync();
        }
        catch (SnapshotException e)
        {
            return e.Message;
        }
        throw new Xunit.Sdk.XunitException("the restore was not refused");
    }
}

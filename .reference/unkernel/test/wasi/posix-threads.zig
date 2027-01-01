// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The processes, files and terminals of posix.h in a wasi-threads program, with
// a terminal on stdin: threads that ask for files and the terminal's settings
// at once each get their own answers, a thread blocked in wait() holds up no
// other, a signal is seen while threads run (it interrupts the program's own
// thread only), and a thread's exec replaces them all. Built as threads.zig.
const std = @import("std");

pub const panic = std.debug.no_panic;

const Spawn = extern struct {
    path: [*:0]const u8,
    argv: [*:null]const ?[*:0]const u8,
    envp: u32 = 0,
    cwd: u32 = 0,
    actions: u32 = 0,
    n_actions: u32 = 0,
    flags: u32 = 0,
    pgroup: u32 = 0,
    sigmask: u64 = 0,
    sigdefault: u64 = 0,
    uid: u32 = 0,
    gid: u32 = 0,
    groups: u32 = 0,
    n_groups: u32 = 0,
    umask: u32 = 0,
    tty: u32 = 0,
    policy: u32 = 0,
    priority: i32 = 0,
};
const Action = extern struct { op: u32, fd: u32, arg: u32, mode: u32 = 0, path: [*:0]const u8 };
const Status = extern struct { pid: i32 = -1, state: u32 = 0, value: u32 = 0, detail: u32 = 0, user: u64 = 0, system: u64 = 0 };
const Info = extern struct { signal: u32 = 0, code: u32 = 0, pid: i32 = 0, uid: u32 = 0, value: i32 = 0, state: u32 = 0, status: u32 = 0, timer: i32 = 0, overrun: u32 = 0 };
const posix = struct {
    extern "posix_v0" fn start_info(info: *[12]u32, size: u32, known: *u32) i32;
    extern "posix_v0" fn spawn(sp: *const Spawn, size: u32, pid: *i32) i32;
    extern "posix_v0" fn exec(sp: *const Spawn, size: u32) i32;
    extern "posix_v0" fn getids(ids: *[6]u32, size: u32, known: *u32) i32;
    extern "posix_v0" fn setresuid(real: u32, effective: u32, saved: u32) i32;
    extern "posix_v0" fn setuid(uid: u32) i32;

    extern "posix_v0" fn wait(kind: u32, id: i32, flags: u32, status: *Status, size: u32, known: *u32) i32;
    extern "posix_v0" fn kill(pid: i32, sig: u32) i32;
    extern "posix_v0" fn sigaction(sig: u32, how: u32, flags: u32) i32;
    extern "posix_v0" fn sigtake(mask: u64, taken: *u64) i32;
    extern "posix_v0" fn sigfd(fd: *i32) i32;
    extern "posix_v0" fn sigqueue(pid: i32, sig: u32, value: i32) i32;
    extern "posix_v0" fn sigwait(mask: u64, timeout: u64, info: *Info, size: u32, known: *u32) i32;
};
const FileStat = extern struct { words: [12]u64 = @splat(0) };
const Termios = extern struct { bytes: [36]u8 = @splat(0) };
const files = struct {
    extern "posix_v0" fn stat(dirfd: i32, path: [*:0]const u8, flags: u32, st: *FileStat, size: u32, known: *u32) i32;
};
const tty = struct {
    extern "posix_v0" fn tcgetattr(fd: i32, t: *Termios, size: u32, known: *u32) i32;
};
const wasi = std.os.wasi;
const usr1 = 10;
const rt = 40;
const keep: u32 = 0xffffffff;

fn take(mask: u64) u64 {
    var got: u64 = 0;
    return if (posix.sigtake(mask, &got) == 0) got else 0;
}

/// poll_oneoff with one subscription.
fn poll(sub: wasi.subscription_t) wasi.errno_t {
    var ev: wasi.event_t = undefined;
    var n: usize = 0;
    return wasi.poll_oneoff(&sub, &ev, 1, &n);
}

fn write(s: []const u8) void {
    var n: usize = 0;
    const iov = [_]wasi.ciovec_t{.{ .base = s.ptr, .len = s.len }};
    _ = wasi.fd_write(1, &iov, 1, &n);
}

var reaped = std.atomic.Value(i32).init(0);
var pid: i32 = 0;

fn waiter() void {
    var st: Status = .{};
    var known: u32 = 0;
    const ok = posix.wait(1, pid, 8, &st, @sizeOf(Status), &known) == 0 and st.pid == pid and st.state == 1 and st.value == 5;
    reaped.store(if (ok) 1 else 2, .release);
}

var taken = std.atomic.Value(u32).init(0);
var sigfd: i32 = 0;

/// Waits for a signal in a thread, which none interrupts: by the descriptor.
fn watcher() void {
    const sub: wasi.subscription_t = .{ .userdata = 0, .u = .{ .tag = .FD_READ, .u = .{ .fd_read = .{ .fd = sigfd } } } };
    if (poll(sub) == .SUCCESS) taken.store(@truncate(take(1 << (usr1 - 1))), .release);
}

/// Waits for a signal with its number, in a thread; the main one sends it, and takes what this leaves.
fn queued() void {
    var si: Info = .{};
    var known: u32 = 0;
    for (0..50) |i| {
        if (posix.sigwait(1 << (rt - 1), 20 * std.time.ns_per_s, &si, @sizeOf(Info), &known) != 0 or si.value != i) return taken.store(1, .release);
    }
    if (posix.sigwait(1 << (rt - 1), 30 * std.time.ns_per_ms, &si, @sizeOf(Info), &known) != 73) return taken.store(2, .release);
    taken.store(50, .release);
}

var pid_text: [16]u8 = undefined;

/// Another program from a thread, while the main one waits: in the process's place, with its pid.
fn execer() void {
    const argv = [_:null]?[*:0]const u8{ "sh", "-c", "[ $$ = $0 ] && [ $(id -u) = 65534 ] && read x <&5 && [ $x = five ] && echo posix threads ok; exit 3", @ptrCast(&pid_text) };
    const act = [_]Action{.{ .op = 3, .fd = 5, .arg = 1, .path = "/tmp/w/five" }};
    var sp: Spawn = .{ .path = "/nope", .argv = &argv, .actions = @intFromPtr(&act), .n_actions = 1 };
    if (posix.exec(&sp, @sizeOf(Spawn)) != 44) return write("exec of no program\n");
    if (wasi.fd_close(5) != .BADF) return write("a failed exec left a descriptor\n");
    sp.path = "sh";
    sp.flags = 1;
    _ = posix.exec(&sp, @sizeOf(Spawn));
    write("exec failed\n");
}

/// Whether this thread may open a file of root's, once `go` says so: ids are the process's, not a thread's.
var go = std.atomic.Value(u32).init(0);
var opened = std.atomic.Value(u32).init(0);
fn opener() void {
    const clock: wasi.subscription_clock_t = .{ .id = .MONOTONIC, .timeout = 20 * std.time.ns_per_ms, .precision = 0, .flags = 0 };
    while (go.load(.acquire) == 0) _ = poll(.{ .userdata = 0, .u = .{ .tag = .CLOCK, .u = .{ .clock = clock } } });
    var fd: wasi.fd_t = -1;
    var ids: [6]u32 = undefined;
    var known: u32 = 0;
    const e = wasi.path_open(3, .{ .SYMLINK_FOLLOW = true }, "etc/shadow", 10, .{}, .{ .FD_READ = true }, .{}, .{}, &fd);
    if (posix.getids(&ids, 24, &known) != 0 or ids[0] != 65534 or ids[1] != 65534 or ids[2] != 65534) opened.store(3, .release) else opened.store(if (e == .ACCES) 1 else 2, .release);
}

const paths = [_][*:0]const u8{ "/etc/hostname", "/bin/busybox", "/dev/null", "/tmp", "/none" };
var first: [paths.len]FileStat = @splat(.{});
var settings: Termios = .{};
var going = std.atomic.Value(u32).init(0);
var wrong = std.atomic.Value(u32).init(0);

/// What the main thread was told alone, all threads are told at once.
fn asker(own: usize) void {
    _ = going.fetchAdd(1, .acq_rel);
    while (going.load(.acquire) < paths.len) _ = wasi.sched_yield();
    for (0..200) |i| {
        var st: FileStat = .{};
        var t: Termios = .{};
        var known: u32 = 0;
        const none = own == paths.len - 1;
        if (files.stat(-2, paths[own], 0, &st, @sizeOf(FileStat), &known) != @as(i32, if (none) 44 else 0) or !std.meta.eql(st, first[own])) _ = wrong.fetchAdd(1, .acq_rel);
        // One thread asks for a descriptor that is not open.
        if (tty.tcgetattr(if (none) 99 else 0, &t, @sizeOf(Termios), &known) != @as(i32, if (none) 8 else 0)) _ = wrong.fetchAdd(1, .acq_rel);
        if (!none and !std.meta.eql(t, settings)) _ = wrong.fetchAdd(1, .acq_rel);
        if (i % 16 == own) _ = wasi.sched_yield();
    }
}

/// Page-aligned, as std.Thread needs (threads.zig).
var stacks: [1 << 20]u8 align(64 << 10) = undefined;

pub fn main() void {
    var fba = std.heap.FixedBufferAllocator.init(&stacks);
    var known: u32 = 0;
    for (paths[0 .. paths.len - 1], first[0 .. paths.len - 1]) |p, *st| if (files.stat(-2, p, 0, st, @sizeOf(FileStat), &known) != 0) return write("stat failed\n");
    if (tty.tcgetattr(0, &settings, @sizeOf(Termios), &known) != 0) return write("tcgetattr failed\n");
    var askers: [paths.len - 1]std.Thread = undefined;
    for (&askers, 1..) |*a, own| a.* = std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 64 << 10 }, asker, .{own}) catch return write("no asking thread\n");
    asker(0);
    for (askers) |a| a.join();
    if (wrong.load(.acquire) != 0) return write("threads that asked at once got wrong answers\n");
    const argv = [_:null]?[*:0]const u8{ "sh", "-c", "sleep 0.5; kill -USR1 $PPID; sleep 0.5; exit 5" };
    var info: [12]u32 = undefined;
    if (posix.start_info(&info, 48, &known) != 0 or known < 48 or info[10] != 3) return write("start_info failed\n");
    if (posix.sigaction(usr1, 2, 0) != 0) return write("sigaction failed\n");
    if (posix.spawn(&.{ .path = "sh", .argv = &argv, .flags = 1 }, @sizeOf(Spawn), &pid) != 0) return write("spawn failed\n");
    const t = std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 64 << 10 }, waiter, .{}) catch return write("no thread\n");
    // The main thread's calls go on beside it, and end with the signal.
    if (posix.kill(pid, 0) != 0) return write("kill 0 failed\n");
    // Ids while another thread is blocked in wait(), and back.
    for (0..20) |_| if (posix.setresuid(keep, 65534, keep) != 0 or posix.setresuid(keep, 0, keep) != 0) return write("setresuid failed\n");
    const clock: wasi.subscription_clock_t = .{ .id = .MONOTONIC, .timeout = 30 * std.time.ns_per_s, .precision = 0, .flags = 0 };
    if (poll(.{ .userdata = 0, .u = .{ .tag = .CLOCK, .u = .{ .clock = clock } } }) != .INTR) return write("the sleep was not interrupted\n");
    if (reaped.load(.acquire) != 0) return write("the thread did not wait\n");
    if (take(~@as(u64, 0)) != 1 << (usr1 - 1)) return write("not SIGUSR1\n");
    t.join();
    if (posix.sigfd(&sigfd) != 0 or sigfd <= 3) return write("sigfd failed\n");
    const w = std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 64 << 10 }, watcher, .{}) catch return write("no second thread\n");
    if (posix.kill(@intCast(info[0]), usr1) != 0) return write("kill failed\n");
    w.join();
    if (taken.load(.acquire) != 1 << (usr1 - 1)) return write("the thread did not see SIGUSR1\n");
    if (reaped.load(.acquire) != 1) return write("wait failed\n");
    if (posix.sigaction(rt, 2, 0) != 0) return write("no real-time signal\n");
    const q = std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 64 << 10 }, queued, .{}) catch return write("no waiting thread\n");
    for (0..50) |i| if (posix.sigqueue(@intCast(info[0]), rt, @intCast(i)) != 0) return write("sigqueue failed\n");
    q.join();
    if (taken.load(.acquire) != 50) return write("the thread did not get the queued signals\n");
    // The pid in decimal, with a NUL after it.
    var rest = info[0];
    var digits: usize = 1;
    while (rest >= 10) : (rest /= 10) digits += 1;
    rest = info[0];
    pid_text[digits] = 0;
    while (digits > 0) : (rest /= 10) {
        digits -= 1;
        pid_text[digits] = @intCast('0' + rest % 10);
    }
    // The user nobody, for every thread.
    const o = std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 64 << 10 }, opener, .{}) catch return write("no opening thread\n");
    if (posix.setuid(65534) != 0 or posix.setuid(0) != 63) return write("setuid failed\n");
    go.store(1, .release);
    o.join();
    if (opened.load(.acquire) != 1) return write("a thread kept root's rights\n");
    const x = std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 64 << 10 }, execer, .{}) catch return write("no third thread\n");
    x.join();
}

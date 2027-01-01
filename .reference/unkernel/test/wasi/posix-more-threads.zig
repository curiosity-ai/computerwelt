// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// posix-more.c's timers and word for signals in a wasi-threads program: timers
// by the CPU time of another thread and of one's own, which end with it, and a word that
// tells the first thread of a signal while it computes. Built as threads.zig.
const std = @import("std");

pub const panic = std.debug.no_panic;

const Info = extern struct { signal: u32 = 0, code: u32 = 0, pid: i32 = 0, uid: u32 = 0, value: i32 = 0, state: u32 = 0, status: u32 = 0, timer: i32 = 0, overrun: u32 = 0 };
const posix = struct {
    extern "posix_v0" fn getids(ids: *[6]u32, size: u32, known: *u32) i32;
    extern "posix_v0" fn kill(pid: i32, sig: u32) i32;
    extern "posix_v0" fn sigaction(sig: u32, how: u32, flags: u32) i32;
    extern "posix_v0" fn sigtake(mask: u64, taken: *u64) i32;
    extern "posix_v0" fn sigaccept(mask: u64, timeout: u64, info: *Info, size: u32, known: *u32) i32;
    extern "posix_v0" fn sigword(word: ?*u32) i32;
    extern "posix_v0" fn timer_create(clock: u32, sig: u32, value: i32, timer: *i32) i32;
    extern "posix_v0" fn timer_delete(timer: i32) i32;
    extern "posix_v0" fn timer_settime(timer: i32, flags: u32, ns: u64, every: u64, old: ?*[2]u64) i32;
    extern "posix_v0" fn timer_gettime(timer: i32, left: *[2]u64) i32;
    extern "posix_v0" fn getscheduler(pid: i32, policy: *u32, priority: *i32) i32;
    extern "posix_v0" fn cputime(pid: i32, ns: *u64) i32;
    extern "posix_v0" fn poll(fds: ?*anyopaque, count: u32, timeout: u64, mask: ?*const u64, ready: *u32) i32;
    extern "posix_v0" fn start_info(info: *[12]u32, size: u32, known: *u32) i32;
};
const wasi = std.os.wasi;
const usr1 = 10;
const usr2 = 12;
const ms = std.time.ns_per_ms;

fn write(s: []const u8) void {
    var n: usize = 0;
    const iov = [_]wasi.ciovec_t{.{ .base = s.ptr, .len = s.len }};
    _ = wasi.fd_write(1, &iov, 1, &n);
}
fn want(what: []const u8, ok: bool) void {
    if (ok) return;
    write(what);
    write("\n");
    wasi.proc_exit(1);
}
fn cpu() u64 {
    var t: wasi.timestamp_t = 0;
    _ = wasi.clock_time_get(.THREAD_CPUTIME_ID, 1, &t);
    return t;
}
fn work(rounds: u32) void {
    var x: u32 = 1;
    for (0..rounds) |i| {
        x = x *% 1664525 +% @as(u32, @truncate(i));
        std.mem.doNotOptimizeAway(x);
    }
}
fn accept(mask: u64, timeout: u64, si: *Info) i32 {
    var known: u32 = 0;
    return posix.sigaccept(mask, timeout, si, @sizeOf(Info), &known);
}

var tid = std.atomic.Value(u32).init(0);
var stop = std.atomic.Value(u32).init(0);
var own: i32 = -1;

/// Computes, with a call now and then, and has a timer by its own time.
fn worker() void {
    want("a timer by one's own time", posix.timer_create(3, usr2, 3, &own) == 0);
    want("set", posix.timer_settime(own, 0, 40 * ms, 0, null) == 0);
    tid.store(std.Thread.getCurrentId(), .release);
    while (stop.load(.acquire) == 0) {
        work(100000);
        _ = cpu();
    }
}

var pid: i32 = 0;
var word: u32 = 0;
/// Sends a signal while the first thread computes.
fn sender() void {
    const start = cpu();
    while (cpu() - start < 50 * ms) work(100000);
    _ = posix.kill(pid, usr1);
}

/// A signal for the process, which the first thread's poll holds back: this one's to take.
fn other() void {
    var taken: u64 = 0;
    const start = cpu();
    while (cpu() - start < 50 * ms) work(100000);
    want("kill", posix.kill(pid, usr1) == 0);
    var tries: u32 = 0;
    while (posix.sigtake(~@as(u64, 0), &taken) == 0 and taken == 0) : (tries += 1) want("not taken here", tries < 100000);
    want("which", taken == 1 << (usr1 - 1));
}
fn waits() void {
    while (stop.load(.acquire) == 0) {
        var ready: u32 = 0;
        _ = posix.poll(null, 0, 20 * ms, null, &ready);
    }
}
/// With room for few descriptors: as many threads as get theirs, then an error, and all of it again.
fn few() void {
    var threads: [300]std.Thread = undefined;
    for (0..2) |_| {
        var fba: std.heap.FixedBufferAllocator = .init(&heap);
        var n: usize = 0;
        stop.store(0, .release);
        while (n < threads.len) : (n += 1) {
            threads[n] = std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 16 << 10 }, waits, .{}) catch |e| {
                want("not for want of memory", e != error.OutOfMemory);
                break;
            };
        }
        want("some", n > 3);
        want("not all", n < threads.len);
        stop.store(1, .release);
        for (threads[0..n]) |t| t.join();
    }
    write("few ok\n");
}

pub fn main() void {
    var known: u32 = 0;
    var argc: usize = 0;
    var size: usize = 0;
    _ = wasi.args_sizes_get(&argc, &size);
    if (argc > 1) return few();
    var fba: std.heap.FixedBufferAllocator = .init(&heap);
    const cfg: std.Thread.SpawnConfig = .{ .allocator = fba.allocator(), .stack_size = 64 << 10 };
    var info: [12]u32 = undefined;
    var si: Info = .{};
    var left: [2]u64 = .{ 7, 7 };
    var timer: i32 = -1;
    want("start_info", posix.start_info(&info, 48, &known) == 0);
    pid = @bitCast(info[0]);
    want("catch", posix.sigaction(usr1, 2, 0) == 0 and posix.sigaction(usr2, 2, 0) == 0);

    const w = std.Thread.spawn(cfg, worker, .{}) catch return write("no thread\n");
    while (tid.load(.acquire) == 0) std.atomic.spinLoopHint();
    const clock = 0x80000000 | tid.load(.acquire);
    want("a timer by another's time", posix.timer_create(clock, usr1, 4, &timer) == 0);
    want("set it", posix.timer_settime(timer, 0, 60 * ms, 0, null) == 0);
    for (0..2) |_| {
        want("goes off", accept(1 << (usr1 - 1) | 1 << (usr2 - 1), 30000 * ms, &si) == 0);
        want("as it says", si.code == 3 and if (si.signal == usr1) si.timer == timer and si.value == 4 else si.timer == own and si.value == 3);
    }
    want("a moment", posix.timer_settime(timer, 1, 1, 0, null) == 0);
    want("that is past", accept(1 << (usr1 - 1), 30000 * ms, &si) == 0);
    want("later", posix.timer_settime(timer, 0, 1 << 60, 5, null) == 0);
    stop.store(1, .release);
    w.join();
    // Its thread in the guest ends a moment after it.
    var tries: u32 = 0;
    while (posix.timer_settime(timer, 0, 0, 0, null) != 71) : (tries += 1) want("of a thread that has ended: ESRCH", tries < 100000);
    want("nothing left", posix.timer_gettime(timer, &left) == 0 and left[0] == 0 and left[1] == 0);
    want("no new one", posix.timer_create(clock, usr1, 4, &known_timer) == 28);
    want("delete", posix.timer_delete(timer) == 0 and posix.timer_delete(own) == 0);

    // The word, set while this thread makes no call.
    want("sigword", posix.sigword(&word) == 0);
    const s = std.Thread.spawn(cfg, sender, .{}) catch return write("no thread\n");
    var rounds: u32 = 0;
    while (@atomicLoad(u32, &word, .acquire) == 0) : (rounds += 1) {
        work(1000);
        want("the word", rounds < 20_000_000);
    }
    want("not before it", rounds > 0);
    {
    }
    var taken: u64 = 0;
    want("its signal", posix.sigtake(~@as(u64, 0), &taken) == 0 and taken == 1 << (usr1 - 1));
    s.join();

    const o = std.Thread.spawn(cfg, other, .{}) catch return write("no thread\n");
    want("a poll that holds it back goes on", posix.poll(null, 0, 1000 * ms, &@as(u64, 1 << (usr1 - 1)), &known) == 0 and known == 0);
    o.join();
    var process: u64 = 0;
    want("cputime", posix.cputime(0, &process) == 0 and process > cpu() + 50 * ms);
    write("posix more threads ok\n");
}
var known_timer: i32 = -1;
var heap: [40 << 20]u8 = undefined;

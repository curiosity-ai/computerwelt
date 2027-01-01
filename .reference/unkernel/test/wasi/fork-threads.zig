// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// pp_fork() (posix.h) in a wasi-threads program: a thread that is not the
// first forks while others compute and wait. The child has a copy of the
// shared memory and one thread, the process's first, with the frames of the one that
// called; it can start threads and fork itself. Built as threads.zig, with
// Asyncify as fork.c. Run and judged by test/wasi-binfmt.ts.
const std = @import("std");

pub const panic = std.debug.no_panic;

const Status = extern struct { pid: i32 = -1, state: u32 = 0, value: u32 = 0, detail: u32 = 0, user: u64 = 0, system: u64 = 0 };
const posix = struct {
    extern "posix_v0" fn has(name: [*:0]const u8, yes: *u32) i32;
    extern "posix_v0" fn start_info(info: *[12]u32, size: u32, known: *u32) i32;
    extern "posix_v0" fn fork(flags: u32, stack: [*]u8, room: u32, pid: *i32) i32;
    extern "posix_v0" fn wait(kind: u32, id: i32, flags: u32, status: *Status, size: u32, known: *u32) i32;
    extern "posix_v0" fn sigaction(sig: u32, how: u32, flags: u32) i32;
    extern "posix_v0" fn sigtake(mask: u64, taken: *u64) i32;
    extern "posix_v0" fn kill(pid: i32, sig: u32) i32;
};
const wasi = std.os.wasi;
const EXITED = 8;
const usr1 = 10;

fn say(comptime format: []const u8, args: anytype) void {
    var line: [128]u8 = undefined;
    const text = std.fmt.bufPrint(&line, format ++ "\n", args) catch return;
    const iov = [_]wasi.ciovec_t{.{ .base = text.ptr, .len = text.len }};
    var n: usize = 0;
    _ = wasi.fd_write(1, &iov, 1, &n);
}
fn pid() i32 {
    var info: [12]u32 = undefined;
    var n: u32 = 0;
    _ = posix.start_info(&info, 48, &n);
    return @bitCast(info[0]);
}
fn joined(child: i32) u32 {
    var st: Status = .{};
    var n: u32 = 0;
    if (posix.wait(1, child, EXITED, &st, @sizeOf(Status), &n) != 0 or st.state != 1) return 999;
    return st.value;
}

var room: [64 << 10]u8 align(16) = undefined;
var ticks = std.atomic.Value(u32).init(0);
var stop = std.atomic.Value(u32).init(0);
var word: u32 = 1;
var extra: u32 = 0;
/// The threads' stacks: one thread at a time starts others.
var stacks: [2 << 20]u8 align(16) = undefined;
var fba = std.heap.FixedBufferAllocator.init(&stacks);

fn start(comptime f: anytype, args: anytype) std.Thread {
    return std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 64 << 10 }, f, args) catch {
        say("no thread", .{});
        wasi.proc_exit(2);
    };
}

fn ticking() void {
    while (stop.load(.monotonic) == 0) _ = ticks.fetchAdd(1, .monotonic);
}
/// Blocked on stdin, which has nothing until the program's end.
fn reading() void {
    var b: [1]u8 = undefined;
    const iov = [_]wasi.iovec_t{.{ .base = &b, .len = 1 }};
    var n: usize = 0;
    _ = wasi.fd_read(0, &iov, 1, &n);
}
fn adding(n: u32) void {
    _ = @atomicRmw(u32, &extra, .Add, n, .monotonic);
}

fn forking(from: i32) void {
    var child: i32 = -1;
    var mine: u32 = 5;
    std.mem.doNotOptimizeAway(&mine);
    word = 2;
    const e = posix.fork(0, &room, room.len, &child);
    if (e != 0) return say("fork: {d}", .{e});
    if (child == 0) {
        // Nobody ticks here.
        const before = ticks.load(.monotonic);
        for (0..200000) |_| std.atomic.spinLoopHint();
        if (word != 2 or mine != 5 or pid() == from or ticks.load(.monotonic) != before) wasi.proc_exit(1);
        word = 3;
        // Its only thread is the first one: its signals are told without being asked for.
        _ = posix.sigaction(usr1, 2, 0);
        _ = posix.kill(pid(), usr1);
        var got: u64 = 0;
        while (got == 0) _ = posix.sigtake(1 << (usr1 - 1), &got);
        // Threads of its own, and a child, from whose entry this thread returns.
        const a = start(adding, .{1});
        const b = start(adding, .{2});
        a.join();
        b.join();
        if (extra != 3) wasi.proc_exit(3);
        if (posix.fork(0, &room, room.len, &child) != 0) wasi.proc_exit(4);
        if (child == 0) return;
        wasi.proc_exit(if (joined(child) == 0) 7 else 5);
    }
    const code = joined(child);
    say("child {d}, {}", .{ code, word == 2 and mine == 5 and extra == 0 and pid() == from });
}

pub fn main() void {
    var yes: u32 = 0;
    _ = posix.has("fork", &yes);
    say("has fork {d}", .{yes});
    const t = start(ticking, .{});
    start(reading, .{}).detach();
    while (ticks.load(.monotonic) == 0) std.atomic.spinLoopHint();
    for (0..3) |_| start(forking, .{pid()}).join();
    // The first thread too.
    var child: i32 = -1;
    if (posix.fork(0, &room, room.len, &child) != 0) return say("fork", .{});
    if (child == 0) wasi.proc_exit(8);
    say("child {d}", .{joined(child)});
    stop.store(1, .monotonic);
    t.join();
    wasi.proc_exit(0);
}

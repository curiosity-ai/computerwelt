// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The ipc of posix.h in a wasi-threads program: threads that wait for a
// semaphore, a set and a queue at once hold up no other and get one each, and
// an end of the program does not wait for one that waits. Built as threads.zig.
const std = @import("std");

pub const panic = std.debug.no_panic;

const Op = extern struct { num: u32, op: i32, flags: u32 = 0 };
const posix = struct {
    extern "posix_v0" fn sem_open(name: [*:0]const u8, flags: u32, mode: u32, value: u32, sem: *i32) i32;
    extern "posix_v0" fn sem_unlink(name: [*:0]const u8) i32;
    extern "posix_v0" fn sem_post(sem: i32) i32;
    extern "posix_v0" fn sem_wait(sem: i32, flags: u32, deadline: u64) i32;
    extern "posix_v0" fn sem_getvalue(sem: i32, value: *u32) i32;
    extern "posix_v0" fn semget(key: u32, count: u32, flags: u32, mode: u32, id: *i32) i32;
    extern "posix_v0" fn semop(id: i32, ops: [*]const Op, count: u32, timeout: u64) i32;
    extern "posix_v0" fn semctl(id: i32, command: u32, ptr: u32, size: u32, known: u32) i32;
    extern "posix_v0" fn msgget(key: u32, flags: u32, mode: u32, id: *i32) i32;
    extern "posix_v0" fn msgsnd(id: i32, kind: i32, data: [*]const u8, len: u32, flags: u32) i32;
    extern "posix_v0" fn msgrcv(id: i32, kind: i32, buf: [*]u8, room: u32, flags: u32, len: *u32, found: *i32) i32;
    extern "posix_v0" fn msgctl(id: i32, command: u32, ptr: u32, size: u32, known: u32) i32;
};
const forever = ~@as(u64, 0);
const n = 4;

var heap: [512 << 10]u8 = undefined;

var sem: i32 = -1;
var set: i32 = -1;
var queue: i32 = -1;
var started = std.atomic.Value(u32).init(0);
var sum = std.atomic.Value(u32).init(0);
var bad = std.atomic.Value(u32).init(0);

fn expect(ok: bool, what: u32) void {
    if (!ok) _ = bad.fetchOr(@as(u32, 1) << @intCast(what), .monotonic);
}

/// Waits for one of each, and has the main thread go on. Any thread may get any message: a fast one may have a slow one's share.
fn waits() void {
    var b: [8]u8 = undefined;
    var len: u32 = 0;
    var kind: i32 = 0;
    _ = started.fetchAdd(1, .release);
    for (0..50) |_| {
        expect(posix.sem_wait(sem, 0, forever) == 0, 0);
        expect(posix.semop(set, &.{.{ .num = 0, .op = -1 }}, 1, forever) == 0, 1);
        expect(posix.msgrcv(queue, 0, &b, b.len, 0, &len, &kind) == 0 and len == 4 and std.mem.readInt(u32, b[0..4], .little) + 1 == kind, 2);
        _ = sum.fetchAdd(@intCast(kind), .monotonic);
        expect(posix.semop(set, &.{.{ .num = 1, .op = 1 }}, 1, forever) == 0, 3);
    }
}

fn never() void {
    _ = started.fetchAdd(1, .release);
    _ = posix.sem_wait(sem, 0, forever);
}

pub fn main() u8 {
    var fba = std.heap.FixedBufferAllocator.init(&heap);
    var threads: [n]std.Thread = undefined;
    var left: u32 = 9;
    _ = posix.sem_unlink("/threads");
    expect(posix.sem_open("/threads", 4 | 8, 0o600, 0, &sem) == 0 and posix.semget(0, 2, 0, 0o600, &set) == 0 and posix.msgget(0, 0, 0o600, &queue) == 0, 4);
    for (&threads) |*t| t.* = std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 64 << 10 }, waits, .{}) catch return 9;
    for (0..50) |_| {
        for (0..n) |_| expect(posix.sem_post(sem) == 0, 5);
        expect(posix.semop(set, &.{.{ .num = 0, .op = n }}, 1, forever) == 0, 6);
        for (0..n) |i| {
            var b: [4]u8 = undefined;
            std.mem.writeInt(u32, &b, @intCast(i), .little);
            expect(posix.msgsnd(queue, @intCast(i + 1), &b, 4, 0) == 0, 7);
        }
        expect(posix.semop(set, &.{.{ .num = 1, .op = -n }}, 1, forever) == 0, 8);
    }
    for (threads) |t| t.join();
    expect(sum.load(.acquire) == 50 * (1 + 2 + 3 + 4), 11);
    expect(posix.sem_getvalue(sem, &left) == 0 and left == 0, 9);
    expect(posix.sem_unlink("/threads") == 0 and posix.semctl(set, 0, 0, 0, 0) == 0 and posix.msgctl(queue, 0, 0, 0, 0) == 0, 10);
    started.store(0, .release);
    const t = std.Thread.spawn(.{ .allocator = fba.allocator(), .stack_size = 64 << 10 }, never, .{}) catch return 9;
    while (started.load(.acquire) == 0) _ = std.os.wasi.sched_yield();
    t.detach();
    const b = bad.load(.acquire);
    var line: [32]u8 = undefined;
    const text = if (b == 0) "ipc threads ok\n" else std.fmt.bufPrint(&line, "failed: {x}\n", .{b}) catch "failed\n";
    var wrote: usize = 0;
    _ = std.os.wasi.fd_write(1, &.{.{ .base = text.ptr, .len = text.len }}, 1, &wrote);
    return if (b == 0) 0 else 1;
}

// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 unkernel contributors
// Same Linux I/O workload inside the guest and on the host. Freestanding so
// clang + lld can cross-compile it without an AArch64 sysroot. Times exclude
// open(), buffer generation and printing; writes include the final fdatasync.
// storage-bench MODE FILE MIB BLOCK_KIB [OPS]
// Modes: grow, write, read, cached, buffered, random, sync (fdatasync per write).
#include <stdint.h>
#include <stddef.h>

#ifdef __aarch64__
#define NR_read 63
#define NR_write 64
#define NR_pread 67
#define NR_pwrite 68
#define NR_openat 56
#define NR_fdatasync 83
#define NR_clock 113
#define NR_exit 93
#define DIRECT 65536
static long syscall5(long n, long a, long b, long c, long d, long e)
{
	register long x0 __asm__("x0") = a, x1 __asm__("x1") = b, x2 __asm__("x2") = c;
	register long x3 __asm__("x3") = d, x4 __asm__("x4") = e, x8 __asm__("x8") = n;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x8) : "memory");
	return x0;
}
__asm__(".text\n.global _start\n_start:\nmov x0, sp\nb entry\n");
#elif defined(__x86_64__)
#define NR_read 0
#define NR_write 1
#define NR_pread 17
#define NR_pwrite 18
#define NR_openat 257
#define NR_fdatasync 75
#define NR_clock 228
#define NR_exit 60
#define DIRECT 16384
static long syscall5(long n, long a, long b, long c, long d, long e)
{
	register long r10 __asm__("r10") = d, r8 __asm__("r8") = e;
	__asm__ volatile("syscall" : "+a"(n) : "D"(a), "S"(b), "d"(c), "r"(r10), "r"(r8) : "rcx", "r11", "memory");
	return n;
}
__asm__(".text\n.global _start\n_start:\nmov %rsp,%rdi\ncall entry\n");
#else
#error unsupported Linux architecture
#endif

static _Alignas(4096) uint64_t data[1048576 / sizeof(uint64_t)];
static char out[256];
static size_t used;

static void text(const char *s) { while (*s) out[used++] = *s++; }
static void num(uint64_t n)
{
	char b[20];
	size_t i = 0;
	do { b[i++] = (char)('0' + n % 10); n /= 10; } while (n);
	while (i) out[used++] = b[--i];
}
static _Noreturn void done(int status)
{
	syscall5(NR_write, status ? 2 : 1, (long)out, used, 0, 0);
	syscall5(NR_exit, status, 0, 0, 0, 0);
	__builtin_unreachable();
}
static _Noreturn void fail(const char *stage, long error)
{
	text(stage); text(": ");
	if (error < 0) { text("-"); num(-error); } else num(error);
	text("\n"); done(1);
}
static uint64_t parse(const char *s)
{
	uint64_t n = 0;
	while (*s >= '0' && *s <= '9') { n = n * 10 + (*s++ - '0'); if (n > 10000000) fail("argument too large", n); }
	if (*s) fail("invalid integer", 0);
	return n;
}
static int eq(const char *a, const char *b)
{
	while (*a && *a == *b) { a++; b++; }
	return *a == *b;
}
static uint64_t now(void)
{
	long ts[2];
	long ret = syscall5(NR_clock, 1, (long)ts, 0, 0, 0);
	if (ret < 0) fail("clock_gettime", ret);
	return (uint64_t)ts[0] * 1000000000 + ts[1];
}
static uint64_t scramble(uint64_t r) { r ^= r << 13; r ^= r >> 7; return r ^ (r << 17); }

_Noreturn __attribute__((used)) void entry(long *stack)
{
	const long argc = stack[0];
	const char *const *argv = (const char *const *)(stack + 1);
	if (argc < 5 || argc > 6) fail("usage: storage-bench MODE FILE MIB BLOCK_KIB [OPS]", 0);
	const int grow = eq(argv[1], "grow"), cached = eq(argv[1], "cached"), sync = eq(argv[1], "sync");
	const int buffered = eq(argv[1], "buffered");
	const int writing = grow || sync || buffered || eq(argv[1], "write"), random = eq(argv[1], "random");
	if (!writing && !random && !cached && !eq(argv[1], "read")) fail("unknown mode", 0);
	const uint64_t size = parse(argv[3]) * 1048576, block = parse(argv[4]) * 1024;
	if (!size || !block || block % 4096 || block > sizeof(data) || size % block) fail("invalid I/O size", block);
	const uint64_t blocks = size / block, ops = argc == 6 ? parse(argv[5]) : blocks;
	if (!ops || (!random && ops > blocks)) fail("invalid operation count", ops);
	// O_CLOEXEC, O_CREAT/O_TRUNC, O_WRONLY. Read/cached never create the file.
	const long flags = 524288 | (grow ? 64 | 512 : 0) | (writing ? 1 : 0) | (cached || buffered ? 0 : DIRECT);
	const long fd = syscall5(NR_openat, -100, (long)argv[2], flags, 0600, 0);
	if (fd < 0) fail("openat", fd);
	uint64_t r = 0x9e3779b97f4a7c15ULL;
	if (writing) for (uint64_t i = 0; i < block / sizeof(uint64_t); i++) data[i] = r = scramble(r);
	uint64_t io_start = now(), flush_ns = 0;
	for (uint64_t i = 0; i < ops; i++) {
		const uint64_t index = random ? (r = scramble(r)) % blocks : i;
		if (writing) data[0] = r = scramble(r);
		const long n = syscall5(writing ? NR_pwrite : NR_pread, fd, (long)data, block, index * block, 0);
		if (n != (long)block) fail(writing ? "pwrite result" : "pread result", n);
		if (sync) {
			uint64_t start = now();
			const long ret = syscall5(NR_fdatasync, fd, 0, 0, 0, 0);
			if (ret < 0) fail("fdatasync", ret);
			flush_ns += now() - start;
		}
	}
	if (writing && !sync) {
		uint64_t start = now();
		const long ret = syscall5(NR_fdatasync, fd, 0, 0, 0, 0);
		if (ret < 0) fail("fdatasync", ret);
		flush_ns = now() - start;
	}
	const uint64_t elapsed = now() - io_start;
	text(argv[1]); text(" bytes="); num(ops * block); text(" ops="); num(ops);
	text(" ns="); num(elapsed); text(" flush_ns="); num(flush_ns); text("\n");
	done(0);
}

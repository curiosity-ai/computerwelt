// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// What one call of the Linux module (linux.h) and of the POSIX module's
// processes (posix.h) costs, each beside the nearest WASI call: run by
// test/wasi-bench.ts, which reads the lines.
//   bench.wasm plain ROUNDS [NAME,...]    no signal caught
//   bench.wasm caught ROUNDS [NAME,...]   with SIGUSR1 caught, and its latency
// Every round makes a batch of each operation in turn, so that a slow
// moment of the host falls on all of them; a line per batch: NAME NS-PER-CALL.
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#include <wasi/api.h>
#include "posix.h"
#include "linux.h"

enum {
	NR_getsockname = 204, NR_fstat = 80, NR_getpid = 172, NR_socket = 198, NR_socketpair = 199, NR_bind = 200, NR_listen = 201,
	NR_connect = 203, NR_sendto = 206, NR_recvfrom = 207, NR_accept4 = 242,
};
#define BIG 65536

static int file, out, pair[2], tcp[2], echo[2], pid;
static char buf[BIG], st64[128];

static void check(int ok, const char *what)
{
	if (!ok) {
		printf("FAIL %s\n", what);
		exit(1);
	}
}

static int64_t sendn(int fd, size_t n) { return lx_call(NR_sendto, lx_imm(fd), lx_in(buf, n), lx_imm(n), lx_imm(0), lx_imm(0), lx_imm(0)); }
static int64_t recvn(int fd, size_t n) { return lx_call(NR_recvfrom, lx_imm(fd), lx_out(buf, n), lx_imm(n), lx_imm(0), lx_imm(0), lx_imm(0)); }
/* n bytes from fd `a` to `b`, by system calls or by WASI's. */
static void move(int a, int b, size_t n, int wasi)
{
	for (size_t at = 0; at < n;) {
		int64_t r = wasi ? write(a, buf, n - at) : sendn(a, n - at);

		check(r > 0, "send");
		at += r;
	}
	for (size_t at = 0; at < n;) {
		int64_t r = wasi ? read(b, buf, n - at) : recvn(b, n - at);

		check(r > 0, "receive");
		at += r;
	}
}

static void op_fdstat(void)
{
	__wasi_fdstat_t s;

	check(!__wasi_fd_fdstat_get(file, &s), "fd_fdstat_get");
}
static void op_getpid(void) { check(lx_syscall(NR_getpid, 0, 0) == pid, "getpid"); }
static void op_filestat(void)
{
	__wasi_filestat_t s;

	check(!__wasi_fd_filestat_get(file, &s), "fd_filestat_get");
}
static void op_fstat(void) { check(!lx_call(NR_fstat, lx_imm(file), lx_out(st64, 128)), "fstat"); }
static void op_getsockname(void)
{
	uint32_t n = 16;

	check(!lx_call(NR_getsockname, lx_imm(tcp[0]), lx_out(st64, 16), lx_inout(&n, 4)), "getsockname");
}
static void op_pread(void) { check(pread(file, buf, 16, 0) == 16, "pread"); }
static void op_pwrite(void) { check(pwrite(out, buf, 16, 0) == 16, "pwrite"); }
static void op_wasi_small(void) { move(pair[0], pair[1], 16, 1); }
static void op_sys_small(void) { move(pair[0], pair[1], 16, 0); }
static void op_wasi_big(void) { move(pair[0], pair[1], BIG, 1); }
static void op_sys_big(void) { move(pair[0], pair[1], BIG, 0); }
static void op_wasi_tcp(void) { move(tcp[0], tcp[1], 16, 1), move(tcp[1], tcp[0], 16, 1); }
static void op_sys_tcp(void) { move(tcp[0], tcp[1], 16, 0), move(tcp[1], tcp[0], 16, 0); }
/* Through `cat`, another process: the receive waits for it. */
static void op_wasi_echo(void) { move(echo[0], echo[0], 16, 1); }
static void op_sys_echo(void) { move(echo[0], echo[0], 16, 0); }
static void op_spawn(void)
{
	const char *argv[] = { "true", 0 };
	struct pp_status st;
	int32_t p;

	check(!pp_spawn(&(struct pp_spawn){ .path = "/bin/true", .argv = argv }, sizeof(struct pp_spawn), &p), "spawn");
	check(!pp_wait(PP_P_PID, p, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }) && st.pid == p && st.state == PP_EXITED && !st.value, "wait");
}
static uint64_t taken(void)
{
	uint64_t bits;

	check(!pp_sigtake(PP_SIG_ALL, &bits), "sigtake");
	return bits;
}
static void op_sigtake(void) { check(!taken(), "no signal"); }
/* From before a kill() of this process to its bit: compare with kill0. */
static void op_signal(void)
{
	uint64_t bits;

	check(!pp_kill(pid, 10), "kill");
	while (!(bits = taken()))
		;
	check(bits == 1 << 9, "the bit");
}
static void op_kill0(void) { check(!pp_kill(pid, 0), "kill 0"); }

static const struct op {
	const char *name;
	void (*f)(void);
	int n, caught;
} ops[] = {
	{ "wasi:fd_fdstat_get", op_fdstat, 200, 2 },
	{ "wasi:fd_filestat_get", op_filestat, 200, 2 },
	{ "wasi:fd_pread 16", op_pread, 200, 2 },
	{ "wasi:fd_pwrite 16", op_pwrite, 200, 0 },
	{ "getpid", op_getpid, 200, 2 },
	{ "fstat", op_fstat, 200, 2 },
	{ "getsockname", op_getsockname, 200, 0 },
	{ "wasi:write+read 16 unix", op_wasi_small, 100, 0 },
	{ "sendto+recvfrom 16 unix", op_sys_small, 100, 0 },
	{ "wasi:write+read 64K unix", op_wasi_big, 50, 0 },
	{ "sendto+recvfrom 64K unix", op_sys_big, 50, 0 },
	{ "wasi:round trip 16 tcp", op_wasi_tcp, 50, 0 },
	{ "round trip 16 tcp", op_sys_tcp, 50, 0 },
	{ "wasi:echo 16 by cat", op_wasi_echo, 50, 0 },
	{ "echo 16 by cat", op_sys_echo, 50, 0 },
	{ "spawn+wait true", op_spawn, 10, 0 },
	{ "sigtake, none came", op_sigtake, 200, 1 },
	{ "kill 0", op_kill0, 100, 1 },
	{ "kill to its bit", op_signal, 50, 1 },
};
#define OPS (sizeof(ops) / sizeof(*ops))

static int64_t now(void)
{
	struct timespec t;

	clock_gettime(CLOCK_MONOTONIC, &t);
	return t.tv_sec * 1000000000ll + t.tv_nsec;
}

/* Is `name` in the comma-separated list (all when there is none)? */
static int listed(const char *list, const char *name)
{
	size_t n = strlen(name);

	for (const char *p = list; p; p = strchr(p, ','), p = p ? p + 1 : 0)
		if (!strncmp(p, name, n) && (!p[n] || p[n] == ','))
			return 1;
	return !list;
}

static void setup(void)
{
	struct { uint16_t family, port; uint8_t addr[4], zero[8]; } a = { 2, 0, { 127, 0, 0, 1 }, { 0 } };
	uint32_t n = sizeof(a);
	int s = lx_call(NR_socket, lx_imm(2), lx_imm(1), lx_imm(0)), one = 1;

	pid = lx_syscall(NR_getpid, 0, 0);
	out = open("/tmp/bench.out", O_CREAT | O_RDWR | O_TRUNC, 0600);
	file = open("/tmp/bench.in", O_CREAT | O_RDWR | O_TRUNC, 0600);
	check(out > 0 && file > 0 && write(file, buf, 4096) == 4096, "open");
	check(!lx_call(NR_socketpair, lx_imm(1), lx_imm(1), lx_imm(0), lx_out(pair, 8)), "socketpair");
	check(!lx_call(NR_socketpair, lx_imm(1), lx_imm(1), lx_imm(0), lx_out(echo, 8)), "socketpair");
	check(!lx_call(NR_bind, lx_imm(s), lx_in(&a, 16), lx_imm(16)) && !lx_call(NR_listen, lx_imm(s), lx_imm(1)), "listen");
	check(!lx_call(NR_getsockname, lx_imm(s), lx_out(&a, 16), lx_inout(&n, 4)), "getsockname");
	tcp[0] = lx_call(NR_socket, lx_imm(2), lx_imm(1), lx_imm(0));
	check(!lx_call(NR_connect, lx_imm(tcp[0]), lx_in(&a, 16), lx_imm(16)), "connect");
	tcp[1] = lx_call(NR_accept4, lx_imm(s), lx_imm(0), lx_imm(0), lx_imm(0));
	check(tcp[1] > 0, "accept4");
	for (int i = 0; i < 2; i++)
		check(!lx_call(208 /* setsockopt */, lx_imm(tcp[i]), lx_imm(6), lx_imm(1), lx_in(&one, 4), lx_imm(4)), "TCP_NODELAY");
	const char *argv[] = { "cat", 0 };
	struct pp_action act[] = { { PP_DUP2, 0, (uint32_t)echo[1], 0, 0 }, { PP_DUP2, 1, (uint32_t)echo[1], 0, 0 } };
	int32_t cat;
	check(!pp_spawn(&(struct pp_spawn){ .path = "/bin/cat", .argv = argv, .actions = act, .n_actions = 2 }, sizeof(struct pp_spawn), &cat), "cat");
}

int main(int argc, char **argv)
{
	static double took[OPS][256];
	int caught = argc > 2 && !strcmp(argv[1], "caught"), rounds = argc > 2 ? atoi(argv[2]) : 0;
	const char *list = argc > 3 && argv[3][0] ? argv[3] : 0;

	if (rounds < 1 || rounds > 256)
		return 2;
	setup();
	if (caught)
		check(!pp_sigaction(10, PP_SIG_CATCH, 0), "sigaction");
	// Two rounds first that do not count (compiling, on both sides).
	for (int r = -2; r < rounds; r++)
		for (size_t i = 0; i < OPS; i++) {
			if (!(caught ? ops[i].caught : ops[i].caught != 1) || !listed(list, ops[i].name))
				continue;
			int64_t t = now();
			for (int k = 0; k < ops[i].n; k++)
				ops[i].f();
			if (r >= 0)
				took[i][r] = (double)(now() - t) / ops[i].n;
		}
	for (size_t i = 0; i < OPS; i++)
		for (int r = 0; r < rounds && took[i][r]; r++)
			printf("%s%s\t%.0f\n", ops[i].name, caught && ops[i].caught == 2 ? " (signal caught)" : "", took[i][r]);
	return 0;
}

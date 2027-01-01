// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The descriptors of posix.h but for pipe, dup and their flags (posix.c), and
// what the header asks of preview 1 for them: one check per mode (argv[1]),
// run and judged by test/wasi-binfmt.ts. Files are made in the working
// directory. SIGURG itself is linux-io.c's, which can make a socket.
// This host's, not the header's: that a pipe has no PD_POLLWRBAND, and that a file that
// is not a socket can have an owner (`owner`).
//   posix-fd.wasm poll      what each kind of descriptor tells, times, the list's length
//   posix-fd.wasm mask      poll's signal mask
//   posix-fd.wasm signal    a caught signal that ends a poll: "ready PID", then SIGUSR1 from outside
//   posix-fd.wasm refused   the order of errors
//   posix-fd.wasm owner     getown and setown, as root
//   posix-fd.wasm wasi      descriptors in preview 1's calls: flags, rights, renumbering, appending
//   posix-fd.wasm locks     which descriptor's end is that of a record lock
//   posix-fd.wasm interrupted   a signal in the middle of a write that waits
//   posix-fd.wasm locked PATH   exits with 1 if another program has a record lock on it
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>
#include <wasi/api.h>
#include "posix.h"

#define MS 1000000ull
enum { USR1 = 10, USR2 = 12, TERM = 15, XFSZ = 25 };

static int fails;
static void want(const char *what, int64_t got, int64_t expect)
{
	if (got == expect)
		return;
	fails++;
	printf("%s: %lld, want %lld\n", what, (long long)got, (long long)expect);
}
static int done(const char *what)
{
	if (!fails)
		printf("%s ok\n", what);
	return fails != 0;
}

static const char *self;
static struct pp_start_info info;
static int64_t now_ms(void)
{
	struct timespec t;

	clock_gettime(CLOCK_MONOTONIC, &t);
	return t.tv_sec * 1000ll + t.tv_nsec / 1000000;
}
static int spawn(const char *const *argv, uint64_t mask)
{
	int32_t pid = -1;

	fflush(stdout);
	want("spawn", pp_spawn(&(struct pp_spawn){ .path = argv[0], .argv = argv, .sigmask = mask }, sizeof(struct pp_spawn), &pid), 0);
	return pid;
}
/* The exit status of a child. */
static int reap(int pid)
{
	struct pp_status st;
	uint32_t known;
	int e;

	while ((e = pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &known)) == EINTR)
		;
	return e ? -e : st.state == PP_EXITED ? (int)st.value : 256 + (int)st.value;
}
static int sh(const char *cmd) { return spawn((const char *[]){ "/bin/sh", "-c", cmd, 0 }, 0); }
static uint64_t take(void)
{
	uint64_t got = ~0ull;

	want("sigtake", pp_sigtake(PP_SIG_ALL, &got), 0);
	return got;
}
static uint64_t blocked(void)
{
	uint64_t old = ~0ull;

	want("sigmask", pp_sigmask(PP_SIG_BLOCK, 0, &old), 0);
	return old;
}

/* What poll tells of one descriptor, or minus the errno. */
static int64_t told_in(int32_t fd, uint16_t events, uint64_t ns)
{
	struct pd_pollfd p = { fd, events, 0xffff };
	uint32_t ready = 99;
	int e = pd_poll(&p, 1, ns, 0, &ready);

	if (e)
		return -e;
	want("its descriptor and events stay", p.fd == fd && p.events == events, 1);
	want("counted", ready, p.revents != 0);
	return p.revents;
}
static int64_t told(int32_t fd, uint16_t events) { return told_in(fd, events, 0); }

static int do_poll(void)
{
	const uint16_t all = PD_POLLIN | PD_POLLPRI | PD_POLLOUT | PD_POLLERR | PD_POLLHUP | PD_POLLNVAL | PD_POLLRDNORM | PD_POLLRDBAND | PD_POLLWRNORM | PD_POLLWRBAND;
	const uint16_t in = PD_POLLIN | PD_POLLRDNORM, out = PD_POLLOUT | PD_POLLWRNORM;
	static char full[65536];
	int32_t p[2], q[2], f, master, tty = -1;
	uint32_t ready = 99, len;
	char name[64], c;

	// A pipe: empty, with something, full, without a writer, without a reader.
	want("pipe", pd_pipe(p, PF_NONBLOCK) | pd_pipe(q, PF_NONBLOCK), 0);
	want("an empty pipe", told(p[0], all), 0);
	want("room", told(p[1], all), out);
	want("only what was asked", told(p[1], PD_POLLWRNORM), PD_POLLWRNORM);
	want("nothing was", told(p[1], 0), 0);
	want("nor of what a pipe has not", told(p[1], PD_POLLIN | PD_POLLPRI | PD_POLLRDBAND | PD_POLLWRBAND), 0);
	want("write", write(p[1], "x", 1), 1);
	want("something", told(p[0], all), in);
	want("asked for once", told(p[0], PD_POLLIN), PD_POLLIN);
	want("fill it", write(q[1], full, sizeof(full)), sizeof(full));
	want("a full pipe", told(q[1], all), 0);
	close(p[1]);
	want("something, and its end", told(p[0], PD_POLLIN), PD_POLLIN | PD_POLLHUP);
	want("read", read(p[0], &c, 1), 1);
	want("its end, unasked", told(p[0], 0), PD_POLLHUP);
	close(q[0]);
	want("nobody reads, unasked", told(q[1], 0), PD_POLLERR);
	close(p[0]);
	want("closed", told(p[0], PD_POLLIN), PD_POLLNVAL);
	want("... unasked, at once", told_in(p[0], 0, POSIX_FOREVER), PD_POLLNVAL);
	close(q[1]);
	want("the host's own are not open", told(512, all), PD_POLLNVAL);
	want("one that no process has", told(INT32_MAX, all), PD_POLLNVAL);

	// Files, a directory, a device, one opened to be run, a terminal's two ends.
	want("a file", (f = open("f", O_RDWR | O_CREAT | O_TRUNC, 0600)) < 0, 0);
	want("... is always ready", told(f, all), in | out);
	close(f);
	want("a directory", pf_open(PF_CWD, "/", PF_READ | PF_DIRECTORY, 0, &f) || told(f, PD_POLLIN) != PD_POLLIN, 0);
	close(f);
	want("/dev/null", pf_open(PF_CWD, "/dev/null", PF_READ | PF_WRITE, 0, &f) || told(f, all) != (in | out), 0);
	close(f);
	want("a pty", pt_openpt(0, &master) || pt_ptsname(master, name, sizeof(name), &len) || pf_open(PF_CWD, name, PF_READ | PF_WRITE | PF_NOCTTY, 0, &tty), 0);
	want("a terminal with nothing to read", told(tty, all), out);
	want("a part of a line", write(master, "ab", 2) != 2 || told(tty, PD_POLLIN), 0);
	want("a line", write(master, "\n", 1) != 1 || told_in(tty, PD_POLLIN, POSIX_FOREVER) != PD_POLLIN, 0);
	want("the echo", told_in(master, PD_POLLIN, POSIX_FOREVER), PD_POLLIN);
	close(tty);
	want("without its terminal", told(master, 0), PD_POLLHUP);
	close(master);

	// Several at once: one below 0, one closed, one twice.
	want("pipes", pd_pipe(p, 0) | pd_pipe(q, 0), 0);
	want("write", write(p[1], "y", 1), 1);
	struct pd_pollfd list[] = { { -1, 0xffff, 7 }, { q[0], PD_POLLIN, 7 }, { p[0], PD_POLLIN, 7 }, { 400, PD_POLLOUT, 7 }, { p[0], PD_POLLRDNORM, 7 }, { INT32_MIN, PD_POLLIN, 7 } };
	const uint16_t expect[] = { 0, 0, PD_POLLIN, PD_POLLNVAL, PD_POLLRDNORM, 0 };
	want("a list", pd_poll(list, 6, POSIX_FOREVER, 0, &ready), 0);
	want("how many", ready, 3);
	for (int i = 0; i < 6; i++)
		want("each", list[i].revents, expect[i]);

	// Times.
	int64_t t = now_ms();
	list[0].fd = q[0];
	list[0].events = PD_POLLIN;
	want("nothing in time", pd_poll(list, 1, 120 * MS + 1, 0, &ready) || ready || list[0].revents, 0);
	t = now_ms() - t;
	want("after it", t >= 119 && t < 2000, 1);
	t = now_ms();
	want("no list, a time", pd_poll(0, 0, 60 * MS, 0, &ready) || ready, 0);
	want("after it", now_ms() - t >= 59, 1);
	want("less than a millisecond", pd_poll(list, 1, 1, 0, &ready) || ready, 0);
	ready = 99;
	want("no list, no time", pd_poll(0, 0, 0, 0, &ready) || ready, 0);
	snprintf(name, sizeof(name), "sleep 0.2; echo z >&%d", q[1]);
	want("for the child", pd_setfd(q[1], 0), 0);
	int pid = sh(name);
	t = now_ms();
	want("what comes later", pd_poll(list, 1, 20000 * MS, 0, &ready) || ready != 1 || list[0].revents != PD_POLLIN, 0);
	want("not at the end of the time", now_ms() - t < 15000, 1);
	want("the child", reap(pid), 0);

	// As many as PP_RLIMIT_NOFILE says, open and not, and one more.
	uint64_t soft, hard;
	want("limit", pp_getrlimit(PP_RLIMIT_NOFILE, &soft, &hard), 0);
	want("... which this list is long enough for", soft >= 64 && soft <= 65536, 1);
	struct pd_pollfd *many = calloc(soft + 1, sizeof(*many));
	for (uint64_t i = 0; i < soft; i++)
		many[i] = (struct pd_pollfd){ i % 3 == 0 ? p[0] : i % 3 == 1 ? -1 : q[1], i % 2 ? PD_POLLIN | PD_POLLOUT : PD_POLLRDNORM, 0 };
	want("as many as there may be", pd_poll(many, soft, POSIX_FOREVER, 0, &ready), 0);
	int bad = 0, count = 0;
	for (uint64_t i = 0; i < soft; i++) {
		uint16_t is = i % 3 == 0 ? (i % 2 ? PD_POLLIN : PD_POLLRDNORM) : i % 3 == 2 && i % 2 ? PD_POLLOUT : 0;
		bad += many[i].revents != is;
		count += is != 0;
	}
	want("each of them", bad, 0);
	want("counted", ready, count);
	many[1] = (struct pd_pollfd){ 400, 0, 0 };
	want("... and one that is not open", pd_poll(many, soft, POSIX_FOREVER, 0, &ready) || many[1].revents != PD_POLLNVAL || (int)ready != count + 1, 0);
	for (uint64_t i = 0; i < soft; i++)
		many[i] = (struct pd_pollfd){ -1, 0, 0 };
	want("... none, for a time", pd_poll(many, soft, 10 * MS, 0, &ready) || ready, 0);
	want("one more", pd_poll(many, soft + 1, 0, 0, &ready), EINVAL);
	want("a lower limit", pp_setrlimit(PP_RLIMIT_NOFILE, 20, hard) || pd_poll(many, 20, 0, 0, &ready), 0);
	want("... beyond it", pd_poll(many, 21, 0, 0, &ready), EINVAL);
	unlink("f");
	return done("poll");
}

static int do_mask(void)
{
	const uint64_t usr1 = PP_SIGBIT(USR1), usr2 = PP_SIGBIT(USR2), term = PP_SIGBIT(TERM), none = 0, all = PP_SIG_ALL, not2 = ~usr2, not1 = ~usr1;
	struct pd_pollfd in;
	uint32_t ready = 99;
	uint64_t old;
	int32_t p[2];
	char cmd[64];

	want("pipe", pd_pipe(p, 0), 0);
	in = (struct pd_pollfd){ p[0], PD_POLLIN, 7 };
	want("catch", pp_sigaction(USR1, PP_SIG_CATCH, 0) | pp_sigaction(USR2, PP_SIG_CATCH, 0), 0);
	want("block", pp_sigmask(PP_SIG_BLOCK, usr1 | usr2 | term, &old), 0);
	uint64_t before = blocked();
	want("a poll with a mask and no signal", pd_poll(&in, 1, 0, &none, &ready) || ready || in.revents, 0);
	want("the mask is back", blocked(), before);

	// One that is held back: only a mask that lets it through ends the call, with or without a time.
	want("kill", pp_kill(info.pid, USR1), 0);
	want("held back", take(), 0);
	want("no mask", pd_poll(&in, 1, 20 * MS, 0, &ready) || ready, 0);
	want("one that holds it back too", pd_poll(&in, 1, 20 * MS, &all, &ready) || ready, 0);
	want("... that alone", pd_poll(&in, 1, 0, &usr1, &ready) || ready, 0);
	want("not noted yet", take(), 0);
	ready = 99, in.revents = 7;
	want("let through, without a time", pd_poll(&in, 1, 0, &none, &ready), EINTR);
	want("nothing written", ready == 99 && in.revents == 7, 1);
	want("the mask is back", blocked(), before);
	want("noted", take(), usr1);
	want("once", pd_poll(&in, 1, 0, &none, &ready) || ready, 0);
	want("kill", pp_kill(info.pid, USR1), 0);
	want("let through, with a time", pd_poll(&in, 1, 10000 * MS, &not1, &ready), EINTR);
	want("noted", take(), usr1);
	want("kill", pp_kill(info.pid, USR1), 0);
	want("let through, for ever, no list", pd_poll(0, 0, POSIX_FOREVER, &none, &ready), EINTR);
	want("it has ended one call only", pd_poll(&in, 1, 30 * MS, 0, &ready) || ready, 0);
	want("noted", take(), usr1);

	// What is ready goes first, and the signal is still held back.
	want("kill", pp_kill(info.pid, USR1), 0);
	want("write", write(p[1], "x", 1), 1);
	want("one ready", pd_poll(&in, 1, POSIX_FOREVER, &none, &ready) || ready != 1 || in.revents != PD_POLLIN, 0);
	want("held back", take(), 0);
	want("read", read(p[0], cmd, 1), 1);
	want("the next", pd_poll(&in, 1, POSIX_FOREVER, &none, &ready), EINTR);
	want("noted", take(), usr1);

	// Both ways: the mask holds back what this thread does not.
	want("only SIGUSR2 is held back", pp_sigmask(PP_SIG_SETMASK, usr2, &old), 0);
	want("kill", pp_kill(info.pid, USR2), 0);
	snprintf(cmd, sizeof(cmd), "sleep 0.1; kill -USR1 %d; sleep 0.3; kill -USR2 %d", info.pid, info.pid);
	take();
	int pid = sh(cmd);
	int64_t t = now_ms();
	want("both held back", pd_poll(&in, 1, 200 * MS, &all, &ready) || ready, 0);
	want("for the time", now_ms() - t >= 199, 1);
	want("SIGUSR1 comes with the old mask", take(), usr1);
	want("the child", reap(pid), 0);
	want("SIGUSR2", pd_poll(&in, 1, 0, &none, &ready) != EINTR || take() != usr2, 0);

	// One that comes in the middle of the wait, after one that the mask holds back.
	want("block", pp_sigmask(PP_SIG_SETMASK, usr1 | usr2, &old), 0);
	snprintf(cmd, sizeof(cmd), "sleep 0.1; kill -USR1 %d; sleep 0.2; kill -USR2 %d", info.pid, info.pid);
	pid = sh(cmd);
	want("one that comes later", pd_poll(&in, 1, POSIX_FOREVER, &not2, &ready), EINTR);
	want("that alone", take(), usr2);
	want("the other", pd_poll(&in, 1, 20 * MS, &not1, &ready) != EINTR || take() != usr1, 0);
	want("the child", reap(pid), 0);
	return done("mask");
}

/* A signal from outside ends the wait, once; and pp_sigfd()'s descriptor in a list. */
static int do_signal(void)
{
	struct pd_pollfd in[2];
	uint32_t ready = 99;
	int32_t p[2], sfd = -1;

	want("pipe", pd_pipe(p, 0), 0);
	want("catch", pp_sigaction(USR1, PP_SIG_CATCH, 0), 0);
	in[0] = (struct pd_pollfd){ p[0], PD_POLLIN, 7 };
	printf("ready %d\n", info.pid);
	fflush(stdout);
	want("a signal", pd_poll(in, 1, POSIX_FOREVER, 0, &ready), EINTR);
	want("nothing written", ready == 99 && in[0].revents == 7, 1);
	want("one call only", pd_poll(in, 1, 50 * MS, 0, &ready) || ready, 0);
	want("sigfd", pp_sigfd(&sfd), 0);
	in[1] = (struct pd_pollfd){ sfd, PD_POLLIN, 7 };
	want("not taken yet", pd_poll(in, 2, POSIX_FOREVER, 0, &ready) || ready != 1 || in[1].revents != PD_POLLIN, 0);
	want("it", take(), PP_SIGBIT(USR1));
	want("taken", pd_poll(in, 2, 0, 0, &ready) || ready, 0);
	// What is ready goes before a signal that came.
	want("kill", pp_kill(info.pid, USR1), 0);
	want("the descriptor of signals", pd_poll(in, 2, POSIX_FOREVER, 0, &ready) || ready != 1 || in[1].revents != PD_POLLIN, 0);
	want("the signal is still for the next", pd_poll(in, 1, POSIX_FOREVER, 0, &ready), EINTR);
	want("it", take(), PP_SIGBIT(USR1));
	return done("signal");
}

/* The errors' order: pointers, then values, then the call's own. */
static int do_refused(void)
{
	struct pd_pollfd *const outside = (void *)0xfffffff8u, bad = { 0, 0x400, 7 }, ok = { 0, PD_POLLIN, 7 }, two[2] = { ok, { 1, 0x8000, 7 } };
	const uint64_t none = 0;
	uint32_t ready = 99, kind = 7;
	int32_t id = 7, p[2], x;

	want("no list", pd_poll(0, 1, 0, 0, &ready), EFAULT);
	want("... that is not in the memory", pd_poll(outside, 2, 0, 0, &ready), EFAULT);
	want("... that ends beyond it", pd_poll(&ok, 0x20000000, 0, 0, &ready), EFAULT);
	want("no `ready`", pd_poll(&ok, 1, 0, 0, 0), EFAULT);
	want("a mask that is not in the memory", pd_poll(&ok, 1, 0, (void *)0xfffffffcu, &ready), EFAULT);
	want("no `ready`, before the events", pd_poll(&bad, 1, 0, 0, 0), EFAULT);
	want("no list, but none asked for", pd_poll(0, 0, 0, &none, &ready) || ready, 0);
	ready = 99;
	want("another event", pd_poll(&bad, 1, 0, 0, &ready), EINVAL);
	want("... later in the list", pd_poll(two, 2, POSIX_FOREVER, 0, &ready), EINVAL);
	want("nothing written", ready == 99 && ok.revents == 7, 1);
	want("getown: no kind", pd_getown(0, 0, &id), EFAULT);
	want("getown: no id", pd_getown(99, &kind, 0), EFAULT);
	want("getown: closed", pd_getown(99, &kind, &id), EBADF);
	want("getown: -1", pd_getown(-1, &kind, &id), EBADF);
	want("getown: the host's own", pd_getown(512, &kind, &id), EBADF);
	want("nothing written", kind == 7 && id == 7, 1);
	want("setown: kinds", pd_setown(99, 0, 0) != EINVAL || pd_setown(99, 3, 0) != EINVAL || pd_setown(99, ~0u, 0) != EINVAL, 0);
	want("setown: below 0", pd_setown(99, PD_OWNER_PID, -1) != EINVAL || pd_setown(99, PD_OWNER_PGRP, INT32_MIN) != EINVAL, 0);
	want("setown: closed", pd_setown(99, PD_OWNER_PID, 0), EBADF);
	want("setown: the host's own", pd_setown(512, PD_OWNER_PID, 0), EBADF);
	want("pipe: nowhere", pd_pipe(0, 0) != EFAULT || pd_pipe((void *)0xfffffffcu, 0xffff) != EFAULT, 0);
	want("pipe: another flag", pd_pipe(p, PF_NONBLOCK | PF_APPEND), EINVAL);
	want("dup: nowhere", pd_dup(99, -1, 0), EFAULT);
	want("dup: a minimum below 0, before the descriptor", pd_dup(99, -1, &x), EINVAL);
	want("getfd: nowhere", pd_getfd(99, 0), EFAULT);
	want("setfd: another flag", pd_setfd(99, PD_FD_CLOFORK << 1), EINVAL);
	return done("refused");
}

static int do_owner(void)
{
	const char *nap[] = { "/bin/sleep", "30", 0 };
	uint32_t kind = 7;
	int32_t id = 7, p[2], d, group;

#define OWNER(what, fd, k, i) want(what, pd_getown(fd, &kind, &id) || kind != (k) || id != (int32_t)(i), 0)
	want("pipe", pd_pipe(p, 0) | pd_dup(p[0], 0, &d) | pp_getpgid(0, &group), 0);
	OWNER("nobody", p[0], PD_OWNER_PID, 0);
	want("this process", pd_setown(p[0], PD_OWNER_PID, info.pid), 0);
	OWNER("it", p[0], PD_OWNER_PID, info.pid);
	OWNER("the open file's", d, PD_OWNER_PID, info.pid);
	OWNER("not the other end's", p[1], PD_OWNER_PID, 0);
	want("its group", pd_setown(d, PD_OWNER_PGRP, group), 0);
	OWNER("it", p[0], PD_OWNER_PGRP, group);
	want("no such process", pd_setown(p[0], PD_OWNER_PID, 0x3fffffff), ESRCH);
	want("no such group", pd_setown(p[0], PD_OWNER_PGRP, 0x3fffffff), ESRCH);
	OWNER("still it", p[0], PD_OWNER_PGRP, group);
	want("nobody", pd_setown(p[0], PD_OWNER_PGRP, 0), 0);
	OWNER("nobody is of a process's kind", p[0], PD_OWNER_PID, 0);

	// A child, and a group that ends with it.
	int32_t pid;
	want("spawn", pp_spawn(&(struct pp_spawn){ .path = nap[0], .argv = nap, .flags = PP_SPAWN_SETPGROUP }, sizeof(struct pp_spawn), &pid), 0);
	want("the child", pd_setown(p[0], PD_OWNER_PID, pid) | pd_setown(p[1], PD_OWNER_PGRP, pid), 0);
	OWNER("it", p[0], PD_OWNER_PID, pid);
	OWNER("its group", p[1], PD_OWNER_PGRP, pid);
	want("its end", pp_kill(pid, 9) || reap(pid) != 256 + 9, 0);
	OWNER("gone", p[0], PD_OWNER_PID, 0);
	OWNER("the group too", p[1], PD_OWNER_PID, 0);
	want("nobody again", pd_setown(p[0], PD_OWNER_PID, pid), ESRCH);
	return done("owner");
}

static __wasi_errno_t rd(int fd)
{
	uint8_t b[8];
	__wasi_size_t n;

	return __wasi_fd_read(fd, &(__wasi_iovec_t){ b, sizeof(b) }, 1, &n);
}
static __wasi_errno_t wr(int fd, const char *text)
{
	__wasi_size_t n;

	return __wasi_fd_write(fd, &(__wasi_ciovec_t){ (const uint8_t *)text, strlen(text) }, 1, &n);
}
static int flags_of(int fd)
{
	__wasi_fdstat_t s;

	return __wasi_fd_fdstat_get(fd, &s) ? -1 : s.fs_flags;
}
/* 2: a right to seek, 1: one to tell. */
static int seeks(int fd)
{
	__wasi_fdstat_t s;

	if (__wasi_fd_fdstat_get(fd, &s))
		return -1;
	return (s.fs_rights_base & __WASI_RIGHTS_FD_SEEK ? 2 : 0) | (s.fs_rights_base & __WASI_RIGHTS_FD_TELL ? 1 : 0);
}
static int own_flags(int fd)
{
	uint32_t f = 99;

	return pd_getfd(fd, &f) ? -1 : (int)f;
}

static int do_wasi(void)
{
	__wasi_filestat_t w;
	__wasi_size_t n;
	struct pf_stat st;
	uint32_t known, len;
	int32_t p[2], d, f, x, s, master, tty = -1, sfd = -1;
	char name[64], b[16] = "";

	// The open file's flags are every descriptor's of it.
	want("open", pf_open(PF_CWD, "a", PF_READ | PF_WRITE | PF_CREATE | PF_TRUNC, 0644, &f) | pd_dup(f, 0, &d), 0);
	want("none", flags_of(f), 0);
	want("set both", __wasi_fd_fdstat_set_flags(d, __WASI_FDFLAGS_APPEND | __WASI_FDFLAGS_NONBLOCK), 0);
	want("of the other too", flags_of(f), __WASI_FDFLAGS_APPEND | __WASI_FDFLAGS_NONBLOCK);
	want("not a descriptor's own", own_flags(f), PD_FD_CLOEXEC);
	// PF_APPEND goes before fd_pwrite's offset.
	want("write", wr(f, "0123"), 0);
	want("fd_pwrite", __wasi_fd_pwrite(d, &(__wasi_ciovec_t){ (const uint8_t *)"ab", 2 }, 1, 1, &n) || n != 2, 0);
	want("at the end", pread(f, b, sizeof(b), 0) == 6 && !memcmp(b, "0123ab", 6), 1);
	want("clear them", __wasi_fd_fdstat_set_flags(f, 0) || flags_of(d), 0);
	want("fd_pwrite", __wasi_fd_pwrite(d, &(__wasi_ciovec_t){ (const uint8_t *)"cd", 2 }, 1, 1, &n) || n != 2, 0);
	want("where it says", pread(f, b, sizeof(b), 0) == 6 && !memcmp(b, "0cd3ab", 6), 1);
	want("one file by both", __wasi_fd_filestat_get(f, &w) || pf_fstat(f, &st, sizeof(st), &known) || w.dev != st.dev || w.ino != st.ino, 0);

	// What can seek, and what cannot.
	want("pipe", pd_pipe(p, 0) | pp_sigfd(&sfd), 0);
	want("pty", pt_openpt(0, &master) || pt_ptsname(master, name, sizeof(name), &len) || pf_open(PF_CWD, name, PF_READ | PF_WRITE | PF_NOCTTY, 0, &tty), 0);
	want("null", pf_open(PF_CWD, "/dev/null", PF_READ, 0, &s), 0);
	want("a file seeks", seeks(f), 3);
	want("so do a directory and /dev/null", seeks(info.preopen) == 3 && seeks(s) == 3 && !isatty(s), 1);
	want("a pipe does not", seeks(p[0]) | seeks(p[1]), 0);
	want("nor a terminal", seeks(tty) | seeks(master), 0);
	want("isatty", isatty(tty) && !isatty(p[0]) && !isatty(f), 1);
	want("fd_seek of a pipe", __wasi_fd_seek(p[0], 0, __WASI_WHENCE_CUR, &(__wasi_filesize_t){ 0 }), ESPIPE);
	want("fd_pread of one", __wasi_fd_pread(p[0], &(__wasi_iovec_t){ (uint8_t *)b, 1 }, 1, 0, &n), ESPIPE);

	// poll_oneoff of each.
	struct pollfd pf[] = { { p[1], POLLOUT, 0 }, { tty, POLLOUT, 0 }, { sfd, POLLIN, 0 } };
	want("room", poll(pf, 3, 0) == 2 && pf[0].revents == POLLOUT && pf[1].revents == POLLOUT, 1);
	want("a signal", pp_sigaction(USR1, PP_SIG_CATCH, 0) || pp_kill(info.pid, USR1), 0);
	want("its descriptor", poll(pf + 2, 1, 5000) == 1 && pf[2].revents == POLLIN, 1);
	take();

	// One to be run and one to start from are neither read nor written.
	want("to be run", pf_open(PF_CWD, "/bin/busybox", PF_EXEC, 0, &x) | pf_open(PF_CWD, "/", PF_SEARCH, 0, &s), 0);
	want("fd_read", rd(x) == EBADF && rd(s) == EBADF, 1);
	want("fd_write", wr(x, "x") == EBADF && wr(s, "x") == EBADF, 1);
	want("fd_pread", __wasi_fd_pread(x, &(__wasi_iovec_t){ (uint8_t *)b, 1 }, 1, 0, &n), EBADF);
	want("fd_pwrite", __wasi_fd_pwrite(x, &(__wasi_ciovec_t){ (uint8_t *)b, 1 }, 1, 0, &n), EBADF);
	want("fd_readdir", __wasi_fd_readdir(s, (uint8_t *)b, sizeof(b), 0, &n), EBADF);
	want("set_size", __wasi_fd_filestat_set_size(x, 0) != 0, 1);
	want("it can be asked about", __wasi_fd_fdstat_get(x, &(__wasi_fdstat_t){ 0 }), 0);
	close(x);
	close(s);

	// fd_renumber: the flags of the new number, not those of the one that moved.
	want("both flags", pd_setfd(f, 0) | pd_setfd(d, PD_FD_CLOEXEC | PD_FD_CLOFORK), 0);
	want("onto an open one", __wasi_fd_renumber(f, d), 0);
	want("close-on-exec there, and no more", own_flags(d), PD_FD_CLOEXEC);
	want("the first is closed", own_flags(f), -1);
	want("the file is there", pread(d, b, 1, 0) == 1 && b[0] == '0', 1);
	want("onto a free one", __wasi_fd_renumber(d, 77) || own_flags(77) != PD_FD_CLOEXEC || own_flags(d) != -1, 0);
	want("its flags", pd_setfd(77, PD_FD_CLOFORK), 0);
	want("onto itself", __wasi_fd_renumber(77, 77) || own_flags(77) != PD_FD_CLOFORK, 0);
	want("a closed one", __wasi_fd_renumber(78, 79), EBADF);
	want("a closed one onto itself", __wasi_fd_renumber(78, 78), EBADF);
	want("onto the host's own", __wasi_fd_renumber(77, 512), EBADF);
	want("still there", own_flags(77), PD_FD_CLOFORK);
	want("onto 0", __wasi_fd_renumber(77, 0) || own_flags(0), 0);
	unlink("a");
	return done("wasi");
}

/* Has another program a record lock on it? */
static int do_locked(const char *path)
{
	struct pf_lock l = { .type = PF_WRLCK };
	uint32_t known;
	int32_t f;

	if (pf_open(PF_CWD, path, PF_READ | PF_WRITE, 0, &f) || pf_getlock(f, 0, &l, sizeof(l), &known))
		return 2;
	return l.type != PF_UNLCK;
}
static int is_locked(const char *path) { return reap(spawn((const char *[]){ self, "locked", path, 0 }, 0)); }
static void lock(int fd) { want("lock", pf_lock(fd, 0, &(struct pf_lock){ .type = PF_WRLCK }, sizeof(struct pf_lock)), 0); }

static int do_locks(void)
{
	int32_t a, a2, b, b2, c;

	want("files", pf_open(PF_CWD, "a", PF_READ | PF_WRITE | PF_CREATE, 0600, &a) | pf_open(PF_CWD, "a", PF_READ, 0, &a2) |
		pf_open(PF_CWD, "b", PF_READ | PF_WRITE | PF_CREATE, 0600, &b) | pd_dup(b, 0, &b2) | pf_open(PF_CWD, "/dev/null", PF_READ, 0, &c), 0);
	lock(a);
	lock(b);
	want("both", is_locked("a") == 1 && is_locked("b") == 1, 1);
	want("fd_close of another one of the file", __wasi_fd_close(a2) || is_locked("a"), 0);
	want("not of the other file", is_locked("b"), 1);
	lock(a);
	want("another one", pf_open(PF_CWD, "a", PF_READ, 0, &a2), 0);
	want("fd_renumber onto itself", __wasi_fd_renumber(a2, a2) || is_locked("a") != 1, 0);
	want("fd_renumber ends those of what was there", __wasi_fd_renumber(c, a2) || is_locked("a"), 0);
	want("not others", is_locked("b"), 1);
	want("and those of what it moves", __wasi_fd_renumber(b2, 90) || is_locked("b"), 0);
	lock(a);
	lock(b);
	want("both", __wasi_fd_renumber(90, a) || is_locked("a") || is_locked("b"), 0);
	unlink("a");
	unlink("b");
	return done("locks");
}

/* A write that is more than there is room for: a signal ends it with what went, or EINTR for nothing. */
static int do_interrupted(void)
{
	static char data[1 << 20];
	__wasi_size_t n = 0;
	int32_t p[2];
	int e, pid;

	want("catch", pp_sigaction(USR1, PP_SIG_CATCH, 0) | pd_pipe(p, 0), 0);
	pid = sh("sleep 0.3; kill -USR1 $PPID");
	e = __wasi_fd_write(p[1], &(__wasi_ciovec_t){ (const uint8_t *)data, sizeof(data) }, 1, &n);
	want("what went", !e && n > 0 && n < sizeof(data), 1);
	want("the next", wr(p[1], "x"), EINTR);
	want("it", take(), PP_SIGBIT(USR1));
	want("the child", reap(pid), 0);
	return done("interrupted");
}

int main(int argc, char **argv)
{
	const char *mode = argc > 1 ? argv[1] : "";
	uint32_t known;

	self = argv[0];
	want("start_info", pp_start_info(&info, sizeof(info), &known), 0);
	if (!strcmp(mode, "poll"))
		return do_poll();
	if (!strcmp(mode, "mask"))
		return do_mask();
	if (!strcmp(mode, "signal"))
		return do_signal();
	if (!strcmp(mode, "refused"))
		return do_refused();
	if (!strcmp(mode, "owner"))
		return do_owner();
	if (!strcmp(mode, "wasi"))
		return do_wasi();
	if (!strcmp(mode, "locks"))
		return do_locks();
	if (!strcmp(mode, "interrupted"))
		return do_interrupted();
	if (!strcmp(mode, "locked"))
		return do_locked(argv[2]);
	return 2;
}

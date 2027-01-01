// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// What two parts of posix.h say of one moment, from a WASI program: a wait whose child
// ends with a caught signal and leaves nothing, a timer's signal that nobody took, reads and
// writes of more than one request, a program whose file has no name any more, and what a
// failed call leaves alone. One check per mode (argv[1]), run and judged by test/wasi-binfmt.ts.
#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <wasi/api.h>
#define _WASI_EMULATED_SIGNAL // its numbers only
#include <signal.h>
#include "linux.h"
#include "posix.h"

#define MS 1000000ull

static int fails;
static void want(const char *what, int64_t got, int64_t expect)
{
	if (got == expect)
		return;
	fails++;
	printf("%s: %lld, want %lld\n", what, (long long)got, (long long)expect);
}
static uint32_t n;

static int32_t spawn(const char *path, const char *const *argv)
{
	int32_t pid = -1;

	want("spawn", pp_spawn(&(struct pp_spawn){ .path = path, .argv = argv }, sizeof(struct pp_spawn), &pid), 0);
	return pid;
}

/* SA_NOCLDWAIT and a handler: the wait tells of no child, not of the signal, which stays. */
static void do_wait(void)
{
	struct pp_siginfo si;
	struct pp_status st;

	want("catch", pp_sigaction(SIGCHLD, PP_SIG_CATCH, PP_SA_NOCLDWAIT), 0);
	for (int i = 0; i < 3; i++) {
		int32_t pid = spawn("/bin/sleep", (const char *[]){ "sleep", "0.2", 0 });
		want("no child", pp_wait(i & 1 ? PP_P_PID : PP_P_ALL, i & 1 ? pid : 0, PP_WAIT_EXITED, &st, sizeof(st), &n), ECHILD);
		want("its signal", pp_sigwait(PP_SIGBIT(SIGCHLD), 5000 * MS, &si, sizeof(si), &n), 0);
	}
	/* And of one that is left, the child. */
	want("catch", pp_sigaction(SIGCHLD, PP_SIG_CATCH, 0), 0);
	int32_t pid = spawn("/bin/sleep", (const char *[]){ "sleep", "0.2", 0 });
	want("the child", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED, &st, sizeof(st), &n) || st.pid != pid, 0);
}

/* A timer's signal that is not caught, held back and dropped as it is let through: taken, so what it stood for is counted. */
static void do_overrun(void)
{
	uint64_t old;
	uint32_t over = 0;
	int32_t timer;

	want("hold", pp_sigmask(PP_SIG_BLOCK, PP_SIGBIT(SIGCONT), &old), 0);
	want("a timer", pp_timer_create(1, SIGCONT, 0, &timer) || pp_timer_settime(timer, 0, 20 * MS, 20 * MS, 0), 0);
	usleep(300000);
	want("let through", pp_sigmask(PP_SIG_UNBLOCK, PP_SIGBIT(SIGCONT), &old), 0);
	want("count", pp_timer_getoverrun(timer, &over), 0);
	want("several", over >= 4, 1);
	want("delete", pp_timer_delete(timer), 0);
}

/* As long as Linux's: what does not fit one request goes in more. */
static void do_whole(void)
{
	const size_t size = (2 << 20) + 12345;
	uint8_t *a = malloc(size), *b = calloc(1, size);
	uint64_t was[2];
	size_t done = 0;
	int32_t fd;

	for (size_t i = 0; i < size; i++)
		a[i] = i * 7 + (i >> 11);
	want("open", pf_open(PF_CWD, "/tmp/w/edge", PF_READ | PF_WRITE | PF_CREATE | PF_TRUNC, 0600, &fd), 0);
	want("write", write(fd, a, size), size);
	want("seek", lseek(fd, 0, SEEK_SET), 0);
	want("read", read(fd, b, size), size);
	want("the same", memcmp(a, b, size), 0);
	want("pwrite", pwrite(fd, a, size, 5), size);
	want("where it was", lseek(fd, 0, SEEK_CUR), size);
	want("pread", pread(fd, b, size, 6), size - 1);
	want("moved by one", memcmp(a + 1, b, size - 1), 0);
	/* In several buffers, one of them over the edge. */
	__wasi_ciovec_t v[] = { { a, 1000 }, { a + 1000, size - 2000 }, { a + size - 1000, 1000 } };
	want("seek", lseek(fd, 0, SEEK_SET), 0);
	want("fd_write", __wasi_fd_write(fd, v, 3, &done) || done != size, 0);
	want("pread", pread(fd, b, size, 0), size);
	want("the same", memcmp(a, b, size), 0);
	/* At a limit it ends, short, and without the signal that a write beyond it brings. */
	want("getrlimit", pp_getrlimit(PP_RLIMIT_FSIZE, &was[0], &was[1]), 0);
	want("setrlimit", pp_setrlimit(PP_RLIMIT_FSIZE, 1 << 20, was[1]), 0);
	want("up to the limit", pwrite(fd, a, size, 0), 1 << 20);
	want("setrlimit", pp_setrlimit(PP_RLIMIT_FSIZE, was[0], was[1]), 0);
	close(fd);
	unlink("/tmp/w/edge");
	/* What has less than it may have is not waited for again. */
	int32_t p[2];
	want("pipe", pd_pipe(p, 0) || write(p[1], a, 100) != 100, 0);
	want("what there is", read(p[0], b, size), 100);
}

/* The file of a program is gone, a descriptor has it still. */
static void do_nameless(const char *self)
{
	char path[40];
	struct pp_status st;
	int32_t fd;

	want("open", pf_open(PF_CWD, self, PF_EXEC, 0, &fd), 0);
	want("unlink", pf_unlink(PF_CWD, self, 0), 0);
	snprintf(path, sizeof(path), "/proc/self/fd/%d", (int)fd);
	int32_t pid = spawn(path, (const char *[]){ "again", "said", "a b", 0 });
	want("wait", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &n), 0);
	want("its end", st.state == PP_EXITED && st.value == 7, 1);
}

/* What fails changes nothing, and is told. */
static void do_refused(void)
{
	struct ps_sockaddr_in at = { .family = PS_AF_INET, .addr = { 127, 0, 0, 1 } };
	struct ps_msg m = { .name = &at, .namelen = 0, .iov = &(struct ps_iovec){ "x", 1 }, .iovlen = 1 };
	uint32_t flags = 0;
	int32_t s, fd;

	want("socket", ps_socket(PS_AF_INET, PS_SOCK_DGRAM, 0, 0, &s), 0);
	want("sendmsg: an address of no length", ps_sendmsg(s, &m, sizeof(m), 0, &n), EINVAL);
	want("sendto: the same", ps_sendto(s, "x", 1, 0, &at, 0, &n), EINVAL);
	want("dup", pd_dup(1, 0, &fd) | pd_setfd(fd, PD_FD_CLOFORK), 0);
	want("dup3 of what is not open", lx_call(24, lx_imm(900), lx_imm(fd), lx_imm(0)), -9);
	want("close-on-fork still", pd_getfd(fd, &flags) || flags != PD_FD_CLOFORK, 0);
	want("dup3", lx_call(24, lx_imm(1), lx_imm(fd), lx_imm(0)), fd);
	want("not any more", pd_getfd(fd, &flags) || flags, 0);
}

int main(int argc, char **argv)
{
	const char *mode = argc > 1 ? argv[1] : "";

	if (!strcmp(mode, "said")) {
		printf("%s: %s\n", argv[0], argv[2]);
		return 7;
	}
	if (!strcmp(mode, "wait"))
		do_wait();
	else if (!strcmp(mode, "overrun"))
		do_overrun();
	else if (!strcmp(mode, "whole"))
		do_whole();
	else if (!strcmp(mode, "nameless"))
		do_nameless(argv[0]);
	else if (!strcmp(mode, "refused"))
		do_refused();
	else
		return 2;
	if (!fails)
		printf("%s ok\n", mode);
	return fails != 0;
}

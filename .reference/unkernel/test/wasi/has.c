// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// What the POSIX module (posix.h) says of itself: `has`, and functions that no
// host has, which are ENOSYS; with an argument, what `has` says of that name.
// With OTHER, a function of another module that is none ("MODULE"), and
// whether "/" is at 3. Run and judged by test/wasi-binfmt.ts.
// The names in `yes` and `no` are this host's answers: every function and
// constant that it has, and what each host has "sigaction.fault" and the
// others with a dot to be. Those in `none` are 0 on every host.
#include <errno.h>
#include <stdio.h>
#include <string.h>
#include "posix.h"

#ifdef OTHER
#include <wasi/api.h>
__attribute__((import_module(OTHER), import_name("no_such_function"))) int32_t none(int32_t);
int main(void)
{
	__wasi_prestat_t pre;
	printf("%d, 3 is%s /\n", none(1), __wasi_fd_prestat_get(3, &pre) || pre.tag ? " not" : "");
	return 0;
}
#else

POSIX_IMPORT("no_such_function") int32_t pp_none(uint64_t a, const char *b, double c, uint32_t *out);
POSIX_IMPORT("toString") int32_t pp_to_string(void);
POSIX_IMPORT("nor_this") int32_t pf_none(int32_t fd, uint64_t a, float b);
POSIX_IMPORT("nor_that") int32_t pt_none(void);

static int fails;
static void want(const char *what, int64_t got, int64_t expect)
{
	if (got == expect)
		return;
	fails++;
	printf("%s: %lld, want %lld\n", what, (long long)got, (long long)expect);
}
static void ask(const char *name, uint32_t expect)
{
	uint32_t has = 7;

	want(name, posix_has(name, &has), 0);
	want(name, has, expect);
}

int main(int argc, char **argv)
{
	if (argc > 1) {
		uint32_t has = 7;
		int e = posix_has(argv[1], &has);
		printf("%d %u\n", e, has);
		return 0;
	}
	static const char *const yes[] = {
		"has", "POSIX_FOREVER",
		"exec", "limit", "kill", "wait", "getsid", "getppid", "PP_SPAWN_SETUMASK", "PP_SPAWN_SETCTTY", "PP_OPEN", "PP_BLOCKING", "PP_FCHDIR",
		"PP_WAIT_EXITED", "PP_COREDUMP", "PP_SA_NOCLDWAIT", "PP_LIMIT_MEMORY", "exec.isolated",
		"sigpending", "sigaccept", "timer_create", "timer_delete", "timer_settime", "timer_gettime", "timer_getoverrun", "clock_settime", "cputime", "getscheduler", "setscheduler",
		"PP_LIMIT_TIMERS", "PP_SPAWN_SETSCHEDULER", "PP_SPAWN_SETSCHEDPARAM", "PP_TIMER_ABSTIME", "PP_SCHED_RR",
		"stat", "lock", "getlock", "sync", "PF_CREATE", "PF_NONBLOCK", "PF_NOCTTY", "PF_EXEC", "PF_SEARCH", "PF_RDONLY", "PF_NOSUID", "PF_LOCK_OFD", "PF_TIME_OMIT", "path.unconfined",
		"pipe", "dup2", "getfd", "setfd", "PD_FD_CLOFORK", "poll", "getown", "setown", "PD_POLLPRI", "PD_POLLNVAL", "PD_POLLWRBAND", "PD_OWNER_PGRP",
		"tcgetattr", "tcgetsid", "openpt", "PT_IXANY", "PT_FLUSH_IN", "PT_FFDLY", "open.setctty",
		"ipc_limit", "mq_open", "mq_notify", "sem_open", "sem_wait", "msgget", "msgrcv", "semop", "semctl", "PP_SI_MESGQ", "PI_LIMIT_SEMS", "PI_NOTIFY_NONE", "PI_UNDO",
		"thread_self", "thread_wait", "thread_exit", "thread_robust", "PH_WAITERS", "PH_OWNER_DIED",
		"socket", "socketpair", "bind", "listen", "accept", "connect", "shutdown", "getsockname", "getpeername", "sendto", "recvfrom", "sendmsg", "recvmsg", "sockatmark",
		"getsockopt", "setsockopt", "socket_limit", "interfaces", "PS_AF_UNSPEC", "PS_AF_UNIX", "PS_AF_INET", "PS_SOCK_SEQPACKET", "PS_MSG_OOB", "PS_SCM_RIGHTS", "PS_SO_RCVTIMEO",
		"PS_TCP_NODELAY", "PS_IP_ADD_MEMBERSHIP", "PS_LIMIT_CONTROL",
		// Every module that has functions for a program; "wasi" is the test's to ask, as it depends on how this host runs.
		"posix_v0", "linux_v0", "wasi_snapshot_preview1", "wasi_unstable",
	};
	static const char *const no[] = { "sigaction.fault", "setrlimit.self", "lock.deadlock", "lock.woken", "open.interrupted", "fork", "PP_FORK_SHARED",
		// The guest's kernel has no IPv6.
		"PS_AF_INET6", "PS_IPPROTO_IPV6", "PS_IPV6_V6ONLY", "PS_IPV6_JOIN_GROUP" };
	static const char *const none[] = {
		"", "no_such_function", "toString", "constructor", "__proto__", "hasOwnProperty", "valueOf", "pp_exec", "exec ", "EXEC", "exec.none", "PP_IMPORT", "POSIX_IMPORT", "syscall", "posix_none_v9", "posix_v9", "posix", "posix_v0.exec",
		"posix_proc_v0", "env", "memory", "thread-spawn", "fd_read", "wasi_snapshot_preview2", "wasi_snapshot_preview1.fd_read",
	};
	static char longest[70000];
	uint32_t out = 7;

	want("no such function", pp_none(~0ull, "x", 1.5, &out), ENOSYS);
	want("again", pp_none(0, 0, 0, 0), ENOSYS);
	want("nothing was done", out, 7);
	want("one that only JavaScript has", pp_to_string(), ENOSYS);
	want("nor one with other arguments", pf_none(-1, 1, 2), ENOSYS);
	want("nor one with none", pt_none(), ENOSYS);
	memset(longest, 'x', sizeof(longest) - 1);
	for (unsigned i = 0; i < sizeof(yes) / sizeof(*yes); i++)
		ask(yes[i], 1);
	for (unsigned i = 0; i < sizeof(no) / sizeof(*no); i++)
		ask(no[i], 0);
	for (unsigned i = 0; i < sizeof(none) / sizeof(*none); i++)
		ask(none[i], 0);
	ask(longest, 0);
	want("a NULL name", posix_has(0, &out), EFAULT);
	want("a name outside the memory", posix_has((const char *)0xfffffff0u, &out), EFAULT);
	want("a NULL answer", posix_has("has", 0), EFAULT);
	want("not written", out, 7);
	// One of two signals taken with sigwait: sigtake finds the other at once (here it may answer without a look at the guest, as sigfd is not imported).
	struct pp_start_info info;
	struct pp_siginfo si;
	uint64_t taken = 0;
	uint32_t n;
	want("start_info", pp_start_info(&info, sizeof(info), &n), 0);
	want("catch", pp_sigaction(40, PP_SIG_CATCH, 0) | pp_sigaction(41, PP_SIG_CATCH, 0), 0);
	for (int i = 0; i < 20; i++) {
		want("two signals", pp_kill(info.pid, 40) | pp_kill(info.pid, 41), 0);
		want("one of them", pp_sigwait(PP_SIG_ALL, 0, &si, sizeof(si), &n) || si.signal != 40, 0);
		want("the other", pp_sigtake(PP_SIG_ALL, &taken) || taken != PP_SIGBIT(41), 0);
	}
	// Two of a kind, each its own section's.
	int32_t id = 0;
	want("the session of a process", pp_getsid(0, &id) || id <= 0, 0);
	want("the session of no terminal", pt_getsid(99, &id), EBADF);
	if (!fails)
		puts("has ok");
	return fails != 0;
}
#endif

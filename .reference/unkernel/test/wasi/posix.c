// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The processes, signals and descriptors of posix.h from a WASI program that
// imports nothing else but WASI: one check per mode (argv[1]), run and judged by
// test/wasi-binfmt.ts.
// Some of what it expects is this host's and not the header's; another host's
// tests have their own values for it: in `limits`, that this program goes on
// beyond a limit of descriptors, that root may go beyond what the system gave,
// and that a WASI child then ends with 126 (no "setrlimit.self"); in
// `usage`, PP_LIMIT_*'s values and the CPU times' bounds; in `fds`, that the host keeps
// descriptors of its own that the program cannot use; in the signal modes, that SIGSEGV cannot be caught (no
// "sigaction.fault"); in `sigmask`, that signals below PP_LIMIT_SIGRTMIN from 32
// on are there at all; in `noexec` and `execall`, "exec.isolated".
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#include <wasi/api.h>
#define _WASI_EMULATED_SIGNAL // its numbers only
#include <signal.h>
#include "posix.h"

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
static int64_t now_ms(void)
{
	struct timespec t;

	clock_gettime(CLOCK_MONOTONIC, &t);
	return t.tv_sec * 1000ll + t.tv_nsec / 1000000;
}

static struct pp_start_info info;
static char cwd0[4096]; // the cwd at the start

/* pp_exec() with the signals blocked that were at the start. */
static int exec_as(const char *path, const char *const *argv, const char *const *envp, const char *cwd, uint32_t flags)
{
	return pp_exec(&(struct pp_spawn){ .path = path, .argv = argv, .envp = envp, .cwd = cwd, .flags = flags, .sigmask = info.sigmask }, sizeof(struct pp_spawn));
}

/* A child's end: its exit code, or 1000 and the signal that killed it, or minus the errno. */
static int reap(int pid)
{
	struct pp_status st = { -1, 9, 9 };
	int e = pp_wait(pid < 0 ? PP_P_ALL : PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 });

	if (e)
		return -e;
	want("the child waited for", st.pid, pid);
	want("ended", st.state == PP_EXITED || st.state == PP_KILLED, 1);
	return st.state == PP_KILLED ? 1000 + (int)st.value : (int)st.value;
}
/* Starts argv ($PATH): its pid, or minus the errno. */
static int start(const char *const *argv, struct pp_spawn sp)
{
	int32_t pid = -1;

	sp.path = argv[0];
	sp.argv = argv;
	sp.flags |= PP_SPAWN_SEARCH;
	fflush(stdout);
	int e = pp_spawn(&sp, sizeof(struct pp_spawn), &pid);
	want("a pid with success only", pid > 0, !e);
	return e ? -e : pid;
}
static int may_read(const char *path)
{
	int fd = open(path, O_RDONLY);

	if (fd >= 0)
		close(fd);
	return fd >= 0;
}
/* Runs argv with `in` (or -1) as its stdin, and prints what it writes; its end (reap()). */
static int run(const char *const *argv, struct pp_spawn sp, int in)
{
	int32_t p[2];
	char buf[4096];
	ssize_t n;
	struct pp_action a[2] = { { .op = PP_DUP2, .fd = 1 }, { .op = PP_DUP2, .fd = 0, .arg = (uint32_t)in } };

	want("pipe", pd_pipe(p, 0), 0);
	a[0].arg = p[1];
	if (!sp.actions) {
		sp.actions = a;
		sp.n_actions = in < 0 ? 1 : 2;
	}
	int pid = start(argv, sp);
	want("close", close(p[1]), 0);
	while (pid > 0 && (n = read(p[0], buf, sizeof(buf))) > 0)
		fwrite(buf, 1, n, stdout);
	want("close", close(p[0]), 0);
	return pid < 0 ? pid : reap(pid);
}

static int do_info(void)
{
	printf("%u %u %u %u %s\n", info.pid, info.ppid, info.uid, info.gid, cwd0);
	return fails;
}

/* The preopen is "/" itself; the cwd is the program's to apply. */
static int do_cwd(void)
{
	char line[64];
	const char *names[] = { "/etc/hostname", "etc/hostname" }, *pwd[] = { "pwd", 0 };

	for (int i = 0; i < 4; i++) {
		if (i == 2)
			want("libc chdir", chdir(cwd0), 0);
		FILE *f = fopen(names[i & 1], "r");
		printf("%s: %s", names[i & 1], f && fgets(line, sizeof(line), f) ? line : "none\n");
		if (f)
			fclose(f);
	}
	want("a child's cwd", run(pwd, (struct pp_spawn){ 0 }, -1), 0);
	want("a relative one", run(pwd, (struct pp_spawn){ .cwd = "etc" }, -1), 0);
	return done("cwd");
}

/* sh -c CMD with `path` opened at 5, then those of `more`. */
static int opened(const char *cmd, const char *path, uint32_t flags, const struct pp_action *more, uint32_t n)
{
	struct pp_action a[3] = { { .op = PP_OPEN, .fd = 5, .arg = flags, .path = path } };

	for (uint32_t i = 0; i < n; i++)
		a[1 + i] = more[i];
	return run((const char *[]){ "sh", "-c", cmd, 0 }, (struct pp_spawn){ .actions = a, .n_actions = 1 + n }, -1);
}
/* PP_OPEN's flags that it shares with posix.h's pf_open(). */
static void open_flags(void)
{
	const char *fifo = "/tmp/w/spawn.fifo", *link = "/tmp/w/spawn.link";
	const struct pp_action both[] = { { .op = PP_OPEN, .fd = 6, .arg = PF_WRITE, .path = fifo }, { .op = PP_BLOCKING, .fd = 5 } };

	want("a FIFO and a link", run((const char *[]){ "sh", "-c", "mkfifo /tmp/w/spawn.fifo && ln -s /etc/hostname /tmp/w/spawn.link", 0 }, (struct pp_spawn){ 0 }, -1), 0);
	want("a link followed", opened("cat <&5 | cmp - /etc/hostname", link, PF_READ, 0, 0), 0);
	want("PF_NOFOLLOW", opened(":", link, PF_READ | PF_NOFOLLOW, 0, 0), -ELOOP);
	want("... on a file", opened("cat <&5 | cmp - /etc/hostname", "/etc/hostname", PF_READ | PF_NOFOLLOW, 0, 0), 0);
	want("PF_DIRECTORY", opened(":", "/etc/hostname", PF_READ | PF_DIRECTORY, 0, 0), -ENOTDIR);
	want("... on one", opened("[ -e /proc/self/fd/5/hostname ]", "/etc", PF_READ | PF_DIRECTORY, 0, 0), 0);
	want("PF_NONBLOCK, nobody reads", opened(":", fifo, PF_WRITE | PF_NONBLOCK, 0, 0), -ENXIO);
	want("PF_NONBLOCK, nobody writes", opened(":", fifo, PF_READ | PF_NONBLOCK, 0, 0), 0);
	want("... a read does not wait", opened("cat <&5 2> /dev/null", fifo, PF_READ | PF_NONBLOCK, both, 1), 1);
	want("... but after PP_BLOCKING", opened("(sleep 0.2; echo x >&6) & read a <&5; [ \"$a\" = x ]", fifo, PF_READ | PF_NONBLOCK, both, 2), 0);
	// O_DSYNC, then O_SYNC, in octal with O_WRONLY and O_LARGEFILE; O_NOCTTY is not kept.
	want("PF_DSYNC, PF_NOCTTY", opened("grep -q '^flags:[[:space:]]*0*410001$' /proc/$$/fdinfo/5", "/dev/null", PF_WRITE | PF_DSYNC | PF_NOCTTY, 0, 0), 0);
	want("PF_SYNC", opened("grep -q '^flags:[[:space:]]*0*4410001$' /proc/$$/fdinfo/5", "/dev/null", PF_WRITE | PF_SYNC, 0, 0), 0);
	want("clean up", run((const char *[]){ "rm", fifo, link, 0 }, (struct pp_spawn){ 0 }, -1), 0);
}

static int do_spawn(void)
{
	const char *uname[] = { "uname", "-m", 0 }, *none[] = { "no-such-program", 0 };
	want("uname -m", run(uname, (struct pp_spawn){ 0 }, -1), 0);
	const char *env[] = { "KW_A=1", "KW_B=two words", 0 }, *sh[] = { "sh", "-c", "echo $KW_A,$KW_B,$HOME; pwd; exit 3", 0 };
	want("env, cwd, exit code", run(sh, (struct pp_spawn){ .envp = env, .cwd = "/usr/lib" }, -1), 3);
	// It inherits this program's environment, and none of its descriptors: not a file it opened, a pipe, a copy, nor its "/" (3).
	int32_t f = open("/etc/hostname", O_RDONLY), copy = -1;
	const char *fds[] = { "sh", "-c", "echo $KW_INHERITED; cd /proc/self/fd && echo *", 0 };
	want("a file is open", f > 3, 1);
	want("dup", pd_dup(f, 0, &copy), 0);
	want("dup2", pd_dup2(f, 30), 0);
	want("descriptors", run(fds, (struct pp_spawn){ 0 }, -1), 0);
	want("close", close(copy) | close(30), 0);
	// stdin from a pipe this program writes.
	int32_t in[2];
	want("pipe", pd_pipe(in, 0), 0);
	want("write", write(in[1], "through cat\n", 12), 12);
	close(in[1]);
	const char *cat[] = { "cat", 0 };
	want("cat", run(cat, (struct pp_spawn){ 0 }, in[0]), 0);
	close(in[0]);
	// Actions in order, relative to the child's cwd: open, dup2 onto itself (which passes it on), close.
	struct pp_action acts[] = { { PP_OPEN, 5, PF_WRITE | PF_CREATE | PF_TRUNC, 0600, "spawn.out" }, { PP_DUP2, 1, 5, 0, 0 }, { PP_DUP2, (uint32_t)f, (uint32_t)f, 0, 0 }, { PP_CLOSE, 5, 0, 0, 0 } };
	char cmd[128];
	snprintf(cmd, sizeof(cmd), "[ -e /proc/self/fd/%d ] && [ ! -e /proc/self/fd/5 ] && echo to a file", f);
	const char *sh2[] = { "sh", "-c", cmd, 0 };
	want("open, dup2, close", run(sh2, (struct pp_spawn){ .actions = acts, .n_actions = 4, .cwd = "/tmp/w" }, -1), 0);
	// The other flags: append, read and write, exclusive.
	const char *sh3[] = { "sh", "-c", "echo more; cat <&5 >&6", 0 };
	struct pp_action more[] = { { PP_OPEN, 1, PF_WRITE | PF_APPEND, 0, "/tmp/w/spawn.out" }, { PP_OPEN, 5, PF_READ, 0, "/etc/hostname" }, { PP_OPEN, 6, PF_READ | PF_WRITE | PF_APPEND, 0, "/tmp/w/spawn.out" } };
	want("append", run(sh3, (struct pp_spawn){ .actions = more, .n_actions = 3 }, -1), 0);
	const char *show[] = { "cat", "/tmp/w/spawn.out", 0 };
	want("its file", run(show, (struct pp_spawn){ 0 }, -1), 0);
	more[0].arg = PF_WRITE | PF_CREATE | PF_EXCL;
	want("a file that is there", run(sh3, (struct pp_spawn){ .actions = more, .n_actions = 1 }, -1), -EEXIST);
	const uint32_t bad[] = { 0, 512 | PF_READ, 8192 | PF_READ, PF_CREATE, PF_NOCTTY, PF_WRITE | PF_EXCL, PF_READ | PF_TRUNC, PF_READ | PF_CREATE | PF_TRUNC, PF_WRITE | PF_CREATE | PF_DIRECTORY };
	for (int i = 0; i < 9; i++) {
		more[0].arg = bad[i];
		want("flags that are none", run(sh3, (struct pp_spawn){ .actions = more, .n_actions = 1 }, -1), -EINVAL);
	}
	more[0] = (struct pp_action){ PP_OPEN, 1, PF_WRITE | PF_CREATE, 01000, "/tmp/w/none" };
	want("a mode that is none", run(sh3, (struct pp_spawn){ .actions = more, .n_actions = 1 }, -1), -EINVAL);
	more[0].op = 7;
	want("an action that is none", run(sh3, (struct pp_spawn){ .actions = more, .n_actions = 1 }, -1), -EINVAL);
	more[0] = (struct pp_action){ PP_DUP2, 5, 99, 0, 0 };
	want("a closed descriptor", run(sh3, (struct pp_spawn){ .actions = more, .n_actions = 1 }, -1), -EBADF);
	more[0].fd = -1;
	want("a negative one", run(sh3, (struct pp_spawn){ .actions = more, .n_actions = 1 }, -1), -EBADF);
	// Of any action: that is no descriptor, and nothing was done, not the action before it either. One that is only not open is nothing to close.
	for (uint32_t op = PP_DUP2; op <= PP_BLOCKING; op++) {
		struct pp_action none_[] = { { PP_OPEN, 1, PF_WRITE | PF_CREATE, 0600, "/tmp/w/none" }, { op, -1, op == PP_OPEN ? PF_READ : 1, 0, "/dev/null" } };
		want("an action on -1", run(sh3, (struct pp_spawn){ .actions = none_, .n_actions = 2 }, -1), -EBADF);
		none_[1] = (struct pp_action){ op, 5, -1, 0, "/dev/null" };
		if (op == PP_DUP2)
			want("dup2 of -1", run(sh3, (struct pp_spawn){ .actions = none_, .n_actions = 2 }, -1), -EBADF);
	}
	want("... no file was made", access("/tmp/w/none", F_OK), -1);
	struct pp_action shut[] = { { PP_CLOSE, 99, 0, 0, 0 }, { PP_CLOSE, 100000000, 0, 0, 0 }, { PP_CLOSE, 0x7fffffff, 0, 0, 0 } };
	want("close what is not open", reap(start((const char *[]){ "true", 0 }, (struct pp_spawn){ .actions = shut, .n_actions = 3 })), 0);
	more[0] = (struct pp_action){ PP_BLOCKING, 99, 0, 0, 0 };
	want("a closed descriptor's mode", run(sh3, (struct pp_spawn){ .actions = more, .n_actions = 1 }, -1), -EBADF);
	// The umask, of the child's files and PP_OPEN's.
	const char *mask[] = { "sh", "-c", "umask; stat -c %a /tmp/w/masked; rm /tmp/w/masked", 0 };
	more[0] = (struct pp_action){ PP_OPEN, 5, PF_WRITE | PF_CREATE, 0666, "/tmp/w/masked" };
	want("a umask", reap(start(mask, (struct pp_spawn){ .actions = more, .n_actions = 1, .flags = PP_SPAWN_SETUMASK, .umask = 027 })), 0);
	want("a umask that is none", run(mask, (struct pp_spawn){ .flags = PP_SPAWN_SETUMASK, .umask = 01000 }, -1), -EINVAL);
	want("... not read without its flag", run(uname, (struct pp_spawn){ .umask = 01000 }, -1), 0);
	// Actions at the number that the host might use to hear of the child's exec: the first free ones.
	struct pp_action low[8];
	for (int i = 0; i < 8; i++)
		low[i] = (struct pp_action){ PP_OPEN, (uint32_t)(4 + i), PF_READ, 0, "/dev/null" };
	want("all low numbers taken, no program", run(none, (struct pp_spawn){ .actions = low, .n_actions = 8 }, -1), -ENOENT);
	want("all low numbers taken", run(uname, (struct pp_spawn){ .actions = low, .n_actions = 8 }, -1), 0);
	// A session of its own: its pid is its sid (stat's field 6); a process group (field 5).
	const char *sid[] = { "sh", "-c", "set -- $(cat /proc/$$/stat); [ $1 = $6 ] && echo own session", 0 };
	want("setsid", run(sid, (struct pp_spawn){ .flags = PP_SPAWN_SETSID }, -1), 0);
	const char *pgrp[] = { "sh", "-c", "set -- $(cat /proc/$$/stat); [ $1 = $5 ] && [ $1 != $6 ] && echo own group", 0 };
	want("setpgroup", run(pgrp, (struct pp_spawn){ .flags = PP_SPAWN_SETPGROUP }, -1), 0);
	// A program of the host's engine again, in the guest: a WASI child.
	const char *self[] = { "/root/work/hello.wasm", "child", 0 };
	want("a WASI child", run(self, (struct pp_spawn){ 0 }, -1), 42);
	want("no such program", run(none, (struct pp_spawn){ 0 }, -1), -ENOENT);
	want("no such cwd", run(uname, (struct pp_spawn){ .cwd = "/nope" }, -1), -ENOENT);
	want("and left no child", reap(-1), -ECHILD);
	close(f);
	open_flags();
	return done("spawn");
}

/* The CPU time a child used, and what older and newer programs get of a status. */
static int do_status(void)
{
	const char *busy[] = { "sh", "-c", "i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done; exit 3", 0 };
	struct pp_status st;
	struct pp_rusage u0, u = { 9, 9 }; // the process may have had children before this program
	uint32_t w[12], n = 0;

	want("before", pp_getrusage(PP_RUSAGE_CHILDREN, &u0, sizeof(u0), &n), 0);
	want("known", n, sizeof(u));
	int pid = start(busy, (struct pp_spawn){ 0 });
	want("wait", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &n), 0);
	want("known", n, sizeof(st));
	want("ended", st.pid == pid && st.state == PP_EXITED && st.value == 3 && !st.detail, 1);
	want("its CPU time", st.user + st.system > 1000000 && st.user + st.system < 60000000000ull, 1);
	want("now of the children", pp_getrusage(PP_RUSAGE_CHILDREN, &u, sizeof(u), &n) || llabs((int64_t)(u.user - u0.user - st.user)) > 1000000 || llabs((int64_t)(u.system - u0.system - st.system)) > 1000000, 0); // the host cuts each to us
	// A program of an older header, and one of a newer.
	memset(w, 0xff, sizeof(w));
	pid = start(busy, (struct pp_spawn){ 0 });
	want("a short status", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, (void *)w, 12, &n), 0);
	want("its part", n == sizeof(st) && w[0] == (uint32_t)pid && w[1] == PP_EXITED && w[2] == 3 && w[3] == ~0u, 1);
	pid = start(busy, (struct pp_spawn){ 0 });
	want("a long one", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, (void *)w, 40, &n), 0);
	want("0 after what is known", n == sizeof(st) && w[0] == (uint32_t)pid && w[4] && !w[8] && !w[9] && w[10] == ~0u, 1);
	memset(w, 0xff, sizeof(w));
	want("short ids", pp_getids((void *)w, 8, &n) || n != sizeof(struct pp_ids) || w[0] != info.uid || w[1] != info.euid || w[2] != ~0u, 0);
	want("long ids", pp_getids((void *)w, 32, &n) || w[5] != info.egid || w[6] || w[7] || w[8] != ~0u, 0);
	want("a short uname", pp_uname((void *)w, 4, &n) || n != sizeof(struct pp_utsname) || w[1] != info.euid, 0);
	return done("status");
}

/* Its own CPU time and nice value, and the limits of the host. */
static int do_usage(int root)
{
	struct pp_rusage a, b;
	uint32_t n;
	uint64_t v = 0;
	int32_t nice = 99;
	__wasi_timestamp_t c;

	want("getrusage", pp_getrusage(PP_RUSAGE_SELF, &a, sizeof(a), &n), 0);
	volatile uint32_t x = 1;
	for (int64_t t = now_ms(); now_ms() - t < 200;)
		x = x * 1664525 + 1013904223;
	for (int i = 0; i < 50; i++)
		may_read("/etc/hostname");
	want("again", pp_getrusage(PP_RUSAGE_SELF, &b, sizeof(b), &n), 0);
	want("the computation", b.user - a.user > 20000000 && b.user - a.user < 5000000000, 1);
	want("the calls", b.system > a.system, 1);
	want("the clock", __wasi_clock_time_get(__WASI_CLOCKID_PROCESS_CPUTIME_ID, 1, &c), 0);
	want("is the same", c >= b.user && c - b.user < 1000000000, 1);

	const uint64_t expect[] = { 4096, 1 << 20, 65536, 35, 64, 128 };
	for (uint32_t i = 0; i < 6; i++)
		want("limit", pp_limit(i, &v) || v != expect[i], 0);

	const char *show[] = { "sh", "-c", "set -- $(cat /proc/$$/stat); exit ${19}", 0 };
	want("getpriority", pp_getpriority(PP_PRIO_PROCESS, 0, &nice) || nice, 0);
	want("setpriority", pp_setpriority(PP_PRIO_PROCESS, 0, 5), 0);
	want("it", pp_getpriority(PP_PRIO_PROCESS, info.pid, &nice) || nice != 5, 0);
	want("a child's", run(show, (struct pp_spawn){ 0 }, -1), 5);
	want("lower", pp_setpriority(PP_PRIO_PROCESS, 0, -30), root ? 0 : EACCES);
	want("cut to the end", pp_getpriority(PP_PRIO_PROCESS, 0, &nice) || nice != (root ? -20 : 5), 0);
	if (!root)
		want("another user's", pp_setpriority(PP_PRIO_PROCESS, 1, 10), EPERM);
	return done("usage");
}

/* The working directory, for this program's calls, its children, and exec. */
static int do_chdir(void)
{
	const char *pwd[] = { "pwd", 0 };
	char buf[4096];
	uint32_t n = 0;
	static char path[5000];

	want("getcwd", pp_getcwd(buf, sizeof(buf), &n) || strcmp(buf, cwd0) || n != strlen(cwd0) + 1, 0);
	want("chdir", pp_chdir("/usr"), 0);
	want("a relative one", pp_chdir("lib"), 0);
	want("getcwd", pp_getcwd(buf, sizeof(buf), &n) || strcmp(buf, "/usr/lib"), 0);
	want("without room", pp_getcwd(buf, 8, &n), ERANGE);
	want("the room it needs", n, 9);
	want("with just that", pp_getcwd(buf, 9, &n), 0);
	want("a child's", run(pwd, (struct pp_spawn){ 0 }, -1), 0);
	want("a child's relative one", run(pwd, (struct pp_spawn){ .cwd = "../bin" }, -1), 0);
	want("WASI's paths stay", may_read("etc/hostname") && may_read("/etc/hostname"), 1);
	want("the start's too", pp_start_cwd(buf, sizeof(buf), &n) || strcmp(buf, cwd0), 0);
	want("no such directory", pp_chdir("/nope"), ENOENT);
	want("an empty path", pp_chdir(""), ENOENT);
	want("a file", pp_chdir("/etc/hostname"), ENOTDIR);
	memset(path, 'x', sizeof(path) - 1);
	want("a path that is too long", pp_chdir(path), ENAMETOOLONG);
	int fd = open("/tmp/w", O_RDONLY | O_DIRECTORY), file = open("/etc/hostname", O_RDONLY);
	want("fchdir", pp_fchdir(fd), 0);
	want("it", pp_getcwd(buf, sizeof(buf), &n) || strcmp(buf, "/tmp/w"), 0);
	want("fchdir to a file", pp_fchdir(file), ENOTDIR);
	want("to none", pp_fchdir(99) | pp_fchdir(-1), EBADF);
	want("mkdir", mkdir("/tmp/w/gone", 0700) | pp_chdir("gone") | rmdir("/tmp/w/gone"), 0);
	want("one that was removed", pp_getcwd(buf, sizeof(buf), &n), ENOENT);
	want("back", pp_chdir("/usr/lib"), 0);
	if (done("chdir"))
		return 99;
	fflush(stdout);
	return exec_as("pwd", pwd, 0, 0, PP_SPAWN_SEARCH);
}

/* `ulimit`: what a child has of the limits, and what this program does itself. */
static int do_limits(int root)
{
	static const struct { uint32_t which; uint64_t soft, hard; } set[] = {
		{ PP_RLIMIT_CORE, 0, 512000 }, { PP_RLIMIT_CPU, 1000, 2000 }, { PP_RLIMIT_DATA, 1 << 28, 1 << 29 }, { PP_RLIMIT_FSIZE, 100 * 1024, 200 * 1024 },
		{ PP_RLIMIT_NOFILE, 64, 100 }, { PP_RLIMIT_STACK, 1 << 20, 1 << 21 }, { PP_RLIMIT_AS, 1 << 29, 1 << 30 } };
	const char *show[] = { "sh", "-c", "ulimit -Sc; ulimit -St; ulimit -Sd; ulimit -Sf; ulimit -Sn; ulimit -Ss; ulimit -Sv; ulimit -Hn; ulimit -Ht", 0 };
	uint64_t s = 0, h = 0;
	static char data[4096];

	for (int i = 0; i < 7; i++) {
		want("getrlimit", pp_getrlimit(set[i].which, &s, &h) || s > h, 0);
		want("setrlimit", pp_setrlimit(set[i].which, set[i].soft, set[i].hard), 0);
		want("it", pp_getrlimit(set[i].which, &s, &h) || s != set[i].soft || h != set[i].hard, 0);
		want("a raised hard one", pp_setrlimit(set[i].which, set[i].soft, set[i].hard + 1), root ? 0 : EPERM);
		want("... as it was", pp_getrlimit(set[i].which, &s, &h) || h != set[i].hard + root, 0);
		want("the first again", pp_setrlimit(set[i].which, set[i].soft, set[i].hard), 0);
	}
	want("a child's", run(show, (struct pp_spawn){ 0 }, -1), 0);
	want("no program", start((const char *[]){ "/nope", 0 }, (struct pp_spawn){ 0 }), -ENOENT);
	// This program goes on beyond a limit of descriptors and memory, but not of a file's size.
	int32_t fd;
	want("dup", pd_dup(0, 300, &fd), 0);
	want("ignore SIGXFSZ", pp_sigaction(SIGXFSZ, PP_SIG_IGN, 0), 0);
	int file = open("/tmp/limited", O_WRONLY | O_CREAT | O_TRUNC, 0600), k = 0;
	while (k < 100 && write(file, data, sizeof(data)) == sizeof(data))
		k++;
	want("a file of 100 KiB", k == 25 && errno == EFBIG, 1);
	unlink("/tmp/limited");
	if (root) {
		want("more than the system gave", pp_setrlimit(PP_RLIMIT_CORE, PP_RLIM_INFINITY, PP_RLIM_INFINITY) | pp_setrlimit(PP_RLIMIT_NOFILE, 80, 600000), 0);
		want("a WASI child, which needs more descriptors", run((const char *[]){ "/root/work/hello.wasm", 0 }, (struct pp_spawn){ 0 }, -1), 126);
		want("a child's", run((const char *[]){ "sh", "-c", "ulimit -Sn; ulimit -Hn", 0 }, (struct pp_spawn){ .flags = PP_SPAWN_SETUID, .uid = 65534 }, -1), 0);
	}
	// An exec that fails, for the file and for what is in it, leaves the program room for descriptors of the host's own.
	want("no program", exec_as("/nope", show, 0, 0, 0), ENOENT);
	want("one that is none", exec_as("/tmp/w/bin/kw-plain", show, 0, 0, 0), ENOEXEC);
	want("still there", pp_getrlimit(PP_RLIMIT_NOFILE, &s, &h) || s != (root ? 80 : 64), 0);
	if (done("limits"))
		return 99;
	fflush(stdout);
	return exec_as("sh", (const char *[]){ "sh", "-c", "ulimit -Sn; exit 4", 0 }, 0, 0, PP_SPAWN_SEARCH);
}

/* What wait() tells, and kill(). */
static int do_waits(void)
{
	const char *nap[] = { "sleep", "30", 0 }, *sh[] = { "sh", "-c", "exit 200", 0 };
	struct pp_status st = { -1, 9, 9 };
	int pid = start(nap, (struct pp_spawn){ .flags = PP_SPAWN_SETPGROUP });

	want("still running", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED | PP_WAIT_NOHANG, &st, sizeof(st), &(uint32_t){ 0 }), 0);
	want("nothing to tell", !st.pid && !st.state && !st.value, 1);
	want("stop it", pp_kill(pid, SIGSTOP), 0);
	want("wait for that", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED | PP_WAIT_STOPPED, &st, sizeof(st), &(uint32_t){ 0 }), 0);
	want("stopped", st.pid == pid && st.state == PP_STOPPED && st.value == SIGSTOP, 1);
	want("continue it", pp_kill(pid, SIGCONT), 0);
	want("wait for that", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED | PP_WAIT_CONTINUED, &st, sizeof(st), &(uint32_t){ 0 }), 0);
	want("continued", st.pid == pid && st.state == PP_CONTINUED && !st.value, 1);
	want("is it there", pp_kill(pid, 0), 0);
	want("kill its group", pp_kill(-pid, SIGKILL), 0);
	want("wait for the group", pp_wait(PP_P_PGID, pid, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }), 0);
	want("killed", st.pid == pid && st.state == PP_KILLED && st.value == SIGKILL, 1);
	want("no such process", pp_kill(pid, 0), ESRCH);
	want("not a child", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }), ECHILD);
	want("not a child, not waited for", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED | PP_WAIT_NOHANG, &st, sizeof(st), &(uint32_t){ 0 }), ECHILD);
	want("an exit code", reap(start(sh, (struct pp_spawn){ 0 })), 200);
	want("no such signal", pp_kill(info.pid, 65), EINVAL);
	want("nothing asked for", pp_wait(PP_P_ALL, 0, PP_WAIT_NOHANG, &st, sizeof(st), &(uint32_t){ 0 }), EINVAL);
	want("a flag that is none", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED | 32, &st, sizeof(st), &(uint32_t){ 0 }), EINVAL);
	// A child that never ran is no child, nor a caught signal.
	uint64_t got = 1;
	want("catch SIGCHLD", pp_sigaction(SIGCHLD, PP_SIG_CATCH, 0), 0);
	want("no program", start((const char *[]){ "/nope", 0 }, (struct pp_spawn){ 0 }), -ENOENT);
	want("nor a signal", pp_sigtake(PP_SIG_ALL, &got) || got, 0);
	return done("waits");
}

/* pipe, dup and dup2 beside WASI's calls. */
static int do_fds(void)
{
	int32_t p[2] = { -1, -1 }, d = -1, out = -1;
	char buf[8];
	__wasi_prestat_t pre;

	want("pipe", pd_pipe(p, 0), 0);
	want("two descriptors", p[0] > 3 && p[1] > 3 && p[0] != p[1], 1);
	want("dup", pd_dup(p[1], 0, &d), 0);
	want("another", d > 3 && d != p[1], 1);
	want("close", close(p[1]), 0);
	want("write", write(d, "ab", 2), 2);
	want("dup2", pd_dup2(d, 40), 0);
	want("onto itself", pd_dup2(40, 40), 0);
	want("close", close(d), 0);
	want("write", write(40, "cd", 2), 2);
	want("read", read(p[0], buf, 8) == 4 && !memcmp(buf, "abcd", 4), 1);
	// What was at the number is closed: the pipe's last writing end.
	want("onto an open one", pd_dup2(p[0], 40), 0);
	want("its end", read(p[0], buf, 8), 0);
	want("a closed one", pd_dup2(41, 42), EBADF);
	want("a closed one onto itself", pd_dup2(41, 41), EBADF);
	want("a closed one", pd_dup(41, 0, &d), EBADF);
	want("a negative number", pd_dup2(40, -1), EBADF);
	want("dup from a number on", pd_dup(40, 100, &d), 0);
	want("it", d, 100);
	want("again", pd_dup(40, 100, &d), 0);
	want("the next", d, 101);
	close(100);
	want("again", pd_dup(40, 99, &d), 0);
	want("the lowest free", d, 99);
	want("a negative minimum", pd_dup(40, -1, &d), EINVAL);
	want("one beyond all", pd_dup(40, 0x7fffffff, &d), EINVAL);
	close(99);
	close(101);
	want("a pipe that does not block", pd_pipe(p, PF_NONBLOCK), 0);
	want("empty", read(p[0], buf, 1) < 0 && errno == EAGAIN, 1);
	static char full[65536];
	want("filled", write(p[1], full, sizeof(full)), sizeof(full));
	want("full", write(p[1], full, sizeof(full)) < 0 && errno == EAGAIN, 1);
	// A child's descriptor in blocking mode, and so this program's.
	struct pp_action wait_for[] = { { PP_DUP2, 0, (uint32_t)p[0], 0, 0 }, { PP_BLOCKING, 0, 0, 0, 0 } };
	const char *count[] = { "sh", "-c", "[ $(wc -c) = 65537 ]", 0 };
	want("a failing spawn", start((const char *[]){ "/nope", 0 }, (struct pp_spawn){ .actions = wait_for, .n_actions = 2 }), -ENOENT);
	want("left it", (fcntl(p[0], F_GETFL) & O_NONBLOCK) != 0, 1);
	int reader = start(count, (struct pp_spawn){ .actions = wait_for, .n_actions = 2 });
	want("blocking", fcntl(p[0], F_GETFL) & O_NONBLOCK, 0);
	want("the other end is not", (fcntl(p[1], F_GETFL) & O_NONBLOCK) != 0, 1);
	poll(0, 0, 200);
	want("one more", write(p[1], "x", 1), 1);
	close(p[1]);
	want("the child read all", reap(reader), 0);
	wait_for[1].fd = 99;
	want("a closed one", start(count, (struct pp_spawn){ .actions = wait_for, .n_actions = 2 }), -EBADF);
	close(p[0]);
	// At 1 it is a child's stdout, without an action.
	const char *echo[] = { "echo", "by the child", 0 };
	want("pipe", pd_pipe(p, 0), 0);
	fflush(stdout);
	want("keep stdout", pd_dup(1, 0, &out), 0);
	want("replace it", pd_dup2(p[1], 1), 0);
	int pid = start(echo, (struct pp_spawn){ 0 });
	want("put it back", pd_dup2(out, 1), 0);
	want("the child", reap(pid), 0);
	close(p[1]);
	char line[32];
	ssize_t n = read(p[0], line, sizeof(line));
	fwrite(line, 1, n > 0 ? n : 0, stdout);
	// The host's own (from 512 on) are nobody's.
	int own = 0;
	for (int fd = 512; fd < 640; fd++) {
		want("dup of an fd that is not the program's", pd_dup(fd, 0, &d), EBADF);
		if (pd_dup2(p[0], fd))
			own++;
		else
			close(fd);
	}
	want("the host's own", own >= 3, 1);
	// The preopened directory is one like any other.
	want("a preopen", __wasi_fd_prestat_get(3, &pre), 0);
	want("replace it", pd_dup2(p[0], 3), 0);
	want("no preopen", __wasi_fd_prestat_get(3, &pre), EBADF);
	return done("fds");
}

static uint64_t take(uint64_t mask)
{
	uint64_t got = ~0ull;

	want("sigtake", pp_sigtake(mask, &got), 0);
	return got;
}
static uint64_t await_any(void)
{
	uint64_t got;

	while (!(got = take(PP_SIG_ALL)))
		;
	return got;
}

static int do_signal(const char *mode)
{
	const uint64_t usr1 = PP_SIGBIT(SIGUSR1);
	const char *nap[] = { "sleep", "30", 0 }, *t[] = { "true", 0 };
	int32_t p[2];
	char c;

	want("SIGKILL cannot be caught", pp_sigaction(SIGKILL, PP_SIG_CATCH, 0), EINVAL);
	want("nor SIGSEGV here", pp_sigaction(SIGSEGV, PP_SIG_CATCH, 0), EINVAL);
	want("nor is 3 anything to do", pp_sigaction(SIGUSR1, 3, 0), EINVAL);
	want("catch SIGUSR1", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0), 0);
	want("none yet", take(PP_SIG_ALL), 0);
	want("pipe", pd_pipe(p, 0), 0);
	printf("ready %d\n", info.pid);
	fflush(stdout);
	if (!strcmp(mode, "compute")) {
		// Seen at the poll point while it computes, with no other call.
		volatile uint32_t x = 1;
		uint64_t got;
		do
			for (int i = 0; i < 100000; i++)
				x = x * 1664525 + 1013904223;
		while (!(got = take(PP_SIG_ALL)));
		want("the signal", got, usr1);
	} else {
		int e = 0;
		if (!strcmp(mode, "read")) {
			e = read(p[0], &c, 1) < 0 ? errno : 0;
		} else if (!strcmp(mode, "sleep")) {
			// poll_oneoff with a clock alone (libc's nanosleep() reports its EINTR as ENOTSUP).
			e = poll(0, 0, 30000) < 0 ? errno : 0;
		} else if (!strcmp(mode, "wait")) {
			struct pp_status st;
			int pid = start(nap, (struct pp_spawn){ 0 });
			e = pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 });
			want("kill", pp_kill(pid, SIGKILL), 0);
			// Not taken yet: a call whose answer is there goes on, one that would wait does not.
			do
				want("wait", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED | PP_WAIT_NOHANG, &st, sizeof(st), &(uint32_t){ 0 }), 0);
			while (!fails && !st.pid);
			want("reaped", st.pid == pid && st.state == PP_KILLED && st.value == SIGKILL, 1);
		}
		want("the blocked call", e, EINTR);
		// One call only: those after it wait, as a library's that calls again does, and the signal can still be taken.
		int64_t t0 = now_ms();
		want("then a call waits", poll(0, 0, 200), 0);
		want("its time", now_ms() - t0 >= 195, 1);
		// Another signal, not taken either, ends another call.
		want("kill itself", pp_kill(info.pid, SIGUSR1), 0);
		want("the next call", read(p[0], &c, 1) < 0 && errno == EINTR, 1);
		want("and only that", poll(0, 0, 50), 0);
		// Those outside the mask stay, and are still found.
		want("another signal", take(~usr1), 0);
		want("the signal", take(usr1), usr1);
		// One left by the mask that ended no call yet ends the next.
		want("kill itself", pp_kill(info.pid, SIGUSR1), 0);
		want("another signal", take(~usr1), 0);
		want("the next call", read(p[0], &c, 1) < 0 && errno == EINTR, 1);
		want("the signal", take(PP_SIG_ALL), usr1);
		// Taken before any call would wait: none is ended.
		want("kill itself again", pp_kill(info.pid, SIGUSR1), 0);
		await_any();
		want("a call after it is taken", poll(0, 0, 50), 0);
	}
	want("taken once", take(PP_SIG_ALL), 0);
	// Its own signal; then ignored; a child's end; a write to a closed pipe.
	want("kill itself", pp_kill(info.pid, SIGUSR1), 0);
	want("its own signal", await_any(), usr1);
	want("ignore SIGUSR1", pp_sigaction(SIGUSR1, PP_SIG_IGN, 0), 0);
	want("kill itself, ignored", pp_kill(info.pid, SIGUSR1), 0);
	want("catch SIGCHLD", pp_sigaction(SIGCHLD, PP_SIG_CATCH, 0), 0);
	int pid = start(t, (struct pp_spawn){ 0 });
	want("SIGCHLD", await_any(), PP_SIGBIT(SIGCHLD));
	want("its child", reap(pid), 0);
	want("ignore SIGPIPE", pp_sigaction(SIGPIPE, PP_SIG_IGN, 0), 0);
	close(p[0]);
	want("EPIPE", write(p[1], "x", 1) < 0 && errno == EPIPE, 1);
	return done(mode);
}

/* A child that starts with SIGCHLD blocked (it runs the mode "reap"): its wait() ends all the same. */
static int do_blocked(void)
{
	const char *self[] = { "/root/work/posix.wasm", "reap", 0 };

	want("wait with SIGCHLD blocked", run(self, (struct pp_spawn){ .sigmask = PP_SIGBIT(SIGCHLD) }, -1), 0);
	return done("blocked");
}

/* poll_oneoff for longer than a poll()'s int of milliseconds: 50 ms more than 2^32 of them. */
static int do_longsleep(void)
{
	__wasi_subscription_t sub = { .u = { .tag = __WASI_EVENTTYPE_CLOCK } };
	__wasi_event_t ev;
	__wasi_size_t n;
	const char *sh[] = { "sh", "-c", "sleep 0.4; kill -USR1 $PPID", 0 };

	sub.u.u.clock.id = __WASI_CLOCKID_MONOTONIC;
	sub.u.u.clock.timeout = ((1ull << 32) + 50) * 1000000;
	want("catch SIGUSR1", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0), 0);
	start(sh, (struct pp_spawn){ 0 });
	want("a sleep of 49 days", __wasi_poll_oneoff(&sub, &ev, 1, &n), EINTR);
	want("the signal", take(PP_SIG_ALL), PP_SIGBIT(SIGUSR1));
	return done("longsleep");
}

static int readable(int fd, int ms)
{
	struct pollfd p = { .fd = fd, .events = POLLIN };
	int r = poll(&p, 1, ms);

	return r < 0 ? -errno : r && (p.revents & POLLIN);
}

/* pp_sigfd(): readable while a caught signal is not taken. */
static int do_sigfd(void)
{
	const char *sh[] = { "sh", "-c", "sleep 0.3; kill -USR1 $PPID", 0 };
	const uint64_t one = PP_SIGBIT(SIGUSR1), two = PP_SIGBIT(SIGUSR2);
	int32_t fd = -1, fd2 = -1, p[2];

	want("catch", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0) | pp_sigaction(SIGUSR2, PP_SIG_CATCH, 0), 0);
	// One that came before the descriptor.
	want("kill itself", pp_kill(info.pid, SIGUSR1), 0);
	want("sigfd", pp_sigfd(&fd), 0);
	want("a descriptor", fd > 3 && fd < 512, 1);
	want("readable from the start", readable(fd, 0), 1);
	want("take it", take(PP_SIG_ALL), one);
	want("not readable", readable(fd, 0), 0);
	// It ends a poll() as an event, not with EINTR, and stays until the signal is taken.
	int pid = start(sh, (struct pp_spawn){ 0 });
	want("poll", readable(fd, 10000), 1);
	want("still readable", readable(fd, 0), 1);
	want("the signal", take(PP_SIG_ALL), one);
	want("the child", reap(pid), 0);
	// Taken by mask: readable while one is left.
	want("kill itself", pp_kill(info.pid, SIGUSR1) | pp_kill(info.pid, SIGUSR2), 0);
	want("take one", take(one), one);
	want("one is left", readable(fd, 0), 1);
	want("not the one taken", take(one), 0);
	want("take the other", take(two), two);
	want("none left", readable(fd, 0), 0);
	want("no EINTR after", poll(0, 0, 50), 0);
	// Ignored before it was taken.
	want("kill itself", pp_kill(info.pid, SIGUSR2), 0);
	want("ignore it", pp_sigaction(SIGUSR2, PP_SIG_IGN, 0), 0);
	want("not readable", readable(fd, 0), 0);
	// Closed: its number is another file's, which signals do not touch; a second descriptor goes on.
	want("another", pp_sigfd(&fd2), 0);
	want("its number", fd2 > 3 && fd2 != fd, 1);
	want("close", close(fd), 0);
	want("pipe", pd_pipe(p, 0), 0);
	want("the number again", p[0], fd);
	want("kill itself", pp_kill(info.pid, SIGUSR1), 0);
	want("the other file", readable(fd, 0), 0);
	want("the second", readable(fd2, 0), 1);
	want("the signal", take(PP_SIG_ALL), one);
	want("close", close(fd2), 0);
	want("kill itself", pp_kill(info.pid, SIGUSR1), 0);
	want("with none open", take(PP_SIG_ALL), one);
	return done("sigfd");
}

static struct pp_siginfo si;
static int sigwait_for(uint64_t mask, uint64_t ns)
{
	uint32_t n = 0;
	int e = pp_sigwait(mask, ns, &si, sizeof(si), &n);

	want("known with success only", n, e ? 0 : sizeof(si));
	return e;
}
static int is(uint32_t signal, uint32_t code, int32_t pid, uint32_t uid, int32_t value)
{
	int ok = si.signal == signal && si.code == code && si.pid == pid && si.uid == uid && si.value == value;

	if (!ok)
		printf("signal %u, code %u, pid %d, uid %u, value %d\n", si.signal, si.code, si.pid, si.uid, si.value);
	return ok;
}

/* pp_sigqueue() and pp_sigwait(): who sent a signal, its number, the order, waits. */
static int do_queue(void)
{
	const uint64_t usr1 = PP_SIGBIT(SIGUSR1), usr2 = PP_SIGBIT(SIGUSR2), ms = 1000000;
	const int me = info.pid, rt = 40;
	const uint32_t uid = info.uid;
	uint64_t max = 0, old;
	int32_t fd = -1;
	int64_t t0;

	for (int sig = rt; sig <= 41; sig++)
		want("catch", pp_sigaction(sig, PP_SIG_CATCH, 0), 0);
	want("catch", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0) | pp_sigaction(SIGUSR2, PP_SIG_CATCH, 0), 0);
	want("none", sigwait_for(PP_SIG_ALL, 0), ETIMEDOUT);
	t0 = now_ms();
	want("none in time", sigwait_for(PP_SIG_ALL, 100 * ms), ETIMEDOUT);
	want("its time", now_ms() - t0 >= 99, 1);
	want("ask only", pp_sigqueue(me, 0, 1), 0);
	want("nothing sent", sigwait_for(PP_SIG_ALL, 0), ETIMEDOUT);
	// By kill(), by sigqueue(), and by a child, which is another process.
	want("kill", pp_kill(me, SIGUSR1), 0);
	want("one", sigwait_for(usr1, POSIX_FOREVER) || !is(SIGUSR1, PP_SI_USER, me, uid, 0), 0);
	want("sigqueue", pp_sigqueue(me, SIGUSR1, -77), 0);
	want("one", sigwait_for(usr1, 5000 * ms) || !is(SIGUSR1, PP_SI_QUEUE, me, uid, -77), 0);
	want("taken", take(PP_SIG_ALL), 0);
	int pid = start((const char *[]){ "sh", "-c", "sleep 0.3; kill -USR2 $PPID; sleep 0.2; kill -USR1 $PPID", 0 }, (struct pp_spawn){ 0 });
	want("one outside of the mask ends the wait", sigwait_for(usr1, 10000 * ms), EINTR);
	want("only one", sigwait_for(usr1, 10000 * ms) || !is(SIGUSR1, PP_SI_USER, pid, uid, 0), 0);
	want("it stayed", sigwait_for(PP_SIG_ALL, 0) || !is(SIGUSR2, PP_SI_USER, pid, uid, 0), 0);
	want("the child", reap(pid), 0);
	want("no call is ended by those taken", poll(0, 0, 50), 0);
	// Real-time ones are queued, each with its number; the lower signal comes first. One of the others is kept once.
	want("sigfd", pp_sigfd(&fd), 0);
	want("sigqueue", pp_sigqueue(me, rt + 1, 100), 0);
	for (int i = 0; i < 5; i++)
		want("sigqueue", pp_sigqueue(me, rt, i) | pp_sigqueue(me, SIGUSR2, i), 0);
	want("the first of them", sigwait_for(usr2, 0) || !is(SIGUSR2, PP_SI_QUEUE, me, uid, 0), 0);
	want("no more", sigwait_for(usr2, 0), ETIMEDOUT);
	for (int i = 0; i < 3; i++)
		want("in order", sigwait_for(PP_SIG_ALL, 0) || !is(rt, PP_SI_QUEUE, me, uid, i), 0);
	want("some are left", readable(fd, 0), 1);
	want("taken all at once", take(PP_SIGBIT(rt)), PP_SIGBIT(rt));
	want("no more of it", sigwait_for(PP_SIGBIT(rt), 0), ETIMEDOUT);
	want("the other", sigwait_for(PP_SIG_ALL, 0) || !is(rt + 1, PP_SI_QUEUE, me, uid, 100), 0);
	want("none left", readable(fd, 0), 0);
	// More than there is room for, and room again.
	want("limit", pp_limit(PP_LIMIT_SIGQUEUE, &max), 0);
	for (uint64_t i = 0; i < max + 50; i++)
		want("sigqueue", pp_sigqueue(me, rt, i), 0);
	want("a standard one has room", pp_kill(me, SIGUSR1) || sigwait_for(usr1, 0) || !is(SIGUSR1, PP_SI_USER, me, uid, 0), 0);
	want("so has the first of a number", pp_sigqueue(me, rt + 1, 7) || sigwait_for(PP_SIGBIT(rt + 1), 0) || !is(rt + 1, PP_SI_QUEUE, me, uid, 7), 0);
	uint64_t got = 0;
	while (!sigwait_for(PP_SIGBIT(rt), 0)) {
		want("in order", si.value, got);
		got++;
	}
	want("as many as the host said", got >= max && got <= max + 1, 1);
	want("one more", pp_sigqueue(me, rt, 9) || sigwait_for(PP_SIG_ALL, 0) || !is(rt, PP_SI_QUEUE, me, uid, 9), 0);
	// Held back while blocked, and by the system then. Ignored: gone.
	want("block", pp_sigmask(PP_SIG_BLOCK, PP_SIGBIT(rt), &old), 0);
	want("sigqueue", pp_sigqueue(me, rt, 1) | pp_sigqueue(me, rt, 2), 0);
	want("blocked", sigwait_for(PP_SIG_ALL, 20 * ms), ETIMEDOUT);
	want("unblock", pp_sigmask(PP_SIG_SETMASK, old, &old), 0);
	want("both", sigwait_for(PP_SIG_ALL, 0) || si.value != 1 || sigwait_for(PP_SIG_ALL, 0) || si.value != 2, 0);
	want("sigqueue", pp_sigqueue(me, rt, 1) | pp_sigaction(rt, PP_SIG_IGN, 0) | pp_sigaction(rt, PP_SIG_CATCH, 0), 0);
	want("ignored", sigwait_for(PP_SIG_ALL, 0), ETIMEDOUT);
	// A child's end.
	want("catch SIGCHLD", pp_sigaction(SIGCHLD, PP_SIG_CATCH, 0), 0);
	pid = start((const char *[]){ "true", 0 }, (struct pp_spawn){ 0 });
	want("its end", sigwait_for(PP_SIGBIT(SIGCHLD), 10000 * ms) || !is(SIGCHLD, PP_SI_CHILD, pid, uid, 0), 0);
	want("the child", reap(pid), 0);
	// Of an older program, and a newer one.
	uint32_t w[12], n;
	memset(w, 0xff, sizeof(w));
	want("a short one", pp_kill(me, SIGUSR1) || pp_sigwait(PP_SIG_ALL, 0, (void *)w, 4, &n) || n != sizeof(si) || w[0] != SIGUSR1 || w[1] != ~0u, 0);
	want("a long one", pp_kill(me, SIGUSR1) || pp_sigwait(PP_SIG_ALL, 0, (void *)w, 44, &n) || w[2] != (uint32_t)me || w[5] || w[6] || w[7] != ~0u || w[8] || w[9] || w[10] || w[11] != ~0u, 0);
	// None is lost beside others that sigtake finds.
	want("two", pp_kill(me, SIGUSR1) | pp_kill(me, SIGUSR2) | sigwait_for(usr1, 0), 0);
	want("the other", take(PP_SIG_ALL), usr2);
	return done("queue");
}

/* Signals that come of a call, not of a process: PP_SI_OTHER, but the same ones from pp_kill() are not. */
static int do_raised(void)
{
	const uint64_t xfsz = PP_SIGBIT(SIGXFSZ), pip = PP_SIGBIT(SIGPIPE), both = xfsz | pip;
	static char data[4096];
	uint64_t old;
	int32_t p[2];
	int f = open("/tmp/w/raised", O_WRONLY | O_CREAT | O_TRUNC, 0600);

	want("catch", pp_sigaction(SIGXFSZ, PP_SIG_CATCH, 0) | pp_sigaction(SIGPIPE, PP_SIG_CATCH, 0), 0);
	want("limit", pp_setrlimit(PP_RLIMIT_FSIZE, sizeof(data), PP_RLIM_INFINITY), 0);
	want("pipe", pd_pipe(p, 0) || close(p[0]), 0);
	for (int blocked = 0; blocked < 2; blocked++) {
		want("up to the limit", pwrite(f, data, sizeof(data), 0), sizeof(data));
		want("block", blocked ? pp_sigmask(PP_SIG_BLOCK, both, &old) : 0, 0);
		want("a write beyond it", pwrite(f, data, 1, sizeof(data)) < 0 && errno == EFBIG, 1);
		want("... blocked", blocked ? sigwait_for(both, 0) : ETIMEDOUT, ETIMEDOUT);
		want("unblock", blocked ? pp_sigmask(PP_SIG_UNBLOCK, both, &old) : 0, 0);
		want("SIGXFSZ", sigwait_for(both, 0) || !is(SIGXFSZ, PP_SI_OTHER, 0, 0, 0), 0);
		want("ftruncate", ftruncate(f, 2 * sizeof(data)) < 0 && errno == EFBIG, 1);
		want("SIGXFSZ", sigwait_for(both, 0) || !is(SIGXFSZ, PP_SI_OTHER, 0, 0, 0), 0);
		want("block", blocked ? pp_sigmask(PP_SIG_BLOCK, both, &old) : 0, 0);
		want("a write that nobody reads", write(p[1], data, 1) < 0 && errno == EPIPE, 1);
		want("unblock", blocked ? pp_sigmask(PP_SIG_UNBLOCK, both, &old) : 0, 0);
		want("SIGPIPE", sigwait_for(both, 0) || !is(SIGPIPE, PP_SI_OTHER, 0, 0, 0), 0);
		want("block", blocked ? pp_sigmask(PP_SIG_BLOCK, both, &old) : 0, 0);
		want("its own", pp_kill(info.pid, SIGXFSZ) | pp_kill(info.pid, SIGPIPE), 0);
		want("unblock", blocked ? pp_sigmask(PP_SIG_UNBLOCK, both, &old) : 0, 0);
		want("SIGPIPE from itself", sigwait_for(both, 0) || !is(SIGPIPE, PP_SI_USER, info.pid, info.uid, 0), 0);
		want("SIGXFSZ from itself", sigwait_for(both, 0) || !is(SIGXFSZ, PP_SI_USER, info.pid, info.uid, 0), 0);
	}
	want("no more", sigwait_for(PP_SIG_ALL, 0), ETIMEDOUT);
	want("unlink", unlink("/tmp/w/raised"), 0);
	return done("raised");
}

/* pp_alarm(): SIGALRM, once and again and again, what is left, and through an exec. */
static int do_alarm(const char *mode)
{
	const uint64_t alrm = PP_SIGBIT(SIGALRM), ms = 1000000, s = 1000 * ms;
	uint64_t old[2] = { 9, 9 };
	int64_t t0 = now_ms();

	if (!strcmp(mode, "exec")) {
		// Not caught: it ends the new program.
		want("alarm", pp_alarm(300 * ms, 0, old), 0);
		return fails ? 99 : exec_as("sleep", (const char *[]){ "sleep", "10", 0 }, 0, 0, PP_SPAWN_SEARCH);
	}
	want("none", pp_alarm(PP_ALARM_KEEP, 0, old) || old[0] || old[1], 0);
	want("catch", pp_sigaction(SIGALRM, PP_SIG_CATCH, 0), 0);
	want("alarm", pp_alarm(200 * ms, 0, old) || old[0] || old[1], 0);
	want("it ends a call", poll(0, 0, 10000) < 0 ? errno : 0, EINTR);
	want("its time", now_ms() - t0 >= 199 && now_ms() - t0 < 5000, 1);
	want("whose", sigwait_for(alrm, 0) || !is(SIGALRM, PP_SI_TIMER, 0, 0, 0), 0);
	want("once", sigwait_for(alrm, 100 * ms), ETIMEDOUT);
	want("a long one", pp_alarm(100 * s, 3 * s, old) || old[0], 0);
	want("as it is", pp_alarm(PP_ALARM_KEEP, 5, old), 0);
	want("what is left", old[0] > 90 * s && old[0] <= 100 * s && old[1] == 3 * s, 1);
	want("a child has none", run((const char *[]){ "/root/work/posix.wasm", "alarm", "none", 0 }, (struct pp_spawn){ 0 }, -1), 0);
	want("an interval", pp_alarm(1, 50 * ms, old) || old[0] <= 90 * s || old[1] != 3 * s, 0);
	for (int i = 0; i < 4; i++)
		want("each", sigwait_for(alrm, 10 * s) || si.code != PP_SI_TIMER, 0);
	want("stop", pp_alarm(0, 7, old) || old[1] != 50 * ms, 0);
	take(alrm);
	want("stopped", sigwait_for(alrm, 120 * ms), ETIMEDOUT);
	want("none", pp_alarm(PP_ALARM_KEEP, 0, old) || old[0], 0);
	return done("alarm");
}

/* Run `id` as others: as root, which may, or as a user who may not. */
static int do_ids(int root)
{
	const char *id[] = { "sh", "-c", "echo $(id -u) $(id -g) $(id -G)", 0 };
	const uint32_t all = PP_SPAWN_SETUID | PP_SPAWN_SETGID | PP_SPAWN_SETGROUPS, groups[] = { 100, 200 };
	struct pp_spawn sp = { .flags = all, .uid = 1000, .gid = 1001, .groups = groups, .n_groups = 2 };

	if (root) {
		want("uid, gid, groups", reap(start(id, sp)), 0);
		sp.n_groups = 0;
		want("no groups", reap(start(id, sp)), 0);
		sp.flags = PP_SPAWN_SETGID;
		want("a gid alone", reap(start(id, sp)), 0);
		// The ids are the new user's before the exec, and the actions this program's: a file of root's, open for the child.
		const char *sh[] = { "sh", "-c", "wc -l <&5 | grep -q '[1-9]' && ! cat /etc/shadow 2>/dev/null && echo as nobody", 0 };
		struct pp_action act = { PP_OPEN, 5, PF_READ, 0, "/etc/shadow" };
		want("a file opened before", reap(start(sh, (struct pp_spawn){ .flags = all, .uid = 65534, .gid = 65534, .actions = &act, .n_actions = 1 })), 0);
		const char *priv[] = { "/tmp/w/rootonly", 0 };
		want("a program that only root may run", start(priv, (struct pp_spawn){ .flags = PP_SPAWN_SETUID, .uid = 65534 }), -EACCES);
		want("uid -1", start(id, (struct pp_spawn){ .flags = PP_SPAWN_SETUID, .uid = -1 }), -EINVAL);
		sp.flags = PP_SPAWN_SETGROUPS;
		sp.n_groups = 65537;
		want("too many groups", start(id, sp), -EINVAL);
		sp.n_groups = 1000;
		sp.groups = (const uint32_t *)0xfffffff0u;
		want("groups outside the memory", start(id, sp), -EFAULT);
	} else {
		sp.flags = PP_SPAWN_SETUID;
		sp.uid = 0;
		want("root", start(id, sp), -EPERM);
		sp.uid = 1000;
		want("another user", start(id, sp), -EPERM);
		sp.flags = PP_SPAWN_SETGID;
		sp.gid = 0;
		want("root's group", start(id, sp), -EPERM);
		sp.flags = PP_SPAWN_SETGROUPS;
		want("groups", start(id, sp), -EPERM);
		sp.flags = PP_SPAWN_SETUID;
		sp.uid = info.uid;
		want("its own uid", reap(start(id, sp)), 0);
		want("root's process", pp_kill(1, 0), EPERM);
	}
	want("and left no child", reap(-1), -ECHILD);
	return done("ids");
}

/* This program's own session and process group. It must not lead a group at its start. */
static int do_session(void)
{
	const char *nap[] = { "sleep", "30", 0 };
	int32_t group = -1, sid = -1, v = -1;

	want("its group", pp_getpgid(0, &group), 0);
	want("by its pid", pp_getpgid(info.pid, &v), 0);
	want("the same", v, group);
	want("its session", pp_getsid(0, &sid), 0);
	want("both another process's", group > 0 && group != (int)info.pid && sid != (int)info.pid, 1);
	want("the parent's session", pp_getsid(info.ppid, &v), 0);
	want("the same", v, sid);
	int pid = start(nap, (struct pp_spawn){ 0 });
	want("a child's group", pp_getpgid(pid, &v), 0);
	want("inherited", v, group);
	want("a child that runs its program", pp_setpgid(pid, 0), EACCES);
	want("kill", pp_kill(pid, SIGKILL), 0);
	want("the child", reap(pid), 1000 + SIGKILL);
	want("a group of its own", pp_setpgid(0, 0), 0);
	want("it", pp_getpgid(0, &v), 0);
	want("is its pid", v, info.pid);
	want("a session for a group's leader", pp_setsid(&v), EPERM);
	want("back to the first", pp_setpgid(info.pid, group), 0);
	want("a negative group", pp_setpgid(0, -1), EINVAL);
	want("no such process", pp_getpgid(pid, &v), ESRCH);
	want("nor its session", pp_getsid(pid, &v), ESRCH);
	want("nor can it be moved", pp_setpgid(pid, 0), ESRCH);
	// Not done for a bad pointer: the next one still can.
	want("a NULL setsid", pp_setsid((int32_t *)0), EFAULT);
	want("a session", pp_setsid(&v), 0);
	want("is its pid", v, info.pid);
	want("getsid", pp_getsid(0, &v), 0);
	want("is its pid", v, info.pid);
	want("getpgid", pp_getpgid(0, &v), 0);
	want("is its pid", v, info.pid);
	return done("session");
}

/* Has the supplementary groups in argv, in any order. */
static int do_groups(int n, char **ids)
{
	uint32_t got[8], count = 99;
	const uint32_t none = 0xdeadbeef;

	for (int i = 0; i < 8; i++)
		got[i] = none;
	if (n) {
		want("no room", pp_getgroups(0, 0, &count), ERANGE);
		want("how many", count, n);
		count = 99;
		want("too little room", pp_getgroups(got, n - 1, &count), ERANGE);
		want("how many", count, n);
		want("not written", got[0], none);
		want("outside the memory", pp_getgroups((uint32_t *)0xfffffffcu, 8, &count), EFAULT);
		want("partly", pp_getgroups(got, ~0u, &count), EFAULT);
	}
	count = 99;
	want("getgroups", pp_getgroups(n ? got : 0, n, &count), 0);
	want("how many", count, n);
	want("more room", pp_getgroups(got, 8, &count), 0);
	want("how many", count, n);
	want("no more written", got[n], none);
	for (int i = 0; i < n; i++) {
		int found = 0;
		for (int j = 0; j < n; j++)
			found += got[j] == (uint32_t)atoi(ids[i]);
		want(ids[i], found, 1);
	}
	want("no count", pp_getgroups(got, 8, (uint32_t *)0), EFAULT);
	return done("groups");
}

static int do_uname(void)
{
	static struct pp_utsname u;

	memset(&u, 0xff, sizeof(u));
	want("a NULL uname", pp_uname((struct pp_utsname *)0, sizeof(u), &(uint32_t){ 0 }), EFAULT);
	want("uname", pp_uname(&u, sizeof(u), &(uint32_t){ 0 }), 0);
	want("0 after a field", u.sysname[255] || u.nodename[255] || u.release[255] || u.version[255] || u.machine[255], 0);
	printf("%s %s %s %s %s\n", u.sysname, u.nodename, u.release, u.version, u.machine);
	return fails;
}

/* The $PATH of `envp`, for spawn and exec: kw-tool is in /tmp/w/bin alone. */
static int do_search(void)
{
	const char *tool[] = { "kw-tool", 0 }, *t[] = { "true", 0 };
	const char *path[] = { "A=1", "PATH=/nope:/etc/hostname:/tmp/w/bin", 0 }, *nopath[] = { "PATHS=/nope", 0 }, *empty[] = { "PATH=/nope:", 0 }, *noexec[] = { "PATH=/etc:/nope", 0 };
	int32_t pid;
	struct pp_spawn sp = { .path = "kw-tool", .argv = tool, .envp = path, .flags = PP_SPAWN_SEARCH };

	want("this program's $PATH", pp_spawn(&sp, sizeof(struct pp_spawn), &pid), ENOENT);
	want("the child's", run(tool, (struct pp_spawn){ .envp = path, .flags = PP_SPAWN_SEARCH_ENV }, -1), 9);
	sp.flags = PP_SPAWN_SEARCH_ENV;
	want("that flag alone", pp_spawn(&sp, sizeof(struct pp_spawn), &pid), 0);
	want("it ran", reap(pid), 9);
	sp.path = "/kw-tool";
	want("a path with a slash", pp_spawn(&sp, sizeof(struct pp_spawn), &pid), ENOENT);
	want("not in the child's", run(t, (struct pp_spawn){ .envp = path, .flags = PP_SPAWN_SEARCH_ENV }, -1), -ENOENT);
	want("none there: the default path", run(t, (struct pp_spawn){ .envp = nopath, .flags = PP_SPAWN_SEARCH_ENV }, -1), 0);
	want("not this program's", run((const char *[]){ "kw-mine", 0 }, (struct pp_spawn){ .envp = nopath, .flags = PP_SPAWN_SEARCH_ENV }, -1), -ENOENT);
	want("which has it", run((const char *[]){ "kw-mine", 0 }, (struct pp_spawn){ 0 }, -1), 9);
	want("and no envp is its environment", run((const char *[]){ "kw-mine", 0 }, (struct pp_spawn){ .flags = PP_SPAWN_SEARCH_ENV }, -1), 9);
	// A script without #!: the shell runs it, where a search was asked for.
	const char *plain[] = { "kw-plain", "one", "two words", 0 };
	want("a script without #!", run(plain, (struct pp_spawn){ .envp = path, .flags = PP_SPAWN_SEARCH_ENV }, -1), 5);
	sp = (struct pp_spawn){ .path = "/tmp/w/bin/kw-plain", .argv = plain, .flags = PP_SPAWN_SEARCH };
	want("by its path", pp_spawn(&sp, sizeof(struct pp_spawn), &pid), 0);
	want("it ran", reap(pid), 5);
	sp.argv = plain + 3;
	want("without any argument", pp_spawn(&sp, sizeof(struct pp_spawn), &pid), 0);
	want("it ran", reap(pid), 5);
	sp.flags = 0;
	want("... without a search", pp_spawn(&sp, sizeof(struct pp_spawn), &pid), ENOEXEC);
	want("... nor by exec", exec_as("/tmp/w/bin/kw-plain", plain, 0, 0, 0), ENOEXEC);
	want("no envp: this program's", run(t, (struct pp_spawn){ .flags = PP_SPAWN_SEARCH_ENV }, -1), 0);
	want("an empty element: the cwd", run(tool, (struct pp_spawn){ .envp = empty, .cwd = "/tmp/w/bin", .flags = PP_SPAWN_SEARCH_ENV }, -1), 9);
	const char *host[] = { "hostname", 0 };
	want("one that may not run", run(host, (struct pp_spawn){ .envp = noexec, .flags = PP_SPAWN_SEARCH_ENV }, -1), -EACCES);
	want("and with a uid", run(tool, (struct pp_spawn){ .envp = path, .flags = PP_SPAWN_SEARCH_ENV | PP_SPAWN_SETUID, .uid = 65534 }, -1), 9);
	// Last: the exec.
	want("exec, this program's", exec_as("kw-tool", tool, path, 0, PP_SPAWN_SEARCH), ENOENT);
	want("exec, without a flag", exec_as("kw-tool", tool, path, 0, 0), ENOENT);
	if (done("search"))
		return 1;
	fflush(stdout);
	return exec_as("kw-tool", tool, path, 0, PP_SPAWN_SEARCH_ENV);
}

/* Execs that fail, and the program goes on as it was. */
static int do_noexec(void)
{
	const char *t[] = { "true", 0 }, *pwd[] = { "pwd", 0 }, *const *beyond = (const char *const *)0x7ffffff0;
	static char big[1 << 20];

	want("no such program", exec_as("/nope", t, 0, 0, 0), ENOENT);
	want("nor in $PATH", exec_as("no-such-program", t, 0, 0, PP_SPAWN_SEARCH), ENOENT);
	want("not a program", exec_as("/etc/hostname", t, 0, 0, 0), EACCES);
	want("a directory", exec_as("/etc", t, 0, 0, 0), EACCES);
	want("no such cwd", exec_as("true", t, 0, "/nope", PP_SPAWN_SEARCH), ENOENT);
	want("nor in the cwd", exec_as("./nope", t, 0, "/etc", 0), ENOENT);
	want("the cwd is what it was", run(pwd, (struct pp_spawn){ 0 }, -1), 0);
	want("a flag that is none", exec_as("true", t, 0, 0, 4096) & exec_as("true", t, 0, 0, 1u << 31), EINVAL);
	want("a session", exec_as("true", t, 0, 0, PP_SPAWN_SETSID), EINVAL);
	want("a process group", exec_as("true", t, 0, 0, PP_SPAWN_SETPGROUP), EINVAL);
	want("a controlling terminal", exec_as("true", t, 0, 0, PP_SPAWN_SETCTTY), EINVAL);
	want("... and its session", exec_as("true", t, 0, 0, PP_SPAWN_SETCTTY | PP_SPAWN_SETSID), EINVAL);
	want("the foreground", exec_as("true", t, 0, 0, PP_SPAWN_FOREGROUND), EINVAL);
	want("a NULL path", exec_as(0, t, 0, 0, 0), EFAULT);
	want("an argv outside the memory", exec_as("true", beyond, 0, 0, PP_SPAWN_SEARCH), EFAULT);
	want("an envp outside the memory", exec_as("true", t, beyond, 0, PP_SPAWN_SEARCH), EFAULT);
	want("a cwd outside the memory", exec_as("true", t, 0, (const char *)beyond, PP_SPAWN_SEARCH), EFAULT);
	memset(big, 'x', sizeof(big) - 1);
	t[0] = big;
	want("arguments of 1 MiB", exec_as("true", t, 0, 0, PP_SPAWN_SEARCH), E2BIG);
	// Its signals, descriptors and children are as before.
	int32_t p[2], q[2];
	char c = 0;
	struct pp_ids ids, now;
	want("ids", pp_getids(&ids, sizeof(ids), &(uint32_t){ 0 }), 0);
	want("a pipe", pd_pipe(q, PF_NONBLOCK), 0);
	want("ignore SIGUSR2", pp_sigaction(SIGUSR2, PP_SIG_IGN, 0), 0);
	struct pp_action acts[] = { { PP_DUP2, 1, (uint32_t)q[1], 0, 0 }, { PP_BLOCKING, (uint32_t)q[0], 0, 0, 0 }, { PP_CLOSE, 0, 0, 0, 0 }, { PP_OPEN, 60, PF_READ, 0, "hostname" }, { PP_CLOSE, 3, 0, 0, 0 } };
	const uint32_t group = 7;
	want("one with everything", pp_exec(&(struct pp_spawn){ .path = "/nope", .argv = t + 1, .cwd = "/etc", .actions = acts, .n_actions = 5, .sigmask = PP_SIG_ALL, .sigdefault = PP_SIG_ALL,
		.flags = PP_SPAWN_SETUID | PP_SPAWN_SETGID | PP_SPAWN_SETGROUPS | PP_SPAWN_SETUMASK, .uid = 1000, .gid = 1000, .groups = &group, .n_groups = 1, .umask = 077 }, sizeof(struct pp_spawn)), ENOENT);
	want("a later action", pp_exec(&(struct pp_spawn){ .path = "true", .argv = t + 1, .cwd = "/", .actions = acts, .n_actions = 5, .flags = PP_SPAWN_SEARCH }, sizeof(struct pp_spawn)), ENOENT);
	want("ids", pp_getids(&now, sizeof(now), &(uint32_t){ 0 }), 0);
	want("the same", memcmp(&ids, &now, sizeof(ids)), 0);
	want("not blocking", (fcntl(q[0], F_GETFL) & O_NONBLOCK) != 0, 1);
	want("not open", fcntl(60, F_GETFL) < 0 && errno == EBADF, 1);
	want("open", fcntl(0, F_GETFL) >= 0, 1);
	want("the preopen", info.preopen == 3 && may_read("/etc/hostname"), 1);
	want("ignored", pp_kill(info.pid, SIGUSR2), 0);
	want("umask and cwd", run((const char *[]){ "sh", "-c", "pwd; umask; ! id -G | grep -w 7", 0 }, (struct pp_spawn){ 0 }, -1), 0);
	want("nothing in the pipe", read(q[0], &c, 1) < 0 && errno == EAGAIN, 1);
	want("catch SIGUSR1", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0), 0);
	want("pipe", pd_pipe(p, 0), 0);
	want("again", exec_as("/nope", t + 1, 0, 0, 0), ENOENT);
	want("kill itself", pp_kill(info.pid, SIGUSR1), 0);
	want("caught", await_any(), PP_SIGBIT(SIGUSR1));
	want("the pipe", write(p[1], "x", 1) == 1 && read(p[0], &c, 1) == 1 && c == 'x', 1);
	want("a child", run((const char *[]){ "sh", "-c", "exit 4", 0 }, (struct pp_spawn){ 0 }, -1), 4);
	return done("noexec");
}

/* Becomes argv ($PATH, or `cwd`), with things of its own that the new program must not have. */
static int do_exec(char **argv, const char *cwd)
{
	int32_t p[2], fd = open("/etc/hostname", O_RDONLY), in[2];

	want("a file", fd > 3, 1);
	want("pipe", pd_pipe(p, 0), 0);
	want("dup2", pd_dup2(p[1], 30), 0);
	// Its stdin, put there.
	want("pipe", pd_pipe(in, 0), 0);
	want("write", write(in[1], "by exec\n", 8), 8);
	want("dup2", pd_dup2(in[0], 0), 0);
	want("signals", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0) | pp_sigaction(SIGCHLD, PP_SIG_CATCH, 0) | pp_sigaction(SIGUSR2, PP_SIG_IGN, 0), 0);
	if (fails)
		return 99;
	printf("pid %u\n", info.pid);
	fflush(stdout);
	want("exec", exec_as(argv[0], (const char *const *)argv, 0, cwd, PP_SPAWN_SEARCH), 0);
	return 99;
}

/* What another process sees of a program that execs: its parent waits for the pid it started. */
static int do_execchild(void)
{
	const char *self[] = { "/root/work/posix.wasm", "exec", "/root/work/hello.wasm", "one", 0 };
	const char *grep[] = { "/root/work/posix.wasm", "exec", "grep", "SigBlk", "/proc/self/status", 0 };

	want("the new program's exit code", run(self, (struct pp_spawn){ 0 }, -1), 42);
	want("blocked signals", run(grep, (struct pp_spawn){ .sigmask = PP_SIGBIT(SIGCHLD) | PP_SIGBIT(SIGUSR1) }, -1), 0);
	// A child of its own stays one: another run of this program waits for it.
	int pid = start((const char *[]){ "sh", "-c", "sleep 0.3; exit 6", 0 }, (struct pp_spawn){ 0 });
	char num[16], me[16];
	snprintf(num, sizeof(num), "%d", pid);
	snprintf(me, sizeof(me), "%u", info.pid);
	const char *again[] = { "/root/work/posix.wasm", "execed", me, num, 0 };
	if (fails)
		return 1;
	fflush(stdout);
	return exec_as(again[0], again, 0, 0, 0);
}

/* An exec with all that a spawn has: `exec cmd 5< file`, a pipe, a umask, signals, and as another user. */
static int do_execall(void)
{
	int32_t p[2];
	const uint32_t groups[] = { 100, 200 };

	want("pipe", pd_pipe(p, PF_NONBLOCK), 0);
	want("write", write(p[1], "x\n", 2), 2);
	want("ignore SIGUSR1, SIGUSR2, SIGCHLD", pp_sigaction(SIGUSR1, PP_SIG_IGN, 0) | pp_sigaction(SIGUSR2, PP_SIG_IGN, 0) | pp_sigaction(SIGCHLD, PP_SIG_IGN, 0), 0);
	// The program's own mask is not the new one's.
	uint64_t old;
	want("block SIGHUP", pp_sigmask(PP_SIG_BLOCK, PP_SIGBIT(SIGHUP), &old), 0);
	struct pp_action acts[] = { { PP_OPEN, 5, PF_READ, 0, "hostname" }, { PP_DUP2, 6, (uint32_t)p[0], 0, 0 }, { PP_BLOCKING, 6, 0, 0, 0 }, { PP_DUP2, 40, 5, 0, 0 }, { PP_CLOSE, 40, 0, 0, 0 },
		{ PP_OPEN, 7, PF_WRITE | PF_CREATE, 0666, "/tmp/w/execed" }, { PP_CLOSE, 7, 0, 0, 0 } };
	const char *sh[] = { "sh", "-c", "[ $$ = $0 ] && cat <&5 && head -n 1 <&6; umask; pwd; ls /proc/self/fd | tr '\\n' ' '; echo; echo $(id -u) $(id -g) $(id -G); stat -c '%a %u' /tmp/w/execed; "
		"grep -E 'Sig(Blk|Ign)|^Uid' /proc/self/status; exit 8", 0, 0 };
	char me[16];
	snprintf(me, sizeof(me), "%u", info.pid);
	sh[3] = me;
	if (fails)
		return 99;
	fflush(stdout);
	want("exec", pp_exec(&(struct pp_spawn){ .path = "sh", .argv = sh, .cwd = "/etc", .actions = acts, .n_actions = 7, .sigmask = PP_SIGBIT(SIGTERM), .sigdefault = PP_SIGBIT(SIGUSR2),
		.flags = PP_SPAWN_SEARCH | PP_SPAWN_SETUID | PP_SPAWN_SETGID | PP_SPAWN_SETGROUPS | PP_SPAWN_SETUMASK, .uid = 65534, .gid = 1001, .groups = groups, .n_groups = 2, .umask = 027 }, sizeof(struct pp_spawn)), 0);
	return 99;
}

static void ids_are(const char *what, uint32_t uid, uint32_t euid, uint32_t suid, uint32_t gid, uint32_t egid, uint32_t sgid)
{
	struct pp_ids i, w = { uid, euid, suid, gid, egid, sgid };

	want(what, pp_getids(&i, sizeof(i), &(uint32_t){ 0 }), 0);
	if (memcmp(&i, &w, sizeof(i)))
		want(what, 0, printf("%u %u %u, %u %u %u\n", i.uid, i.euid, i.suid, i.gid, i.egid, i.sgid));
}

/* This program's own ids: root's go down and up again, and then for good; a user's do not go up. */
static int do_setids(int root)
{
	const uint32_t keep = PP_KEEP, groups[] = { 100, 200 };
	const uint32_t u = info.uid, g = info.gid;
	uint32_t got[4], n;
	const char *id[] = { "grep", "-E", "^(Gid|Groups)", "/proc/self/status", 0 };

	ids_are("at the start", u, u, u, g, g, g);
	if (root) {
		want("root's file", may_read("/etc/shadow"), 1);
		want("seteuid", pp_setresuid(keep, 1000, keep), 0);
		ids_are("an effective one", 0, 1000, 0, 0, 0, 0);
		want("a file is asked for as that", may_read("/etc/shadow"), 0);
		want("no right left", pp_setgid(5), EPERM);
		want("nor for groups", pp_setgroups(groups, 2), EPERM);
		want("setuid without the right", pp_setuid(0), 0);
		ids_are("back", 0, 0, 0, 0, 0, 0);
		want("root's file", may_read("/etc/shadow"), 1);
		want("setgroups", pp_setgroups(groups, 2), 0);
		want("getgroups", pp_getgroups(got, 4, &n), 0);
		want("two", n == 2 && got[0] + got[1] == 300, 1);
		want("too many", pp_setgroups((const uint32_t *)1024, 65537), EINVAL);
		want("setresgid", pp_setresgid(11, 12, 13), 0);
		ids_are("three gids", 0, 0, 0, 11, 12, 13);
		want("setgid", pp_setgid(1001), 0);
		ids_are("all three", 0, 0, 0, 1001, 1001, 1001);
		want("setresuid", pp_setresuid(1000, 1002, 1002), 0);
		ids_are("swapped next", 1000, 1002, 1002, 1001, 1001, 1001);
		want("setreuid(euid, ruid)", pp_setresuid(1002, 1000, 1000), 0);
		ids_are("swapped", 1002, 1000, 1000, 1001, 1001, 1001);
		want("a child", reap(start(id, (struct pp_spawn){ 0 })), 0);
		want("a signal to it", pp_kill(info.ppid, 0), EPERM);
	} else {
		want("no groups", pp_setgroups(0, 0), EPERM);
	}
	want("root", pp_setuid(0), EPERM);
	want("root's gid", pp_setgid(0), EPERM);
	want("as the saved one", pp_setresuid(keep, keep, 0), EPERM);
	want("... gid", pp_setresgid(keep, keep, 0), EPERM);
	want("groups", pp_setgroups(groups, 2), EPERM);
	want("uid -1", pp_setuid(keep), EINVAL);
	want("gid -1", pp_setgid(keep), EINVAL);
	want("nothing", pp_setresuid(keep, keep, keep) | pp_setresgid(keep, keep, keep), 0);
	want("what it has", pp_setuid(root ? 1002 : u), 0);
	ids_are("in the end", root ? 1002 : u, root ? 1002 : u, root ? 1000 : u, root ? 1001 : g, root ? 1001 : g, root ? 1001 : g);
	want("root's file", may_read("/etc/shadow"), 0);
	want("the start's", pp_start_info(&info, sizeof(info), &n) || info.uid != u, 0);
	return done("setids");
}

/* The program's own file; and descriptors that it inherited, 3 among them, beside its "/". */
static int do_exe(void)
{
	char exe[4096];
	uint32_t n;

	want("start_exe", pp_start_exe(exe, sizeof(exe), &n), 0);
	want("its size", n, strlen(exe) + 1);
	puts(exe);
	return fails;
}
/* argv[0] is what the parent passed, and the file another thing: of this program, of children, of an exec. */
static int do_argv0(char **argv)
{
	char exe[4096];
	uint32_t n;

	want("start_exe", pp_start_exe(exe, sizeof(exe), &n), 0);
	printf("%s: %s\n", argv[0], exe);
	if (argv[2])
		return fails;
	const char *names[] = { "other", "posix.wasm", "-sh", "a/b", "" };
	for (int i = 0; i < 5; i++) {
		int32_t pid = -1;
		fflush(stdout);
		want("spawn", pp_spawn(&(struct pp_spawn){ .path = exe, .argv = (const char *[]){ names[i], "argv0", "child", 0 } }, sizeof(struct pp_spawn), &pid), 0);
		want("its end", reap(pid), 0);
	}
	fflush(stdout);
	return exec_as(exe, (const char *[]){ "by exec", "argv0", "child", 0 }, 0, 0, 0);
}
static int do_inherit(void)
{
	char line[64];
	__wasi_prestat_t pre;

	want("the preopen", info.preopen, 5);
	// Each has a name of its own, for who asks without a look at the type.
	for (int fd = 3; fd < 5; fd++) {
		char name[8] = "", expect[8];
		snprintf(expect, sizeof(expect), "fd:%d", fd);
		want("it is none", __wasi_fd_prestat_get(fd, &pre) || pre.tag != 1 || pre.u.dir.pr_name_len != 4, 0);
		want("its name", __wasi_fd_prestat_dir_name(fd, (uint8_t *)name, 4) || strcmp(name, expect), 0);
	}
	want("none beyond", __wasi_fd_prestat_dir_name(6, (uint8_t *)line, 4), EBADF);
	want("it is", __wasi_fd_prestat_get(info.preopen, &pre) || pre.tag != 0, 0);
	want("nothing after it", __wasi_fd_prestat_get(info.preopen + 1, &pre), EBADF);
	want("read 3", read(3, line, sizeof(line)), 6);
	want("what it is", memcmp(line, "three\n", 6), 0);
	FILE *f = fopen("/etc/hostname", "r");
	want("a path", f && fgets(line, sizeof(line), f) ? 1 : 0, 1);
	want("4 is a child's too, 5 not", run((const char *[]){ "sh", "-c", "cat <&4; [ ! -e /proc/$$/fd/5 ]", 0 }, (struct pp_spawn){ 0 }, -1), 0);
	want("close 3", close(3), 0);
	want("still a path", access("/etc/hostname", R_OK), 0);
	return done("inherit");
}

/* The signals that a parent left blocked and ignored, and this program's own mask. */
static int do_sigmask(int started)
{
	const uint64_t usr1 = PP_SIGBIT(SIGUSR1), term = PP_SIGBIT(SIGTERM), hup = PP_SIGBIT(SIGHUP), chld = PP_SIGBIT(SIGCHLD);
	uint64_t old = 1;

	if (!started) {
		const char *self[] = { "/root/work/posix.wasm", "sigmask", "started", 0 };
		want("nothing blocked", pp_sigmask(PP_SIG_BLOCK, usr1, &old) || old, 0);
		want("ignore", pp_sigaction(SIGHUP, PP_SIG_IGN, 0) | pp_sigaction(SIGUSR2, PP_SIG_IGN, 0), 0);
		want("a child", run(self, (struct pp_spawn){ .sigmask = term | chld, .sigdefault = PP_SIGBIT(SIGUSR2) }, -1), 0);
		// Blocked: not noted, ends no wait, and is there once it is not.
		want("catch", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0), 0);
		want("kill itself", pp_kill(info.pid, SIGUSR1), 0);
		want("a sleep", poll(0, 0, 50), 0);
		want("nothing", take(PP_SIG_ALL), 0);
		want("unblock", pp_sigmask(PP_SIG_UNBLOCK, usr1, &old), 0);
		want("it was", old, usr1);
		want("at once", take(PP_SIG_ALL), usr1);
		// SIGCHLD too, while a child is waited for.
		want("block SIGCHLD", pp_sigmask(PP_SIG_SETMASK, chld, &old) || old, 0);
		want("catch", pp_sigaction(SIGCHLD, PP_SIG_CATCH, 0), 0);
		want("wait", reap(start((const char *[]){ "sleep", "0.2", 0 }, (struct pp_spawn){ 0 })), 0);
		want("nothing", take(PP_SIG_ALL), 0);
		want("unblock all", pp_sigmask(PP_SIG_SETMASK, 0, &old), 0);
		want("SIGCHLD was", old, chld);
		want("and came", take(PP_SIG_ALL), chld);
		want("all, but what cannot be", pp_sigmask(PP_SIG_SETMASK, PP_SIG_ALL, &old) | pp_sigmask(PP_SIG_BLOCK, 0, &old), 0);
		want("SIGKILL, SIGSTOP", old & (PP_SIGBIT(SIGKILL) | PP_SIGBIT(SIGSTOP)), 0);
		want("SIGTERM", (old & term) != 0, 1);
		// Those below the first real-time one are the C library's: none of the program's.
		uint64_t rtmin = 0;
		want("limit", pp_limit(PP_LIMIT_SIGRTMIN, &rtmin) || rtmin <= 32, 0);
		for (uint32_t sig = 32; sig < rtmin; sig++) {
			want("... to catch or ignore", pp_sigaction(sig, PP_SIG_CATCH, 0) == EINVAL && pp_sigaction(sig, PP_SIG_IGN, 0) == EINVAL, 1);
			want("... blocked without effect", (old & PP_SIGBIT(sig)) != 0, 0);
		}
		want("the first real-time one", pp_sigaction(rtmin, PP_SIG_CATCH, 0) || !(old & PP_SIGBIT(rtmin)), 0);
		want("ids with all blocked", pp_setresuid(PP_KEEP, PP_KEEP, PP_KEEP), 0);
		return done("sigmask");
	}
	want("blocked at the start", info.sigmask, term | chld);
	want("ignored: SIGHUP, not SIGUSR2", info.sigignored & (hup | PP_SIGBIT(SIGUSR2) | usr1 | chld), hup);
	want("SIGTERM, blocked", pp_kill(info.pid, SIGTERM), 0);
	want("SIGHUP, ignored", pp_kill(info.pid, SIGHUP), 0);
	want("SIGHUP to its default", pp_sigaction(SIGHUP, PP_SIG_DFL, 0), 0);
	want("the start is what it was", pp_start_info(&info, sizeof(info), &(uint32_t){ 0 }) || !(info.sigignored & hup), 0);
	want("catch SIGTERM", pp_sigaction(SIGTERM, PP_SIG_CATCH, 0), 0);
	want("unblock it", pp_sigmask(PP_SIG_UNBLOCK, term, &old), 0);
	want("it was held back", take(PP_SIG_ALL), term);
	return done("started");
}

/* SIGCHLD ignored: by this program, or as it started. */
static int do_nochld(int started)
{
	const char *nap[] = { "sleep", "0.3", 0 }, *zombies[] = { "sh", "-c", "! grep -q 'State:.Z' $(grep -l \"PPid:.$PPID$\" /proc/[0-9]*/status) 2>/dev/null", 0 };
	struct pp_status st = { 7, 7, 7 };

	if (started)
		want("ignored at the start", (info.sigignored & PP_SIGBIT(SIGCHLD)) != 0, 1);
	else
		want("ignore SIGCHLD", pp_sigaction(SIGCHLD, PP_SIG_IGN, 0), 0);
	int64_t t0 = now_ms();
	int pid = start(nap, (struct pp_spawn){ 0 });
	want("not ended yet", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED | PP_WAIT_NOHANG, &st, sizeof(st), &(uint32_t){ 0 }) || st.pid, 0);
	want("wait for it", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }), ECHILD);
	want("until it ended", now_ms() - t0 >= 295, 1);
	want("no program", start((const char *[]){ "/nope", 0 }, (struct pp_spawn){ 0 }), -ENOENT);
	start(zombies, (struct pp_spawn){ 0 });
	want("wait for any", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }), ECHILD);
	// A signal still ends such a wait.
	want("catch SIGUSR1", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0), 0);
	start((const char *[]){ "sh", "-c", "sleep 0.2; kill -USR1 $PPID; sleep 0.3", 0 }, (struct pp_spawn){ 0 });
	want("a signal", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }), EINTR);
	want("it", take(PP_SIG_ALL), PP_SIGBIT(SIGUSR1));
	want("again", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }), ECHILD);
	if (!started)
		want("a child of this kind", run((const char *[]){ "/root/work/posix.wasm", "nochld", "started", 0 }, (struct pp_spawn){ 0 }, -1), -ECHILD);
	want("the default again", pp_sigaction(SIGCHLD, PP_SIG_DFL, 0), 0);
	want("a child's end", reap(start(nap, (struct pp_spawn){ 0 })), 0);
	want("catch it", pp_sigaction(SIGCHLD, PP_SIG_CATCH, 0), 0);
	want("a child's end", reap(start(nap, (struct pp_spawn){ 0 })), 0);
	want("SIGCHLD", take(PP_SIG_ALL), PP_SIGBIT(SIGCHLD));
	return done(started ? "started" : "nochld");
}

/* Pointers and flags that do not fit: each an error, before anything was done, and the program goes on. */
static int do_refused(void)
{
	static char *volatile null;
	void *const out = (void *)0xfffffffcu;
	const char *t[] = { "true", 0 }, *const *beyond = (const char *const *)0x7ffffff0;
	struct pp_spawn sp = { .path = "true", .argv = t, .flags = PP_SPAWN_SEARCH };
	struct pp_status st;
	uint32_t n = 0, more[16];
	uint64_t bits;
	int32_t v = -1;
	uint8_t low[256];
	char few[2] = "#";

	memcpy(low, null, sizeof(low));
	want("a NULL start_info", pp_start_info((void *)null, sizeof(info), &n), EFAULT);
	want("... without a size", pp_start_info(&info, sizeof(info), (void *)null), EFAULT);
	want("start_info's size", pp_start_info((void *)null, 0, &n), 0);
	want("... is", n, sizeof(info));
	// A shorter struct gets its part; what a longer one has beyond this host's is 0.
	memset(more, 0xff, sizeof(more));
	want("a short start_info", pp_start_info((void *)more, 4, &n), 0);
	want("its part alone", more[0] == info.pid && more[1] == ~0u, 1);
	want("a long start_info", pp_start_info((void *)more, sizeof(more), &n), 0);
	want("0 after what is known", n == sizeof(info) && more[5] == info.egid && more[10] == 3 && !more[11] && !more[12] && !more[15], 1);
	want("start_cwd without room", pp_start_cwd(few, 1, &n), ERANGE);
	want("the room it needs", n == strlen(cwd0) + 1 && few[0] == '#', 1);
	want("a NULL start_cwd", pp_start_cwd((char *)null, 4096, &n), EFAULT);
	want("... of no length", pp_start_cwd((char *)null, 0, &n), ERANGE);
	want("a NULL start_exe", pp_start_exe((char *)null, 4096, &n), EFAULT);
	want("start_exe without room", pp_start_exe(few, 2, &n), ERANGE);

	want("a NULL spawn", pp_spawn((void *)null, sizeof(struct pp_spawn), &v), EFAULT);
	want("a NULL pid", pp_spawn(&sp, sizeof(struct pp_spawn), (void *)null), EFAULT);
	want("a pid outside the memory", pp_spawn(&sp, sizeof(struct pp_spawn), (int32_t *)((char *)out + 1)), EFAULT);
	sp.path = null;
	want("a NULL program", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EFAULT);
	sp.path = (const char *)beyond;
	want("a path outside the memory", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EFAULT);
	sp.path = "true";
	sp.argv = beyond;
	want("an argv outside the memory", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EFAULT);
	sp.argv = t;
	sp.flags = 1u << 31;
	want("a flag that is none", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EINVAL);
	sp.flags = PP_SPAWN_SETCTTY;
	want("a terminal without a session", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EINVAL);
	sp.flags = 4096;
	want("the next flag", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EINVAL);
	// One order: a bad pointer, a value that is none, the call's own errors.
	want("... and a NULL pid", pp_spawn(&sp, sizeof(struct pp_spawn), (void *)null), EFAULT);
	sp.argv = beyond;
	want("... and an argv outside", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EFAULT);
	sp.argv = (const char *const *)null;
	want("... and a NULL argv", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EFAULT);
	sp.argv = t;
	sp.path = "/nope";
	want("... and no such program", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EINVAL);
	sp.path = "true";
	struct pp_action two[] = { { .op = 9 }, { .op = PP_OPEN, .fd = 5, .arg = PF_READ } };
	sp.flags = 0;
	sp.actions = two;
	sp.n_actions = 2;
	want("an action that is none and a NULL path", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EFAULT);
	two[1].path = "/nope";
	want("... and no such file", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EINVAL);
	sp.n_actions = 0;
	want("wait: nowhere to say what is known", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED | 32, &st, sizeof(st), (void *)null), EFAULT);
	want("wait: a size that goes outside", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED, &st, ~0u, &n), EFAULT);
	want("chdir: NULL", pp_chdir((char *)null), EFAULT);
	want("chdir: outside", pp_chdir((const char *)beyond), EFAULT);
	want("getcwd: NULL", pp_getcwd((char *)null, 1, &n), EFAULT);
	want("getcwd: ... of no length", pp_getcwd((char *)null, 0, &n), ERANGE);
	want("getcwd: no size", pp_getcwd(few, 2, (void *)null), EFAULT);
	want("limit: 99", pp_limit(99, &bits), EINVAL);
	want("limit: ... and NULL", pp_limit(99, (void *)null), EFAULT);
	want("getrusage: 2", pp_getrusage(2, (void *)more, 16, &n), EINVAL);
	want("getrusage: ... and NULL", pp_getrusage(2, (void *)null, 16, &n), EFAULT);
	want("getrlimit: 7", pp_getrlimit(7, &bits, &bits), EINVAL);
	want("getrlimit: ... and NULL", pp_getrlimit(7, &bits, (void *)null), EFAULT);
	want("setrlimit: 7", pp_setrlimit(7, 0, 0), EINVAL);
	want("setrlimit: soft above hard", pp_setrlimit(PP_RLIMIT_CORE, 2, 1) | pp_setrlimit(PP_RLIMIT_AS, 2, 1), EINVAL);
	want("getpriority: 3", pp_getpriority(3, 0, &v), EINVAL);
	want("getpriority: ... and NULL", pp_getpriority(3, 0, (void *)null), EFAULT);
	want("getpriority: no such process", pp_getpriority(PP_PRIO_PROCESS, 0x7ffffff0, &v), ESRCH);
	want("setpriority: 3", pp_setpriority(3, 0, 0), EINVAL);
	want("sigqueue: a group", pp_sigqueue(0, 0, 0) | pp_sigqueue(-1, 0, 0), EINVAL);
	want("sigqueue: no such signal", pp_sigqueue(info.pid, 65, 0), EINVAL);
	want("sigqueue: no such process", pp_sigqueue(0x7ffffff0, 0, 0), ESRCH);
	want("sigwait: NULL", pp_sigwait(PP_SIG_ALL, 0, (void *)null, sizeof(struct pp_siginfo), &n), EFAULT);
	want("alarm: NULL", pp_alarm(1, 0, (void *)null), EFAULT);
	want("... and none was set", pp_alarm(PP_ALARM_KEEP, 0, (uint64_t *)more) || more[0] || more[1], 0);
	want("a struct shorter than it ever was", pp_spawn(&sp, sizeof(struct pp_spawn) - 4, &v) | pp_exec(&sp, 0), EINVAL);
	want("exec: a NULL struct", pp_exec((void *)null, sizeof(struct pp_spawn)), EFAULT);
	want("exec: a flag that is none and a NULL path", exec_as(null, t, 0, 0, PP_SPAWN_SETSID), EFAULT);
	want("exec: ... and no such program", exec_as("/nope", t, 0, 0, PP_SPAWN_SETSID), EINVAL);
	want("wait: a flag that is none and a NULL status", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED | 32, (void *)null, sizeof(st), &n), EFAULT);
	want("wait: ... and no child", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED | 32, &st, sizeof(st), &(uint32_t){ 0 }), EINVAL);
	want("kill: no such signal, no such process", pp_kill(0x7ffffff0, 65), EINVAL);
	want("kill: no such process", pp_kill(0x7ffffff0, 0), ESRCH);
	want("pipe: a flag that is none", pd_pipe((int32_t *)more, 1) & pd_pipe((int32_t *)more, PF_NONBLOCK | PF_SYNC), EINVAL);
	want("pipe: ... and NULL", pd_pipe((void *)null, 2), EFAULT);
	want("dup: closed, a minimum that is none", pd_dup(99, -1, &v), EINVAL);
	want("dup: ... and NULL", pd_dup(99, -1, (void *)null), EFAULT);
	want("sigmask: 3", pp_sigmask(3, 0, &bits), EINVAL);
	want("sigmask: ... and NULL", pp_sigmask(3, 0, (void *)null), EFAULT);
	want("setgroups: NULL, too many", pp_setgroups((void *)null, 65537), EFAULT);
	want("getids: NULL", pp_getids((void *)null, sizeof(struct pp_ids), &n), EFAULT);
	want("getgroups: NULL with a length", pp_getgroups((void *)null, 1, &n), EFAULT);
	sp.flags = PP_SPAWN_SEARCH;
	struct pp_action open = { .op = PP_OPEN, .fd = 5, .arg = PF_READ };
	sp.actions = &open;
	sp.n_actions = 1;
	want("PP_OPEN without a path", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EFAULT);
	sp.n_actions = 1u << 30;
	want("2^30 actions", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EFAULT);
	sp.n_actions = 0;
	static char big[(1 << 20) + 1];
	memset(big, 'x', sizeof(big) - 1);
	t[0] = big;
	want("arguments of more than 1 MiB", pp_spawn(&sp, sizeof(struct pp_spawn), &v), E2BIG);
	sp.flags = 4096;
	want("... and a flag that is none", pp_spawn(&sp, sizeof(struct pp_spawn), &v), EINVAL);
	sp.flags = PP_SPAWN_SEARCH;
	t[0] = "true";
	want("no pid", v, -1);
	want("and no child", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }), ECHILD);

	// A child, a signal and a descriptor are not lost to a bad pointer.
	want("spawn", pp_spawn(&sp, sizeof(struct pp_spawn), &v), 0);
	want("a NULL status", pp_wait(PP_P_PID, v, PP_WAIT_EXITED, (void *)null, sizeof(st), &n), EFAULT);
	want("a status outside the memory", pp_wait(PP_P_PID, v, PP_WAIT_EXITED, out, sizeof(st), &n), EFAULT);
	want("the child is still there", reap(v), 0);
	want("catch SIGUSR1", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0), 0);
	want("kill itself", pp_kill(info.pid, SIGUSR1), 0);
	want("a NULL sigtake", pp_sigtake(PP_SIG_ALL, (void *)null), EFAULT);
	want("the signal is still there", await_any(), PP_SIGBIT(SIGUSR1));
	want("a NULL pipe", pd_pipe((void *)null, 0), EFAULT);
	want("half a pipe", pd_pipe(out, 0), EFAULT);
	want("a NULL dup", pd_dup(0, 0, (void *)null), EFAULT);
	want("a NULL sigfd", pp_sigfd((void *)null), EFAULT);
	want("dup", pd_dup(0, 0, &v), 0);
	want("none was made before", v, 4);
	want("nothing written at 0", memcmp(low, null, sizeof(low)), 0);
	want("sigtake", pp_sigtake(0, &bits) || bits, 0);
	return done("refused");
}


/* A child of `sp` that says what it told of itself: its state and value, as a child's SIGCHLD has them too. */
static struct pp_status told(int pid, uint32_t flags)
{
	struct pp_status st;
	uint32_t n = 0;

	memset(&st, 0x55, sizeof(st));
	want("wait", pp_wait(PP_P_PID, pid, flags, &st, sizeof(st), &n), 0);
	want("known", n, sizeof(st));
	return st;
}
static int chld(uint32_t state, uint32_t status, int pid)
{
	struct pp_siginfo i;
	uint32_t n;
	int e = pp_sigwait(PP_SIGBIT(SIGCHLD), 5000000000, &i, sizeof(i), &n);

	if (e)
		return -e;
	return i.signal == SIGCHLD && i.code == PP_SI_CHILD && i.pid == pid && i.state == state && i.status == status && !i.value && i.timer == -1 && !i.overrun;
}
static const char *const nap30[] = { "sleep", "30", 0 }, *const leave7[] = { "sh", "-c", "exit 7", 0 };

/* pp_wait()'s kinds and flags, SIGCHLD's flags and what it says of the child. */
static int do_children(void)
{
	struct pp_status st, was;
	struct pp_siginfo si;
	int32_t me = 0;
	uint32_t n;
	int pid;

	want("getppid", pp_getppid(&me) || me != (int32_t)info.ppid, 0);
	want("getppid at NULL", pp_getppid(0), EFAULT);
	want("catch SIGCHLD", pp_sigaction(SIGCHLD, PP_SIG_CATCH, 0), 0);
	pid = start(leave7, (struct pp_spawn){ 0 });
	want("SIGCHLD of an end", chld(PP_EXITED, 7, pid), 1);
	was = told(pid, PP_WAIT_EXITED | PP_WAIT_NOWAIT);
	want("its end", was.pid == pid && was.state == PP_EXITED && was.value == 7 && !was.detail, 1);
	st = told(pid, PP_WAIT_EXITED | PP_WAIT_NOWAIT | PP_WAIT_NOHANG);
	want("it stays", memcmp(&st, &was, sizeof(st)), 0);
	want("none that may still stop", pp_wait(PP_P_ALL, 0, PP_WAIT_STOPPED | PP_WAIT_NOHANG, &st, sizeof(st), &n), ECHILD);
	st = told(pid, PP_WAIT_EXITED);
	want("the same", memcmp(&st, &was, sizeof(st)), 0);
	want("gone", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &n), ECHILD);

	pid = start(nap30, (struct pp_spawn){ .flags = PP_SPAWN_SETPGROUP });
	want("not of this group", pp_wait(PP_P_PGID, 0, PP_WAIT_EXITED | PP_WAIT_NOHANG, &st, sizeof(st), &n), ECHILD);
	want("of its own", pp_wait(PP_P_PGID, pid, PP_WAIT_EXITED | PP_WAIT_NOHANG, &st, sizeof(st), &n) || st.pid, 0);
	want("any, whatever the id", pp_wait(PP_P_ALL, -5, PP_WAIT_EXITED | PP_WAIT_NOHANG, &st, sizeof(st), &n) || st.pid, 0);
	want("no process 0", pp_wait(PP_P_PID, 0, PP_WAIT_EXITED, &st, sizeof(st), &n), EINVAL);
	want("no process -1", pp_wait(PP_P_PID, -1, PP_WAIT_EXITED, &st, sizeof(st), &n), EINVAL);
	want("no group -1", pp_wait(PP_P_PGID, -1, PP_WAIT_EXITED, &st, sizeof(st), &n), EINVAL);
	want("no such kind", pp_wait(3, pid, PP_WAIT_EXITED, &st, sizeof(st), &n), EINVAL);
	want("the pointer before the flags", pp_wait(PP_P_ALL, 0, 32, (void *)0xfffffff0u, sizeof(st), &n), EFAULT);
	want("a struct of no size", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED | PP_WAIT_NOHANG, 0, 0, &n) || n != sizeof(st), 0);
	want("stop it", pp_kill(pid, SIGSTOP), 0);
	want("SIGCHLD of a stop", chld(PP_STOPPED, SIGSTOP, pid), 1);
	st = told(pid, PP_WAIT_STOPPED);
	want("stopped", st.state == PP_STOPPED && st.value == SIGSTOP, 1);
	want("go on", pp_kill(pid, SIGCONT), 0);
	want("SIGCHLD of that", chld(PP_CONTINUED, SIGCONT, pid), 1);
	st = told(pid, PP_WAIT_CONTINUED);
	want("goes on", st.state == PP_CONTINUED && !st.value, 1);
	// Without a SIGCHLD the wait ends all the same.
	want("NOCLDSTOP", pp_sigaction(SIGCHLD, PP_SIG_CATCH, PP_SA_NOCLDSTOP), 0);
	want("stop it", pp_kill(pid, SIGSTOP), 0);
	st = told(pid, PP_WAIT_STOPPED);
	want("stopped", st.state, PP_STOPPED);
	want("no SIGCHLD", pp_sigwait(PP_SIG_ALL, 50000000, &si, sizeof(si), &n), ETIMEDOUT);
	want("kill it", pp_kill(pid, SIGKILL), 0);
	want("SIGCHLD of an end", chld(PP_KILLED, SIGKILL, pid), 1);
	st = told(pid, PP_WAIT_EXITED);
	want("killed", st.state == PP_KILLED && st.value == SIGKILL && !st.detail, 1);
	want("NOCLDWAIT", pp_sigaction(SIGCHLD, PP_SIG_DFL, PP_SA_NOCLDWAIT), 0);
	pid = start((const char *[]){ "sleep", "0.2", 0 }, (struct pp_spawn){ 0 });
	want("nothing is left of it", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &n), ECHILD);
	want("and it is gone", pp_kill(pid, 0), ESRCH);
	want("neither any more", pp_sigaction(SIGCHLD, PP_SIG_DFL, 0), 0);
	want("an exit code", reap(start(leave7, (struct pp_spawn){ 0 })), 7);
	want("a flag for another signal", pp_sigaction(SIGUSR1, PP_SIG_CATCH, PP_SA_NOCLDSTOP), EINVAL);
	want("a flag that is none", pp_sigaction(SIGCHLD, PP_SIG_CATCH, 4), EINVAL);
	for (uint32_t sig = 32; sig <= 65; sig += sig == 34 ? 31 : 1) {
		want("a C library's, or none", pp_sigaction(sig, PP_SIG_CATCH, 0), EINVAL);
		want("... to send", pp_kill(info.pid, sig), EINVAL);
		want("... with a number", pp_sigqueue(info.pid, sig, 1), EINVAL);
	}
	return done("children");
}

/* The actions that change the directory, and the size of struct pp_spawn. */
static int do_dirs(void)
{
	const char *pwd[] = { "pwd", 0 }, *cat[] = { "cat", "hostname", 0 };
	struct { struct pp_spawn sp; uint32_t more[2]; } big = { .sp = { .path = "/bin/true", .argv = (const char *[]){ "true", 0 } } };
	int32_t dir = open("/usr", O_RDONLY | O_DIRECTORY), file = open("/etc/hostname", O_RDONLY), pid = -1;
	char cwd[256];
	uint32_t n;

	want("run", run(pwd, (struct pp_spawn){ .cwd = "/", .actions = (struct pp_action[]){ { .op = PP_CHDIR, .path = "usr" }, { .op = PP_CHDIR, .path = "lib" } }, .n_actions = 2 }, -1), 0);
	want("run", run(pwd, (struct pp_spawn){ .actions = (struct pp_action[]){ { .op = PP_CHDIR, .path = "/etc" }, { .op = PP_FCHDIR, .fd = (uint32_t)dir } }, .n_actions = 2 }, -1), 0);
	// The path of a later action is from there, as the program's own.
	want("run", run(cat, (struct pp_spawn){ .actions = (struct pp_action[]){ { .op = PP_CHDIR, .fd = 0xffffffff, .path = "/etc" }, { .op = PP_OPEN, .fd = 0, .arg = PF_READ, .path = "hostname" } }, .n_actions = 2 }, -1), 0);
	want("no such directory", start(pwd, (struct pp_spawn){ .actions = &(struct pp_action){ .op = PP_CHDIR, .path = "/none" }, .n_actions = 1 }), -ENOENT);
	want("no directory", start(pwd, (struct pp_spawn){ .actions = &(struct pp_action){ .op = PP_CHDIR, .path = "/etc/hostname" }, .n_actions = 1 }), -ENOTDIR);
	want("no path", start(pwd, (struct pp_spawn){ .actions = &(struct pp_action){ .op = PP_CHDIR }, .n_actions = 1 }), -EFAULT);
	want("no directory at it", start(pwd, (struct pp_spawn){ .actions = &(struct pp_action){ .op = PP_FCHDIR, .fd = (uint32_t)file }, .n_actions = 1 }), -ENOTDIR);
	want("nothing at it", start(pwd, (struct pp_spawn){ .actions = &(struct pp_action){ .op = PP_FCHDIR, .fd = 99 }, .n_actions = 1 }), -EBADF);
	want("-1", start(pwd, (struct pp_spawn){ .actions = &(struct pp_action){ .op = PP_FCHDIR, .fd = 0xffffffff }, .n_actions = 1 }), -EBADF);
	want("no such action", start(pwd, (struct pp_spawn){ .actions = &(struct pp_action){ .op = 7 }, .n_actions = 1 }), -EINVAL);
	want("this program's own", pp_getcwd(cwd, sizeof(cwd), &n) || strcmp(cwd, "/tmp"), 0);
	want("a longer struct", pp_spawn(&big.sp, sizeof(big), &pid), 0);
	want("its end", reap(pid), 0);
	big.more[1] = 1;
	want("one with what is not known", pp_spawn(&big.sp, sizeof(big), &pid), EINVAL);
	want("... of an exec", pp_exec(&big.sp, sizeof(big)), EINVAL);
	want("a short one", pp_spawn(&big.sp, sizeof(big.sp) - 4, &pid), EINVAL);
	want("... whose size is looked at first", pp_spawn(0, 4, 0), EINVAL);
	want("... of an exec", pp_exec(0, 4), EINVAL);
	want("the pointers before the flags", pp_spawn(&(struct pp_spawn){ .path = "/bin/true", .flags = 1u << 31 }, sizeof(struct pp_spawn), &pid), EFAULT);
	return done("dirs");
}

/* A descriptor's own flags, and who gets it by them. */
static int do_getfd(void)
{
	int32_t p[2], d;
	uint32_t f = 9;
	char path[32];
	const char *is[] = { "test", "-e", path, 0 };

	want("pipe", pd_pipe(p, 0), 0);
	want("a new one's", pd_getfd(p[0], &f) || f != PD_FD_CLOEXEC, 0);
	want("stdin's", pd_getfd(0, &f) || f, 0);
	want("a preopen's", pd_getfd(info.preopen, &f) || f != PD_FD_CLOEXEC, 0);
	want("a file's", (d = open("/etc/hostname", O_RDONLY)) < 0 || pd_getfd(d, &f) || f != PD_FD_CLOEXEC, 0);
	snprintf(path, sizeof(path), "/proc/self/fd/%d", d);
	want("a child has it not", reap(start(is, (struct pp_spawn){ 0 })), 1);
	want("clear", pd_setfd(d, 0) || pd_getfd(d, &f) || f, 0);
	want("a child has it", reap(start(is, (struct pp_spawn){ 0 })), 0);
	want("both", pd_setfd(d, PD_FD_CLOEXEC | PD_FD_CLOFORK) || pd_getfd(d, &f) || f != 3, 0);
	want("nor now", reap(start(is, (struct pp_spawn){ 0 })), 1);
	want("onto itself", pd_dup2(d, d) || pd_getfd(d, &f) || f != 3, 0);
	want("a dup has one", pd_dup(d, 0, &p[1]) || pd_getfd(p[1], &f) || f != PD_FD_CLOEXEC, 0);
	want("dup2 onto it", pd_dup2(p[0], d) || pd_getfd(d, &f) || f != PD_FD_CLOEXEC, 0);
	want("only the other", pd_setfd(d, PD_FD_CLOFORK) || pd_getfd(d, &f) || f != PD_FD_CLOFORK, 0);
	close(d);
	want("closed", pd_getfd(d, &f), EBADF);
	want("a new one there", open("/etc/hostname", O_RDONLY) != d || pd_getfd(d, &f) || f != PD_FD_CLOEXEC, 0);
	want("another flag", pd_setfd(d, 4), EINVAL);
	want("... before the descriptor", pd_setfd(99, 4), EINVAL);
	want("none there", pd_setfd(99, 0), EBADF);
	want("-1", pd_getfd(-1, &f), EBADF);
	want("NULL", pd_getfd(d, 0), EFAULT);
	// 0 to 2 are as any other: what is opened there is no child's, what pd_dup2() puts there is.
	const char *in[] = { "sh", "-c", "[ -e /proc/self/fd/0 ]", 0 };
	close(0);
	want("a file at 0", open("/etc/hostname", O_RDONLY), 0);
	want("its flags", pd_getfd(0, &f) || f != PD_FD_CLOEXEC, 0);
	want("a child has none", reap(start((const char *[]){ "cat", 0 }, (struct pp_spawn){ 0 })) != 0, 1);
	want("dup2 onto 0", pd_dup2(d, 0) || pd_getfd(0, &f) || f, 0);
	want("a child has that", reap(start(in, (struct pp_spawn){ 0 })), 0);
	return done("getfd");
}

/* The limits that are the host's to tell, beside the guest's own. */
static int do_host(void)
{
	uint64_t v = 7;

	for (uint32_t which = PP_LIMIT_PROCESSES; which <= PP_LIMIT_MEMORY; which++) {
		want("limit", pp_limit(which, &v), 0);
		printf("%llu\n", (unsigned long long)v);
	}
	v = 7;
	want("none such", pp_limit(1000, &v) != EINVAL || v != 7, 0);
	want("NULL", pp_limit(PP_LIMIT_MEMORY, 0), EFAULT);
	return done("host");
}

int main(int argc, char **argv)
{
	const char *mode = argc > 1 ? argv[1] : "";
	uint32_t n = 0;

	want("start_info", pp_start_info(&info, sizeof(info), &n), 0);
	want("its size", n, sizeof(info));
	want("start_cwd", pp_start_cwd(cwd0, sizeof(cwd0), &n), 0);
	want("its size", n, strlen(cwd0) + 1);
	if (!strcmp(mode, "info"))
		return do_info();
	if (!strcmp(mode, "cwd"))
		return do_cwd();
	if (!strcmp(mode, "spawn"))
		return do_spawn();
	if (!strcmp(mode, "status"))
		return do_status();
	if (!strcmp(mode, "usage"))
		return do_usage(!strcmp(argv[2], "root"));
	if (!strcmp(mode, "chdir"))
		return do_chdir();
	if (!strcmp(mode, "limits"))
		return do_limits(!strcmp(argv[2], "root"));
	if (!strcmp(mode, "queue"))
		return do_queue();
	if (!strcmp(mode, "alarm")) {
		uint64_t old[2];
		if (argc > 2 && !strcmp(argv[2], "none"))
			return pp_alarm(PP_ALARM_KEEP, 0, old) || old[0];
		return do_alarm(argc > 2 ? argv[2] : "");
	}
	if (!strcmp(mode, "children"))
		return do_children();
	if (!strcmp(mode, "dirs"))
		return do_dirs();
	if (!strcmp(mode, "getfd"))
		return do_getfd();
	if (!strcmp(mode, "host"))
		return do_host();
	if (!strcmp(mode, "waits"))
		return do_waits();
	if (!strcmp(mode, "fds"))
		return do_fds();
	if (!strcmp(mode, "blocked"))
		return do_blocked();
	if (!strcmp(mode, "reap"))
		return reap(start((const char *[]){ "sleep", "0.3", 0 }, (struct pp_spawn){ 0 }));
	if (!strcmp(mode, "longsleep"))
		return do_longsleep();
	if (!strcmp(mode, "sigfd"))
		return do_sigfd();
	if (!strcmp(mode, "ids"))
		return do_ids(!strcmp(argv[2], "root"));
	if (!strcmp(mode, "refused"))
		return do_refused();
	if (!strcmp(mode, "session"))
		return do_session();
	if (!strcmp(mode, "groups"))
		return do_groups(argc - 2, argv + 2);
	if (!strcmp(mode, "setgroups")) {
		const char *self[] = { "/tmp/w/posix.wasm", "groups", "100", "200", "70000", 0 };
		const uint32_t groups[] = { 100, 200, 70000 };
		struct pp_spawn sp = { .flags = PP_SPAWN_SETGROUPS, .groups = groups, .n_groups = 3 };
		want("three groups", run(self, sp, -1), 0);
		self[2] = 0;
		sp.n_groups = 0;
		want("no groups", run(self, sp, -1), 0);
		return done(mode);
	}
	if (!strcmp(mode, "uname"))
		return do_uname();
	if (!strcmp(mode, "search"))
		return do_search();
	if (!strcmp(mode, "execall"))
		return do_execall();
	if (!strcmp(mode, "setids"))
		return do_setids(!strcmp(argv[2], "root"));
	if (!strcmp(mode, "exe"))
		return do_exe();
	if (!strcmp(mode, "argv0"))
		return do_argv0(argv);
	if (!strcmp(mode, "raised"))
		return do_raised();
	if (!strcmp(mode, "inherit"))
		return do_inherit();
	if (!strcmp(mode, "sigmask"))
		return do_sigmask(argc > 2);
	if (!strcmp(mode, "nochld"))
		return do_nochld(argc > 2);
	if (!strcmp(mode, "noexec"))
		return do_noexec();
	if (!strcmp(mode, "exec"))
		return do_exec(argv + 2, 0);
	if (!strcmp(mode, "execin"))
		return do_exec(argv + 3, argv[2]);
	if (!strcmp(mode, "execchild"))
		return do_execchild();
	if (!strcmp(mode, "execed")) {
		want("the same pid", info.pid, atoi(argv[2]));
		want("the child of the program before", reap(atoi(argv[3])), 6);
		return done("execchild");
	}
	if (!strcmp(mode, "waitany")) {
		// Blocks until killed: its child outlives it.
		start((const char *[]){ "sleep", "5", 0 }, (struct pp_spawn){ 0 });
		return reap(-1) < 0;
	}
	return do_signal(mode);
}

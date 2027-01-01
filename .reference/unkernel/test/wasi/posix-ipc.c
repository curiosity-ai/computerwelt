// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The ipc of posix.h: message queues and semaphores by name and by key. One
// check per mode (argv[1]), run and judged by test/wasi-binfmt.ts; most are of
// one process, and `two` and those after it start this program again ("child")
// for what is between two.
//   posix-ipc.wasm limits      prints what pi_limit() has, to compare with /proc/sys
//   posix-ipc.wasm refused     the order of errors, names, flags, modes, sizes
//   posix-ipc.wasm mq          queues by name
//   posix-ipc.wasm notify      pi_mq_notify(), and what an exec that fails leaves of it
//   posix-ipc.wasm sem         semaphores by name
//   posix-ipc.wasm msg         System V's queues
//   posix-ipc.wasm set         ... and sets of semaphores
//   posix-ipc.wasm two         two processes: each waits for the other, who counts as waiting, removals, ends
//   posix-ipc.wasm signal      calls that wait end with EINTR for a caught signal, and did nothing then
//   posix-ipc.wasm exec        a program that pp_exec() starts has no semaphore by name, and what is to be undone goes on
//   posix-ipc.wasm make        makes one of each for `user`, with a umask of 027; `gone` removes them
//   posix-ipc.wasm user        run by another user: what that one may not
//   posix-ipc.wasm host SEM MQ meets those that a native program made or looks at
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>
#include <wasi/api.h>
#include "posix.h"

#define MS 1000000ull
#define USR1 10
#define RT 40
#define FAR 20000 * MS
#define OUTSIDE ((void *)0xfffffff0u)

static const char *self;
static int fails;
static void want_(int line, const char *what, int64_t got, int64_t expect)
{
	if (got == expect)
		return;
	fails++;
	printf("%d: %s: %lld, want %lld\n", line, what, (long long)got, (long long)expect);
}
#define want(what, got, expect) want_(__LINE__, what, got, expect)
static int done(const char *what)
{
	if (!fails)
		printf("%s ok\n", what);
	return fails != 0;
}
static uint64_t clock_(clockid_t id)
{
	struct timespec t;

	clock_gettime(id, &t);
	return t.tv_sec * 1000000000ull + t.tv_nsec;
}
/* The moment `ns` from now. */
static uint64_t in(uint64_t ns)
{
	return clock_(CLOCK_REALTIME) + ns;
}

/* The results of calls that must succeed, or minus the errno. */
static uint32_t n_;
static int32_t mq(const char *name, uint32_t flags, uint32_t mode, uint32_t most, uint32_t size)
{
	int32_t fd = -1, e = pi_mq_open(name, flags, mode, most, size, &fd);
	return e ? -e : fd;
}
static int32_t sem(const char *name, uint32_t flags, uint32_t mode, uint32_t value)
{
	int32_t id = -1, e = pi_sem_open(name, flags, mode, value, &id);
	return e ? -e : id;
}
static int32_t queue(uint32_t key, uint32_t flags, uint32_t mode)
{
	int32_t id = -1, e = pi_msgget(key, flags, mode, &id);
	return e ? -e : id;
}
static int32_t set(uint32_t key, uint32_t count, uint32_t flags, uint32_t mode)
{
	int32_t id = -1, e = pi_semget(key, count, flags, mode, &id);
	return e ? -e : id;
}
static int64_t value(int32_t s)
{
	uint32_t v = 77;
	int32_t e = pi_sem_getvalue(s, &v);
	return e ? -(int64_t)e : v;
}
static struct pi_sem at(int32_t id, uint32_t num)
{
	struct pi_sem s = { 0 };

	want("semval", pi_semval(id, num, &s, sizeof(s), &n_), 0);
	return s;
}
static struct pi_mq_attr attr(int32_t fd)
{
	struct pi_mq_attr a = { 0 };

	want("mq_getattr", pi_mq_getattr(fd, &a, sizeof(a), &n_), 0);
	return a;
}
static int32_t put(int32_t fd, const char *s, uint32_t priority)
{
	return pi_mq_send(fd, s, strlen(s), priority, POSIX_FOREVER);
}
/* Is the next one of the queue `s` with that priority? */
static int next(int32_t fd, const char *s, uint32_t priority)
{
	char b[64];
	uint32_t len = 99, p = 99;
	int32_t e = pi_mq_receive(fd, b, sizeof(b), in(FAR), &len, &p);

	return !e && len == strlen(s) && !memcmp(b, s, len) && p == priority;
}
/* poll_oneoff() for one descriptor, without waiting: 1 ready, 0 not. */
static int ready(int32_t fd, uint8_t what)
{
	__wasi_subscription_t s[2] = { { .u = { .tag = what, .u.fd_read.file_descriptor = fd } }, { .userdata = 1, .u = { .tag = __WASI_EVENTTYPE_CLOCK, .u.clock.id = __WASI_CLOCKID_MONOTONIC } } };
	__wasi_event_t ev[2];
	__wasi_size_t n = 0;

	if (__wasi_poll_oneoff(s, ev, 2, &n))
		return -1;
	for (unsigned i = 0; i < n; i++)
		if (!ev[i].userdata)
			return ev[i].error ? -ev[i].error : 1;
	return 0;
}
#define READS __WASI_EVENTTYPE_FD_READ
#define WRITES __WASI_EVENTTYPE_FD_WRITE

static int32_t start(const char *what, const char *a, const char *b, const struct pp_action *act, uint32_t acts)
{
	const char *argv[] = { self, "child", what, a, a ? b : 0, 0 };
	int32_t pid = -1;

	fflush(stdout);
	want("spawn", pp_spawn(&(struct pp_spawn){ .path = self, .argv = argv, .actions = act, .n_actions = acts }, sizeof(struct pp_spawn), &pid), 0);
	return pid;
}
static int ended(int32_t pid)
{
	struct pp_status st = { 0 };

	int32_t e;

	/* A caught signal may end one. */
	while ((e = pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &n_)) == EINTR)
		;
	want("wait", e, 0);
	return st.state == PP_EXITED ? (int)st.value : -(int)st.value;
}
static const char *num(int64_t v)
{
	static char b[4][24];
	static int i;

	i = (i + 1) % 4;
	snprintf(b[i], sizeof(b[i]), "%lld", (long long)v);
	return b[i];
}

/* ------------------------------ one process ------------------------------- */

static uint64_t limit(uint32_t which)
{
	uint64_t v = 0;

	want("ipc_limit", pi_limit(which, &v), 0);
	return v;
}
static int do_limits(void)
{
	uint64_t v = 5;

	for (uint32_t i = 0; i <= PI_LIMIT_SEMS; i++)
		printf("%llu%s", (unsigned long long)limit(i), i < PI_LIMIT_SEMS ? " " : "\n");
	want("none of that number", pi_limit(6, &v), EINVAL);
	want("... nor that", pi_limit(~0u, &v), EINVAL);
	want("not written", v, 5);
	want("NULL first", pi_limit(6, 0), EFAULT);
	return fails != 0;
}

static int do_refused(void)
{
	static char buf[70000], longest[300], sem_longest[300];
	static struct pi_sembuf ops[600];
	static uint32_t values[600];
	int32_t fd = -7, id = -7, q, s;
	uint32_t len = 7, pr = 7;
	uint64_t v;
	struct pi_msqid ms;
	struct pi_semid ss;

	longest[0] = sem_longest[0] = '/';
	memset(longest + 1, 'n', 255);
	memset(sem_longest + 1, 'n', 251);
	// Pointers, then flags and modes, then what is wrong with a name.
	want("name outside", pi_mq_open(OUTSIDE, 16, 0, 0, 0, &fd), EFAULT);
	want("NULL name", pi_mq_open(0, 16, 0, 0, 0, &fd), EFAULT);
	want("NULL fd", pi_mq_open("/x", 16, 0, 0, 0, 0), EFAULT);
	want("sem: name outside", pi_sem_open(OUTSIDE, 16, 0, 0, &id), EFAULT);
	want("sem: NULL", pi_sem_open("/x", 16, 0, 0, 0), EFAULT);
	want("unlink outside", pi_mq_unlink(OUTSIDE), EFAULT);
	want("sem: unlink outside", pi_sem_unlink(0), EFAULT);
	const struct { const char *name; int32_t own; } names[] = { { "/a/b", EACCES }, { "/a/", EACCES }, { "//", EACCES }, { "/", ENOENT }, { "/none", ENOENT }, { 0, ENAMETOOLONG } };
	memset(buf, 'n', sizeof(buf) - 1);
	buf[0] = '/';
	for (unsigned i = 0; i < sizeof(names) / sizeof(*names); i++) {
		const char *n = names[i].name ? names[i].name : buf;
		int32_t own = names[i].own;

		want("a flag that is none", pi_mq_open(n, PF_READ | 16, 0, 0, 0, &fd), EINVAL);
		want("neither read nor write", pi_mq_open(n, 0, 0, 0, 0, &fd), EINVAL);
		want("PF_EXCL alone", pi_mq_open(n, PF_READ | PF_EXCL, 0, 0, 0, &fd), EINVAL);
		want("a mode beyond permissions", pi_mq_open(n, PF_READ | PF_CREATE, 01600, 0, 0, &fd), EINVAL);
		want("the name", pi_mq_open(n, PF_READ, 0, 0, 0, &fd), own);
		want("no mode without PF_CREATE", pi_mq_open(n, PF_READ, 01600, 0, 5, &fd), own);
		want("sem: a flag that is none", pi_sem_open(n, 16, 0, 0, &id), EINVAL);
		want("sem: PF_NONBLOCK", pi_sem_open(n, PF_NONBLOCK, 0, 0, &id), EINVAL);
		want("sem: PF_EXCL alone", pi_sem_open(n, PF_EXCL, 0, 0, &id), EINVAL);
		want("sem: a mode beyond permissions", pi_sem_open(n, PF_CREATE, 01600, 0, &id), EINVAL);
		want("sem: the name", pi_sem_open(n, 0, 01600, ~0u, &id), own);
		want("unlink", pi_mq_unlink(n), own);
		want("sem: unlink", pi_sem_unlink(n), own);
	}
	for (unsigned i = 0; i < 2; i++) {
		want("no slash", pi_mq_open(i ? "" : "none", PF_READ, 0, 0, 0, &fd), EINVAL);
		want("no slash, unlink", pi_mq_unlink(i ? "" : "none"), EINVAL);
		want("sem: no slash", pi_sem_open(i ? "" : "none", PF_CREATE, 0600, 0, &id), EINVAL);
		want("sem: no slash, unlink", pi_sem_unlink(i ? "" : "none"), ENOENT);
	}
	want("nothing written", fd == -7 && id == -7, 1);

	// The longest names there are, and one more.
	want("the longest name", (fd = mq(longest, PF_READ | PF_WRITE | PF_CREATE, 0600, 1, 16)) > 2, 1);
	want("... removed", pi_mq_unlink(longest), 0);
	close(fd);
	longest[256] = 'n';
	want("a longer one", mq(longest, PF_READ | PF_CREATE, 0600, 1, 16), -ENAMETOOLONG);
	want("the longest name of a semaphore", (id = sem(sem_longest, PF_CREATE, 0600, 0)) >= 0, 1);
	want("... removed", pi_sem_unlink(sem_longest) || pi_sem_close(id), 0);
	sem_longest[252] = 'n';
	want("a longer one", sem(sem_longest, PF_CREATE, 0600, 0), -ENAMETOOLONG);

	// Of what is no queue.
	for (int i = 0; i < 2; i++) {
		int32_t no = i ? 99 : 1;

		want("send from outside", pi_mq_send(no, OUTSIDE, 100, 32768, 0), EFAULT);
		want("send NULL", pi_mq_send(no, 0, 1, 0, 0), EFAULT);
		want("no priority", pi_mq_send(no, buf, 1, 32768, 0), EINVAL);
		want("no queue", pi_mq_send(no, 0, 0, 32767, 0), EBADF);
		want("receive to outside", pi_mq_receive(no, OUTSIDE, 100, 0, &len, &pr), EFAULT);
		want("no len", pi_mq_receive(no, buf, 16, 0, 0, &pr), EFAULT);
		want("no priority", pi_mq_receive(no, buf, 16, 0, &len, 0), EFAULT);
		want("no queue", pi_mq_receive(no, buf, 16, 0, &len, &pr), EBADF);
		want("setflags: no flag", pi_mq_setflags(no, 1), EINVAL);
		want("setflags: no queue", pi_mq_setflags(no, PF_NONBLOCK), EBADF);
		want("getattr: NULL", pi_mq_getattr(no, 0, 16, &n_), EFAULT);
		want("getattr: no queue", pi_mq_getattr(no, 0, 0, &n_), EBADF);
		want("notify: no signal", pi_mq_notify(no, 65, 0), EINVAL);
		want("notify: nor that", pi_mq_notify(no, 33, 0), EINVAL);
		want("notify: no queue", pi_mq_notify(no, 64, 0), EBADF);
		want("notify: no queue, no more", pi_mq_notify(no, PI_NOTIFY_NONE, 0), EBADF);
	}
	want("kwwasi's own descriptor", pi_mq_send(520, 0, 0, 0, 0), EBADF);
	// Of no semaphore.
	for (int i = 0; i < 2; i++) {
		int32_t no = i ? -1 : 77;

		want("close", pi_sem_close(no), EINVAL);
		want("post", pi_sem_post(no), EINVAL);
		want("wait", pi_sem_wait(no, 0, 0), EINVAL);
		want("wait, a flag", pi_sem_wait(no, 1, 0), EINVAL);
		want("getvalue NULL", pi_sem_getvalue(no, 0), EFAULT);
		want("getvalue", pi_sem_getvalue(no, &len), EINVAL);
	}

	// Sizes of a new queue, which are not looked at if there is one.
	want("maxmsg 0", mq("/szs", PF_READ | PF_CREATE, 0600, 0, 16), -EINVAL);
	want("msgsize 0", mq("/szs", PF_READ | PF_CREATE, 0600, 1, 0), -EINVAL);
	want("too many", mq("/szs", PF_READ | PF_CREATE, 0600, limit(PI_LIMIT_MSG_QUEUE) + 1, 1), -EINVAL);
	want("too long", mq("/szs", PF_READ | PF_CREATE, 0600, 1, limit(PI_LIMIT_MSG_SIZE) + 1), -EINVAL);
	want("none was made", mq("/szs", PF_READ, 0, 0, 0), -ENOENT);
	want("the most", (fd = mq("/szs", PF_READ | PF_CREATE, 0600, 1, limit(PI_LIMIT_MSG_SIZE))) > 2, 1);
	want("there is one", close(mq("/szs", PF_READ | PF_CREATE, 0600, 1, 0)), 0);
	want("... and one alone", mq("/szs", PF_READ | PF_CREATE | PF_EXCL, 0600, 1, 0), -EEXIST);
	want("... whatever its size", mq("/szs", PF_READ | PF_CREATE | PF_EXCL, 0600, 1, 1), -EEXIST);
	want("remove", pi_mq_unlink("/szs") || close(fd), 0);

	// System V's.
	want("NULL id", pi_msgget(1, 16, 0, 0), EFAULT);
	want("NULL id", pi_semget(1, 0, 16, 0, 0), EFAULT);
	for (uint32_t key = 0; key < 2; key++) {
		want("a flag that is none", queue(key, PF_READ | PF_CREATE, 0600), -EINVAL);
		want("PF_EXCL alone", queue(key, PF_EXCL, 0600), -EINVAL);
		want("a mode beyond permissions", queue(key, PF_CREATE, 01600), -EINVAL);
		want("set: a flag that is none", set(key, 1, PF_NONBLOCK | PF_CREATE, 0600), -EINVAL);
		want("set: PF_EXCL alone", set(key, 1, PF_EXCL, 0600), -EINVAL);
		want("set: a mode beyond permissions", set(key, 1, PF_CREATE, 0100600), -EINVAL);
		want("set: of none", set(key, 0, PF_CREATE, 0600), -EINVAL);
		want("set: of too many", set(key, limit(PI_LIMIT_SEMS) + 1, PF_CREATE, 0600), -EINVAL);
	}
	want("no such key", queue(0x7007, 0, 0), -ENOENT);
	want("set: no such key", set(0x7007, 0, 0, 0), -ENOENT);
	want("a queue", (q = queue(0, 0, 0777)) >= 0, 1);
	want("a set", (s = set(0, limit(PI_LIMIT_SEMS), 0, 0777)) >= 0, 1);
	for (int i = 0; i < 3; i++) {
		int32_t no = i == 1 ? -1 : i ? 0x7fffffff : q, nos = i == 1 ? -1 : i ? 0x7fffffff : s;
		int there = !i;

		want("msgsnd from outside", pi_msgsnd(no, 0, OUTSIDE, 100, 1), EFAULT);
		want("msgsnd: a type", pi_msgsnd(no, 0, buf, 1, 0), EINVAL);
		want("msgsnd: a type below 0", pi_msgsnd(no, -5, buf, 1, 0), EINVAL);
		want("msgsnd: a flag", pi_msgsnd(no, 1, buf, 1, PI_NOERROR), EINVAL);
		want("msgsnd: too long", pi_msgsnd(no, 1, buf, limit(PI_LIMIT_MSG_SIZE) + 1, 0), EINVAL);
		want("msgsnd: far too long", pi_msgsnd(no, 1, (void *)16, 17 << 20, 0), __builtin_wasm_memory_size(0) * 65536 > (17u << 20) + 16 ? EINVAL : EFAULT);
		want("msgrcv to outside", pi_msgrcv(no, 0, OUTSIDE, 100, 1, &len, &fd), EFAULT);
		want("msgrcv: NULL len", pi_msgrcv(no, 0, buf, 1, 0, 0, &fd), EFAULT);
		want("msgrcv: NULL type", pi_msgrcv(no, 0, buf, 1, 0, &len, 0), EFAULT);
		want("msgrcv: a flag", pi_msgrcv(no, 0, buf, 1, 1, &len, &fd), EINVAL);
		want("msgrcv: any but which", pi_msgrcv(no, 0, buf, 1, PF_NONBLOCK | PI_EXCEPT, &len, &fd), EINVAL);
		want("msgrcv: any but which", pi_msgrcv(no, -4, buf, 1, PF_NONBLOCK | PI_EXCEPT, &len, &fd), EINVAL);
		want("msgrcv", pi_msgrcv(no, 0, buf, 1, PF_NONBLOCK, &len, &fd), there ? ENOMSG : EINVAL);
		want("semop from outside", pi_semop(nos, OUTSIDE, 2, 0), EFAULT);
		want("semop: more than there is memory", pi_semop(nos, ops, 0x20000000, 0), EFAULT);
		want("semop: none", pi_semop(nos, 0, 0, 0), EINVAL);
		ops[599].flags = 1;
		want("semop: too many, a flag in them", pi_semop(nos, ops, 600, 0), E2BIG);
		want("semop: a flag", pi_semop(nos, ops + 599, 1, 0), EINVAL);
		want("semop", pi_semop(nos, &(struct pi_sembuf){ 0, -1, PF_NONBLOCK }, 1, 0), there ? EAGAIN : EINVAL);
		want("semval to NULL", pi_semval(nos, 0, 0, 16, &n_), EFAULT);
		want("semval", pi_semval(nos, 0, 0, 0, &n_), there ? 0 : EINVAL);
		want("semset from outside", pi_semset(nos, 0, OUTSIDE, 100), EFAULT);
		want("semset", pi_semset(nos, 0, values, 1), there ? 0 : EINVAL);
		want("semset: none", pi_semset(nos, 0, values, 0), EINVAL);
		want("command 3", pi_msgctl(no, 3, OUTSIDE, 1, 0), EINVAL);
		want("command 3", pi_semctl(nos, 3, OUTSIDE, 1, 0), EINVAL);
		want("stat to outside", pi_msgctl(no, PI_STAT, OUTSIDE, 72, &n_), EFAULT);
		want("stat, no known", pi_semctl(nos, PI_STAT, &ss, sizeof(ss), 0), EFAULT);
		want("stat", pi_msgctl(no, PI_STAT, &ms, sizeof(ms), &n_), there ? 0 : EINVAL);
		want("stat", pi_semctl(nos, PI_STAT, &ss, sizeof(ss), &n_), there ? 0 : EINVAL);
		want("set, too short", pi_msgctl(no, PI_SET, OUTSIDE, 71, 0), EINVAL);
		want("set, outside", pi_msgctl(no, PI_SET, OUTSIDE, 72, 0), EFAULT);
		want("set, too short", pi_semctl(nos, PI_SET, OUTSIDE, 47, 0), EINVAL);
		want("set, NULL", pi_semctl(nos, PI_SET, 0, 48, 0), EFAULT);
		if (!there) {
			want("remove", pi_msgctl(no, PI_RMID, OUTSIDE, 1, 0), EINVAL);
			want("remove", pi_semctl(nos, PI_RMID, OUTSIDE, 1, 0), EINVAL);
		}
	}
	// PI_SET looks at `zero` and the mode, and refuses the whole.
	want("stat", pi_msgctl(q, PI_STAT, &ms, sizeof(ms), &n_) || ms.perm.mode != 0777, 0);
	want("stat", pi_semctl(s, PI_STAT, &ss, sizeof(ss), &n_) || ss.perm.mode != 0777, 0);
	ms.perm.mode = ss.perm.mode = 0600;
	ms.zero = ss.zero = 1;
	want("zero", pi_msgctl(q, PI_SET, &ms, sizeof(ms), 0), EINVAL);
	want("zero", pi_semctl(s, PI_SET, &ss, sizeof(ss), 0), EINVAL);
	ms.zero = ss.zero = 0;
	ms.perm.mode = ss.perm.mode = 01600;
	want("a mode", pi_msgctl(q, PI_SET, &ms, sizeof(ms), 0), EINVAL);
	want("a mode", pi_semctl(s, PI_SET, &ss, sizeof(ss), 0), EINVAL);
	want("as they were", pi_msgctl(q, PI_STAT, &ms, sizeof(ms), &n_) || ms.perm.mode != 0777 || pi_semctl(s, PI_STAT, &ss, sizeof(ss), &n_) || ss.perm.mode != 0777, 0);
	// Structs of other sizes.
	union { struct pi_msqid m; uint8_t b[80]; } big;
	memset(&big, 0xff, sizeof(big));
	want("a longer struct", pi_msgctl(q, PI_STAT, &big.m, sizeof(big), &n_), 0);
	want("... what it knows, and 0 in the rest", n_ == 72 && !big.b[72] && !big.b[79], 1);
	want("... set", pi_msgctl(q, PI_SET, &big.m, sizeof(big), 0), 0);
	big.b[79] = 1;
	want("... with what it does not know", pi_msgctl(q, PI_SET, &big.m, sizeof(big), 0), EINVAL);
	want("remove", pi_msgctl(q, PI_RMID, 0, 0, 0) || pi_semctl(s, PI_RMID, 0, 0, 0), 0);
	want("it is gone", pi_msgctl(q, PI_RMID, 0, 0, 0), EINVAL);
	want("it is gone", pi_semctl(s, PI_RMID, 0, 0, 0), EINVAL);
	(void)v;
	return done("refused");
}

static int do_mq(void)
{
	char b[8200];
	uint32_t len, pr, flags;
	uint64_t t;
	int32_t a, w, d, old;

	pi_mq_unlink("/jobs");
	want("none yet", mq("/jobs", PF_READ, 0, 0, 0), -ENOENT);
	want("made", (a = mq("/jobs", PF_READ | PF_WRITE | PF_CREATE | PF_EXCL, 0600, 2, 16)) > 2, 1);
	want("again", mq("/jobs", PF_READ | PF_CREATE | PF_EXCL, 0600, 2, 16), -EEXIST);
	want("opened again, whatever it asks for", (w = mq("/jobs", PF_WRITE | PF_CREATE, 0600, 5, 32)) > a, 1);
	want("close-on-exec", pd_getfd(a, &flags) || flags != PD_FD_CLOEXEC, 0);
	want("empty", ready(a, READS) == 0 && ready(a, WRITES) == 1, 1);
	want("low", put(a, "low", 1), 0);
	want("high", put(w, "high", 32767), 0);
	want("full", ready(a, READS) == 1 && ready(a, WRITES) == 0, 1);
	want("no time to wait", pi_mq_send(w, "x", 1, 1, 0), ETIMEDOUT);
	t = clock_(CLOCK_MONOTONIC);
	want("some time to wait", pi_mq_send(w, "x", 1, 1, in(30 * MS)), ETIMEDOUT);
	t = clock_(CLOCK_MONOTONIC) - t;
	want("... waited", t >= 29 * MS && t < 10000 * MS, 1);
	struct pi_mq_attr at_ = attr(w);
	want("attributes", at_.flags == 0 && at_.maxmsg == 2 && at_.msgsize == 16 && at_.curmsgs == 2, 1);
	want("too little room", pi_mq_receive(a, b, 15, 0, &len, &pr), EMSGSIZE);
	want("too long", pi_mq_send(a, b, 17, 0, 0), EMSGSIZE);
	want("far too long", pi_mq_send(a, b, 8200, 0, 0), EMSGSIZE);
	want("to receive from one to send", pi_mq_receive(w, b, 16, 0, &len, &pr), EBADF);
	want("the highest first", next(a, "high", 32767), 1);
	want("then a second", put(a, "second", 1), 0);
	want("by age", next(a, "low", 1) && next(a, "second", 1), 1);
	want("one of no bytes", pi_mq_send(a, 0, 0, 0, 0), 0);
	want("... comes", next(a, "", 0), 1);
	len = pr = 7;
	want("empty, no time", pi_mq_receive(a, b, 16, 1, &len, &pr), ETIMEDOUT);
	want("empty, some time", pi_mq_receive(a, b, 16, in(20 * MS), &len, &pr), ETIMEDOUT);
	want("nothing written", len == 7 && pr == 7, 1);

	// PF_NONBLOCK is the open file's, so a dup's too, and WASI's fcntl() sees it.
	want("dup", pd_dup(a, 0, &d), 0);
	want("setflags", pi_mq_setflags(d, PF_NONBLOCK), 0);
	want("of the other", attr(a).flags, PF_NONBLOCK);
	want("... opened by itself not", attr(w).flags, 0);
	__wasi_fdstat_t st;
	want("fdstat", __wasi_fd_fdstat_get(a, &st) || !(st.fs_flags & __WASI_FDFLAGS_NONBLOCK), 0);
	want("nonblocking, for ever", pi_mq_receive(a, b, 16, POSIX_FOREVER, &len, &pr), EAGAIN);
	want("two", put(a, "1", 0) || put(a, "2", 0), 0);
	want("nonblocking, full", put(a, "3", 0), EAGAIN);
	want("fdstat_set_flags", __wasi_fd_fdstat_set_flags(a, 0) || attr(d).flags, 0);
	want("closed, one of them", close(a) || !next(d, "1", 0), 0);
	want("closed is no queue", pi_mq_setflags(a, 0), EBADF);
	want("one to read", (old = mq("/jobs", PF_READ | PF_NONBLOCK, 0, 0, 0)) == a, 1);
	want("... not to send", put(old, "x", 0), EBADF);
	want("... far too much", pi_mq_send(old, b, sizeof(b), 0, 0), EBADF);
	want("... its flag", attr(old).flags, PF_NONBLOCK);
	// The line that Linux has for who reads one: it does not wait, whatever poll says.
	want("read", read(old, b, sizeof(b)) > 0, 1);

	// Its name goes; who has it keeps it, and a new one is another.
	want("unlink", pi_mq_unlink("/jobs"), 0);
	want("unlink again", pi_mq_unlink("/jobs"), ENOENT);
	want("open", mq("/jobs", PF_READ, 0, 0, 0), -ENOENT);
	want("still there", next(d, "2", 0) && !put(w, "more", 3) && next(d, "more", 3), 1);
	int32_t other = mq("/jobs", PF_READ | PF_WRITE | PF_CREATE, 0600, 0, 0);
	want("another", other > 2 && !put(w, "old", 0) && ready(other, READS) == 0 && ready(d, READS) == 1, 1);
	at_ = attr(other);
	want("the host's own sizes", at_.maxmsg >= 1 && at_.msgsize >= 128 && at_.curmsgs == 0, 1);
	want("a short struct", pi_mq_getattr(other, &at_, 8, &n_) || n_ != 16, 0);
	want("unlink", pi_mq_unlink("/jobs"), 0);
	close(d), close(w), close(old), close(other);
	return done("mq");
}

/* What came with the signal RT: 0, or an errno. */
static int32_t came(struct pp_siginfo *si, uint64_t ns)
{
	return pp_sigwait(PP_SIGBIT(RT), ns, si, sizeof(*si), &n_);
}
static int do_notify(void)
{
	struct pp_siginfo si;
	struct pp_start_info me;
	struct pp_ids ids;
	int32_t q, other;

	pi_mq_unlink("/note");
	want("catch", pp_sigaction(RT, PP_SIG_CATCH, 0), 0);
	want("who", pp_start_info(&me, sizeof(me), &n_) || pp_getids(&ids, sizeof(ids), &n_), 0);
	want("open", (q = mq("/note", PF_READ | PF_WRITE | PF_CREATE, 0600, 4, 16)) > 2, 1);
	want("not asked, no more", pi_mq_notify(q, PI_NOTIFY_NONE, 0), 0);
	want("ask", pi_mq_notify(q, RT, -33), 0);
	want("ask twice", pi_mq_notify(q, RT, 0), EBUSY);
	want("send", put(q, "a", 0), 0);
	want("it came", came(&si, FAR), 0);
	want("... and what with it", si.signal == RT && si.code == PP_SI_MESGQ && si.value == -33 && si.pid == (int32_t)me.pid && si.uid == ids.uid && si.timer == -1 && !si.state && !si.overrun, 1);
	want("once only", put(q, "b", 0) || next(q, "a", 0) != 1 || next(q, "b", 0) != 1 || put(q, "c", 0), 0);
	want("... no other", came(&si, 20 * MS), ETIMEDOUT);
	// A queue that is not empty tells nobody until it was.
	want("ask with one there", pi_mq_notify(q, RT, 1), 0);
	want("another", put(q, "d", 0), 0);
	want("... no", came(&si, 20 * MS), ETIMEDOUT);
	want("emptied", next(q, "c", 0) && next(q, "d", 0) && !put(q, "e", 0), 1);
	want("... now", came(&si, FAR) || si.value != 1, 0);
	// Without a signal it is over all the same, and nobody hears.
	want("empty", next(q, "e", 0), 1);
	want("ask for none", pi_mq_notify(q, 0, 0), 0);
	want("asked", pi_mq_notify(q, RT, 2), EBUSY);
	want("one", put(q, "f", 0), 0);
	want("over", pi_mq_notify(q, RT, 2), 0);
	want("... silent", came(&si, 20 * MS), ETIMEDOUT);
	want("no more", pi_mq_notify(q, PI_NOTIFY_NONE, 0), 0);
	// The close of any of its descriptors ends it.
	want("empty", next(q, "f", 0), 1);
	want("ask", pi_mq_notify(q, RT, 3), 0);
	want("another's close", (other = mq("/note", PF_WRITE, 0, 0, 0)) > q && !close(other), 1);
	want("... ended it", pi_mq_notify(q, RT, 4), 0);
	// One for another process: not while this one has asked, and then who sent it is told.
	want("a child", ended(start("notify", 0, 0, 0, 0)), 0);
	want("... sent one", came(&si, FAR), 0);
	want("who it was", si.code == PP_SI_MESGQ && si.value == 4 && si.pid > 0 && si.pid != (int32_t)me.pid, 1);
	want("empty", next(q, "child", 1), 1);

	// An exec that fails, with actions on its descriptors, leaves one as it was; also one of who only sends.
	const char *argv[] = { "none", 0 };
	struct pp_spawn none = { .path = "/none", .argv = argv, .actions = &(struct pp_action){ .op = PP_CLOSE, .fd = 200 }, .n_actions = 1 };
	want("ask", pi_mq_notify(q, RT, 5), 0);
	want("exec", pp_exec(&none, sizeof(none)), ENOENT);
	want("still asked", pi_mq_notify(q, RT, 0), EBUSY);
	want("one", put(q, "g", 0), 0);
	want("... it came", came(&si, FAR) || si.value != 5, 0);
	want("exec", pp_exec(&none, sizeof(none)), ENOENT);
	want("not asked any more", pi_mq_notify(q, RT, 6), 0);
	want("unlink", pi_mq_unlink("/note") || close(q), 0);
	return done("notify");
}

static int do_sem(void)
{
	int32_t s, t, u;
	uint64_t now;
	struct pf_stat st;

	pi_sem_unlink("/s"), pi_sem_unlink("/t"), pi_sem_unlink("/.");
	want("none yet", sem("/s", 0, 0, 0), -ENOENT);
	want("too much", sem("/s", PF_CREATE, 0600, limit(PI_LIMIT_SEM_VALUE) + 1), -EINVAL);
	want("... far", sem("/s", PF_CREATE | PF_EXCL, 0600, ~0u), -EINVAL);
	want("none was made", sem("/s", 0, 0, 0), -ENOENT);
	want("made", (s = sem("/s", PF_CREATE | PF_EXCL, 0600, 1)) >= 0, 1);
	want("one alone", sem("/s", PF_CREATE | PF_EXCL, 0600, 0), -EEXIST);
	want("... whatever the value", sem("/s", PF_CREATE | PF_EXCL, 0600, ~0u), -EEXIST);
	want("the same number", sem("/s", 0, 0, 0), s);
	want("... the value is not looked at", sem("/s", PF_CREATE | PF_READ | PF_WRITE, 0600, ~0u), s);
	want("another", (t = sem("/t", PF_CREATE, 0600, limit(PI_LIMIT_SEM_VALUE))) >= 0 && t != s, 1);
	want("one named .", (u = sem("/.", PF_CREATE, 0600, 5)) >= 0 && value(u) == 5 && !pi_sem_unlink("/.") && !pi_sem_close(u), 1);
	want("full", pi_sem_post(t), EOVERFLOW);
	want("... still", value(t), limit(PI_LIMIT_SEM_VALUE));
	want("takes one with no time to wait", pi_sem_wait(s, 0, 0), 0);
	want("0", value(s), 0);
	want("no time", pi_sem_wait(s, 0, 0), ETIMEDOUT);
	want("nonblocking", pi_sem_wait(s, PF_NONBLOCK, POSIX_FOREVER), EAGAIN);
	want("nonblocking, no time", pi_sem_wait(s, PF_NONBLOCK, 0), EAGAIN);
	now = clock_(CLOCK_MONOTONIC);
	want("some time", pi_sem_wait(s, 0, in(30 * MS)), ETIMEDOUT);
	now = clock_(CLOCK_MONOTONIC) - now;
	want("... waited", now >= 29 * MS && now < 10000 * MS, 1);
	want("post twice", pi_sem_post(s) || pi_sem_post(s) || value(s) != 2, 0);
	want("wait, one less than for ever", pi_sem_wait(s, 0, POSIX_FOREVER - 1) || value(s) != 1, 0);
	want("who has it", pf_stat(PF_CWD, "/dev/shm/sem.s", 0, &st, sizeof(st), &n_) || (st.mode & 07777) != 0600, 0);

	// Its name goes, and a new one is another.
	want("unlink", pi_sem_unlink("/s"), 0);
	want("again", pi_sem_unlink("/s"), ENOENT);
	want("it goes on", pi_sem_post(s) || value(s) != 2, 0);
	want("a new one", (u = sem("/s", PF_CREATE, 0600, 9)) >= 0 && u != s && value(u) == 9 && value(s) == 2, 1);
	// Three times open: the number goes with the last close.
	want("closed", pi_sem_close(s) || pi_sem_close(s) || value(s) != 2, 0);
	want("the last", pi_sem_close(s), 0);
	want("no more", pi_sem_close(s), EINVAL);
	want("no more", value(s), -EINVAL);
	want("the others are there", value(u) == 9 && value(t) == (int64_t)limit(PI_LIMIT_SEM_VALUE), 1);
	want("it is for another", sem("/s", 0, 0, 0), u);
	want("end", pi_sem_unlink("/s") || pi_sem_unlink("/t") || pi_sem_close(t) || pi_sem_close(u) || pi_sem_close(u), 0);
	// What is no semaphore.
	int32_t fd;
	want("a file", pf_open(PF_CWD, "/dev/shm/sem.s", PF_WRITE | PF_CREATE, 0600, &fd), 0);
	want("... of no bytes", sem("/s", PF_CREATE, 0600, 0), -EINVAL);
	want("... goes", close(fd) || pi_sem_unlink("/s"), 0);
	return done("sem");
}

static int32_t give(int32_t id, int32_t type, const char *s)
{
	return pi_msgsnd(id, type, s, strlen(s), PF_NONBLOCK);
}
/* msgrcv() that finds `s` of that type. */
static int takes(int32_t id, int32_t which, uint32_t flags, const char *s, int32_t type)
{
	char b[64];
	uint32_t len = 99;
	int32_t found = -9, e = pi_msgrcv(id, which, b, sizeof(b), flags | PF_NONBLOCK, &len, &found);

	return !e && len == strlen(s) && !memcmp(b, s, len) && found == type;
}
static int do_msg(void)
{
	static char big[8192];
	char b[16];
	uint32_t len = 7;
	int32_t q, p, found = 7;
	struct pi_msqid st;
	struct pp_start_info me;
	int64_t now = clock_(CLOCK_REALTIME) / 1000000000;

	pp_start_info(&me, sizeof(me), &n_);
	want("two of no key", (q = queue(0, 0, 0640)) >= 0 && (p = queue(0, PF_CREATE | PF_EXCL, 0600)) >= 0 && p != q, 1);
	want("stat", pi_msgctl(q, PI_STAT, &st, sizeof(st), &n_) || n_ != sizeof(st), 0);
	want("a new one", st.perm.key == 0 && st.perm.mode == 0640 && st.perm.uid == me.euid && st.perm.cuid == me.euid && st.perm.gid == me.egid && st.perm.cgid == me.egid, 1);
	want("... empty", !st.cbytes && !st.qnum && st.qbytes > 0 && st.qbytes <= limit(PI_LIMIT_MSG_QUEUE) && !st.lspid && !st.lrpid && !st.zero && !st.stime && !st.rtime, 1);
	want("... when", st.ctime >= now - 1 && st.ctime <= now + 60, 1);
	want("send", give(q, 5, "five") || give(q, 3, "three") || give(q, 4, "four") || give(q, 3, "again") || give(q, 0x7fffffff, ""), 0);
	want("stat", pi_msgctl(q, PI_STAT, &st, sizeof(st), &n_), 0);
	want("what is in it", st.qnum == 5 && st.cbytes == 18 && st.lspid == (int32_t)me.pid && st.stime >= now - 1 && !st.lrpid, 1);
	want("one of a type", takes(q, 3, 0, "three", 3), 1);
	want("the lowest type up to 4", takes(q, -4, 0, "again", 3), 1);
	want("any but 5", takes(q, 5, PI_EXCEPT, "four", 4), 1);
	want("none up to 2", pi_msgrcv(q, -2, b, 16, PF_NONBLOCK, &len, &found), ENOMSG);
	want("the first", takes(q, 0, 0, "five", 5), 1);
	want("one of no bytes", takes(q, INT32_MIN, 0, "", 0x7fffffff), 1);
	want("none left", pi_msgrcv(q, 0, b, 16, PF_NONBLOCK, &len, &found), ENOMSG);
	want("nothing written", len == 7 && found == 7, 1);
	want("a long one", give(q, 1, "seven letters"), 0);
	want("no room", pi_msgrcv(q, 0, b, 5, PF_NONBLOCK, &len, &found), E2BIG);
	want("... no room at all", pi_msgrcv(q, 0, 0, 0, 0, &len, &found), E2BIG);
	want("... cut", pi_msgrcv(q, 0, b, 5, PI_NOERROR, &len, &found) || len != 5 || memcmp(b, "seven", 5) || found != 1, 0);
	want("... the rest is gone", pi_msgrcv(q, 0, b, 5, PF_NONBLOCK, &len, &found), ENOMSG);
	// Its bytes: as many as fit, and one that never does.
	want("stat", pi_msgctl(q, PI_STAT, &st, sizeof(st), &n_) || st.lrpid != (int32_t)me.pid || st.rtime < now - 1, 0);
	st.qbytes = 100;
	st.perm.mode = 0604;
	want("set", pi_msgctl(q, PI_SET, &st, sizeof(st), 0), 0);
	want("was set", pi_msgctl(q, PI_STAT, &st, sizeof(st), &n_) || st.qbytes != 100 || st.perm.mode != 0604, 0);
	want("100", pi_msgsnd(q, 1, big, 100, 0), 0);
	want("1 more", pi_msgsnd(q, 1, big, 1, PF_NONBLOCK), EAGAIN);
	want("more than it ever takes", pi_msgsnd(q, 1, big, 101, 0), EINVAL);
	want("... nonblocking", pi_msgsnd(q, 1, big, 101, PF_NONBLOCK), EINVAL);
	want("out", pi_msgrcv(q, 0, big, sizeof(big), 0, &len, &found) || len != 100, 0);
	want("more than it ever takes, while it is empty", pi_msgsnd(q, 1, big, 101, 0), EINVAL);
	st.qbytes = limit(PI_LIMIT_MSG_QUEUE) + 1;
	want("too much", pi_msgctl(q, PI_SET, &st, sizeof(st), 0), EINVAL);
	st.qbytes = limit(PI_LIMIT_MSG_QUEUE);
	want("the most", pi_msgctl(q, PI_SET, &st, sizeof(st), 0), 0);
	want("the longest message", pi_msgsnd(q, 1, big, limit(PI_LIMIT_MSG_SIZE), 0), 0);
	want("... comes, to all the memory there is", pi_msgrcv(q, 0, big, __builtin_wasm_memory_size(0) * 65536 - (uint32_t)big, 0, &len, &found) || len != limit(PI_LIMIT_MSG_SIZE), 0);
	want("remove", pi_msgctl(q, PI_RMID, 0, 0, 0) || pi_msgctl(p, PI_RMID, 0, 0, 0), 0);

	// By key.
	want("none", queue(0x4b1, 0, 0), -ENOENT);
	want("made", (q = queue(0x4b1, PF_CREATE | PF_EXCL, 0600)) >= 0, 1);
	want("found", queue(0x4b1, 0, 0) == q && queue(0x4b1, PF_CREATE, 0777) == q, 1);
	want("one alone", queue(0x4b1, PF_CREATE | PF_EXCL, 0600), -EEXIST);
	want("its key", pi_msgctl(q, PI_STAT, &st, sizeof(st), &n_) || st.perm.key != 0x4b1, 0);
	want("remove", pi_msgctl(q, PI_RMID, OUTSIDE, 5, 0), 0);
	want("a new one", (p = queue(0x4b1, PF_CREATE, 0600)) >= 0 && p != q, 1);
	want("the old id", give(q, 1, "x"), EINVAL);
	want("remove", pi_msgctl(p, PI_RMID, 0, 0, 0), 0);
	return done("msg");
}

static int32_t op1(int32_t id, uint32_t num_, int32_t by, uint32_t flags, uint64_t ns)
{
	return pi_semop(id, &(struct pi_sembuf){ num_, by, flags }, 1, ns);
}
static int32_t op2(int32_t id, struct pi_sembuf a, struct pi_sembuf b, uint64_t ns)
{
	return pi_semop(id, (struct pi_sembuf[]){ a, b }, 2, ns);
}
#define OP(...) ((struct pi_sembuf){ __VA_ARGS__ })
static int are(int32_t id, uint32_t a, uint32_t b, uint32_t c)
{
	return at(id, 0).value == a && at(id, 1).value == b && at(id, 2).value == c;
}
static int do_set(void)
{
	static struct pi_sembuf many[500];
	const uint32_t most = limit(PI_LIMIT_SEM_VALUE);
	struct pi_semid st;
	struct pp_start_info me;
	int32_t s, t;
	uint64_t ns;
	int64_t now = clock_(CLOCK_REALTIME) / 1000000000;

	pp_start_info(&me, sizeof(me), &n_);
	want("none", set(0x4b2, 0, 0, 0), -ENOENT);
	want("made", (s = set(0x4b2, 3, PF_CREATE | PF_EXCL, 0640)) >= 0, 1);
	want("one alone", set(0x4b2, 3, PF_CREATE | PF_EXCL, 0600), -EEXIST);
	want("found", set(0x4b2, 0, 0, 0) == s && set(0x4b2, 2, PF_CREATE, 0777) == s, 1);
	want("not as many", set(0x4b2, 4, 0, 0), -EINVAL);
	want("two of no key", (t = set(0, 1, 0, 0600)) >= 0 && t != s, 1);
	want("remove", pi_semctl(t, PI_RMID, 0, 0, 0), 0);
	want("stat", pi_semctl(s, PI_STAT, &st, sizeof(st), &n_) || n_ != sizeof(st), 0);
	want("a new one", st.perm.key == 0x4b2 && st.perm.mode == 0640 && st.perm.uid == me.euid && st.perm.cgid == me.egid && st.nsems == 3 && !st.zero && !st.otime && st.ctime >= now - 1, 1);
	want("each 0", are(s, 0, 0, 0) && !at(s, 0).pid && !at(s, 0).ncnt && !at(s, 0).zcnt, 1);
	st.perm.mode = 0604;
	want("set", pi_semctl(s, PI_SET, &st, sizeof(st), 0) || pi_semctl(s, PI_STAT, &st, sizeof(st), &n_) || st.perm.mode != 0604, 0);

	want("semset", pi_semset(s, 0, (uint32_t[]){ 3, 0, 5 }, 3), 0);
	want("... all", are(s, 3, 0, 5), 1);
	want("... from 1 on", pi_semset(s, 1, (uint32_t[]){ 1, most }, 2) || !are(s, 3, 1, most), 0);
	want("too much: none", pi_semset(s, 1, (uint32_t[]){ 7, most + 1 }, 2), ERANGE);
	want("... of all", pi_semset(s, 0, (uint32_t[]){ 7, 7, 65536 }, 3), ERANGE);
	want("beyond the end", pi_semset(s, 1, (uint32_t[]){ 7, 7, 7 }, 3), EINVAL);
	want("... far", pi_semset(s, ~0u, (uint32_t[]){ 7, 7, 7 }, 2), EINVAL);
	want("at the end", pi_semset(s, 3, (uint32_t[]){ 7 }, 1), EINVAL);
	want("as they were", are(s, 3, 1, most), 1);
	want("semval beyond", pi_semval(s, 3, 0, 0, &n_), EINVAL);
	want("... far", pi_semval(s, 0x80000000u, 0, 0, &n_), EINVAL);
	want("who", at(s, 0).pid, me.pid);

	want("semset", pi_semset(s, 0, (uint32_t[]){ 3, 0, 5 }, 3), 0);
	want("all of it or none", op2(s, OP(0, -1), OP(1, -1), 0), ETIMEDOUT);
	want("... none", are(s, 3, 0, 5), 1);
	want("... all, in their order", op2(s, OP(1, 1), OP(1, -1), 0), 0);
	want("... and not in another", op2(s, OP(1, -1), OP(1, 1), 0), ETIMEDOUT);
	want("one twice", op2(s, OP(0, -1), OP(0, -2), 0) || !are(s, 0, 0, 5), 0);
	want("0 is there", op1(s, 0, 0, 0, 0), 0);
	want("0 is not", op1(s, 2, 0, 0, 0), ETIMEDOUT);
	want("0 is not, nonblocking", op1(s, 2, 0, PF_NONBLOCK, POSIX_FOREVER), EAGAIN);
	want("otime", pi_semctl(s, PI_STAT, &st, sizeof(st), &n_) || st.otime < now - 1, 0);
	want("no such one", op1(s, 3, 1, 0, 0), EFBIG);
	want("... far", op1(s, 65536, 1, 0, 0), EFBIG);
	want("too much", op1(s, 2, most, 0, 0), ERANGE);
	want("... in two", op2(s, OP(1, most), OP(1, 1), 0), ERANGE);
	want("... far", op1(s, 0, 0x7fffffff, 0, 0), ERANGE);
	want("... after one that has to wait", op2(s, OP(0, -1), OP(1, 40000), 0), ETIMEDOUT);
	want("less than there ever is", op1(s, 2, INT32_MIN, 0, 0), ETIMEDOUT);
	want("... nonblocking", op1(s, 2, -40000, PF_NONBLOCK, 0), EAGAIN);
	want("the most there is", op1(s, 1, most, 0, 0) || op1(s, 1, -(int32_t)most, 0, 0), 0);
	want("as they were", are(s, 0, 0, 5), 1);
	ns = clock_(CLOCK_MONOTONIC);
	want("some time", op1(s, 0, -1, 0, 30 * MS), ETIMEDOUT);
	ns = clock_(CLOCK_MONOTONIC) - ns;
	want("... waited", ns >= 29 * MS && ns < 10000 * MS, 1);
	// Which of two would wait: only that one's flag counts.
	want("the first, with the flag", op2(s, OP(0, -1, PF_NONBLOCK), OP(1, -1), 0), EAGAIN);
	want("the first, without", op2(s, OP(0, -1), OP(1, -1, PF_NONBLOCK), 0), ETIMEDOUT);
	want("the second, with the flag", op2(s, OP(2, -1), OP(1, -1, PF_NONBLOCK), 0), EAGAIN);
	want("... with time", op2(s, OP(2, -1), OP(1, -1, PF_NONBLOCK), 50 * MS), EAGAIN);
	want("... for ever", op2(s, OP(2, -1), OP(1, -1, PF_NONBLOCK), POSIX_FOREVER), EAGAIN);
	want("the second, without", op2(s, OP(2, -1, PF_NONBLOCK), OP(1, -1), 0), ETIMEDOUT);
	want("... with time", op2(s, OP(2, -1, PF_NONBLOCK), OP(1, -1), 20 * MS), ETIMEDOUT);
	want("for 0, the first", op2(s, OP(2, 0, PF_NONBLOCK), OP(1, 0), 0), EAGAIN);
	want("for 0, the second", op2(s, OP(1, 0, PF_NONBLOCK), OP(2, 0), 0), ETIMEDOUT);
	want("as they were", are(s, 0, 0, 5), 1);
	for (int i = 0; i < 500; i++)
		many[i] = OP(1, i & 1 ? -1 : 1, i == 399 ? PF_NONBLOCK : 0);
	want("as many as may be", pi_semop(s, many, limit(PI_LIMIT_SEMS) < 500 ? limit(PI_LIMIT_SEMS) : 500, 0), 0);
	many[399].op = -2;
	want("... one of them", pi_semop(s, many, 500, 0), EAGAIN);
	want("remove", pi_semctl(s, PI_RMID, 0, 0, 0), 0);
	want("it is gone", op1(s, 0, 0, 0, 0), EINVAL);
	return done("set");
}

/* ------------------------------ two processes ----------------------------- */

static void nap(uint32_t ms)
{
	usleep(ms * 1000);
}
/* Until a child waits: `waits` counts those. */
#define UNTIL(cond) do { for (int i_ = 0; !(cond) && i_ < 2000; i_++) nap(5); want(#cond, !!(cond), 1); } while (0)

/* The second process: argv[2] says what it does. Its exit code is 0, or how many checks failed, or what the parent looks for. */
static int do_child(const char *what, const char *a, const char *b)
{
	int32_t s, q, id = a ? atoi(a) : 0, found;
	uint32_t len, pr;
	char text[64];

	if (!strcmp(what, "notify")) {
		q = mq("/note", PF_READ | PF_WRITE, 0, 0, 0);
		want("asked by another", pi_mq_notify(q, RT, 0), EBUSY);
		want("not this one's to end", pi_mq_notify(q, PI_NOTIFY_NONE, 0) || pi_mq_notify(q, RT, 0) != EBUSY, 0);
		want("send", put(q, "child", 1), 0);
		return fails;
	}
	if (!strcmp(what, "words")) {
		s = sem("/ready", 0, 0, 0);
		q = mq("/words", PF_WRITE, 0, 0, 0);
		want("wait", pi_sem_wait(s, 0, POSIX_FOREVER), 0);
		want("words", put(q, "later", 1) || put(q, "first", 2), 0);
		want("typed", pi_msgsnd(queue(0x4b3, 0, 0), 7, "typed", 5, 0), 0);
		want("give", op1(set(0x4b3, 0, 0, 0), 0, 2, 0, POSIX_FOREVER), 0);
		return fails;
	}
	if (!strcmp(what, "receive")) /* a descriptor from the parent */
		return !next(id, b, 3);
	if (!strcmp(what, "receive2"))
		return !next(mq("/words", PF_READ, 0, 0, 0), a, 0);
	if (!strcmp(what, "nosem"))
		return value(id) == -EINVAL ? 0 : 1;
	if (!strcmp(what, "op")) /* waits for num 1 (or for 0 of num 0), and says how it ended */
		return op1(id, *b == 'z' ? 0 : 1, *b == 'z' ? 0 : -1, 0, POSIX_FOREVER);
	if (!strcmp(what, "msgrcv"))
		return pi_msgrcv(id, 9, text, sizeof(text), 0, &len, &found);
	if (!strcmp(what, "msgsnd"))
		return pi_msgsnd(id, 9, text, 60, 0);
	if (!strcmp(what, "undo")) {
		want("take", op1(id, 0, -2, PI_UNDO, 0) || op1(id, 1, 3, PI_UNDO, 0), 0);
		if (*b == 'k')
			nap(30000);
		return fails;
	}
	if (!strcmp(what, "undone")) { /* after an exec: the parent looks, and then it ends */
		nap(300);
		return 0;
	}
	if (!strcmp(what, "undoexec")) {
		want("take", op1(id, 0, -2, PI_UNDO, 0), 0);
		s = sem("/ex", PF_CREATE, 0600, 1);
		const char *argv[] = { self, "child", "execed", a, num(s), 0 };
		want("exec", pp_exec(&(struct pp_spawn){ .path = self, .argv = argv, .actions = &(struct pp_action){ .op = PP_CLOSE, .fd = 200 }, .n_actions = 1 }, sizeof(struct pp_spawn)), 0);
		return 1;
	}
	if (!strcmp(what, "execed")) {
		want("no semaphore of that number", value(atoi(b)), -EINVAL);
		want("nothing undone yet", at(id, 0).value, 3);
		return fails;
	}
	if (!strcmp(what, "wake")) { /* signals its parent, which waits, after a while */
		nap(id);
		int32_t to = -1;
		want("getppid", pp_getppid(&to), 0);
		want("kill", pp_kill(to, USR1), 0);
		return fails;
	}
	if (!strcmp(what, "turns")) {
		int32_t mine = sem("/ping", 0, 0, 0), theirs = sem("/pong", 0, 0, 0);
		for (int i = 0; i < 200; i++)
			if (pi_sem_wait(mine, 0, POSIX_FOREVER) || pi_sem_post(theirs))
				return 1;
		return 0;
	}
	if (!strcmp(what, "count")) {
		s = sem("/ping", 0, 0, 0);
		for (int i = 0; i < 300; i++)
			if (pi_sem_post(s))
				return 1;
		return 0;
	}
	(void)pr;
	return 99;
}

static int do_two(void)
{
	int32_t s, q, w, sv, st, pid, more, s2;
	uint32_t len;
	int32_t type;
	char b[64];

	pi_sem_unlink("/ready"), pi_mq_unlink("/words"), pi_sem_unlink("/ping"), pi_sem_unlink("/pong");
	s = sem("/ready", PF_CREATE | PF_EXCL, 0600, 0);
	q = mq("/words", PF_READ | PF_WRITE | PF_CREATE | PF_EXCL, 0600, 4, 16);
	st = set(0x4b3, 2, PF_CREATE | PF_EXCL, 0600);
	sv = queue(0x4b3, PF_CREATE | PF_EXCL, 0600);
	want("made", s >= 0 && q > 2 && st >= 0 && sv >= 0, 1);
	// Each waits for the other, by every kind.
	pid = start("words", 0, 0, 0, 0);
	nap(100);
	want("post", pi_sem_post(s), 0);
	want("semop", op1(st, 0, -2, 0, POSIX_FOREVER), 0);
	want("by priority", next(q, "first", 2) && next(q, "later", 1), 1);
	want("msgrcv", pi_msgrcv(sv, 0, b, sizeof(b), 0, &len, &type) || len != 5 || type != 7 || memcmp(b, "typed", 5), 0);
	want("the child", ended(pid), 0);
	// A descriptor for a child: only if it is told to have it. And it has no semaphore.
	want("spawn, no descriptor", ended(start("receive", num(q), "x", 0, 0)), 1);
	pid = start("receive", num(q), "for you", &(struct pp_action){ .op = PP_DUP2, .fd = q, .arg = q }, 1);
	nap(50);
	want("send", put(q, "for you", 3), 0);
	want("it has the queue", ended(pid), 0);
	want("no semaphore", ended(start("nosem", num(s), 0, 0, 0)), 0);
	// Who waits for a message has it, and nobody is told.
	want("catch", pp_sigaction(RT, PP_SIG_CATCH, 0), 0);
	struct pp_siginfo si;
	pid = start("receive2", "mine", 0, 0, 0);
	want("ask", pi_mq_notify(q, RT, 8), 0);
	/* Linux shows nobody who waits for a message by name: long enough. */
	nap(700);
	want("send", put(q, "mine", 0), 0);
	want("the child has it", ended(pid), 0);
	want("nobody is told", came(&si, 20 * MS), ETIMEDOUT);
	want("asked still", put(q, "next", 0) || came(&si, FAR) || si.value != 8, 0);
	want("out", next(q, "next", 0), 1);

	// Who waits is counted; a set's removal ends them, and an operation lets them go on.
	want("semset", pi_semset(st, 0, (uint32_t[]){ 1, 0 }, 2), 0);
	pid = start("op", num(st), "one", 0, 0);
	more = start("op", num(st), "zero", 0, 0);
	UNTIL(at(st, 1).ncnt == 1 && at(st, 0).zcnt == 1);
	want("no others", !at(st, 1).zcnt && !at(st, 0).ncnt, 1);
	want("both go on", op2(st, OP(0, -1), OP(1, 1), 0), 0);
	want("one", ended(pid), 0);
	want("the other", ended(more), 0);
	want("counted no more", !at(st, 1).ncnt && !at(st, 0).zcnt && at(st, 1).pid == pid, 1);
	pid = start("op", num(st), "one", 0, 0);
	UNTIL(at(st, 1).ncnt == 1);
	want("remove", pi_semctl(st, PI_RMID, 0, 0, 0), 0);
	want("it is told", ended(pid), EIDRM);
	pid = start("msgrcv", num(sv), 0, 0, 0);
	nap(700);
	want("another type", pi_msgsnd(sv, 8, "x", 1, 0), 0);
	want("remove", pi_msgctl(sv, PI_RMID, 0, 0, 0), 0);
	want("it is told", ended(pid), EIDRM);
	// One that waits for room.
	sv = queue(0, 0, 0600);
	struct pi_msqid ms;
	want("stat", pi_msgctl(sv, PI_STAT, &ms, sizeof(ms), &n_), 0);
	ms.qbytes = 100;
	want("set", pi_msgctl(sv, PI_SET, &ms, sizeof(ms), 0) || pi_msgsnd(sv, 1, b, 60, 0), 0);
	pid = start("msgsnd", num(sv), 0, 0, 0);
	nap(700);
	want("not yet", pi_msgctl(sv, PI_STAT, &ms, sizeof(ms), &n_) || ms.qnum != 1, 0);
	want("room", pi_msgrcv(sv, 0, b, sizeof(b), 0, &len, &type) || type != 1, 0);
	want("it is sent", ended(pid) || pi_msgrcv(sv, 0, b, sizeof(b), 0, &len, &type) || type != 9 || len != 60, 0);
	want("remove", pi_msgctl(sv, PI_RMID, 0, 0, 0), 0);

	// What a process did is undone at its end, also by a signal, but what pi_semset() has set.
	st = set(0, 2, 0, 0600);
	want("semset", pi_semset(st, 0, (uint32_t[]){ 5, 1 }, 2), 0);
	want("undo", ended(start("undo", num(st), "e", 0, 0)), 0);
	want("undone", at(st, 0).value == 5 && at(st, 1).value == 1, 1);
	pid = start("undo", num(st), "k", 0, 0);
	UNTIL(at(st, 0).value == 3 && at(st, 1).value == 4);
	want("semset", pi_semset(st, 1, (uint32_t[]){ 9 }, 1), 0);
	want("kill", pp_kill(pid, 9) || ended(pid) != -9, 0);
	want("undone, but the one that was set", at(st, 0).value == 5 && at(st, 1).value == 9, 1);
	want("remove", pi_semctl(st, PI_RMID, 0, 0, 0), 0);

	// Turns, and two that add at once.
	int32_t ping = sem("/ping", PF_CREATE, 0600, 0), pong = sem("/pong", PF_CREATE, 0600, 0);
	pid = start("turns", 0, 0, 0, 0);
	uint64_t t = clock_(CLOCK_MONOTONIC);
	for (int i = 0; i < 200; i++)
		if (pi_sem_post(ping) || pi_sem_wait(pong, 0, POSIX_FOREVER))
			want("turns", i, 200);
	t = clock_(CLOCK_MONOTONIC) - t;
	fprintf(stderr, "a turn there and back: %llu us\n", (unsigned long long)(t / 200000));
	want("turns", ended(pid) || value(ping) || value(pong), 0);
	pid = start("count", 0, 0, 0, 0);
	more = start("count", 0, 0, 0, 0);
	want("count", ended(pid) || ended(more), 0);
	want("none is lost", value(ping), 600);
	s2 = ping;
	want("end", pi_sem_unlink("/ping") || pi_sem_unlink("/pong") || pi_sem_unlink("/ready") || pi_mq_unlink("/words") || pi_sem_close(s2) || pi_sem_close(pong) || pi_sem_close(s), 0);
	w = 0;
	(void)w;
	return done("two");
}

/* `call`, which waits: EINTR for a SIGUSR1 that comes while it does. */
#define INTERRUPTED(call) do { \
	int32_t pid_ = start("wake", "400", 0, 0, 0); \
	uint64_t t_ = clock_(CLOCK_MONOTONIC), got_ = 0; \
	want(#call, call, EINTR); \
	t_ = clock_(CLOCK_MONOTONIC) - t_; \
	want("it waited", t_ > 100 * MS && t_ < 15000 * MS, 1); \
	want("the signal", pp_sigtake(PP_SIG_ALL, &got_) || got_ != PP_SIGBIT(USR1), 0); \
	want("the child", ended(pid_), 0); \
} while (0)
static int do_signal(void)
{
	int32_t s, q, st, sv, type;
	uint32_t len, pr;
	char b[100] = "";
	uint64_t got;
	struct pi_msqid ms;

	pi_sem_unlink("/sg"), pi_mq_unlink("/sg");
	s = sem("/sg", PF_CREATE, 0600, 0);
	q = mq("/sg", PF_READ | PF_WRITE | PF_CREATE, 0600, 1, 16);
	st = set(0, 1, 0, 0600);
	sv = queue(0, 0, 0600);
	want("catch", pp_sigaction(USR1, PP_SIG_CATCH, 0), 0);
	INTERRUPTED(pi_sem_wait(s, 0, POSIX_FOREVER));
	INTERRUPTED(pi_sem_wait(s, 0, in(FAR)));
	want("nothing was taken", pi_sem_post(s) || value(s) != 1 || pi_sem_wait(s, 0, 0), 0);
	INTERRUPTED(pi_mq_receive(q, b, 16, POSIX_FOREVER, &len, &pr));
	want("send", put(q, "one", 0), 0);
	INTERRUPTED(pi_mq_send(q, "two", 3, 1, in(FAR)));
	want("one is in it", attr(q).curmsgs == 1 && next(q, "one", 0), 1);
	INTERRUPTED(op1(st, 0, -1, 0, FAR));
	INTERRUPTED(pi_msgrcv(sv, 0, b, sizeof(b), 0, &len, &type));
	want("less room", pi_msgctl(sv, PI_STAT, &ms, sizeof(ms), &n_), 0);
	ms.qbytes = 50;
	want("less room", pi_msgctl(sv, PI_SET, &ms, sizeof(ms), 0) || pi_msgsnd(sv, 1, b, 50, 0), 0);
	INTERRUPTED(pi_msgsnd(sv, 1, b, 1, 0));
	want("one is in it", pi_msgctl(sv, PI_STAT, &ms, sizeof(ms), &n_) || ms.qnum != 1, 0);
	// A signal from before ends the next call that would wait, and one only, and none that need not.
	struct pp_start_info me;
	want("start_info", pp_start_info(&me, sizeof(me), &n_), 0);
	want("kill", pp_kill(me.pid, USR1), 0);
	want("no wait", pi_sem_post(s) || pi_sem_wait(s, 0, POSIX_FOREVER), 0);
	want("a wait", pi_sem_wait(s, 0, POSIX_FOREVER), EINTR);
	want("the next", pi_sem_wait(s, 0, in(20 * MS)), ETIMEDOUT);
	want("take", pp_sigtake(PP_SIG_ALL, &got) || got != PP_SIGBIT(USR1), 0);
	// Not one that is held back.
	want("block", pp_sigmask(PP_SIG_BLOCK, PP_SIGBIT(USR1), &got) || pp_kill(me.pid, USR1), 0);
	want("held back", op1(st, 0, -1, 0, 30 * MS), ETIMEDOUT);
	want("end", pi_sem_unlink("/sg") || pi_mq_unlink("/sg") || pi_semctl(st, PI_RMID, 0, 0, 0) || pi_msgctl(sv, PI_RMID, 0, 0, 0), 0);
	return done("signal");
}

static int do_exec(void)
{
	int32_t st = set(0, 1, 0, 0600), s = sem("/ex", PF_CREATE, 0600, 1);
	const char *argv[] = { "none", 0 };

	want("semset", pi_semset(st, 0, (uint32_t[]){ 5 }, 1), 0);
	want("one that fails", pp_exec(&(struct pp_spawn){ .path = "/none", .argv = argv, .actions = &(struct pp_action){ .op = PP_CLOSE, .fd = 200 }, .n_actions = 1 }, sizeof(struct pp_spawn)), ENOENT);
	want("... leaves a semaphore", value(s), 1);
	want("a child that goes on as another program", ended(start("undoexec", num(st), 0, 0, 0)), 0);
	want("undone at its end", at(st, 0).value, 5);
	want("the semaphore goes on", value(s), 1);
	want("end", pi_sem_unlink("/ex") || pi_semctl(st, PI_RMID, 0, 0, 0), 0);
	return done("exec");
}

/* -------------------------------- two users ------------------------------- */

enum { SHUT = 0x7001, OPEN, READS_ = 0x7003, WRITES_ = 0x7004 };
static int do_make(void)
{
	int32_t s, q;

	want("a closed queue", (q = mq("/shut", PF_READ | PF_CREATE, 0777, 2, 16)) > 2, 1);
	want("a closed semaphore", (s = sem("/shut", PF_CREATE, 0777, 3)) >= 0, 1);
	want("chmod", pf_fchmod(q, 0644), 0);
	want("one that all may read", (s = sem("/half", PF_CREATE, 0777, 3)) >= 0 && !pf_chmod(PF_CWD, "/dev/shm/sem.half", 0644), 1);
	want("one for all", (s = sem("/open", PF_CREATE, 0600, 3)) >= 0 && !pf_chmod(PF_CWD, "/dev/shm/sem.open", 0666), 1);
	want("sets", set(SHUT, 1, PF_CREATE, 0700) >= 0 && set(OPEN, 2, PF_CREATE, 0666) >= 0 && set(READS_, 1, PF_CREATE, 0644) >= 0 && set(WRITES_, 2, PF_CREATE, 0622) >= 0, 1);
	want("queues", queue(SHUT, PF_CREATE, 0700) >= 0 && queue(OPEN, PF_CREATE, 0666) >= 0 && queue(READS_, PF_CREATE, 0644) >= 0 && queue(WRITES_, PF_CREATE, 0622) >= 0, 1);
	// 0777 less a umask of 027: which takes nothing of System V's.
	struct pf_stat st = { 0 };
	want("the umask", pf_stat(PF_CWD, "/dev/shm/sem.shut", 0, &st, sizeof(st), &n_) || (st.mode & 07777) != 0750, 0);
	struct pi_semid ss;
	want("... not for these", pi_semctl(set(OPEN, 0, 0, 0), PI_STAT, &ss, sizeof(ss), &n_) || ss.perm.mode != 0666, 0);
	// Another one's is root's to use as its own, too.
	return done("make");
}
static int do_gone(void)
{
	want("names", pi_mq_unlink("/shut") || pi_sem_unlink("/shut") || pi_sem_unlink("/half") || pi_sem_unlink("/open"), 0);
	for (uint32_t key = SHUT; key <= WRITES_; key++)
		want("keys", pi_semctl(set(key, 0, 0, 0), PI_RMID, 0, 0, 0) || pi_msgctl(queue(key, 0, 0), PI_RMID, 0, 0, 0), 0);
	return done("gone");
}
static int do_user(void)
{
	int32_t q, s, id, found;
	uint32_t len;
	struct pi_msqid ms = { 0 };
	struct pi_semid ss = { 0 };
	struct pp_start_info me;

	pp_start_info(&me, sizeof(me), &n_);
	want("to send", mq("/shut", PF_WRITE, 0, 0, 0), -EACCES);
	want("both", mq("/shut", PF_READ | PF_WRITE | PF_CREATE, 0600, 1, 1), -EACCES);
	want("one alone", mq("/shut", PF_WRITE | PF_CREATE | PF_EXCL, 0600, 1, 1), -EEXIST);
	want("to receive", (q = mq("/shut", PF_READ, 0, 0, 0)) > 2 && attr(q).maxmsg == 2, 1);
	want("unlink", pi_mq_unlink("/shut"), EACCES);
	want("sem", sem("/shut", 0, 0, 0), -EACCES);
	want("sem, one alone", sem("/shut", PF_CREATE | PF_EXCL, 0600, 0), -EEXIST);
	want("sem, to read is not enough", sem("/half", PF_READ, 0, 0), -EACCES);
	want("sem for all", (s = sem("/open", 0, 0, 0)) >= 0 && !pi_sem_wait(s, 0, 0) && !pi_sem_post(s) && value(s) == 3, 1);
	want("sem, unlink", pi_sem_unlink("/open"), EACCES);
	want("sem, unlink a closed one", pi_sem_unlink("/shut"), EACCES);
	want("sem, none", pi_sem_unlink("/nobody"), ENOENT);
	// Its own.
	want("its own queue", (q = mq("/users", PF_READ | PF_WRITE | PF_CREATE, 0600, 2, 16)) > 2 && !put(q, "x", 0) && !pi_mq_unlink("/users"), 1);
	want("its own semaphore", (s = sem("/users", PF_CREATE, 0600, 1)) >= 0 && !pi_sem_unlink("/users"), 1);
	// One that its mode closes to its maker too, but for the opening that made it.
	want("a queue for nobody", (q = mq("/users", PF_READ | PF_WRITE | PF_CREATE, 0, 2, 16)) > 2 && !put(q, "x", 0) && next(q, "x", 0), 1);
	want("... not again", mq("/users", PF_READ, 0, 0, 0), -EACCES);
	want("a semaphore for nobody", (s = sem("/users", PF_CREATE, 0400, 1)) >= 0 && !pi_sem_post(s) && value(s) == 2, 1);
	want("... not again", sem("/users", 0, 0, 0), -EACCES);
	want("... removed", pi_mq_unlink("/users") || pi_sem_unlink("/users"), 0);
	want("more than a user has room for", mq("/users", PF_READ | PF_CREATE, 0600, 10, 8192) > 2 || !pi_mq_unlink("/none"), 1);
	pi_mq_unlink("/users");

	// By key: the mode asked for is what it is going to do.
	want("queue", queue(SHUT, 0, 0400), -EACCES);
	want("set", set(SHUT, 0, 0, 0200), -EACCES);
	want("queue, nothing asked for", (id = queue(SHUT, 0, 0)) >= 0, 1);
	want("... to send", pi_msgsnd(id, 1, "x", 1, PF_NONBLOCK), EACCES);
	want("... to receive", pi_msgrcv(id, 0, 0, 0, PF_NONBLOCK, &len, &found), EACCES);
	want("... stat", pi_msgctl(id, PI_STAT, &ms, sizeof(ms), &n_), EACCES);
	want("... set", pi_msgctl(id, PI_SET, &ms, sizeof(ms), 0), EPERM);
	want("... remove", pi_msgctl(id, PI_RMID, 0, 0, 0), EPERM);
	want("set, nothing asked for", (id = set(SHUT, 1, 0, 0)) >= 0, 1);
	want("... op", op1(id, 0, 1, 0, 0), EACCES);
	want("... op 0", op1(id, 0, 0, 0, 0), EACCES);
	want("... val", pi_semval(id, 0, 0, 0, &n_), EACCES);
	want("... set", pi_semset(id, 0, (uint32_t[]){ 1 }, 1), EACCES);
	want("... stat", pi_semctl(id, PI_STAT, &ss, sizeof(ss), &n_), EACCES);
	want("... set", pi_semctl(id, PI_SET, &ss, sizeof(ss), 0), EPERM);
	want("... remove", pi_semctl(id, PI_RMID, 0, 0, 0), EPERM);
	// The right to execute says nothing.
	want("queue for all", queue(OPEN, 0, 0777) == queue(OPEN, PF_CREATE, 0) && queue(OPEN, 0, 0) >= 0, 1);
	want("set for all", set(OPEN, 2, PF_CREATE, 0777) == set(OPEN, 0, 0, 0), 1);
	want("... one alone", queue(OPEN, PF_CREATE | PF_EXCL, 0777), -EEXIST);
	want("to read, not to write", set(READS_, 0, 0, 0200), -EACCES);
	id = set(READS_, 0, 0, 0400);
	want("... op 0", op1(id, 0, 0, 0, 0), 0);
	want("... op 1", op1(id, 0, 1, 0, 0), EACCES);
	want("... val", pi_semval(id, 0, 0, 0, &n_), 0);
	want("... set", pi_semset(id, 0, (uint32_t[]){ 1 }, 1), EACCES);
	want("queue to read", pi_msgrcv(queue(READS_, 0, 0444), 0, 0, 0, PF_NONBLOCK, &len, &found), ENOMSG);
	want("... not to write", pi_msgsnd(queue(READS_, 0, 0), 1, 0, 0, PF_NONBLOCK), EACCES);
	id = set(WRITES_, 0, 0, 0);
	want("to write, not to read: op", op1(id, 0, 1, 0, 0), 0);
	want("... which waits", op2(id, OP(0, -1), OP(1, -1, PF_NONBLOCK), 0), EAGAIN);
	want("... op 0", op1(id, 1, 0, 0, 0), EACCES);
	want("... set one", pi_semset(id, 1, (uint32_t[]){ 4 }, 1), 0);
	want("... set all", pi_semset(id, 0, (uint32_t[]){ 0, 0 }, 2), 0);
	want("... beyond", pi_semset(id, 1, (uint32_t[]){ 0, 0 }, 2), EINVAL);
	want("... val", pi_semval(id, 0, 0, 0, &n_), EACCES);
	id = queue(WRITES_, 0, 0222);
	want("queue to write", pi_msgsnd(id, 1, 0, 0, PF_NONBLOCK), 0);
	want("... too long for it", pi_msgsnd(id, 1, "x", limit(PI_LIMIT_MSG_QUEUE) + 1, PF_NONBLOCK), EINVAL);
	// Its own: less of it, but no more without the privilege.
	id = queue(0, 0, 0600);
	want("its own", pi_msgctl(id, PI_STAT, &ms, sizeof(ms), &n_) || ms.perm.uid != me.euid, 0);
	uint32_t was = ms.qbytes;
	want("... as it is", pi_msgctl(id, PI_SET, &ms, sizeof(ms), 0), 0);
	ms.qbytes = was / 2;
	want("... less", pi_msgctl(id, PI_SET, &ms, sizeof(ms), 0), 0);
	ms.qbytes = was;
	want("... more", pi_msgctl(id, PI_SET, &ms, sizeof(ms), 0), EPERM);
	ms.qbytes = was / 2;
	ms.perm.uid = 12345;
	want("... given away", pi_msgctl(id, PI_SET, &ms, sizeof(ms), 0), 0);
	want("... its maker's still", pi_msgctl(id, PI_STAT, &ms, sizeof(ms), &n_) || ms.perm.uid != 12345 || ms.perm.cuid != me.euid, 0);
	want("... remove", pi_msgctl(id, PI_RMID, 0, 0, 0), 0);
	return done("user");
}

/* A native program has a queue and a semaphore of these names, as glibc lays it out: it posts, sends and looks. */
static int do_host(const char *a, const char *b)
{
	int32_t s = sem(a, PF_CREATE, 0600, 5), q = mq(b, PF_WRITE | PF_CREATE, 0640, 3, 100);

	want("both", s >= 0 && q > 2 && !pi_sem_post(s) && !put(q, "hello", 4), 1);
	return done("host");
}

int main(int argc, char **argv)
{
	const char *mode = argc > 1 ? argv[1] : "";

	self = argv[0];
#define MODE(name, call) if (!strcmp(mode, name)) return call
	if (!strcmp(mode, "child") && argc > 2) {
		int n = do_child(argv[2], argc > 3 ? argv[3] : 0, argc > 4 ? argv[4] : 0);
		return n > 125 ? 125 : n;
	}
	MODE("limits", do_limits());
	MODE("refused", do_refused());
	MODE("mq", do_mq());
	MODE("notify", do_notify());
	MODE("sem", do_sem());
	MODE("msg", do_msg());
	MODE("set", do_set());
	MODE("two", do_two());
	MODE("signal", do_signal());
	MODE("exec", do_exec());
	MODE("make", do_make());
	MODE("gone", do_gone());
	MODE("user", do_user());
	if (argc > 3)
		MODE("host", do_host(argv[2], argv[3]));
	return 2;
}

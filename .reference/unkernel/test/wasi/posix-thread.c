// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The threads' section of posix.h, and what the processes' one says of
// threads: signals for one, thread_interrupt, waiting for a word, clocks,
// schedules, robust lists, and how a thread ends, the first one too. Without a
// C library, as zig's has no threads (and so it is this file that
// makes a thread's stack). Built twice by test/wasi-binfmt.ts, which runs and
// judges it by the part that argv[1] names: with ALONE for a program that has
// no threads, on both ways to pass requests, and else for wasi-threads. A third
// time with FORK, for Binaryen's Asyncify, which takes no exceptions.
#include <stddef.h>
#include <stdint.h>
#include "posix.h"

#define WASI(name) __attribute__((import_module("wasi_snapshot_preview1"), import_name(name)))
WASI("args_get") int32_t args_get(char **, char *);
WASI("fd_write") int32_t fd_write(int32_t, const void *, uint32_t, uint32_t *);
WASI("fd_read") int32_t fd_read(int32_t, const void *, uint32_t, uint32_t *);
WASI("clock_time_get") int32_t clock_time_get(uint32_t, uint64_t, uint64_t *);
WASI("clock_res_get") int32_t clock_res_get(uint32_t, uint64_t *);
WASI("poll_oneoff") int32_t poll_oneoff(const void *, void *, uint32_t, uint32_t *);
WASI("proc_exit") _Noreturn void proc_exit(int32_t);

enum { EAGAIN = 6, EFAULT = 21, EINTR = 27, EINVAL = 28, EPERM = 63, ESRCH = 71, ETIMEDOUT = 73 };
enum { USR1 = 10, USR2 = 12, ALRM = 14, TERM = 15, RT = 40 };
#define MS 1000000ull
#define OUTSIDE ((void *)0xfffffff0u)
#define LOAD(p) __atomic_load_n(p, __ATOMIC_SEQ_CST)
#define STORE(p, v) __atomic_store_n(p, v, __ATOMIC_SEQ_CST)

/* wasm-ld's memory.fill and memory.copy need none of these, but the compiler may still call them. */
void *memset(void *to, int c, size_t n)
{
	for (volatile char *p = to; n--;)
		*p++ = c;
	return to;
}
void *memcpy(void *restrict to, const void *restrict from, size_t n)
{
	const char *f = from;

	for (volatile char *p = to; n--;)
		*p++ = *f++;
	return to;
}

static void say(const char *text)
{
	struct { const char *at; uint32_t n; } all = { text, 0 };
	uint32_t done;

	while (text[all.n])
		all.n++;
	fd_write(1, &all, 1, &done);
}
static int32_t failures;
static void want(int line, const char *what, int64_t got, int64_t expect)
{
	char num[24], *p = num + sizeof(num);
	int64_t each[] = { expect, got, line };

	if (got == expect)
		return;
	__atomic_fetch_add(&failures, 1, __ATOMIC_SEQ_CST);
	say(what);
	for (int i = 2; i >= 0; i--) {
		uint64_t v = each[i] < 0 ? -(uint64_t)each[i] : (uint64_t)each[i];

		p = num + sizeof(num);
		*--p = 0;
		do
			*--p = '0' + v % 10;
		while (v /= 10);
		if (each[i] < 0)
			*--p = '-';
		say(i == 2 ? ", line " : i ? ": " : ", want ");
		say(p);
	}
	say("\n");
}
#define WANT(got, expect) want(__LINE__, #got, got, expect)

static uint64_t now(uint32_t clock)
{
	uint64_t ns = 0;

	return clock_time_get(clock, 1, &ns) ? 0 : ns;
}
static uint64_t cpu(int32_t tid)
{
	uint64_t ns = 0;

	return ph_cputime(tid, &ns) ? 0 : ns;
}
/* poll_oneoff() of one clock, relative, or of one descriptor to read. */
struct sub { uint64_t userdata, tag; uint32_t id; uint64_t timeout, precision, flags; };
_Static_assert(sizeof(struct sub) == 48, "layout");
static int32_t nap(uint64_t ns)
{
	struct sub s = { .id = 1, .timeout = ns };
	uint64_t ev[4];
	uint32_t n;

	return poll_oneoff(&s, ev, 1, &n);
}
static int readable(int32_t fd)
{
	struct sub s[2] = { { .tag = 1, .id = fd }, { .id = 1, .timeout = 0, .userdata = 1 } };
	uint64_t ev[8];
	uint32_t n = 0;

	return !poll_oneoff(s, ev, 2, &n) && ev[0] == 0;
}
static uint64_t taken(uint64_t mask)
{
	uint64_t got = 0;

	return pp_sigtake(mask, &got) ? ~0ull : got;
}
static uint64_t mask(uint32_t how, uint64_t set)
{
	uint64_t old = 0;

	WANT(pp_sigmask(how, set, &old), 0);
	return old;
}
static int32_t self(void)
{
	int32_t tid = 0;

	return ph_self(&tid) ? -1 : tid;
}
static int32_t schedule(int32_t tid)
{
	uint32_t policy = 9;
	int32_t priority = 9, e = ph_getscheduler(tid, &policy, &priority);

	return e ? -e : (int32_t)policy * 100 + priority;
}
static struct pp_siginfo si;
static uint32_t known;
static int32_t sigwait(uint64_t set, uint64_t ns)
{
	return pp_sigwait(set, ns, &si, sizeof(si), &known);
}

#ifdef FORK
#define guarded down
__attribute__((noinline)) void down(uint32_t *word, int depth);
#else
/* A call inside of what catches every exception, as a destructor's: thread_exit is none that it sees. */
__asm__(
	".functype down (i32, i32) -> ()\n"
	".functype handled () -> ()\n"
	".globl guarded\n.type guarded,@function\n"
	"guarded:\n"
	".functype guarded (i32, i32) -> ()\n"
	"try\nlocal.get 0\nlocal.get 1\ncall down\ncatch_all\ncall handled\nend_try\nend_function\n");
void guarded(uint32_t *word, int depth);
void handled(void) { WANT(1, 0); }
#endif
/* Ends this thread from below `depth` calls. */
__attribute__((noinline)) void down(uint32_t *word, int depth)
{
	volatile char room[64];

	room[depth % 64] = 1;
	if (depth > 0)
		guarded(word, depth - 1);
	else {
		WANT(ph_exit((uint32_t *)((char *)room + 1)), EINVAL);
		WANT(ph_exit(OUTSIDE), EFAULT);
		WANT(ph_exit(word), 5);
	}
	WANT(room[0], 77);
}

static uint32_t word;
static int32_t the_pid;

/* The process's schedule, as pp_getscheduler() has it. */
static int32_t process_schedule(void)
{
	uint32_t policy = 9;
	int32_t priority = 9, e = pp_getscheduler(0, &policy, &priority);

	return e ? -e : (int32_t)policy * 100 + priority;
}
/* Computes until `*at` is 1, for some seconds at most: without a call. */
static int32_t computes_until(uint32_t *at)
{
	volatile uint32_t x = 1;

	for (uint32_t i = 0; i < 2000000000u && !LOAD(at); i++)
		x = x * 1664525 + 1013904223;
	return LOAD(at);
}

#ifdef ALONE
static void burn(uint64_t ns)
{
	volatile uint32_t x = 1;

	for (uint64_t t = now(1); now(1) - t < ns;)
		for (int i = 0; i < 1000; i++)
			x = x * 1664525 + 1013904223;
}
static const char *names[] = { "thread_self", "thread_kill", "thread_interrupt", "thread_wait", "thread_wake", "thread_cputime", "thread_getscheduler", "thread_setscheduler",
	"thread_exit", "thread_robust", "PH_WAITERS", "PH_OWNER_DIED" };

/* What a program without another thread is told. */
static void alone(int32_t pid)
{
	const int32_t me = self();
	uint32_t has, woken = 7;
	uint64_t t, ns;
	int32_t fd = -1;

	for (unsigned i = 0; i < sizeof(names) / sizeof(*names); i++)
		WANT(posix_has(names[i], &has) || has != 1, 0);
	WANT(me, pid);
	WANT(ph_self(0), EFAULT);
	WANT(ph_self(OUTSIDE), EFAULT);

	/* Whom, and what. */
	WANT(ph_kill(me, 0), 0);
	WANT(ph_kill(1, 0), ESRCH);
	WANT(ph_kill(0, 0), ESRCH);
	WANT(ph_kill(-1, USR1), ESRCH);
	WANT(ph_kill(me, 65), EINVAL);
	WANT(ph_kill(1, 33), EINVAL);
	WANT(ph_interrupt(1), ESRCH);
	WANT(ph_interrupt(0), ESRCH);

	/* One caught: noted when the call returns, and it ends one that waits. */
	WANT(pp_sigaction(USR1, PP_SIG_CATCH, 0) | pp_sigaction(RT, PP_SIG_CATCH, 0) | pp_sigaction(ALRM, PP_SIG_CATCH, 0), 0);
	WANT(pp_sigfd(&fd), 0);
	WANT(readable(fd), 0);
	for (int i = 0; i < 20; i++) {
		WANT(ph_kill(me, USR1), 0);
		WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	}
	for (int i = 0; i < 20; i++) {
		WANT(pp_kill(pid, USR1), 0);
		WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
		WANT(pp_sigqueue(pid, RT, i), 0);
		WANT(taken(PP_SIG_ALL), PP_SIGBIT(RT));
	}
	WANT(ph_kill(me, USR1), 0);
	WANT(readable(fd), 1);
	WANT(nap(10000 * MS), EINTR);
	WANT(nap(1 * MS), 0);
	WANT(sigwait(PP_SIG_ALL, 0) || si.signal != USR1 || si.code != PP_SI_USER || si.pid != pid, 0);
	WANT(readable(fd), 0);
	/* Blocked: not until it is not. */
	WANT(mask(PP_SIG_BLOCK, PP_SIGBIT(USR1)), 0);
	WANT(ph_kill(me, USR1), 0);
	WANT(taken(PP_SIG_ALL), 0);
	WANT(nap(1 * MS), 0);
	mask(PP_SIG_UNBLOCK, PP_SIGBIT(USR1));
	WANT(taken(PP_SIGBIT(RT)), 0);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	/* A real-time one comes as often as it was sent; one to the process is another. */
	WANT(ph_kill(me, RT) | ph_kill(me, RT) | pp_sigqueue(pid, RT, 5), 0);
	WANT(sigwait(PP_SIG_ALL, 0) || si.signal != RT || si.code != PP_SI_USER, 0);
	WANT(sigwait(PP_SIG_ALL, 0) || si.signal != RT || si.code != PP_SI_USER, 0);
	WANT(readable(fd), 1);
	WANT(sigwait(PP_SIG_ALL, 0) || si.signal != RT || si.code != PP_SI_QUEUE || si.value != 5, 0);
	WANT(sigwait(PP_SIG_ALL, 0), ETIMEDOUT);
	/* Ignored after it came: it is no more. */
	WANT(ph_kill(me, USR1) | pp_sigaction(USR1, PP_SIG_IGN, 0), 0);
	WANT(taken(PP_SIG_ALL), 0);
	WANT(readable(fd), 0);
	WANT(ph_kill(me, USR1), 0);
	WANT(pp_sigaction(USR1, PP_SIG_CATCH, 0), 0);
	WANT(taken(PP_SIG_ALL), 0);

	/* The next call that would wait, whichever it is. */
	word = 3;
	WANT(ph_interrupt(me) | ph_interrupt(me), 0);
	WANT(nap(0), 0);
	WANT(ph_wait(&word, 4, POSIX_FOREVER), EAGAIN);
	WANT(ph_wait(&word, 3, 0), ETIMEDOUT);
	WANT(sigwait(PP_SIG_ALL, 0), ETIMEDOUT);
	WANT(ph_wait(&word, 3, 10000 * MS), EINTR);
	WANT(ph_wait(&word, 3, 1 * MS), ETIMEDOUT);
	WANT(ph_interrupt(me), 0);
	WANT(nap(10000 * MS), EINTR);
	WANT(ph_interrupt(me), 0);
	WANT(sigwait(PP_SIG_ALL, 10000 * MS), EINTR);
	WANT(taken(PP_SIG_ALL), 0);

	/* A word. */
	t = now(1);
	WANT(ph_wait(&word, 3, 50 * MS), ETIMEDOUT);
	WANT(now(1) - t >= 49 * MS, 1);
	uint64_t old[2];
	WANT(pp_alarm(50 * MS, 0, old), 0);
	WANT(ph_wait(&word, 3, POSIX_FOREVER), EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(ALRM));
	WANT(ph_wait(0, 0, 0), EFAULT);
	WANT(ph_wait(OUTSIDE, 0, 0), EFAULT);
	WANT(ph_wait((uint32_t *)((char *)&word + 2), 0, 0), EINVAL);
	WANT(ph_wake(&word, 5, &woken) || woken, 0);
	WANT(ph_wake(0, 1, &woken), EFAULT);
	WANT(ph_wake(OUTSIDE, 1, &woken), EFAULT);
	WANT(ph_wake(&word, 1, 0), EFAULT);
	WANT(ph_wake((uint32_t *)((char *)&word + 1), 1, 0), EFAULT);
	WANT(ph_wake((uint32_t *)((char *)&word + 1), 1, &woken), EINVAL);

	/* Its clocks are one, with the time of its calls, and the process's has them too. */
	uint64_t a = cpu(me), p = now(2);
	burn(50 * MS);
	for (int i = 0; i < 50; i++)
		pp_getppid(&fd);
	uint64_t b = now(3), c = now(PH_CLOCK(me)), d = cpu(me), q = now(2);
	WANT(a > 0 && b - a >= 10 * MS, 1);
	WANT(b <= c && c <= d && d - b < 1000 * MS, 1);
	WANT(q > p && q + 2 * MS >= d, 1);
	WANT(clock_res_get(PH_CLOCK(me), &ns) || !ns || ns > 20 * MS, 0);
	WANT(clock_time_get(PH_CLOCK(1), 1, &ns), EINVAL);
	WANT(clock_time_get(PH_CLOCK(0), 1, &ns), EINVAL);
	WANT(clock_time_get(4, 1, &ns), EINVAL);
	WANT(clock_res_get(PH_CLOCK(1), &ns), EINVAL);
	WANT(clock_res_get(PH_CLOCK(0), &ns), EINVAL);
	WANT(ph_cputime(1, &ns), ESRCH);
	WANT(ph_cputime(0, &ns), ESRCH);
	WANT(ph_cputime(-1, &ns), ESRCH);
	WANT(ph_cputime(1, 0), EFAULT);
	struct sub s = { .id = PH_CLOCK(me), .timeout = 0 };
	uint64_t ev[4] = { 0 };
	WANT(poll_oneoff(&s, ev, 1, &known) || (uint16_t)ev[1] != EINVAL, 0);

	/* A list. */
	WANT(ph_robust(0), 0);
	WANT(ph_robust(OUTSIDE), EFAULT);

	/* The end of its only thread is the program's, with status 0. */
	if (!failures)
		say("alone ok\n");
	down(&word, 50);
}

/* Schedules: remembered and checked. `root` has the privilege. */
static void schedules(int root)
{
	const int32_t me = self();
	uint32_t policy = 7;
	int32_t priority = 7;

	WANT(schedule(0), 0);
	WANT(schedule(me), 0);
	WANT(schedule(1), -ESRCH);
	WANT(schedule(-1), -EINVAL);
	WANT(ph_getscheduler(1, 0, &priority), EFAULT);
	WANT(ph_getscheduler(1, &policy, 0), EFAULT);
	WANT(ph_setscheduler(0, 3, 0), EINVAL);
	WANT(ph_setscheduler(0, PP_SCHED_OTHER, 1), EINVAL);
	WANT(ph_setscheduler(0, PP_SCHED_FIFO, 0), EINVAL);
	WANT(ph_setscheduler(0, PP_SCHED_RR, 100), EINVAL);
	WANT(ph_setscheduler(-1, PP_SCHED_OTHER, 0), EINVAL);
	WANT(ph_setscheduler(1, PP_SCHED_FIFO, 1), ESRCH);
	WANT(ph_setscheduler(0, PP_SCHED_OTHER, 0), 0);
	WANT(ph_setscheduler(0, PP_SCHED_FIFO, 9), root ? 0 : EPERM);
	WANT(schedule(me), root ? 109 : 0);
	if (root) {
		/* Down without the privilege, not up, and to no other of the two. */
		WANT(pp_setresuid(PP_KEEP, 65534, PP_KEEP), 0);
		WANT(ph_setscheduler(0, PP_SCHED_FIFO, 10), EPERM);
		WANT(ph_setscheduler(0, PP_SCHED_RR, 1), EPERM);
		WANT(ph_setscheduler(0, PP_SCHED_FIFO, 9), 0);
		WANT(ph_setscheduler(0, PP_SCHED_FIFO, 8), 0);
		WANT(ph_setscheduler(0, PP_SCHED_FIFO, 9), EPERM);
		WANT(schedule(0), 108);
		WANT(ph_setscheduler(0, PP_SCHED_OTHER, 0), 0);
		WANT(schedule(0), 0);
		WANT(pp_setresuid(PP_KEEP, 0, PP_KEEP), 0);
	}
	if (!failures)
		say("schedule ok\n");
}

#else
/* ------------------------------ with threads ------------------------------ */
__attribute__((import_module("wasi"), import_name("thread-spawn"))) int32_t thread_spawn(void *);
#define THREADS 16
#define ONE_STACK 65536
struct start {
	void *stack;
	void (*run)(struct start *);
	uint32_t alive; /* 1 until it is over */
	int32_t tid;
	uint32_t at;    /* how far it is, for the others (step()) */
	int32_t got;
	uint64_t mask, set;
	int leaves;     /* by thread_exit, from below so many calls, or else (-1) it returns */
};
static uint32_t never;
static struct start starts[THREADS];
static char stacks[THREADS][ONE_STACK] __attribute__((aligned(16)));

__asm__(
	".globaltype __stack_pointer, i32\n"
	".functype begin (i32, i32) -> ()\n"
	".globl wasi_thread_start\n.export_name wasi_thread_start, wasi_thread_start\n.type wasi_thread_start,@function\n"
	"wasi_thread_start:\n"
	".functype wasi_thread_start (i32, i32) -> ()\n"
	"local.get 1\ni32.load 0\nglobal.set __stack_pointer\n"
	"local.get 0\nlocal.get 1\ncall begin\nend_function\n");
void begin(int32_t tid, struct start *s)
{
	WANT(self(), tid);
	s->run(s);
	if (s->leaves >= 0)
		down(&s->alive, s->leaves);
	/* As a library that only returns: before its end, and on its stack. */
	STORE(&s->alive, 0);
	__builtin_wasm_memory_atomic_notify((int *)&s->alive, -1);
	ph_wake(&s->alive, ~0u, &(uint32_t){ 0 });
}
static struct start *start(int which, void (*run)(struct start *), int leaves)
{
	struct start *s = &starts[which];

	memset(s, 0, sizeof(*s));
	s->stack = stacks[which] + ONE_STACK;
	s->run = run;
	s->alive = 1;
	s->leaves = leaves;
	int32_t tid = thread_spawn(s);
	WANT(tid > 0, 1);
	if (tid <= 0)
		proc_exit(1);
	s->tid = tid;
	return s;
}
/* In thread_wait or in memory. */
static void join(struct start *s, int in_memory)
{
	while (LOAD(&s->alive))
		if (in_memory)
			__builtin_wasm_memory_atomic_wait32((int *)&s->alive, 1, -1);
		else
			ph_wait(&s->alive, 1, POSIX_FOREVER);
}
static void step(struct start *s, uint32_t at)
{
	STORE(&s->at, at);
	__builtin_wasm_memory_atomic_notify((int *)&s->at, -1);
}
static void reach(struct start *s, uint32_t at)
{
	for (uint32_t is; (is = LOAD(&s->at)) < at;)
		__builtin_wasm_memory_atomic_wait32((int *)&s->at, is, -1);
}
/* ... and then long enough to wait in the call after. */
static void waits(struct start *s, uint32_t at)
{
	reach(s, at);
	__builtin_wasm_memory_atomic_wait32((int *)&never, 0, 100 * MS);
}

/* Signals for one thread, and what ends its calls. */
static int32_t pipe_ends[2];
static void hears(struct start *s)
{
	char c;
	struct { void *at; uint32_t n; } one = { &c, 1 };
	uint32_t n;

	s->mask = mask(PP_SIG_BLOCK, 0);
	step(s, 1);
	s->got = ph_wait(&never, 0, POSIX_FOREVER);
	WANT(s->got, EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	step(s, 2);
	WANT(nap(10000 * MS), EINTR);
	WANT(sigwait(PP_SIG_ALL, 0) || si.signal != USR1 || si.code != PP_SI_USER, 0);
	step(s, 3);
	WANT(fd_read(pipe_ends[0], &one, 1, &n), EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	step(s, 4);
	/* Waited for, it ends nothing; another does. */
	uint64_t t = now(1);
	WANT(sigwait(PP_SIGBIT(USR1), 10000 * MS) || si.signal != USR1, 0);
	step(s, 5);
	WANT(sigwait(PP_SIGBIT(USR1), 10000 * MS), EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(RT));
	WANT(now(1) - t < 9000 * MS, 1);
	/* Blocked, it waits for this thread. */
	mask(PP_SIG_BLOCK, PP_SIGBIT(USR1));
	step(s, 6);
	WANT(nap(200 * MS), 0);
	WANT(taken(PP_SIG_ALL), 0);
	mask(PP_SIG_UNBLOCK, PP_SIGBIT(USR1));
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	/* thread_interrupt leaves nothing to find. */
	step(s, 7);
	WANT(ph_wait(&never, 0, POSIX_FOREVER), EINTR);
	WANT(taken(PP_SIG_ALL), 0);
	step(s, 8);
	WANT(fd_read(pipe_ends[0], &one, 1, &n), EINTR);
	WANT(taken(PP_SIG_ALL), 0);
	/* One for the process, which the first thread blocks, is this one's to hear of. */
	step(s, 9);
	WANT(nap(10000 * MS), EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR2));
	/* Not taken before its end: gone with it. */
	WANT(ph_kill(self(), USR1), 0);
}
static void signals(int32_t pid)
{
	int32_t fd;

	WANT(pp_sigaction(USR1, PP_SIG_CATCH, 0) | pp_sigaction(USR2, PP_SIG_CATCH, 0) | pp_sigaction(RT, PP_SIG_CATCH, 0), 0);
	WANT(pd_pipe(pipe_ends, 0) | pp_sigfd(&fd), 0);
	for (int round = 0; round < 2; round++) {
		mask(PP_SIG_BLOCK, PP_SIGBIT(TERM));
		struct start *s = start(0, hears, round ? 3 : -1);
		waits(s, 1);
		/* The mask of who made it, and its own from then on. */
		WANT(s->mask, PP_SIGBIT(TERM));
		WANT(mask(PP_SIG_UNBLOCK, PP_SIGBIT(TERM)), PP_SIGBIT(TERM));
		WANT(ph_kill(s->tid, 0), 0);
		for (uint32_t at = 1; at <= 4; at++) {
			waits(s, at);
			WANT(ph_kill(s->tid, USR1), 0);
			/* It is not this thread's, neither its wait nor what came. */
			WANT(nap(20 * MS), 0);
			WANT(taken(PP_SIG_ALL), 0);
			WANT(sigwait(PP_SIG_ALL, 0), ETIMEDOUT);
		}
		waits(s, 5);
		WANT(ph_kill(s->tid, RT), 0);
		reach(s, 6);
		WANT(ph_kill(s->tid, USR1), 0);
		waits(s, 7);
		WANT(ph_interrupt(s->tid), 0);
		waits(s, 8);
		WANT(ph_interrupt(s->tid), 0);
		reach(s, 9);
		mask(PP_SIG_BLOCK, PP_SIGBIT(USR2));
		waits(s, 9);
		WANT(pp_kill(pid, USR2), 0);
		join(s, round);
		mask(PP_SIG_UNBLOCK, PP_SIGBIT(USR2));
		/* Its number is nobody's any more, at once if it left; one that returned tells before it is over. */
		for (int i = 0; !round && i < 200 && !ph_kill(s->tid, 0); i++)
			nap(5 * MS);
		uint64_t ns;
		WANT(ph_kill(s->tid, 0), ESRCH);
		WANT(ph_kill(s->tid, USR1), ESRCH);
		WANT(ph_interrupt(s->tid), ESRCH);
		WANT(ph_cputime(s->tid, &ns), ESRCH);
		WANT(schedule(s->tid), -ESRCH);
		WANT(clock_time_get(PH_CLOCK(s->tid), 1, &ns), EINVAL);
		WANT(clock_res_get(PH_CLOCK(s->tid), &ns), EINVAL);
		WANT(taken(PP_SIG_ALL), 0);
		WANT(readable(fd), 0);
	}
	if (!failures)
		say("signals ok\n");
}

/* Waiting for a word. */
static uint32_t order, turn, lock, inside, count;
static void queues(struct start *s)
{
	step(s, 1);
	WANT(ph_wait(&word, 0, 20000 * MS), 0);
	s->got = __atomic_add_fetch(&order, 1, __ATOMIC_SEQ_CST);
	step(s, 2);
}
static void in_memory(struct start *s)
{
	step(s, 1);
	s->got = __builtin_wasm_memory_atomic_wait32((int *)&word, 0, 500 * MS);
}
/* Each waits for its turn, and passes it on. */
static void plays(struct start *s)
{
	uint32_t mine = s - starts, woken;

	for (int i = 0; i < 200; i++) {
		for (uint32_t t; (t = LOAD(&turn)) % 4 != mine;)
			ph_wait(&turn, t, POSIX_FOREVER);
		__atomic_fetch_add(&turn, 1, __ATOMIC_SEQ_CST);
		ph_wake(&turn, ~0u, &woken);
	}
}
/* A mutex as a library makes one: 1 taken, 2 and somebody may wait. */
static void locks(struct start *s)
{
	uint32_t woken;

	(void)s;
	for (int i = 0; i < 300; i++) {
		uint32_t was = 0;

		if (!__atomic_compare_exchange_n(&lock, &was, 1, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST))
			while (__atomic_exchange_n(&lock, 2, __ATOMIC_SEQ_CST))
				ph_wait(&lock, 2, POSIX_FOREVER);
		WANT(__atomic_fetch_add(&inside, 1, __ATOMIC_SEQ_CST), 0);
		count++;
		__atomic_fetch_sub(&inside, 1, __ATOMIC_SEQ_CST);
		if (__atomic_exchange_n(&lock, 0, __ATOMIC_SEQ_CST) == 2)
			ph_wake(&lock, 1, &woken);
	}
}
static void words(void)
{
	struct start *s[THREADS];
	uint32_t woken = 7;

	/* In the order in which they came. */
	for (int i = 0; i < 6; i++)
		waits(s[i] = start(i, queues, i % 2 ? 0 : -1), 1);
	WANT(ph_wake(&word + 1, 9, &woken) || woken, 0);
	WANT(ph_wake(&word, 0, &woken) || woken, 0);
	WANT(__builtin_wasm_memory_atomic_notify((int *)&word, 9), 0);
	for (int i = 0; i < 3; i++) {
		WANT(ph_wake(&word, 1, &woken) || woken != 1, 0);
		reach(s[i], 2);
		WANT(s[i]->got, i + 1);
	}
	WANT(ph_wake(&word, 2, &woken) || woken != 2, 0);
	reach(s[3], 2);
	reach(s[4], 2);
	WANT(LOAD(&s[5]->at), 1);
	WANT(ph_wake(&word, 9, &woken) || woken != 1, 0);
	WANT(ph_wake(&word, 9, &woken) || woken, 0);
	for (int i = 0; i < 6; i++)
		join(s[i], i & 1);
	/* Who waits in memory hears nothing of that. */
	waits(s[0] = start(0, in_memory, -1), 1);
	WANT(ph_wake(&word, 9, &woken) || woken, 0);
	join(s[0], 1);
	WANT(s[0]->got, 2);
	/* No wake is missed, or this ends never. */
	for (int i = 0; i < 4; i++)
		s[i] = start(i, plays, 0);
	for (int i = 0; i < 4; i++)
		join(s[i], 0);
	WANT(turn, 800);
	for (int i = 0; i < 6; i++)
		s[i] = start(i, locks, 0);
	for (int i = 0; i < 6; i++)
		join(s[i], 1);
	WANT(count, 1800);
	if (!failures)
		say("words ok\n");
}

/* Many that end in the middle, whose stacks are used again at once. */
static void nothing(struct start *s) { (void)s; }
static void naps(struct start *s) { (void)s; ph_wait(&never, 0, 20 * MS); }
static void deep(void)
{
	for (int round = 0; round < 4; round++) {
		for (int i = 0; i < THREADS; i++)
			start(i, i % 3 ? nothing : naps, 100);
		for (int i = 0; i < THREADS; i++)
			join(&starts[i], i & 1);
	}
	if (!failures)
		say("deep ok\n");
}

/* Its first thread ends, and the last one that ends is the program's end: by returning, or by thread_exit. */
static void last(struct start *s)
{
	nap(200 * MS);
	say(s->leaves < 0 ? "the last returns\n" : "the last leaves\n");
}

static void quits(struct start *s)
{
	(void)s;
	nap(100 * MS);
	proc_exit(7);
}

/* A list of locks, as musl has it: the word is before the entry. */
struct lock { uint32_t word; struct ph_robust *next; };
static struct lock held[4];
static struct ph_robust list;
static uint32_t holding;
/* Three that this thread has, the second one another's. The fourth it is letting go of (`pending`). */
static void hold(int32_t other)
{
	const uint32_t me = self();

	list = (struct ph_robust){ (void *)&held[0].next, -4, (void *)&held[3].next };
	for (int i = 0; i < 3; i++)
		held[i].next = i < 2 ? (void *)&held[i + 1].next : &list;
	held[0].word = me | PH_WAITERS;
	held[1].word = other;
	held[2].word = me;
	held[3].word = 0;
	WANT(ph_robust(&list), 0);
	STORE(&holding, 1);
	__builtin_wasm_memory_atomic_notify((int *)&holding, -1);
}
static void holds(struct start *s)
{
	hold(12345);
	step(s, 1);
	nap(200 * MS);
}
static void took_back(struct start *s)
{
	hold(12345);
	WANT(ph_robust(0), 0);
	(void)s;
}
/* Until it is this thread's to have; how many signals ended the wait. */
static int inherits(void)
{
	uint32_t seen;
	int signals = 0;

	while (!LOAD(&holding))
		__builtin_wasm_memory_atomic_wait32((int *)&holding, 0, -1);
	while (!((seen = LOAD(&held[0].word)) & PH_OWNER_DIED)) {
		int32_t e = ph_wait(&held[0].word, seen, 20000 * MS);

		signals += e == EINTR;
		if (e && e != EINTR && e != EAGAIN) {
			WANT(e, 0);
			break;
		}
	}
	WANT(seen, PH_OWNER_DIED | PH_WAITERS);
	return signals;
}
/* The others, once they are. */
static void marked(void)
{
	for (int i = 0; i < 400 && LOAD(&held[2].word) != PH_OWNER_DIED; i++)
		__builtin_wasm_memory_atomic_wait32((int *)&never, 0, 5 * MS);
	WANT(held[1].word, 12345);
	WANT(held[2].word, PH_OWNER_DIED);
	WANT(held[3].word, 0);
}
static void let_go(struct start *s)
{
	step(s, 1);
	s->got = ph_wait(&held[3].word, 0, 20000 * MS);
}
static void robust(void)
{
	/* However it ends. */
	for (int leaves = -1; leaves < 20; leaves += 10) {
		STORE(&holding, 0);
		memset(held, 0, sizeof(held));
		struct start *w = start(1, let_go, -1);
		waits(w, 1);
		struct start *s = start(0, holds, leaves);
		WANT(inherits(), 0);
		join(s, 1);
		if (leaves >= 0)
			marked();
		/* Let go of, but nobody told: it is. */
		join(w, 1);
		WANT(w->got, 0);
	}
	struct start *s = start(0, took_back, 0);
	join(s, 1);
	WANT(held[2].word, s->tid);
	if (!failures)
		say("robust ok\n");
}
/* One without an end, and one that leads nowhere. */
static void circles(struct start *s)
{
	(void)s;
	list = (struct ph_robust){ (void *)&held[0].next, -4, 0 };
	held[0].next = (void *)&held[1].next;
	held[1].next = (void *)&held[0].next;
	held[0].word = held[1].word = self();
	WANT(ph_robust(&list), 0);
}
static void nowhere(struct start *s)
{
	(void)s;
	list = (struct ph_robust){ (void *)&held[0].next, -4, OUTSIDE };
	held[0].next = OUTSIDE;
	held[0].word = self();
	WANT(ph_robust(&list), 0);
}
static void odd(void)
{
	join(start(0, circles, 0), 1);
	WANT(held[0].word == PH_OWNER_DIED && held[1].word == PH_OWNER_DIED, 1);
	join(start(0, nowhere, 0), 1);
	WANT(held[0].word, PH_OWNER_DIED);
	if (!failures)
		say("lists ok\n");
}
/* The first thread's own locks, and what is still the process's when it is over. */
static void after_first(struct start *s)
{
	(void)s;
	int heard = inherits();
	for (int i = 0; i < 200 && !heard && !ph_kill(the_pid, 0); i++)
		heard = nap(5 * MS) == EINTR;
	WANT(ph_kill(the_pid, 0), ESRCH);
	marked();
	WANT(ph_kill(the_pid, USR1), ESRCH);
	WANT(ph_interrupt(the_pid), ESRCH);
	WANT(self() != the_pid, 1);
	/* What was the first one's to hear of, and what comes for the process, is another's. */
	WANT(heard || nap(10000 * MS) == EINTR, 1);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR2));
	WANT(nap(1 * MS), 0);
	WANT(pp_kill(the_pid, USR1), 0);
	WANT(nap(10000 * MS), EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	WANT(now(2) > 0, 1);
	/* Another program, in the place of all of it. */
	static const char *const argv[] = { "sh", "-c", "[ $$ = $(cat /tmp/w/first.pid) ] && echo first ok; exit 4", 0 };
	struct pp_spawn sp = { .path = "/bin/none", .argv = argv };
	WANT(pp_exec(&sp, sizeof(sp)), 44);
	sp.path = "/bin/sh";
	if (!failures)
		pp_exec(&sp, sizeof(sp));
	say("exec failed\n");
}

/* The clock of one that computes, and how threads are scheduled. */
static void computes(struct start *s)
{
	step(s, 1);
	while (!LOAD(&word))
		;
}
static void idles(struct start *s)
{
	step(s, 1);
	while (!LOAD(&word))
		__builtin_wasm_memory_atomic_wait32((int *)&word, 0, -1);
}
static void clocks(void)
{
	struct start *a = start(0, computes, 0), *b = start(1, idles, 0);
	uint64_t ns;

	waits(a, 1);
	waits(b, 1);
	const uint64_t a0 = cpu(a->tid), b0 = cpu(b->tid), me0 = now(3), all0 = now(2);
	__builtin_wasm_memory_atomic_wait32((int *)&never, 0, 400 * MS);
	const uint64_t a1 = now(PH_CLOCK(a->tid)), b1 = now(PH_CLOCK(b->tid)), me1 = now(3), all1 = now(2);
	WANT(a1 - a0 > 100 * MS && a1 - a0 < 3000 * MS, 1);
	WANT(b1 >= b0 && b1 - b0 < 100 * MS, 1);
	WANT(me1 >= me0 && me1 - me0 < 100 * MS, 1);
	WANT(all1 - all0 > 100 * MS, 1);
	WANT(clock_res_get(PH_CLOCK(a->tid), &ns) || !ns || ns > 20 * MS, 0);
	STORE(&word, 1);
	__builtin_wasm_memory_atomic_notify((int *)&word, -1);
	join(a, 0);
	join(b, 1);
	if (!failures)
		say("clocks ok\n");
}
/* The ipc's calls that wait, those of sockets, WASI's for one, and pd_poll() with a mask: in any thread a signal for it ends one, and thread_interrupt. */
static int32_t sem, queue, full, set, messages, pair[2], listener;
#define WAITS 12
static int32_t blocks(int which)
{
	static char b[16], much[4096];
	uint32_t len, priority;
	const uint64_t usr2 = PP_SIG_ALL & ~PP_SIGBIT(USR1) & ~PP_SIGBIT(USR2);

	switch (which) {
	case 0: return pi_sem_wait(sem, 0, POSIX_FOREVER);
	case 1: return pi_mq_receive(queue, b, sizeof(b), POSIX_FOREVER, &len, &priority);
	case 2: return pi_mq_send(full, "x", 1, 0, POSIX_FOREVER);
	case 3: return pi_semop(set, &(struct pi_sembuf){ .op = -1 }, 1, POSIX_FOREVER);
	case 4: return pi_msgrcv(messages, 0, b, sizeof(b), 0, &len, (int32_t *)&priority);
	case 5: return pd_poll(&(struct pd_pollfd){ .fd = queue, .events = PD_POLLIN }, 1, POSIX_FOREVER, 0, &len);
	case 6: return pd_poll(&(struct pd_pollfd){ .fd = queue, .events = PD_POLLIN }, 1, POSIX_FOREVER, &usr2, &len);
	case 7: return ps_recvfrom(pair[1], b, sizeof(b), 0, 0, 0, 0, &len);
	case 8: return ps_recvmsg(pair[1], &(struct ps_msg){ .iov = &(struct ps_iovec){ b, sizeof(b) }, .iovlen = 1 }, sizeof(struct ps_msg), PS_MSG_WAITALL, &len);
	case 9: return ps_sendto(pair[1], much, sizeof(much), 0, 0, 0, &len);
	case 10: return ps_accept(listener, 0, 0, 0, 0, (int32_t *)&len);
	case 11: return fd_read(pair[1], &(struct { void *at; uint32_t n; }){ b, sizeof(b) }, 1, &len);
	}
	return -1;
}
static void ended_twice(struct start *s)
{
	uint32_t at = 0;

	/* pd_poll()'s mask lets it through, this one does not. */
	mask(PP_SIG_BLOCK, PP_SIGBIT(USR2));
	for (int i = 0; i < WAITS; i++) {
		step(s, ++at);
		WANT(blocks(i) * 100 + i, EINTR * 100 + i);
		WANT(taken(PP_SIG_ALL), PP_SIGBIT(i == 6 ? USR2 : USR1));
		step(s, ++at);
		WANT(blocks(i) * 100 + i, EINTR * 100 + i);
		WANT(taken(PP_SIG_ALL), 0);
	}
	/* From before: held back until pd_poll() lets it through. */
	step(s, ++at);
	reach(s, at + 1);
	WANT(blocks(6), EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR2));
	/* One for the process, that the first thread blocks. */
	step(s, at + 2);
	WANT(blocks(6), EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR2));
	WANT(nap(MS), 0);
}
static void ipc(void)
{
	WANT(pp_sigaction(USR1, PP_SIG_CATCH, 0) | pp_sigaction(USR2, PP_SIG_CATCH, 0), 0);
	pi_sem_unlink("/pt"), pi_mq_unlink("/pt"), pi_mq_unlink("/ptf");
	WANT(pi_sem_open("/pt", PF_CREATE, 0600, 0, &sem) || pi_mq_open("/pt", PF_READ | PF_CREATE, 0600, 1, 16, &queue) || pi_mq_open("/ptf", PF_WRITE | PF_CREATE, 0600, 1, 16, &full), 0);
	WANT(pi_mq_send(full, "x", 1, 0, 0) || pi_semget(0, 1, 0, 0600, &set) || pi_msgget(0, 0, 0600, &messages), 0);
	WANT(ps_socketpair(PS_AF_UNIX, PS_SOCK_STREAM, 0, 0, pair) || ps_socket(PS_AF_INET, PS_SOCK_STREAM, 0, 0, &listener), 0);
	WANT(ps_bind(listener, &(struct ps_sockaddr_in){ .family = PS_AF_INET }, sizeof(struct ps_sockaddr_in)) || ps_listen(listener, 1), 0);
	static char much[4096];
	int32_t e;
	while (!(e = ps_sendto(pair[1], much, sizeof(much), PS_MSG_DONTWAIT, 0, 0, &known)))
		;
	WANT(e, EAGAIN);
	mask(PP_SIG_BLOCK, PP_SIGBIT(USR2));
	struct start *s = start(0, ended_twice, 0);
	for (uint32_t i = 0; i < WAITS; i++) {
		waits(s, i * 2 + 1);
		WANT(ph_kill(s->tid, i == 6 ? USR2 : USR1), 0);
		waits(s, i * 2 + 2);
		WANT(ph_interrupt(s->tid), 0);
		/* Not this thread's. */
		WANT(nap(MS), 0);
	}
	reach(s, WAITS * 2 + 1);
	WANT(ph_kill(s->tid, USR2), 0);
	step(s, WAITS * 2 + 2);
	waits(s, WAITS * 2 + 3);
	WANT(pp_kill(the_pid, USR2), 0);
	join(s, 0);
	WANT(taken(PP_SIG_ALL), 0);
	WANT(pi_sem_unlink("/pt") || pi_mq_unlink("/pt") || pi_mq_unlink("/ptf") || pi_semctl(set, PI_RMID, 0, 0, 0) || pi_msgctl(messages, PI_RMID, 0, 0, 0), 0);
	if (!failures)
		say("ipc ok\n");
}

static int32_t accept_of(uint64_t set, uint64_t ns)
{
	struct pp_siginfo i = { 0 };
	uint32_t n;
	int32_t e = pp_sigaccept(set, ns, &i, sizeof(i), &n);

	return e ? -e : (int32_t)(i.signal * 100 + i.code);
}
static uint64_t pending(void)
{
	uint64_t set = ~0ull;

	return pp_sigpending(&set) ? ~0ull : set;
}
/* What a thread holds back, its word for signals, and timers by its clock. */
static uint32_t my_word, its_word;
static int32_t its_timer;
static void holds_back(struct start *s)
{
	uint64_t left[2] = { 7, 7 };

	mask(PP_SIG_BLOCK, PP_SIGBIT(USR1) | PP_SIGBIT(USR2));
	step(s, 1);
	reach(s, 2);
	WANT(pending(), PP_SIGBIT(USR1) | PP_SIGBIT(USR2));
	WANT(accept_of(PP_SIGBIT(USR1), 0), USR1 * 100 + PP_SI_USER);
	WANT(pending(), PP_SIGBIT(USR2));
	WANT(accept_of(PP_SIGBIT(USR1), MS), -ETIMEDOUT);
	step(s, 3);
	WANT(accept_of(PP_SIGBIT(USR1), POSIX_FOREVER), USR1 * 100 + PP_SI_USER);
	step(s, 4);
	WANT(accept_of(PP_SIGBIT(USR1), POSIX_FOREVER), -EINTR);
	/* Noted, the same; and a timer's, which is the process's. */
	mask(PP_SIG_UNBLOCK, PP_SIGBIT(USR1));
	WANT(ph_kill(self(), USR1), 0);
	WANT(pending(), 0);
	WANT(accept_of(PP_SIGBIT(USR1), 0), USR1 * 100 + PP_SI_USER);
	WANT(pp_timer_create(1, RT, 0, &its_timer) || pp_timer_settime(its_timer, 0, MS, 0, 0), 0);
	WANT(accept_of(PP_SIGBIT(RT), 10000 * MS), RT * 100 + PP_SI_TIMER);
	WANT(pp_timer_delete(its_timer), 0);

	/* The word: of its own signal at once, of another thread's while it computes. */
	WANT(pp_sigword(&its_word), 0);
	WANT(LOAD(&its_word), 0);
	WANT(ph_kill(self(), USR1), 0);
	WANT(LOAD(&its_word), 1);
	STORE(&its_word, 0);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	step(s, 5);
	WANT(computes_until(&its_word), 1);
	STORE(&its_word, 0);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	step(s, 6);
	reach(s, 7);
	/* The process's, which was the first thread's to hear of. */
	WANT(LOAD(&its_word), 0);
	mask(PP_SIG_UNBLOCK, PP_SIGBIT(USR2));
	step(s, 8);
	WANT(computes_until(&its_word), 1);
	STORE(&its_word, 0);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR2));
	/* One from before, and none any more. */
	WANT(pp_sigword(0) | ph_kill(self(), USR1), 0);
	WANT(LOAD(&its_word), 0);
	WANT(pp_sigword(&its_word), 0);
	WANT(LOAD(&its_word), 1);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	STORE(&its_word, 0);

	/* A timer by its own clock, by both of the clock's names. */
	for (int i = 0; i < 2; i++) {
		int32_t t = -1;

		WANT(pp_timer_create(i ? PH_CLOCK(self()) : 3, RT, 0, &t) || pp_timer_settime(t, 0, 10 * MS, 0, 0), 0);
		for (uint64_t at = now(3); now(3) - at < 20 * MS;)
			;
		WANT(pp_timer_gettime(t, left) || left[0] || left[1], 0);
		WANT(accept_of(PP_SIGBIT(RT), 0), RT * 100 + PP_SI_TIMER);
		if (!i)
			WANT(pp_timer_delete(t), 0);
		its_timer = t;
	}
	WANT(pp_timer_settime(its_timer, 0, 100000 * MS, 5, 0), 0);
	/* Heard of, not taken: the first thread's word tells of it once this one is over. */
	step(s, 9);
	WANT(computes_until(&its_word), 1);
	WANT(LOAD(&my_word), 0);
}
static void owns(void)
{
	uint64_t left[2] = { 7, 7 };
	int32_t t;

	WANT(pp_sigaction(USR1, PP_SIG_CATCH, 0) | pp_sigaction(USR2, PP_SIG_CATCH, 0) | pp_sigaction(RT, PP_SIG_CATCH, 0) | pp_sigword(&my_word), 0);
	mask(PP_SIG_BLOCK, PP_SIGBIT(USR2) | PP_SIGBIT(RT));
	struct start *s = start(0, holds_back, 3);
	reach(s, 1);
	WANT(ph_kill(s->tid, USR1) | pp_kill(the_pid, USR2), 0);
	WANT(pending(), PP_SIGBIT(USR2));
	WANT(accept_of(PP_SIGBIT(USR1), 0), -ETIMEDOUT);
	step(s, 2);
	waits(s, 3);
	WANT(accept_of(PP_SIGBIT(USR2), 0), USR2 * 100 + PP_SI_USER);
	WANT(ph_kill(s->tid, USR1), 0);
	waits(s, 4);
	WANT(ph_interrupt(s->tid), 0);
	waits(s, 5);
	WANT(LOAD(&my_word), 0);
	WANT(ph_kill(s->tid, USR1), 0);
	reach(s, 6);
	WANT(LOAD(&my_word), 0);
	WANT(pp_kill(the_pid, USR1), 0);
	WANT(LOAD(&my_word), 1);
	STORE(&my_word, 0);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	step(s, 7);
	waits(s, 8);
	WANT(pp_kill(the_pid, USR2), 0);
	waits(s, 9);
	WANT(LOAD(&my_word), 0);
	WANT(pp_kill(the_pid, USR2), 0);
	WANT(computes_until(&my_word), 1);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR2));
	join(s, 0);
	/* It left: at once. */
	WANT(pp_timer_settime(its_timer, 0, MS, 0, 0), ESRCH);
	WANT(pp_timer_gettime(its_timer, left) || left[0] || left[1], 0);
	WANT(pp_timer_create(PH_CLOCK(s->tid), RT, 0, &t), EINVAL);
	WANT(pp_timer_delete(its_timer), 0);
	if (!failures)
		say("owns ok\n");
}

static void has_its(struct start *s)
{
	s->got = schedule(0);
	step(s, 1);
	WANT(ph_wait(&word, 0, 20000 * MS), 0);
	s->set = __atomic_add_fetch(&order, 1, __ATOMIC_SEQ_CST);
	step(s, 2);
}
static void tells_all(struct start *s)
{
	(void)s;
	WANT(schedule(0), 0);
	WANT(ph_setscheduler(0, PP_SCHED_FIFO, 9), 0);
	WANT(pp_setscheduler(0, PP_SCHED_RR, 6), 0);
	WANT(process_schedule(), 206);
	WANT(schedule(0), 109);
	/* A program that it starts has the process's too. */
	static const char *const argv[] = { "posix-more.wasm", "policy", 0 };
	struct pp_spawn sp = { .path = "/root/work/posix-more.wasm", .argv = argv };
	struct pp_status st = { 0 };
	int32_t pid = 0;
	WANT(pp_spawn(&sp, sizeof(sp), &pid), 0);
	WANT(pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &known), 0);
	WANT(st.value, 206);
}
static void scheduled(void)
{
	uint32_t woken;
	struct start *a = start(0, has_its, 0), *c, *d;

	waits(a, 1);
	WANT(a->got, 0);
	/* What the one that starts it was told, and each its own from then on. */
	WANT(ph_setscheduler(0, PP_SCHED_RR, 7), 0);
	waits(c = start(1, has_its, 0), 1);
	WANT(c->got, 207);
	WANT(ph_setscheduler(0, PP_SCHED_OTHER, 0), 0);
	waits(d = start(2, has_its, 0), 1);
	WANT(d->got, 0);
	WANT(schedule(a->tid), 0);
	WANT(schedule(c->tid), 207);
	WANT(ph_setscheduler(d->tid, PP_SCHED_FIFO, 3), 0);
	WANT(schedule(d->tid), 103);
	/* The process's, whichever thread asks, is that of who was told nothing. */
	WANT(process_schedule(), 0);
	join(start(3, tells_all, 0), 1);
	WANT(process_schedule(), 206);
	WANT(schedule(a->tid), 206);
	WANT(schedule(c->tid), 207);
	WANT(schedule(0), 0);
	WANT(pp_setscheduler(0, PP_SCHED_OTHER, 0), 0);
	WANT(schedule(a->tid), 0);
	/* A higher priority is woken first, whoever came first. */
	struct start *by[] = { c, d, a };
	for (int i = 0; i < 3; i++) {
		WANT(ph_wake(&word, 1, &woken) || woken != 1, 0);
		reach(by[i], 2);
		WANT(by[i]->set, i + 1);
		join(by[i], 1);
	}
	if (!failures)
		say("scheduled ok\n");
}

#ifdef FORK
/* A thread that is not the first forks, when that one is over: the child's one thread is its first, and none of what came for the parent's is there. */
static char stack[64 << 10] __attribute__((aligned(16)));
static int32_t forked(void)
{
	int32_t pid = -1;

	WANT(pp_fork(0, stack, sizeof(stack), &pid), 0);
	if (pid < 0)
		proc_exit(9);
	return pid;
}
static uint32_t joined(int32_t pid)
{
	struct pp_status st = { 0 };
	int32_t e;

	while ((e = pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &known)) == EINTR)
		;
	return e || st.state != PP_EXITED ? 1000 + e : st.value;
}
static void takes_a_word(struct start *s)
{
	step(s, 1);
	WANT(ph_wait(&word, 0, 20000 * MS), 0);
}
/* In the child, of whose first thread are the locks. */
static void second(struct start *s)
{
	s->got = schedule(0);
	step(s, 1);
	WANT(inherits(), 0);
	marked();
	for (int i = 0; i < 200 && !ph_kill(the_pid, 0); i++)
		nap(5 * MS);
	WANT(ph_kill(the_pid, 0), ESRCH);
	WANT(pp_kill(the_pid, USR1), 0);
	WANT(nap(10000 * MS), EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	proc_exit(failures ? 1 : 7);
}
static void outlives(struct start *s)
{
	step(s, 1);
	nap(200 * MS);
	say("the child's last\n");
}
static void forks(struct start *s)
{
	const int32_t parent = the_pid, me = self();
	struct pp_start_info info;
	int32_t pid;

	while (!ph_kill(the_pid, 0))
		nap(5 * MS);
	WANT(ph_setscheduler(0, PP_SCHED_FIFO, 5), 0);
	WANT(pp_setscheduler(0, PP_SCHED_RR, 6), 0);
	WANT(process_schedule(), 206);
	/* Its word, which is the child's too, and a timer by its clock, which is not. */
	static uint32_t heard;
	int32_t timer = -1;
	WANT(pp_sigword(&heard), 0);
	WANT(pp_timer_create(3, USR1, 0, &timer) || pp_timer_settime(timer, 0, 100000 * MS, 0, 0), 0);
	/* Wakes that the child's words know nothing of. */
	for (int i = 0; i < 5; i++) {
		waits(start(1, takes_a_word, 0), 1);
		WANT(ph_wake(&word, 1, &known) || known != 1, 0);
		join(&starts[1], 1);
	}
	hold(12345);
	mask(PP_SIG_BLOCK, PP_SIGBIT(USR2));
	WANT(ph_kill(me, USR1) | ph_kill(me, USR2) | ph_interrupt(me), 0);
	STORE(&heard, 0);
	pid = forked();
	if (!pid) {
		WANT(pp_start_info(&info, sizeof(info), &known), 0);
		the_pid = info.pid;
		WANT(self(), the_pid);
		WANT(the_pid != parent && the_pid != me, 1);
		WANT(ph_kill(the_pid, 0), 0);
		WANT(ph_kill(me, 0), ESRCH);
		WANT(ph_kill(parent, 0), ESRCH);
		WANT(schedule(0), 105);
		WANT(schedule(the_pid), 105);
		WANT(process_schedule(), 206);
		WANT(LOAD(&heard), 0);
		WANT(pp_timer_delete(timer), EINVAL);
		WANT(pp_timer_create(PH_CLOCK(me), USR1, 0, &timer), EINVAL);
		WANT(nap(20 * MS), 0);
		WANT(taken(PP_SIG_ALL), 0);
		WANT(ph_wait(&word, 0, 30 * MS), ETIMEDOUT);
		WANT(now(3) < 5000 * MS && now(2) < 5000 * MS && now(PH_CLOCK(the_pid)) > 0, 1);
		/* What it blocks is not noted, what is sent to it ends its calls. */
		WANT(mask(PP_SIG_BLOCK, 0), PP_SIGBIT(USR2));
		WANT(ph_kill(the_pid, USR2) | nap(20 * MS), 0);
		mask(PP_SIG_UNBLOCK, PP_SIGBIT(USR2));
		WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR2));
		STORE(&heard, 0);
		WANT(ph_kill(the_pid, USR1), 0);
		WANT(LOAD(&heard), 1);
		WANT(nap(10000 * MS), EINTR);
		WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
		/* The list is the parent's until it gives its own. */
		STORE(&holding, 0);
		memset(held, 0, sizeof(held));
		struct start *t = start(2, second, 0);
		reach(t, 1);
		WANT(t->got, 105);
		hold(12345);
		ph_exit(0);
	}
	WANT(nap(10000 * MS), EINTR);
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR1));
	WANT(nap(MS), 0);
	mask(PP_SIG_UNBLOCK, PP_SIGBIT(USR2));
	WANT(taken(PP_SIG_ALL), PP_SIGBIT(USR2));
	WANT(joined(pid), 7);
	WANT(self(), me);
	WANT(pp_timer_delete(timer), 0);
	/* One whose first thread returns, from the frames of this one's, and goes on in its other. */
	pid = forked();
	if (!pid) {
		s->leaves = -1;
		reach(start(2, outlives, 0), 1);
		return;
	}
	WANT(joined(pid), 0);
	/* ... and that leaves with no other, with this one's list, which it has not. */
	pid = forked();
	if (!pid)
		ph_exit(0);
	WANT(joined(pid), 0);
	if (!failures)
		say("forks ok\n");
	proc_exit(failures ? 1 : 0);
}
#endif
#endif

void _start(void)
{
	static char text[256], *argv[8];
	struct pp_start_info info;

	args_get(argv, text);
	WANT(pp_start_info(&info, sizeof(info), &known), 0);
#ifdef ALONE
	switch (argv[1][0]) {
	case 'a': /* alone */
		alone(info.pid);
		break;
	case 's': /* schedule */
		schedules(!info.euid);
		break;
	}
	proc_exit(failures ? 1 : 0);
#else
	the_pid = info.pid;
	WANT(self(), info.pid);
	switch (argv[1][0]) {
	case 's':
		signals(info.pid);
		break;
	case 'p': /* plan */
		scheduled();
		break;
	case 'n': /* noted, and held back */
		owns();
		break;
	case 'w':
		words();
		break;
	case 'd':
		deep();
		break;
	case 'r':
		robust();
		break;
	case 'o':
		odd();
		break;
	case 'c':
		clocks();
		break;
	case 'i':
		ipc();
		break;
#ifdef FORK
	case 'f': /* forks */
		WANT(pp_sigaction(USR1, PP_SIG_CATCH, 0) | pp_sigaction(USR2, PP_SIG_CATCH, 0), 0);
		start(0, forks, 0);
		ph_exit(0);
		break;
#else
	case 'l': /* last returns, or leaves */
		start(0, last, argv[1][4] == 'r' ? -1 : 10);
		say("the first\n");
		down(0, 10);
		break;
	case 'f': /* first: what is left of it */
		WANT(pp_sigaction(USR1, PP_SIG_CATCH, 0) | pp_sigaction(USR2, PP_SIG_CATCH, 0), 0);
		start(0, after_first, 0);
		hold(12345);
		WANT(pp_kill(the_pid, USR2), 0);
		ph_exit(0);
		break;
#endif
	case 't': /* term: a default is the whole program's */
		waits(start(0, idles, 0), 1);
		ph_kill(starts[0].tid, TERM);
		nap(10000 * MS);
		break;
	case 'e': /* exit: another one's status, when the first is over */
		start(0, quits, -1);
		ph_exit(0);
		break;
	}
	proc_exit(failures ? 1 : 0);
#endif
}

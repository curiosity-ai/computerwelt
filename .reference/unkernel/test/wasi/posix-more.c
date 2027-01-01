// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// More of the processes' section of posix.h, from a WASI program that imports
// nothing else but WASI: signals that are held back, a word that tells of a
// signal, timers, the wall clock, processor time and scheduling. One check per mode
// (argv[1]), run and judged by test/wasi-binfmt.ts.
// Some of what it expects is this host's and not the header's: that a deleted
// timer's signal stays if it was noted, that a timer by CPU time goes off at the program's
// calls, and PP_LIMIT_TIMERS's value.
#include <errno.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <wasi/api.h>
#define _WASI_EMULATED_SIGNAL // its numbers only
#include <signal.h>
#include "posix.h"

#define MS 1000000ull
#define SEC 1000000000ull
#define RT 40 // a real-time signal

static int fails;
static void want(const char *what, int64_t got, int64_t expect)
{
	if (got == expect)
		return;
	fails++;
	printf("%s: %lld, want %lld\n", what, (long long)got, (long long)expect);
}
static void between(const char *what, uint64_t got, uint64_t least, uint64_t most)
{
	if (got >= least && got <= most)
		return;
	fails++;
	printf("%s: %llu, want %llu to %llu\n", what, (unsigned long long)got, (unsigned long long)least, (unsigned long long)most);
}
static int done(const char *what)
{
	if (!fails)
		printf("%s ok\n", what);
	fflush(stdout);
	return fails != 0;
}
static uint64_t now(__wasi_clockid_t clock)
{
	__wasi_timestamp_t t = 0;

	want("clock_time_get", __wasi_clock_time_get(clock, 1, &t), 0);
	return t;
}
static void nap(uint64_t ns)
{
	for (uint64_t end = now(1) + ns, t; (t = now(1)) < end;)
		poll(0, 0, (end - t + MS - 1) / MS);
}
/* Computes without a call. */
static uint32_t work(uint32_t rounds)
{
	static volatile uint32_t sink;
	uint32_t x = 1;

	for (uint32_t i = 0; i < rounds; i++)
		x = x * 1664525 + (x >> 7);
	return sink = x;
}

static struct pp_start_info info;
static uint32_t n;
static uint64_t mask_before;

static struct pp_siginfo si;
static int wait_for(uint64_t mask, uint64_t timeout)
{
	memset(&si, 7, sizeof(si));
	return pp_sigwait(mask, timeout, &si, sizeof(si), &n);
}
static int accept_of(uint64_t mask, uint64_t timeout)
{
	memset(&si, 7, sizeof(si));
	return pp_sigaccept(mask, timeout, &si, sizeof(si), &n);
}
static uint64_t pending(void)
{
	uint64_t set = 7;

	want("sigpending", pp_sigpending(&set), 0);
	return set;
}
static uint64_t take(void)
{
	uint64_t taken = 7;

	want("sigtake", pp_sigtake(PP_SIG_ALL, &taken), 0);
	return taken;
}
static void block(uint64_t set)
{
	want("block", pp_sigmask(PP_SIG_BLOCK, set, &mask_before), 0);
}
static void unblock(uint64_t set)
{
	want("unblock", pp_sigmask(PP_SIG_UNBLOCK, set, &mask_before), 0);
}
static int spawn(const char *const *argv, struct pp_spawn sp)
{
	int32_t pid = -1;

	sp.path = argv[0];
	sp.argv = argv;
	sp.flags |= PP_SPAWN_SEARCH;
	fflush(stdout);
	int e = pp_spawn(&sp, sizeof(sp), &pid);
	return e ? -e : pid;
}
/* A child's end: its exit code, or 1000 and the signal that killed it, or minus the errno. */
static int reap(int pid)
{
	struct pp_status st = { 0 };
	int e = pid < 0 ? -pid : pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &n);

	return e ? -e : st.state == PP_KILLED ? 1000 + (int)st.value : (int)st.value;
}
static void ask(const char *name, uint32_t expect)
{
	uint32_t has = 7;

	want(name, posix_has(name, &has) || has != expect, 0);
}

static int do_held(void)
{
	void *const bad = (void *)0xfffffff0u;
	const uint64_t u1 = PP_SIGBIT(SIGUSR1), u2 = PP_SIGBIT(SIGUSR2);

	want("sigpending: NULL", pp_sigpending(0), EFAULT);
	want("sigpending: outside", pp_sigpending(bad), EFAULT);
	want("sigaccept: NULL", pp_sigaccept(u1, 0, 0, sizeof(si), &n), EFAULT);
	want("sigaccept: no known", pp_sigaccept(u1, 0, &si, sizeof(si), 0), EFAULT);
	want("none held back", pending(), 0);
	want("none to accept", accept_of(PP_SIG_ALL, 0), ETIMEDOUT);
	uint64_t t = now(1);
	want("... for a while", accept_of(PP_SIG_ALL, 50 * MS), ETIMEDOUT);
	between("that long", now(1) - t, 50 * MS, 5 * SEC);

	// Neither caught nor ignored: it would end the program.
	block(u1 | u2 | PP_SIGBIT(RT));
	want("kill", pp_kill(info.pid, SIGUSR1), 0);
	want("held back", pending(), u1);
	want("not caught", take(), 0);
	want("sigwait does not see it", wait_for(u1, 0), ETIMEDOUT);
	want("not of the mask", accept_of(u2, 0), ETIMEDOUT);
	want("accept", accept_of(u1, POSIX_FOREVER), 0);
	want("which", si.signal == SIGUSR1 && si.code == PP_SI_USER && si.pid == (int32_t)info.pid && si.uid == info.uid && !si.value && si.timer == -1 && !si.overrun, 1);
	want("its size", n, sizeof(si));
	want("no more", pending(), 0);

	// The lowest first, and those of one number in their order.
	want("queue", pp_sigqueue(info.pid, RT, 1) | pp_sigqueue(info.pid, RT, 2) | pp_kill(info.pid, SIGUSR2) | pp_kill(info.pid, SIGUSR2), 0);
	want("both", pending(), u2 | PP_SIGBIT(RT));
	want("the lowest", accept_of(PP_SIG_ALL, 0) || si.signal != SIGUSR2, 0);
	for (int i = 1; i < 3; i++)
		want("queued", accept_of(PP_SIG_ALL, 0) || si.signal != RT || si.code != PP_SI_QUEUE || si.value != i, 0);
	want("all taken", accept_of(PP_SIG_ALL, 0), ETIMEDOUT);

	// One that is noted, beside one that is held back.
	want("catch", pp_sigaction(SIGHUP, PP_SIG_CATCH, 0) | pp_sigaction(SIGWINCH, PP_SIG_CATCH, 0), 0);
	want("send", pp_kill(info.pid, SIGWINCH) | pp_kill(info.pid, SIGUSR1) | pp_kill(info.pid, SIGHUP), 0);
	want("noted is not pending", pending(), u1);
	want("noted", accept_of(PP_SIG_ALL, 0) || si.signal != SIGHUP, 0);
	want("held back", accept_of(PP_SIG_ALL, 0) || si.signal != SIGUSR1, 0);
	want("noted, last", accept_of(PP_SIG_ALL, 0) || si.signal != SIGWINCH, 0);
	want("nothing is left", take(), 0);

	// Waits for one that comes later, caught and blocked, ignored and blocked; and one outside of the mask ends it.
	const char *const later[] = { "sh", "-c", "sleep 0.2; kill -USR2 $PPID", 0 }, *const other[] = { "sh", "-c", "sleep 0.2; kill -HUP $PPID", 0 };
	want("catch it too", pp_sigaction(SIGUSR2, PP_SIG_CATCH, 0), 0);
	int pid = spawn(later, (struct pp_spawn){ 0 });
	want("one that comes", accept_of(u2, POSIX_FOREVER) || si.signal != SIGUSR2 || si.code != PP_SI_USER || si.pid != pid, 0);
	want("child", reap(pid), 0);
	want("ignore it", pp_sigaction(SIGUSR2, PP_SIG_IGN, 0), 0);
	pid = spawn(later, (struct pp_spawn){ 0 });
	want("one that is ignored", accept_of(u2, 20 * SEC) || si.signal != SIGUSR2, 0);
	want("child", reap(pid), 0);
	pid = spawn(other, (struct pp_spawn){ 0 });
	want("one outside", accept_of(u2, 20 * SEC), EINTR);
	want("which stays", take(), PP_SIGBIT(SIGHUP));
	want("child", reap(pid), 0);

	// Dropped when it is made to do nothing, SIGCHLD too.
	want("send", pp_kill(info.pid, SIGUSR2), 0);
	want("held", pending(), u2);
	want("ignore it again", pp_sigaction(SIGUSR2, PP_SIG_IGN, 0), 0);
	want("dropped", pending(), 0);
	block(PP_SIGBIT(SIGCHLD));
	pid = spawn((const char *[]){ "true", 0 }, (struct pp_spawn){ 0 });
	want("SIGCHLD", accept_of(PP_SIGBIT(SIGCHLD), 20 * SEC) || si.code != PP_SI_CHILD || si.pid != pid || si.state != PP_EXITED || si.status, 0);
	want("child", reap(pid), 0);
	pid = spawn((const char *[]){ "true", 0 }, (struct pp_spawn){ 0 });
	want("child", reap(pid), 0);
	want("stays after wait", pending(), PP_SIGBIT(SIGCHLD));
	want("its default", pp_sigaction(SIGCHLD, PP_SIG_DFL, 0), 0);
	want("dropped", pending(), 0);

	// kill() of itself is known when it returns.
	unblock(PP_SIG_ALL);
	for (int i = 0; i < 50; i++) {
		want("kill", pp_kill(info.pid, SIGHUP), 0);
		want("at once", take(), PP_SIGBIT(SIGHUP));
	}
	// No signals of a program's in a mask.
	const char *const blk[] = { "grep", "SigBlk", "/proc/self/status", 0 };
	want("child", reap(spawn(blk, (struct pp_spawn){ .sigmask = PP_SIG_ALL })), 0);
	return done("held");
}

/* Unblocked, with its default. */
static int do_ended(void)
{
	pp_kill(info.pid, 0);
	int32_t timer;
	want("create", pp_timer_create(1, SIGUSR1, 0, &timer) | pp_timer_settime(timer, 0, 50 * MS, 0, 0), 0);
	accept_of(PP_SIGBIT(SIGUSR1), POSIX_FOREVER);
	return 1;
}

static int32_t timer_of(uint32_t clock, uint32_t signal, int32_t value)
{
	int32_t timer = -1;

	want("timer_create", pp_timer_create(clock, signal, value, &timer), 0);
	want("a number", timer >= 0, 1);
	return timer;
}
static uint32_t overrun(int32_t timer)
{
	uint32_t count = 7;

	want("getoverrun", pp_timer_getoverrun(timer, &count), 0);
	return count;
}

static int do_timers(void)
{
	void *const bad = (void *)0xfffffff0u;
	const uint64_t u1 = PP_SIGBIT(SIGUSR1);
	uint64_t old[2] = { 7, 7 }, t;
	int32_t timer = 7;

	want("create: NULL", pp_timer_create(9, 99, 0, 0), EFAULT);
	want("create: a clock that is none", pp_timer_create(4, SIGUSR1, 0, &timer), EINVAL);
	want("create: a thread's that is none", pp_timer_create(PH_CLOCK(0x3fffffff), SIGUSR1, 0, &timer), EINVAL);
	want("create: a thread 0", pp_timer_create(PH_CLOCK(0), SIGUSR1, 0, &timer), EINVAL);
	want("create: a signal that is none", pp_timer_create(1, 65, 0, &timer) == EINVAL && pp_timer_create(1, 33, 0, &timer) == EINVAL, 1);
	want("nothing written", timer, 7);
	for (int32_t none = -1; none < 1001; none += 334) {
		want("none: delete", pp_timer_delete(none), EINVAL);
		want("none: settime", pp_timer_settime(none, 0, 1, 0, old), EINVAL);
		want("none: gettime", pp_timer_gettime(none, old), EINVAL);
		want("none: getoverrun", pp_timer_getoverrun(none, &n), EINVAL);
	}
	want("settime: outside", pp_timer_settime(-1, 9, 1, 0, bad), EFAULT);
	want("settime: a flag", pp_timer_settime(0, 2, 1, 0, 0), EINVAL);
	want("gettime: NULL", pp_timer_gettime(-1, 0), EFAULT);
	want("getoverrun: NULL", pp_timer_getoverrun(-1, 0), EFAULT);

	want("catch", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0) | pp_sigaction(RT, PP_SIG_CATCH, 0), 0);
	while (now(1) < 4 * SEC) // the machine has just started: there is a moment 3.5 s ago
		nap(100 * MS);
	for (uint32_t clock = 0; clock < 2; clock++) {
		timer = timer_of(clock, SIGUSR1, -42);
		want("not going", pp_timer_gettime(timer, old) || old[0] || old[1], 0);
		t = now(1);
		want("once", pp_timer_settime(timer, 0, 50 * MS, 0, old) || old[0] || old[1], 0);
		want("left", pp_timer_gettime(timer, old), 0);
		between("as much", old[0], 1, 50 * MS);
		want("no interval", old[1], 0);
		want("its signal", wait_for(PP_SIG_ALL, 20 * SEC), 0);
		between("then", now(1) - t, 50 * MS, 10 * SEC);
		want("which", si.signal == SIGUSR1 && si.code == PP_SI_TIMER && !si.pid && !si.uid && si.value == -42 && !si.state && !si.status && si.timer == timer && !si.overrun, 1);
		want("not twice", wait_for(PP_SIG_ALL, 100 * MS), ETIMEDOUT);
		want("not going any more", pp_timer_gettime(timer, old) || old[0] || old[1], 0);

		// By a moment, as this program's clock has it.
		t = now(clock) + 50 * MS;
		want("a moment", pp_timer_settime(timer, PP_TIMER_ABSTIME, t, 0, 0), 0);
		want("its signal", wait_for(PP_SIG_ALL, 20 * SEC), 0);
		between("not before", now(clock), t, t + 10 * SEC);
		want("one that is past", pp_timer_settime(timer, PP_TIMER_ABSTIME, 1, 0, 0), 0);
		want("at once", wait_for(PP_SIG_ALL, 20 * SEC), 0);
		want("past, with an interval", pp_timer_settime(timer, PP_TIMER_ABSTIME, now(clock) - 3500 * MS, SEC, 0), 0);
		want("at once", wait_for(PP_SIG_ALL, 20 * SEC), 0);
		want("those before", si.overrun, 3);
		want("the next", pp_timer_gettime(timer, old), 0);
		between("in 0.5 s", old[0], 1, 500 * MS);
		want("the end of time", pp_timer_settime(timer, PP_TIMER_ABSTIME, ~0ull, ~0ull, 0) | pp_timer_settime(timer, 0, ~0ull, ~0ull, 0), 0);

		// Turned off.
		want("later", pp_timer_settime(timer, 0, 100 * SEC, 7 * SEC, 0), 0);
		want("off", pp_timer_settime(timer, 0, 0, 3 * SEC, old), 0);
		between("what was left", old[0], 90 * SEC, 100 * SEC);
		want("its interval", old[1], 7 * SEC);
		want("off", pp_timer_gettime(timer, old) || old[0] || old[1], 0);
		want("delete", pp_timer_delete(timer), 0);
		want("none now", pp_timer_delete(timer), EINVAL);
	}

	// At an interval, and nobody takes the signal: noted, of a real-time number too, or held back.
	for (int held = 0; held < 2; held++)
		for (int sig = SIGUSR1; sig <= RT; sig += RT - SIGUSR1) {
			if (held)
				block(PP_SIGBIT(sig));
			timer = timer_of(1, sig, held);
			t = now(1);
			want("every 20 ms", pp_timer_settime(timer, 0, 20 * MS, 20 * MS, 0), 0);
			const uint64_t set = now(1);
			nap(250 * MS);
			const uint64_t before = (now(1) - set) / (20 * MS);
			want("one signal", accept_of(PP_SIG_ALL, 0) || si.signal != (uint32_t)sig || si.value != held || si.timer != timer, 0);
			between("counted", si.overrun, 250 / 20 - 1 - 1, (now(1) - t) / (20 * MS));
			want("the same", overrun(timer), si.overrun);
			// But where it has gone off once more just now.
			int more = accept_of(PP_SIG_ALL, 0);
			if (more || (now(1) - t) / (20 * MS) == before)
				want("one signal", more, ETIMEDOUT);
			want("the next", accept_of(PP_SIG_ALL, 20 * SEC), 0);
			want("its own", overrun(timer), si.overrun);
			between("few", si.overrun, 0, 10);
			nap(60 * MS);
			if (held)
				unblock(PP_SIGBIT(sig));
			want("sigtake", take(), PP_SIGBIT(sig));
			between("counts too", overrun(timer), 1, (now(1) - t) / (20 * MS));
			want("delete", pp_timer_delete(timer), 0);
			take();
		}

	// One that is deleted while its signal is noted. Its number may be another's by then.
	timer = timer_of(1, SIGUSR1, 5);
	want("soon", pp_timer_settime(timer, 0, 1, 0, 0), 0);
	nap(20 * MS);
	want("delete", pp_timer_delete(timer), 0);
	int32_t again = timer_of(1, 0, 6);
	want("the number", again, timer);
	want("it stays", wait_for(u1, 0) || si.code != PP_SI_TIMER || si.value != 5 || si.timer != -1 || si.overrun, 0);
	// It tells nobody.
	want("soon", pp_timer_settime(again, 0, 20 * MS, 0, 0), 0);
	want("left", pp_timer_gettime(again, old) || !old[0], 0);
	want("nothing", wait_for(PP_SIG_ALL, 60 * MS), ETIMEDOUT);
	want("over", pp_timer_gettime(again, old) || old[0], 0);
	want("delete", pp_timer_delete(again), 0);

	// One that goes off faster than its signals could be told: all are counted, and calls go on.
	timer = timer_of(1, SIGUSR1, 0);
	t = now(1);
	want("every us", pp_timer_settime(timer, 0, 1000, 1000, 0), 0);
	uint64_t all = 0;
	for (int i = 0; i < 20; i++) {
		nap(5 * MS);
		want("left", pp_timer_gettime(timer, old), 0);
		between("not more than the interval", old[0], 1, 1000);
		if (take())
			all += 1 + overrun(timer);
	}
	between("each", all, (now(1) - t) / 1000 / 2, (now(1) - t) / 1000 + 2000);
	want("delete", pp_timer_delete(timer), 0);
	return done("timers");
}

static int do_many(void)
{
	uint64_t max = 0;
	int32_t timer = -1, made = 0, e;

	want("the limit", pp_limit(PP_LIMIT_TIMERS, &max) || max != 256, 0);
	while (!(e = pp_timer_create(made % 4, made % 2 ? SIGUSR1 : 0, 0, &timer)))
		want("a number", timer, made++);
	want("so many", made, max);
	want("one more", e, EAGAIN);
	want("delete", pp_timer_delete(77), 0);
	want("its number is free", pp_timer_create(0, 0, 0, &timer) || timer != 77, 0);

	// Neither a child nor an exec's program has them.
	want("one that would end them", pp_timer_create(1, SIGKILL, 0, &timer), EAGAIN);
	want("delete", pp_timer_delete(5), 0);
	want("create", pp_timer_create(1, SIGKILL, 0, &timer), 0);
	want("soon", pp_timer_settime(timer, 0, 500 * MS, 0, 0), 0);
	const char *const child[] = { "/root/work/posix-more.wasm", "none", 0 };
	int pid = spawn(child, (struct pp_spawn){ .sigmask = info.sigmask });
	// A failed one keeps them.
	const char *const nope[] = { "/nope", 0 };
	want("exec", pp_exec(&(struct pp_spawn){ .path = nope[0], .argv = nope }, sizeof(struct pp_spawn)), ENOENT);
	uint64_t left[2] = { 0 };
	want("it goes on", pp_timer_gettime(timer, left) || !left[0], 0);
	if (fails)
		return 1;
	fflush(stdout);
	char text[12];
	snprintf(text, sizeof(text), "%d", pid);
	// Until the child has ended, and then past the moment of the timer that would kill it.
	const char *const next[] = { "sh", "-c", "while [ -d /proc/$0 ] && ! grep -q '^State:.Z' /proc/$0/status; do sleep 0.1; done; sleep 0.6; echo many ok", text, 0 };
	want("exec", pp_exec(&(struct pp_spawn){ .path = "sh", .argv = next, .flags = PP_SPAWN_SEARCH, .sigmask = info.sigmask }, sizeof(struct pp_spawn)), 0);
	return pid;
}

/* A child of do_many(). */
static int do_none(void)
{
	for (int i = 0; i < 256; i++)
		want("no timer", pp_timer_delete(i), EINVAL);
	nap(700 * MS);
	return done("none");
}

/* Timers by CPU time, which goes on while the program computes, and not while it sleeps. */
static int do_cputimers(void)
{
	uint64_t old[2], t;
	const uint32_t clocks[] = { 2, 3, PH_CLOCK(info.pid) };

	want("catch", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0), 0);
	for (int i = 0; i < 3; i++) {
		__wasi_clockid_t clock = i ? 3 : 2;
		int32_t timer = timer_of(clocks[i], SIGUSR1, 9);

		want("not going", pp_timer_gettime(timer, old) || old[0] || old[1], 0);
		t = now(clock);
		want("60 ms", pp_timer_settime(timer, 0, 60 * MS, 60 * MS, old) || old[0] || old[1], 0);
		nap(100 * MS);
		want("not by sleep", take(), 0);
		want("left", pp_timer_gettime(timer, old), 0);
		between("nearly all", old[0], 20 * MS, 60 * MS);
		want("the interval", old[1], 60 * MS);
		while (!take()) {
			work(100000);
			if (now(clock) - t > 5 * SEC)
				break;
		}
		between("goes off", now(clock) - t, 60 * MS, 2 * SEC);
		// Several while the signal waits.
		t = now(clock);
		while (now(clock) - t < 200 * MS)
			work(100000);
		want("its signal", wait_for(PP_SIG_ALL, 0), 0);
		want("which", si.signal == SIGUSR1 && si.code == PP_SI_TIMER && si.value == 9 && si.timer == timer, 1);
		between("and more", si.overrun, 1, 30);
		want("of the last", overrun(timer), si.overrun);

		// A moment, and one held back.
		block(PP_SIGBIT(SIGUSR1));
		t = now(clock) + 30 * MS;
		want("a moment", pp_timer_settime(timer, PP_TIMER_ABSTIME, t, 0, 0), 0);
		while (!pending() && now(clock) < t + 5 * SEC)
			work(100000);
		between("then", now(clock), t, t + SEC);
		want("held back", accept_of(PP_SIG_ALL, 0) || si.code != PP_SI_TIMER || si.timer != timer, 0);
		want("a past one", pp_timer_settime(timer, PP_TIMER_ABSTIME, 1, 0, 0), 0);
		want("at once", accept_of(PP_SIG_ALL, 0) || si.timer != timer, 0);
		// Ignored, then not: the next one is told.
		unblock(PP_SIGBIT(SIGUSR1));
		want("ignore", pp_sigaction(SIGUSR1, PP_SIG_IGN, 0), 0);
		want("a past one", pp_timer_settime(timer, PP_TIMER_ABSTIME, 1, 0, 0), 0);
		want("catch", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0), 0);
		want("nothing", take(), 0);
		want("a past one", pp_timer_settime(timer, PP_TIMER_ABSTIME, 1, 0, 0), 0);
		want("told", take(), PP_SIGBIT(SIGUSR1));
		want("off", pp_timer_settime(timer, 0, 0, 0, 0) | pp_timer_gettime(timer, old) || old[0], 0);
		want("delete", pp_timer_delete(timer), 0);
	}

	// What the clocks say.
	uint64_t ns = 0, other = 0, more;
	struct pp_rusage ru;
	want("cputime: NULL", pp_cputime(0, 0), EFAULT);
	want("cputime: none", pp_cputime(0x3fffffff, &ns) == ESRCH && pp_cputime(-1, &ns) == ESRCH && pp_cputime(1 << 22, &ns) == ESRCH, 1);
	want("not written", ns, 0);
	t = now(2);
	want("cputime", pp_cputime(0, &ns), 0);
	want("by its number", pp_cputime(info.pid, &other), 0);
	want("getrusage", pp_getrusage(PP_RUSAGE_SELF, &ru, sizeof(ru), &n), 0);
	more = now(2);
	want("one clock", t <= ns && ns <= other && other <= more, 1);
	// (Its two are counted in us.)
	between("both together", ru.user + ru.system, other - 100000, more);
	const char *const busy[] = { "sh", "-c", "while :; do :; done", 0 };
	int pid = spawn(busy, (struct pp_spawn){ 0 });
	nap(300 * MS);
	want("a child's", pp_cputime(pid, &ns), 0);
	between("it computes", ns, 10 * MS, 10 * SEC);
	want("kill", pp_kill(pid, SIGKILL), 0);
	want("child", reap(pid), 1000 + SIGKILL);
	want("no more", pp_cputime(pid, &ns), ESRCH);
	return done("cputimers");
}

static int sched(const char *what, int pid, uint32_t policy, int32_t priority)
{
	uint32_t p = 7;
	int32_t prio = 7;

	want(what, pp_getscheduler(pid, &p, &prio), 0);
	want(what, p, policy);
	want(what, prio, priority);
	return p == policy;
}

static int do_sched(int root)
{
	uint32_t policy = 7;
	int32_t priority = 7;
	const char *const show[] = { "/root/work/posix-more.wasm", "policy", 0 }, *const show_user[] = { "/tmp/w/posix-more.wasm", "policy", 0 }, *const *argv = root ? show : show_user;
	const struct pp_spawn fifo = { .flags = PP_SPAWN_SETSCHEDULER, .policy = PP_SCHED_FIFO, .priority = 7 };

	want("get: NULL", pp_getscheduler(0, 0, &priority) == EFAULT && pp_getscheduler(0, &policy, 0) == EFAULT, 1);
	want("get: none", pp_getscheduler(0x3fffffff, &policy, &priority), ESRCH);
	want("set: none", pp_setscheduler(0x3fffffff, 0, 0), ESRCH);
	want("nothing written", policy == 7 && priority == 7, 1);
	want("a policy that is none", pp_setscheduler(0, 3, 0), EINVAL);
	want("priorities that are none", pp_setscheduler(0, PP_SCHED_OTHER, 1) == EINVAL && pp_setscheduler(0, PP_SCHED_FIFO, 0) == EINVAL &&
		pp_setscheduler(0, PP_SCHED_RR, 100) == EINVAL && pp_setscheduler(0, PP_SCHED_RR, -1) == EINVAL, 1);
	sched("at first", 0, PP_SCHED_OTHER, 0);
	want("the same", pp_setscheduler(0, PP_SCHED_OTHER, 0), 0);
	want("spawn: a policy that is none", spawn(argv, (struct pp_spawn){ .flags = PP_SPAWN_SETSCHEDULER, .policy = 9, .priority = 1 }), -EINVAL);
	want("spawn: a pair that is none", spawn(argv, (struct pp_spawn){ .flags = PP_SPAWN_SETSCHEDULER, .policy = 1 }), -EINVAL);
	want("spawn: a priority alone, of another policy", spawn(argv, (struct pp_spawn){ .flags = PP_SPAWN_SETSCHEDPARAM, .priority = 1 }), -EINVAL);
	want("spawn: not read without the flag", reap(spawn(argv, (struct pp_spawn){ .policy = 9, .priority = 1 })), 0);
	if (!root) {
		want("not without the privilege", pp_setscheduler(0, PP_SCHED_FIFO, 1), EPERM);
		want("nor another's", pp_setscheduler(1, PP_SCHED_OTHER, 0), EPERM);
		want("nor a child", spawn(argv, fifo), -EPERM);
		sched("another's", 1, PP_SCHED_OTHER, 0);
		return done("sched");
	}
	want("a child", reap(spawn(argv, fifo)), 107);
	sched("not this one", 0, PP_SCHED_OTHER, 0);
	want("round robin", pp_setscheduler(info.pid, PP_SCHED_RR, 3), 0);
	sched("told", 0, PP_SCHED_RR, 3);
	want("a child has it", reap(spawn(argv, (struct pp_spawn){ 0 })), 203 % 256);
	want("with another priority", reap(spawn(argv, (struct pp_spawn){ .flags = PP_SPAWN_SETSCHEDPARAM, .policy = 9, .priority = 4 })), 204);
	want("both flags are the first", reap(spawn(argv, (struct pp_spawn){ .flags = PP_SPAWN_SETSCHEDPARAM | PP_SPAWN_SETSCHEDULER })), 0);
	int pid = spawn((const char *[]){ "sleep", "9", 0 }, (struct pp_spawn){ 0 });
	want("a child's", pp_setscheduler(pid, PP_SCHED_FIFO, 9), 0);
	sched("a child's", pid, PP_SCHED_FIFO, 9);
	want("kill", pp_kill(pid, SIGKILL), 0);
	want("child", reap(pid), 1000 + SIGKILL);
	const char *const nope[] = { "/nope", 0 };
	want("a failed exec", pp_exec(&(struct pp_spawn){ .path = nope[0], .argv = nope, .flags = PP_SPAWN_SETSCHEDULER, .policy = PP_SCHED_FIFO, .priority = 7 }, sizeof(struct pp_spawn)), ENOENT);
	sched("changes nothing", 0, PP_SCHED_RR, 3);
	if (done("sched"))
		return 1;
	want("exec", pp_exec(&(struct pp_spawn){ .path = argv[0], .argv = argv, .flags = PP_SPAWN_SETSCHEDPARAM, .priority = 5 }, sizeof(struct pp_spawn)), 0);
	return 1;
}

/* Another program's wall clock, and waits for a moment of it. */
static int do_wall(void)
{
	uint64_t start = now(0), hour = 3600 * SEC, at = start + hour;
	__wasi_subscription_t in[2] = {
		{ .userdata = 1, .u = { .tag = __WASI_EVENTTYPE_CLOCK, .u.clock = { .id = 0, .timeout = at, .flags = __WASI_SUBCLOCKFLAGS_SUBSCRIPTION_CLOCK_ABSTIME } } },
		{ .userdata = 2, .u = { .tag = __WASI_EVENTTYPE_CLOCK, .u.clock = { .id = 1, .timeout = 60 * SEC } } },
	};
	__wasi_event_t out[2];
	__wasi_size_t got = 0;
	int32_t timer = timer_of(0, SIGUSR1, 0), steady = timer_of(0, SIGUSR2, 0);

	want("catch", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0) | pp_sigaction(SIGUSR2, PP_SIG_CATCH, 0), 0);
	block(PP_SIGBIT(SIGUSR1) | PP_SIGBIT(SIGUSR2));
	want("a moment", pp_timer_settime(timer, PP_TIMER_ABSTIME, at, 0, 0), 0);
	want("a while", pp_timer_settime(steady, 0, hour, 0, 0), 0);
	puts("ready");
	fflush(stdout);
	want("poll_oneoff", __wasi_poll_oneoff(in, out, 2, &got), 0);
	want("the wall clock's", got == 1 && out[0].userdata == 1 && !out[0].error, 1);
	between("its time", now(0), at, at + 60 * SEC);
	want("a timer", accept_of(PP_SIG_ALL, 5 * SEC) || si.timer != timer, 0);
	uint64_t left[2] = { 0 };
	want("the other goes on", pp_timer_gettime(steady, left), 0);
	between("as if nothing was", left[0], hour - 60 * SEC, hour);
	return done("wall");
}
static int do_setclock(int root)
{
	uint64_t t = now(0), mono = now(1), set = t + 3600 * SEC + 1;

	for (uint32_t clock = 1; clock < 5; clock++)
		want("no other clock", pp_clock_settime(clock, t), EINVAL);
	if (!root) {
		want("without the privilege", pp_clock_settime(0, t), EPERM);
		return done("setclock");
	}
	want("an hour on", pp_clock_settime(0, set), 0);
	between("it is", now(0), set, set + 60 * SEC);
	between("the other goes on", now(1), mono, mono + 60 * SEC);
	int rc = reap(spawn((const char *[]){ "/root/work/posix-more.wasm", "date", 0 }, (struct pp_spawn){ 0 }));
	nap(300 * MS);
	want("back", pp_clock_settime(0, t + (now(1) - mono)), 0);
	between("it is", now(0), t, t + 60 * SEC);
	want("a program that started meanwhile", rc, 0);
	return done("setclock");
}

/* A word that a signal sets, in a program that computes without a call. */
static int do_word(int may)
{
	static uint32_t words[2];
	volatile uint32_t *word = words;
	uint32_t x = 1;

	ask("sigword", may);
	if (!may) {
		want("not here", pp_sigword(words), ENOSYS);
		return done("word");
	}
	want("outside", pp_sigword((uint32_t *)0xfffffff0u), EFAULT);
	want("not aligned", pp_sigword((uint32_t *)((char *)words + 1)), EINVAL);
	want("catch", pp_sigaction(SIGUSR1, PP_SIG_CATCH, 0) | pp_sigaction(SIGUSR2, PP_SIG_CATCH, 0), 0);
	want("one before", pp_kill(info.pid, SIGUSR2), 0);
	want("sigword", pp_sigword(words), 0);
	want("at once", *word, 1);
	*word = 0;
	want("take", take(), PP_SIGBIT(SIGUSR2));
	want("only once", *word, 0);
	puts("ready");
	fflush(stdout);
	for (int round = 0; round < 3; round++) {
		uint32_t i = 0;
		while (!*word && ++i < 4000000000u)
			x = x * 1664525 + (x >> 7);
		want("seen", *word, 1);
		*word = 0;
		want("which", take(), PP_SIGBIT(SIGUSR1));
		if (round < 2)
			printf("%d\n", round);
	}
	// Its own, known as kill returns; another word; none.
	want("kill", pp_kill(info.pid, SIGUSR1) || *word != 1, 0);
	want("another", pp_sigword(words + 1) || words[1] != 1, 0);
	words[0] = words[1] = 0;
	want("take", take(), PP_SIGBIT(SIGUSR1));
	want("kill", pp_kill(info.pid, SIGUSR1) || words[0] || word[1] != 1, 0);
	words[1] = 0;
	want("none", pp_sigword(0), 0);
	want("kill", pp_kill(info.pid, SIGUSR1) || words[0] || word[1], 0);
	take();
	// The memory still grows.
	char *p = malloc(8 << 20);
	want("memory", p != 0, 1);
	if (p) {
		memset(p, 0, 8 << 20);
		word = (uint32_t *)(p + (8 << 20) - 4 - (uint32_t)(uintptr_t)p % 4);
		want("a word in it", pp_sigword((uint32_t *)word) || pp_kill(info.pid, SIGUSR1) || !*word, 0);
	}
	return done("word");
}

int main(int argc, char **argv)
{
	const char *mode = argc > 1 ? argv[1] : "", *arg = argc > 2 ? argv[2] : "";

	setvbuf(stdout, 0, _IOLBF, 0);
	want("start_info", pp_start_info(&info, sizeof(info), &n), 0);
	if (!strcmp(mode, "held"))
		return do_held();
	if (!strcmp(mode, "ended"))
		return do_ended();
	if (!strcmp(mode, "timers"))
		return do_timers();
	if (!strcmp(mode, "many"))
		return do_many();
	if (!strcmp(mode, "none"))
		return do_none();
	if (!strcmp(mode, "cputimers"))
		return do_cputimers();
	if (!strcmp(mode, "sched"))
		return do_sched(!strcmp(arg, "root"));
	if (!strcmp(mode, "policy")) {
		uint32_t policy = 0;
		int32_t priority = 0;
		want("getscheduler", pp_getscheduler(0, &policy, &priority), 0);
		return fails ? 99 : (int)policy * 100 + priority;
	}
	if (!strcmp(mode, "date")) {
		// The guest's own clock, which this program's was read from.
		int32_t p[2];
		want("pipe", pd_pipe(p, 0), 0);
		struct pp_action out = { .op = PP_DUP2, .fd = 1, .arg = (uint32_t)p[1] };
		int pid = spawn((const char *[]){ "date", "+%s", 0 }, (struct pp_spawn){ .actions = &out, .n_actions = 1 });
		char line[32] = "";
		want("date", read(p[0], line, sizeof(line) - 1) > 0, 1);
		want("child", reap(pid), 0);
		uint64_t t = now(0) / SEC, there = strtoull(line, 0, 10);
		between("the same", t, there, there + 30);
		return fails != 0;
	}
	if (!strcmp(mode, "wall"))
		return do_wall();
	if (!strcmp(mode, "setclock"))
		return do_setclock(!strcmp(arg, "root"));
	if (!strcmp(mode, "word"))
		return do_word(!strcmp(arg, "shared"));
	return 9;
}

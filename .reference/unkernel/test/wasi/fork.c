// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// pp_fork() of the POSIX module (posix.h), for a program that Binaryen's
// Asyncify was run on, and with `refused` for the same one without it. Each
// case is a mode of its own. Run and judged by test/wasi-binfmt.ts.
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <wasi/api.h>
#include "posix.h"

static int fails;
static void want(const char *what, int64_t got, int64_t expect)
{
	if (got == expect)
		return;
	fails++;
	printf("%s: %lld, want %lld\n", what, (long long)got, (long long)expect);
	fflush(stdout);
}

enum { SIG_KILL = 9, SIG_USR1 = 10, SIG_ALRM = 14, SIG_TERM = 15, SIG_CHLD = 17, MS = 1000000 };

/* A global of wasm's, not of its memory: exported, as every one that the program sets. */
int __attribute__((address_space(1))) counter;

static _Alignas(16) char room[256 << 10];

static int32_t do_fork(uint32_t flags)
{
	int32_t pid = -7;
	int e = pp_fork(flags, room, sizeof(room), &pid);

	want("fork", e, 0);
	if (e)
		exit(9);
	return pid;
}

/* What a child found wrong is its exit code. */
static void done(void)
{
	fflush(stdout);
	_Exit(fails ? 1 : 0);
}

static struct pp_status wait_for(int32_t pid)
{
	struct pp_status st = { 0 };
	uint32_t n;

	want("wait", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &n), 0);
	want("the child waited for", st.pid, pid);
	return st;
}
static void joined(const char *what, int32_t pid, uint32_t state, uint32_t value)
{
	struct pp_status st = wait_for(pid);

	want(what, st.state, state);
	want(what, st.value, value);
}

static struct pp_start_info who(void)
{
	struct pp_start_info i = { 0 };
	uint32_t n;

	want("start_info", pp_start_info(&i, sizeof(i), &n), 0);
	return i;
}
static uint32_t has(const char *name)
{
	uint32_t yes = 7;

	want(name, posix_has(name, &yes), 0);
	return yes;
}
static uint64_t take(void)
{
	uint64_t got = 0;

	want("sigtake", pp_sigtake(PP_SIG_ALL, &got), 0);
	return got;
}
static void nap(int ms)
{
	usleep(ms * 1000);
}

/* Both go on from the call, each with its own memory, globals and stack. */
static int copy(uint32_t flags)
{
	static int word = 1;
	volatile int local = 1;
	size_t big = 20 << 20;
	char *heap = malloc(big), c;
	int32_t fds[2], pid, parent;
	struct pp_start_info me = who(), now;

	want("has fork", has("fork"), 1);
	want("has PP_FORK_SHARED", has("PP_FORK_SHARED"), 1);
	want("pipe", pd_pipe(fds, 0), 0);
	memset(heap, 'a', big);
	word = local = 2;
	counter = 2;
	pid = do_fork(flags);
	want("a static variable", word, 2);
	want("a local one", local, 2);
	want("a global of wasm's", counter, 2);
	want("the heap", heap[0] + heap[big / 2] + heap[big - 1], 3 * 'a');
	now = who();
	if (!pid) {
		want("its pid is another", now.pid != me.pid && now.pid > 0, 1);
		want("its parent", now.ppid, me.pid);
		want("getppid", pp_getppid(&parent), 0);
		want("its parent now", parent, me.pid);
		want("the rest of start_info", now.uid == me.uid && now.preopen == me.preopen && now.sigmask == me.sigmask, 1);
		word = local = counter = 3;
		heap[big - 1] = 'b';
		want("write", write(fds[1], "x", 1), 1);
		done();
	}
	want("the pid, as before", now.pid, me.pid);
	want("a pid", pid > 0, 1);
	want("what the child wrote", read(fds[0], &c, 1), 1);
	joined("the child", pid, PP_EXITED, 0);
	want("this memory is not the child's", word == 2 && local == 2 && heap[big - 1] == 'a', 1);
	want("nor are the globals", counter, 2);
	struct pp_status st;
	uint32_t n;
	want("no other child", pp_wait(PP_P_ALL, 0, PP_WAIT_EXITED, &st, sizeof(st), &n), ECHILD);
	free(heap);
	return 0;
}

static int32_t down(int n)
{
	volatile char frame[64];
	int32_t pid;

	memset((char *)frame, n, sizeof(frame));
	pid = n ? down(n - 1) : do_fork(0);
	for (unsigned i = 0; i < sizeof(frame); i++)
		if (frame[i] != (char)n)
			fails++;
	return pid;
}

/* From far down, and each child has one of its own; the last returns from main(). */
static int deep(void)
{
	int32_t pid = down(500);
	int depth = 0;

	while (!pid && ++depth < 3)
		pid = do_fork(0);
	want("frames", fails, 0);
	if (!pid)
		return 13;
	joined("a child of each", pid, PP_EXITED, 11 + depth);
	return depth ? 10 + depth : 0;
}

static uint32_t flags_of(int fd)
{
	uint32_t f = 99;
	int e = pd_getfd(fd, &f);

	return e ? 1000 + e : f;
}

static int descriptors(void)
{
	int32_t p[2], gone, other, pid;
	char b[8] = { 0 };
	__wasi_prestat_t pre;
	int f = open("/tmp/w/fork.txt", O_RDWR | O_CREAT | O_TRUNC, 0644);

	want("a file", f > 2 && write(f, "abcdef", 6) == 6, 1);
	want("a pipe", pd_pipe(p, 0), 0);
	want("dup", pd_dup(f, 0, &gone) | pd_dup(f, 0, &other), 0);
	want("close-on-fork", pd_setfd(gone, PD_FD_CLOFORK) | pd_setfd(other, 0) | pd_setfd(who().preopen, PD_FD_CLOFORK), 0);
	lseek(f, 2, SEEK_SET);
	pid = do_fork(0);
	if (!pid) {
		want("close-on-fork: closed", flags_of(gone), 1000 + EBADF);
		want("the others' flags", flags_of(f) == PD_FD_CLOEXEC && flags_of(other) == 0, 1);
		want("a read", read(f, b, 2), 2);
		want("its data", memcmp(b, "cd", 2), 0);
		want("the preopen was close-on-fork", __wasi_fd_prestat_get(who().preopen, &pre), EBADF);
		want("a path does not need it", pf_open(PF_CWD, "/tmp/w/fork.txt", PF_READ, 0, &gone), 0);
		close(p[1]);
		want("the parent's end of the pipe", read(p[0], b, 1), 1);
		want("its byte", b[0], 'p');
		want("then no more", read(p[0], b, 1), 0);
		done();
	}
	want("not in the parent", flags_of(gone), PD_FD_CLOFORK);
	want("nor its preopen", __wasi_fd_prestat_get(who().preopen, &pre), 0);
	want("write", write(p[1], "p", 1), 1);
	close(p[1]);
	joined("the child", pid, PP_EXITED, 0);
	want("one file, one offset", lseek(f, 0, SEEK_CUR), 4);
	unlink("/tmp/w/fork.txt");
	return 0;
}

/* What is made of signals goes along; signals, alarms and record locks do not. */
static int state(void)
{
	struct pf_lock l = { .type = PF_WRLCK, .whence = SEEK_SET };
	struct pp_siginfo si;
	int32_t me = who().pid, pid, sig, back[2], in[2];
	uint64_t old[2], mask;
	uint32_t n, um;
	char cwd[64], c;
	int f = open("/tmp/w/fork.lock", O_RDWR | O_CREAT, 0644);

	want("pipes", pd_pipe(back, 0) | pd_pipe(in, 0), 0);
	want("catch", pp_sigaction(SIG_USR1, PP_SIG_CATCH, 0) | pp_sigaction(SIG_CHLD, PP_SIG_CATCH, 0) | pp_sigaction(SIG_TERM, PP_SIG_IGN, 0), 0);
	want("sigfd", pp_sigfd(&sig), 0);
	want("mask", pp_sigmask(PP_SIG_BLOCK, PP_SIGBIT(40), &mask) | pp_sigaction(40, PP_SIG_CATCH, 0), 0);
	want("a signal for the parent, one held back", pp_kill(me, SIG_USR1) | pp_kill(me, 40), 0);
	want("alarm", pp_alarm(60000ull * MS, 0, old), 0);
	want("lock", pf_lock(f, 0, &l, sizeof(l)), 0);
	want("cwd, umask", pp_chdir("/usr/lib") | pf_umask(031, &um), 0);
	pid = do_fork(0);
	if (!pid) {
		want("no signal of the parent's", take(), 0);
		want("the mask", pp_sigmask(PP_SIG_UNBLOCK, PP_SIGBIT(40), &mask) || !(mask & PP_SIGBIT(40)), 0);
		want("nor one that was held back", take(), 0);
		want("no alarm", pp_alarm(PP_ALARM_KEEP, 0, old) || old[0], 0);
		want("the lock is the parent's", pf_getlock(f, 0, &l, sizeof(l), &n) || l.type != PF_WRLCK, 0);
		want("... by its pid", l.pid, me);
		want("cwd", pp_getcwd(cwd, sizeof(cwd), &n) || strcmp(cwd, "/usr/lib"), 0);
		want("umask", pf_umask(022, &um) || um != 031, 0);
		want("ignored", pp_kill(who().pid, SIG_TERM), 0);
		want("caught", pp_kill(who().pid, SIG_USR1) || pp_sigwait(PP_SIG_ALL, 5000ull * MS, &si, sizeof(si), &n) || si.signal != SIG_USR1, 0);
		// The parent's descriptor of sigfd is not this one's: neither hears of the other's signals.
		__wasi_subscription_t sub[2] = { { .u.tag = __WASI_EVENTTYPE_FD_READ, .u.u.fd_read.file_descriptor = sig },
			{ .u.tag = __WASI_EVENTTYPE_CLOCK, .u.u.clock = { .id = __WASI_CLOCKID_MONOTONIC, .timeout = 50 * MS } } };
		__wasi_event_t ev[2];
		__wasi_size_t got = 0;
		want("sigfd is not readable", __wasi_poll_oneoff(sub, ev, 2, &got) || got != 1 || ev[0].type != __WASI_EVENTTYPE_CLOCK, 0);
		want("a signal", pp_kill(who().pid, SIG_USR1), 0);
		want("then it is", __wasi_poll_oneoff(sub, ev, 1, &got) || got != 1 || ev[0].error, 0);
		want("... until it is taken", take(), PP_SIGBIT(SIG_USR1));
		write(back[1], "s", 1);
		read(in[0], &c, 1);
		done();
	}
	// The parent's own signal, not taken yet, ends one call.
	want("a call that waits", read(back[0], &c, 1) < 0 ? errno : 0, EINTR);
	want("the child has a signal", read(back[0], &c, 1), 1);
	want("the parent's are here", take() & ~PP_SIGBIT(SIG_CHLD), PP_SIGBIT(SIG_USR1));
	want("the alarm goes on", pp_alarm(0, 0, old) || !old[0], 0);
	want("the one held back too", pp_sigmask(PP_SIG_UNBLOCK, PP_SIGBIT(40), &mask) || take() != PP_SIGBIT(40), 0);
	want("go on", write(in[1], "g", 1), 1);
	do
		want("SIGCHLD", pp_sigwait(PP_SIG_ALL, 10000ull * MS, &si, sizeof(si), &n), 0);
	while (!fails && si.signal != SIG_CHLD);
	want("SIGCHLD's child", si.pid, pid);
	joined("the child", pid, PP_EXITED, 0);
	unlink("/tmp/w/fork.lock");
	return 0;
}

static int64_t value(int32_t sem)
{
	uint32_t v = 99;
	int e = pi_sem_getvalue(sem, &v);

	return e ? -(int64_t)e : v;
}

/* What was opened of posix.h's ipc before the fork: a semaphore's number and a queue's descriptor are both processes', what was asked of a queue and what an end undoes are the parent's. */
static int ipc(void)
{
	struct pi_sembuf op = { .num = 0, .op = 3, .flags = PI_UNDO };
	struct pp_siginfo si;
	struct pi_sem sv;
	int32_t first, s, back, q, set, pid;
	uint64_t old[2];
	uint32_t n, len, pr;
	char b[16] = "";
	const char *argv[] = { "none", NULL };
	struct pp_spawn none = { .path = "/none", .argv = argv, .actions = &(struct pp_action){ .op = PP_CLOSE, .fd = 200 }, .n_actions = 1 };

	pi_sem_unlink("/fork0"), pi_sem_unlink("/fork1"), pi_sem_unlink("/fork2"), pi_mq_unlink("/fork");
	want("semaphores", pi_sem_open("/fork0", PF_CREATE, 0600, 0, &first) || pi_sem_open("/fork1", PF_CREATE, 0600, 0, &s) || pi_sem_open("/fork2", PF_CREATE, 0600, 0, &back), 0);
	want("one is closed", pi_sem_close(first), 0);
	want("a queue, a set", pi_mq_open("/fork", PF_READ | PF_WRITE | PF_CREATE, 0600, 4, 16, &q) || pi_semget(0, 1, 0, 0600, &set), 0);
	want("signals", pp_sigaction(40, PP_SIG_CATCH, 0) | pp_sigaction(SIG_ALRM, PP_SIG_CATCH, 0), 0);
	// It has waited, for which the host may keep something that the child has not.
	want("a wait", pp_alarm(20 * MS, 0, old) || pi_sem_wait(s, 0, POSIX_FOREVER) != EINTR || take() != PP_SIGBIT(SIG_ALRM), 0);
	want("ask", pi_mq_notify(q, 40, 7), 0);
	want("to be undone", pi_semop(set, &op, 1, 0), 0);
	pid = do_fork(0);
	if (!pid) {
		want("the numbers", value(s) == 0 && value(back) == 0 && value(first) == -EINVAL, 1);
		want("a wait ends for a signal", pp_alarm(20 * MS, 0, old) || pi_sem_wait(s, 0, POSIX_FOREVER) != EINTR || take() != PP_SIGBIT(SIG_ALRM), 0);
		want("the parent goes on", pi_sem_post(back), 0);
		want("the parent's post", pi_sem_wait(s, 0, POSIX_FOREVER), 0);
		want("the parent asked, not this one", pi_mq_notify(q, PI_NOTIFY_NONE, 0) || pi_mq_notify(q, 40, 8) != EBUSY, 0);
		want("a failed exec", pp_exec(&none, sizeof(none)), ENOENT);
		want("a message", pi_mq_send(q, "child", 5, 1, POSIX_FOREVER), 0);
		want("the parent's", pi_sem_wait(s, 0, POSIX_FOREVER) || pi_mq_receive(q, b, 16, POSIX_FOREVER, &len, &pr) || len != 6 || memcmp(b, "parent", 6), 0);
		want("no signal here", take(), 0);
		want("closed here", pi_sem_close(back) || value(back) != -EINVAL || close(q), 0);
		done();
	}
	want("the child's post", pi_sem_wait(back, 0, POSIX_FOREVER), 0);
	want("go on", pi_sem_post(s), 0);
	want("told of the child's message", pp_sigwait(PP_SIGBIT(40), 20000ull * MS, &si, sizeof(si), &n) || si.code != PP_SI_MESGQ || si.value != 7 || si.pid != pid, 0);
	want("which is here", pi_mq_receive(q, b, 16, POSIX_FOREVER, &len, &pr) || len != 5 || memcmp(b, "child", 5), 0);
	want("ask again", pi_mq_notify(q, 0, 0) || pi_mq_notify(q, PI_NOTIFY_NONE, 0), 0);
	want("another message", pi_mq_send(q, "parent", 6, 1, POSIX_FOREVER) || pi_sem_post(s), 0);
	joined("the child", pid, PP_EXITED, 0);
	want("still open here", value(back), 0);
	want("the child's end undid nothing", pi_semval(set, 0, &sv, sizeof(sv), &n) || sv.value != 3, 0);
	want("end", pi_sem_unlink("/fork0") || pi_sem_unlink("/fork1") || pi_sem_unlink("/fork2") || pi_mq_unlink("/fork") || pi_semctl(set, PI_RMID, 0, 0, 0), 0);
	return 0;
}

/* Two that are connected, one end each; a listener that both take from; and a descriptor that the child sends back. */
static int sockets(void)
{
	struct ps_sockaddr_in at = { .family = PS_AF_INET, .addr = { 127, 0, 0, 1 } };
	struct ps_cmsg *control;
	_Alignas(4) char room_[sizeof(struct ps_cmsg) + sizeof(int32_t)] = { 0 };
	char b[8] = "";
	struct ps_msg m = { .iov = &(struct ps_iovec){ b, 5 }, .iovlen = 1, .control = (void *)room_, .controllen = sizeof(room_) };
	int32_t pair[2], listener, pid, c, fds[2];
	uint32_t n, len;

	want("a pair", ps_socketpair(PS_AF_UNIX, PS_SOCK_STREAM, 0, 0, pair), 0);
	want("a listener", ps_socket(PS_AF_INET, PS_SOCK_STREAM, 0, 0, &listener) || ps_bind(listener, &at, sizeof(at)) || ps_listen(listener, 4) || ps_getsockname(listener, &at, sizeof(at), &len), 0);
	pid = do_fork(0);
	control = (void *)room_;
	if (!pid) {
		close(pair[0]);
		want("the parent's", ps_recvfrom(pair[1], b, 5, PS_MSG_WAITALL, 0, 0, 0, &n) || n != 5 || memcmp(b, "there", 5), 0);
		want("accept", ps_accept(listener, 0, 0, 0, 0, &c), 0);
		want("its first", read(c, b, 1) != 1 || b[0] != 'c', 0);
		want("a pipe", pd_pipe(fds, 0) || write(fds[1], "pipe", 4) != 4, 0);
		*control = (struct ps_cmsg){ .len = sizeof(room_), .level = PS_SOL_SOCKET, .type = PS_SCM_RIGHTS };
		memcpy(control + 1, &fds[0], 4);
		memcpy(b, "takes", 5);
		want("sendmsg", ps_sendmsg(pair[1], &m, sizeof(m), 0, &n) || n != 5, 0);
		want("the end", read(pair[1], b, 1), 0);
		done();
	}
	close(pair[1]);
	want("send", ps_sendto(pair[0], "there", 5, 0, 0, 0, &n) || n != 5, 0);
	want("connect", ps_socket(PS_AF_INET, PS_SOCK_STREAM, 0, 0, &c) || ps_connect(c, &at, sizeof(at)) || write(c, "c", 1) != 1, 0);
	want("recvmsg", ps_recvmsg(pair[0], &m, sizeof(m), 0, &n) || n != 5 || memcmp(b, "takes", 5), 0);
	memcpy(&fds[0], control + 1, 4);
	want("the child's pipe", m.controllen == sizeof(room_) && read(fds[0], b, 4) == 4 && !memcmp(b, "pipe", 4), 1);
	want("no more", ps_shutdown(pair[0], PS_SHUT_WR), 0);
	joined("the child", pid, PP_EXITED, 0);
	want("the end of a child", read(pair[0], b, 1), 0);
	return 0;
}

static uint64_t mono(void)
{
	__wasi_timestamp_t t = 0;

	__wasi_clock_time_get(1, 1, &t);
	return t;
}

/* Two processes wait for one listener's connections: who comes too late for one waits on, until the time is up or a signal comes. */
static int accepts(void)
{
	struct ps_sockaddr_in at = { .family = PS_AF_INET, .addr = { 127, 0, 0, 1 } };
	uint64_t limit = 400 * (uint64_t)MS;
	int32_t listener, c, pid, killer;
	uint32_t len;

	want("a listener", ps_socket(PS_AF_INET, PS_SOCK_STREAM, 0, 0, &listener) || ps_bind(listener, &at, sizeof(at)) || ps_listen(listener, 4) || ps_getsockname(listener, &at, sizeof(at), &len), 0);
	want("a time limit", ps_setsockopt(listener, PS_SOL_SOCKET, PS_SO_RCVTIMEO, &limit, sizeof(limit)), 0);
	for (int i = 0; i < 12; i++) {
		int32_t client = do_fork(0);
		if (!client) {
			usleep(100000);
			want("connect", ps_socket(PS_AF_INET, PS_SOCK_STREAM, 0, 0, &c) || ps_connect(c, &at, sizeof(at)), 0);
			usleep(500000);
			done();
		}
		pid = do_fork(0);
		uint64_t t = mono();
		int e = ps_accept(listener, 0, 0, 0, 0, &c);
		want("got it, or the time was up", e == 0 || e == EAGAIN, 1);
		want("in time", mono() - t < 3000 * (uint64_t)MS, 1);
		if (!pid)
			_Exit(fails ? 1 : e ? 20 : 10);
		uint32_t other = wait_for(pid).value;
		want("one of the two", (e ? 20 : 10) + other, 30);
		if (!e)
			close(c);
		joined("the client", client, PP_EXITED, 0);
	}
	/* And a signal. */
	limit = 0;
	want("no time limit", ps_setsockopt(listener, PS_SOL_SOCKET, PS_SO_RCVTIMEO, &limit, sizeof(limit)), 0);
	want("catch", pp_sigaction(SIG_USR1, PP_SIG_CATCH, 0), 0);
	const int32_t me = who().pid;
	killer = do_fork(0);
	if (!killer) {
		usleep(200000);
		want("kill", pp_kill(me, SIG_USR1), 0);
		done();
	}
	want("a signal ends it", ps_accept(listener, 0, 0, 0, 0, &c), EINTR);
	joined("who sent it", killer, PP_EXITED, 0);
	return 0;
}

/* The wall clock was set before the fork: the child has it as it is. */
static int clocks(void)
{
	__wasi_timestamp_t was = 0, t = 0;
	const uint64_t hour = 3600000 * (uint64_t)MS, from = mono();
	int32_t pid;

	__wasi_clock_time_get(0, 1, &was);
	want("an hour on", pp_clock_settime(0, was + hour), 0);
	pid = do_fork(0);
	if (!pid) {
		__wasi_clock_time_get(0, 1, &t);
		want("the child's clock", t >= was + hour && t < was + hour + 60000 * (uint64_t)MS, 1);
		done();
	}
	joined("the child", pid, PP_EXITED, 0);
	want("back", pp_clock_settime(0, was + (mono() - from)), 0);
	return 0;
}

/* Close-on-fork of a descriptor with a high number (run with a limit above it). */
static int high(void)
{
	uint32_t flags = 0;
	int32_t pid;

	want("dup2", pd_dup2(1, 70000) | pd_dup2(1, 70001), 0);
	want("close-on-fork", pd_setfd(70000, PD_FD_CLOFORK) || pd_getfd(70000, &flags) || flags != PD_FD_CLOFORK, 0);
	want("not that one", pd_setfd(70001, 0), 0);
	pid = do_fork(0);
	if (!pid) {
		want("closed", pd_getfd(70000, &flags), EBADF);
		want("there", pd_getfd(70001, &flags), 0);
		done();
	}
	joined("the child", pid, PP_EXITED, 0);
	want("the parent's", pd_getfd(70000, &flags), 0);
	return 0;
}

/* Whose timer the next `sig` is of; another signal may end the wait. */
static int32_t timer_of(uint32_t sig)
{
	struct pp_siginfo si;
	uint32_t n;
	int e;

	while ((e = pp_sigwait(PP_SIGBIT(sig), 5000ull * MS, &si, sizeof(si), &n)) == EINTR)
		;
	return e ? -e : si.code == PP_SI_TIMER ? si.timer : -1;
}
/* Timers are the parent's, and so is a signal of one that is noted. */
static int timers(void)
{
	struct pp_siginfo si;
	const uint64_t both = PP_SIGBIT(SIG_USR1) | PP_SIGBIT(SIG_ALRM);
	uint64_t left[2], old;
	int32_t t[2], own, pid;
	uint32_t n;

	want("catch", pp_sigaction(SIG_USR1, PP_SIG_CATCH, 0) | pp_sigaction(SIG_ALRM, PP_SIG_CATCH, 0), 0);
	want("by the monotonic clock", pp_timer_create(1, SIG_USR1, 5, &t[0]) || pp_timer_settime(t[0], 0, 20 * MS, 20 * MS, 0), 0);
	want("by CPU time", pp_timer_create(2, SIG_ALRM, 6, &t[1]) || pp_timer_settime(t[1], 0, 1, 1, 0), 0);
	want("both go off", timer_of(SIG_USR1) == t[0] && timer_of(SIG_ALRM) == t[1], 1);
	nap(30);
	pid = do_fork(0);
	if (!pid) {
		want("no signal of one", take(), 0);
		for (int i = 0; i < 2; i++)
			want("no such timer", pp_timer_gettime(t[i], left) != EINVAL || pp_timer_settime(t[i], 0, 1, 0, 0) != EINVAL || pp_timer_getoverrun(t[i], &n) != EINVAL || pp_timer_delete(t[i]) != EINVAL, 0);
		nap(60);
		want("nor later", take(), 0);
		for (uint32_t i = 0; i < 256; i++)
			want("as many of its own as there can be", pp_timer_create(1, i ? 0 : SIG_USR1, 7, i ? &t[1] : &own), 0);
		want("which are all", pp_timer_create(1, 0, 0, &t[1]), EAGAIN);
		want("it goes off", pp_timer_settime(own, 0, MS, 0, 0) || pp_sigwait(PP_SIG_ALL, 5000ull * MS, &si, sizeof(si), &n) || si.timer != own || si.value != 7, 0);
		done();
	}
	// They would end the wait.
	want("mask", pp_sigmask(PP_SIG_BLOCK, both, &old), 0);
	take();
	joined("the child", pid, PP_EXITED, 0);
	want("unblock", pp_sigmask(PP_SIG_UNBLOCK, both, &old), 0);
	take();
	want("the parent's go on", timer_of(SIG_USR1) != t[0] || pp_timer_gettime(t[0], left) || left[1] != 20 * MS, 0);
	want("the one by CPU time", timer_of(SIG_ALRM), t[1]);
	return 0;
}

#ifdef WORD
/* The word for signals is a copy's too: each one's own signals set its own. */
static int word(void)
{
	static volatile uint32_t heard;
	int32_t pid, grandchild, p[2];
	uint32_t x = 1;
	char c;

	want("has", has("sigword"), 1);
	want("catch, a word", pp_sigaction(SIG_USR1, PP_SIG_CATCH, 0) | pp_sigword((uint32_t *)&heard) | pd_pipe(p, 0), 0);
	pid = do_fork(0);
	if (!pid) {
		want("nothing yet", heard, 0);
		want("its own", pp_kill(who().pid, SIG_USR1) || heard != 1, 0);
		heard = 0;
		want("take", take(), PP_SIGBIT(SIG_USR1));
		write(p[1], "r", 1);
		for (uint32_t i = 0; !heard && i < 4000000000u; i++)
			x = x * 1664525 + (x >> 7);
		want("the parent's, while it computes", heard, 1);
		heard = 0;
		want("take", take(), PP_SIGBIT(SIG_USR1));
		char *more = malloc(8 << 20);
		memset(more, 1, 8 << 20);
		grandchild = do_fork(0);
		if (!grandchild) {
			want("a copy of a copy", more[(8 << 20) - 1], 1);
			want("has it too", pp_kill(who().pid, SIG_USR1) || heard != 1, 0);
			done();
		}
		joined("the child's child", grandchild, PP_EXITED, 0);
		want("which was its own", heard, 0);
		want("none any more", pp_sigword(0) || pp_kill(who().pid, SIG_USR1) || heard || take() != PP_SIGBIT(SIG_USR1), 0);
		grandchild = do_fork(0);
		if (!grandchild) {
			want("nor in a copy", pp_kill(who().pid, SIG_USR1) || heard, 0);
			done();
		}
		joined("the other one", grandchild, PP_EXITED, 0);
		done();
	}
	want("ready", read(p[0], &c, 1), 1);
	nap(100);
	want("a signal for the child", pp_kill(pid, SIG_USR1), 0);
	joined("the child", pid, PP_EXITED, 0);
	want("none for the parent", heard, 0);
	want("its own", pp_kill(who().pid, SIG_USR1) || heard != 1, 0);
	return 0;
}
#endif

/* The ways that a child ends, and one that outlives its parent. */
static int ends(void)
{
	int32_t pid, p[2];
	char c;
	const char *argv[] = { "sh", "-c", "exit 5", NULL };
	struct pp_spawn sp = { .path = "/bin/sh", .argv = argv };

	pid = do_fork(0);
	if (!pid) {
		pp_exec(&sp, sizeof(sp));
		done();
	}
	joined("exec in the child", pid, PP_EXITED, 5);
	argv[2] = "exit 6";
	pid = do_fork(PP_FORK_SHARED);
	if (!pid) {
		pp_exec(&sp, sizeof(sp));
		_Exit(127);
	}
	joined("... as after vfork()", pid, PP_EXITED, 6);
	sp.path = "/none";
	pid = do_fork(0);
	if (!pid) {
		want("a failed exec", pp_exec(&sp, sizeof(sp)), ENOENT);
		_Exit(fails ? 1 : 4);
	}
	joined("... goes on", pid, PP_EXITED, 4);
	pid = do_fork(0);
	if (!pid)
		__builtin_trap();
	joined("a trap", pid, PP_EXITED, 134);
	pid = do_fork(0);
	if (!pid)
		for (;;)
			;
	want("kill", pp_kill(pid, SIG_KILL), 0);
	joined("killed while it computes", pid, PP_KILLED, SIG_KILL);
	// Killed at once, whatever the host has of it by then.
	for (int i = 0; i < 10; i++) {
		pid = do_fork(0);
		if (!pid)
			for (;;)
				nap(1000);
		want("kill", pp_kill(pid, SIG_KILL), 0);
		joined("killed at once", pid, PP_KILLED, SIG_KILL);
	}
	// A child of the shell's, too: all run at once.
	int32_t all[4];
	want("pipe", pd_pipe(p, 0), 0);
	for (int i = 0; i < 4; i++) {
		all[i] = do_fork(0);
		if (!all[i]) {
			close(p[1]);
			read(p[0], &c, 1);
			_Exit(40 + i);
		}
	}
	close(p[1]);
	for (int i = 0; i < 4; i++)
		joined("four at once", all[i], PP_EXITED, 40 + i);
	pid = do_fork(0);
	if (!pid) {
		int32_t me = who().pid, up = 0;

		pid = do_fork(0);
		if (pid)
			_Exit(0);
		for (int i = 0; i < 500 && (pp_getppid(&up), up == me); i++)
			nap(10);
		want("an orphan's parent is another", up != me, 1);
		puts("orphan ok");
		done();
	}
	joined("the first of two", pid, PP_EXITED, 0);
	return 0;
}

static int refused(void)
{
	int32_t pid = -5;
	char *end = (char *)(__builtin_wasm_memory_size(0) << 16);

	if (!has("fork")) {
		want("has PP_FORK_SHARED", has("PP_FORK_SHARED"), 0);
		want("a program that it is not for", pp_fork(0, room, sizeof(room), &pid), ENOTSUP);
		want("... whatever the arguments", pp_fork(99, 0, 1, 0), ENOTSUP);
		want("... a shared one", pp_fork(PP_FORK_SHARED, room, sizeof(room), &pid), ENOTSUP);
		want("nothing written", pid, -5);
		printf("no fork, ");
		return 0;
	}
	want("another flag", pp_fork(2, room, sizeof(room), &pid), EINVAL);
	want("no stack", pp_fork(0, 0, sizeof(room), &pid), EFAULT);
	want("no pid", pp_fork(0, room, sizeof(room), 0), EFAULT);
	want("a stack that ends outside", pp_fork(0, end - 64, 128, &pid), EFAULT);
	want("a pid outside", pp_fork(0, room, sizeof(room), (int32_t *)(end - 2)), EFAULT);
	want("pointers before flags", pp_fork(2, 0, 4, &pid), EFAULT);
	want("too little room", pp_fork(0, room, 12, &pid), EINVAL);
	want("not aligned", pp_fork(0, room + 2, 1024, &pid), EINVAL);
	want("nothing written", pid, -5);
	pid = do_fork(0);
	if (!pid)
		done();
	joined("it still works", pid, PP_EXITED, 0);
	return 0;
}

int main(int argc, char **argv)
{
	const char *mode = argc > 1 ? argv[1] : "";
	int r = 1;

	if (!strcmp(mode, "copy"))
		r = copy(0);
	else if (!strcmp(mode, "shared"))
		r = copy(PP_FORK_SHARED);
	else if (!strcmp(mode, "deep"))
		r = deep();
	else if (!strcmp(mode, "descriptors"))
		r = descriptors();
	else if (!strcmp(mode, "state"))
		r = state();
	else if (!strcmp(mode, "ipc"))
		r = ipc();
	else if (!strcmp(mode, "sockets"))
		r = sockets();
	else if (!strcmp(mode, "accepts"))
		r = accepts();
	else if (!strcmp(mode, "clocks"))
		r = clocks();
	else if (!strcmp(mode, "high"))
		r = high();
	else if (!strcmp(mode, "timers"))
		r = timers();
#ifdef WORD
	else if (!strcmp(mode, "word"))
		r = word();
#endif
	else if (!strcmp(mode, "ends"))
		r = ends();
	else if (!strcmp(mode, "refused"))
		r = refused();
	else if (!strcmp(mode, "small")) {
		// Too little for the stack: Asyncify's own trap.
		int32_t pid;
		pp_fork(0, room, 16, &pid);
	} else if (!strcmp(mode, "limit")) {
		int32_t pid = -5;
		want("beyond the limit", pp_fork(0, room, sizeof(room), &pid), EAGAIN);
		want("nothing written", pid, -5);
		r = 0;
	}
	if (r)
		return r;
	if (!fails)
		printf("%s ok\n", mode);
	return fails != 0;
}

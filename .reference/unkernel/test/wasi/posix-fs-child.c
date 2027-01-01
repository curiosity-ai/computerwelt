// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The files of posix.h with its children and signals: what a child and an
// exec'd program get of pf_open()'s descriptors and pf_lock()'s locks, a signal
// while one waits for a lock, and what makes a file longer than pp_setrlimit()
// or its file system lets it. One check per mode (argv[1]), run and judged by
// test/wasi-binfmt.ts. posix-fs.c is without its processes.
//   posix-fs-child.wasm child PROG   PROG is posix-fs.wasm
//   posix-fs-child.wasm exec PROG    "locked": the locks ended
//   posix-fs-child.wasm exec0 PROG   "Resource temporarily unavailable": they did not
//   posix-fs-child.wasm wait         prints "ready", then a SIGUSR1 comes
//   posix-fs-child.wasm fexec        programs at a descriptor, itself (`say`) among them
//   posix-fs-child.wasm holder       has the lock until its stdin ends
//   posix-fs-child.wasm limit DIR MOST   the file system of DIR has files of at most MOST bytes; then ends by SIGXFSZ
#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <wasi/api.h>
#include "posix.h"

#define FILE_ "/tmp/w/childlock"
#define USR1 10
#define XFSZ 25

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
static int32_t open_(void)
{
	int32_t fd = -1;

	want("open", pf_open(PF_CWD, FILE_, PF_READ | PF_WRITE | PF_CREATE, 0600, &fd), 0);
	return fd;
}
static int lock(int32_t fd, uint32_t flags)
{
	return pf_lock(fd, flags, &(struct pf_lock){ .type = PF_WRLCK }, sizeof(struct pf_lock));
}
/* The exit code of sh -c CMD, with those actions. */
static int64_t sh(const char *cmd, const struct pp_action *actions, uint32_t n)
{
	const char *argv[] = { "sh", "-c", cmd, 0 };
	struct pp_status st = { 0 };
	int32_t pid = -1;

	fflush(stdout);
	want("spawn", pp_spawn(&(struct pp_spawn){ .path = "sh", .argv = argv, .flags = PP_SPAWN_SEARCH, .actions = actions, .n_actions = n }, sizeof(struct pp_spawn), &pid), 0);
	want("wait", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }) || st.state != PP_EXITED, 0);
	return st.value;
}

static int do_child(const char *prog)
{
	int32_t fd = open_();
	char has[64], can[256];

	want("lock", lock(fd, 0), 0);
	snprintf(has, sizeof(has), "[ -e /proc/self/fd/%d ]", fd);
	want("not passed on", sh(has, 0, 0), 1);
	want("... unless told", sh(has, &(struct pp_action){ .op = PP_DUP2, .fd = fd, .arg = fd }, 1), 0);
	snprintf(can, sizeof(can), "[ \"$(%s lock " FILE_ ")\" = 'Resource temporarily unavailable' ]", prog);
	want("the lock is this process's", sh(can, 0, 0), 0);
	want("... still, after the children", sh(can, 0, 0), 0);
	want("... and a truncate by name", pf_truncate(PF_CWD, FILE_, 1) || pf_truncate(fd, FILE_, 0) || sh(can, 0, 0), 0);
	want("unlock", pf_lock(fd, 0, &(struct pf_lock){ .type = PF_UNLCK }, sizeof(struct pf_lock)), 0);
	// The open file's lock is a child's too, that has its descriptor: it ends with the last one.
	int32_t file = open_(), pid = -1;
	struct pp_status st;

	want("OFD", lock(file, PF_LOCK_OFD), 0);
	want("... in another's way", sh(can, 0, 0), 0);
	want("spawn", pp_spawn(&(struct pp_spawn){ .path = "sleep", .argv = (const char *[]){ "sleep", "0.7", 0 }, .flags = PP_SPAWN_SEARCH,
		.actions = &(struct pp_action){ .op = PP_DUP2, .fd = file, .arg = file }, .n_actions = 1 }, sizeof(struct pp_spawn), &pid), 0);
	want("close", close(file), 0);
	want("the child has it", lock(fd, PF_LOCK_OFD), EAGAIN);
	want("... until its end", lock(fd, PF_LOCK_OFD | PF_LOCK_WAIT), 0);
	want("which came", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }), 0);
	return done("child");
}
static int do_exec(const char *prog, int std)
{
	char cmd[256];
	const char *argv[] = { "sh", "-c", cmd, 0 };
	int32_t fd = open_();

	if (std) {
		want("dup2", pd_dup2(fd, 0), 0);
		close(fd);
		fd = 0;
	}
	want("lock", lock(fd, 0), 0);
	// The shell goes on (`:`), as the lock's process; the program is another.
	snprintf(cmd, sizeof(cmd), "%s lock " FILE_ "; :", prog);
	fflush(stdout);
	want("exec", pp_exec(&(struct pp_spawn){ .path = "sh", .argv = argv, .flags = PP_SPAWN_SEARCH }, sizeof(struct pp_spawn)), 0);
	return 1;
}
static int do_holder(void)
{
	char c;

	if (lock(open_(), 0) || write(1, "x", 1) != 1)
		return 1;
	return read(0, &c, 1) != 0;
}
static int do_wait(const char *me)
{
	const char *argv[] = { me, "holder", 0 };
	int32_t in[2], out[2], pid = -1, fd = open_();
	uint64_t taken = 0;
	struct pp_status st;
	char c;

	want("sigaction", pp_sigaction(USR1, PP_SIG_CATCH, 0), 0);
	want("pipes", pd_pipe(in, 0) || pd_pipe(out, 0), 0);
	const struct pp_action a[] = { { .op = PP_DUP2, .fd = 0, .arg = in[0] }, { .op = PP_DUP2, .fd = 1, .arg = out[1] } };
	want("spawn", pp_spawn(&(struct pp_spawn){ .path = me, .argv = argv, .actions = a, .n_actions = 2 }, sizeof(struct pp_spawn), &pid), 0);
	want("it has the lock", read(out[0], &c, 1), 1);
	struct pf_lock l = { .type = PF_RDLCK };
	uint32_t known;
	want("its lock", pf_getlock(fd, 0, &l, sizeof(l), &known) || l.pid != pid || l.start || l.len, 0);
	printf("ready\n");
	fflush(stdout);
	want("a signal ends the wait", lock(fd, PF_LOCK_WAIT), EINTR);
	want("the signal", pp_sigtake(PP_SIG_ALL, &taken) || taken != PP_SIGBIT(USR1), 0);
	want("the lock is not had", lock(fd, 0), EAGAIN);
	close(in[1]);
	want("the next wait has it", lock(fd, PF_LOCK_WAIT), 0);
	want("its end", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }) || st.value, 0);
	return done("wait");
}

/* The size of `fd`'s file. */
static int64_t size_of(int32_t fd)
{
	__wasi_filestat_t st;

	return __wasi_fd_filestat_get(fd, &st) ? -1 : (int64_t)st.size;
}
/* The ways to make the file "limit" `size` bytes long: by name from the root, by name from its directory, and as `fd`. */
enum { BY_PATH, BY_DIR, BY_FD, ALLOCATE, WAYS };
static int longer(int way, int32_t dir, const char *path, int32_t fd, int64_t size)
{
	return way == BY_PATH ? pf_truncate(PF_CWD, path, size) : way == BY_DIR ? pf_truncate(dir, "limit", size) :
		way == BY_FD ? __wasi_fd_filestat_set_size(fd, size) : __wasi_fd_allocate(fd, 0, size);
}
/* Takes one SIGXFSZ, the system's; whether none came. */
static int none_came(void)
{
	struct pp_siginfo si;
	int e = pp_sigwait(PP_SIG_ALL, 0, &si, sizeof(si), &(uint32_t){ 0 });

	if (!e)
		want("SIGXFSZ, the system's", si.signal != XFSZ || si.code != PP_SI_OTHER || si.pid || si.uid, 0);
	return e == ETIMEDOUT;
}
static int do_limit(const char *in, int64_t most)
{
	static const char *const ways[] = { "pf_truncate", "pf_truncate from a directory", "fd_filestat_set_size", "fd_allocate" };
	static const char data[100];
	const int64_t lim = 8192;
	char path[256];
	int32_t dir = -1, fd = -1;
	uint64_t old;

	snprintf(path, sizeof(path), "%s/limit", in);
	want("open", pf_open(PF_CWD, in, PF_READ | PF_DIRECTORY, 0, &dir) || pf_open(PF_CWD, path, PF_READ | PF_WRITE | PF_CREATE, 0600, &fd), 0);
	want("catch", pp_sigaction(XFSZ, PP_SIG_CATCH, 0), 0);

	// The file system's own limit: no signal, and nothing done. (MOST itself is taken, if it needs no space: where it is INT64_MAX here.)
	for (int w = 0; w < ALLOCATE; w++) {
		if (most == INT64_MAX) {
			want(ways[w], longer(w, dir, path, fd, most), 0);
			want("... that long", size_of(fd), most);
			want("... short again", longer(w, dir, path, fd, 0) || size_of(fd), 0);
		} else {
			want(ways[w], longer(w, dir, path, fd, most + 1), EFBIG);
			want(ways[w], longer(w, dir, path, fd, INT64_MAX), EFBIG);
			want("... as it was", size_of(fd), 0);
		}
	}
	want("allocate beyond any", __wasi_fd_allocate(fd, INT64_MAX, 1), EFBIG);
	want("no signal", none_came(), 1);

	// The process's: EFBIG and SIGXFSZ, once, also when that is blocked for the call.
	want("setrlimit", pp_setrlimit(PP_RLIMIT_FSIZE, lim, PP_RLIM_INFINITY), 0);
	for (int w = 0; w < WAYS; w++) {
		for (int blocked = 0; blocked < 2; blocked++) {
			want("block", blocked ? pp_sigmask(PP_SIG_BLOCK, PP_SIGBIT(XFSZ), &old) : 0, 0);
			want(ways[w], longer(w, dir, path, fd, lim + 1), EFBIG);
			want("... blocked", blocked && !none_came(), 0);
			want("unblock", blocked ? pp_sigmask(PP_SIG_UNBLOCK, PP_SIGBIT(XFSZ), &old) : 0, 0);
			want(ways[w], none_came(), 0);
			want("... once", none_came(), 1);
			want("... as it was", size_of(fd), 0);
		}
		want("INT64_MAX", w == ALLOCATE ? EFBIG : longer(w, dir, path, fd, INT64_MAX), EFBIG);
		want("... came", none_came(), w == ALLOCATE);
		want("up to the limit", longer(w, dir, path, fd, lim) || size_of(fd) != lim, 0);
		want("back", longer(BY_FD, dir, path, fd, 0), 0);
	}
	want("a write that starts below it", pwrite(fd, data, sizeof(data), lim - 10), 10);
	want("no signal", none_came(), 1);

	// A file that is longer already may be cut, and stays writable below the limit.
	want("no limit", pp_setrlimit(PP_RLIMIT_FSIZE, PP_RLIM_INFINITY, PP_RLIM_INFINITY) || longer(BY_FD, dir, path, fd, 4 * lim), 0);
	want("a limit again", pp_setrlimit(PP_RLIMIT_FSIZE, lim, PP_RLIM_INFINITY), 0);
	for (int w = 0; w < ALLOCATE; w++)
		want("cut to more than the limit", longer(w, dir, path, fd, (4 - w) * lim - 1) || size_of(fd) != (4 - w) * lim - 1, 0);
	want("a write below it", pwrite(fd, data, 1, 0), 1);
	want("no signal", none_came(), 1);
	want("one beyond it, in the file", pwrite(fd, data, 1, lim) < 0 && errno == EFBIG, 1);
	want("SIGXFSZ", none_came(), 0);

	want("ignore", pp_sigaction(XFSZ, PP_SIG_IGN, 0), 0);
	want("ignored", longer(BY_PATH, dir, path, fd, 4 * lim), EFBIG);
	want("the default again", pp_sigaction(XFSZ, PP_SIG_DFL, 0), 0);
	done("limit");
	fflush(stdout);
	longer(BY_PATH, dir, path, fd, 4 * lim);
	printf("SIGXFSZ did not end it\n");
	return 1;
}

/* A program at a PF_EXEC descriptor, by its path in /proc/self/fd: a native one, a script, a wasm one, and one in this one's place. */
static int do_fexec(const char *prog)
{
	const char *files[] = { "/bin/busybox", "/tmp/w/pf/script", prog };
	const char *args[][4] = { { "echo", "native", 0 }, { "script", "one", 0 }, { "wasm", "say", "wasm", 0 } };
	struct pp_status st;
	char path[32];
	int32_t fd = -1, pid;

	for (int i = 0; i < 3; i++) {
		want("open", pf_open(PF_CWD, files[i], PF_EXEC, 0, &fd), 0);
		snprintf(path, sizeof(path), "/proc/self/fd/%d", fd);
		fflush(stdout);
		want("spawn", pp_spawn(&(struct pp_spawn){ .path = path, .argv = args[i] }, sizeof(struct pp_spawn), &pid), 0);
		want("its end", pp_wait(PP_P_PID, pid, PP_WAIT_EXITED, &st, sizeof(st), &(uint32_t){ 0 }) || st.state != PP_EXITED || st.value, 0);
		if (i < 2)
			close(fd);
	}
	want("none there", pp_spawn(&(struct pp_spawn){ .path = "/proc/self/fd/99", .argv = args[0] }, sizeof(struct pp_spawn), &pid), ENOENT);
	if (fails)
		return 1;
	return pp_exec(&(struct pp_spawn){ .path = path, .argv = (const char *[]){ "exec", "say", "exec", 0 } }, sizeof(struct pp_spawn));
}

int main(int argc, char **argv)
{
	const char *mode = argc > 1 ? argv[1] : "";

	if (!strcmp(mode, "child"))
		return do_child(argv[2]);
	if (!strcmp(mode, "exec") || !strcmp(mode, "exec0"))
		return do_exec(argv[2], mode[4]);
	if (!strcmp(mode, "wait"))
		return do_wait(argv[0]);
	if (!strcmp(mode, "fexec"))
		return do_fexec(argv[0]);
	if (!strcmp(mode, "say"))
		return printf("%s: %s\n", argv[0], argv[2]) < 0;
	if (!strcmp(mode, "holder"))
		return do_holder();
	if (!strcmp(mode, "limit"))
		return do_limit(argv[2], strtoll(argv[3], 0, 10));
	return 2;
}

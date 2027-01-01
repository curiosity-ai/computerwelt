// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// The files of posix.h from a WASI program that imports none of its other
// sections: one check per mode (argv[1]), run and judged by
// test/wasi-binfmt.ts.
// This host's, not the header's: that a pipe can be locked (`modes`); that
// nothing is looked for when both times are PF_TIME_OMIT (`names`); that a wait for a lock can
// come up to 20 ms late (`locks`: no "lock.woken"); the file systems' names (`types`) and
// their limits, which the test compares with the guest's; and "path.unconfined".
//   posix-fs.wasm stat PATH...   what `stat -c "$FMT"` prints of each (the link itself)
//   posix-fs.wasm birth PATH...  what `stat -c "%n %W"` prints of each
//   posix-fs.wasm paths          started in /tmp/w/pf/sub, with the files the test made there
//   posix-fs.wasm modes          as root, in /tmp/w/pf, a pipe on stdin
//   posix-fs.wasm search root    in /tmp/w/pf, what the test made there; `user`: another user
//   posix-fs.wasm user           another user, with root's files in /tmp/w/pf
//   posix-fs.wasm real PATH      a real user who may not read PATH, an effective one who may
//   posix-fs.wasm statvfs PATH   what `stat -f` prints of its file system
//   posix-fs.wasm types          "PATH TYPE" lines on stdin: the file system of each has that name
//   posix-fs.wasm open           with umask 022 in the empty /tmp/w/pf
//   posix-fs.wasm locks PID      in /tmp/w/pf, with the FIFOs `go` and `held`, and beside it, as process PID,
//   posix-fs.wasm hold           what does as `locks` tells it, with locks of its own on /tmp/w/pf/f
//   posix-fs.wasm names          with umask 022 in the empty /tmp/w/pf/sub
//   posix-fs.wasm limits PATH... each path's pf_pathconf() values
//   posix-fs.wasm ofd            the open file's locks, in /tmp/w/pf
//   posix-fs.wasm grow           structs larger and smaller than the header's, in /tmp/w/pf
//   posix-fs.wasm cat PATH...    each file by WASI's calls; "./PATH" with PF_CWD
//   posix-fs.wasm lock PATH      a lock, or why not
//   posix-fs.wasm refused        pointers, flags and descriptors that do not fit, one at a time and together
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>
#include <wasi/api.h>
#include "posix.h"

#define D "/tmp/w/pf"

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

/* The module's calls with the size of this header's structs; the host knows all of each. */
static int sized(int e, uint32_t known, uint32_t size)
{
	if (!e)
		want("known", known, size);
	return e;
}
static int stat_(int32_t dir, const char *path, uint32_t flags, struct pf_stat *st)
{
	uint32_t known = 0;
	int e = pf_stat(dir, path, flags, st, sizeof(*st), &known);

	return sized(e, known, sizeof(*st));
}
static int fstat_(int32_t fd, struct pf_stat *st)
{
	uint32_t known = 0;
	int e = pf_fstat(fd, st, sizeof(*st), &known);

	return sized(e, known, sizeof(*st));
}
static int vfs_(int32_t dir, const char *path, struct pf_statvfs *v)
{
	uint32_t known = 0;
	int e = pf_statvfs(dir, path, v, sizeof(*v), &known);

	return sized(e, known, sizeof(*v));
}
static int fvfs_(int32_t fd, struct pf_statvfs *v)
{
	uint32_t known = 0;
	int e = pf_fstatvfs(fd, v, sizeof(*v), &known);

	return sized(e, known, sizeof(*v));
}
/* pf_lock() with these flags, or pf_getlock(). */
enum { SETLK = 0, SETLKW = PF_LOCK_WAIT, GETLK = 4 };
static int lk(int32_t fd, uint32_t how, struct pf_lock *l)
{
	uint32_t known = 0;
	int e;

	if (!(how & GETLK))
		return pf_lock(fd, how, l, sizeof(*l));
	e = pf_getlock(fd, how & ~GETLK, l, sizeof(*l), &known);
	return sized(e, known, sizeof(*l));
}

/* The mode of a name, or minus the errno. */
static int64_t mode_of(int32_t dir, const char *path, uint32_t flags)
{
	struct pf_stat st;
	int e = stat_(dir, path, flags, &st);

	return e ? -e : (int64_t)st.mode;
}
static uint64_t ino_of(int32_t dir, const char *path, uint32_t flags)
{
	struct pf_stat st;

	return stat_(dir, path, flags, &st) ? 0 : st.ino;
}
static void owner(const char *what, const char *path, uint32_t uid, uint32_t gid)
{
	struct pf_stat st = { 0 };

	want(what, stat_(PF_CWD, path, PF_NOFOLLOW, &st), 0);
	want(what, st.uid, uid);
	want(what, st.gid, gid);
}
static int make(const char *path)
{
	int fd = open(path, O_CREAT | O_EXCL | O_RDWR, 0666);

	want(path, fd >= 0, 1);
	return fd;
}

static int do_stat(int n, char **paths, int birth)
{
	for (int i = 0; i < n; i++) {
		struct pf_stat st;
		int e = stat_(PF_CWD, paths[i], PF_NOFOLLOW, &st);

		if (e) {
			printf("%s: %s\n", paths[i], strerror(e));
			return 1;
		}
		if (birth) {
			printf("%s %lld\n", paths[i], st.birthtim / 1000000000);
			continue;
		}
		printf("%s %llu %llu %x %llu %u %u %x %x %llu %llu %u %lld %lld %lld\n", paths[i], st.dev, st.ino, st.mode, st.nlink, st.uid, st.gid,
			st.rdev_major, st.rdev_minor, st.size, st.blocks, st.blksize, st.atim / 1000000000, st.mtim / 1000000000, st.ctim / 1000000000);
	}
	return 0;
}

/* The inode of what opens, or minus the errno. */
static int64_t opened(int32_t dir, const char *path, uint32_t flags)
{
	struct pf_stat st;
	int32_t fd = -7;
	int e = pf_open(dir, path, flags, 0600, &fd);

	if (e) {
		want("no descriptor written", fd, -7);
		return -e;
	}
	want("fstat", fstat_(fd, &st), 0);
	want("close", close(fd), 0);
	return st.ino;
}

/* Where paths lead, in D, which has a directory `sub`; the working directory is `sub`, and "/tmp/w/pf/sub/f" is there. */
static int do_paths(void)
{
	struct pf_stat a, b;
	__wasi_filestat_t w;
	char longer[5000];
	int dir = open(D, O_RDONLY | O_DIRECTORY), file = open(D "/sub/f", O_RDONLY);
	uint64_t f;

	want("a directory", dir > 3 && file > 3, 1);
	want("absolute", stat_(PF_CWD, D "/sub/f", 0, &a), 0);
	f = a.ino;
	want("a file", S_ISREG(a.mode), 1);
	want("... whatever dirfd is", ino_of(-1, D "/sub/f", 0) == f && ino_of(99, D "/sub/f", 0) == f && ino_of(file, D "/sub/f", 0) == f, 1);
	want("from the working directory", ino_of(PF_CWD, "f", 0), f);
	want("its parent", ino_of(PF_CWD, "../sub/f", 0), f);
	want("from a descriptor", ino_of(dir, "sub/f", 0), f);
	want("from the preopen", ino_of(3, "tmp/w/pf/sub/f", 0), f);
	want("not from another place", mode_of(dir, "f", 0), -ENOENT);
	want("nor the preopen", mode_of(3, "f", 0), -ENOENT);
	want("libc's chdir", chdir("/etc"), 0);
	want("... does not move it", ino_of(PF_CWD, "f", 0), f);
	want("... nor a descriptor", ino_of(dir, "sub/f", 0), f);
	// The same file, by the same numbers, as preview 1's.
	want("path_filestat_get", __wasi_path_filestat_get(dir, 0, "sub/f", &w), 0);
	want("dev", a.dev, w.dev);
	want("ino", a.ino, w.ino);
	want("nlink", a.nlink, w.nlink);
	want("size", a.size, w.size);
	want("mtim", a.mtim, w.mtim);
	want("ctim", a.ctim, w.ctim);
	want("fstat", fstat_(file, &b), 0);
	want("... the same", memcmp(&a, &b, sizeof(a)), 0);
	want("fstat of the directory", fstat_(dir, &b) || b.ino != ino_of(PF_CWD, "..", 0), 0);

	want("a dirfd that is a file", mode_of(file, "f", 0), -ENOTDIR);
	want("a file on the way", mode_of(PF_CWD, "f/x", 0), -ENOTDIR);
	want("an empty path", mode_of(PF_CWD, "", 0), -ENOENT);
	want("... in a directory", mode_of(dir, "", 0), -ENOENT);
	memset(longer, '/', sizeof(longer));
	memcpy(longer + 4095 - strlen(D "/sub/f"), D "/sub/f", sizeof(D "/sub/f"));
	want("4095 bytes", ino_of(PF_CWD, longer, 0), f);
	memset(longer, '/', sizeof(longer) - 1);
	longer[4096] = 0;
	want("4096 bytes", mode_of(PF_CWD, longer, 0), -ENAMETOOLONG);

	// Links: `link` to f, `broken` to nothing, `loop` to itself.
	want("a link followed", ino_of(PF_CWD, "link", 0), f);
	want("... itself", S_ISLNK(mode_of(PF_CWD, "link", PF_NOFOLLOW)), 1);
	want("... from a descriptor", S_ISLNK(mode_of(dir, "sub/link", PF_NOFOLLOW)), 1);
	want("... on the way, always followed", ino_of(PF_CWD, "../dirlink/f", PF_NOFOLLOW), f);
	want("a broken one", mode_of(PF_CWD, "broken", 0), -ENOENT);
	want("... itself", S_ISLNK(mode_of(PF_CWD, "broken", PF_NOFOLLOW)), 1);
	want("access follows", pf_access(PF_CWD, "broken", F_OK, 0), ENOENT);
	want("a loop", mode_of(PF_CWD, "loop", 0), -ELOOP);

	// The same places for the other calls.
	want("chmod in a directory", pf_chmod(dir, "sub/link", 0640), 0);
	want("... followed the link", mode_of(PF_CWD, "f", 0), S_IFREG | 0640);
	want("chmod in the working directory", pf_chmod(PF_CWD, "f", 0604), 0);
	want("... from the preopen", mode_of(3, "tmp/w/pf/sub/f", 0), S_IFREG | 0604);
	want("access", pf_access(dir, "sub/f", R_OK, 0), 0);
	want("access of none", pf_access(dir, "f", F_OK, 0), ENOENT);
	want("mkfifo in a directory", pf_mkfifo(dir, "p1", 0600), 0);
	want("mkfifo in the working directory", pf_mkfifo(PF_CWD, "p2", 0600), 0);
	want("... where they are", S_ISFIFO(mode_of(PF_CWD, "../p1", 0)) && S_ISFIFO(mode_of(dir, "sub/p2", 0)), 1);
	want("mkfifo at a broken link", pf_mkfifo(PF_CWD, "broken", 0600), EEXIST);
	want("mkfifo in no directory", pf_mkfifo(dir, "none/p", 0600), ENOENT);
	want("mkdir in a directory", pf_mkdir(dir, "d1", 0700), 0);
	want("mkdir in the working directory", pf_mkdir(PF_CWD, "d2", 0700), 0);
	want("mkdir from the preopen", pf_mkdir(3, "tmp/w/pf/d3", 0700), 0);
	want("... where they are", S_ISDIR(mode_of(PF_CWD, "../d1", 0)) && S_ISDIR(mode_of(dir, "sub/d2", 0)) && S_ISDIR(mode_of(dir, "d3", 0)), 1);
	want("mkdir at a broken link", pf_mkdir(PF_CWD, "broken", 0700), EEXIST);
	want("mkdir in no directory", pf_mkdir(dir, "none/d", 0700), ENOENT);
	want("mkdir in a file", pf_mkdir(file, "d", 0700), ENOTDIR);
	// open: the same places, and the last component's link.
	want("open in a directory", opened(dir, "sub/f", PF_READ), f);
	want("open in the working directory", opened(PF_CWD, "link", PF_READ), f);
	want("open from the preopen", opened(3, "tmp/w/pf/sub/f", PF_READ | PF_NOFOLLOW), f);
	want("open, absolute", opened(-1, D "/sub/f", PF_WRITE), f);
	want("open without following", opened(PF_CWD, "link", PF_READ | PF_NOFOLLOW), -ELOOP);
	want("... one to nothing", opened(PF_CWD, "broken", PF_READ), -ENOENT);
	want("... EXCL", opened(PF_CWD, "broken", PF_WRITE | PF_CREATE | PF_EXCL), -EEXIST);
	want("... on the way", opened(dir, "dirlink/f", PF_READ | PF_NOFOLLOW), f);
	want("open a directory", opened(dir, "sub", PF_READ | PF_DIRECTORY), ino_of(PF_CWD, ".", 0));
	want("... through a link", opened(dir, "dirlink", PF_READ | PF_DIRECTORY), ino_of(PF_CWD, ".", 0));
	want("... that is a file", opened(PF_CWD, "f", PF_READ | PF_DIRECTORY), -ENOTDIR);
	want("... to write", opened(dir, "sub", PF_WRITE), -EISDIR);
	want("open in a file", opened(file, "f", PF_READ), -ENOTDIR);
	want("open none", opened(dir, "f", PF_READ), -ENOENT);
	want("4096 bytes", opened(PF_CWD, longer, PF_READ), -ENAMETOOLONG);
	want("mkdir, 4096 bytes", pf_mkdir(PF_CWD, longer, 0700), ENAMETOOLONG);
	return done("paths");
}

/* As root, in D, which has a file `old` of 100 s before 1970. */
static int do_modes(void)
{
	uint32_t old = 0;
	struct pf_stat st;
	int fd;

	want("umask", pf_umask(0, &old), 0);
	want("the shell's", old, 022);
	close(make(D "/open"));
	want("umask 0", mode_of(PF_CWD, D "/open", 0), S_IFREG | 0666);
	want("umask", pf_umask(0137, &old) || old, 0);
	fd = make(D "/f");
	want("a file after umask", mode_of(PF_CWD, D "/f", 0), S_IFREG | 0640);
	want("mkdir", mkdir(D "/dir", 0777), 0);
	want("a directory after umask", mode_of(PF_CWD, D "/dir", 0), S_IFDIR | 0640);
	want("mkfifo", pf_mkfifo(PF_CWD, D "/p", 0777), 0);
	want("a FIFO after umask", mode_of(PF_CWD, D "/p", 0), S_IFIFO | 0640);
	want("mkfifo again", pf_mkfifo(PF_CWD, D "/p", 0777), EEXIST);
	want("pf_mkdir", pf_mkdir(PF_CWD, D "/dir2", 0777), 0);
	want("a directory after umask", mode_of(PF_CWD, D "/dir2", 0), S_IFDIR | 0640);
	want("pf_mkdir again", pf_mkdir(PF_CWD, D "/dir2", 0777), EEXIST);
	want("umask", pf_umask(022, &old), 0);
	want("the one before", old, 0137);
	want("pf_mkdir 0711", pf_mkdir(PF_CWD, D "/dir3", 0711), 0);
	want("its mode", mode_of(PF_CWD, D "/dir3", 0), S_IFDIR | 0711);

	want("chmod does not regard it", pf_chmod(PF_CWD, D "/f", 0777), 0);
	want("0777", mode_of(PF_CWD, D "/f", 0), S_IFREG | 0777);
	want("chmod 07755", pf_chmod(PF_CWD, D "/f", S_ISUID | S_ISGID | S_ISVTX | 0755), 0);
	want("07755", mode_of(PF_CWD, D "/f", 0), S_IFREG | 07755);
	want("fchmod", pf_fchmod(fd, 0), 0);
	want("0", mode_of(PF_CWD, D "/f", 0), S_IFREG);
	want("chmod of none", pf_chmod(PF_CWD, D "/none", 0600), ENOENT);
	want("root reads all", pf_access(PF_CWD, D "/f", R_OK | W_OK, 0), 0);
	want("... but executes nothing", pf_access(PF_CWD, D "/f", X_OK, PF_EFFECTIVE), EACCES);

	want("symlink", symlink("f", D "/l"), 0);
	want("chown follows", pf_chown(PF_CWD, D "/l", 1000, 1001, 0), 0);
	owner("the file", D "/f", 1000, 1001);
	owner("not the link", D "/l", 0, 0);
	want("lchown", pf_chown(PF_CWD, D "/l", 7, 8, PF_NOFOLLOW), 0);
	owner("the link", D "/l", 7, 8);
	owner("not the file", D "/f", 1000, 1001);
	want("the user only", pf_chown(PF_CWD, D "/f", 4000000000, PF_KEEP, 0), 0);
	owner("a large id", D "/f", 4000000000, 1001);
	want("the group only", pf_fchown(fd, PF_KEEP, 5), 0);
	owner("the user kept", D "/f", 4000000000, 5);
	want("neither", pf_fchown(fd, PF_KEEP, PF_KEEP), 0);
	owner("both kept", D "/f", 4000000000, 5);

	// Times: made now, and set by WASI to before 1970.
	want("write", write(fd, "12345", 5), 5);
	want("fstat", fstat_(fd, &st), 0);
	want("size", st.size, 5);
	want("made before it was changed", st.birthtim > 0 && st.birthtim <= st.ctim, 1);
	want("utimens", __wasi_fd_filestat_set_times(fd, 1500000000123456789, 1, __WASI_FSTFLAGS_ATIM | __WASI_FSTFLAGS_MTIM), 0);
	want("fstat", fstat_(fd, &st), 0);
	want("atim", st.atim, 1500000000123456789);
	want("mtim", st.mtim, 1);
	want("before 1970", stat_(PF_CWD, D "/old", 0, &st), 0);
	want("its mtim", st.mtim, -100ll * 1000000000);

	want("after 2262", stat_(PF_CWD, D "/late", 0, &st), 0);
	want("the last there is", st.mtim, INT64_MAX);

	want("/dev/null", stat_(PF_CWD, "/dev/null", 0, &st), 0);
	want("a device", S_ISCHR(st.mode) && st.rdev_major == 1 && st.rdev_minor == 3, 1);
	want("a pipe on stdin", fstat_(0, &st), 0);
	want("... a lock on it", lk(0, SETLK, &(struct pf_lock){ .type = PF_RDLCK }), 0);
	want("... which needs its access", lk(0, SETLK, &(struct pf_lock){ .type = PF_WRLCK }), EBADF);
	want("... is a FIFO", S_ISFIFO(st.mode), 1);
	return done("modes");
}

/* As another user: D/f is root's 0600, D/open 0644, D/priv a 0700 directory with x in it. */
static int do_user(void)
{
	uint32_t old;
	int fd = open(D "/open", O_RDONLY);

	want("stat needs no right to the file", mode_of(PF_CWD, D "/f", 0), S_IFREG | 0600);
	want("... but to the directory", mode_of(PF_CWD, D "/priv/x", 0), -EACCES);
	want("access r", pf_access(PF_CWD, D "/f", R_OK, 0), EACCES);
	want("access f", pf_access(PF_CWD, D "/f", F_OK, 0), 0);
	want("access r", pf_access(PF_CWD, D "/open", R_OK, 0), 0);
	want("access rw", pf_access(PF_CWD, D "/open", R_OK | W_OK, PF_EFFECTIVE), EACCES);
	want("chmod", pf_chmod(PF_CWD, D "/open", 0666), EPERM);
	want("fchmod", pf_fchmod(fd, 0666), EPERM);
	want("chown", pf_chown(PF_CWD, D "/open", 65534, PF_KEEP, 0), EPERM);
	want("fchown", pf_fchown(fd, 65534, PF_KEEP), EPERM);
	want("mkfifo", pf_mkfifo(PF_CWD, D "/p", 0600), EACCES);
	want("mkdir", pf_mkdir(PF_CWD, D "/p", 0700), EACCES);
	want("open", opened(PF_CWD, D "/f", PF_READ), -EACCES);
	want("open to write", opened(PF_CWD, D "/open", PF_READ | PF_WRITE), -EACCES);
	want("open a new one", opened(PF_CWD, D "/p", PF_WRITE | PF_CREATE), -EACCES);
	want("statvfs of a file it may not read", vfs_(open(D, O_RDONLY | O_DIRECTORY), "f", &(struct pf_statvfs){ 0 }), 0);
	want("statvfs in priv", vfs_(PF_CWD, D "/priv/x", &(struct pf_statvfs){ 0 }), EACCES);
	// Its own.
	want("umask", pf_umask(077, &old), 0);
	fd = make("/tmp/w/pfu/mine");
	want("its mode", mode_of(PF_CWD, "/tmp/w/pfu/mine", 0), S_IFREG | 0600);
	owner("its owner", "/tmp/w/pfu/mine", 65534, 65534);
	want("chmod", pf_fchmod(fd, 0400), 0);
	want("access w", pf_access(PF_CWD, "/tmp/w/pfu/mine", W_OK, 0), EACCES);
	want("chown to itself", pf_fchown(fd, 65534, 65534), 0);
	want("giving it away", pf_fchown(fd, 0, PF_KEEP), EPERM);
	return done("user");
}

static int do_real(const char *path)
{
	want("the real user", pf_access(PF_CWD, path, R_OK, 0), EACCES);
	want("the effective one", pf_access(PF_CWD, path, R_OK, PF_EFFECTIVE), 0);
	return done("real");
}

static int do_statvfs(const char *path)
{
	struct pf_statvfs a, b, c;
	int fd = open(path, O_RDONLY), root = 3;
	int32_t next = open("/", O_RDONLY | O_DIRECTORY);

	want("statvfs", vfs_(PF_CWD, path, &a), 0);
	want("fstatvfs", fvfs_(fd, &b), 0);
	want("in a directory", vfs_(root, path[1] ? path + 1 : ".", &c), 0);
	want("the same", memcmp(&a, &b, sizeof(a)) || memcmp(&a, &c, sizeof(a)), 0);
	close(next);
	want("no descriptor left open", open("/", O_RDONLY | O_DIRECTORY), next);
	want("favail", a.favail <= a.ffree, 1);
	printf("%u %u %llu %llu %llu %llu %u%s%s\n", a.bsize, a.frsize, a.blocks, a.bfree, a.bavail, a.files, a.namemax,
		a.flags & PF_RDONLY ? " ro" : "", a.flags & PF_NOSUID ? " nosuid" : "");
	return fails;
}

/* The name of each file system: what /proc/mounts has. */
static int do_types(void)
{
	char path[256], type[64];
	int n = 0;

	while (scanf("%255s %63s", path, type) == 2) {
		struct pf_statvfs v;

		memset(&v, 0x55, sizeof(v));
		want(path, vfs_(PF_CWD, path, &v), 0);
		if (memchr(v.type, 0, sizeof(v.type)) && !strcmp(v.type, type)) {
			// NULs to the end.
			for (size_t i = strlen(type); i < sizeof(v.type); i++)
				want("after the name", v.type[i], 0);
			n++;
		} else {
			fails++;
			printf("%s: \"%.16s\", want \"%s\"\n", path, v.type, type);
		}
	}
	return n > 5 ? done("types") : 1;
}

static int32_t open_(const char *path, uint32_t flags, uint32_t mode)
{
	int32_t fd = -1;

	want(path, pf_open(PF_CWD, path, flags, mode, &fd), 0);
	return fd;
}
/* Is `fd` closed for what a child runs? As the guest tells it (O_CLOEXEC, 02000000, in its flags). */
static int cloexec(int32_t fd)
{
	char path[64], line[256];
	unsigned flags = 0;
	FILE *f;

	snprintf(path, sizeof(path), "/proc/self/fdinfo/%d", fd);
	if (!(f = fopen(path, "r")))
		return -1;
	while (fgets(line, sizeof(line), f))
		sscanf(line, "flags: %o", &flags);
	fclose(f);
	return (flags & 02000000) != 0;
}

/* pf_open()'s flags and modes, and what WASI's calls do with its descriptors. */
static int do_open(void)
{
	__wasi_fdstat_t s;
	struct pf_stat st;
	char buf[16] = "";
	int32_t fd, w, next = open("/", O_RDONLY | O_DIRECTORY);

	close(next);
	fd = open_(D "/a", PF_READ | PF_WRITE | PF_CREATE | PF_EXCL, 0666);
	want("the lowest free descriptor", fd, next);
	want("close-on-exec", cloexec(fd), 1);
	want("its mode, less the umask", mode_of(PF_CWD, D "/a", 0), S_IFREG | 0644);
	want("write", write(fd, "0123456789", 10), 10);
	want("lseek", lseek(fd, 2, SEEK_SET), 2);
	want("read", read(fd, buf, 3) == 3 && !memcmp(buf, "234", 3), 1);
	want("pread", pread(fd, buf, 2, 8) == 2 && !memcmp(buf, "89", 2), 1);
	want("fd_fdstat_get", __wasi_fd_fdstat_get(fd, &s), 0);
	want("a file, no flags", s.fs_filetype == __WASI_FILETYPE_REGULAR_FILE && !s.fs_flags, 1);
	want("ftruncate", ftruncate(fd, 5), 0);
	want("fstat", fstat_(fd, &st) || st.size != 5, 0);
	want("EXCL, again", opened(PF_CWD, D "/a", PF_WRITE | PF_CREATE | PF_EXCL), -EEXIST);
	want("close", close(fd), 0);
	want("closed", fstat_(fd, &st), EBADF);

	// One that is there keeps its mode; a mode that is not needed is not looked at.
	fd = open_(D "/a", PF_WRITE | PF_CREATE | PF_APPEND, 0777);
	want("the mode as it was", mode_of(PF_CWD, D "/a", 0), S_IFREG | 0644);
	want("fd_fdstat_get", __wasi_fd_fdstat_get(fd, &s) || s.fs_flags != __WASI_FDFLAGS_APPEND, 0);
	want("append", lseek(fd, 0, SEEK_SET) == 0 && write(fd, "x", 1) == 1 && lseek(fd, 0, SEEK_CUR) == 6, 1);
	want("no right to read", read(fd, buf, 1), -1);
	close(fd);
	fd = open_(D "/a", PF_READ, 0xffffffff);
	want("no right to write", write(fd, "x", 1), -1);
	want("read", read(fd, buf, 16), 6);
	close(fd);
	close(open_(D "/a", PF_WRITE | PF_TRUNC, 0));
	want("emptied", stat_(PF_CWD, D "/a", 0, &st) || st.size, 0);
	// A mode that the opener itself could not open again.
	fd = open_(D "/secret", PF_READ | PF_WRITE | PF_CREATE, 0);
	want("mode 0", mode_of(PF_CWD, D "/secret", 0), S_IFREG);
	want("... and written", write(fd, "x", 1), 1);
	close(fd);
	close(open_(D "/run", PF_WRITE | PF_CREATE, 0751));
	want("0751", mode_of(PF_CWD, D "/run", 0), S_IFREG | 0751);

	// Synchronous writes, as WASI's own open has them; a file is no terminal.
	fd = open_(D "/a", PF_WRITE | PF_DSYNC | PF_NOCTTY, 0);
	want("fd_fdstat_get", __wasi_fd_fdstat_get(fd, &s), 0);
	want("DSYNC", s.fs_flags, __WASI_FDFLAGS_DSYNC);
	close(fd);
	for (uint32_t more = 0; more <= PF_DSYNC; more += PF_DSYNC) {
		fd = open_(D "/a", PF_WRITE | PF_SYNC | more, 0);
		want("fd_fdstat_get", __wasi_fd_fdstat_get(fd, &s), 0);
		want("SYNC", s.fs_flags & __WASI_FDFLAGS_SYNC, __WASI_FDFLAGS_SYNC);
		want("write", write(fd, "x", 1), 1);
		close(fd);
	}

	// A directory's works for paths, WASI's too.
	fd = open_(D, PF_READ | PF_DIRECTORY, 0);
	want("open at it", close(openat(fd, "a", O_RDONLY)), 0);
	want("pf_stat at it", mode_of(fd, "a", 0), S_IFREG | 0644);
	close(fd);

	// A FIFO without the other end, which only PF_NONBLOCK does not wait for.
	want("mkfifo", pf_mkfifo(PF_CWD, D "/p", 0600), 0);
	want("no reader", opened(PF_CWD, D "/p", PF_WRITE | PF_NONBLOCK), -ENXIO);
	fd = open_(D "/p", PF_READ | PF_NONBLOCK, 0);
	want("fd_fdstat_get", __wasi_fd_fdstat_get(fd, &s) || s.fs_flags != __WASI_FDFLAGS_NONBLOCK, 0);
	w = open_(D "/p", PF_WRITE, 0);
	want("nothing to read", read(fd, buf, 1) < 0 && errno == EAGAIN, 1);
	want("through it", write(w, "y", 1) == 1 && read(fd, buf, 1) == 1 && buf[0] == 'y', 1);
	close(w);
	want("its end", read(fd, buf, 1), 0);
	close(fd);
	want("all closed", open("/", O_RDONLY | O_DIRECTORY), next);
	return done("open");
}

static int lock(int32_t fd, uint32_t cmd, uint32_t type, int64_t start, int64_t len)
{
	return lk(fd, cmd, &(struct pf_lock){ .type = type, .start = start, .len = len });
}
#define LOCKED D "/f"
/*
 * The other process: does what the FIFO `go` has, a letter each, and answers with it.
 *   w  a lock to write bytes 10 to 29, r one to read them, u ends it, b one to write from 5000 on
 *   d  0.3 s later, makes the file 1000 bytes long, then ends it; answers before that
 *   x  as w, which another process's lock is in the way of
 *   c  opens and closes the file once more
 */
static int do_hold(void)
{
	int32_t fd, go, held;
	char c;

	go = open_(D "/go", PF_READ, 0);
	held = open_(D "/held", PF_WRITE, 0);
	fd = open_(LOCKED, PF_READ | PF_WRITE, 0);
	while (read(go, &c, 1) == 1) {
		if (c == 'd')
			write(held, &c, 1);
		switch (c) {
		case 'w': want("w", lock(fd, SETLK, PF_WRLCK, 10, 20), 0); break;
		case 'x': want("x", lock(fd, SETLK, PF_WRLCK, 10, 20), EAGAIN); break;
		case 'r': want("r", lock(fd, SETLK, PF_RDLCK, 10, 20), 0); break;
		case 'b': want("b", lock(fd, SETLK, PF_WRLCK, 5000, 0), 0); break;
		case 'd':
			usleep(300000);
			want("ftruncate", ftruncate(fd, 1000), 0);
			/* fallthrough */
		case 'u': want("u", lock(fd, SETLK, PF_UNLCK, 0, 0), 0); break;
		case 'c': close(open_(LOCKED, PF_READ, 0)); break;
		}
		if (c != 'd')
			write(held, &c, 1);
	}
	return fails;
}

static int do_locks(int32_t pid)
{
	int32_t go = open_(D "/go", PF_WRITE, 0), held = open_(D "/held", PF_READ, 0), dir = open_(D, PF_READ | PF_DIRECTORY, 0);
	int32_t fd = open_(LOCKED, PF_READ | PF_WRITE, 0), ro = open_(LOCKED, PF_READ, 0), wo = open_(LOCKED, PF_WRITE, 0);
	struct pf_statvfs vfs;
	struct pf_stat st;
	struct pf_lock l;
	char c;

#define TELL(x) want("the other process", write(go, x, 1) == 1 && read(held, &c, 1) == 1 && c == *x, 1)
	TELL("w");
	want("before it", lock(fd, SETLK, PF_WRLCK, 0, 10), 0);
	want("after it", lock(fd, SETLK, PF_WRLCK, 30, 0), 0);
	want("on it", lock(fd, SETLK, PF_WRLCK, 29, 1), EAGAIN);
	want("... to read", lock(fd, SETLK, PF_RDLCK, 0, 11), EAGAIN);
	want("ending it", lock(fd, SETLK, PF_UNLCK, 0, 0), 0);
	want("... which only its owner can", lock(fd, SETLK, PF_WRLCK, 10, 20), EAGAIN);
	l = (struct pf_lock){ .type = PF_RDLCK, .whence = SEEK_CUR, .start = 7, .len = 100, .pid = -7 };
	want("lseek", lseek(fd, 5, SEEK_SET), 5);
	want("get", lk(fd, GETLK, &l), 0);
	want("a writer", l.type, PF_WRLCK);
	want("where", l.whence == SEEK_SET && l.start == 10 && l.len == 20, 1);
	want("whose", l.pid, pid);
	l = (struct pf_lock){ .type = PF_WRLCK, .whence = SEEK_CUR, .start = 25, .len = 100, .pid = -7 };
	want("get, none", lk(fd, GETLK, &l), 0);
	want("none", l.type, PF_UNLCK);
	want("the rest as it was", l.whence == SEEK_CUR && l.start == 25 && l.len == 100 && l.pid == -7, 1);
	want("a length below 0", lock(fd, SETLK, PF_WRLCK, 31, -2), EAGAIN);
	want("... beside it", lock(fd, SETLK, PF_WRLCK, 31, -1), 0);
	TELL("r");
	want("to read too", lock(fd, SETLK, PF_RDLCK, 10, 20), 0);
	want("... not to write", lock(fd, SETLK, PF_WRLCK, 10, 1), EAGAIN);
	l = (struct pf_lock){ .type = PF_WRLCK };
	want("get", lk(fd, GETLK, &l) || l.type != PF_RDLCK || l.start != 10 || l.pid != pid, 0);
	want("get a reader's", lock(fd, GETLK, PF_RDLCK, 0, 0), 0);
	want("ending it", lock(fd, SETLK, PF_UNLCK, 0, 0), 0);
	// Far beyond the end, and from the end (the file is empty).
	TELL("u");
	TELL("b");
	l = (struct pf_lock){ .type = PF_WRLCK, .whence = SEEK_END, .start = 6000, .len = 1 };
	want("get beyond the end", lk(fd, GETLK, &l) || l.type != PF_WRLCK || l.start != 5000 || l.len, 0);

	// A wait ends when the other process ends its lock, which it does after it changed the file's size.
	TELL("w");
	TELL("d");
	want("wait", lock(fd, SETLKW, PF_WRLCK, 0, 0), 0);
	want("... for the other's end", fstat_(fd, &st) || st.size != 1000, 0);
	want("ending it", lock(fd, SETLKW, PF_UNLCK, 0, 0), 0);

	// A closed descriptor of the file ends the locks: in the other process, and here.
	TELL("w");
	want("held", lock(fd, SETLK, PF_WRLCK, 0, 0), EAGAIN);
	TELL("c");
	want("dropped with a close", lock(fd, SETLK, PF_WRLCK, 0, 0), 0);
	want("get one's own", lock(ro, GETLK, PF_RDLCK, 0, 0), 0);
	// What the host does with the path itself does not.
	want("statvfs", vfs_(dir, "f", &vfs) || vfs_(PF_CWD, LOCKED, &vfs) || stat_(dir, "f", 0, &st) || pf_access(dir, "f", R_OK, 0) || pf_chmod(dir, "f", 0600), 0);
	TELL("x");

	// What `fd` is open for.
	want("a reader's descriptor", lock(ro, SETLK, PF_WRLCK, 0, 1), EBADF);
	want("a writer's", lock(wo, SETLK, PF_RDLCK, 0, 1), EBADF);
	want("before the file", lock(fd, SETLK, PF_WRLCK, -1, 1), EINVAL);
	// With the other process its locks end.
	close(ro);
	close(wo);
	want("the end", close(go), 0);
	want("of the other", read(held, &c, 1), 0);
	want("its locks too", lock(fd, SETLKW, PF_WRLCK, 0, 0), 0);
	return done("locks");
}

/* What a symbolic link says, or its errno in brackets. */
static const char *text_of(int32_t dir, const char *path)
{
	static char buf[4200];
	uint32_t size = 0;
	int e = pf_readlink(dir, path, buf, sizeof(buf), &size);

	if (e)
		snprintf(buf, sizeof(buf), "(%d)", e);
	else
		want("the link's size", size, strlen(buf) + 1);
	return buf;
}
/* WASI's path calls here: from the working directory (sub), a descriptor (D) and "/". */
static int do_names(void)
{
	int32_t dir = open_(D, PF_READ | PF_DIRECTORY, 0), fd = open_("f", PF_READ | PF_WRITE | PF_CREATE, 0600);
	uint64_t f = ino_of(PF_CWD, "f", 0);
	struct pf_stat st;
	char buf[8] = "xxxxxxx", longer[5000];
	uint32_t size = 0;

	want("write", write(fd, "0123456789", 10), 10);
	want("symlink", pf_symlink("f", PF_CWD, "l"), 0);
	want("symlink in a directory", pf_symlink("/no/such", dir, "sub/broken"), 0);
	want("symlink again", pf_symlink("f", PF_CWD, "broken"), EEXIST);
	want("symlink to nothing", pf_symlink("", PF_CWD, "x"), ENOENT);
	want("its text", strcmp(text_of(dir, "sub/l"), "f"), 0);
	want("... a broken one's", strcmp(text_of(PF_CWD, "broken"), "/no/such"), 0);
	want("readlink of a file", strcmp(text_of(PF_CWD, "f"), "(28)"), 0);
	want("readlink of none", strcmp(text_of(PF_CWD, "none"), "(44)"), 0);
	want("readlink, the size", pf_readlink(PF_CWD, "l", 0, 0, &size) == ERANGE && size == 2, 1);
	want("... less room", pf_readlink(PF_CWD, "broken", buf, 8, &size) == ERANGE && size == 9 && !strcmp(buf, "xxxxxxx"), 1);
	want("... just enough", pf_readlink(PF_CWD, "l", buf, 2, &size) == 0 && size == 2 && !memcmp(buf, "f\0xxxxx", 8), 1);

	want("link", pf_link(PF_CWD, "f", dir, "hard", 0), 0);
	want("the same file", ino_of(dir, "hard", 0), f);
	want("link again", pf_link(PF_CWD, "f", dir, "hard", 0), EEXIST);
	want("link follows", pf_link(PF_CWD, "l", PF_CWD, "h2", 0) || ino_of(PF_CWD, "h2", PF_NOFOLLOW) != f, 0);
	want("... unless told", pf_link(PF_CWD, "l", PF_CWD, "l2", PF_NOFOLLOW) || !S_ISLNK(mode_of(PF_CWD, "l2", PF_NOFOLLOW)), 0);
	want("... a broken one", pf_link(PF_CWD, "broken", PF_CWD, "h3", 0), ENOENT);
	want("nlink", stat_(PF_CWD, "f", 0, &st) || st.nlink != 3, 0);

	want("rename", pf_rename(dir, "hard", PF_CWD, "g"), 0);
	want("... from there", mode_of(dir, "hard", 0), -ENOENT);
	want("... to here", ino_of(PF_CWD, "g", 0), f);
	want("rename a link itself", pf_rename(PF_CWD, "l2", -1, D "/l3") || strcmp(text_of(dir, "l3"), "f"), 0);
	close(open_("other", PF_WRITE | PF_CREATE, 0600));
	want("rename over a file", pf_rename(PF_CWD, "h2", PF_CWD, "other") || ino_of(PF_CWD, "other", 0) != f, 0);
	want("rename none", pf_rename(PF_CWD, "none", PF_CWD, "x"), ENOENT);
	want("rename to another file system", pf_rename(PF_CWD, "other", PF_CWD, "/dev/shm/kw-other"), EXDEV);

	want("mkdir", pf_mkdir(PF_CWD, "d", 0700) || pf_mkdir(PF_CWD, "d/e", 0700), 0);
	want("unlink a directory", pf_unlink(PF_CWD, "d", 0), EISDIR);
	want("rmdir one that is not empty", pf_unlink(PF_CWD, "d", PF_DIRECTORY), ENOTEMPTY);
	want("rmdir", pf_unlink(dir, "sub/d/e", PF_DIRECTORY) || pf_unlink(PF_CWD, "d", PF_DIRECTORY), 0);
	want("rmdir a file", pf_unlink(PF_CWD, "f", PF_DIRECTORY), ENOTDIR);
	want("unlink a link", pf_unlink(PF_CWD, "l", 0) || ino_of(PF_CWD, "f", 0) != f, 0);
	want("unlink", pf_unlink(-1, D "/sub/g", 0) || pf_unlink(PF_CWD, "other", 0), 0);
	want("unlink none", pf_unlink(PF_CWD, "g", 0), ENOENT);

	// Times, before 1970 too, and without a file's descriptor.
	want("symlink", pf_symlink("f", PF_CWD, "l"), 0);
	want("utimens", pf_utimens(PF_CWD, "l", -1, -1500000001, 0), 0);
	want("... of what it leads to", fstat_(fd, &st) || st.atim != -1 || st.mtim != -1500000001, 0);
	want("utimens, one", pf_utimens(dir, "sub/f", PF_TIME_OMIT, 1500000000123456789, 0), 0);
	want("... the other as it was", fstat_(fd, &st) || st.atim != -1 || st.mtim != 1500000000123456789, 0);
	want("utimens of the link", pf_utimens(PF_CWD, "l", 5, 6, PF_NOFOLLOW), 0);
	want("... itself", stat_(PF_CWD, "l", PF_NOFOLLOW, &st) || st.mtim != 6, 0);
	want("... not the file", fstat_(fd, &st) || st.mtim != 1500000000123456789, 0);
	want("futimens", pf_futimens(fd, PF_TIME_NOW, -2), 0);
	want("... now, and -2", fstat_(fd, &st) || st.mtim != -2 || st.atim < 1700000000000000000, 0);
	want("utimens of none, both omitted", pf_utimens(PF_CWD, "none", PF_TIME_OMIT, PF_TIME_OMIT, 0) | pf_futimens(99, PF_TIME_OMIT, PF_TIME_OMIT), 0);
	want("utimens of none", pf_utimens(PF_CWD, "none", 0, 0, 0), ENOENT);

	// Its size, by name; a lock stays, which another open and close would end (as posix-fs-child.c has it).
	want("truncate", pf_truncate(PF_CWD, "l", 4) || fstat_(fd, &st) || st.size != 4, 0);
	want("... from a directory", pf_truncate(dir, "sub/f", 5000000000) || fstat_(fd, &st) || st.size != 5000000000, 0);
	want("... of a directory", pf_truncate(PF_CWD, ".", 0), EISDIR);
	want("... there", pf_truncate(dir, "sub", 0), EISDIR);
	want("... of a FIFO", pf_mkfifo(PF_CWD, "p", 0600) || pf_truncate(PF_CWD, "p", 0) != EINVAL || pf_truncate(dir, "sub/p", 0) != EINVAL, 0);
	want("... of none", pf_truncate(PF_CWD, "none", 0) == ENOENT && pf_truncate(dir, "none", 0) == ENOENT, 1);

	memset(longer, 'x', sizeof(longer));
	longer[4096] = 0;
	want("4096 bytes", pf_rename(PF_CWD, "f", PF_CWD, longer), ENAMETOOLONG);
	want("... of a target", pf_symlink(longer, PF_CWD, "x"), ENAMETOOLONG);
	longer[4095] = 0;
	want("a target of 4095", pf_symlink(longer, PF_CWD, "x") || strcmp(text_of(PF_CWD, "x"), longer), 0);
	longer[255] = 0;
	want("a name of 255", pf_symlink("t", PF_CWD, longer), 0);
	return done("names");
}

static int do_limits(int n, char **paths)
{
	for (int i = 0; i < n; i++) {
		int32_t fd = open_(paths[i], PF_READ, 0);

		printf("%s", paths[i]);
		for (uint32_t name = PF_NAME_MAX; name <= PF_CHOWN_RESTRICTED; name++) {
			int64_t a = -7, b = -7;

			want("pathconf", pf_pathconf(PF_CWD, paths[i], name, &a), 0);
			want("fpathconf", pf_fpathconf(fd, name, &b), 0);
			want("the same", a, b);
			printf(" %lld", a);
		}
		printf("\n");
		close(fd);
	}
	return fails;
}

/* Locks of the open file: two of one file in one program. */
static int do_ofd(void)
{
	int32_t a = open_(D "/f", PF_READ | PF_WRITE | PF_CREATE, 0600), b = open_(D "/f", PF_READ | PF_WRITE, 0), c = open_(D "/f", PF_READ, 0);
	const uint32_t set = SETLK | PF_LOCK_OFD, get = GETLK | PF_LOCK_OFD;
	struct pf_lock l = { .type = PF_WRLCK, .start = 10, .len = 5, .pid = -7 };

	want("get, none", lk(b, get, &l) || l.type != PF_UNLCK || l.pid != -7, 0);
	want("set", lock(a, set, PF_WRLCK, 0, 100), 0);
	want("again", lock(a, set, PF_WRLCK, 0, 100), 0);
	want("another open file", lock(b, set, PF_RDLCK, 50, 1), EAGAIN);
	want("beside it", lock(b, set, PF_WRLCK, 100, 1), 0);
	want("the process's", lock(b, SETLK, PF_WRLCK, 50, 1), EAGAIN);
	l = (struct pf_lock){ .type = PF_WRLCK, .start = 10, .len = 5 };
	want("get", lk(b, get, &l), 0);
	want("what is in the way", l.type == PF_WRLCK && l.start == 0 && l.len == 100, 1);
	want("no process", l.pid, -1);
	// Another descriptor's close ends the process's locks, not these.
	want("the process's, on b", lock(b, SETLK, PF_WRLCK, 200, 1), 0);
	close(c);
	want("still there", lock(b, set, PF_RDLCK, 50, 1), EAGAIN);
	want("unlock", lock(a, set, PF_UNLCK, 0, 50), 0);
	want("... that part", lock(b, set, PF_RDLCK, 49, 1), 0);
	want("... not the other", lock(b, set, PF_RDLCK, 50, 1), EAGAIN);
	close(a);
	want("its last descriptor's close, which a wait sees", lock(b, set | PF_LOCK_WAIT, PF_WRLCK, 0, 0), 0);
	want("to write, open to read", lock(open_(D "/f", PF_READ, 0), set, PF_WRLCK, 0, 0), EBADF);
	return done("ofd");
}

/* A program of a later header, whose structs are larger, and of an earlier one. */
static int do_grow(void)
{
	struct { struct pf_stat st; uint32_t more[4]; } big;
	struct { struct pf_statvfs v; uint32_t more[4]; } bigv;
	struct { struct pf_lock l; uint32_t more[4]; } bigl = { .l = { .type = PF_WRLCK } };
	struct pf_stat st;
	uint32_t known = 0, set = 0;
	int32_t fd = open_(D "/f", PF_READ | PF_WRITE | PF_CREATE, 0600);
#define ALL(what, x, byte) do { set = 0; for (size_t i = 0; i < sizeof(x); i++) set += ((uint8_t *)&(x))[i] != byte; want(what, set, 0); } while (0)

	want("fstat", fstat_(fd, &st), 0);
	for (int i = 0; i < 2; i++) {
		memset(&big, 0x55, sizeof(big));
		known = 0;
		want("stat, larger", i ? pf_fstat(fd, &big.st, sizeof(big), &known) : pf_stat(PF_CWD, D "/f", 0, &big.st, sizeof(big), &known), 0);
		want("... known", known, sizeof(st));
		want("... the same", memcmp(&big.st, &st, sizeof(st)), 0);
		ALL("... 0 in the rest", big.more, 0);
		memset(&big, 0x55, sizeof(big));
		known = 0;
		want("stat, smaller", i ? pf_fstat(fd, &big.st, 28, &known) : pf_stat(PF_CWD, D "/f", 0, &big.st, 28, &known), 0);
		want("... known", known, sizeof(st));
		want("... the first fields", memcmp(&big.st, &st, 28), 0);
		set = big.st.blksize;
		want("... no more written", set == 0x55555555 && big.st.nlink == 0x5555555555555555, 1);
		known = 0;
		want("stat, none", i ? pf_fstat(fd, 0, 0, &known) : pf_stat(PF_CWD, D "/f", 0, 0, 0, &known), 0);
		want("... known", known, sizeof(st));
		memset(&bigv, 0x55, sizeof(bigv));
		known = 0;
		want("statvfs, larger", i ? pf_fstatvfs(fd, &bigv.v, sizeof(bigv), &known) : pf_statvfs(PF_CWD, D "/f", &bigv.v, sizeof(bigv), &known), 0);
		want("... known", known, sizeof(bigv.v));
		want("... its type", strcmp(bigv.v.type, "tmpfs"), 0);
		ALL("... 0 in the rest", bigv.more, 0);
	}
	// On failure nothing, `known` neither.
	memset(&big, 0x55, sizeof(big));
	known = 7;
	want("stat of none", pf_stat(PF_CWD, "/none", 0, &big.st, sizeof(big), &known), ENOENT);
	ALL("... nothing written", big, 0x55);
	want("... nor known", known, 7);
	want("known NULL", pf_fstat(99, &st, sizeof(st), (void *)(uintptr_t)fails), EFAULT);
	want("a size beyond the memory", pf_fstat(99, &st, 0xffffffff, &known), EFAULT);

	want("lock, larger", pf_lock(fd, 0, &bigl.l, sizeof(bigl)), 0);
	want("getlock, larger", pf_getlock(fd, 0, &bigl.l, sizeof(bigl), &known) || known != sizeof(bigl.l) || bigl.l.type != PF_UNLCK, 0);
	bigl.l.type = PF_WRLCK;
	for (int i = 0; i < 16; i++) {
		((uint8_t *)bigl.more)[i] = 1;
		if (pf_lock(99, 0, &bigl.l, sizeof(bigl)) != EINVAL || pf_getlock(99, 0, &bigl.l, sizeof(bigl), &known) != EINVAL)
			want("what the host does not know, set", i, -1);
		((uint8_t *)bigl.more)[i] = 0;
	}
	want("lock, smaller", pf_lock(99, 0, &bigl.l, 31), EINVAL);
	want("lock, none", pf_lock(99, 0, &bigl.l, 0), EINVAL);
	want("getlock, smaller", pf_getlock(99, 0, &bigl.l, 28, &known), EINVAL);
	bigl.l.zero = 1;
	want("`zero`, set", pf_lock(fd, 0, &bigl.l, sizeof(bigl.l)), EINVAL);
	return done("grow");
}

/* Files by WASI's calls, whose paths this module's import settles, and "./PATH" by PF_CWD. */
static int do_cat(int n, char **paths)
{
	for (int i = 0; i < n; i++) {
		char buf[256];
		int32_t fd = strncmp(paths[i], "./", 2) ? open(paths[i], O_RDONLY) : open_(paths[i], PF_READ, 0);
		ssize_t got = fd < 0 ? 0 : read(fd, buf, sizeof(buf));

		if (fd < 0)
			printf("%s\n", strerror(errno));
		else if (got > 0)
			fwrite(buf, 1, got, stdout);
		close(fd);
	}
	return fails;
}

static int do_refused(void)
{
	char *end = (char *)(__builtin_wasm_memory_size(0) * 65536), *volatile null = 0;
	void *out = end - 8; // the first bytes are there, the last are not
	char last[4];
	struct pf_stat st;
	struct pf_statvfs vfs;
	uint32_t old = 0;
	struct pf_lock l = { .type = PF_RDLCK };
	int file = open("/etc/hostname", O_RDONLY);
	int32_t fd = -7;
	int64_t value = 7;
	char longer[4097];

	memset(longer, 'x', sizeof(longer) - 1);
	longer[4096] = 0;
	memcpy(last, end - 4, 4);
	want("stat NULL", stat_(PF_CWD, null, 0, &st), EFAULT);
	want("stat beyond the memory", stat_(PF_CWD, end, 0, &st), EFAULT);
	memset(end - 4, 'x', 4);
	want("a path without its NUL", stat_(PF_CWD, end - 4, 0, &st), EFAULT);
	want("chmod", pf_chmod(PF_CWD, end - 4, 0600), EFAULT);
	want("chown", pf_chown(PF_CWD, end - 4, 0, 0, 0), EFAULT);
	want("access", pf_access(PF_CWD, end - 4, F_OK, 0), EFAULT);
	want("mkfifo", pf_mkfifo(PF_CWD, end - 4, 0600), EFAULT);
	want("statvfs", vfs_(PF_CWD, end - 4, &vfs), EFAULT);
	want("mkdir", pf_mkdir(PF_CWD, end - 4, 0700), EFAULT);
	want("open", pf_open(PF_CWD, end - 4, PF_READ, 0, &fd), EFAULT);
	// Such a path comes before flags that are not defined, and those before the descriptor.
	want("stat: EFAULT first", stat_(99, end - 4, 1, &st), EFAULT);
	want("chmod: EFAULT first", pf_chmod(99, end - 4, 0100000), EFAULT);
	want("chown: EFAULT first", pf_chown(99, end - 4, 0, 0, 1), EFAULT);
	want("access: EFAULT first", pf_access(99, end - 4, 8, 1), EFAULT);
	want("mkfifo: EFAULT first", pf_mkfifo(99, end - 4, 07777), EFAULT);
	want("mkdir: EFAULT first", pf_mkdir(99, end - 4, 07777), EFAULT);
	want("open: EFAULT first", pf_open(99, end - 4, 0, 07777, &fd), EFAULT);
	want("utimens: EFAULT first", pf_utimens(99, end - 4, 0, 0, 1), EFAULT);
	want("truncate: EFAULT first", pf_truncate(99, end - 4, -1), EFAULT);
	want("pathconf: EFAULT first", pf_pathconf(99, end - 4, 77, &value), EFAULT);
	want("unlink: EFAULT first", pf_unlink(99, end - 4, 1), EFAULT);
	want("rename: EFAULT first", pf_rename(99, longer, 99, end - 4), EFAULT);
	want("rename: EFAULT first", pf_rename(99, end - 4, 99, longer), EFAULT);
	want("link: EFAULT first", pf_link(99, "x", 99, end - 4, 1), EFAULT);
	want("symlink: EFAULT first", pf_symlink(end - 4, 99, "x"), EFAULT);
	want("symlink: EFAULT first", pf_symlink(longer, 99, end - 4), EFAULT);
	want("readlink: EFAULT first", pf_readlink(99, end - 4, last, 4, &old), EFAULT);
	memcpy(end - 4, last, 4);
	want("readlink: ... for the buffer too", pf_readlink(99, "x", end - 4, 5, &old), EFAULT);
	want("readlink: ... for the size too", pf_readlink(99, "x", last, 4, (void *)(end - 3)), EFAULT);
	want("pathconf: ... for the result too", pf_pathconf(99, "x", 77, (void *)(end - 7)), EFAULT);
	want("fpathconf: ... for the result too", pf_fpathconf(99, 77, (void *)null), EFAULT);
	want("getlock: ... for `known` too", pf_getlock(99, 9, &l, sizeof(l), (void *)null), EFAULT);
	want("utimens: EINVAL before EBADF", pf_utimens(99, "x", 0, 0, 1), EINVAL);
	want("truncate: EINVAL before EBADF", pf_truncate(99, "x", -1), EINVAL);
	want("pathconf: EINVAL before EBADF", pf_pathconf(99, "x", 21, &value), EINVAL);
	want("fpathconf: EINVAL before EBADF", pf_fpathconf(99, -1, &value), EINVAL);
	want("unlink: EINVAL before EBADF", pf_unlink(99, "x", PF_NOFOLLOW), EINVAL);
	want("link: EINVAL before EBADF", pf_link(99, "x", 99, "x", PF_DIRECTORY), EINVAL);
	want("getlock: EINVAL before EBADF", pf_getlock(99, PF_LOCK_WAIT, &l, sizeof(l), &old), EINVAL);
	want("rename NULL", pf_rename(PF_CWD, null, PF_CWD, "x"), EFAULT);
	want("symlink NULL", pf_symlink(null, PF_CWD, "x"), EFAULT);
	want("nothing written", value, 7);
	want("stat: ... for the result too", stat_(99, "x", 1, out), EFAULT);
	want("umask: ... for the result too", pf_umask(~0u, (void *)null), EFAULT);
	want("open: ... for the result too", pf_open(99, "x", 0, 0, (void *)(end - 3)), EFAULT);
	want("lock: ... for the lock", lk(99, 9, (void *)(end - 31)), EFAULT);
	want("lock NULL", lk(file, GETLK, (void *)null), EFAULT);
	want("fstat: EFAULT before EBADF", fstat_(99, out), EFAULT);
	want("fstatvfs: EFAULT before EBADF", fvfs_(99, (void *)(end - 87)), EFAULT);
	want("statvfs: EFAULT before EBADF", vfs_(99, "x", (void *)(end - 87)), EFAULT);
	want("stat: EINVAL before EBADF", stat_(99, "x", 1, &st), EINVAL);
	want("chmod: EINVAL before EBADF", pf_chmod(99, "x", 0100000), EINVAL);
	want("fchmod: EINVAL before EBADF", pf_fchmod(99, 0100000), EINVAL);
	want("chown: EINVAL before EBADF", pf_chown(99, "x", 0, 0, 1), EINVAL);
	want("access: EINVAL before EBADF", pf_access(99, "x", 8, 0), EINVAL);
	want("mkfifo: EINVAL before EBADF", pf_mkfifo(99, "x", 01000), EINVAL);
	want("mkdir: EINVAL before EBADF", pf_mkdir(99, "x", 01000), EINVAL);
	want("open: EINVAL before EBADF", pf_open(99, "x", 0, 0, &fd), EINVAL);
	want("lock: EINVAL before EBADF", lk(99, 8, &l), EINVAL);
	want("lock: EBADF", lk(99, GETLK, &l), EBADF);
	// A path of 4096 bytes and more: too long, after EINVAL, and also when no NUL follows at all.
	memset(longer, 'x', sizeof(longer) - 1);
	longer[4096] = 0;
	want("stat: EINVAL before ENAMETOOLONG", stat_(PF_CWD, longer, 1, &st), EINVAL);
	want("open: EINVAL before ENAMETOOLONG", pf_open(PF_CWD, longer, 0, 0, &fd), EINVAL);
	want("mkdir: EINVAL before ENAMETOOLONG", pf_mkdir(PF_CWD, longer, 01000), EINVAL);
	want("stat: ENAMETOOLONG", stat_(PF_CWD, longer, 0, &st), ENAMETOOLONG);
	want("open: ENAMETOOLONG", pf_open(PF_CWD, longer, PF_READ, 0, &fd), ENAMETOOLONG);
	want("mkdir NULL", pf_mkdir(PF_CWD, null, 0700), EFAULT);
	want("open NULL", pf_open(PF_CWD, null, PF_READ, 0, &fd), EFAULT);
	want("open to NULL", pf_open(PF_CWD, "/etc/hostname", PF_READ, 0, (void *)null), EFAULT);
	want("chmod NULL", pf_chmod(PF_CWD, null, 0600), EFAULT);
	want("chown NULL", pf_chown(PF_CWD, null, 0, 0, 0), EFAULT);
	want("access NULL", pf_access(PF_CWD, null, F_OK, 0), EFAULT);
	want("mkfifo NULL", pf_mkfifo(PF_CWD, null, 0600), EFAULT);
	want("statvfs NULL", vfs_(PF_CWD, null, &vfs), EFAULT);
	want("stat to NULL", stat_(PF_CWD, "/", 0, (void *)null), EFAULT);
	want("stat to the end", stat_(PF_CWD, "/", 0, out), EFAULT);
	want("fstat to NULL", fstat_(file, (void *)null), EFAULT);
	want("fstat to the end", fstat_(file, out), EFAULT);
	want("statvfs to NULL", vfs_(PF_CWD, "/", (void *)null), EFAULT);
	want("fstatvfs to the end", fvfs_(file, out), EFAULT);
	want("umask to NULL", pf_umask(0777, (void *)null), EFAULT);
	want("umask beyond", pf_umask(0777, (void *)end), EFAULT);
	want("umask", pf_umask(022, &old), 0);
	want("... which those did not set", old, 022);

	want("stat's flags", stat_(PF_CWD, "/", PF_READ, &st), EINVAL);
	want("stat's flags", stat_(PF_CWD, "/", PF_NOFOLLOW | PF_EFFECTIVE, &st), EINVAL);
	want("chown's flags", pf_chown(PF_CWD, "/", PF_KEEP, PF_KEEP, 0x100), EINVAL);
	want("access's flags", pf_access(PF_CWD, "/", F_OK, PF_NOFOLLOW), EINVAL);
	want("access's mode", pf_access(PF_CWD, "/", 8, 0), EINVAL);
	want("chmod's mode", pf_chmod(PF_CWD, "/etc/hostname", S_IFREG | 0644), EINVAL);
	want("fchmod's mode", pf_fchmod(file, 010000), EINVAL);
	want("umask's mask", pf_umask(01000, &old), EINVAL);
	want("mkfifo's mode", pf_mkfifo(PF_CWD, D "/m", 01600), EINVAL);
	want("mkdir's mode", pf_mkdir(PF_CWD, "/tmp/w/m", 01777), EINVAL);
	want("mkdir's mode", pf_mkdir(PF_CWD, "/tmp/w/m", S_IFDIR | 0755), EINVAL);
	const uint32_t bad[] = { 0, PF_CREATE, PF_APPEND | PF_NONBLOCK, PF_READ | PF_EFFECTIVE, PF_READ | PF_NOCTTY << 1, PF_READ | 1u << 31, PF_SYNC, PF_READ | PF_EXCL,
		PF_READ | PF_TRUNC, PF_READ | PF_CREATE | PF_TRUNC, PF_READ | PF_CREATE | PF_DIRECTORY };
	for (size_t i = 0; i < sizeof(bad) / sizeof(*bad); i++)
		if (pf_open(PF_CWD, "/tmp/w/m", bad[i], 0600, &fd) != EINVAL)
			want("open's flags", bad[i], -1);
	want("open's mode", pf_open(PF_CWD, "/tmp/w/m", PF_WRITE | PF_CREATE, 01600, &fd), EINVAL);
	want("open's mode", pf_open(PF_CWD, "/tmp/w/m", PF_WRITE | PF_CREATE, S_IFREG | 0600, &fd), EINVAL);
	want("nothing made", pf_access(PF_CWD, "/tmp/w/m", F_OK, 0), ENOENT);
	want("no descriptor written", fd, -7);
	want("lock's command", lk(file, 8, &l), EINVAL);
	want("lock's command", lk(file, -1, &l), EINVAL);
	want("lock's type", lock(file, SETLK, 3, 0, 0), EINVAL);
	want("lock's type", lock(file, SETLK, 0x10000, 0, 0), EINVAL);
	want("get's type", lock(file, GETLK, PF_UNLCK, 0, 0), EINVAL);
	want("lock's whence", lk(file, SETLK, &(struct pf_lock){ .whence = 3 }), EINVAL);
	want("a lock on a file open to read", lock(file, SETLK, PF_RDLCK, 0, 0), 0);
	want("... to write", lock(file, SETLK, PF_WRLCK, 0, 0), EBADF);

	// Descriptors: closed ones, negative ones (PF_CWD is only a directory to start from), and the host's own, at 512 and up.
	want("dirfd -1", stat_(-1, "etc", 0, &st), EBADF);
	want("dirfd -100", stat_(-100, "etc", 0, &st), EBADF);
	want("dirfd 99", vfs_(99, "etc", &vfs), EBADF);
	for (int fd = -101; fd < 640; fd = fd == -99 ? -2 : fd == -1 ? 99 : fd == 99 ? 512 : fd + 1) {
		int e[] = { fstat_(fd, &st), pf_fchmod(fd, 0600), pf_fchown(fd, PF_KEEP, PF_KEEP), fvfs_(fd, &vfs),
			lk(fd, GETLK, &l), lock(fd, SETLK, PF_RDLCK, 0, 0), lock(fd, SETLK | PF_LOCK_OFD, PF_RDLCK, 0, 0),
			pf_futimens(fd, 0, 0), pf_fpathconf(fd, PF_PATH_MAX, &value) };

		for (int i = 0; i < 9; i++)
			if (e[i] != EBADF)
				fails++, printf("call %d on %d: %d\n", i, fd, e[i]);
		if (fd < 512)
			continue;
		int d[] = { stat_(fd, "etc", 0, &st), pf_chmod(fd, "tmp/w/none", 0600), pf_chown(fd, "tmp/w/none", 0, 0, 0), pf_access(fd, "etc", F_OK, 0),
			vfs_(fd, "etc", &vfs), pf_mkfifo(fd, "tmp/w/own", 0600),
			pf_mkdir(fd, "tmp/w/own", 0700), pf_open(fd, "etc", PF_READ, 0, &file), pf_utimens(fd, "tmp/w/none", 0, 0, 0), pf_truncate(fd, "tmp/w/none", 0),
			pf_pathconf(fd, "etc", PF_NAME_MAX, &value), pf_unlink(fd, "tmp/w/none", 0), pf_rename(fd, "tmp/w/none", PF_CWD, "tmp/w/own"), pf_rename(PF_CWD, "tmp/w/none", fd, "tmp/w/own"),
			pf_link(fd, "tmp/w/none", PF_CWD, "tmp/w/own", 0), pf_link(PF_CWD, "/etc/hostname", fd, "tmp/w/own", 0), pf_symlink("x", fd, "tmp/w/own"), pf_readlink(fd, "tmp/w/none", 0, 0, &old) };
		for (int i = 0; i < 18; i++)
			if (d[i] != EBADF)
				fails++, printf("path call %d on %d: %d\n", i, fd, d[i]);
	}
	// On failure nothing is written.
	memset(&st, 0x55, sizeof(st));
	memset(&vfs, 0x55, sizeof(vfs));
	want("stat of none", stat_(PF_CWD, "/none", 0, &st), ENOENT);
	want("statvfs of none", vfs_(PF_CWD, "/none", &vfs), ENOENT);
	want("statvfs of none in a directory", vfs_(3, "none", &vfs), ENOENT);
	want("nothing written", st.dev == 0x5555555555555555 && st.birthtim == 0x5555555555555555 && vfs.bsize == 0x55555555 && vfs.namemax == 0x55555555, 1);
	// Last, as it moves the memory's end.
	size_t page = __builtin_wasm_memory_grow(0, 1);
	char *more = (char *)(page * 65536);

	want("memory.grow", page != (size_t)-1, 1);
	memset(more + 65536 - 4096, 'x', 4096);
	want("4096 bytes, then the end of the memory", stat_(PF_CWD, more + 65536 - 4096, 0, &st), ENAMETOOLONG);
	want("4095 bytes, then the end of the memory", stat_(PF_CWD, more + 65536 - 4095, 0, &st), EFAULT);
	return done("refused");
}

/* PF_EXEC and PF_SEARCH, pf_sync(), what else there is of an open file, and the rest of pathconf()'s names. */
static int do_search(int root)
{
	struct pf_stat st;
	int64_t v = 7;
	char buf[4];
	int32_t fd = open_(D "/run", PF_EXEC, 0);

	want("no read", read(fd, buf, 1) < 0 && errno == EBADF, 1);
	want("no write", write(fd, buf, 1) < 0 && errno == EBADF, 1);
	want("what it is", fstat_(fd, &st) || (st.mode & S_IFMT) != S_IFREG, 0);
	close(fd);
	want("nobody may run it", opened(PF_CWD, D "/plain", PF_EXEC), -EACCES);
	want("a directory", opened(PF_CWD, D, PF_EXEC), -EISDIR);
	want("a FIFO", opened(PF_CWD, D "/p", PF_EXEC), -EACCES);
	want("none", opened(PF_CWD, D "/none", PF_EXEC), -ENOENT);
	want("a link", opened(PF_CWD, D "/l", PF_EXEC | PF_NOFOLLOW), -ELOOP);
	close(open_(D "/l", PF_EXEC, 0));
	fd = open_(D "/dir", PF_SEARCH, 0);
	want("a name from there", mode_of(fd, "f", 0), S_IFREG | 0644);
	want("... of WASI's", close(openat(fd, "f", O_RDONLY)), 0);
	want("no read", read(fd, buf, 1), -1);
	close(fd);
	close(open_(D "/dir", PF_SEARCH | PF_DIRECTORY | PF_NOFOLLOW, 0));
	want("a file", opened(PF_CWD, D "/run", PF_SEARCH), -ENOTDIR);
	want("one that is not to be searched", opened(PF_CWD, D "/closed", PF_SEARCH) >= 0, root);
	static const uint32_t none[] = { PF_EXEC | PF_READ, PF_EXEC | PF_SEARCH, PF_EXEC | PF_DIRECTORY, PF_EXEC | PF_NONBLOCK, PF_SEARCH | PF_CREATE, PF_SEARCH | PF_WRITE, PF_SEARCH | PF_NOCTTY, PF_SEARCH << 1, PF_EXCL | PF_WRITE, PF_READ | PF_TRUNC, PF_READ | PF_CREATE | PF_DIRECTORY, 0 };
	for (unsigned i = 0; i < sizeof(none) / sizeof(*none); i++)
		want("flags that do not go together", opened(PF_CWD, D "/run", none[i]), -EINVAL);
	want("a bad path before them", pf_open(PF_CWD, 0, PF_SEARCH << 1, 0, &fd), EFAULT);
	want("a directory that is none", opened(-5, "x", PF_READ), -EBADF);
	want("sync", pf_sync(), 0);
	want("SYMLINK_MAX", pf_pathconf(PF_CWD, D, PF_SYMLINK_MAX, &v) || (v != -1 && v < 255), 0);
	want("NO_TRUNC", pf_pathconf(PF_CWD, D, PF_NO_TRUNC, &v) || v != 1, 0);
	want("2_SYMLINKS", pf_pathconf(PF_CWD, D, PF_2_SYMLINKS, &v) || v != 1, 0);
	want("FILESIZEBITS", pf_pathconf(PF_CWD, D, PF_FILESIZEBITS, &v) || v < 32, 0);
	for (uint32_t name = 0; name <= PF_TIMESTAMP_RESOLUTION; name++)
		want("each name", pf_pathconf(PF_CWD, D, name, &v) || v < -1, 0);
	want("and no other", pf_pathconf(PF_CWD, D, PF_TIMESTAMP_RESOLUTION + 1, &v), EINVAL);
	want("... before the file", pf_pathconf(PF_CWD, D "/none", PF_TIMESTAMP_RESOLUTION + 1, &v), EINVAL);
	return done("search");
}

int main(int argc, char **argv)
{
	const char *mode = argc > 1 ? argv[1] : "";

	if (!strcmp(mode, "stat"))
		return do_stat(argc - 2, argv + 2, 0);
	if (!strcmp(mode, "birth"))
		return do_stat(argc - 2, argv + 2, 1);
	if (!strcmp(mode, "paths"))
		return do_paths();
	if (!strcmp(mode, "modes"))
		return do_modes();
	if (!strcmp(mode, "user"))
		return do_user();
	if (!strcmp(mode, "real"))
		return do_real(argv[2]);
	if (!strcmp(mode, "statvfs"))
		return do_statvfs(argv[2]);
	if (!strcmp(mode, "types"))
		return do_types();
	if (!strcmp(mode, "open"))
		return do_open();
	if (!strcmp(mode, "search"))
		return do_search(!strcmp(argv[2], "root"));
	if (!strcmp(mode, "hold"))
		return do_hold();
	if (!strcmp(mode, "locks"))
		return do_locks(atoi(argv[2]));
	if (!strcmp(mode, "lock")) {
		int e = lock(open(argv[2], O_RDWR), SETLK, PF_WRLCK, 0, 0);

		return printf("%s\n", e ? strerror(e) : "locked") < 0;
	}
	if (!strcmp(mode, "names"))
		return do_names();
	if (!strcmp(mode, "limits"))
		return do_limits(argc - 2, argv + 2);
	if (!strcmp(mode, "ofd"))
		return do_ofd();
	if (!strcmp(mode, "grow"))
		return do_grow();
	if (!strcmp(mode, "cat"))
		return do_cat(argc - 2, argv + 2);
	if (!strcmp(mode, "refused"))
		return do_refused();
	return 2;
}

// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
/*
 * kw-x86-ld: the stand-in ELF interpreter of a distro image for x86-64 and
 * i386 programs (guest/lib/stage.sh install_x86_ld builds one per ISA:
 * /usr/lib/kw/x86/ld-x86_64 and ld-i386, freestanding ET_DYN with no
 * relocations). The image links the dynamic loader paths of that ISA to it
 * (Debian: /lib64/ld-linux-x86-64.so.2, /lib/ld-linux.so.2; Alpine: musl's
 * and gcompat's), so a dynamically linked x86 program that has no
 * libraries yet does not fail with a puzzling ENOENT: the kernel maps this
 * as the program's PT_INTERP and it
 *
 *   1. runs /usr/lib/kw/x86/install ARCH PROGRAM (the image's script, arm64
 *      sh: any ISA execs any other here) in a child, with fds 0-2 only and,
 *      for a setuid or setgid program (AT_SECURE), the real ids and a fixed
 *      environment; the script installs the ISA's base libraries, which
 *      replace the loader link, and exits 0, or says what is needed and
 *      exits non-zero (126 without a network);
 *   2. checks that the loader path (PT_INTERP, read from the program's
 *      headers) now names another file than before, so a script that did
 *      not replace it cannot loop: exit 126 then;
 *   3. execs the program again with the same argv and envp: by AT_EXECFN
 *      when that still names the file being run (so argv[0], AT_EXECFN and
 *      /proc/self/exe stay as they were), else by /proc/self/exe (a script's
 *      interpreter, a path through a closed fd), and always for a setuid
 *      or setgid program: this still has its ids then, and whoever ran it
 *      could point the path at another file during the install. It gets
 *      its ids from that exec again. SIGCHLD's disposition is restored first.
 *
 * Errors print "PROGRAM: kw-x86-ld: WHAT" on stderr; the exit status is the
 * script's, 126 for the checks, 127 when an exec fails.
 */

/* -DSCRIPT=PATH: another script, for a test on an x86-64 host. */
#ifndef SCRIPT
#define SCRIPT "/usr/lib/kw/x86/install"
#endif

#if defined(__x86_64__)
#define ARCH "x86_64"
enum { NR_write = 1, NR_rt_sigaction = 13, NR_fork = 57, NR_execve = 59, NR_wait4 = 61,
	NR_getuid = 102, NR_getgid = 104, NR_setresuid = 117, NR_setresgid = 119,
	NR_exit_group = 231, NR_statx = 332, NR_close_range = 436 };
typedef struct { unsigned char e[16]; unsigned short type, machine; unsigned version;
	unsigned long entry, phoff, shoff; } ehdr_t;
typedef struct { unsigned type, flags; unsigned long offset, vaddr, paddr, filesz, memsz, align; } phdr_t;

static long sys(long n, long a, long b, long c, long d, long e)
{
	long r;
	register long r10 __asm__("r10") = d;
	register long r8 __asm__("r8") = e;
	__asm__ volatile("syscall" : "=a"(r) : "a"(n), "D"(a), "S"(b), "d"(c), "r"(r10), "r"(r8)
			 : "rcx", "r11", "memory");
	return r;
}

__asm__(".text\n.global _start\n.hidden _start\n_start:\n"
	"	xor %rbp, %rbp\n"
	"	mov %rsp, %rdi\n"
	"	and $-16, %rsp\n"
	"	call stub_main\n"
	"	hlt\n");
#elif defined(__i386__)
#define ARCH "i386"
enum { NR_write = 4, NR_fork = 2, NR_execve = 11, NR_wait4 = 114, NR_rt_sigaction = 174,
	NR_getuid = 199, NR_getgid = 200, NR_setresuid = 208, NR_setresgid = 210,
	NR_exit_group = 252, NR_statx = 383, NR_close_range = 436 };
typedef struct { unsigned char e[16]; unsigned short type, machine; unsigned version;
	unsigned long entry, phoff, shoff; } ehdr_t;
typedef struct { unsigned long type, offset, vaddr, paddr, filesz, memsz, flags, align; } phdr_t;

static long sys(long n, long a, long b, long c, long d, long e)
{
	long r;
	__asm__ volatile("int $0x80" : "=a"(r) : "a"(n), "b"(a), "c"(b), "d"(c), "S"(d), "D"(e)
			 : "memory");
	return r;
}

__asm__(".text\n.global _start\n.hidden _start\n_start:\n"
	"	xor %ebp, %ebp\n"
	"	mov %esp, %eax\n"
	"	and $-16, %esp\n"
	"	sub $12, %esp\n"
	"	push %eax\n"
	"	call stub_main\n"
	"	hlt\n");
#else
#error "x86-64 or i386 only"
#endif

enum { AT_PHDR = 3, AT_PHENT = 4, AT_PHNUM = 5, AT_SECURE = 23, AT_EXECFN = 31 };
enum { PT_INTERP = 3, PT_PHDR = 6, SIGCHLD = 17, EINTR = 4, AT_FDCWD = -100, STATX_INO = 0x100 };

struct ksigaction { unsigned long handler, flags, restorer; unsigned mask[2]; };
/* The fields of struct statx this reads; the kernel writes 256 bytes. */
struct kstatx { unsigned mask, blksize; unsigned long long attributes; unsigned nlink, uid, gid;
	unsigned short mode, spare0; unsigned long long ino, size, blocks, attributes_mask;
	unsigned long long times[8]; unsigned rdev_major, rdev_minor, dev_major, dev_minor;
	unsigned long long spare[14]; };

static unsigned long len(const char *s)
{
	unsigned long n = 0;
	while (s[n])
		n++;
	return n;
}

static void say(const char *s)
{
	sys(NR_write, 2, (long)s, len(s), 0, 0);
}

static __attribute__((noreturn)) void quit(int status)
{
	for (;;)
		sys(NR_exit_group, status, 0, 0, 0, 0);
}

/* No initialised pointers anywhere: they would need relocations. */
static const char *prog;

static __attribute__((noreturn)) void fail(int status, const char *what, const char *arg)
{
	say(prog);
	say(": kw-x86-ld: ");
	say(what);
	if (arg) {
		say(" ");
		say(arg);
	}
	say("\n");
	quit(status);
}

/* statx(path) into *st; 0 or a negative errno. */
static long stat_of(const char *path, struct kstatx *st)
{
	return sys(NR_statx, AT_FDCWD, (long)path, 0, STATX_INO, (long)st);
}

static int same_file(const struct kstatx *a, const struct kstatx *b)
{
	return a->ino == b->ino && a->dev_major == b->dev_major && a->dev_minor == b->dev_minor;
}

__attribute__((used, noreturn)) void stub_main(long *sp)
{
	long argc = sp[0];
	char **argv = (char **)(sp + 1), **envp = argv + argc + 1, **e = envp;
	unsigned long *aux, phdr = 0, phent = 0, phnum = 0, secure = 0;
	const char *execfn = 0, *interp = 0, *path = "/proc/self/exe";

	while (*e)
		e++;
	for (aux = (unsigned long *)(e + 1); aux[0]; aux += 2) {
		switch (aux[0]) {
		case AT_PHDR: phdr = aux[1]; break;
		case AT_PHENT: phent = aux[1]; break;
		case AT_PHNUM: phnum = aux[1]; break;
		case AT_SECURE: secure = aux[1]; break;
		case AT_EXECFN: execfn = (const char *)aux[1]; break;
		}
	}
	prog = execfn ? execfn : argc > 0 ? argv[0] : "kw-x86-ld";

	/* PT_INTERP: the load bias is where the headers are against where
	 * PT_PHDR says they are (an executable without PT_PHDR is not PIE). */
	if (phdr && phent == sizeof(phdr_t)) {
		const phdr_t *ph = (const phdr_t *)phdr;
		unsigned long bias = 0, i;
		for (i = 0; i < phnum; i++)
			if (ph[i].type == PT_PHDR)
				bias = phdr - ph[i].vaddr;
		for (i = 0; i < phnum; i++)
			if (ph[i].type == PT_INTERP)
				interp = (const char *)(ph[i].vaddr + bias);
	}
	if (!interp)
		fail(126, "no PT_INTERP in the program's headers", 0);

	/* Rerun by the path it was run by, when that is still this file. */
	struct kstatx self, st, before;
	if (stat_of("/proc/self/exe", &self) < 0)
		fail(126, "cannot stat", "/proc/self/exe");
	if (!secure && execfn && stat_of(execfn, &st) == 0 && same_file(&st, &self))
		path = execfn;
	if (stat_of(interp, &before) < 0)
		fail(126, "cannot stat", interp);

	/* SIG_DFL for the wait: an ignored SIGCHLD (inherited) would reap the
	 * child before wait4 sees its status. */
	struct ksigaction dfl = { 0 }, old = { 0 };
	sys(NR_rt_sigaction, SIGCHLD, (long)&dfl, (long)&old, 8, 0);

	long pid = sys(NR_fork, 0, 0, 0, 0, 0);
	if (pid == 0) {
		/* Filled at run time: a constant initialiser would be a relocation. */
		const char *clean[2], *args[4];
		clean[0] = "PATH=/usr/sbin:/usr/bin:/sbin:/bin";
		clean[1] = 0;
		args[0] = SCRIPT;
		args[1] = ARCH;
		args[2] = prog;
		args[3] = 0;
		__asm__ volatile("" : : "r"(clean), "r"(args) : "memory");
		if (secure) {
			long gid = sys(NR_getgid, 0, 0, 0, 0, 0), uid = sys(NR_getuid, 0, 0, 0, 0, 0);
			if (sys(NR_setresgid, gid, gid, gid, 0, 0) < 0 ||
			    sys(NR_setresuid, uid, uid, uid, 0, 0) < 0)
				fail(126, "cannot drop the setuid ids", 0);
		}
		sys(NR_close_range, 3, ~0UL >> 1, 0, 0, 0);
		sys(NR_execve, (long)SCRIPT, (long)args, secure ? (long)clean : (long)envp, 0, 0);
		fail(127, "cannot run", SCRIPT);
	}
	if (pid < 0)
		fail(126, "cannot fork", 0);
	int status = 0;
	long r;
	do
		r = sys(NR_wait4, pid, (long)&status, 0, 0, 0);
	while (r == -EINTR);
	if (r < 0)
		fail(126, "lost the install's status", 0);
	if (status & 0x7f)
		quit(128 + (status & 0x7f));
	if (status >> 8)
		quit((status >> 8) & 0xff);

	if (stat_of(interp, &st) == 0 && same_file(&st, &before))
		fail(126, "the install left the stand-in loader in place:", interp);
	sys(NR_rt_sigaction, SIGCHLD, (long)&old, 0, 8, 0);
	sys(NR_execve, (long)path, (long)argv, (long)envp, 0, 0);
	fail(127, "cannot exec", path);
}

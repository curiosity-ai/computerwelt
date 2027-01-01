// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stddef.h>

/* This program's own path (it re-executes itself): /usr/bin/abitest-x86_64
 * beside the arm64 abitest in a dual kernel's base-test.cpio. */
#ifndef ABITEST_SELF
#define ABITEST_SELF "/usr/bin/abitest-x86_64"
#endif

#define SYS_read 0
#define SYS_write 1
#define SYS_openat 257
#define SYS_close 3
#define SYS_newstat 4
#define SYS_newfstat 5
#define SYS_mmap 9
#define SYS_mprotect 10
#define SYS_munmap 11
#define SYS_rt_sigaction 13
#define SYS_rt_sigprocmask 14
#define SYS_rt_sigreturn 15
#define SYS_pipe2 293
#define SYS_sched_yield 24
#define SYS_nanosleep 35
#define SYS_getpid 39
#define SYS_fork 57
#define SYS_execve 59
#define SYS_exit 60
#define SYS_wait4 61
#define SYS_kill 62
#define SYS_uname 63
#define SYS_clone 56
#define SYS_arch_prctl 158
#define SYS_gettid 186
#define SYS_tkill 200
#define SYS_futex 202
#define SYS_mkdir 83
#define SYS_mount 165
#define SYS_reboot 169
#define SYS_exit_group 231
#define SYS_epoll_wait 232
#define SYS_epoll_ctl 233
#define SYS_epoll_create1 291
#define SYS_fcntl 72
#define SYS_sigaltstack 131
#define SYS_personality 135
#define SYS_semget 64
#define SYS_semctl 66
#define SYS_symlinkat 266
#define SYS_unlinkat 263
#define SYS_openat2 437

/* x86's open flags (arm64 numbers bits 14..17 otherwise). */
#define X86_O_DIRECT 0040000
#define X86_O_LARGEFILE 0100000
#define X86_O_DIRECTORY 0200000
#define X86_O_NOFOLLOW 0400000
#define O_CLOEXEC 02000000
#define F_GETFL 3
#define PER_LINUX32 0x0008
#define IPC_PRIVATE 0
#define IPC_RMID 0
#define IPC_STAT 2
#define ENOENT 2
#define ENOMEM 12
#define ENOTDIR 20
#define ELOOP 40

#define AT_FDCWD (-100)
#define O_RDONLY 0

#define PROT_READ 1
#define PROT_WRITE 2
#define PROT_EXEC 4
#define MAP_PRIVATE 0x02
#define MAP_ANONYMOUS 0x20
#define MAP_32BIT 0x40

#define ARCH_SET_GS 0x1001
#define ARCH_SET_FS 0x1002
#define ARCH_GET_FS 0x1003
#define ARCH_GET_GS 0x1004

#define SIGINT 2
#define SIGILL 4
#define SIGTRAP 5
#define SIGFPE 8
#define SIGUSR1 10
#define SIGUSR2 12
#define SIGALRM 14
#define SIGCHLD 17

#define SA_RESTART 0x10000000UL
#define SA_SIGINFO 0x00000004UL
#define SA_RESTORER 0x04000000UL
#define SIG_SETMASK 2

#define CLONE_VM 0x00000100
#define CLONE_FS 0x00000200
#define CLONE_FILES 0x00000400
#define CLONE_SIGHAND 0x00000800
#define CLONE_THREAD 0x00010000
#define CLONE_PARENT_SETTID 0x00100000
#define CLONE_CHILD_CLEARTID 0x00200000
#define CLONE_SETTLS 0x00080000

#define FUTEX_WAIT 0
#define EINTR 4
#define EAGAIN 11

#define EPOLL_CTL_ADD 1
#define EPOLLIN 1
#define EPOLLERR 8

struct utsname {
	char sysname[65];
	char nodename[65];
	char release[65];
	char version[65];
	char machine[65];
	char domainname[65];
};

struct x64_stat {
	uint64_t st_dev;
	uint64_t st_ino;
	uint64_t st_nlink;
	uint32_t st_mode;
	uint32_t st_uid;
	uint32_t st_gid;
	uint32_t __pad0;
	uint64_t st_rdev;
	int64_t st_size;
	int64_t st_blksize;
	int64_t st_blocks;
	uint64_t st_atime;
	uint64_t st_atime_nsec;
	uint64_t st_mtime;
	uint64_t st_mtime_nsec;
	uint64_t st_ctime;
	uint64_t st_ctime_nsec;
	int64_t __unused[3];
};

struct __attribute__((packed)) x64_epoll_event {
	uint32_t events;
	uint64_t data;
};

struct k_sigaction {
	void *handler;
	uint64_t flags;
	void *restorer;
	uint64_t mask;
};

struct timespec {
	int64_t tv_sec;
	int64_t tv_nsec;
};

struct timeval {
	int64_t tv_sec;
	int64_t tv_usec;
};

struct x64_siginfo {
	int32_t si_signo;
	int32_t si_errno;
	int32_t si_code;
	uint32_t __pad;
	uint64_t _sifields[14];
};

static long sc0(long nr)
{
	long ret;
	__asm__ volatile("syscall" : "=a"(ret) : "a"(nr) : "rcx", "r11", "memory");
	return ret;
}

static long sc1(long nr, long a1)
{
	long ret;
	__asm__ volatile("syscall" : "=a"(ret) : "a"(nr), "D"(a1) : "rcx", "r11", "memory");
	return ret;
}

static long sc2(long nr, long a1, long a2)
{
	long ret;
	__asm__ volatile("syscall" : "=a"(ret) : "a"(nr), "D"(a1), "S"(a2) : "rcx", "r11", "memory");
	return ret;
}

static long sc3(long nr, long a1, long a2, long a3)
{
	long ret;
	__asm__ volatile("syscall" : "=a"(ret) : "a"(nr), "D"(a1), "S"(a2), "d"(a3) : "rcx", "r11", "memory");
	return ret;
}

static long sc4(long nr, long a1, long a2, long a3, long a4)
{
	long ret;
	register long r10 __asm__("r10") = a4;
	__asm__ volatile("syscall" : "=a"(ret) : "a"(nr), "D"(a1), "S"(a2), "d"(a3), "r"(r10) : "rcx", "r11", "memory");
	return ret;
}

static long sc5(long nr, long a1, long a2, long a3, long a4, long a5)
{
	long ret;
	register long r10 __asm__("r10") = a4;
	register long r8 __asm__("r8") = a5;
	__asm__ volatile("syscall" : "=a"(ret) : "a"(nr), "D"(a1), "S"(a2), "d"(a3), "r"(r10), "r"(r8) : "rcx", "r11", "memory");
	return ret;
}

static long sc6(long nr, long a1, long a2, long a3, long a4, long a5, long a6)
{
	long ret;
	register long r10 __asm__("r10") = a4;
	register long r8 __asm__("r8") = a5;
	register long r9 __asm__("r9") = a6;
	__asm__ volatile("syscall" : "=a"(ret) : "a"(nr), "D"(a1), "S"(a2), "d"(a3), "r"(r10), "r"(r8), "r"(r9) : "rcx", "r11", "memory");
	return ret;
}

static size_t slen(const char *s)
{
	size_t n = 0;
	while (s[n])
		n++;
	return n;
}

static int streq(const char *a, const char *b)
{
	while (*a && *a == *b) {
		a++;
		b++;
	}
	return *a == *b;
}

static int strcontains(const char *hay, const char *needle)
{
	size_t n = slen(needle);
	if (!n)
		return 1;
	for (size_t i = 0; hay[i]; i++) {
		size_t j = 0;
		while (j < n && hay[i + j] == needle[j])
			j++;
		if (j == n)
			return 1;
	}
	return 0;
}

static void writes(const char *s)
{
	sc3(SYS_write, 1, (long)s, (long)slen(s));
}

static void write_hex(uint64_t v)
{
	char buf[19];
	buf[0] = '0';
	buf[1] = 'x';
	for (int i = 0; i < 16; i++) {
		uint8_t d = (v >> ((15 - i) * 4)) & 0xf;
		buf[2 + i] = d < 10 ? ('0' + d) : ('a' + d - 10);
	}
	buf[18] = '\0';
	writes(buf);
}

static int failures = 0;

static void check(int ok, const char *name)
{
	if (ok) {
		writes("PASS: ");
		writes(name);
		writes("\n");
	} else {
		writes("FAIL: ");
		writes(name);
		writes("\n");
		failures++;
	}
}

static int read_file_buf(const char *path, char *buf, size_t cap)
{
	long fd = sc4(SYS_openat, AT_FDCWD, (long)path, O_RDONLY, 0);
	if (fd < 0)
		return -1;
	size_t off = 0;
	while (off + 1 < cap) {
		long n = sc3(SYS_read, fd, (long)(buf + off), (long)(cap - 1 - off));
		if (n <= 0)
			break;
		off += (size_t)n;
	}
	buf[off] = '\0';
	sc1(SYS_close, fd);
	return (int)off;
}

static volatile uint64_t sig_rsp_mod16;
static volatile uint64_t sig_got_ymm0;
static volatile int sig_count;

__attribute__((naked)) static void my_restorer(void)
{
	__asm__ volatile(
		"movq $15, %rax\n\t"
		"syscall\n\t"
	);
}

__attribute__((used)) static void sig_handler_ymm_inner(int sig, struct x64_siginfo *info, void *uctx, uint64_t entry_rsp)
{
	(void)sig;
	(void)info;
	(void)uctx;
	sig_rsp_mod16 = entry_rsp & 15;
	__asm__ volatile(
		"vpcmpeqd %%ymm0, %%ymm0, %%ymm0\n\t"
		"vpcmpeqd %%ymm1, %%ymm1, %%ymm1\n\t"
		"vmovq %%xmm0, %0\n\t"
		: "=r"(sig_got_ymm0)
		:
		: "ymm0", "ymm1"
	);
	sig_count++;
}

__attribute__((naked)) static void sig_tramp_ymm(void)
{
	__asm__ volatile(
		"movq %rsp, %rcx\n\t"
		"jmp sig_handler_ymm_inner\n\t"
	);
}

static volatile int trap_seen_sig;
static volatile int trap_seen_code;
static volatile uint64_t trap_saved_rip_target;

static void trap_handler(int sig, struct x64_siginfo *info, void *uctx)
{
	uint64_t *mctx = (uint64_t *)((char *)uctx + 40);
	trap_seen_sig = sig;
	trap_seen_code = info ? info->si_code : -1;
	if (trap_saved_rip_target)
		mctx[16] = trap_saved_rip_target;
}

static uint8_t stack_map_alt[4096] __attribute__((aligned(16)));

static volatile int restart_sig_fired;
static void restart_handler(int sig)
{
	(void)sig;
	restart_sig_fired++;
}

static volatile uint32_t thread_ctid = 1;
static volatile uint64_t thread_fs_read = 0;

/* Like WoW64, use int $0x80 from an ELF64 process to register a low
 * address as the 32-bit FS base. Both threads use the same GDT index. */
struct tls_desc32 { int entry; uint32_t base, limit, flags; };
struct test_teb32 {
	struct tls_desc32 desc;
	uint32_t padding[2], self;
};
_Static_assert(__builtin_offsetof(struct test_teb32, self) == 0x18, "TEB.Self offset");
static struct test_teb32 parent_teb, child_teb;
static volatile uint32_t child_teb_read;

static long set_thread_area32(struct tls_desc32 *d)
{
	long ret;
	__asm__ volatile("int $0x80" : "=a"(ret) : "0"(243), "b"(d) : "memory", "cc");
	return ret;
}

static long install_teb(struct test_teb32 *teb, int entry)
{
	teb->self = (uint32_t)(uintptr_t)teb;
	teb->desc = (struct tls_desc32){ entry, teb->self, ~0U, 0x41 };
	return set_thread_area32(&teb->desc);
}

static uint32_t read_teb32(void *stack_top, int entry, int signal_test)
{
	uint32_t result;
	/* The static test ELF and the supplied MAP_32BIT stack are low.
	 * Take an optional breakpoint in compat mode, then read TEB.Self. */
	__asm__ volatile(
		"mov %%rsp, %%r8\n\t"
		"mov %[stack], %%rsp\n\t"
		"mov %w[sel], %%fs\n\t"
		"lea 2f(%%rip), %%rcx\n\t"
		"pushq $0x23\n\t"
		"lea 1f(%%rip), %%rax\n\t"
		"pushq %%rax\n\t"
		"lretq\n\t"
		".code32\n"
		"1: test %k[trap], %k[trap]\n\t"
		"jz 3f\n\t"
		"int3\n"
		"3: movl %%fs:0x18, %%eax\n\t"
		"pushl $0x33\n\t"
		"pushl %%ecx\n\t"
		"lretl\n\t"
		".code64\n"
		"2: mov %%r8, %%rsp"
		: "=&a"(result)
		: [stack]"r"(stack_top), [sel]"r"((entry << 3) | 3), [trap]"d"(signal_test)
		: "rcx", "r8", "cc", "memory");
	return result;
}

static void test_tls_slots(void)
{
	static struct tls_desc32 d;
	int slots[3];
	d = (struct tls_desc32){ -1, 0x400000, 0xfffff, 0x45 }; /* code segment */
	check(set_thread_area32(&d) == -22, "reject executable TLS descriptor");
	d.flags = 0x51;
	for (int i = 0; i < 3; i++) {
		d.entry = -1;
		if (set_thread_area32(&d) != 0 || d.entry != 12 + i) {
			check(0, "allocate three distinct TLS slots");
			return;
		}
		slots[i] = d.entry;
	}
	d.entry = -1;
	check(set_thread_area32(&d) == -3, "report exhausted per-thread TLS slots");
	for (int i = 0; i < 3; i++) {
		d = (struct tls_desc32){ .entry = slots[i] };
		check(set_thread_area32(&d) == 0, "release allocated TLS slot");
	}
}

static void *compat_stack;
__attribute__((used)) static void child_thread_fn(void)
{
	uint64_t v = 0;
	__asm__ volatile("movq %%fs:0, %0" : "=r"(v));
	thread_fs_read = v;
	if (compat_stack && install_teb(&child_teb, parent_teb.desc.entry) == 0)
		child_teb_read = read_teb32(compat_stack, child_teb.desc.entry, 0);
	sc1(SYS_exit, 0);
}

static long do_clone_thread(void *child_stack, void *tls, uint32_t *ctid_ptr)
{
	uint32_t ptid = 0;
	long ret;
	long flags = CLONE_VM | CLONE_FS | CLONE_FILES | CLONE_SIGHAND |
		     CLONE_THREAD | CLONE_SETTLS | CLONE_PARENT_SETTID |
		     CLONE_CHILD_CLEARTID;
	register long r10 __asm__("r10") = (long)ctid_ptr;
	register long r8 __asm__("r8") = (long)tls;
	__asm__ volatile(
		"syscall\n\t"
		"testq %%rax, %%rax\n\t"
		"jnz 1f\n\t"
		"xorl %%ebp, %%ebp\n\t"
		"call child_thread_fn\n\t"
		"1:\n\t"
		: "=a"(ret)
		: "a"(SYS_clone), "D"(flags), "S"(child_stack), "d"(&ptid), "r"(r10), "r"(r8)
		: "rcx", "r11", "memory"
	);
	return ret;
}

static void cpuid(uint32_t leaf, uint32_t subleaf, uint32_t *eax, uint32_t *ebx, uint32_t *ecx, uint32_t *edx)
{
	__asm__ volatile("cpuid"
		: "=a"(*eax), "=b"(*ebx), "=c"(*ecx), "=d"(*edx)
		: "a"(leaf), "c"(subleaf));
}

static uint64_t xgetbv0(void)
{
	uint32_t lo, hi;
	__asm__ volatile("xgetbv" : "=a"(lo), "=d"(hi) : "c"(0));
	return ((uint64_t)hi << 32) | lo;
}

static int run_child_self(const char *path, const char *arg1)
{
	long pid = sc0(SYS_fork);
	if (pid == 0) {
		const char *argv[3] = { path, arg1, NULL };
		const char *envp[2] = { "PATH=/usr/bin:/bin", NULL };
		sc3(SYS_execve, (long)path, (long)argv, (long)envp);
		sc1(SYS_exit_group, 127);
	}
	int status = -1;
	long w = sc4(SYS_wait4, pid, (long)&status, 0, 0);
	if (w != pid)
		return -1;
	if ((status & 0x7f) != 0)
		return -1;
	return (status >> 8) & 0xff;
}

__attribute__((used)) void abitest_main(uint64_t *sp, uint64_t init_flags, uint64_t init_rsp_mod16, uint64_t init_regs_or)
{
	int is_clean_mode = 0;
	uint64_t argc = sp[0];
	char **argv = (char **)&sp[1];
	char **envp = argv + argc + 1;
	uint64_t *auxv = (uint64_t *)envp;
	while (*auxv)
		auxv++;
	auxv++;

	if (argc >= 2 && streq(argv[1], "--check-clean-regs"))
		is_clean_mode = 1;

	if (is_clean_mode) {
		check(init_regs_or == 0, "execve zeroed GPRs");
		check(init_rsp_mod16 == 0, "execve RSP aligned 16");
		sc1(SYS_exit_group, failures ? 1 : 0);
	}

	writes("abitest x86_64 starting\n");
	if (sc0(SYS_getpid) == 1) {
		sc2(SYS_mkdir, (long)"/proc", 0555);
		sc5(SYS_mount, (long)"proc", (long)"/proc", (long)"proc", 0, 0);
	}
	check(init_rsp_mod16 == 0, "entry RSP % 16 == 0");
	check((init_flags & 0x202) == 0x202, "entry RFLAGS IF+bit1");
	check(sizeof(struct x64_stat) == 144, "sizeof(struct stat) == 144");
	check(sizeof(struct x64_epoll_event) == 12, "sizeof(struct epoll_event) == 12");

	struct utsname uts;
	check(sc1(SYS_uname, (long)&uts) == 0 && streq(uts.machine, "x86_64"), "uname -m == x86_64");

	uint64_t at_pagesz = 0, at_vdso = 0, at_platform = 0;
	for (uint64_t *a = auxv; a[0] != 0; a += 2) {
		if (a[0] == 6) at_pagesz = a[1];
		if (a[0] == 33) at_vdso = a[1];
		if (a[0] == 15) at_platform = a[1];
	}
	check(at_pagesz == 4096, "AT_PAGESZ == 4096");
	check(at_vdso != 0, "AT_SYSINFO_EHDR present");
	check(at_platform != 0 && streq((const char *)at_platform, "x86_64"), "AT_PLATFORM == x86_64");

	char maps_buf[4096];
	int maps_n = read_file_buf("/proc/self/maps", maps_buf, sizeof(maps_buf));
	check(maps_n > 0 && strcontains(maps_buf, "[vdso]"), "/proc/self/maps contains [vdso]");

	uint64_t tls_slot = 0x123456789abcdef0ULL;
	uint64_t got_fs = 0, read_fs0 = 0;
	check(sc2(SYS_arch_prctl, ARCH_SET_FS, (long)&tls_slot) == 0, "arch_prctl(ARCH_SET_FS)");
	check(sc2(SYS_arch_prctl, ARCH_GET_FS, (long)&got_fs) == 0 && got_fs == (uint64_t)&tls_slot, "arch_prctl(ARCH_GET_FS)");
	__asm__ volatile("movq %%fs:0, %0" : "=r"(read_fs0));
	check(read_fs0 == tls_slot, "FS segment read (%fs:0)");

	uint64_t gs_val = 0xfeedfacecafebeefULL, got_gs = 0;
	check(sc2(SYS_arch_prctl, ARCH_SET_GS, (long)&gs_val) == 0, "arch_prctl(ARCH_SET_GS)");
	check(sc2(SYS_arch_prctl, ARCH_GET_GS, (long)&got_gs) == 0 && got_gs == (uint64_t)&gs_val, "arch_prctl(ARCH_GET_GS)");

	long p32 = sc6(SYS_mmap, 0, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_32BIT, -1, 0);
	check(p32 > 0 && (uint64_t)p32 < 0x80000000ULL, "mmap(MAP_32BIT) < 2GiB");
	if (p32 > 0)
		sc2(SYS_munmap, p32, 4096);

	struct x64_stat st;
	check(sc2(SYS_newstat, (long)"/proc/self/maps", (long)&st) == 0, "stat(/proc/self/maps)");

	int pfd[2] = { -1, -1 };
	long pr = sc2(SYS_pipe2, (long)pfd, 0);
	long ep = sc1(SYS_epoll_create1, 0);
	int ep_ok = 0;
	if (pr == 0 && ep >= 0) {
		struct x64_epoll_event ev;
		ev.events = EPOLLIN;
		ev.data = 0x1122334455667788ULL;
		if (sc4(SYS_epoll_ctl, ep, EPOLL_CTL_ADD, pfd[0], (long)&ev) == 0) {
			uint8_t byte = 42;
			sc3(SYS_write, pfd[1], (long)&byte, 1);
			struct x64_epoll_event out;
			out.events = 0;
			out.data = 0;
			if (sc4(SYS_epoll_wait, ep, (long)&out, 1, 100) == 1 &&
			    out.data == 0x1122334455667788ULL)
				ep_ok = 1;
		}
	}
	if (ep >= 0) sc1(SYS_close, ep);
	if (pfd[0] >= 0) sc1(SYS_close, pfd[0]);
	if (pfd[1] >= 0) sc1(SYS_close, pfd[1]);
	check(ep_ok, "12B packed epoll_event user/kernel ABI");

	struct timeval tv = { 0, 0 };
	long (*vs_gtod)(struct timeval *, void *) = (long (*)(struct timeval *, void *))0xffffffffff600000ULL;
	int64_t (*vs_time)(int64_t *) = (int64_t (*)(int64_t *))0xffffffffff600400ULL;
	long (*vs_getcpu)(uint32_t *, uint32_t *, void *) = (long (*)(uint32_t *, uint32_t *, void *))0xffffffffff600800ULL;
	int64_t tnow = 0;
	uint32_t vcpu = 999, vnode = 999;
	check(vs_gtod(&tv, NULL) == 0 && tv.tv_sec >= 0, "vsyscall gettimeofday");
	check(vs_time(&tnow) >= 0 && tnow >= 0, "vsyscall time");
	check(vs_getcpu(&vcpu, &vnode, NULL) == 0 && vcpu < 64 && vnode == 0, "vsyscall getcpu");

	struct k_sigaction sa;
	sa.handler = (void *)sig_tramp_ymm;
	sa.flags = SA_SIGINFO | SA_RESTORER;
	sa.restorer = (void *)my_restorer;
	sa.mask = 0;
	check(sc4(SYS_rt_sigaction, SIGUSR1, (long)&sa, 0, 8) == 0, "rt_sigaction(SA_RESTORER)");

	uint64_t ymm_in[4] = { 0x0123456789abcdefULL, 0x1111222233334444ULL, 0x5555666677778888ULL, 0x9999aaaabbbbccccULL };
	uint64_t ymm_out[4] = { 0, 0, 0, 0 };
	long mypid = sc0(SYS_getpid);
	sig_count = 0;
	sig_rsp_mod16 = 99;
	sig_got_ymm0 = 0;
	__asm__ volatile(
		"vmovdqu %2, %%ymm0\n\t"
		"movq %4, %%rax\n\t"
		"movq %5, %%rdi\n\t"
		"movq %6, %%rsi\n\t"
		"syscall\n\t"
		"vmovdqu %%ymm0, %0\n\t"
		: "=m"(ymm_out)
		: "m"(ymm_out), "m"(ymm_in), "r"(0), "i"(SYS_kill), "r"(mypid), "i"(SIGUSR1)
		: "rax", "rdi", "rsi", "rcx", "r11", "ymm0", "memory"
	);
	check(sig_count == 1 && sig_rsp_mod16 == 8, "sigframe rsp % 16 == 8 (SA_RESTORER)");
	check(sig_got_ymm0 == ~0ULL &&
	      ymm_out[0] == ymm_in[0] && ymm_out[1] == ymm_in[1] &&
	      ymm_out[2] == ymm_in[2] && ymm_out[3] == ymm_in[3],
	      "rt_sigreturn preserves 256-bit YMM");

	sa.flags = SA_SIGINFO;
	sa.restorer = NULL;
	sig_count = 0;
	check(sc4(SYS_rt_sigaction, SIGUSR1, (long)&sa, 0, 8) == 0, "rt_sigaction(no SA_RESTORER)");
	sc2(SYS_kill, mypid, SIGUSR1);
	check(sig_count == 1, "kernel VDSO rt_sigreturn restorer works");

	struct k_sigaction rsa;
	rsa.handler = (void *)restart_handler;
	rsa.flags = SA_RESTART;
	rsa.restorer = NULL;
	rsa.mask = 0;
	sc4(SYS_rt_sigaction, SIGALRM, (long)&rsa, 0, 8);
	int pfds[2] = { -1, -1 };
	sc2(SYS_pipe2, (long)pfds, 0);
	long cpid = sc0(SYS_fork);
	if (cpid == 0) {
		struct timespec dt = { 0, 20000000 };
		sc1(SYS_close, pfds[0]);
		sc2(SYS_nanosleep, (long)&dt, 0);
		sc2(SYS_kill, mypid, SIGALRM);
		sc2(SYS_nanosleep, (long)&dt, 0);
		char b = 'X';
		sc3(SYS_write, pfds[1], (long)&b, 1);
		sc1(SYS_close, pfds[1]);
		sc1(SYS_exit_group, 0);
	}
	sc1(SYS_close, pfds[1]);
	restart_sig_fired = 0;
	char rch = 0;
	long nsret = sc3(SYS_read, pfds[0], (long)&rch, 1);
	sc1(SYS_close, pfds[0]);
	int wstat = 0;
	sc4(SYS_wait4, cpid, (long)&wstat, 0, 0);
	check(nsret == 1 && rch == 'X' && restart_sig_fired >= 1, "SA_RESTART pipe read syscall restart (rip -= 2)");

	long stack_map = sc6(SYS_mmap, 0, 65536, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
	uint64_t child_tls = 0xabcdef0123456789ULL;
	thread_ctid = 1;
	thread_fs_read = 0;
	long low_stack = sc6(SYS_mmap, 0, 65536, PROT_READ | PROT_WRITE,
			     MAP_PRIVATE | MAP_ANONYMOUS | MAP_32BIT, -1, 0);
	test_tls_slots();
	int tls_ok = low_stack > 0 && install_teb(&parent_teb, -1) == 0;
	check(tls_ok, "i386 int80 set_thread_area from x86-64");
	if (tls_ok)
		compat_stack = (void *)(low_stack + 65536);
	long tid = do_clone_thread((void *)(stack_map + 65536), &child_tls, (uint32_t *)&thread_ctid);
	check(tid > 0, "clone(CLONE_SETTLS | CLONE_CHILD_CLEARTID) spawned");
	for (int i = 0; i < 1000000 && __atomic_load_n(&thread_ctid, __ATOMIC_ACQUIRE) != 0; i++)
		sc0(SYS_sched_yield);
	check(__atomic_load_n(&thread_ctid, __ATOMIC_ACQUIRE) == 0, "CLONE_CHILD_CLEARTID cleared on exit");
	check(thread_fs_read == child_tls, "clone CLONE_SETTLS child %fs:0");
	if (tls_ok)
		check(child_teb_read == (uint32_t)(uintptr_t)&child_teb, "child compat fs:0x18 reads its own TEB");
	if (stack_map > 0)
		sc2(SYS_munmap, stack_map, 65536);

	struct k_sigaction tsa;
	tsa.handler = (void *)trap_handler;
	tsa.flags = SA_SIGINFO;
	tsa.restorer = NULL;
	tsa.mask = 0;
	sc4(SYS_rt_sigaction, SIGFPE, (long)&tsa, 0, 8);
	sc4(SYS_rt_sigaction, SIGILL, (long)&tsa, 0, 8);
	sc4(SYS_rt_sigaction, SIGTRAP, (long)&tsa, 0, 8);

	trap_seen_sig = 0;
	trap_seen_code = 0;
	__asm__ volatile(
		"leaq 1f(%%rip), %%rax\n\t"
		"movq %%rax, %0\n\t"
		"xorl %%edx, %%edx\n\t"
		"movl $1, %%eax\n\t"
		"xorl %%ecx, %%ecx\n\t"
		"idivl %%ecx\n\t"
		"1:\n\t"
		: "=m"(trap_saved_rip_target)
		:
		: "rax", "rcx", "rdx", "memory"
	);
	check(trap_seen_sig == SIGFPE, "#DE idiv 0 delivers SIGFPE");

	trap_seen_sig = 0;
	__asm__ volatile(
		"leaq 1f(%%rip), %%rax\n\t"
		"movq %%rax, %0\n\t"
		"ud2\n\t"
		"1:\n\t"
		: "=m"(trap_saved_rip_target)
		:
		: "rax", "memory"
	);
	check(trap_seen_sig == SIGILL, "#UD ud2 delivers SIGILL");

	trap_seen_sig = 0;
	trap_saved_rip_target = 0;
	__asm__ volatile("int3" ::: "memory");
	check(trap_seen_sig == SIGTRAP, "#BP int3 delivers SIGTRAP and resumes");

	if (tls_ok) {
		trap_seen_sig = 0;
		check(read_teb32(compat_stack, parent_teb.desc.entry, 1) == parent_teb.self
		      && trap_seen_sig == SIGTRAP, "parent compat TEB survives child update and signal return");
		parent_teb.desc = (struct tls_desc32){ .entry = parent_teb.desc.entry };
		check(set_thread_area32(&parent_teb.desc) == 0, "clear active TLS descriptor");
	}
	if (low_stack > 0)
		sc2(SYS_munmap, low_stack, 65536);

	uint32_t a1, b1, c1, d1, a7, b7, c7, d7, ax, bx, cx, dx;
	cpuid(1, 0, &a1, &b1, &c1, &d1);
	cpuid(7, 0, &a7, &b7, &c7, &d7);
	cpuid(0x80000001, 0, &ax, &bx, &cx, &dx);
	uint64_t xcr0 = (c1 & (1U << 27)) ? xgetbv0() : 0;
	check((xcr0 & 7) == 7, "XGETBV XCR0 == 7 (x87+SSE+AVX)");
	check((c1 & (1U << 28)) && (c1 & (1U << 12)) && (c1 & (1U << 25)) && (c1 & (1U << 1)), "CPUID.1 AVX/FMA/AES/PCLMULQDQ");
	check((b7 & (1U << 5)) && (b7 & (1U << 3)) && (b7 & (1U << 8)) && (b7 & (1U << 29)), "CPUID.7 AVX2/BMI1/BMI2/SHA");
	check((cx & (1U << 5)) != 0, "CPUID.80000001 LZCNT");

	char cpuinfo[4096];
	int cin = read_file_buf("/proc/cpuinfo", cpuinfo, sizeof(cpuinfo));
	check(cin > 0 && strcontains(cpuinfo, "avx2") && strcontains(cpuinfo, "fma") &&
	      strcontains(cpuinfo, "bmi2") && strcontains(cpuinfo, "aes") &&
	      strcontains(cpuinfo, "sha_ni") && strcontains(cpuinfo, "abm"),
	      "/proc/cpuinfo reflects x86-64-v3 + crypto flags");

	long ep_clean = sc0(SYS_fork);
	int clean_rc = -1;
	if (ep_clean == 0) {
		const char *argv_c[3] = { ABITEST_SELF, "--check-clean-regs", NULL };
		const char *envp_c[2] = { "PATH=/usr/bin", NULL };
		__asm__ volatile(
			"movq $0x1111111111111111, %%rbx\n\t"
			"movq $0x2222222222222222, %%rbp\n\t"
			"movq $0x3333333333333333, %%r12\n\t"
			"movq $0x4444444444444444, %%r13\n\t"
			"movq $0x5555555555555555, %%r14\n\t"
			"movq $0x6666666666666666, %%r15\n\t"
			"syscall\n\t"
			:
			: "a"(SYS_execve), "D"(ABITEST_SELF), "S"(argv_c), "d"(envp_c)
			: "rcx", "r11", "rbx", "r12", "r13", "r14", "r15", "memory"
		);
		sc1(SYS_exit_group, 127);
	}
	int cstat = -1;
	if (sc4(SYS_wait4, ep_clean, (long)&cstat, 0, 0) == ep_clean && (cstat & 0x7f) == 0)
		clean_rc = (cstat >> 8) & 0xff;
	check(clean_rc == 0, "dirty execve clears registers");

	/* uname follows PER_LINUX32 (linux32), as on x86. */
	long pers = sc1(SYS_personality, 0xffffffff);
	struct utsname uts32;
	check(pers >= 0 && sc1(SYS_personality, PER_LINUX32) >= 0 && sc1(SYS_uname, (long)&uts32) == 0 &&
	      streq(uts32.machine, "i686") && sc1(SYS_personality, pers) >= 0,
	      "uname -m == i686 under PER_LINUX32");

	/* openat2 with x86's open flags (struct open_how). */
	struct { uint64_t flags, mode, resolve; } how = { X86_O_NOFOLLOW, 0, 0 };
	sc3(SYS_unlinkat, AT_FDCWD, (long)"/abitest-x86-lnk", 0);
	long lnk = sc3(SYS_symlinkat, (long)ABITEST_SELF, AT_FDCWD, (long)"/abitest-x86-lnk");
	long o2 = sc4(SYS_openat2, AT_FDCWD, (long)"/abitest-x86-lnk", (long)&how, sizeof(how));
	check(lnk == 0 && o2 == -ELOOP, "openat2(O_NOFOLLOW) on a symlink: ELOOP");
	if (o2 >= 0)
		sc1(SYS_close, o2);
	sc3(SYS_unlinkat, AT_FDCWD, (long)"/abitest-x86-lnk", 0);
	how.flags = X86_O_DIRECTORY;
	o2 = sc4(SYS_openat2, AT_FDCWD, (long)ABITEST_SELF, (long)&how, sizeof(how));
	check(o2 == -ENOTDIR, "openat2(O_DIRECTORY) on a file: ENOTDIR");
	if (o2 >= 0)
		sc1(SYS_close, o2);

	/* fdinfo shows the reader's (x86's) O_DIRECTORY and O_LARGEFILE. */
	long dfd = sc4(SYS_openat, AT_FDCWD, (long)"/", O_RDONLY | X86_O_DIRECTORY, 0);
	int fdinfo_ok = 0;
	if (dfd >= 0) {
		char path[32] = "/proc/self/fdinfo/", info[256];
		int n = 18;
		if (dfd >= 10)
			path[n++] = '0' + dfd / 10;
		path[n++] = '0' + dfd % 10;
		path[n] = 0;
		if (read_file_buf(path, info, sizeof(info)) > 0) {
			const char *f = info;
			while (*f && !(f[0] == 'f' && f[1] == 'l' && f[2] == 'a' && f[3] == 'g' && f[4] == 's'))
				f++;
			if (*f) {
				uint64_t v = 0;
				for (f += 6; *f == '\t' || *f == ' '; f++)
					;
				for (; *f >= '0' && *f <= '7'; f++)
					v = v * 8 + (*f - '0');
				fdinfo_ok = (v & (X86_O_DIRECTORY | X86_O_LARGEFILE)) == (X86_O_DIRECTORY | X86_O_LARGEFILE) &&
					    !(v & (X86_O_DIRECT | X86_O_NOFOLLOW));
			}
		}
		sc1(SYS_close, dfd);
	}
	check(fdinfo_ok, "fdinfo flags in x86's numbering");

	/* pipe2(O_DIRECT): a packet pipe, F_GETFL with x86's O_DIRECT. */
	int dp[2] = { -1, -1 };
	long dpr = sc2(SYS_pipe2, (long)dp, X86_O_DIRECT);
	check(dpr == 0 && (sc2(SYS_fcntl, dp[1], F_GETFL) & (X86_O_DIRECT | X86_O_DIRECTORY)) == X86_O_DIRECT,
	      "pipe2(O_DIRECT) and F_GETFL");
	if (dpr == 0) {
		sc1(SYS_close, dp[0]);
		sc1(SYS_close, dp[1]);
	}

	/* sigaltstack: x86's MINSIGSTKSZ is 2048. */
	struct { void *sp; int flags; uint64_t size; } ss = { (void *)stack_map_alt, 0, 2048 }, oss;
	check(sc2(SYS_sigaltstack, (long)&ss, 0) == 0, "sigaltstack of 2048 bytes (MINSIGSTKSZ)");
	ss.size = 2047;
	check(sc2(SYS_sigaltstack, (long)&ss, 0) == -ENOMEM, "sigaltstack of 2047 bytes: ENOMEM");
	ss.flags = 2; /* SS_DISABLE */
	sc2(SYS_sigaltstack, (long)&ss, (long)&oss);

	/* semctl(IPC_STAT): x86-64's struct semid64_ds (pads after the times). */
	long semid = sc3(SYS_semget, IPC_PRIVATE, 3, 0600);
	uint64_t semds[13];
	for (int i = 0; i < 13; i++)
		semds[i] = 0x5a5a5a5a5a5a5a5aULL;
	check(semid >= 0 && sc4(SYS_semctl, semid, 0, IPC_STAT, (long)semds) == 0 &&
	      semds[10] == 3 && semds[7] == 0 && semds[9] == 0 && semds[11] == 0 && semds[12] == 0 &&
	      semds[8] != 0, "semctl(IPC_STAT) semid64_ds layout (sem_nsems at 80)");
	if (semid >= 0)
		sc4(SYS_semctl, semid, 0, IPC_RMID, 0);

	/* The i386 build, which base-test.cpio carries next to this one. */
	struct x64_stat st32;
	if (sc2(SYS_newstat, (long)"/usr/bin/abitest32", (long)&st32) == 0) {
		int rc32 = run_child_self("/usr/bin/abitest32", "--from64");
		check(rc32 == 0, "64-bit -> 32-bit cross-mode execve (/usr/bin/abitest32)");
	} else {
		check(0, "64-bit -> 32-bit cross-mode execve: no /usr/bin/abitest32");
	}

	writes("abitest x86_64: ");
	write_hex((uint64_t)failures);
	writes(" failure(s)\n");
	/* As /init: power off (exit 0), or halt on a failure (exit 1), like arm64's abitest. */
	if (sc0(SYS_getpid) == 1)
		sc4(SYS_reboot, 0xfee1dead, 672274793, failures ? 0xcdef0123 : 0x4321fedc, 0);
	sc1(SYS_exit_group, failures ? 1 : 0);
}

__attribute__((naked)) void _start(void)
{
	__asm__ volatile(
		"movq %%rbx, %%rcx\n\t"
		"orq %%rbp, %%rcx\n\t"
		"orq %%r12, %%rcx\n\t"
		"orq %%r13, %%rcx\n\t"
		"orq %%r14, %%rcx\n\t"
		"orq %%r15, %%rcx\n\t"
		"orq %%rax, %%rcx\n\t"
		"orq %%rdx, %%rcx\n\t"
		"pushfq\n\t"
		"popq %%rsi\n\t"
		"movq %%rsp, %%rdi\n\t"
		"movq %%rsp, %%rdx\n\t"
		"andq $15, %%rdx\n\t"
		"andq $-16, %%rsp\n\t"
		"call abitest_main\n\t"
		"movl $1, %%edi\n\t"
		"movl $231, %%eax\n\t"
		"syscall\n\t"
		::: "memory"
	);
}

// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#include <stdint.h>
#include <stddef.h>

#define NR_exit 1
#define NR_fork 2
#define NR_read 3
#define NR_write 4
#define NR_open 5
#define NR_close 6
#define NR_waitpid 7
#define NR_execve 11
#define NR_getpid 20
#define NR_mount 21
#define NR_kill 37
#define NR_mkdir 39
#define NR_pipe 42
#define NR_brk 45
#define NR_sigaction 67
#define NR_gettimeofday 78
#define NR_wait4 114
#define NR_sigreturn 119
#define NR_clone 120
#define NR_uname 122
#define NR_munmap 91
#define NR_sched_yield 158
#define NR_nanosleep 162
#define NR_rt_sigreturn 173
#define NR_rt_sigaction 174
#define NR_mmap2 192
#define NR_stat64 195
#define NR_set_thread_area 243
#define NR_get_thread_area 244
#define NR_exit_group 252
#define NR_openat 295
#define NR_olduname 109
#define NR_personality 136
#define NR_prctl 172
#define NR_symlink 83
#define NR_unlink 10
#define NR_seccomp 354
#define NR_arch_prctl 384
#define NR_openat2 437
#define NR_mknod 14
#define NR_rmdir 40
#define NR_umount2 52
#define NR_ioctl 54
#define NR_ptrace 26

#define ELOOP 40
#define ENOTDIR 20
#define EINVAL 22
#define PER_LINUX32 0x0008
#define SIGSYS 31

/* x86's open flags (arm64 numbers bits 14..17 otherwise). */
#define X86_O_DIRECTORY 0200000
#define X86_O_NOFOLLOW 0400000

#define PR_SET_NO_NEW_PRIVS 38
#define SECCOMP_SET_MODE_FILTER 1
#define AUDIT_ARCH_I386 0x40000003U
#define SECCOMP_RET_KILL_PROCESS 0x80000000U
#define SECCOMP_RET_ALLOW 0x7fff0000U

#define AT_FDCWD (-100)
#define O_RDONLY 0

#define PROT_READ 1
#define PROT_WRITE 2
#define MAP_PRIVATE 0x02
#define MAP_ANONYMOUS 0x20

#define SIGILL 4
#define SIGTRAP 5
#define SIGFPE 8
#define SIGUSR1 10
#define SIGALRM 14
#define SIGSTOP 19

#define SA_RESTART 0x10000000U
#define SA_SIGINFO 0x00000004U
#define SA_RESTORER 0x04000000U

#define CLONE_VM 0x00000100U
#define CLONE_FS 0x00000200U
#define CLONE_FILES 0x00000400U
#define CLONE_SIGHAND 0x00000800U
#define CLONE_THREAD 0x00010000U
#define CLONE_SETTLS 0x00080000U
#define CLONE_PARENT_SETTID 0x00100000U
#define CLONE_CHILD_CLEARTID 0x00200000U

struct utsname32 {
	char sysname[65];
	char nodename[65];
	char release[65];
	char version[65];
	char machine[65];
	char domainname[65];
};

struct user_desc32 {
	uint32_t entry_number;
	uint32_t base_addr;
	uint32_t limit;
	uint32_t flags;
};

struct timespec32 {
	int32_t tv_sec;
	int32_t tv_nsec;
};

struct timeval32 {
	int32_t tv_sec;
	int32_t tv_usec;
};

struct old_sigaction32 {
	uint32_t sa_handler;
	uint32_t sa_mask;
	uint32_t sa_flags;
	uint32_t sa_restorer;
};

struct k_sigaction32 {
	uint32_t handler;
	uint32_t flags;
	uint32_t restorer;
	uint64_t mask;
};

struct siginfo32 {
	int32_t si_signo;
	int32_t si_errno;
	int32_t si_code;
	uint32_t _sifields[29];
};

struct stat64_32 {
	uint64_t st_dev;
	uint32_t __pad1;
	uint32_t __st_ino;
	uint32_t st_mode;
	uint32_t st_nlink;
	uint32_t st_uid;
	uint32_t st_gid;
	uint64_t st_rdev;
	uint32_t __pad2;
	int64_t st_size;
	int32_t st_blksize;
	int64_t st_blocks;
	int32_t st_atime;
	uint32_t st_atime_nsec;
	int32_t st_mtime;
	uint32_t st_mtime_nsec;
	int32_t st_ctime;
	uint32_t st_ctime_nsec;
	uint64_t st_ino;
} __attribute__((packed));

static uint32_t vsyscall_entry = 0;

static int32_t sc80_0(uint32_t nr)
{
	int32_t ret;
	__asm__ volatile("int $0x80" : "=a"(ret) : "a"(nr) : "memory");
	return ret;
}

static int32_t sc80_1(uint32_t nr, uint32_t a1)
{
	int32_t ret;
	__asm__ volatile("int $0x80" : "=a"(ret) : "a"(nr), "b"(a1) : "memory");
	return ret;
}

static int32_t sc80_2(uint32_t nr, uint32_t a1, uint32_t a2)
{
	int32_t ret;
	__asm__ volatile("int $0x80" : "=a"(ret) : "a"(nr), "b"(a1), "c"(a2) : "memory");
	return ret;
}

static int32_t sc80_3(uint32_t nr, uint32_t a1, uint32_t a2, uint32_t a3)
{
	int32_t ret;
	__asm__ volatile("int $0x80" : "=a"(ret) : "a"(nr), "b"(a1), "c"(a2), "d"(a3) : "memory");
	return ret;
}

static int32_t sc80_4(uint32_t nr, uint32_t a1, uint32_t a2, uint32_t a3, uint32_t a4)
{
	int32_t ret;
	__asm__ volatile("int $0x80" : "=a"(ret) : "a"(nr), "b"(a1), "c"(a2), "d"(a3), "S"(a4) : "memory");
	return ret;
}

static int32_t sc80_5(uint32_t nr, uint32_t a1, uint32_t a2, uint32_t a3, uint32_t a4, uint32_t a5)
{
	int32_t ret;
	__asm__ volatile("int $0x80" : "=a"(ret) : "a"(nr), "b"(a1), "c"(a2), "d"(a3), "S"(a4), "D"(a5) : "memory");
	return ret;
}

static int32_t sc_vsys_2(uint32_t nr, uint32_t a1, uint32_t a2)
{
	int32_t ret;
	__asm__ volatile("call *%1"
		: "=a"(ret)
		: "r"(vsyscall_entry), "a"(nr), "b"(a1), "c"(a2)
		: "memory");
	return ret;
}

static int32_t sc_vsys_6(uint32_t nr, uint32_t a1, uint32_t a2, uint32_t a3, uint32_t a4, uint32_t a5, uint32_t a6)
{
	int32_t ret;
	uint32_t args[8] = { vsyscall_entry, nr, a1, a2, a3, a4, a5, a6 };
	__asm__ volatile(
		"pushl %%ebp\n\t"
		"pushl %%ebx\n\t"
		"pushl %%esi\n\t"
		"pushl %%edi\n\t"
		"movl 8(%1), %%ebx\n\t"
		"movl 12(%1), %%ecx\n\t"
		"movl 16(%1), %%edx\n\t"
		"movl 20(%1), %%esi\n\t"
		"movl 24(%1), %%edi\n\t"
		"movl 28(%1), %%ebp\n\t"
		"pushl $1f\n\t"
		"pushl 0(%1)\n\t"
		"movl 4(%1), %%eax\n\t"
		"ret\n\t"
		"1:\n\t"
		"popl %%edi\n\t"
		"popl %%esi\n\t"
		"popl %%ebx\n\t"
		"popl %%ebp\n\t"
		: "=&a"(ret)
		: "a"(args)
		: "ecx", "edx", "memory"
	);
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
	sc80_3(NR_write, 1, (uint32_t)(uintptr_t)s, (uint32_t)slen(s));
}

static void write_hex32(uint32_t v)
{
	char buf[11];
	buf[0] = '0';
	buf[1] = 'x';
	for (int i = 0; i < 8; i++) {
		uint8_t d = (v >> ((7 - i) * 4)) & 0xf;
		buf[2 + i] = d < 10 ? ('0' + d) : ('a' + d - 10);
	}
	buf[10] = '\0';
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
	int32_t fd = sc80_4(NR_openat, (uint32_t)AT_FDCWD, (uint32_t)(uintptr_t)path, O_RDONLY, 0);
	if (fd < 0)
		return -1;
	size_t off = 0;
	while (off + 1 < cap) {
		int32_t n = sc80_3(NR_read, (uint32_t)fd, (uint32_t)(uintptr_t)(buf + off), (uint32_t)(cap - 1 - off));
		if (n <= 0)
			break;
		off += (size_t)n;
	}
	buf[off] = '\0';
	sc80_1(NR_close, (uint32_t)fd);
	return (int)off;
}

/*
 * Compat ioctls whose i386 layout differs from x86-64's only by the
 * four-byte alignment of u64 (COMPAT_FOR_U64_ALIGNMENT): without the
 * kernel's i386 handler the call is ENOTTY, or reads its fields at the
 * 64-bit offsets. The device ones run when the device exists (the CLI's
 * --gpu, --sound, --camera), through a node made from its sysfs dev file.
 */
#define X86_O_RDWR 02
#define X86_O_CREAT 0100
#define X86_O_TRUNC 01000
#define X86_O_NONBLOCK 04000
#define ENOENT 2
#define ENOTTY 25
#define EOPNOTSUPP 95

#define IOC32(dir, type, nr, size) (((uint32_t)(dir) << 30) | ((uint32_t)(size) << 16) | ((uint32_t)(type) << 8) | (uint32_t)(nr))

struct space_resv32 {
	int16_t l_type;
	int16_t l_whence;
	int64_t l_start;
	int64_t l_len;
	int32_t l_sysid;
	uint32_t l_pid;
	int32_t l_pad[4];
} __attribute__((packed));

struct drm_mode_create_dumb32 {
	uint32_t height, width, bpp, flags, handle, pitch;
	uint64_t size;
} __attribute__((packed, aligned(4)));

struct drm_mode_fb_cmd2_32 {
	uint32_t fb_id, width, height, pixel_format, flags;
	uint32_t handles[4], pitches[4], offsets[4];
	uint64_t modifier[4];
} __attribute__((packed, aligned(4)));

/* struct snd_ctl_elem_value: the id, indirect, a 512-byte union, reserved */
struct snd_ctl_elem_value32 {
	uint32_t numid;
	int32_t iface;
	uint32_t device, subdevice;
	uint8_t name[44];
	uint32_t index;
	uint32_t indirect;
	uint8_t value[512];
	uint8_t reserved[128];
} __attribute__((packed, aligned(4)));

/* struct v4l2_event with a 64-bit time_t (128 bytes; 120 with a 32-bit one) */
struct v4l2_event32 {
	uint32_t type;
	uint8_t u[64];
	uint32_t pending, sequence;
	int64_t tv_sec, tv_nsec;
	uint32_t id;
	uint32_t reserved[8];
} __attribute__((packed, aligned(4)));

_Static_assert(sizeof(struct space_resv32) == 44, "space_resv i386 size");
_Static_assert(sizeof(struct drm_mode_create_dumb32) == 32, "drm_mode_create_dumb size");
_Static_assert(sizeof(struct drm_mode_fb_cmd2_32) == 100, "drm_mode_fb_cmd2 i386 size");
_Static_assert(sizeof(struct snd_ctl_elem_value32) == 708, "snd_ctl_elem_value i386 size");
_Static_assert(sizeof(struct v4l2_event32) == 128, "v4l2_event i386 size");

static const char sys_dir[] = "/abitest32-sys";
static const char dev_node[] = "/abitest32-dev";

/* Open the char device whose sysfs dev file is /sys/class/<cls> (sysfs at
 * sys_dir), through dev_node; -1 when there is none. */
static int32_t open_class_dev(const char *cls, uint32_t flags)
{
	char path[96], buf[32];
	size_t n = 0;
	for (const char *p = sys_dir; *p; p++)
		path[n++] = *p;
	for (const char *p = "/class/"; *p; p++)
		path[n++] = *p;
	for (const char *p = cls; *p && n + 5 < sizeof(path); p++)
		path[n++] = *p;
	for (const char *p = "/dev"; *p; p++)
		path[n++] = *p;
	path[n] = 0;
	if (read_file_buf(path, buf, sizeof(buf)) <= 0)
		return -1;
	uint32_t major = 0, minor = 0, *v = &major;
	for (const char *p = buf; *p && *p != '\n'; p++) {
		if (*p == ':')
			v = &minor;
		else
			*v = *v * 10 + (uint32_t)(*p - '0');
	}
	sc80_1(NR_unlink, (uint32_t)(uintptr_t)dev_node);
	/* old_encode_dev() suffices for these majors and minors */
	if (major > 255 || minor > 255 ||
	    sc80_3(NR_mknod, (uint32_t)(uintptr_t)dev_node, 0020600, (major << 8) | minor) != 0)
		return -1;
	int32_t fd = sc80_4(NR_openat, (uint32_t)AT_FDCWD, (uint32_t)(uintptr_t)dev_node, flags, 0);
	sc80_1(NR_unlink, (uint32_t)(uintptr_t)dev_node);
	return fd < 0 ? -1 : fd;
}

static void compat_u64_alignment_checks(void)
{
	/* FS_IOC_RESVSP_32 (fs/ioctl.c compat_ioctl_preallocate) */
	const char *fpath = "/abitest32-resvsp";
	int32_t fd = sc80_3(NR_open, (uint32_t)(uintptr_t)fpath, X86_O_RDWR | X86_O_CREAT | X86_O_TRUNC, 0600);
	struct space_resv32 sr = { .l_type = 0, .l_whence = 0, .l_start = 4096, .l_len = 4096 };
	int32_t rv = fd < 0 ? fd : sc80_3(NR_ioctl, (uint32_t)fd, IOC32(1, 'X', 40, sizeof(sr)), (uint32_t)(uintptr_t)&sr);
	check(rv == 0 || rv == -EOPNOTSUPP, "32-bit FS_IOC_RESVSP (44-byte space_resv) is translated, not ENOTTY");
	if (fd >= 0)
		sc80_1(NR_close, (uint32_t)fd);
	sc80_1(NR_unlink, (uint32_t)(uintptr_t)fpath);

	sc80_2(NR_mkdir, (uint32_t)(uintptr_t)sys_dir, 0755);
	if (sc80_5(NR_mount, (uint32_t)(uintptr_t)"sysfs", (uint32_t)(uintptr_t)sys_dir, (uint32_t)(uintptr_t)"sysfs", 0, 0) != 0) {
		writes("SKIP: 32-bit DRM, ALSA and V4L2 layouts: no sysfs\n");
		sc80_1(NR_rmdir, (uint32_t)(uintptr_t)sys_dir);
		return;
	}

	/*
	 * DRM_IOCTL_MODE_ADDFB2 (drm_ioc32.c): modifier[] at offset 68, not
	 * 72. modifier[0] = 1 in its low half without DRM_MODE_FB_MODIFIERS
	 * is EINVAL ("bad fb modifier") on any driver; read at the 64-bit
	 * offset it is 0 and the framebuffer would be made.
	 */
	fd = open_class_dev("drm/card0", X86_O_RDWR);
	if (fd < 0) {
		writes("SKIP: 32-bit DRM ADDFB2 layout: no /sys/class/drm/card0\n");
	} else {
		struct drm_mode_create_dumb32 cd = { .height = 64, .width = 64, .bpp = 32 };
		int32_t r1 = sc80_3(NR_ioctl, (uint32_t)fd, IOC32(3, 'd', 0xb2, sizeof(cd)), (uint32_t)(uintptr_t)&cd);
		struct drm_mode_fb_cmd2_32 fb = {
			.width = 64, .height = 64, .pixel_format = 0x34325258 /* XR24 */,
			.handles = { cd.handle }, .pitches = { cd.pitch },
		};
		int32_t r2 = r1 ? r1 : sc80_3(NR_ioctl, (uint32_t)fd, IOC32(3, 'd', 0xb8, sizeof(fb)), (uint32_t)(uintptr_t)&fb);
		uint32_t fb_id = fb.fb_id;
		if (r2 == 0)
			sc80_3(NR_ioctl, (uint32_t)fd, IOC32(3, 'd', 0xaf, 4), (uint32_t)(uintptr_t)&fb_id);
		check(r1 == 0 && r2 == 0 && fb_id != 0, "32-bit DRM ADDFB2 of a dumb buffer");
		fb.fb_id = 0;
		fb.modifier[0] = 1;
		int32_t r3 = r1 ? r1 : sc80_3(NR_ioctl, (uint32_t)fd, IOC32(3, 'd', 0xb8, sizeof(fb)), (uint32_t)(uintptr_t)&fb);
		if (r3 == 0) {
			fb_id = fb.fb_id;
			sc80_3(NR_ioctl, (uint32_t)fd, IOC32(3, 'd', 0xaf, 4), (uint32_t)(uintptr_t)&fb_id);
		}
		check(r1 == 0 && r3 == -EINVAL, "32-bit DRM ADDFB2 reads modifier[] at i386's offset 68");
		if (r1 == 0)
			sc80_3(NR_ioctl, (uint32_t)fd, IOC32(3, 'd', 0xb4, 4), (uint32_t)(uintptr_t)&cd.handle);
		sc80_1(NR_close, (uint32_t)fd);
	}

	/* SNDRV_CTL_IOCTL_ELEM_READ (control_compat.c): 708 bytes on i386 */
	fd = open_class_dev("sound/controlC0", X86_O_RDWR);
	if (fd < 0) {
		writes("SKIP: 32-bit ALSA ELEM_READ layout: no /sys/class/sound/controlC0\n");
	} else {
		static struct snd_ctl_elem_value32 ev;
		ev.numid = 1;
		rv = sc80_3(NR_ioctl, (uint32_t)fd, IOC32(3, 'U', 0x12, sizeof(ev)), (uint32_t)(uintptr_t)&ev);
		check(rv == 0 || rv == -ENOENT, "32-bit ALSA ELEM_READ (708-byte elem_value) is translated, not ENOTTY");
		sc80_1(NR_close, (uint32_t)fd);
	}

	/* VIDIOC_DQEVENT (v4l2-compat-ioctl32.c), 64-bit time: 128 bytes on i386 */
	fd = open_class_dev("video4linux/video0", X86_O_RDWR | X86_O_NONBLOCK);
	if (fd < 0) {
		writes("SKIP: 32-bit V4L2 DQEVENT layout: no /sys/class/video4linux/video0\n");
	} else {
		/* the 32-bit time_t form (120 bytes) has its own handler: the reference */
		static struct v4l2_event32 evt;
		int32_t r32 = sc80_3(NR_ioctl, (uint32_t)fd, IOC32(2, 'V', 89, 120), (uint32_t)(uintptr_t)&evt);
		if (r32 == -ENOTTY) {
			writes("SKIP: 32-bit V4L2 DQEVENT layout: the device has no events\n");
		} else {
			rv = sc80_3(NR_ioctl, (uint32_t)fd, IOC32(2, 'V', 89, sizeof(evt)), (uint32_t)(uintptr_t)&evt);
			check(rv == r32, "32-bit V4L2 DQEVENT with a 64-bit time_t (128-byte event) is handled as the 32-bit one");
		}
		sc80_1(NR_close, (uint32_t)fd);
	}

	sc80_2(NR_umount2, (uint32_t)(uintptr_t)sys_dir, 0);
	sc80_1(NR_rmdir, (uint32_t)(uintptr_t)sys_dir);
}

static volatile int legacy_sig_fired = 0;
static void legacy_handler(int sig)
{
	(void)sig;
	legacy_sig_fired++;
}

static volatile int rt_sig_fired = 0;
static volatile uint32_t rt_sig_ymm0_lo = 0;
static void rt_handler_ymm(int sig, struct siginfo32 *info, void *uctx)
{
	(void)sig;
	(void)info;
	(void)uctx;
	uint32_t lo = 0;
	__asm__ volatile(
		"vpcmpeqd %%ymm0, %%ymm0, %%ymm0\n\t"
		"vmovd %%xmm0, %0\n\t"
		: "=r"(lo)
		:
		: "ymm0"
	);
	rt_sig_ymm0_lo = lo;
	rt_sig_fired++;
}

static volatile int restart32_fired = 0;
static void restart32_handler(int sig)
{
	(void)sig;
	restart32_fired++;
}

static volatile int trap32_sig = 0;
static volatile uint32_t trap32_resume_eip = 0;
static void trap32_handler(int sig, struct siginfo32 *info, void *uctx)
{
	(void)info;
	uint32_t *mctx = (uint32_t *)((char *)uctx + 20);
	trap32_sig = sig;
	if (trap32_resume_eip)
		mctx[14] = trap32_resume_eip;
}

/*
 * Full x87 tag words (FSAVE's, the legacy signal frame's and PTRACE_GETFPREGS')
 * are classified from the registers' contents: after FLDENV with tags that do
 * not match them, and after an MMX instruction (which marks every register
 * valid), they still read 0 valid, 1 zero, 2 special, 3 empty. The stack
 * holds +inf (physical register 0, special), 0.0 and 1.0 alternately below it.
 * Mode 0 loads tags 0x0030 (register 2 empty, the rest "valid") with FLDENV,
 * mode 1 runs MOVD from MM2. Then it makes syscall nr(a1, a2) and resets the
 * FPU.
 */
static const uint64_t x87_inf_bits = 0x7ff0000000000000ULL;
#define X87_TAGS_FLDENV 0x4476
#define X87_TAGS_MMX 0x4446

static void x87_mixed_tags_then(uint32_t mode, uint32_t nr, uint32_t a1, uint32_t a2)
{
	uint32_t env[7];
	__asm__ volatile(
		"fninit\n\t"
		"fldz\n\tfld1\n\tfldz\n\tfld1\n\tfldz\n\tfld1\n\tfldz\n\t"
		"fldl (%%esi)\n\t"
		"testl %%edx, %%edx\n\t"
		"jnz 1f\n\t"
		"fnstenv (%%edi)\n\t"
		"movw $0x0030, 8(%%edi)\n\t"
		"fldenv (%%edi)\n\t"
		"jmp 2f\n"
		"1:\tmovd %%mm2, %%edx\n"
		"2:\tint $0x80\n\t"
		"emms\n\t"
		"fninit\n\t"
		: "+a"(nr), "+d"(mode)
		: "b"(a1), "c"(a2), "S"(&x87_inf_bits), "D"(env)
		: "memory");
}

static volatile uint32_t x87_sig_tag = 0;
static void x87_tag_handler(int sig, struct siginfo32 *info, void *uctx)
{
	(void)sig;
	(void)info;
	uint32_t *mctx = (uint32_t *)((char *)uctx + 20);
	uint32_t *fp = (uint32_t *)(uintptr_t)mctx[19];
	x87_sig_tag = fp ? fp[2] & 0xffff : 0xdead;
}

static void x87_tag_word_checks(void)
{
	int32_t self = sc80_0(NR_getpid);
	struct k_sigaction32 sa = { (uint32_t)(uintptr_t)x87_tag_handler, SA_SIGINFO, 0, 0 };
	sc80_4(NR_rt_sigaction, SIGUSR1, (uint32_t)(uintptr_t)&sa, 0, 8);
	x87_sig_tag = 0;
	x87_mixed_tags_then(0, NR_kill, (uint32_t)self, SIGUSR1);
	check(x87_sig_tag == X87_TAGS_FLDENV, "32-bit signal frame's x87 tag word after FLDENV is classified");
	x87_sig_tag = 0;
	x87_mixed_tags_then(1, NR_kill, (uint32_t)self, SIGUSR1);
	check(x87_sig_tag == X87_TAGS_MMX, "32-bit signal frame's x87 tag word after MMX is classified");

	for (uint32_t mode = 0; mode < 2; mode++) {
		int32_t pid = sc80_0(NR_fork);
		if (pid == 0) {
			if (sc80_4(NR_ptrace, 0, 0, 0, 0))	/* PTRACE_TRACEME */
				sc80_1(NR_exit_group, 2);
			x87_mixed_tags_then(mode, NR_kill, (uint32_t)sc80_0(NR_getpid), SIGSTOP);
			sc80_1(NR_exit_group, 0);
		}
		uint32_t fp[27];
		int st = -1, ok = 0;
		fp[2] = 0;
		if (pid > 0 && sc80_4(NR_wait4, (uint32_t)pid, (uint32_t)(uintptr_t)&st, 0, 0) == pid &&
		    (st & 0xffff) == ((SIGSTOP << 8) | 0x7f)) {
			ok = sc80_4(NR_ptrace, 14, (uint32_t)pid, 0, (uint32_t)(uintptr_t)fp) == 0;	/* GETFPREGS */
			sc80_4(NR_ptrace, 7, (uint32_t)pid, 0, 0);	/* PTRACE_CONT */
		}
		if (pid > 0)
			sc80_4(NR_wait4, (uint32_t)pid, (uint32_t)(uintptr_t)&st, 0, 0);
		check(ok && (fp[2] & 0xffff) == (mode ? X87_TAGS_MMX : X87_TAGS_FLDENV),
		      mode ? "PTRACE_GETFPREGS x87 tag word after MMX is classified" :
			     "PTRACE_GETFPREGS x87 tag word after FLDENV is classified");
	}
}

static volatile uint32_t th32_ctid = 1;
static volatile uint32_t th32_gs0 = 0;

__attribute__((used)) static void child32_fn(void)
{
	uint32_t v = 0;
	__asm__ volatile("movl %%gs:0, %0" : "=r"(v));
	th32_gs0 = v;
	sc80_1(NR_exit, 0);
}

static int32_t clone32_tls(uint32_t stack_top, struct user_desc32 *tls, uint32_t *ctid_ptr)
{
	int32_t ret;
	uint32_t ptid = 0;
	uint32_t flags = CLONE_VM | CLONE_FS | CLONE_FILES | CLONE_SIGHAND |
			 CLONE_THREAD | CLONE_SETTLS | CLONE_PARENT_SETTID |
			 CLONE_CHILD_CLEARTID;
	__asm__ volatile(
		"int $0x80\n\t"
		"testl %%eax, %%eax\n\t"
		"jnz 1f\n\t"
		"xorl %%ebp, %%ebp\n\t"
		"call child32_fn\n\t"
		"1:\n\t"
		: "=a"(ret)
		: "a"(NR_clone), "b"(flags), "c"(stack_top), "d"(&ptid), "S"(tls), "D"(ctid_ptr)
		: "memory"
	);
	return ret;
}

__attribute__((used)) void abitest32_main(uint32_t *sp, uint32_t init_flags, uint32_t init_esp_mod16, uint32_t init_regs_or)
{
	uint32_t argc = sp[0];
	char **argv = (char **)&sp[1];
	char **envp = argv + argc + 1;
	uint32_t *auxv = (uint32_t *)envp;
	while (*auxv)
		auxv++;
	auxv++;

	(void)init_regs_or;
	writes("abitest32 i386 starting\n");
	if (sc80_0(NR_getpid) == 1) {
		sc80_2(NR_mkdir, (uint32_t)(uintptr_t)"/proc", 0755);
		uint32_t margs[5] = { (uint32_t)(uintptr_t)"proc", (uint32_t)(uintptr_t)"/proc", (uint32_t)(uintptr_t)"proc", 0, 0 };
		int32_t mret;
		__asm__ volatile(
			"pushl %%ebp\n\t"
			"pushl %%ebx\n\t"
			"pushl %%esi\n\t"
			"pushl %%edi\n\t"
			"movl 0(%1), %%ebx\n\t"
			"movl 4(%1), %%ecx\n\t"
			"movl 8(%1), %%edx\n\t"
			"movl 12(%1), %%esi\n\t"
			"movl 16(%1), %%edi\n\t"
			"movl $21, %%eax\n\t"
			"int $0x80\n\t"
			"popl %%edi\n\t"
			"popl %%esi\n\t"
			"popl %%ebx\n\t"
			"popl %%ebp\n\t"
			: "=&a"(mret)
			: "a"(margs)
			: "ecx", "edx", "memory"
		);
		(void)mret;
	}
	check(sizeof(void *) == 4, "32-bit pointer size == 4");
	check(init_esp_mod16 == 0, "entry ESP % 16 == 0");
	check((init_flags & 0x202) == 0x202, "entry EFLAGS IF+bit1");

	uint32_t at_sysinfo = 0, at_vdso = 0, at_platform = 0;
	for (uint32_t *a = auxv; a[0] != 0; a += 2) {
		if (a[0] == 32) at_sysinfo = a[1];
		if (a[0] == 33) at_vdso = a[1];
		if (a[0] == 15) at_platform = a[1];
	}
	vsyscall_entry = at_sysinfo;
	check(at_sysinfo != 0, "AT_SYSINFO (__kernel_vsyscall) present");
	check(at_vdso != 0 && at_vdso < 0xffffe000U, "AT_SYSINFO_EHDR < 4GiB");
	check(at_platform != 0 && streq((const char *)(uintptr_t)at_platform, "i686"), "AT_PLATFORM == i686");

	/* As on x86-64 Linux: x86_64, and i686 only under PER_LINUX32 (linux32). */
	struct utsname32 uts;
	check(sc80_1(NR_uname, (uint32_t)(uintptr_t)&uts) == 0 && streq(uts.machine, "x86_64"), "32-bit uname -m == x86_64");
	char olduts[5][65];
	check(sc80_1(NR_olduname, (uint32_t)(uintptr_t)olduts) == 0 && streq(olduts[4], "x86_64"), "32-bit olduname machine == x86_64");
	long pers = sc80_1(NR_personality, 0xffffffffU);
	check(pers >= 0 && sc80_1(NR_personality, PER_LINUX32) >= 0 &&
	      sc80_1(NR_uname, (uint32_t)(uintptr_t)&uts) == 0 && streq(uts.machine, "i686") &&
	      sc80_1(NR_olduname, (uint32_t)(uintptr_t)olduts) == 0 && streq(olduts[4], "i686") &&
	      sc80_1(NR_personality, (uint32_t)pers) >= 0,
	      "32-bit uname and olduname machine == i686 under PER_LINUX32");
	uint32_t fsbase = 0;
	check(sc80_2(NR_arch_prctl, 0x1003 /* ARCH_GET_FS */, (uint32_t)(uintptr_t)&fsbase) == -EINVAL,
	      "32-bit arch_prctl(ARCH_GET_FS) == -EINVAL");

	uint32_t cur_brk = (uint32_t)sc80_1(NR_brk, 0);
	uint32_t sp_val = (uint32_t)(uintptr_t)sp;
	check(cur_brk > 0 && cur_brk < 0xffffe000U, "brk < 4GiB");
	check(sp_val < 0xffffe000U, "stack < 4GiB");

	char maps_buf[4096];
	int maps_n = read_file_buf("/proc/self/maps", maps_buf, sizeof(maps_buf));
	check(maps_n > 0 && strcontains(maps_buf, "[vdso]"), "32-bit /proc/self/maps contains [vdso]");

	struct timeval32 tv = { 0, 0 };
	check(sc_vsys_2(NR_gettimeofday, (uint32_t)(uintptr_t)&tv, 0) == 0 && tv.tv_sec >= 0, "sysenter via __kernel_vsyscall (gettimeofday)");

	int32_t m_vsys = sc_vsys_6(NR_mmap2, 0, 8192, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, (uint32_t)-1, 0);
	uint32_t u_vsys = (uint32_t)m_vsys;
	check(u_vsys >= 0x1000U && u_vsys < 0xffffe000U, "sysenter 6-arg mmap2 ([ebp]) < 4GiB");
	if (u_vsys >= 0x1000U && u_vsys < 0xffffe000U) {
		volatile uint32_t *p = (volatile uint32_t *)(uintptr_t)u_vsys;
		p[0] = 0xdeadbeefU;
		p[1024] = 0xcafebabeU;
		check(p[0] == 0xdeadbeefU && p[1024] == 0xcafebabeU, "32-bit mmap2 RW works");
		sc80_2(NR_munmap, u_vsys, 8192);
	}

	uint32_t tls_val = 0x13579bdfU;
	struct user_desc32 ud;
	ud.entry_number = (uint32_t)-1;
	ud.base_addr = (uint32_t)(uintptr_t)&tls_val;
	ud.limit = 0xfffffU;
	ud.flags = 0x51U;
	check(sc80_1(NR_set_thread_area, (uint32_t)(uintptr_t)&ud) == 0 && ud.entry_number >= 12 && ud.entry_number <= 14,
	      "set_thread_area assigns GDT slot 12..14");
	struct user_desc32 ud_get = { ud.entry_number, 0, 0, 0 };
	check(sc80_1(NR_get_thread_area, (uint32_t)(uintptr_t)&ud_get) == 0 && ud_get.base_addr == ud.base_addr,
	      "get_thread_area reads GDT base");
	uint16_t gs_sel = (uint16_t)((ud.entry_number << 3) | 3);
	uint32_t read_gs0 = 0;
	__asm__ volatile(
		"movw %1, %%gs\n\t"
		"movl %%gs:0, %0\n\t"
		: "=r"(read_gs0)
		: "r"(gs_sel)
		: "memory"
	);
	check(read_gs0 == tls_val, "GDT %gs:0 reads TLS slot");

	uint32_t st_map = (uint32_t)sc_vsys_6(NR_mmap2, 0, 65536, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, (uint32_t)-1, 0);
	static uint32_t child_tls32_val = 0x88776655U;
	/* clone's user_desc names a TLS slot (-1 is EINVAL, as on x86). */
	struct user_desc32 child_ud = { ud.entry_number, (uint32_t)(uintptr_t)&child_tls32_val, 0xfffffU, 0x51U };
	th32_ctid = 1;
	th32_gs0 = 0;
	int32_t tid = clone32_tls(st_map + 65536, &child_ud, (uint32_t *)&th32_ctid);
	check(tid > 0, "32-bit clone(CLONE_SETTLS | CLONE_CHILD_CLEARTID)");
	for (int i = 0; i < 1000000 && __atomic_load_n(&th32_ctid, __ATOMIC_ACQUIRE) != 0; i++)
		sc80_0(NR_sched_yield);
	check(__atomic_load_n(&th32_ctid, __ATOMIC_ACQUIRE) == 0, "32-bit CLONE_CHILD_CLEARTID cleared");
	check(th32_gs0 == child_tls32_val, "32-bit clone child %gs:0 TLS matches");
	if (st_map)
		sc80_2(NR_munmap, st_map, 65536);

	struct old_sigaction32 osa;
	osa.sa_handler = (uint32_t)(uintptr_t)legacy_handler;
	osa.sa_mask = 0;
	osa.sa_flags = 0;
	osa.sa_restorer = 0;
	legacy_sig_fired = 0;
	int32_t mypid = sc80_0(NR_getpid);
	check(sc80_3(NR_sigaction, SIGUSR1, (uint32_t)(uintptr_t)&osa, 0) == 0, "32-bit legacy sigaction");
	sc80_2(NR_kill, (uint32_t)mypid, SIGUSR1);
	check(legacy_sig_fired == 1, "32-bit legacy sigreturn (119) delivered & returned");

	struct k_sigaction32 rtsa;
	rtsa.handler = (uint32_t)(uintptr_t)rt_handler_ymm;
	rtsa.flags = SA_SIGINFO;
	rtsa.restorer = 0;
	rtsa.mask = 0;
	check(sc80_4(NR_rt_sigaction, SIGUSR1, (uint32_t)(uintptr_t)&rtsa, 0, 8) == 0, "32-bit rt_sigaction");

	uint32_t ymm_in[8] = { 1, 2, 3, 4, 5, 6, 7, 8 };
	uint32_t ymm_out[8] = { 0 };
	rt_sig_fired = 0;
	rt_sig_ymm0_lo = 0;
	__asm__ volatile(
		"vmovdqu %1, %%ymm0\n\t"
		"int $0x80\n\t"
		"vmovdqu %%ymm0, %0\n\t"
		: "=m"(ymm_out)
		: "m"(ymm_in), "a"(NR_kill), "b"(mypid), "c"(SIGUSR1)
		: "ymm0", "memory"
	);
	int ymm_eq = (rt_sig_fired == 1 && rt_sig_ymm0_lo == ~0U);
	for (int i = 0; i < 8; i++)
		if (ymm_out[i] != ymm_in[i])
			ymm_eq = 0;
	check(ymm_eq, "32-bit rt_sigreturn (173) preserves 256-bit YMM");

	struct k_sigaction32 rsa;
	rsa.handler = (uint32_t)(uintptr_t)restart32_handler;
	rsa.flags = SA_RESTART;
	rsa.restorer = 0;
	rsa.mask = 0;
	sc80_4(NR_rt_sigaction, SIGALRM, (uint32_t)(uintptr_t)&rsa, 0, 8);

	int32_t pfds[2] = { -1, -1 };
	sc80_1(NR_pipe, (uint32_t)(uintptr_t)pfds);
	int32_t cpid = sc80_0(NR_fork);
	if (cpid == 0) {
		struct timespec32 dt = { 0, 20000000 };
		sc80_1(NR_close, (uint32_t)pfds[0]);
		sc80_2(NR_nanosleep, (uint32_t)(uintptr_t)&dt, 0);
		sc80_2(NR_kill, (uint32_t)mypid, SIGALRM);
		sc80_2(NR_nanosleep, (uint32_t)(uintptr_t)&dt, 0);
		char b = 'A';
		sc80_3(NR_write, (uint32_t)pfds[1], (uint32_t)(uintptr_t)&b, 1);
		sc80_1(NR_close, (uint32_t)pfds[1]);
		sc80_1(NR_exit_group, 0);
	}
	sc80_1(NR_close, (uint32_t)pfds[1]);
	restart32_fired = 0;
	char ch1 = 0;
	int32_t ns1 = sc80_3(NR_read, (uint32_t)pfds[0], (uint32_t)(uintptr_t)&ch1, 1);
	sc80_1(NR_close, (uint32_t)pfds[0]);
	int wstat = 0;
	sc80_4(NR_wait4, (uint32_t)cpid, (uint32_t)(uintptr_t)&wstat, 0, 0);
	check(ns1 == 1 && ch1 == 'A' && restart32_fired >= 1, "32-bit SA_RESTART int 0x80 pipe read");

	pfds[0] = -1;
	pfds[1] = -1;
	sc80_1(NR_pipe, (uint32_t)(uintptr_t)pfds);
	cpid = sc80_0(NR_fork);
	if (cpid == 0) {
		struct timespec32 dt = { 0, 20000000 };
		sc80_1(NR_close, (uint32_t)pfds[0]);
		sc80_2(NR_nanosleep, (uint32_t)(uintptr_t)&dt, 0);
		sc80_2(NR_kill, (uint32_t)mypid, SIGALRM);
		sc80_2(NR_nanosleep, (uint32_t)(uintptr_t)&dt, 0);
		char b = 'B';
		sc80_3(NR_write, (uint32_t)pfds[1], (uint32_t)(uintptr_t)&b, 1);
		sc80_1(NR_close, (uint32_t)pfds[1]);
		sc80_1(NR_exit_group, 0);
	}
	sc80_1(NR_close, (uint32_t)pfds[1]);
	restart32_fired = 0;
	char ch2 = 0;
	int32_t ns2 = sc_vsys_6(NR_read, (uint32_t)pfds[0], (uint32_t)(uintptr_t)&ch2, 1, 0, 0, 0);
	sc80_1(NR_close, (uint32_t)pfds[0]);
	sc80_4(NR_wait4, (uint32_t)cpid, (uint32_t)(uintptr_t)&wstat, 0, 0);
	check(ns2 == 1 && ch2 == 'B' && restart32_fired >= 1, "32-bit SA_RESTART sysenter pipe read");

	struct k_sigaction32 tsa;
	tsa.handler = (uint32_t)(uintptr_t)trap32_handler;
	tsa.flags = SA_SIGINFO;
	tsa.restorer = 0;
	tsa.mask = 0;
	sc80_4(NR_rt_sigaction, SIGFPE, (uint32_t)(uintptr_t)&tsa, 0, 8);
	sc80_4(NR_rt_sigaction, SIGILL, (uint32_t)(uintptr_t)&tsa, 0, 8);
	sc80_4(NR_rt_sigaction, SIGTRAP, (uint32_t)(uintptr_t)&tsa, 0, 8);

	trap32_sig = 0;
	__asm__ volatile(
		"movl $1f, %0\n\t"
		"xorl %%edx, %%edx\n\t"
		"movl $1, %%eax\n\t"
		"xorl %%ecx, %%ecx\n\t"
		"idivl %%ecx\n\t"
		"1:\n\t"
		: "=m"(trap32_resume_eip)
		:
		: "eax", "ecx", "edx", "memory"
	);
	check(trap32_sig == SIGFPE, "32-bit #DE SIGFPE");

	trap32_sig = 0;
	__asm__ volatile(
		"movl $1f, %0\n\t"
		"ud2\n\t"
		"1:\n\t"
		: "=m"(trap32_resume_eip)
		:
		: "memory"
	);
	check(trap32_sig == SIGILL, "32-bit #UD SIGILL");

	trap32_sig = 0;
	trap32_resume_eip = 0;
	__asm__ volatile("int3" ::: "memory");
	check(trap32_sig == SIGTRAP, "32-bit #BP int3 SIGTRAP");

	/* openat2 with x86's open flags (struct open_how). */
	uint64_t how[3] = { X86_O_NOFOLLOW, 0, 0 };
	const char *self = argc > 0 ? argv[0] : "/usr/bin/abitest32";
	sc80_1(NR_unlink, (uint32_t)(uintptr_t)"/abitest32-lnk");
	int32_t lnk = sc80_2(NR_symlink, (uint32_t)(uintptr_t)self, (uint32_t)(uintptr_t)"/abitest32-lnk");
	int32_t o2 = sc80_4(NR_openat2, (uint32_t)AT_FDCWD, (uint32_t)(uintptr_t)"/abitest32-lnk", (uint32_t)(uintptr_t)how, sizeof(how));
	check(lnk == 0 && o2 == -ELOOP, "32-bit openat2(O_NOFOLLOW) on a symlink: ELOOP");
	if (o2 >= 0)
		sc80_1(NR_close, (uint32_t)o2);
	sc80_1(NR_unlink, (uint32_t)(uintptr_t)"/abitest32-lnk");
	how[0] = X86_O_DIRECTORY;
	o2 = sc80_4(NR_openat2, (uint32_t)AT_FDCWD, (uint32_t)(uintptr_t)self, (uint32_t)(uintptr_t)how, sizeof(how));
	check(o2 == -ENOTDIR, "32-bit openat2(O_DIRECTORY) on a file: ENOTDIR");
	if (o2 >= 0)
		sc80_1(NR_close, (uint32_t)o2);

	compat_u64_alignment_checks();

	/*
	 * SYSCALL from the 64-bit code segment is an x86-64 syscall: a filter
	 * that allows only i386 kills it (exit 77 would mean it passed).
	 */
	int32_t fj = sc80_0(NR_fork);
	if (fj == 0) {
		struct { uint16_t code; uint8_t jt, jf; uint32_t k; } f[4] = {
			{ 0x20, 0, 0, 4 },	/* ld [arch] */
			{ 0x15, 0, 1, AUDIT_ARCH_I386 },	/* jeq */
			{ 0x06, 0, 0, SECCOMP_RET_ALLOW },
			{ 0x06, 0, 0, SECCOMP_RET_KILL_PROCESS },
		};
		struct { uint16_t len; uint32_t filter; } prog = { 4, (uint32_t)(uintptr_t)f };
		int32_t nnp;
		__asm__ volatile("int $0x80" : "=a"(nnp)
				 : "a"(NR_prctl), "b"(PR_SET_NO_NEW_PRIVS), "c"(1), "d"(0), "S"(0), "D"(0) : "memory");
		if (nnp || sc80_3(NR_seccomp, SECCOMP_SET_MODE_FILTER, 0, (uint32_t)(uintptr_t)&prog))
			sc80_1(NR_exit_group, 2);
		__asm__ volatile(
			"ljmp $0x33, $1f\n"
			".code64\n"
			"1: movl $39, %%eax\n\t"	/* x86-64 getpid */
			"syscall\n\t"
			"movl $77, %%edi\n\t"
			"movl $231, %%eax\n\t"	/* x86-64 exit_group(77) */
			"syscall\n\t"
			"hlt\n"
			".code32\n" ::: "eax", "ecx", "edx", "edi", "memory");
		sc80_1(NR_exit_group, 3);
	}
	int fjst = -1;
	sc80_4(NR_wait4, (uint32_t)fj, (uint32_t)(uintptr_t)&fjst, 0, 0);
	check(fj > 0 && (fjst & 0x7f) == SIGSYS, "32-bit task's SYSCALL in 64-bit code is seccomp's x86-64");

	x87_tag_word_checks();

	long p64 = sc80_0(NR_fork);
	int rc64 = -1;
	if (p64 == 0) {
		const char *argv64[3] = { "/usr/bin/abitest-x86_64", "--check-clean-regs", NULL };
		const char *envp64[2] = { "PATH=/usr/bin:/bin", NULL };
		sc80_3(NR_execve, (uint32_t)(uintptr_t)"/usr/bin/abitest-x86_64",
		       (uint32_t)(uintptr_t)argv64, (uint32_t)(uintptr_t)envp64);
		sc80_1(NR_exit_group, 127);
	}
	int st64 = -1;
	if (sc80_4(NR_wait4, (uint32_t)p64, (uint32_t)(uintptr_t)&st64, 0, 0) == p64 && (st64 & 0x7f) == 0)
		rc64 = (st64 >> 8) & 0xff;
	check(rc64 == 0, "32-bit -> 64-bit cross-mode execve (/usr/bin/abitest-x86_64)");

	writes("abitest32 i386: ");
	write_hex32((uint32_t)failures);
	writes(" failure(s)\n");
	sc80_1(NR_exit_group, failures ? 1 : 0);
}

__attribute__((naked)) void _start(void)
{
	__asm__ volatile(
		"movl %%ebx, %%ecx\n\t"
		"orl %%esi, %%ecx\n\t"
		"orl %%edi, %%ecx\n\t"
		"orl %%ebp, %%ecx\n\t"
		"orl %%eax, %%ecx\n\t"
		"orl %%edx, %%ecx\n\t"
		"pushfl\n\t"
		"popl %%edx\n\t"
		"movl %%esp, %%eax\n\t"
		"movl %%eax, %%esi\n\t"
		"andl $15, %%esi\n\t"
		"andl $-16, %%esp\n\t"
		"pushl %%ecx\n\t"
		"pushl %%esi\n\t"
		"pushl %%edx\n\t"
		"pushl %%eax\n\t"
		"call abitest32_main\n\t"
		"movl $1, %%ebx\n\t"
		"movl $252, %%eax\n\t"
		"int $0x80\n\t"
		::: "memory"
	);
}

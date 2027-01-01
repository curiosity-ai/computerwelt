// SPDX-License-Identifier: MIT
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
// One guest WASI program, in its own worker (the program side of
// wasi-exec.ts). The owner (serveWasiPrograms(), where vm.vsock's VsockHost
// runs) compiles the module once and gives each running program a worker
// of its own (spawned by js/node/wasi.ts, js/web/wasi.ts); the worker's
// entry calls serveWasiProgram() with its port. A "start" message brings
// the compiled module, argv, the environment and the preopened
// directories; the worker instantiates the module with a
// wasi_snapshot_preview1 and calls `_start`. A module importing preview 0
// (`wasi_unstable`, older toolchains) gets the same calls, adapted where
// preview 0 differs (WASI0 below). Sockets are kwwasi's descriptors like
// files: sock_accept, sock_recv, sock_send and sock_shutdown go to it too.
//
// wasi-threads (a module importing wasi.thread-spawn and a shared
// env.memory, exporting wasi_thread_start): every thread is a worker of its
// own, the main one and each that thread-spawn started, all instantiating
// the same module on the owner's shared memory, each with a channel and a
// kwwasi connection of its own (wasi-exec.ts, Program; kwwasi.c, Threads).
// thread-spawn is a request (R_SPAWN) that returns the new thread's tid
// once kwwasi's pthread for it has connected; the spawning thread says that
// it has the tid ("spawned"), and the owner then starts the new thread's
// worker, whose "start" brings `thread`, and it calls
// `wasi_thread_start(tid, arg)`. A thread that returns sends "done", as does
// any that leaves by the POSIX module's thread_exit, the main one too;
// proc_exit or a trap in any thread sends "exit", which ends the program.
// Threads need the shared path (the owner refuses them on the other).
//
// A module importing the POSIX module (POSIX_MODULE) also gets what POSIX has
// and preview 1 lacks, a method here for each section of its header
// (POSIX_SECTIONS: #processCalls(), #fileCalls(), #descriptorCalls(),
// #terminalCalls(), #threadCalls(), #ipcCalls() and #socketCalls()), one
// importing the Linux module (LINUX_MODULE) the guest's system calls
// (#linuxCalls(); kwwasi.c's top for both), and one importing a module of the embedder's
// (WasiExecOptions.imports) what that ES module, imported here, makes.
//
// WASI imports are synchronous. Those answered here (args, environ,
// clocks, random_get, preopens, proc_exit) are plain functions. The
// realtime and monotonic clocks are the guest's: START brings kwwasi's
// readings, kept as offsets from the host's clock (ProgramClock), so a
// clock call is no request. The CPU-time clocks are this worker's thread's
// CPU time where the engine tells it (Node), else the time since the
// program or thread started; a threaded program's process clock adds the
// other threads', which the owner samples (H_CPU). Those that
// kwwasi does in the guest (files, poll_oneoff on descriptors) are one
// round trip each: the request frame (kwwasi.c's protocol, built here) goes
// to the owner, which writes it to the vsock connection, reads kwwasi's
// REPLY frame and hands its body back. Two ways:
// - Shared (the "start" message brings a `channel`; the owner's choice,
//   where SharedArrayBuffer can be used: Node, isolated pages): the frame
//   is written into the channel (CH_*), and the import spins briefly, then
//   sleeps in Atomics.wait until the owner has written the reply there. The
//   imports are plain functions and `_start` runs to its end inside the
//   "start" message's handler; no JSPI, no message per request.
// - Messages (the fallback, no cross-origin isolation needed): the imports
//   are JSPI Suspending imports, `_start` is called through
//   WebAssembly.promising, the frame goes as a "request" message and the
//   body comes back as "reply".
// One body of code serves both: #call() returns a Reply or a promise of
// one, and then() continues either way.
//
// A program never waits for anything but its own replies: a computation
// runs on this thread without holding up the kernel or the owner, and the
// owner ends it with terminate() wherever it is (kwwasi gone, the machine
// stopped). proc_exit, a return from `_start`, a trap and a failed
// instantiation end with an "exit" message; the stack has unwound and the
// instance is garbage then, so the owner may keep the worker for its next
// program (wasi-exec.ts, WorkerPool).
//
// fork (POSIX_MODULE's; posix.h says which programs it is for): nobody but
// the program can copy its stack, so its entry is called in a loop (run()).
// The import has Asyncify unwind the stack into the program's memory; the
// entry returns; the memory and the globals are copied, kwwasi forks itself
// (R_FORK), the copy goes to the owner ("forked"), which has a worker run it for
// kwwasi's child, and the same entry is called again, which rewinds to the
// call. The child's worker does the same with its copy (start's `fork`). No
// frame of the program is there while anything waits, so it works with JSPI too.
// Universal: no node: imports, no DOM.

/** @internal kwwasi.c's protocol version and the frames the owner handles. */
export const WASI_PROTOCOL_VERSION = 12;
export const OP_START = 1;
export const OP_REPLY = 2;
export const OP_EXIT = 3;
export const OP_MODULE = 4;
export const OP_DATA = 5;
export const OP_END = 6;
export const OP_THREAD = 7;
export const OP_EXTEND = 8;
/** @internal OP_EXTEND's flag: WASI's paths are from "/", without a guess. */
export const EXTEND_PATHS = 1;
export const EV_SIGNAL = 9;
/** @internal ... and one that another thread than this connection's hears of. */
export const EV_NOTED = 11;
export const OP_FORKED = 10;
/** @internal The token in MODULE and THREAD frames (kwwasi.c TOKEN). */
export const WASI_TOKEN_BYTES = 16;
const R_READ = 16;
const R_PREAD = 17;
const R_WRITE = 18;
const R_PWRITE = 19;
const R_SEEK = 20;
const R_CLOSE = 21;
const R_FSTAT = 22;
const R_FDSTAT = 23;
const R_SETFL = 24;
const R_OPENAT = 25;
const R_STATAT = 26;
const R_READDIR = 27;
const R_MKDIRAT = 28;
const R_UNLINKAT = 29;
const R_RENAMEAT = 30;
const R_READLINKAT = 31;
const R_SYMLINKAT = 32;
const R_FTRUNCATE = 33;
const R_FSYNC = 34;
const R_UTIMENS = 35;
const R_LINKAT = 36;
const R_POLL = 37;
const R_RENUMBER = 38;
const R_ACCEPT = 39;
const R_RECV = 40;
const R_SEND = 41;
const R_SHUTDOWN = 42;
const R_SPAWN = 43;
const R_ALLOCATE = 44;
const R_SYSCALL = 45;
const R_SPAWN_PROC = 46;
const R_SIGACTION = 47;
const R_SIGTAKE = 48;
const R_SIGFD = 49;
const R_HAS_SYSCALL = 50;
/** @internal Answered only when it failed: the owner takes the connection's end as its success. */
export const R_EXEC = 51;
const R_SETIDS = 52;
const R_SIGMASK = 53;
const R_START_SIGNALS = 54;
const R_SIGQUEUE = 55;
const R_SIGWAIT = 56;
const R_RLIMIT = 57;
const R_WAIT = 58;
const R_OPEN = 59;
const R_FDFLAGS = 60;
const R_LIMIT = 61;
const R_THREAD_KILL = 64;
const R_THREAD_INTERRUPT = 65;
const R_THREAD_WAIT = 66;
const R_THREAD_WAKE = 67;
const R_THREAD_CPU = 68;
const R_THREAD_SCHED = 69;
const R_THREAD_END = 70;
const R_IPC_LIMIT = 80;
const R_MQ_OPEN = 81;
const R_IPC_UNLINK = 82;
const R_MQ_SEND = 83;
const R_MQ_RECEIVE = 84;
const R_MQ_ATTR = 85;
const R_MQ_NOTIFY = 86;
const R_SEM_OPEN = 87;
const R_SEM = 88;
const R_SEM_WAIT = 89;
const R_IPC_GET = 90;
const R_MSGSND = 91;
const R_MSGRCV = 92;
const R_IPC_CTL = 93;
const R_SEMOP = 94;
const R_SEMVAL = 95;
const R_SOCK_ADDR = 96;
const R_SOCK_ACCEPT = 97;
const R_SOCK_SEND = 98;
const R_SOCK_RECV = 99;
const R_SOCK_MARK = 100;
const R_SOCK_BACKLOG = 101;
const R_INTERFACES = 102;
const R_SIGACCEPT = 112;
const R_TIMER_CREATE = 113;
const R_TIMER_DELETE = 114;
const R_TIMER_SET = 115;
const R_TIMER_GET = 116;
const R_TIMER_OVERRUN = 117;
const R_CPU = 118;
const R_CLOCK_SET = 119;
const R_POLL_WALL = 120;
const R_SIGHEARD = 121;
const R_FORK = 126;
const R_PPOLL = 128;
const R_LISTENERS = 129;
const R_READ_ON = 130, R_WRITE_ON = 131;

/** @internal The import modules a program may use: WASI preview 1, and preview 0 (adapted). */
export const WASI_MODULES = ["wasi_snapshot_preview1", "wasi_unstable"];
/**
 * @internal wasi-threads: a module imports this function and a shared
 * memory (WASI_MEMORY), and exports `wasi_thread_start(tid, start_arg)`.
 */
export const WASI_THREAD_SPAWN = { module: "wasi", name: "thread-spawn" } as const;
export const WASI_MEMORY = { module: "env", name: "memory" } as const;
/**
 * @internal The POSIX module: what POSIX has and WASI preview 1 lacks, with
 * WASI's conventions (its errnos, results through pointers) and nothing of
 * Linux's, so that another runtime could have it too. The specification is
 * test/wasi/posix.h.
 */
export const POSIX_MODULE = "posix_v0";
/**
 * @internal The Linux module: system calls of the guest, with arm64 Linux's
 * numbers, structs and negative errnos (#linuxCalls(); the C declarations are
 * test/wasi/linux.h). Not `unkernel`, the module of the kernel's own host
 * imports.
 */
export const LINUX_MODULE = "linux_v0";
/** One section of the POSIX module's header, and what of it is here. */
interface PosixSection {
	/** The functions (their import names). */
	functions: readonly string[];
	/**
	 * What `has` says 1 to beside them: every constant of the section that this
	 * host takes or gives, and those of its properties of a host (with a dot)
	 * that are this one's.
	 */
	names: string;
}
/**
 * @internal The POSIX module by the sections of its header.
 * test/wasi-binfmt.ts compares both lists with the header, and has the list
 * of what is in neither yet.
 */
export const POSIX_SECTIONS: Record<"processes" | "files" | "descriptors" | "terminals" | "threads" | "ipc" | "sockets", PosixSection> = {
	processes: {
		functions: [
			"limit", "uname", "start_info", "start_cwd", "start_exe", "getppid", "chdir", "fchdir", "getcwd", "getids", "setuid", "setgid", "setresuid",
			"setresgid", "getgroups", "setgroups", "setsid", "setpgid", "getpgid", "getsid", "spawn", "exec", "fork", "wait", "sigaction", "sigmask", "kill", "sigqueue",
			"sigtake", "sigwait", "sigfd", "alarm", "getrusage", "getrlimit", "setrlimit", "getpriority", "setpriority",
			"sigpending", "sigaccept", "sigword", "timer_create", "timer_delete", "timer_settime", "timer_gettime", "timer_getoverrun", "clock_settime",
			"cputime", "getscheduler", "setscheduler",
		],
		names: "exec.isolated PP_LIMIT_PATH PP_LIMIT_ARGS PP_LIMIT_GROUPS PP_LIMIT_SIGRTMIN PP_LIMIT_SIGRTMAX PP_LIMIT_SIGQUEUE PP_LIMIT_PROCESSES PP_LIMIT_PROCESSORS " +
			"PP_LIMIT_MEMORY PP_KEEP PP_SPAWN_SEARCH PP_SPAWN_SETSID PP_SPAWN_SETPGROUP PP_SPAWN_SETUID PP_SPAWN_SETGID PP_SPAWN_SETGROUPS PP_SPAWN_SEARCH_ENV " +
			"PP_SPAWN_SETUMASK PP_SPAWN_SETCTTY PP_SPAWN_FOREGROUND PP_DUP2 PP_CLOSE PP_OPEN PP_BLOCKING PP_CHDIR PP_FCHDIR PP_FORK_SHARED PP_P_ALL PP_P_PID PP_P_PGID " +
			"PP_WAIT_NOHANG PP_WAIT_STOPPED PP_WAIT_CONTINUED PP_WAIT_EXITED PP_WAIT_NOWAIT PP_EXITED PP_KILLED PP_STOPPED PP_CONTINUED PP_COREDUMP PP_SIG_DFL " +
			"PP_SIG_IGN PP_SIG_CATCH PP_SA_NOCLDSTOP PP_SA_NOCLDWAIT PP_SIG_ALL PP_SIG_BLOCK PP_SIG_UNBLOCK PP_SIG_SETMASK PP_SI_OTHER PP_SI_USER PP_SI_QUEUE " +
			"PP_SI_TIMER PP_SI_CHILD PP_SI_MESGQ PP_ALARM_KEEP PP_RUSAGE_SELF PP_RUSAGE_CHILDREN PP_RLIMIT_CORE PP_RLIMIT_CPU PP_RLIMIT_DATA PP_RLIMIT_FSIZE PP_RLIMIT_NOFILE " +
			"PP_RLIMIT_STACK PP_RLIMIT_AS PP_RLIM_INFINITY PP_PRIO_PROCESS PP_PRIO_PGRP PP_PRIO_USER PP_LIMIT_TIMERS PP_SPAWN_SETSCHEDULER " +
			"PP_SPAWN_SETSCHEDPARAM PP_TIMER_ABSTIME PP_SCHED_OTHER PP_SCHED_FIFO PP_SCHED_RR",
	},
	files: {
		functions: [
			"open", "sync", "stat", "fstat", "access", "chmod", "fchmod", "chown", "fchown", "umask", "utimens", "futimens", "truncate", "statvfs", "fstatvfs",
			"pathconf", "fpathconf", "mkfifo", "mkdir", "unlink", "rename", "link", "symlink", "readlink", "lock", "getlock",
		],
		names: "path.unconfined PF_CWD PF_READ PF_WRITE PF_CREATE PF_EXCL PF_TRUNC PF_APPEND PF_DIRECTORY PF_NOFOLLOW PF_NONBLOCK PF_EFFECTIVE PF_DSYNC PF_SYNC " +
			"PF_NOCTTY PF_EXEC PF_SEARCH PF_KEEP PF_TIME_NOW PF_TIME_OMIT PF_RDONLY PF_NOSUID PF_NAME_MAX PF_PATH_MAX PF_LINK_MAX PF_PIPE_BUF PF_CHOWN_RESTRICTED " +
			"PF_MAX_CANON PF_MAX_INPUT PF_NO_TRUNC PF_VDISABLE PF_FILESIZEBITS PF_SYMLINK_MAX PF_2_SYMLINKS PF_SYNC_IO PF_ASYNC_IO PF_PRIO_IO PF_ALLOC_SIZE_MIN " +
			"PF_REC_INCR_XFER_SIZE PF_REC_MAX_XFER_SIZE PF_REC_MIN_XFER_SIZE PF_REC_XFER_ALIGN PF_TIMESTAMP_RESOLUTION PF_RDLCK PF_WRLCK PF_UNLCK PF_LOCK_WAIT " +
			"PF_LOCK_OFD",
	},
	descriptors: {
		functions: [
			"pipe", "dup", "dup2", "poll", "getfd", "setfd", "getown", "setown",
		],
		names: "PD_POLLIN PD_POLLPRI PD_POLLOUT PD_POLLERR PD_POLLHUP PD_POLLNVAL PD_POLLRDNORM PD_POLLRDBAND PD_POLLWRNORM PD_POLLWRBAND PD_FD_CLOEXEC " +
			"PD_FD_CLOFORK PD_OWNER_PID PD_OWNER_PGRP",
	},
	terminals: {
		functions: [
			"tcgetattr", "tcsetattr", "tcgetwinsize", "tcsetwinsize", "tcdrain", "tcflush", "tcflow", "tcsendbreak", "tcgetpgrp", "tcsetpgrp", "tcgetsid",
			"setctty", "ttyname", "openpt", "ptsname",
		],
		names: "open.setctty PT_IGNBRK PT_BRKINT PT_IGNPAR PT_PARMRK PT_INPCK PT_ISTRIP PT_INLCR PT_IGNCR PT_ICRNL PT_IXON PT_IXANY PT_IXOFF PT_OPOST PT_ONLCR " +
			"PT_OCRNL PT_ONOCR PT_ONLRET PT_OFILL PT_OFDEL PT_NLDLY PT_NL0 PT_NL1 PT_CRDLY PT_CR0 PT_CR1 PT_CR2 PT_CR3 PT_TABDLY PT_TAB0 PT_TAB1 PT_TAB2 PT_TAB3 " +
			"PT_BSDLY PT_BS0 PT_BS1 PT_VTDLY PT_VT0 PT_VT1 PT_FFDLY PT_FF0 PT_FF1 PT_CSIZE PT_CS5 PT_CS6 PT_CS7 PT_CS8 PT_CSTOPB PT_CREAD PT_PARENB PT_PARODD " +
			"PT_HUPCL PT_CLOCAL PT_ISIG PT_ICANON PT_ECHO PT_ECHOE PT_ECHOK PT_ECHONL PT_NOFLSH PT_TOSTOP PT_IEXTEN PT_VINTR PT_VQUIT PT_VERASE PT_VKILL PT_VEOF " +
			"PT_VTIME PT_VMIN PT_VSTART PT_VSTOP PT_VSUSP PT_VEOL PT_NCCS PT_VDISABLE PT_SPEED_OTHER PT_NOW PT_DRAIN PT_FLUSH PT_FLUSH_IN PT_FLUSH_OUT " +
			"PT_FLUSH_BOTH PT_FLOW_STOP PT_FLOW_START PT_FLOW_SEND_STOP PT_FLOW_SEND_START",
	},
	threads: {
		functions: [
			"thread_self", "thread_kill", "thread_interrupt", "thread_wait", "thread_wake", "thread_cputime", "thread_getscheduler", "thread_setscheduler",
			"thread_exit", "thread_robust",
		],
		names: "PH_WAITERS PH_OWNER_DIED",
	},
	ipc: {
		functions: [
			"ipc_limit", "mq_open", "mq_unlink", "mq_send", "mq_receive", "mq_getattr", "mq_setflags", "mq_notify", "sem_open", "sem_close", "sem_unlink", "sem_post",
			"sem_wait", "sem_getvalue", "msgget", "msgsnd", "msgrcv", "msgctl", "semget", "semop", "semval", "semset", "semctl",
		],
		names: "PI_LIMIT_MQ_PRIO PI_LIMIT_SEM_VALUE PI_LIMIT_NAME PI_LIMIT_MSG_SIZE PI_LIMIT_MSG_QUEUE PI_LIMIT_SEMS PI_NOTIFY_NONE PI_RMID PI_SET PI_STAT PI_NOERROR " +
			"PI_EXCEPT PI_UNDO",
	},
	sockets: {
		functions: [
			"socket_limit", "socket", "socketpair", "bind", "listen", "accept", "connect", "shutdown", "getsockname", "getpeername", "sendto", "recvfrom",
			"sendmsg", "recvmsg", "sockatmark", "getsockopt", "setsockopt", "interfaces",
		],
		// Not PS_AF_INET6, PS_IPPROTO_IPV6 and PS_IPV6_*: the guest's kernel has no IPv6 (CONFIG_IPV6).
		names: "PS_LIMIT_BACKLOG PS_LIMIT_IOV PS_LIMIT_RIGHTS PS_LIMIT_CONTROL PS_AF_UNSPEC PS_AF_UNIX PS_AF_INET PS_SOCK_STREAM PS_SOCK_DGRAM PS_SOCK_SEQPACKET " +
			"PS_IPPROTO_IP PS_IPPROTO_TCP PS_IPPROTO_UDP PS_SHUT_RD PS_SHUT_WR PS_MSG_OOB PS_MSG_PEEK PS_MSG_DONTROUTE PS_MSG_CTRUNC PS_MSG_TRUNC PS_MSG_DONTWAIT " +
			"PS_MSG_EOR PS_MSG_WAITALL PS_MSG_NOSIGNAL PS_SCM_RIGHTS PS_SOL_SOCKET PS_SO_DEBUG PS_SO_REUSEADDR PS_SO_TYPE PS_SO_ERROR PS_SO_DONTROUTE PS_SO_BROADCAST " +
			"PS_SO_SNDBUF PS_SO_RCVBUF PS_SO_KEEPALIVE PS_SO_OOBINLINE PS_SO_LINGER PS_SO_REUSEPORT PS_SO_RCVLOWAT PS_SO_SNDLOWAT PS_SO_RCVTIMEO PS_SO_SNDTIMEO " +
			"PS_SO_ACCEPTCONN PS_SO_PROTOCOL PS_SO_DOMAIN PS_TCP_NODELAY PS_IP_TTL PS_IP_MULTICAST_IF PS_IP_MULTICAST_TTL PS_IP_MULTICAST_LOOP PS_IP_ADD_MEMBERSHIP " +
			"PS_IP_DROP_MEMBERSHIP",
	},
};
/**
 * @internal These modules' functions. A program may import any of them, and of
 * those in HOST_NAMES also others, which are ENOSYS, as are all of absentModule()'s.
 * The names have a version, as WASI's `preview1`, so that another layout can
 * be served beside it; `v0` may still change without another name.
 */
export const HOST_FUNCTIONS: ReadonlyMap<string, readonly string[]> = new Map([
	[POSIX_MODULE, ["has", ...Object.values(POSIX_SECTIONS).flatMap((s) => s.functions)]],
	[LINUX_MODULE, ["syscall", "sendmsg", "recvmsg", "has_syscall", "listeners"]],
]);
/**
 * @internal The modules that answer `has` (and so give a program ENOSYS for a
 * function they do not have), and what they say 1 to beside their functions.
 */
export const HOST_NAMES: ReadonlyMap<string, ReadonlySet<string>> = new Map([
	[POSIX_MODULE, new Set(["POSIX_FOREVER", ...Object.values(POSIX_SECTIONS).flatMap((s) => s.names.split(" ").filter(Boolean))])],
]);
/**
 * @internal Does an import of this function settle that WASI's paths are from
 * "/" (EXTEND_PATHS)? The Linux module's do, and those of the POSIX module's
 * processes and files, by which a program can know its working directory.
 */
export const settlesPaths = (module: string, name: string): boolean =>
	module === LINUX_MODULE || (module === POSIX_MODULE && (POSIX_SECTIONS.processes.functions.includes(name) || POSIX_SECTIONS.files.functions.includes(name)));
/**
 * @internal A module named as the portable one that this host does not have
 * (a later one, say): its functions are ENOSYS, as those that a module of
 * HOST_NAMES lacks, so that a program can carry one that is optional.
 * The embedder's modules of such a name come first.
 */
export const absentModule = (name: string): boolean => /^posix_([a-z0-9_]+_)?v[0-9]+$/.test(name) && !HOST_FUNCTIONS.has(name);
/** The longest name that `has` looks at, with its NUL. */
const NAME_ASKED = 256;
/** Those answered here without a request, in either way of passing them; `fork` makes its own once the program's stack is gone (Program's #forked()). */
const LOCAL_CALLS: ReadonlySet<string> = new Set(["has", "start_cwd", "start_exe", "fork", "thread_self", "thread_exit", "thread_robust"]);
/**
 * What a program that can fork exports (posix.h, pp_fork()): Asyncify's
 * functions, and its stack pointer, without which a child would start on another
 * part of its stack than its parent was. Of its other globals only it knows.
 */
const ASYNCIFY = ["asyncify_start_unwind", "asyncify_stop_unwind", "asyncify_start_rewind", "asyncify_stop_rewind", "asyncify_get_state"], STACK_POINTER = "__stack_pointer";
/** pp_fork()'s least room for the stack, and Asyncify's two words at its start: where it is in the rest, and its end. */
const FORK_ROOM = 16, FORK_HEADER = 8;
/** The most argument bytes one system call or spawn may carry (kwwasi.c LINUX_MAX). */
const LINUX_MAX = 1 << 20;
/** arm64's numbers of the system calls that this side makes or looks at. */
const SYS_dup3 = 24, SYS_fcntl = 25, SYS_close = 57, SYS_pipe2 = 59, SYS_kill = 129, SYS_getresuid = 148, SYS_getresgid = 150, SYS_setpgid = 154, SYS_getpgid = 155, SYS_getsid = 156,
	SYS_setsid = 157, SYS_getgroups = 158, SYS_uname = 160, SYS_getppid = 173, SYS_getcwd = 17, SYS_chdir = 49, SYS_fchdir = 50, SYS_getitimer = 102, SYS_setitimer = 103, SYS_setpriority = 140, SYS_getpriority = 141,
	SYS_clock_gettime = 113, SYS_sched_setscheduler = 119, SYS_sched_getscheduler = 120, SYS_sched_getparam = 121, SYS_rt_sigpending = 136,
	SYS_getrusage = 165, SYS_sendmsg = 211, SYS_recvmsg = 212;
const F_DUPFD_CLOEXEC = 1030, F_SETOWN_EX = 15, F_GETOWN_EX = 16;
/** struct pd_pollfd's `events`: all that there are, and PD_POLLRDBAND, never told; and more elements than Linux lets a process have descriptors (fs.nr_open). */
const POLL_EVENTS = 0x3ff, POLLRDBAND = 0x80, POLL_MAX = 1 << 20;
/** ... and those of the files' section. */
const SYS_mknodat = 33, SYS_mkdirat = 34, SYS_statfs = 43, SYS_fstatfs = 44, SYS_truncate = 45, SYS_utimensat = 88, SYS_fchmod = 52, SYS_fchmodat = 53, SYS_fchownat = 54, SYS_fchown = 55, SYS_openat = 56, SYS_sync = 81,
	SYS_umask = 166, SYS_statx = 291, SYS_faccessat2 = 439;
/** Linux's AT_FDCWD, the module's PF_CWD, and the longest path with its NUL (Linux's PATH_MAX). */
const AT_FDCWD = -100, PF_CWD = -2, PATH_MAX = 4096;
/** arm64's own open flags, as SYS_openat takes them (R_OPENAT has asm-generic's, below), and fcntl's F_GETLK and F_OFD_GETLK (+ 1 is F_SETLK, + 2 F_SETLKW). */
const ARM64_O_DIRECTORY = 0x4000, ARM64_O_NOFOLLOW = 0x8000, F_GETLK = 5, F_OFD_GETLK = 36, F_UNLCK = 2;
/** struct pf_stat, pf_statvfs and pf_lock; pt_termios and pt_winsize: the bytes of each that are known here, which are those of its first version. */
const STAT_SIZE = 96, STATVFS_SIZE = 88, LOCK_SIZE = 32, TERMIOS_SIZE = 36, WINSIZE_SIZE = 8;
/** pf_pathconf()'s PF_PIPE_BUF, and PF_LINK_MAX by f_type where the kernel has one that is not "as many as can be counted": ext4 (and ext2 and 3), and FAT and exFAT, which have no links. */
const PIPE_BUF = 4096, LINK_MAX = new Map([[0xef53, 65000], [0x4d44, 1], [0x2011bab0, 1]]);
/** ... PF_MAX_CANON and PF_MAX_INPUT (Linux's), and PF_TIMESTAMP_RESOLUTION (ns) of the file systems that keep less than each ns: FAT, exFAT, iso9660 and squashfs. */
const LINE_MAX = 255, TIME_STEP = new Map([[0x4d44, 2000000000], [0x2011bab0, 10000000], [0x9660, 1000000000], [0x73717368, 1000000000]]);
/** What an i64 of ns is as a time to set: now, or left as it is (PF_TIME_NOW, PF_TIME_OMIT; Linux's tv_nsec for them). */
const I64_MIN = -(1n << 63n), I64_MAX = (1n << 63n) - 1n, UTIME_NOW = 0x3fffffffn, UTIME_OMIT = 0x3ffffffen;
/** struct pf_statvfs's `type` by statfs()'s f_type: the file systems that the guest's kernel has. Ext2, ext3 and ext4 share a number, as do msdos and vfat. */
const FS_TYPES = new Map([
	[0x0187, "autofs"], [0x1cd1, "devpts"], [0x4d44, "vfat"], [0x9660, "iso9660"], [0x9fa0, "proc"], [0xef53, "ext4"], [0x27e0eb, "cgroup"], [0x01021994, "tmpfs"],
	[0x01021997, "9p"], [0x19800202, "mqueue"], [0x2011bab0, "exfat"], [0x42494e4d, "binfmt_misc"], [0x62656572, "sysfs"], [0x63677270, "cgroup2"],
	[0x65735543, "fusectl"], [0x65735546, "fuse"], [0x73717368, "squashfs"], [0x794c7630, "overlay"], [0x858458f6, "ramfs"], [0xe0f5e1e2, "erofs"],
].map(([magic, name]) => [magic, new TextEncoder().encode(name as string)] as [number, Uint8Array]));
/** The terminals' ioctls (asm-generic). TCSETS + 1 is TCSETSW, + 2 TCSETSF. */
const SYS_ioctl = 29, TCGETS = 0x5401, TCSETS = 0x5402, TCSBRK = 0x5409, TCXONC = 0x540a, TCFLSH = 0x540b, TIOCSCTTY = 0x540e, TIOCGPGRP = 0x540f, TIOCSPGRP = 0x5410, TIOCGWINSZ = 0x5413, TIOCSWINSZ = 0x5414,
	TIOCGSID = 0x5429, TIOCGPTN = 0x80045430, TIOCSPTLCK = 0x40045431;
/** The major number of a pseudoterminal's terminal; the minor one is its number (TIOCGPTN). */
const PTS_MAJOR = 136;
/**
 * The bits of c_iflag, c_oflag, c_cflag and c_lflag that struct pt_termios
 * has (its numbers are asm-generic's), and the indices of c_cc. The others
 * are the terminal's own: hidden, and kept.
 */
const TERMIOS_BITS = [0x1dff, 0xfffd, 0x0ff0, 0x81fb], TERMIOS_CC = [0, 1, 2, 3, 4, 5, 6, 8, 9, 10, 11];
/** c_cflag's speeds (asm-generic): CBAUD's bits (the input's, CIBAUD, 16 up) by speed; BOTHER is one that only TCGETS2 tells. */
const CBAUD = 0x100f, BOTHER = 0x1000, SPEED_OTHER = 0xffffffff;
const SPEEDS = new Map([0, 50, 75, 110, 134, 150, 200, 300, 600, 1200, 1800, 2400, 4800, 9600, 19200, 38400, SPEED_OTHER, 57600, 115200, 230400, 460800, 500000,
	576000, 921600, 1000000, 1152000, 1500000, 2000000, 2500000, 3000000, 3500000, 4000000].map((baud, i) => [baud, i < 16 ? i : BOTHER | (i - 16)]));
/** The sockets' section: its system calls, and what SOCK_CLOEXEC and SOCK_NONBLOCK are. The section's numbers of families, types, protocols, flags and options are Linux's, and so are its addresses. */
const SYS_socket = 198, SYS_socketpair = 199, SYS_listen = 201, SYS_getsockname = 204, SYS_getpeername = 205, SYS_setsockopt = 208, SYS_getsockopt = 209;
const AF_UNIX = 1, AF_INET = 2, AF_INET6 = 10, SOCK_STREAM = 1, SOCK_DGRAM = 2, SOCK_SEQPACKET = 5, SOL_SOCKET = 1;
/** The lengths of struct ps_sockaddr_in, of ps_sockaddr_in6 up to its `scope`, and of ps_sockaddr_un; the longest address that Linux tells; struct ps_msg's, ps_cmsg's and ps_interface's. */
const ADDR_IN = 16, ADDR_IN6 = 24, ADDR_UN = 110, ADDR_MAX = 128, MSG_SIZE = 28, CMSG_SIZE = 12, INTERFACE_SIZE = 20;
/** ps_limit()'s PS_LIMIT_RIGHTS (kwwasi.c RIGHTS_MAX) and PS_LIMIT_CONTROL. */
const SOCK_RIGHTS = 253, SOCK_CONTROL = 4096;
/** PS_MSG_*: those that a call tells of, those to send with (OOB, DONTROUTE, DONTWAIT, EOR, NOSIGNAL) and to receive with (OOB, PEEK, DONTWAIT, WAITALL). */
const MSG_PEEK = 2, MSG_CTRUNC = 8, MSG_WAITALL = 0x100, MSG_SEND = 1 | 4 | 0x40 | 0x80 | 0x4000, MSG_RECV = 1 | 2 | 0x40 | 0x100;
const SO_TYPE = 3, SO_ERROR = 4, SO_SNDBUF = 7, SO_RCVBUF = 8, SO_RCVTIMEO = 20, SO_SNDTIMEO = 21, IP_TTL = 2, IP_MULTICAST_LOOP = 34, IP_ADD_MEMBERSHIP = 35, IP_DROP_MEMBERSHIP = 36;
/** The options, by level: the size of each one's value; those that only tell; those of IPPROTO_IP that are for datagrams. */
const SOCK_OPTIONS = new Map([
	[SOL_SOCKET, new Map([1, 2, SO_TYPE, SO_ERROR, 5, 6, SO_SNDBUF, SO_RCVBUF, 9, 10, 13, 15, 18, 19, SO_RCVTIMEO, SO_SNDTIMEO, 30, 38, 39].map((o) => [o, o === 13 || o === SO_RCVTIMEO || o === SO_SNDTIMEO ? 8 : 4]))],
	[6, new Map([[1, 4]])],
	[0, new Map([[IP_TTL, 4], [32, 4], [33, 4], [IP_MULTICAST_LOOP, 4], [IP_ADD_MEMBERSHIP, 8], [IP_DROP_MEMBERSHIP, 8]])],
]);
const SOCK_TELLS: readonly number[] = [SO_TYPE, SO_ERROR, 19, 30, 38, 39], SOCK_MULTICAST: readonly number[] = [32, 33, 34, 35, 36];
/** R_SYSCALL's kinds of argument (kwwasi.c KIND_*). */
const IMM = 0, IN = 1, OUT = 2, INOUT = 3;
/** The most iovecs one message has (Linux's UIO_MAXIOV), and the size of its longest name (struct sockaddr_storage). */
const IOV_MAX = 1024, NAME_MAX = 128;
/**
 * struct pp_spawn's size and flags (R_SPAWN_PROC's and R_EXEC's too, kwwasi.c
 * SP_*): all that are done here, those of the session, process group and terminal (not for
 * exec), the session, its controlling terminal, those that use `tty`, those that use `priority` and `policy`, those
 * that give the process a uid, gid or groups, the groups, the umask; and
 * those requests' own flag for no `envp` (kwwasi's environment); the most
 * groups (kwwasi.c GROUPS_MAX).
 */
const SPAWN_SIZE = 80, SPAWN_FLAGS = 4095, SPAWN_JOB = 2 | 4 | 256 | 512, SPAWN_SETSID = 2, SPAWN_SETCTTY = 256, SPAWN_TTY = 256 | 512, SPAWN_SCHED = 1024 | 2048, SPAWN_SCHEDULER = 1024, SPAWN_IDS = 8 | 16 | 32, SPAWN_GROUPS = 32, SPAWN_UMASK = 128, SPAWN_INHERIT_ENV = 0x80000000, GROUPS_MAX = 65536;
/** The highest signal; those from 32 up to SIGRTMIN are libc's in every process; struct pp_start_info's and pp_siginfo's sizes. */
const SIGNALS = 64, SIGRTMIN = 35, START_INFO_SIZE = 48, SIGINFO_SIZE = 36;
/** pp_limit()'s, by PP_LIMIT_*: the longest path, a spawn's bytes, groups, the real-time signals (kwwasi's libc has 32 to 34), how many of those are kept (kwwasi.c NOTES_MAX), and timers (TIMERS_MAX). From LIMITS_ASKED to LIMITS_END it is kwwasi that tells (R_LIMIT). */
const LIMITS = [PATH_MAX, LINUX_MAX, GROUPS_MAX, SIGRTMIN, SIGNALS, 128, 256], LIMITS_ASKED = 7, LIMITS_END = 10;
/** Linux's RLIMIT_* by PP_RLIMIT_*, and struct rusage's and struct itimerval's sizes. */
const RLIMITS = [4, 0, 2, 1, 7, 3, 9], RUSAGE = 144, ITIMERVAL = 32;
/** The policies (PP_SCHED_*, Linux's numbers), which pp_setscheduler() takes with a priority of 0 for the first, else 1 to 99; Linux's flag beside one, and its others are the first to a program. */
const SCHED_POLICIES = 3, SCHED_RESET_ON_FORK = 0x40000000;
const schedulable = (policy: number, priority: number): boolean => policy >>> 0 < SCHED_POLICIES && (policy ? priority >= 1 && priority <= 99 : priority === 0);
/** WASI's clocks of CPU time (2 the process's, 3 the thread's) and PH_CLOCK()'s numbers, and the most ns that a request has for a wait (146 years). */
const CLOCK_CPU = 2, CLOCK_THREAD = 3, CLOCK_OF_THREAD = 0x80000000, NS_MAX = 1n << 62n;
/** struct utsname's fields (Linux's, 65 bytes each) and struct pp_utsname's. */
const UTS_FIELDS = 5, UTS_LINUX = 65, UTS_FIELD = 256;
/** struct pp_action's ops that have a path, the last op, and the flag of pf_open() that makes a file. */
const ACTION_OPEN = 3, ACTION_CHDIR = 5, ACTIONS = 6, OPEN_CREATE = 4, OPEN_NONBLOCK = 256;
/** pi_limit()'s that are looked at here: MQ_PRIO, NAME (a semaphore's file has "sem." before it), and how many there are. */
const MQ_PRIO_MAX = 32768, IPC_NAME_MAX = 255, SEM_NAME_MAX = 251, IPC_LIMITS = 6;
/** struct pi_mq_attr's, pi_msqid's, pi_semid's, pi_sem's and pi_sembuf's sizes. */
const MQ_ATTR_SIZE = 16, MSQID_SIZE = 72, SEMID_SIZE = 48, SEM_SIZE = 16, SEMBUF_SIZE = 12;
/** The most bytes of a message, and operations or values of a set, that are sent to kwwasi: with more, which no host's limit allows, it is told their number alone (kwwasi.c IPC_BYTES), or gets too few. */
const IPC_BYTES = 16 << 20, IPC_ELEMENTS = 65536;
/** Linux's IPC_CREAT, IPC_EXCL, IPC_NOWAIT, MSG_NOERROR and MSG_EXCEPT. */
const IPC_CREAT = 0o1000, IPC_EXCL = 0o2000, IPC_NOWAIT = 0o4000, MSG_NOERROR = 0o10000, MSG_EXCEPT = 0o20000;
/** Linux errno values the Linux module's functions give themselves. */
const EBIG = 7, EFAULT = 14, EINVAL = 22, ENOSYS = 38, EMSGSIZE = 90;
/** Those that the POSIX module's look at. */
const EPERM = 1, ENOENT = 2, ESRCH = 3, ENXIO = 6, EAGAIN = 11, ENOMEM = 12, ENODEV = 19, ENOTTY = 25, ENOSPC = 28, EDOM = 33, ERANGE = 34, ENOPROTOOPT = 92, EPROTONOSUPPORT = 93, EOPNOTSUPP = 95, EAFNOSUPPORT = 97, ENOBUFS = 105, ETIMEDOUT = 110;

/** The most one read or write asks of kwwasi. */
const MAX_IO = 1 << 20;
const WASM_PAGE = 65536;

/**
 * @internal The shared channel (one growable SharedArrayBuffer per program):
 * Int32 control words, then the frame area at CH_DATA. The worker writes a
 * request frame there, its length to CH_LEN, and bumps CH_REQ; the owner
 * writes the REPLY body (errno, result) over it, its length to CH_LEN, and
 * sets CH_REP to that CH_REQ. CH_SLEEP is never notified (poll_oneoff's
 * sleeps wait on it). CH_CPU0, a BigInt64 index (bytes 32-39): a threaded
 * program's thread's CPU time (us) when it started, as the worker's thread
 * counts it (-1 until the worker wrote it), against which the owner's
 * samples of the worker's CPU time (WasiProgramEndpoint.cpuUsage, the
 * worker's whole life) count. CH_WAITED and CH_WAITING, BigInt64 indexes
 * (bytes 40-47, 48-55), written by the worker: the time (ns) this thread
 * has waited so far (for replies, in poll_oneoff's sleeps; the spin before
 * a reply's Atomics.wait is not waiting: it burns the CPU), and when its
 * current wait began (hostClockNs(), 0 while it does not wait). The owner
 * reads them for WasiExecStats.busyMs: the worker knows when it waits, the
 * owner only once its event loop takes the request, which on a busy thread
 * is much later. CH_SIGNAL, an Int32 index (bytes 16-19): the owner sets it
 * to 1 on kwwasi's EV_SIGNAL and EV_NOTED (a signal the program catches has come).
 * CH_SPAWNED, an Int32 index (bytes 20-23): how many thread-spawns of this
 * thread have returned a tid, written by the worker as the last thing before
 * each returns (after its "spawned", which can take long: it wakes the owner).
 * CH_WORD, an Int32 index (bytes 56-59): where in the program's memory the word
 * is that this thread gave to pp_sigword() (0: none), which the owner sets to
 * 1 with CH_SIGNAL, after it.
 */
export const CH_REQ = 0, CH_REP = 1, CH_LEN = 2, CH_SLEEP = 3, CH_CPU0 = 4, CH_WAITED = 5, CH_WAITING = 6;
export const CH_SIGNAL = 4, CH_SPAWNED = 5, CH_WORD = 14;
/**
 * @internal A request on the channel that the owner answers itself, never
 * sent to kwwasi (no payload): the CPU time of the program's threads but
 * the caller's (u64 ns), the finished ones' and the running ones' now.
 */
export const H_CPU = 256;
/** @internal ... and that of one of its other threads, by the u32 payload (0: the program's own): u64 ns, or ESRCH. */
export const H_THREAD_CPU = 257;
/**
 * @internal A threaded program's shared words ("start"'s `cpu`, 24 bytes):
 * BigInt64 CPU_DONE, the CPU time of its threads that returned (ns), and
 * Int32 CPU_LIVE, how many of its threads run (the main one too). The owner
 * adds a thread to CPU_LIVE before its worker starts, and on its "done"
 * adds its time to CPU_DONE, then takes it from CPU_LIVE. Int32 CPU_TIMERS is 1
 * once one of its threads has made a timer by CPU time (pp_timer_create()). Then two that the
 * threads change alone, for thread_wait and thread_wake (#threadCalls()):
 * Int32 WORD_WAKES, how many wakes there were, and WORD_WAITERS, how many
 * threads wait, or look whether they have to.
 */
export const CPU_DONE = 0, CPU_LIVE = 2, CPU_TIMERS = 3, CPU_BYTES = 24;
const WORD_WAKES = 4, WORD_WAITERS = 5;
/**
 * @internal The wall clock's words, for all programs of an owner on the shared
 * path (ProgramClock's `wall`, 16 bytes): Int32 WALL_SET, how often one of them
 * has set it, and BigInt64 WALL_AHEAD, how far it was ahead of the guest's monotonic clock then (ns).
 */
export const WALL_SET = 0, WALL_AHEAD = 1, WALL_BYTES = 16;
/**
 * How long a thread reuses the owner's answer to H_CPU (ms) before it asks
 * again: a process clock read while other threads run costs a round trip
 * to the owner and a sample of each of their workers (numbers in
 * .agents/status.md), and a loop of reads does not pay it each time; the
 * other threads' share lags by at most this much each.
 */
const CPU_ASK_MS = 5;
export const CH_DATA = 64;
export const CH_INITIAL = CH_DATA + (256 << 10);
/** kwwasi's MAX_FRAME and a frame header. */
export const CH_MAX = CH_DATA + 8 + (64 << 20);
/** @internal Make room for `bytes` in the frame area (false: more than CH_MAX). */
export function channelRoom(sab: SharedArrayBuffer, bytes: number): boolean {
	const need = CH_DATA + bytes;
	if (need > CH_MAX) return false;
	if (sab.byteLength < need) {
		let size = sab.byteLength;
		while (size < need) size *= 2;
		sab.grow(Math.min(size, CH_MAX));
	}
	return true;
}
/**
 * How long the worker spins on a reply before it sleeps in Atomics.wait
 * (ms). A small request takes kwwasi 40-90 us; waking from Atomics.wait
 * adds tens of us to each (numbers in .agents/status.md).
 */
const SPIN_MS = 0.2;
const pause: (() => void) | undefined = (Atomics as { pause?: () => void }).pause;

type Maybe<T> = T | Promise<T>;
/** f(x), after x settles if it is a promise: one body for the shared (sync) and the message (JSPI) path. */
function then<T, U>(x: Maybe<T>, f: (v: T) => Maybe<U>): Maybe<U> {
	return x instanceof Promise ? x.then(f) : f(x);
}

const originNs = BigInt(Math.round(performance.timeOrigin * 1e6));
/**
 * @internal The host's clock (ns) that the owner and the program workers
 * share: performance.timeOrigin + performance.now(), one clock across
 * Node's threads and a page's workers (.agents/js.md, CPU threads).
 */
export function hostClockNs(): bigint {
	return originNs + BigInt(Math.round(performance.now() * 1e6));
}
/**
 * @internal A program's clocks, from START: the guest's CLOCK_REALTIME
 * and CLOCK_MONOTONIC as offsets from hostClockNs() (kwwasi read them just
 * before it sent START, so they lag the guest's by its delivery), and the
 * host's clock when START came (the process CPU clock where the engine
 * has no thread CPU time). A program that sets the guest's wall clock tells the others: through `wall`
 * (WALL_*; `set`: WALL_SET before START came), or by messages ("clock").
 */
export interface ProgramClock {
	real: bigint;
	mono: bigint;
	start: bigint;
	wall?: SharedArrayBuffer;
	set?: number;
}
/**
 * This thread's CPU time (us), where the engine tells it: Node's
 * process.threadCpuUsage() (getrusage(RUSAGE_THREAD), so in a worker its
 * own thread's). Browsers have none.
 */
const threadCpuUs: (() => number) | undefined = (() => {
	const p = (globalThis as { process?: { threadCpuUsage?: () => { user: number; system: number } } }).process;
	const f = p?.threadCpuUsage;
	if (typeof f !== "function") return undefined;
	try {
		f.call(p);
	} catch {
		return undefined;
	}
	return () => {
		const u = f.call(p);
		return u.user + u.system;
	};
})();
let nowResNs: bigint | undefined;
/**
 * The realtime and monotonic clocks' resolution: the step performance.now()
 * takes here, sampled once per worker (the median of 8 steps, at most
 * 20 ms of sampling). Browsers coarsen it (to 5 us or 100 us in Chrome by
 * cross-origin isolation, other engines otherwise), Node's follows the
 * OS's monotonic clock; a fixed figure would be wrong somewhere.
 */
function nowResolution(): bigint {
	if (nowResNs === undefined) {
		const steps: number[] = [];
		const t0 = performance.now();
		let last = t0;
		while (steps.length < 8) {
			const t = performance.now();
			if (t !== last) {
				steps.push(t - last);
				last = t;
			}
			if (t - t0 > 20) break;
		}
		steps.sort((a, b) => a - b);
		const ms = steps.length ? steps[steps.length >> 1]! : 20;
		nowResNs = BigInt(Math.max(1, Math.round(ms * 1e6)));
	}
	return nowResNs;
}

// Linux open and at flags with their asm-generic values, which is how they
// cross the connection: kwwasi maps the open flags to its architecture's.
const O_WRONLY = 0x1;
const O_RDWR = 0x2;
const O_CREAT = 0x40;
const O_EXCL = 0x80;
const O_TRUNC = 0x200;
const O_APPEND = 0x400;
const O_NONBLOCK = 0x800;
const O_NOCTTY = 0x100;
const O_DSYNC = 0x1000;
const O_SYNC = 0x101000;
const O_DIRECTORY = 0x10000;
const O_NOFOLLOW = 0x20000;
const O_CLOEXEC = 0x80000;
const AT_SYMLINK_NOFOLLOW = 0x100;
const AT_REMOVEDIR = 0x200;
const AT_SYMLINK_FOLLOW = 0x400;
const AT_EACCESS = 0x200;
const AT_NO_AUTOMOUNT = 0x800;
const AT_EMPTY_PATH = 0x1000;
const O_PATH = 0x200000;
const STATX_BASIC_STATS = 0x7ff;
const STATX_BTIME = 0x800;

// WASI errno values.
const E = {
	SUCCESS: 0, TOOBIG: 1, ACCES: 2, BADF: 8, FAULT: 21, INVAL: 28, IO: 29, NAMETOOLONG: 37, NOENT: 44, NOSYS: 52, NOTSUP: 58, RANGE: 68,
} as const;
// Linux errno (asm-generic, which arm64 uses) -> WASI errno. One with no
// WASI counterpart (ENOTBLK, ENODATA, EREMOTEIO, ...) is EIO.
const LINUX_TO_WASI: Record<number, number> = {
	1: 63, 2: 44, 3: 71, 4: 27, 5: 29, 6: 60, 7: 1, 8: 45, 9: 8, 10: 12, 11: 6, 12: 48, 13: 2, 14: 21,
	16: 10, 17: 20, 18: 75, 19: 43, 20: 54, 21: 31, 22: 28, 23: 41, 24: 33, 25: 59, 26: 74, 27: 22,
	28: 51, 29: 70, 30: 69, 31: 34, 32: 64, 33: 18, 34: 68, 35: 16, 36: 37, 37: 46, 38: 52, 39: 55,
	40: 32, 42: 49, 43: 24, 61: 29, 67: 47, 71: 65, 72: 36, 74: 9, 75: 61, 84: 25, 88: 57, 89: 17,
	90: 35, 91: 67, 92: 50, 93: 66, 94: 58, 95: 58, 97: 5, 98: 3, 99: 4, 100: 38, 101: 40, 102: 39,
	103: 13, 104: 15, 105: 42, 106: 30, 107: 53, 110: 73, 111: 14, 112: 23, 113: 23, 114: 7, 115: 26,
	116: 72, 122: 19, 125: 11, 130: 62, 131: 56,
};
/** @internal A Linux errno as WASI's. */
export const wasiErrno = (linux: number): number => LINUX_TO_WASI[linux] ?? E.IO;

// WASI file types.
const FT_UNKNOWN = 0;
const FT_BLOCK = 1;
const FT_CHAR = 2;
const FT_DIR = 3;
const FT_REG = 4;
const FT_SOCK = 6;
const FT_LINK = 7;
function fileType(mode: number): number {
	switch (mode & 0o170000) {
		case 0o060000: return FT_BLOCK;
		case 0o020000: return FT_CHAR;
		case 0o040000: return FT_DIR;
		case 0o100000: return FT_REG;
		case 0o140000: return FT_SOCK;
		case 0o120000: return FT_LINK;
		default: return FT_UNKNOWN;
	}
}

const RIGHTS_ALL = (1n << 30n) - 1n;
const RIGHT_FD_READ = 1n << 1n;
const RIGHT_FD_SEEK = 1n << 2n;
const RIGHT_FD_TELL = 1n << 5n;
const RIGHT_FD_WRITE = 1n << 6n;
/** A socket's: fd_read, fd_fdstat_set_flags, fd_write, fd_filestat_get, poll_fd_readwrite, sock_shutdown, sock_accept. */
const RIGHTS_SOCKET = (1n << 1n) | (1n << 3n) | (1n << 6n) | (1n << 21n) | (1n << 27n) | (1n << 28n) | (1n << 29n);
const FT_SOCK_DGRAM = 5;

/** proc_exit. */
class ProcExit extends Error {
	readonly code: number;
	constructor(code: number) {
		super(`proc_exit(${code})`);
		this.code = code;
	}
}

/**
 * Unwinds the program's stack for thread_exit: a trap of the engine's, not an
 * exception from here, which the program's own handlers (catch_all, a
 * destructor's) would see on its way.
 */
let unwinder: (() => void) | undefined;
function unwind(): never {
	// (module (func (export "") unreachable))
	const code = Uint8Array.of(0, 0x61, 0x73, 0x6d, 1, 0, 0, 0, 1, 4, 1, 0x60, 0, 0, 3, 2, 1, 0, 7, 4, 1, 0, 0, 0, 10, 5, 1, 3, 0, 0, 0x0b);
	unwinder ??= new WebAssembly.Instance(new WebAssembly.Module(code)).exports[""] as () => void;
	unwinder();
	throw new Error("unreachable");
}

/** @internal Little-endian frame builder. */
export class Enc {
	#buf: Uint8Array;
	#dv: DataView;
	#len = 8; // room for the frame header
	/** `room`: the payload bytes to expect (more make it grow). */
	constructor(room = 56) {
		this.#buf = new Uint8Array(8 + room);
		this.#dv = new DataView(this.#buf.buffer);
	}
	#grow(n: number): void {
		if (this.#len + n <= this.#buf.length) return;
		let cap = this.#buf.length * 2;
		while (cap < this.#len + n) cap *= 2;
		const b = new Uint8Array(cap);
		b.set(this.#buf.subarray(0, this.#len));
		this.#buf = b;
		this.#dv = new DataView(b.buffer);
	}
	u32(v: number): this {
		this.#grow(4);
		this.#dv.setUint32(this.#len, v >>> 0, true);
		this.#len += 4;
		return this;
	}
	u64(v: bigint): this {
		this.#grow(8);
		this.#dv.setBigUint64(this.#len, BigInt.asUintN(64, v), true);
		this.#len += 8;
		return this;
	}
	bytes(b: Uint8Array): this {
		this.#grow(b.length);
		this.#buf.set(b, this.#len);
		this.#len += b.length;
		return this;
	}
	str(b: Uint8Array): this {
		return this.u32(b.length).bytes(b);
	}
	/** The frame so far, its header filled in; `more`: payload bytes that the caller puts after it. */
	frame(op: number, more = 0): Uint8Array {
		this.#dv.setUint32(0, op, true);
		this.#dv.setUint32(4, this.#len - 8 + more, true);
		return this.#buf.subarray(0, this.#len);
	}
}

interface LinuxStat {
	dev: bigint;
	ino: bigint;
	nlink: bigint;
	size: bigint;
	atim: bigint;
	mtim: bigint;
	ctim: bigint;
	mode: number;
}
function decodeStat(b: Uint8Array): LinuxStat {
	const dv = new DataView(b.buffer, b.byteOffset, b.byteLength);
	const q = (i: number) => dv.getBigUint64(i * 8, true);
	return { dev: q(0), ino: q(1), nlink: q(2), size: q(3), atim: q(4), mtim: q(5), ctim: q(6), mode: dv.getUint32(56, true) };
}

/** Two struct timevals in ns: a struct rusage's user and system CPU time, or a struct itimerval's interval and time left. */
function timevals(b: Uint8Array): [bigint, bigint] {
	const v = new DataView(b.buffer, b.byteOffset, b.byteLength), us = (i: number) => (v.getBigInt64(i, true) * 1000000n + v.getBigInt64(i + 8, true)) * 1000n;
	return [us(0), us(16)];
}

/**
 * The open flags of struct pp_action and pf_open() (1 read, 2 write, and these)
 * as arm64's, which R_OPEN and kwwasi's file actions take.
 */
const OPEN_FLAGS = [[4, O_CREAT], [8, O_EXCL], [16, O_TRUNC], [32, O_APPEND], [64, ARM64_O_DIRECTORY], [128, ARM64_O_NOFOLLOW], [256, O_NONBLOCK], [1024, 0x1000], [2048, 0x101000], [4096, O_NOCTTY]] as const;
const OPEN_ALL = OPEN_FLAGS.reduce((all, [f]) => all | f, 3), OPEN_EXEC = 8192, OPEN_SEARCH = 16384;
/**
 * Undefined if `f` has another, no access, or together what POSIX leaves undefined (8 without 4, 16 without 2, 4 with 64).
 * OPEN_EXEC (with 128) and OPEN_SEARCH (with 64 and 128) are O_PATH, a directory's for the second: kwwasi looks at the rights to it.
 */
function openFlags(f: number): number | undefined {
	if (f & (OPEN_EXEC | OPEN_SEARCH)) {
		if (f & ~(f & OPEN_EXEC ? OPEN_EXEC | 128 : OPEN_SEARCH | 64 | 128)) return undefined;
		return O_PATH | (f & OPEN_SEARCH ? ARM64_O_DIRECTORY : 0) | (f & 128 ? ARM64_O_NOFOLLOW : 0);
	}
	if (!(f & 3) || f & ~OPEN_ALL || (f & 8 && !(f & 4)) || (f & 16 && !(f & 2)) || (f & 4 && f & 64)) return undefined;
	return OPEN_FLAGS.reduce((fl, [bit, linux]) => f & bit ? fl | linux : fl, (f & 3) === 3 ? O_RDWR : f & 2 ? O_WRONLY : 0);
}

/** What the owner sends a program's worker (structured-cloneable). */
export type WasiToProgram =
	/** The first message: run this program (or one of its threads, `thread`). */
	| {
		t: "start"; module: WebAssembly.Module; name: string; args: Uint8Array[]; env: Uint8Array[]; preopens: Array<[number, Uint8Array]>;
		/** The shared channel (CH_*): requests go through it, not as messages, and the imports block instead of suspending. */
		channel?: SharedArrayBuffer;
		/** env.memory when the module imports a shared one (the owner made it; every thread gets it). */
		memory?: WebAssembly.Memory;
		/** env.memory's limits when the module imports one that is not shared (made here). */
		memoryType?: { initial: number; maximum?: number };
		/** A wasi-threads thread: call `wasi_thread_start(tid, arg)` instead of `_start`. */
		thread?: { tid: number; arg: number };
		/** The program's clocks (every thread gets the same). */
		clock: ProgramClock;
		/** A threaded program's CPU words (CPU_DONE, CPU_LIVE). */
		cpu?: SharedArrayBuffer;
		/** START's pid, ppid, uid, euid, gid, egid, cwd and program file, for a program that imports POSIX_MODULE. */
		posix?: { ids: number[]; cwd: Uint8Array; exe: Uint8Array };
		/** The embedder's import modules that this one imports (WasiExecOptions.imports): the URL of each. */
		imports?: Record<string, string>;
		/** The names of all of the embedder's import modules, for `has`. */
		embedded?: string[];
		/** The first preopen's number, where it is not the lowest of `preopens` (a forked child's, which may have closed it). */
		preopen?: number;
		/** A forked child: go on from its parent's call. */
		fork?: WasiForkState;
	}
	/** Another program has set the guest's wall clock, which is `ahead` of its monotonic one (ns) now; without `wall`. */
	| { t: "clock"; ahead: bigint }
	/** kwwasi's REPLY to the last request: i32 Linux errno, then the result. */
	| { t: "reply"; body: Uint8Array };

/** Where in the program a fork was called: what its child's worker needs beside the memory's shared kind, which is its "start"'s. */
export interface WasiForkState {
	/** A copy of the memory, undefined for a shared one that the owner made. */
	memory?: ArrayBuffer;
	/** The values of the exported globals that can be set, by name. */
	globals: Array<[string, number | bigint]>;
	/** pp_fork()'s `stack`, and its `pid`. */
	stack: number;
	out: number;
	/** The caller's word for signals (pp_sigword(), 0: none). */
	word: number;
	/** The wasm thread that called, if it is not the program's own: the child's one thread has its frames. */
	thread?: { tid: number; arg: number };
}

/** What a program's worker sends its owner. */
export type WasiFromProgram =
	/** A request frame for kwwasi (op, length, payload); its REPLY comes back as "reply". */
	/** `at`: when the worker began to wait for it (hostClockNs()); `slept`: its sleeps' time so far (ns), for WasiExecStats.busyMs. */
	| { t: "request"; frame: Uint8Array; at: bigint; slept: bigint }
	/** The program ended: kwwasi exits with `code` and writes `msg` (if any) to stderr. `failed`: a trap or an error. */
	| { t: "exit"; code: number; msg: string; failed: boolean }
	/** A thread's `wasi_thread_start` returned (the program goes on); `cpu`: its CPU time (ns), where the engine tells it. */
	| { t: "done"; cpu?: bigint }
	/** This thread's `n`th thread-spawn returns `tid`: that thread may start once CH_SPAWNED is `n` (wasi-exec.ts, Program's #held). */
	| { t: "spawned"; tid: number; n: number }
	/** This thread forked kwwasi, whose child is `pid`: the program's state for it (`memory`: a shared one, copied), and the preopens it has now. */
	| { t: "forked"; pid: number; state: WasiForkState; memory?: WebAssembly.Memory; preopens: Array<[number, Uint8Array]>; preopen: number }
	/** The program's own memory, a shared one, in which this thread has a word for the owner to set (CH_WORD). */
	| { t: "memory"; memory: WebAssembly.Memory }
	/** The program has set the guest's wall clock (WasiToProgram's "clock"). */
	| { t: "clock"; ahead: bigint }
	| { t: "log"; msg: string };

/** What an embedder's import module (WasiExecOptions.imports) is made with. */
export interface WasiImportContext {
	/** The program's path: the one it was started by (its argv[0]), or its file's if that has no slash. */
	readonly name: string;
	/** The wasi-threads thread this instance is for, 0 for the program's own. */
	readonly tid: number;
	/** The program's memory; throws until the module is instantiated (its imports can use it, the factory not yet). */
	readonly memory: WebAssembly.Memory;
}
/** The default export of an embedder's import module: makes the functions a program may import, once per program and thread. */
export type WasiImportFactory = (ctx: WasiImportContext) => WebAssembly.ModuleImports | Promise<WebAssembly.ModuleImports>;

/** The owner's handle on a program's worker (WasiExecOptions.spawn). */
export interface WasiProgramEndpoint {
	post(msg: WasiToProgram, transfer?: ArrayBuffer[]): void;
	listen(h: {
		message(msg: WasiFromProgram): void;
		/** An uncaught error in the worker (or one that failed to start). */
		error(err: unknown): void;
		/** The worker thread ended (also after terminate()). */
		exit(): void;
	}): void;
	/** End the worker now, even in the middle of a computation. */
	terminate(): void;
	/**
	 * The worker thread's CPU time (us) since it started, read on that
	 * thread wherever it is (computing, waiting): Node's worker.cpuUsage().
	 * Where there is none, a threaded program's process clock counts the
	 * other threads once they returned.
	 */
	cpuUsage?(): Promise<number>;
}

/** The worker's way to its owner (its entry's port). */
export interface WasiProgramPort {
	post(msg: WasiFromProgram, transfer?: ArrayBuffer[]): void;
	listen(handler: (msg: WasiToProgram) => void): void;
}

/**
 * A program's worker (called by the worker's entry): run the program a
 * "start" brings; once it has ended by itself ("exit" sent), the owner may
 * send the next one.
 */
export function serveWasiProgram(port: WasiProgramPort): void {
	let prog: Program | undefined;
	port.listen((msg) => {
		if (msg.t === "start" && !prog) {
			const p = prog = new Program(port, msg.args, msg.env, new Map(msg.preopens), msg.channel);
			void p.run(msg).finally(() => {
				if (prog === p) prog = undefined;
			});
		} else if (msg.t === "reply") {
			prog?.reply(msg.body);
		} else if (msg.t === "clock") {
			prog?.wallSet(msg.ahead);
		}
	});
}

/** pp_fork()'s `stack` and `pid`, and what the call answers once the stack is rewound to it. */
interface Forking {
	stack: number;
	out: number;
	err: number;
	pid: number;
}

interface Reply {
	/** The errno as WASI's, and as Linux's. */
	err: number;
	linux: number;
	data: Uint8Array;
}

class Program {
	memory: WebAssembly.Memory | undefined;
	#name = "";
	#port: WasiProgramPort;
	#args: Uint8Array[];
	#env: Uint8Array[];
	#preopens: Map<number, Uint8Array>;
	/** The first preopen's number at the start: those from 3 up to it are inherited descriptors (kwwasi.c, extend()). */
	#preopen: number;
	/** Takes the reply to the request in flight (one at a time; the message path). */
	#pending: ((body: Uint8Array) => void) | undefined;
	/** The message path's sleeps so far (ns): the owner, which counts this thread's time from its messages, does not see them otherwise. */
	#slept = 0n;
	/** The shared channel, its control words and the last request's number (the shared path). */
	#ch: SharedArrayBuffer | undefined;
	#ctl: Int32Array | undefined;
	#seq = 0;
	#clock: ProgramClock = { real: 0n, mono: 0n, start: 0n };
	/** The guest's clocks less performance.now() (ns): realtime's, and monotonic's as a number (exact below 2^53 ns). */
	#realBase = 0n;
	#monoBase = 0;
	/** When this thread started: the host's clock, and its CPU time then (us; a worker runs one program after another). */
	#runStart = 0n;
	#cpu0 = 0;
	/** A threaded program's CPU words (start's `cpu`: CPU_DONE, CPU_LIVE). */
	#cpuDone: BigInt64Array | undefined;
	#cpuLive: Int32Array | undefined;
	/** The other threads' CPU time (ns) the owner gave last (H_CPU), when (performance.now()), and the last process clock this thread read. */
	#cpuOthers = 0n;
	#cpuAsked = -Infinity;
	#cpuLast = 0n;
	/** START's identity, when the program imports POSIX_MODULE (and so may catch signals). */
	#posix: { ids: number[]; cwd: Uint8Array; exe: Uint8Array } | undefined;
	/** This thread's number, the first one's is the pid; the list of its locks (thread_robust, 0: none); and once it is to end by thread_exit, the word to clear (0: none). */
	#tid = 0;
	#robust = 0;
	#leaving: number | undefined;
	/** WORD_WAKES and WORD_WAITERS: the threaded program's (start's `cpu`), or this one thread's own. */
	#words: Int32Array = new Int32Array(CPU_BYTES / 4);
	#embedded: string[] = [];
	/** The program can fork (ASYNCIFY), and is entered: its instance, the globals that a child gets, and this thread's entry. */
	#forks = false;
	#instance: WebAssembly.Instance | undefined;
	#thread: { tid: number; arg: number } | undefined;
	/** A shared memory's maximum (pages). */
	#maximum: number | undefined;
	/** How many calls to the embedder's functions this thread is in, which may call the program back, and so may others while it waits (`#asleep`, #pending). */
	#outside = 0;
	#asleep = false;
	/** A fork in progress. */
	#fork: Forking | undefined;
	/** This thread sees kwwasi's EV_SIGNAL and EV_NOTED in CH_SIGNAL (the shared path, the program's own thread); else #sigtake() asks. */
	#sigHint = false;
	/** The word for signals (pp_sigword(), 0: none), and that the owner has the program's memory for it. */
	#word = 0;
	#memoryTold = false;
	/** The memory is the owner's shared one, not the module's own. */
	#ownersMemory = false;
	/** 1 once there is a timer by CPU time (CPU_TIMERS): kwwasi is told the CPU times before each request (#cpu()). */
	#cpuTimers: Int32Array = new Int32Array(1);
	/** ProgramClock's `wall` and `set`, as this thread saw it last. */
	#wall: SharedArrayBuffer | undefined;
	#wallWords: Int32Array | undefined;
	#wallSeen = 0;

	constructor(port: WasiProgramPort, args: Uint8Array[], env: Uint8Array[], preopens: Map<number, Uint8Array>, channel?: SharedArrayBuffer) {
		this.#port = port;
		this.#args = args;
		this.#env = env;
		this.#preopens = preopens;
		this.#preopen = Math.min(...preopens.keys());
		this.#ch = channel;
		this.#ctl = channel && new Int32Array(channel, 0, CH_DATA / 4);
		this.#wait = channel && new BigInt64Array(channel, 0, CH_DATA / 8);
	}

	/** The channel's control words as BigInt64 (CH_WAITED, CH_WAITING), or undefined without a channel. */
	#wait: BigInt64Array | undefined;
	/** This thread begins to wait (CH_WAITING). */
	#waitBegin(): void {
		if (this.#wait) Atomics.store(this.#wait, CH_WAITING, hostClockNs());
	}
	/** Its wait has ended: added to CH_WAITED. */
	#waitEnd(): void {
		const w = this.#wait;
		if (!w) return;
		const since = Atomics.load(w, CH_WAITING);
		if (since) Atomics.add(w, CH_WAITED, hostClockNs() - since);
		Atomics.store(w, CH_WAITING, 0n);
	}

	#exit(code: number, msg = "", failed = false): void {
		this.#port.post({ t: "exit", code, msg, failed });
	}

	/**
	 * Instantiate the module and run `_start`, or for a thread
	 * `wasi_thread_start`; ends with an "exit" message, or "done" for a
	 * thread that returned.
	 */
	async run(start: Extract<WasiToProgram, { t: "start" }>): Promise<void> {
		const { module, name, thread } = start;
		this.#name = name;
		this.#posix = start.posix;
		this.#preopen = start.preopen ?? this.#preopen;
		this.#maximum = start.memoryType?.maximum;
		this.#thread = thread ?? start.fork?.thread;
		const exported = new Map(WebAssembly.Module.exports(module).map((e) => [e.name, e.kind]));
		this.#forks = ASYNCIFY.every((f) => exported.get(f) === "function") && exported.get(STACK_POINTER) === "global";
		this.#tid = thread?.tid ?? start.posix?.ids[0] ?? 0;
		this.#embedded = start.embedded ?? [];
		this.#sigHint = !!this.#ctl && !thread;
		this.#clock = start.clock;
		this.#realBase = originNs + start.clock.real;
		this.#monoBase = Number(originNs + start.clock.mono);
		this.#wall = start.clock.wall;
		this.#wallWords = this.#wall && new Int32Array(this.#wall, 0, 1);
		this.#wallSeen = start.clock.set ?? 0;
		if (start.cpu) this.#sigHint = false; // a program with threads
		this.#runStart = hostClockNs();
		this.#cpu0 = Math.round(threadCpuUs?.() ?? 0);
		if (start.cpu) {
			this.#cpuDone = new BigInt64Array(start.cpu, 0, 1);
			this.#cpuLive = new Int32Array(start.cpu, CPU_LIVE * 4, 1);
			this.#words = new Int32Array(start.cpu);
			this.#cpuTimers = new Int32Array(start.cpu, CPU_TIMERS * 4, 1);
			// The owner's samples of this worker's CPU time count from here (threads run on the shared path only).
			if (this.#ch && threadCpuUs) Atomics.store(new BigInt64Array(this.#ch, 0, CH_DATA / 8), CH_CPU0, BigInt(this.#cpu0));
		}
		let instance: WebAssembly.Instance;
		try {
			// env.memory: the owner's shared one, or one of this program's own.
			this.#ownersMemory = !!start.memory;
			this.memory = start.memory ?? (start.memoryType && new WebAssembly.Memory(start.memoryType));
			const imports = this.imports(module);
			for (const [mod, url] of Object.entries(start.imports ?? {})) imports[mod] = await this.#embedderModule(mod, url, module, name, thread?.tid ?? 0);
			instance = await WebAssembly.instantiate(module, imports);
		} catch (e) {
			return this.#exit(126, `kwwasi: ${name}: ${(e as Error)?.message ?? e}`);
		}
		if (!this.memory) {
			const memory = instance.exports.memory;
			if (!(memory instanceof WebAssembly.Memory)) return this.#exit(126, `kwwasi: ${name}: exports no memory`);
			this.memory = memory;
		}
		try {
			this.#instance = instance;
			if (start.fork) this.#become(start.fork);
			// A child that a thread forked has that thread's frames, and is as any program else.
			const of = this.#thread, { _start, wasi_thread_start } = instance.exports as Record<string, (...a: number[]) => void>;
			const entry = of ? () => wasi_thread_start!(of.tid, of.arg) : _start!;
			// Shared: the imports block, so the entry runs to its end right here (threads run on that path only, the owner checked); else they suspend.
			const enter = this.#ch ? entry : WebAssembly.promising(entry);
			for (;;) {
				const left = enter() as void | Promise<void>;
				if (left) await left;
				if (!this.#fork) break;
				const again = this.#forked(this.#fork);
				if (again) await again;
			}
			// Of a thread's frames the last returned, also in a forked child, which may have threads of its own by now.
			if (of) return this.#threadOver(0);
			this.#exit(0);
		} catch (e) {
			if (this.#leaving !== undefined) return this.#threadOver(this.#leaving);
			if (e instanceof ProcExit) return this.#exit(e.code);
			const msg = e instanceof WebAssembly.RuntimeError ? `wasm trap: ${e.message}` : `${(e as Error)?.message ?? e}`;
			this.#exit(134, `kwwasi: ${name}: ${msg}${thread ? ` (in thread ${thread.tid})` : ""}`, true);
		}
	}

	/**
	 * This thread has returned, or left by thread_exit, and its stack is
	 * unwound: it is none of the program's for kwwasi any more, its locks are
	 * marked, and last `word` is cleared for who waits for it. The program goes on in its others: the
	 * owner ends it with the last ("done"). One without a shared memory has no other.
	 */
	#threadOver(word: number): void {
		if (!this.#cpuLive) return this.#exit(0);
		// Threads run on the shared path only, so none of these is a promise.
		if (this.#posix) {
			// Its word for signals is no more once somebody may know that it is over.
			Atomics.store(this.#ctl!, CH_WORD, 0);
			this.#call(R_THREAD_END, new Enc());
			this.#orphan();
			if (word) {
				const mem = this.#i32;
				Atomics.store(mem, word >>> 2, 0);
				Atomics.notify(mem, word >>> 2);
				this.#wake(word, 0xffffffff);
			}
		}
		this.#port.post({ t: "done", cpu: threadCpuUs ? this.#threadCpu() : undefined });
	}

	/** Call one of ASYNCIFY's. */
	#asyncify(name: string, ...args: number[]): void {
		(this.#instance!.exports[name] as (...a: number[]) => void)(...args);
	}
	/** The globals that the program exports and that can be set, those with a number: the others (a vector's, a reference's) have no value here that could be sent. */
	#globals(): Array<[string, WebAssembly.Global]> {
		return Object.entries(this.#instance!.exports).filter((e): e is [string, WebAssembly.Global] => {
			const g = e[1];
			if (!(g instanceof WebAssembly.Global)) return false;
			try {
				const v = g.value;
				if (typeof v !== "number" && typeof v !== "bigint") return false;
				g.value = v; // throws for a constant
				return true;
			} catch {
				return false;
			}
		});
	}
	/**
	 * pp_fork(u32 flags, void *stack, u32 room, i32 *pid), called twice: the
	 * first time it has the program unwind its stack, whatever it returns, and
	 * run() goes on from there; then it is where the rewound stack ends, in the
	 * parent and in the child. PP_FORK_SHARED makes a copy all the same.
	 */
	#forkCall(flags: number, stack: number, room: number, out: number): number {
		const f = this.#fork;
		if (f) {
			this.#fork = undefined;
			this.#asyncify("asyncify_stop_rewind");
			return f.err || this.#put32(f.out, f.pid);
		}
		// Every frame below has to be the program's, down to the entry: not the embedder's, nor one that came in while the program waits, or before it was entered.
		if (!this.#forks || !this.#instance || this.#outside || this.#asleep || this.#pending) return E.NOTSUP;
		stack >>>= 0, room >>>= 0, out >>>= 0;
		if (!this.#inside(out, 4) || !stack || !this.#inside(stack, room)) return E.FAULT;
		if (flags & ~1 || stack % 4 || room < FORK_ROOM) return E.INVAL;
		this.#dv.setUint32(stack, stack + FORK_HEADER, true);
		this.#dv.setUint32(stack + 4, stack + room, true);
		this.#fork = { stack, out, err: 0, pid: 0 };
		this.#asyncify("asyncify_start_unwind", stack);
		return E.SUCCESS;
	}
	/**
	 * The entry returned with a fork begun: the copy is made and kwwasi asked, and the
	 * stack is to be rewound by the next call of the entry. The memory first, so
	 * that there is no child yet if there is no room for it.
	 */
	#forked(f: Forking): Maybe<void> {
		this.#asyncify("asyncify_stop_unwind");
		const state: WasiForkState = { globals: this.#globals().map(([name, g]) => [name, g.value as number | bigint]), stack: f.stack, out: f.out, thread: this.#thread, word: this.#word };
		let memory: WebAssembly.Memory | undefined;
		const answer = (err: number, pid = 0) => {
			f.err = err;
			f.pid = pid;
			this.#asyncify("asyncify_start_rewind", f.stack);
		};
		try {
			const from = this.#u8;
			// Other threads may go on writing to it, as those of a native program do.
			if (this.#ownersMemory) {
				memory = new WebAssembly.Memory({ initial: from.length / WASM_PAGE, maximum: this.#maximum, shared: true } as WebAssembly.MemoryDescriptor);
				new Uint8Array(memory.buffer).set(from);
			} else state.memory = from.slice().buffer;
		} catch {
			return answer(wasiErrno(ENOMEM));
		}
		return then(this.#call(R_FORK, new Enc()), (r) => {
			if (r.err) return answer(r.err);
			const pid = this.#u32(r);
			this.#port.post({ t: "forked", pid, state, memory, preopens: [...this.#preopens], preopen: this.#preopen }, state.memory && [state.memory]);
			answer(0, pid);
		});
	}
	/** In a child, before its entry: the instance is the program's as it starts, and becomes its parent's, on the way back to the call. */
	#become(f: WasiForkState): void {
		if (f.memory) {
			const more = f.memory.byteLength - this.memory!.buffer.byteLength;
			if (more > 0) this.memory!.grow(more / WASM_PAGE);
			this.#u8.set(new Uint8Array(f.memory));
		}
		const globals = new Map(this.#globals());
		for (const [name, v] of f.globals) globals.get(name)!.value = v;
		if (f.word) this.#setWord(f.word);
		this.#fork = { stack: f.stack, out: f.out, err: 0, pid: 0 };
		this.#asyncify("asyncify_start_rewind", f.stack);
	}

	/** kwwasi's reply to the request in flight. */
	reply(body: Uint8Array): void {
		const p = this.#pending;
		this.#pending = undefined;
		p?.(body);
	}

	get #u8(): Uint8Array<ArrayBuffer> {
		return new Uint8Array(this.memory!.buffer as ArrayBuffer);
	}
	get #i32(): Int32Array {
		return new Int32Array(this.memory!.buffer);
	}
	get #dv(): DataView {
		return new DataView(this.memory!.buffer);
	}

	/**
	 * One request to kwwasi and its reply (the owner checked the frame). The
	 * shared path returns at once with a view of the channel, valid until the
	 * next request; the message path returns a promise. `tail`: the rest of
	 * the payload (a write's data, views of the program's memory), copied
	 * once, into the channel or the frame.
	 */
	#call(op: number, req: Enc, tail?: Uint8Array[]): Maybe<Reply> {
		// With timers by CPU time: they go off now, if they are to.
		return this.#timed() && op !== H_CPU ? then(this.#cpu(), () => this.#ask(op, req, tail)) : this.#ask(op, req, tail);
	}
	/** Is there a timer by CPU time? */
	#timed(): boolean {
		return Atomics.load(this.#cpuTimers, 0) !== 0;
	}
	/** #call() alone. */
	#ask(op: number, req: Enc, tail?: Uint8Array[]): Maybe<Reply> {
		const toReply = (body: Uint8Array): Reply => {
			const err = new DataView(body.buffer, body.byteOffset, body.byteLength).getInt32(0, true);
			return { err: err ? wasiErrno(err) : 0, linux: err, data: body.subarray(4) };
		};
		const ch = this.#ch, ctl = this.#ctl;
		if (!ch || !ctl) {
			if (tail) for (const t of tail) req.bytes(t);
			// The Enc's buffer goes with the message: this request is its only use.
			const frame = req.frame(op);
			return new Promise<Uint8Array>((resolve) => {
				this.#pending = resolve;
				this.#port.post({ t: "request", frame, at: hostClockNs(), slept: this.#slept }, [frame.buffer as ArrayBuffer]);
			}).then(toReply);
		}
		const more = tail ? tail.reduce((n, t) => n + t.length, 0) : 0;
		const head = req.frame(op, more);
		if (!channelRoom(ch, head.length + more)) return { err: E.NAMETOOLONG, linux: EBIG, data: new Uint8Array() };
		const area = new Uint8Array(ch, CH_DATA, head.length + more);
		area.set(head);
		if (tail) {
			let at = head.length;
			for (const t of tail) {
				area.set(t, at);
				at += t.length;
			}
		}
		Atomics.store(ctl, CH_LEN, area.length);
		const seq = ++this.#seq | 0;
		Atomics.store(ctl, CH_REQ, seq);
		Atomics.notify(ctl, CH_REQ);
		if (Atomics.load(ctl, CH_REP) !== seq) {
			const t = performance.now();
			while (Atomics.load(ctl, CH_REP) !== seq && performance.now() - t < SPIN_MS) pause?.();
		}
		if (Atomics.load(ctl, CH_REP) !== seq) {
			this.#waitBegin();
			for (let rep; (rep = Atomics.load(ctl, CH_REP)) !== seq;) Atomics.wait(ctl, CH_REP, rep);
			this.#waitEnd();
		}
		return toReply(new Uint8Array(ch, CH_DATA, Atomics.load(ctl, CH_LEN)));
	}
	/** Sleep `ms` (poll_oneoff with only clocks). */
	#sleep(ms: number): Maybe<void> {
		// setTimeout() drops the fraction of a millisecond, which would end the sleep early.
		if (!this.#ctl) {
			const t = hostClockNs();
			this.#asleep = true;
			return new Promise((r) => setTimeout(() => {
				this.#asleep = false;
				this.#slept += hostClockNs() - t;
				r();
			}, Math.ceil(ms)));
		}
		this.#waitBegin();
		Atomics.wait(this.#ctl, CH_SLEEP, 0, ms);
		this.#waitEnd();
	}

	#bytes(ptr: number, len: number): Uint8Array {
		return this.#u8.slice(ptr, ptr + len);
	}
	#iovs(ptr: number, n: number): Array<[number, number]> {
		const dv = this.#dv;
		return Array.from({ length: n }, (_, i) => [dv.getUint32(ptr + i * 8, true), dv.getUint32(ptr + i * 8 + 4, true)]);
	}
	/** A filestat: preview 1's 64 bytes (u64 nlink), or preview 0's 56 (u32 nlink at 20, the rest 8 bytes earlier). */
	#putFilestat(ptr: number, st: LinuxStat, p0: boolean): void {
		const dv = this.#dv;
		dv.setBigUint64(ptr, st.dev, true);
		dv.setBigUint64(ptr + 8, st.ino, true);
		dv.setUint8(ptr + 16, fileType(st.mode));
		let at = ptr + 24;
		if (p0) {
			dv.setUint32(ptr + 20, st.nlink > 0xffffffffn ? 0xffffffff : Number(st.nlink), true);
		} else {
			dv.setBigUint64(at, st.nlink, true);
			at += 8;
		}
		dv.setBigUint64(at, st.size, true);
		dv.setBigUint64(at + 8, st.atim, true);
		dv.setBigUint64(at + 16, st.mtim, true);
		dv.setBigUint64(at + 24, st.ctim, true);
	}
	#strings(list: Uint8Array[], ptrs: number, buf: number): number {
		const u8 = this.#u8, dv = this.#dv;
		list.forEach((s, i) => {
			dv.setUint32(ptrs + i * 4, buf, true);
			u8.set(s, buf);
			u8[buf + s.length] = 0;
			buf += s.length + 1;
		});
		return E.SUCCESS;
	}
	#sizes(list: Uint8Array[], countPtr: number, sizePtr: number): number {
		this.#dv.setUint32(countPtr, list.length, true);
		this.#dv.setUint32(sizePtr, list.reduce((n, s) => n + s.length + 1, 0), true);
		return E.SUCCESS;
	}
	/** The u32 or u64 at the start of a reply's result. */
	#u32(r: Reply): number {
		return new DataView(r.data.buffer, r.data.byteOffset, r.data.byteLength).getUint32(0, true);
	}
	#u64(r: Reply): bigint {
		return new DataView(r.data.buffer, r.data.byteOffset, r.data.byteLength).getBigUint64(0, true);
	}

	/** Spread `data` over the iovecs at `iovs`; the bytes placed. */
	#scatter(iovs: number, n: number, data: Uint8Array): number {
		return this.#spread(this.#iovs(iovs, n), data);
	}
	#spread(iovs: Array<[number, number]>, data: Uint8Array): number {
		const u8 = this.#u8;
		let at = 0;
		for (const [p, l] of iovs) {
			if (at >= data.length) break;
			const take = Math.min(l, data.length - at);
			u8.set(data.subarray(at, at + take), p);
			at += take;
		}
		return at;
	}
	/**
	 * fd_read and fd_pread (`offset`). One request has at most MAX_IO bytes; for a program with a
	 * module of the host's others follow, so that a call is as long as Linux's.
	 */
	#read(fd: number, iovs: number, n: number, nread: number, offset?: bigint): Maybe<number> {
		const list = this.#iovs(iovs, n), total = list.reduce((s, [, l]) => s + l, 0);
		const req = new Enc().u32(fd).u32(Math.min(MAX_IO, total));
		if (offset !== undefined) req.u64(offset);
		const got = (done: number, r: Reply): Maybe<number> => {
			this.#spread(this.#part(list, done, r.data.length), r.data);
			done += r.data.length;
			if (!this.#posix || r.data.length < MAX_IO || done >= total) return this.#put32(nread, done);
			return then(this.#call(R_READ_ON, new Enc().u32(fd).u32(Math.min(MAX_IO, total - done)).u64(offset === undefined ? -1n : offset + BigInt(done))), (r) => got(done, r.err ? { ...r, data: new Uint8Array() } : r));
		};
		return then(this.#call(offset === undefined ? R_READ : R_PREAD, req), (r) => r.err || got(0, r));
	}
	/** sock_recv: riflags 1 RECV_PEEK, 2 RECV_WAITALL; roflags 1 RECV_DATA_TRUNCATED. */
	#recv(fd: number, iovs: number, n: number, riflags: number, nread: number, roflags: number): Maybe<number> {
		if (riflags & ~3) return E.INVAL;
		return then(this.#call(R_RECV, new Enc().u32(fd).u32(Math.min(MAX_IO, this.#iovs(iovs, n).reduce((s, [, l]) => s + l, 0))).u32(riflags)), (r) => {
			if (r.err) return r.err;
			this.#dv.setUint32(nread, this.#scatter(iovs, n, r.data.subarray(4)), true);
			this.#dv.setUint16(roflags, this.#u32(r) & 1, true);
			return E.SUCCESS;
		});
	}
	/** fd_write, fd_pwrite (`offset`) and sock_send (`op` R_SEND, siflags 0); more than MAX_IO as #read(). */
	#write(fd: number, iovs: number, n: number, nwritten: number, offset?: bigint, op?: number): Maybe<number> {
		const req = new Enc().u32(fd);
		if (offset !== undefined) req.u64(offset);
		if (op === R_SEND) req.u32(0);
		const list = this.#iovs(iovs, n), total = list.reduce((s, [, l]) => s + l, 0);
		const data = (from: number) => {
			const u8 = this.#u8;
			return this.#part(list, from, MAX_IO).map(([p, l]) => u8.subarray(p, p + l));
		};
		const sent = (done: number, r: Reply): Maybe<number> => {
			const some = r.err ? 0 : this.#u32(r);
			done += some;
			if (!this.#posix || op !== undefined || some < MAX_IO || done >= total) return this.#put32(nwritten, done);
			return then(this.#call(R_WRITE_ON, new Enc().u32(fd).u64(offset === undefined ? -1n : offset + BigInt(done)), data(done)), (r) => sent(done, r));
		};
		return then(this.#call(op ?? (offset === undefined ? R_WRITE : R_PWRITE), req, data(0)), (r) => r.err || sent(0, r));
	}
	#stat(op: number, req: Enc, out: number, p0: boolean): Maybe<number> {
		return then(this.#call(op, req), (r) => {
			if (r.err) return r.err;
			this.#putFilestat(out, decodeStat(r.data), p0);
			return E.SUCCESS;
		});
	}
	#times(atim: bigint, mtim: bigint, flags: number): [bigint, bigint] {
		// fstflags: 1 ATIM, 2 ATIM_NOW, 4 MTIM, 8 MTIM_NOW. -1 = now, -2 = omit.
		const a = flags & 2 ? -1n : flags & 1 ? atim : -2n;
		const m = flags & 8 ? -1n : flags & 4 ? mtim : -2n;
		return [a, m];
	}
	#simple(op: number, req: Enc): Maybe<number> {
		return then(this.#call(op, req), (r) => r.err);
	}
	/** A request whose result is a u32 (`fd`, a count) or u64 (a position) to store at `out`. */
	#scalar(op: number, req: Enc, out: number, wide: boolean): Maybe<number> {
		return then(this.#call(op, req), (r) => {
			if (r.err) return r.err;
			if (wide) this.#dv.setBigUint64(out, this.#u64(r), true);
			else this.#dv.setUint32(out, this.#u32(r), true);
			return E.SUCCESS;
		});
	}
	/** A request whose result is bytes for the program's buffer (`buf`, at most `len`; `used` gets the count). */
	#into(op: number, req: Enc, buf: number, len: number, used: number): Maybe<number> {
		return then(this.#call(op, req), (r) => {
			if (r.err) return r.err;
			const n = Math.min(len, r.data.length);
			this.#u8.set(r.data.subarray(0, n), buf);
			this.#dv.setUint32(used, n, true);
			return E.SUCCESS;
		});
	}
	/**
	 * Clock `id` (ns), undefined for one WASI does not define: 0 realtime and
	 * 1 monotonic (the guest's, ProgramClock), 2 the process's CPU time, 3
	 * this thread's (since it started; without threadCpuUs the time since the
	 * program or the thread started).
	 */
	#now(id: number): bigint | undefined {
		switch (id) {
			// hostClockNs() plus the offset, with one BigInt made (clock calls are hot).
			case 0:
				if (this.#wallWords && Atomics.load(this.#wallWords, WALL_SET) !== this.#wallSeen) {
					this.#wallSeen = Atomics.load(this.#wallWords, WALL_SET);
					this.wallSet(Atomics.load(new BigInt64Array(this.#wall!), WALL_AHEAD));
				}
				return BigInt(Math.round(performance.now() * 1e6)) + this.#realBase;
			case 1: return BigInt(Math.round(performance.now() * 1e6 + this.#monoBase));
			case 2: return this.#processCpu();
			case 3: return this.#threadCpu();
		}
		return undefined;
	}
	/** The guest's wall clock was set: it is `ahead` of its monotonic one now (ns). */
	wallSet(ahead: bigint): void {
		this.#realBase = BigInt(Math.round(this.#monoBase)) + ahead;
	}
	/**
	 * The CPU time (ns) of the process and of this thread: what the program computed, known here, and
	 * what kwwasi did for it, which is told the first and has its timers by these clocks go off.
	 */
	#cpu(): Maybe<[process: bigint, thread: bigint]> {
		const process = this.#processCpu(), thread = this.#threadCpu();
		// Without threadCpuUs both are the time that went by, which has the calls in it.
		return then(this.#ask(R_CPU, new Enc().u64(process).u64(thread).u32(threadCpuUs ? 0 : 1)), (r) => {
			if (r.err) return [process, thread];
			const v = new DataView(r.data.buffer, r.data.byteOffset, 16);
			return [v.getBigUint64(0, true), v.getBigUint64(8, true)];
		});
	}
	#threadCpu(): bigint {
		return threadCpuUs ? BigInt(Math.round((threadCpuUs() - this.#cpu0) * 1000)) : hostClockNs() - this.#runStart;
	}
	/**
	 * CPU time (ns) as the POSIX module has it, with that of the calls, which
	 * kwwasi has: of the process (`tid` 0), or of one of its threads; or an errno. Where
	 * the engine tells no CPU time, this thread's and the process's are real time, with the calls in it.
	 */
	#cpuTime(tid: number): Maybe<bigint | number> {
		if (!tid || tid === this.#tid) return then(this.#cpu(), (ns) => ns[tid ? 1 : 0]);
		return then(this.#call(R_THREAD_CPU, new Enc().u32(tid)), (r) => {
			if (r.err) return r.err;
			const calls = this.#u64(r);
			return then(this.#call(H_THREAD_CPU, new Enc().u32(tid === this.#posix!.ids[0] ? 0 : tid)), (r) => r.err || calls + this.#u64(r));
		});
	}
	/** The thread that a clock's number is of, to #cpuTime(), for a program with the POSIX module: preview 1's 2 and 3, and PH_CLOCK()'s. Undefined for any other. */
	#cpuClock(id: number): number | undefined {
		if (!this.#posix) return undefined;
		return id === 2 ? 0 : id === 3 ? this.#tid : id < 0 && id << 1 ? id & 0x7fffffff : undefined;
	}
	/**
	 * The process's CPU time: this thread's, and for a threaded program its
	 * other threads' too. Those that returned are in CPU_DONE; while others
	 * run, the owner adds theirs up now (H_CPU, a round trip; its answer is
	 * reused for CPU_ASK_MS). Never less than this thread read before.
	 */
	#processCpu(): bigint {
		if (!threadCpuUs) return hostClockNs() - this.#clock.start;
		const live = this.#cpuLive;
		if (!live) return this.#threadCpu();
		let others: bigint;
		// CPU_LIVE first: the owner adds a thread's time to CPU_DONE before it takes the thread from CPU_LIVE.
		if (Atomics.load(live, 0) <= 1) others = Atomics.load(this.#cpuDone!, 0);
		else {
			if (performance.now() - this.#cpuAsked >= CPU_ASK_MS) {
				const r = this.#call(H_CPU, new Enc()) as Reply;
				if (!r.err) {
					this.#cpuOthers = this.#u64(r);
					this.#cpuAsked = performance.now();
				}
			}
			others = this.#cpuOthers;
		}
		const t = this.#threadCpu() + others;
		if (t > this.#cpuLast) this.#cpuLast = t;
		return this.#cpuLast;
	}

	/**
	 * poll_oneoff. Subscriptions are 48 bytes in preview 1; preview 0's are
	 * 56, its clock subscription starting with a u64 `identifier` (so id,
	 * timeout and flags are 8 bytes later). Events are the same in both.
	 */
	#poll(inPtr: number, outPtr: number, nsubs: number, neventsPtr: number, p0: boolean): Maybe<number> {
		if (nsubs === 0) return E.INVAL;
		const dv = this.#dv;
		const size = p0 ? 56 : 48, clock = p0 ? 24 : 16;
		/** `until`: a moment of the wall clock that the program waits for, wherever that is set meanwhile (one with the POSIX module). */
		interface Sub { userdata: bigint; tag: number; fd: number; timeout: number; until?: bigint }
		const subs: Sub[] = [];
		const events: Array<{ sub: Sub; flags: number; error: number }> = [];
		for (let i = 0; i < nsubs; i++) {
			const p = inPtr + i * size;
			const tag = dv.getUint8(p + 8);
			const sub: Sub = { userdata: dv.getBigUint64(p, true), tag, fd: 0, timeout: Infinity };
			if (tag === 0) {
				// An absolute time (flags 1) is on the same clocks as clock_time_get.
				const id = dv.getUint32(p + clock, true), now = this.#now(id);
				let t = dv.getBigUint64(p + clock + 8, true);
				if (now === undefined) {
					events.push({ sub, flags: 0, error: E.INVAL });
					continue;
				}
				if (dv.getUint16(p + clock + 24, true) & 1) {
					if (id === 0 && this.#posix) sub.until = t;
					t = t > now ? t - now : 0n;
				}
				sub.timeout = Number(t) / 1e6;
			} else {
				sub.fd = dv.getUint32(p + 16, true);
			}
			subs.push(sub);
		}
		// An unknown clock: its event now, nothing waited for.
		if (events.length) subs.length = 0;
		const min = Math.min(...subs.map((s) => s.timeout));
		const fdSubs = subs.filter((s) => s.tag !== 0);
		const finish = () => {
			if (!events.length) for (const s of subs) if (s.tag === 0 && s.timeout <= min) events.push({ sub: s, flags: 0, error: 0 });
			const out = this.#dv;
			events.forEach((ev, i) => {
				const p = outPtr + i * 32;
				for (let j = 0; j < 32; j += 8) out.setBigUint64(p + j, 0n, true);
				out.setBigUint64(p, ev.sub.userdata, true);
				out.setUint16(p + 8, ev.error, true);
				out.setUint8(p + 10, ev.sub.tag);
				out.setUint16(p + 24, ev.flags, true);
			});
			out.setUint32(neventsPtr, events.length, true);
			return E.SUCCESS;
		};
		const ready = (data: Uint8Array) => {
			const rv = new DataView(data.buffer, data.byteOffset, data.byteLength);
			fdSubs.forEach((s, i) => {
				const revents = rv.getUint32(i * 4, true);
				if (revents & 0x8) events.push({ sub: s, flags: 0, error: E.IO }); // POLLERR
				else if (revents & 0x20) events.push({ sub: s, flags: 0, error: E.BADF }); // POLLNVAL
				else if (revents) events.push({ sub: s, flags: revents & 0x10 ? 1 : 0, error: 0 }); // POLLHUP
			});
		};
		const walls = subs.filter((s) => s.until !== undefined);
		if (walls.length && min > 0) {
			const until = walls.reduce((t, s) => s.until! < t ? s.until! : t, walls[0]!.until!), left = until - this.#now(0)!;
			const rest = Math.min(...subs.filter((s) => s.until === undefined).map((s) => s.timeout));
			const ns = rest === Infinity ? -1n : BigInt(Math.ceil(Math.min(rest * 1e6, Number(NS_MAX))));
			const req = new Enc().u64(ns).u64(left < NS_MAX ? left : NS_MAX).u32(fdSubs.length);
			for (const s of fdSubs) req.u32(s.fd).u32(s.tag === 1 ? 1 : 4); // POLLIN, POLLOUT
			return then(this.#call(R_POLL_WALL, req), (r) => {
				if (r.err) return r.err;
				const due = this.#u32(r) !== 0;
				// The moment may have come as another program set the clock, which its owner may not have told yet.
				if (due) this.wallSet(new DataView(r.data.buffer, r.data.byteOffset, 12).getBigInt64(4, true));
				ready(r.data.subarray(12));
				if (!events.length) for (const s of subs) if (s.tag === 0 && (s.until === undefined ? !due && s.timeout <= rest : due && s.until === until)) events.push({ sub: s, flags: 0, error: 0 });
				return finish();
			});
		}
		// A program that may catch signals sleeps in kwwasi, where one ends the sleep (EINTR).
		if (fdSubs.length || (this.#posix && min > 0 && !events.length)) {
			// kwwasi's timeout is an i32 of ms: a longer one takes several requests.
			const wait = (left: number): Maybe<number> => {
				const ms = Math.min(Math.ceil(left), 0x7fffffff);
				const req = new Enc().u32(left === Infinity ? -1 : ms).u32(fdSubs.length);
				for (const s of fdSubs) req.u32(s.fd).u32(s.tag === 1 ? 1 : 4); // POLLIN, POLLOUT
				return then(this.#call(R_POLL, req), (r) => {
					if (r.err) return r.err;
					if (left > ms && r.data.every((b) => !b)) return wait(left - ms);
					ready(r.data);
					return finish();
				});
			};
			return wait(min);
		}
		return min > 0 && min !== Infinity ? then(this.#sleep(min), finish) : finish();
	}

	/** An embedder's import module (WasiExecOptions.imports), made for this program: every function the program imports from it. */
	async #embedderModule(mod: string, url: string, module: WebAssembly.Module, name: string, tid: number): Promise<WebAssembly.ModuleImports> {
		const make = ((await import(/* @vite-ignore */ url)) as { default?: WasiImportFactory }).default;
		if (typeof make !== "function") throw new TypeError(`the host's import module ${mod} (${url}) has no default export to make it with`);
		const self = this;
		const made = await make({
			name,
			tid,
			get memory() {
				if (!self.memory) throw new Error("the program is not instantiated yet");
				return self.memory;
			},
		});
		// What it has from a class of the embedder's counts, what every object has from Object.prototype does not: the program names it.
		const has = (fn: string) => typeof made?.[fn] === "function" && (Object.hasOwn(made, fn) || !(fn in Object.prototype));
		for (const imp of WebAssembly.Module.imports(module)) {
			if (imp.module === mod && imp.kind === "function" && !has(imp.name))
				throw new TypeError(`imports ${mod}.${imp.name}, which the host's import module does not have`);
		}
		if (!this.#forks) return made;
		// They may call the program back, where it cannot fork (#forkCall()).
		const wrapped = Object.create(null) as Record<string, (...a: unknown[]) => unknown>;
		for (const imp of WebAssembly.Module.imports(module)) {
			if (imp.module !== mod || imp.kind !== "function") continue;
			const f = made[imp.name] as (...a: unknown[]) => unknown; // also one from a class
			wrapped[imp.name] = (...a) => {
				this.#outside++;
				try {
					return f(...a);
				} finally {
					this.#outside--;
				}
			};
		}
		return wrapped as WebAssembly.ModuleImports;
	}

	/** Is [ptr, ptr + len) in the program's memory? Address 0 is, for wasm, but it is C's NULL: only nothing is there. */
	#inside(ptr: number, len: number): boolean {
		return (ptr !== 0 || len === 0) && ptr + len <= this.memory!.buffer.byteLength;
	}
	/** The C string at `ptr` with its NUL, at most `max` bytes of it (undefined: NULL, none, or longer). */
	#cstr(ptr: number, max: number): Uint8Array | undefined {
		if (!ptr) return undefined;
		const u8 = this.#u8;
		for (let end = ptr; end < u8.length && end - ptr < max; end++) if (!u8[end]) return u8.slice(ptr, end + 1);
		return undefined;
	}

	/**
	 * What fd_prestat_dir_name says of `fd`: the preopen's name, or "fd:3" and
	 * so on for an inherited descriptor below it. Who looks for preopens from 3
	 * on ends at the first BADF. wasi-libc goes on past one that is no directory; zig's
	 * std does not look at that, asks each for its name, and needs all of them to differ.
	 */
	#preopenName(fd: number): Uint8Array | undefined {
		return this.#preopens.get(fd) ?? (fd >= 3 && fd < this.#preopen ? new TextEncoder().encode(`fd:${fd}`) : undefined);
	}

	/**
	 * Does this host serve functions of that import module to a program (`has` of a module's name)? What imports() gives,
	 * so not WASI_MEMORY's module, which has none; thread-spawn needs the shared path (wasi-exec.ts refuses it on the other).
	 */
	#serves(module: string): boolean {
		return WASI_MODULES.includes(module) || HOST_FUNCTIONS.has(module) || this.#embedded.includes(module) || (module === WASI_THREAD_SPAWN.module && !!this.#ch);
	}

	/**
	 * Can the owner set a word of the program's memory while the program computes (sigword)? In a shared memory: that of a program with
	 * threads, or one of its own where it imports sigword (wasi-exec.ts, shareMemory()). Not on the message path, which is where there is none.
	 */
	#reachable(): boolean {
		return !!this.#ctl && typeof SharedArrayBuffer !== "undefined" && (this.memory?.buffer as ArrayBufferLike) instanceof SharedArrayBuffer;
	}

	/** `has` of a HOST_NAMES module: (const char *name, u32 *has: 1 or 0). */
	#has(module: string) {
		return (ptr: number, out: number): number => {
			const s = this.#cstr(ptr >>>= 0, NAME_ASKED);
			if ((!s && !this.#inside(ptr, NAME_ASKED)) || !this.#inside(out >>>= 0, 4)) return E.FAULT;
			const name = s ? new TextDecoder().decode(s.subarray(0, -1)) : "";
			// Only a program that is made for it can fork, and only one whose memory the owner can write has a word for signals.
			const can = name === "sigword" ? this.#reachable() : this.#forks || (name !== "fork" && name !== "PP_FORK_SHARED");
			this.#dv.setUint32(out, can && (HOST_FUNCTIONS.get(module)!.includes(name) || HOST_NAMES.get(module)!.has(name) || this.#serves(name)) ? 1 : 0, true);
			return E.SUCCESS;
		};
	}

	/**
	 * A system call made here, for these modules' functions: each argument a
	 * number, or [IN, OUT or INOUT, length] of a buffer (`data`: the IN and INOUT ones' bytes).
	 */
	#sys(nr: number, args: Array<number | bigint | [kind: number, len: number]>, data?: Uint8Array[]): Maybe<Reply> {
		const req = new Enc(8 + args.length * 16).u32(nr).u32(args.length);
		for (const a of args) {
			if (typeof a !== "object") req.u32(IMM).u32(0).u64(BigInt(a));
			else req.u32(a[0]).u32(a[1]).u64(0n);
		}
		return this.#call(R_SYSCALL, req, data);
	}

	/**
	 * A result struct for the program, by the POSIX module's rule for one that
	 * may grow: as much of it as fits in `size`, 0 in the rest of that, and the
	 * bytes known here at `known`. `call` makes it, once both
	 * pointers were checked, or why there is none.
	 */
	#grown(out: number, size: number, known: number, call: () => Maybe<Uint8Array | number>): Maybe<number> {
		out >>>= 0, size >>>= 0, known >>>= 0;
		if (!this.#inside(out, size) || !this.#inside(known, 4)) return E.FAULT;
		return then(call(), (b) => {
			if (typeof b === "number") return b;
			this.#u8.fill(0, out, out + size).set(b.subarray(0, size), out);
			this.#dv.setUint32(known, b.length, true);
			return E.SUCCESS;
		});
	}
	/**
	 * A struct that the program filled in, by the same rule: a copy of the
	 * `want` bytes that are known here, or why not: INVAL for less (the
	 * first version's), before its pointer is looked at, FAULT, or INVAL for one that has more, not 0.
	 */
	#given(ptr: number, size: number, want: number): Uint8Array | number {
		ptr >>>= 0, size >>>= 0;
		if (size < want) return E.INVAL;
		if (!this.#inside(ptr, size)) return E.FAULT;
		return this.#more(ptr, size, want) ? E.INVAL : this.#u8.slice(ptr, ptr + want);
	}
	/** Has a struct of `size` bytes anything after the `known` ones? */
	#more(ptr: number, size: number, known: number): boolean {
		return this.#u8.subarray(ptr + known, ptr + size).some((b) => b !== 0);
	}
	/** #grown() of the `n` bytes that `fill` writes from `call`'s reply. */
	#struct(out: number, size: number, known: number, n: number, call: () => Maybe<Reply> | number, fill: (r: Reply, dv: DataView, b: Uint8Array) => void): Maybe<number> {
		return this.#grown(out, size, known, () => {
			const got = call();
			return typeof got === "number" ? got : then(got, (r) => {
				if (r.err) return r.err;
				const b = new Uint8Array(n);
				fill(r, new DataView(b.buffer), b);
				return b;
			});
		});
	}
	/** `call`'s result at `out`, `size` bytes, once that was checked: `put` places it. */
	#result(out: number, size: number, call: () => Maybe<Reply> | number, put: (r: Reply) => number): Maybe<number> {
		if (!this.#inside(out, size)) return E.FAULT;
		const got = call();
		return typeof got === "number" ? got : then(got, (r) => r.err || put(r));
	}
	/** A u32 (or an i32) result. */
	#put32(out: number, v: number): number {
		this.#dv.setUint32(out, v, true);
		return E.SUCCESS;
	}
	/** The bytes that `call` gives and a NUL at `buf`, by the POSIX module's rule for a string: RANGE for less `room`, and how much it needs at `len` either way. */
	#string(buf: number, room: number, len: number, call: () => Maybe<Uint8Array | number>): Maybe<number> {
		buf >>>= 0, room >>>= 0, len >>>= 0;
		if (!this.#inside(buf, room) || !this.#inside(len, 4)) return E.FAULT;
		return then(call(), (s) => {
			if (typeof s === "number") return s;
			this.#put32(len, s.length + 1);
			if (room <= s.length) return E.RANGE;
			this.#u8.set(s, buf);
			this.#u8[buf + s.length] = 0;
			return E.SUCCESS;
		});
	}

	/**
	 * POSIX_MODULE's functions (test/wasi/posix.h), a method for each section
	 * of the header (POSIX_SECTIONS), in its order. Each returns a WASI errno
	 * and has its result at a pointer (u32). Errors are looked for in the header's order:
	 * the size of a struct that the program filled in (INVAL), the pointers
	 * (FAULT), flags and values (INVAL), all before the request, so that
	 * no child or signal is taken and then lost, and then what the call says.
	 */
	#posixCalls(): Record<string, (...a: any[]) => Maybe<number>> {
		return {
			has: this.#has(POSIX_MODULE),
			...this.#processCalls(), ...this.#fileCalls(), ...this.#descriptorCalls(), ...this.#terminalCalls(),
			...this.#threadCalls(), ...this.#ipcCalls(), ...this.#socketCalls(),
		};
	}

	/** The processes' section: pp_*. */
	#processCalls(): Record<string, (...a: any[]) => Maybe<number>> {
		const setids = (...a: number[]) => {
			const req = new Enc();
			for (const v of a) req.u32(v);
			return this.#simple(R_SETIDS, req);
		};
		/** A path of the program's for `call`. */
		const named = (ptr: number, call: (path: Uint8Array) => Maybe<number>) => {
			const s = this.#cstr(ptr >>>= 0, PATH_MAX);
			return s ? call(s) : this.#inside(ptr, PATH_MAX) ? E.NAMETOOLONG : E.FAULT;
		};
		const failed = (r: Reply) => r.err;
		/** One to send, or 0 for none. */
		const signal = (sig: number) => sig >>> 0 < 32 || (sig >= SIGRTMIN && sig <= SIGNALS);
		/** One caught signal in `mask` as struct pp_siginfo: u32 signal, code, i32 pid, u32 uid, i32 value, u32 state, status, i32 timer, u32 overrun, as kwwasi has them. */
		const signalled = (op: number) => (mask: bigint, ns: bigint, out: number, size: number, known: number) =>
			this.#struct(out, size, known, SIGINFO_SIZE, () => this.#call(op, new Enc().u64(mask).u64(ns)), (r, _dv, b) => b.set(r.data.subarray(0, SIGINFO_SIZE)));
		/** `pid`, or this process, whichever thread asks. */
		const process = (pid: number) => pid || this.#posix!.ids[0]!;
		/** What is left of a timer and its interval at `out`, if that is not 0. */
		const left = (out: number) => (r: Reply) => {
			if (!r.err && out) this.#u8.set(r.data.subarray(0, 16), out);
			return r.err;
		};
		return {
			// (u32 which, u64 *value)
			limit: (which: number, out: number) => {
				if (!this.#inside(out >>>= 0, 8)) return E.FAULT;
				const v = LIMITS[which >>>= 0];
				if (v === undefined && (which < LIMITS_ASKED || which >= LIMITS_END)) return E.INVAL;
				return then(v ?? then(this.#call(R_LIMIT, new Enc().u32(which)), (r) => r.err ? r : this.#u64(r)), (v) => {
					if (typeof v === "object") return v.err;
					this.#dv.setBigUint64(out, BigInt(v), true);
					return E.SUCCESS;
				});
			},
			// (struct pp_start_info *, u32 size, u32 *known): u32 pid, ppid, uid, euid, gid, egid, u64 the signals blocked and ignored, i32 the preopen, u32 0
			start_info: (out: number, size: number, known: number) => this.#struct(out, size, known, START_INFO_SIZE, () => this.#call(R_START_SIGNALS, new Enc()), (r, dv, b) => {
				this.#posix!.ids.forEach((v, i) => dv.setUint32(i * 4, v, true));
				b.set(r.data.subarray(0, 16), 24);
				dv.setInt32(40, this.#preopen, true);
			}),
			// (buf, u32 room, u32 *len)
			start_cwd: (buf: number, room: number, len: number) => this.#string(buf, room, len, () => this.#posix!.cwd),
			start_exe: (buf: number, room: number, len: number) => this.#string(buf, room, len, () => this.#posix!.exe),
			// (i32 *pid)
			getppid: (out: number) => this.#result(out >>>= 0, 4, () => this.#sys(SYS_getppid, []), (r) => this.#put32(out, this.#u32(r))),
			// (path), (i32 fd)
			chdir: (ptr: number) => named(ptr, (p) => then(this.#sys(SYS_chdir, [[IN, p.length]], [p]), failed)),
			fchdir: (fd: number) => then(this.#sys(SYS_fchdir, [fd]), failed),
			// (buf, u32 room, u32 *len)
			getcwd: (buf: number, room: number, len: number) => this.#string(buf, room, len, () => then(this.#sys(SYS_getcwd, [[OUT, PATH_MAX], PATH_MAX]), (r) => {
				if (r.err) return r.err;
				// Linux puts "(unreachable)" before one that is not below "/".
				const s = r.data.slice(12, 12 + this.#u32(r) - 1);
				return s[0] === 0x2f ? s : wasiErrno(ENOENT);
			})),
			// (struct pp_ids *, u32 size, u32 *known): u32 uid, euid, suid, gid, egid, sgid
			getids: (out: number, size: number, known: number) => {
				const ids = new Uint8Array(24);
				const three = (nr: number, at: number) => then(this.#sys(nr, [[OUT, 4], [OUT, 4], [OUT, 4]]), (r) => {
					// An i64 result, then each with its length.
					if (!r.err) for (let i = 0; i < 3; i++) ids.set(r.data.subarray(12 + i * 8, 16 + i * 8), at + i * 4);
					return r;
				});
				return this.#struct(out, size, known, ids.length, () => then(three(SYS_getresuid, 0), (r) => r.err ? r : three(SYS_getresgid, 12)), (_r, _dv, b) => b.set(ids));
			},
			// (u32 id), then (u32 real, u32 effective, u32 saved: -1 keeps it)
			setuid: (id: number) => setids(0, id, 0, 0),
			setgid: (id: number) => setids(1, id, 0, 0),
			setresuid: (r: number, e: number, s: number) => setids(2, r, e, s),
			setresgid: (r: number, e: number, s: number) => setids(3, r, e, s),
			// (const u32 *groups, u32 n)
			setgroups: (groups: number, n: number) => {
				groups >>>= 0, n >>>= 0;
				if (!this.#inside(groups, n * 4)) return E.FAULT;
				if (n > GROUPS_MAX) return E.INVAL;
				return this.#simple(R_SETIDS, new Enc(8 + n * 4).u32(4).u32(n).bytes(this.#bytes(groups, n * 4)));
			},
			// (u32 *buf, u32 n, u32 *count): the supplementary groups, or RANGE and how many there are
			getgroups: (buf: number, n: number, count: number) => {
				buf >>>= 0, n >>>= 0, count >>>= 0;
				if (!this.#inside(buf, n * 4) || !this.#inside(count, 4)) return E.FAULT;
				const room = Math.min(n, GROUPS_MAX);
				const tooFew = (r: Reply) => r.err || (this.#put32(count, this.#u32(r)), E.RANGE);
				return then(this.#sys(SYS_getgroups, [room, room && [OUT, room * 4]]), (r) => {
					// Linux's answer to too few does not tell how many; one to 0 does.
					if (r.linux === EINVAL) return then(this.#sys(SYS_getgroups, [0, 0]), tooFew);
					if (r.err) return r.err;
					const got = this.#u32(r);
					if (got > room) return tooFew(r);
					this.#u8.set(r.data.subarray(12, 12 + got * 4), buf);
					return this.#put32(count, got);
				});
			},
			// (struct pp_utsname *, u32 size, u32 *known)
			uname: (out: number, size: number, known: number) => this.#struct(out, size, known, UTS_FIELDS * UTS_FIELD, () => this.#sys(SYS_uname, [[OUT, 390]]), (r, _dv, b) => {
				for (let i = 0; i < UTS_FIELDS; i++) {
					const s = r.data.subarray(12 + i * UTS_LINUX, 12 + (i + 1) * UTS_LINUX), end = s.indexOf(0);
					b.set(end < 0 ? s : s.subarray(0, end), i * UTS_FIELD);
				}
			}),
			// (i32 *sid)
			setsid: (out: number) => this.#result(out >>>= 0, 4, () => this.#sys(SYS_setsid, []), (r) => this.#put32(out, this.#u32(r))),
			// (i32 pid, i32 pgid)
			setpgid: (pid: number, pgid: number) => then(this.#sys(SYS_setpgid, [pid, pgid]), (r) => r.err),
			// (i32 pid, i32 *pgid), (i32 pid, i32 *sid)
			getpgid: (pid: number, out: number) => this.#result(out >>>= 0, 4, () => this.#sys(SYS_getpgid, [pid]), (r) => this.#put32(out, this.#u32(r))),
			getsid: (pid: number, out: number) => this.#result(out >>>= 0, 4, () => this.#sys(SYS_getsid, [pid]), (r) => this.#put32(out, this.#u32(r))),
			// (const struct pp_spawn *, u32 size, i32 *pid)
			spawn: (ptr: number, size: number, out: number) => this.#launch(ptr >>> 0, size >>> 0, out >>> 0),
			// (const struct pp_spawn *, u32 size)
			exec: (ptr: number, size: number) => this.#launch(ptr >>> 0, size >>> 0),
			// (u32 flags: 1 shared, void *stack, u32 room, i32 *pid)
			fork: (flags: number, stack: number, room: number, out: number) => this.#forkCall(flags, stack, room, out),
			// (u32 kind: 0 any, 1 the child `id`, 2 the group `id`, i32 id, u32 flags: 1 do not wait, and which: 2 stopped, 4 continued, 8 ended, 16 leave it,
			// struct pp_status *, u32 size, u32 *known): i32 pid, u32 state, value, detail (1 a core dump), u64 user, system, as kwwasi has them
			wait: (kind: number, id: number, flags: number, out: number, size: number, known: number) => this.#struct(out, size, known, 32,
				() => kind >>> 0 > 2 || flags & ~31 || !(flags & 14) || (kind && id < 2 - kind) ? E.INVAL : this.#call(R_WAIT, new Enc().u32(kind).u32(id).u32(flags)),
				(r, _dv, b) => b.set(r.data.subarray(0, 32))),
			// (i32 pid, u32 signal)
			kill: (pid: number, sig: number) => !signal(sig) ? E.INVAL : then(this.#sys(SYS_kill, [pid, sig]), (r) => r.err),
			// (i32 pid, u32 signal, i32 value)
			sigqueue: (pid: number, sig: number, value: number) => !signal(sig) ? E.INVAL : this.#simple(R_SIGQUEUE, new Enc().u32(pid).u32(sig).u32(value)),
			// (u32 who: 0 self, 1 children, struct pp_rusage *, u32 size, u32 *known): u64 user, system
			getrusage: (who: number, out: number, size: number, known: number) => this.#struct(out, size, known, 16,
				() => who >>> 0 > 1 ? E.INVAL : this.#sys(SYS_getrusage, [who ? -1 : 0, [OUT, RUSAGE]]), (r, dv) => {
					const [user, system] = timevals(r.data.subarray(12));
					// kwwasi's own is all for the program's calls; what the program computes is counted here (which may ask the owner: `r` is read).
					dv.setBigUint64(0, who ? user : this.#processCpu(), true);
					dv.setBigUint64(8, who ? system : user + system, true);
				}),
			// (u32 which, u64 *soft, u64 *hard), (u32 which, u64 soft, u64 hard)
			getrlimit: (which: number, soft: number, hard: number) => {
				soft >>>= 0, hard >>>= 0;
				if (!this.#inside(soft, 8) || !this.#inside(hard, 8)) return E.FAULT;
				const nr = RLIMITS[which >>> 0];
				return nr === undefined ? E.INVAL : then(this.#call(R_RLIMIT, new Enc().u32(nr).u32(0).u64(0n).u64(0n)), (r) => {
					if (!r.err) this.#u8.set(r.data.subarray(0, 8), soft), this.#u8.set(r.data.subarray(8, 16), hard);
					return r.err;
				});
			},
			setrlimit: (which: number, soft: bigint, hard: bigint) => {
				const nr = RLIMITS[which >>> 0];
				return nr === undefined ? E.INVAL : this.#simple(R_RLIMIT, new Enc().u32(nr).u32(1).u64(soft).u64(hard));
			},
			// (u32 which: 0 a process, 1 a group, 2 a user, u32 who, i32 *nice), (..., i32 nice). The system call gives 20 less the value.
			getpriority: (which: number, who: number, out: number) => this.#result(out >>>= 0, 4,
				() => which >>> 0 > 2 ? E.INVAL : this.#sys(SYS_getpriority, [which, who]), (r) => this.#put32(out, 20 - this.#u32(r))),
			setpriority: (which: number, who: number, nice: number) => which >>> 0 > 2 ? E.INVAL : then(this.#sys(SYS_setpriority, [which, who, nice]), failed),
			// (u32 signal, u32 how: 0 default, 1 ignore, 2 catch, u32 flags of SIGCHLD's: 1 none for a child that stops, 2 none is left to wait for)
			sigaction: (sig: number, how: number, flags: number) => this.#simple(R_SIGACTION, new Enc().u32(sig).u32(how).u32(flags)),
			// (u32 how: 0 block, 1 unblock, 2 set, u64 mask, u64 *old)
			sigmask: (how: number, mask: bigint, out: number) => this.#result(out >>>= 0, 8,
				() => how >>> 0 > 2 ? E.INVAL : this.#call(R_SIGMASK, new Enc().u32(how).u64(mask)), (r) => {
					this.#dv.setBigUint64(out, this.#u64(r), true);
					return E.SUCCESS;
				}),
			// (u64 mask, u64 *taken)
			sigtake: (mask: bigint, out: number) => this.#sigtake(mask, out >>> 0),
			// (i32 *fd)
			sigfd: (out: number) => this.#result(out >>>= 0, 4, () => this.#call(R_SIGFD, new Enc()), (r) => this.#put32(out, this.#u32(r))),
			// (u64 mask, u64 ns: ~0 for ever, struct pp_siginfo *, u32 size, u32 *known), and the same of one that this thread holds back
			sigwait: signalled(R_SIGWAIT),
			sigaccept: signalled(R_SIGACCEPT),
			// (u64 *set)
			sigpending: (out: number) => this.#result(out >>>= 0, 8, () => this.#sys(SYS_rt_sigpending, [[OUT, 8], 8]), (r) => {
				this.#u8.set(r.data.subarray(12, 20), out);
				return E.SUCCESS;
			}),
			// (u32 *word)
			sigword: (ptr: number) => this.#sigword(ptr >>> 0),
			// (u64 ns: 0 none, ~0 as it is, u64 interval, u64 old[2]). struct itimerval is i64 s, us of the interval, then of the time left; ITIMER_REAL is 0.
			alarm: (ns: bigint, interval: bigint, out: number) => this.#result(out >>>= 0, 16, () => {
				ns = BigInt.asUintN(64, ns), interval = BigInt.asUintN(64, interval);
				if (ns === 0xffffffffffffffffn) return this.#sys(SYS_getitimer, [0, [OUT, ITIMERVAL]]);
				const us = [interval, ns].flatMap((t) => [(t + 999n) / 1000n / 1000000n, (t + 999n) / 1000n % 1000000n]);
				return this.#sys(SYS_setitimer, [0, [IN, ITIMERVAL], [OUT, ITIMERVAL]], [new Uint8Array(new BigInt64Array(us).buffer)]);
			}, (r) => {
				const [every, left] = timevals(r.data.subarray(12)), dv = this.#dv;
				dv.setBigUint64(out, left, true);
				dv.setBigUint64(out + 8, every, true);
				return E.SUCCESS;
			}),
			// (u32 clock, u32 signal: 0 none, i32 value, i32 *timer)
			timer_create: (clock: number, sig: number, value: number, out: number) => this.#result(out >>>= 0, 4,
				() => ((clock >>>= 0) > CLOCK_THREAD && clock < CLOCK_OF_THREAD) || !signal(sig) ? E.INVAL : this.#call(R_TIMER_CREATE, new Enc().u32(clock).u32(sig).u32(value)), (r) => {
					if (clock >= CLOCK_CPU) Atomics.store(this.#cpuTimers, 0, 1);
					return this.#put32(out, this.#u32(r));
				}),
			// (i32 timer)
			timer_delete: (timer: number) => this.#simple(R_TIMER_DELETE, new Enc().u32(timer)),
			// (i32 timer, u32 flags: 1 a moment, u64 ns, u64 interval, u64 old[2] or 0)
			timer_settime: (timer: number, flags: number, ns: bigint, every: bigint, out: number) =>
				(out >>>= 0) && !this.#inside(out, 16) ? E.FAULT : flags & ~1 ? E.INVAL :
					then(this.#call(R_TIMER_SET, new Enc(40).u32(timer).u32(flags).u64(ns).u64(every).u64(this.#now(0)!).u64(this.#now(1)!)), left(out)),
			// (i32 timer, u64 left[2])
			timer_gettime: (timer: number, out: number) => this.#result(out >>>= 0, 16, () => this.#call(R_TIMER_GET, new Enc().u32(timer)), left(out)),
			// (i32 timer, u32 *count)
			timer_getoverrun: (timer: number, out: number) => this.#result(out >>>= 0, 4, () => this.#call(R_TIMER_OVERRUN, new Enc().u32(timer)), (r) => this.#put32(out, this.#u32(r))),
			// (u32 clock: 0, u64 ns). The other programs' clocks are set with it (ProgramClock).
			clock_settime: (clock: number, ns: bigint) => clock ? E.INVAL : then(this.#call(R_CLOCK_SET, new Enc().u64(ns)), (r) => {
				if (r.err) return r.err;
				// The monotonic clock here is behind the guest's by what START took to come: the wall clock is not to be before what it was set to.
				const told = BigInt.asIntN(64, this.#u64(r)), least = ns - this.#now(1)! + 1n, ahead = told > least ? told : least;
				this.wallSet(ahead);
				if (!this.#wall) this.#port.post({ t: "clock", ahead });
				else {
					Atomics.store(new BigInt64Array(this.#wall), WALL_AHEAD, ahead);
					this.#wallSeen = Atomics.add(this.#wallWords!, WALL_SET, 1) + 1;
				}
				return E.SUCCESS;
			}),
			// (i32 pid, u64 *ns). Linux's clock of another process: ~pid << 3, and 2 for all that it spent.
			cputime: (pid: number, out: number) => {
				if (!this.#inside(out >>>= 0, 8)) return E.FAULT;
				const put = (ns: bigint) => {
					this.#dv.setBigUint64(out, ns, true);
					return E.SUCCESS;
				};
				if (process(pid) === this.#posix!.ids[0]) return then(this.#cpu(), ([ns]) => put(ns));
				if (pid < 0 || pid >= 1 << 28) return wasiErrno(ESRCH);
				return then(this.#sys(SYS_clock_gettime, [(~pid << 3) | 2, [OUT, 16]]), (r) => {
					if (r.err) return r.linux === EINVAL ? wasiErrno(ESRCH) : r.err;
					const v = new DataView(r.data.buffer, r.data.byteOffset + 12, 16);
					return put(v.getBigInt64(0, true) * 1000000000n + v.getBigInt64(8, true));
				});
			},
			// (i32 pid, u32 *policy: 0 other, 1 FIFO, 2 round robin, i32 *priority), (i32 pid, u32 policy, i32 priority)
			getscheduler: (pid: number, policy: number, priority: number) => {
				policy >>>= 0, priority >>>= 0;
				if (!this.#inside(policy, 4) || !this.#inside(priority, 4)) return E.FAULT;
				return then(this.#sys(SYS_sched_getscheduler, [process(pid)]), (r) => {
					if (r.err) return r.err;
					const p = this.#u32(r) & ~SCHED_RESET_ON_FORK;
					return then(this.#sys(SYS_sched_getparam, [process(pid), [OUT, 4]]), (r) => {
						if (r.err) return r.err;
						this.#u8.set(r.data.subarray(12, 16), priority);
						return this.#put32(policy, p < SCHED_POLICIES ? p : 0);
					});
				});
			},
			setscheduler: (pid: number, policy: number, priority: number) => !schedulable(policy, priority) ? E.INVAL :
				then(this.#sys(SYS_sched_setscheduler, [process(pid), policy, [IN, 4]], [new Uint8Array(new Int32Array([priority]).buffer)]), failed),
		};
	}

	/** pp_sigword(): the owner sets the word (CH_WORD), which must have the memory for that. */
	#setWord(ptr: number): void {
		this.#word = ptr;
		Atomics.store(this.#ctl!, CH_WORD, ptr);
		if (ptr && !this.#memoryTold) this.#port.post({ t: "memory", memory: this.memory! });
		this.#memoryTold ||= ptr !== 0;
	}
	#sigword(ptr: number): Maybe<number> {
		if (!this.#reachable()) return E.NOSYS;
		if (ptr && !this.#inside(ptr, 4)) return E.FAULT;
		if (ptr & 3) return E.INVAL;
		this.#setWord(ptr);
		// One that came before. And for NULL, the owner sets the old one no more once this is answered.
		return then(this.#call(R_SIGHEARD, new Enc()), (r) => {
			if (!r.err && ptr && this.#u32(r)) Atomics.store(this.#i32, ptr >>> 2, 1);
			return r.err;
		});
	}

	/**
	 * The files' section: pf_*. A path is relative to a descriptor or
	 * PF_CWD; for an absolute one the descriptor is not looked at.
	 */
	#fileCalls(): Record<string, (...a: any[]) => Maybe<number>> {
		const NOFOLLOW = 128, EFFECTIVE = 512, NAMES = 21;
		const failed = (r: Reply) => r.err;
		/**
		 * `call` with a directory (AT_FDCWD for PF_CWD) and a path for each
		 * [dirfd, pointer], or why there is none, or EINVAL when the other
		 * arguments are not `valid`. Results' pointers are checked before.
		 */
		const atEach = <T>(names: Array<[dirfd: number, ptr: number]>, valid: boolean, call: (...at: Array<[dir: number, path: Uint8Array]>) => Maybe<T>): Maybe<T | number> => {
			const paths = names.map(([, ptr]) => this.#cstr(ptr >>> 0, PATH_MAX));
			if (paths.some((p, i) => !p && !this.#inside(names[i]![1] >>> 0, PATH_MAX))) return E.FAULT;
			if (!valid) return E.INVAL;
			const at: Array<[number, Uint8Array]> = [];
			for (const [i, path] of paths.entries()) {
				const dirfd = names[i]![0];
				if (!path) return E.NAMETOOLONG;
				const cwd = path[0] === 0x2f || dirfd === PF_CWD;
				if (!cwd && dirfd < 0) return E.BADF;
				at.push([cwd ? AT_FDCWD : dirfd, path]);
			}
			return call(...at);
		};
		const at = <T>(dirfd: number, ptr: number, valid: boolean, call: (dir: number, path: Uint8Array) => Maybe<T>) =>
			atEach([[dirfd, ptr]], valid, (one) => call(...one!));
		/** A path without its NUL, for the requests that WASI's calls make too. */
		const bare = (path: Uint8Array) => path.subarray(0, -1);
		/** A call whose result is a u32 at `out`. */
		const u32 = (out: number, call: Maybe<Reply>) => then(call, (r) => {
			if (!r.err) this.#dv.setUint32(out, this.#u32(r), true);
			return r.err;
		});
		/** statx() as struct pf_stat: a name's, or with AT_EMPTY_PATH the descriptor's own. */
		const stat = (dir: number, path: Uint8Array, flags: number) => then(this.#statx(dir, path, flags), (r) => r.err || this.#statStruct(r.data));
		const vfs = (r: Reply) => r.err || this.#statvfsStruct(r.data);
		const fstatfs = (fd: number) => this.#sys(SYS_fstatfs, [fd, [OUT, 120]]);
		/** `f` with the file opened for the call: for what has no directory (O_PATH: no right to the file needed, and its close drops no lock). */
		const opened = <T>(dir: number, p: Uint8Array, f: (fd: number) => Maybe<T>): Maybe<T | number> => then(this.#sys(SYS_openat, [dir, [IN, p.length], O_PATH | O_CLOEXEC, 0], [p]), (r): Maybe<T | number> => {
			if (r.err) return r.err;
			const fd = this.#u32(r);
			return then(f(fd), (got) => then(this.#sys(SYS_close, [fd]), () => got));
		});
		/** What `f` makes of statfs() of a name. */
		const statfs = <T>(dir: number, p: Uint8Array, f: (r: Reply) => T): Maybe<T | number> =>
			dir === AT_FDCWD ? then(this.#sys(SYS_statfs, [[IN, p.length], [OUT, 120]], [p]), f) : opened(dir, p, (fd) => then(fstatfs(fd), f));
		/** pf_pathconf()'s value for `name` at `out`, from a statfs(). */
		const limit = (name: number, out: number) => (r: Reply) => {
			if (r.err) return r.err;
			const f = new DataView(r.data.buffer, r.data.byteOffset + 12, 120), type = f.getUint32(0, true), block = f.getUint32(8, true), links = LINK_MAX.get(type) ?? -1;
			const v = [
				f.getUint32(64, true), PATH_MAX, links, PIPE_BUF, 1, // NAME_MAX (f_namelen), PATH_MAX, LINK_MAX, PIPE_BUF, CHOWN_RESTRICTED
				LINE_MAX, LINE_MAX, 1, 0, 64, // MAX_CANON, MAX_INPUT, NO_TRUNC, VDISABLE, FILESIZEBITS
				// SYMLINK_MAX, 2_SYMLINKS (FAT has none, as it has no links), SYNC_IO, ASYNC_IO, PRIO_IO: WASI has neither aio_read() nor what would be sorted
				links === 1 ? -1 : PATH_MAX - 1, links === 1 ? -1 : 1, 1, -1, -1,
				block, -1, -1, block, block, TIME_STEP.get(type) ?? 1, // ALLOC_SIZE_MIN, REC_INCR_XFER_SIZE, REC_MAX_, REC_MIN_, REC_XFER_ALIGN, TIMESTAMP_RESOLUTION
			][name]!;
			this.#dv.setBigInt64(out, BigInt(v), true);
			return E.SUCCESS;
		};
		/** Two times (i64 ns, or now or none) as utimensat()'s two struct timespec. */
		const times = (...ns: bigint[]) => {
			const b = new Uint8Array(32), v = new DataView(b.buffer);
			ns.forEach((t, i) => {
				const nsec = ((t % 1000000000n) + 1000000000n) % 1000000000n, special = t === I64_MIN ? UTIME_NOW : t === I64_MIN + 1n ? UTIME_OMIT : undefined;
				v.setBigInt64(i * 16, special ? 0n : (t - nsec) / 1000000000n, true);
				v.setBigInt64(i * 16 + 8, special ?? nsec, true);
			});
			return b;
		};
		/** struct pf_lock as the kernel's struct flock, or an errno. Types and whence are the same numbers there, as i16s. */
		const flock = (ptr: number, size: number, flags: number, get: boolean): Uint8Array | number => {
			const b = this.#given(ptr, size, LOCK_SIZE);
			if (typeof b === "number") return b;
			const w = new DataView(b.buffer), type = w.getUint32(0, true), whence = w.getUint32(4, true);
			if (flags & ~(get ? 2 : 3) || type > (get ? 1 : F_UNLCK) || whence > 2 || w.getUint32(28, true)) return E.INVAL;
			const l = new Uint8Array(32), v = new DataView(l.buffer);
			v.setInt16(0, type, true);
			v.setInt16(2, whence, true);
			l.set(b.subarray(8, 24), 8);
			return l;
		};
		return {
			// (i32 dirfd, path, u32 flags: 128 the link itself, struct pf_stat *, u32 size, u32 *known)
			stat: (dirfd: number, path: number, flags: number, out: number, size: number, known: number) => this.#grown(out, size, known, () =>
				at(dirfd, path, !(flags & ~NOFOLLOW), (dir, p) => stat(dir, p, flags ? AT_SYMLINK_NOFOLLOW : 0))),
			// (i32 fd, struct pf_stat *, u32 size, u32 *known). A negative one never reaches statx(), where AT_FDCWD would be the cwd.
			fstat: (fd: number, out: number, size: number, known: number) => this.#grown(out, size, known, () => fd < 0 ? E.BADF : stat(fd, new Uint8Array(1), AT_EMPTY_PATH)),
			// (i32 dirfd, path, u32 mode)
			chmod: (dirfd: number, path: number, mode: number) =>
				at(dirfd, path, !(mode & ~0o7777), (dir, p) => then(this.#sys(SYS_fchmodat, [dir, [IN, p.length], mode], [p]), failed)),
			// (i32 fd, u32 mode)
			fchmod: (fd: number, mode: number) => mode & ~0o7777 ? E.INVAL : then(this.#sys(SYS_fchmod, [fd, mode]), failed),
			// (i32 dirfd, path, u32 uid, u32 gid: -1 keeps it, u32 flags: 128 the link itself)
			chown: (dirfd: number, path: number, uid: number, gid: number, flags: number) =>
				at(dirfd, path, !(flags & ~NOFOLLOW), (dir, p) => then(this.#sys(SYS_fchownat, [dir, [IN, p.length], uid, gid, flags ? AT_SYMLINK_NOFOLLOW : 0], [p]), failed)),
			// (i32 fd, u32 uid, u32 gid)
			fchown: (fd: number, uid: number, gid: number) => then(this.#sys(SYS_fchown, [fd, uid, gid]), failed),
			// (i32 dirfd, path, u32 mode: 4 read, 2 write, 1 execute, u32 flags: 512 the effective ids)
			access: (dirfd: number, path: number, mode: number, flags: number) =>
				at(dirfd, path, !(mode & ~7 || flags & ~EFFECTIVE), (dir, p) => then(this.#sys(SYS_faccessat2, [dir, [IN, p.length], mode, flags ? AT_EACCESS : 0], [p]), failed)),
			// (u32 mask, u32 *old)
			umask: (mask: number, out: number) => !this.#inside(out >>>= 0, 4) ? E.FAULT : mask & ~0o777 ? E.INVAL : u32(out, this.#sys(SYS_umask, [mask])),
			// (i32 dirfd, path, i64 atim, i64 mtim: ns, INT64_MIN now, + 1 as it is, u32 flags: 128 the link itself)
			utimens: (dirfd: number, path: number, atim: bigint, mtim: bigint, flags: number) =>
				at(dirfd, path, !(flags & ~NOFOLLOW), (dir, p) => then(this.#sys(SYS_utimensat, [dir, [IN, p.length], [IN, 32], flags ? AT_SYMLINK_NOFOLLOW : 0], [p, times(atim, mtim)]), failed)),
			// (i32 fd, i64 atim, i64 mtim)
			futimens: (fd: number, atim: bigint, mtim: bigint) => fd < 0 ? E.BADF : then(this.#sys(SYS_utimensat, [fd, 0, [IN, 32], 0], [times(atim, mtim)]), failed),
			// (i32 dirfd, path, i64 size). truncate() has no directory either: there the opened file's path in /proc.
			truncate: (dirfd: number, path: number, size: bigint) => at(dirfd, path, size >= 0n, (dir, p) => {
				const to = (q: Uint8Array) => then(this.#sys(SYS_truncate, [[IN, q.length], size], [q]), failed);
				return dir === AT_FDCWD ? to(p) : opened(dir, p, (fd) => to(new TextEncoder().encode(`/proc/self/fd/${fd}\0`)));
			}),
			// (i32 dirfd, path, struct pf_statvfs *, u32 size, u32 *known)
			statvfs: (dirfd: number, path: number, out: number, size: number, known: number) => this.#grown(out, size, known, () =>
				at(dirfd, path, true, (dir, p) => statfs(dir, p, vfs))),
			// (i32 fd, struct pf_statvfs *, u32 size, u32 *known)
			fstatvfs: (fd: number, out: number, size: number, known: number) => this.#grown(out, size, known, () => then(fstatfs(fd), vfs)),
			// (i32 dirfd, path, u32 name (limit()), i64 *value)
			pathconf: (dirfd: number, path: number, name: number, out: number) => !this.#inside(out >>>= 0, 8) ? E.FAULT :
				at(dirfd, path, name >>> 0 < NAMES, (dir, p) => statfs(dir, p, limit(name, out))),
			// (i32 fd, u32 name, i64 *value)
			fpathconf: (fd: number, name: number, out: number) => !this.#inside(out >>>= 0, 8) ? E.FAULT : name >>> 0 >= NAMES ? E.INVAL : then(fstatfs(fd), limit(name, out)),
			// (i32 dirfd, path, u32 mode)
			mkfifo: (dirfd: number, path: number, mode: number) =>
				at(dirfd, path, !(mode & ~0o777), (dir, p) => then(this.#sys(SYS_mknodat, [dir, [IN, p.length], 0o010000 | mode, 0], [p]), failed)),
			// (i32 dirfd, path, u32 mode)
			mkdir: (dirfd: number, path: number, mode: number) =>
				at(dirfd, path, !(mode & ~0o777), (dir, p) => then(this.#sys(SYS_mkdirat, [dir, [IN, p.length], mode], [p]), failed)),
			// (i32 dirfd, path, u32 flags: 64 a directory)
			unlink: (dirfd: number, path: number, flags: number) =>
				at(dirfd, path, !(flags & ~64), (dir, p) => this.#simple(R_UNLINKAT, new Enc().u32(dir).u32(flags ? AT_REMOVEDIR : 0).bytes(bare(p)))),
			// (i32 dirfd, path, i32 dirfd, path)
			rename: (from: number, a: number, to: number, b: number) =>
				atEach([[from, a], [to, b]], true, (f, t) => this.#simple(R_RENAMEAT, new Enc().u32(f![0]).u32(t![0]).str(bare(f![1])).str(bare(t![1])))),
			// (i32 dirfd, path, i32 dirfd, path, u32 flags: 128 a link itself)
			link: (from: number, a: number, to: number, b: number, flags: number) => atEach([[from, a], [to, b]], !(flags & ~NOFOLLOW), (f, t) =>
				this.#simple(R_LINKAT, new Enc().u32(f![0]).u32(t![0]).u32(flags ? 0 : AT_SYMLINK_FOLLOW).str(bare(f![1])).str(bare(t![1])))),
			// (target, i32 dirfd, path)
			symlink: (target: number, dirfd: number, path: number) =>
				atEach([[PF_CWD, target], [dirfd, path]], true, (text, p) => this.#simple(R_SYMLINKAT, new Enc().u32(p![0]).str(bare(text![1])).str(bare(p![1])))),
			// (i32 dirfd, path, buf, u32 room, u32 *len): the text and its NUL, or RANGE and the size it needs
			readlink: (dirfd: number, path: number, buf: number, room: number, len: number) => this.#string(buf, room, len, () =>
				at(dirfd, path, true, (dir, p) => then(this.#call(R_READLINKAT, new Enc().u32(dir), [bare(p)]), (r) => r.err || r.data))),
			// (i32 dirfd, path, u32 flags, u32 mode, i32 *fd): the flags are PP_OPEN's too (openFlags()). Close-on-exec, as path_open's.
			open: (dirfd: number, path: number, flags: number, mode: number, out: number) => {
				if (!this.#inside(out >>>= 0, 4)) return E.FAULT;
				const fl = openFlags(flags), create = flags & OPEN_CREATE;
				return at(dirfd, path, fl !== undefined && !(create && mode & ~0o777), (dir, p) =>
					u32(out, this.#call(R_OPEN, new Enc().u32(dir).u32(fl!).u32(create ? mode : 0), [p])));
			},
			// ()
			sync: () => then(this.#sys(SYS_sync, []), failed),
			// (i32 fd, u32 flags: 1 wait, 2 the open file's, const struct pf_lock *: u32 type, whence, i64 start, len, i32 pid, u32 0, u32 size)
			lock: (fd: number, flags: number, ptr: number, size: number) => {
				const l = flock(ptr, size, flags, false);
				return typeof l === "number" ? l : then(this.#sys(SYS_fcntl, [fd, (flags & 2 ? F_OFD_GETLK : F_GETLK) + (flags & 1 ? 2 : 1), [IN, 32]], [l]), failed);
			},
			// (i32 fd, u32 flags: 2 for the open file, struct pf_lock *, u32 size, u32 *known)
			getlock: (fd: number, flags: number, ptr: number, size: number, known: number) => {
				ptr >>>= 0, known >>>= 0;
				if (size >>> 0 >= LOCK_SIZE && !this.#inside(known, 4)) return E.FAULT;
				const l = flock(ptr, size, flags, true);
				return typeof l === "number" ? l : then(this.#sys(SYS_fcntl, [fd, flags & 2 ? F_OFD_GETLK : F_GETLK, [INOUT, 32]], [l]), (r) => {
					if (r.err) return r.err;
					const got = r.data.subarray(12, 44), g = new DataView(got.buffer, got.byteOffset, 32), dv = this.#dv;
					dv.setUint32(ptr, g.getInt16(0, true), true);
					if (g.getInt16(0, true) !== F_UNLCK) {
						dv.setUint32(ptr + 4, g.getInt16(2, true), true);
						this.#u8.set(got.subarray(8, 28), ptr + 8);
					}
					dv.setUint32(known, LOCK_SIZE, true);
					return E.SUCCESS;
				});
			},
		};
	}
	/** statx() of a name, or with AT_EMPTY_PATH and an empty one the descriptor's own. */
	#statx(dir: number, path: Uint8Array, flags: number): Maybe<Reply> {
		return this.#sys(SYS_statx, [dir, [IN, path.length], flags | AT_NO_AUTOMOUNT, STATX_BASIC_STATS | STATX_BTIME, [OUT, 256]], [path]);
	}
	/** R_SYSCALL's reply to a statx() (i64 result, u32 length, struct statx) as struct pf_stat. */
	#statStruct(data: Uint8Array): Uint8Array {
		const x = new DataView(data.buffer, data.byteOffset + 12, 256), b = new Uint8Array(STAT_SIZE), dv = new DataView(b.buffer);
		const u32 = (i: number) => x.getUint32(i, true), u64 = (i: number) => x.getBigUint64(i, true);
		// The nearest that an i64 has, but for the two that pf_utimens() has another use for.
		const ns = (i: number) => {
			const t = x.getBigInt64(i, true) * 1000000000n + BigInt(u32(i + 8));
			return t > I64_MAX ? I64_MAX : t < I64_MIN + 2n ? I64_MIN + 2n : t;
		};
		// As stat() packs them (Linux's new_encode_dev()), so that `dev` is a filestat's.
		const major = u32(136), minor = u32(140), dev = BigInt(((minor & 0xff) | (major << 8) | ((minor & ~0xff) << 12)) >>> 0);
		[dev, u64(32)].forEach((v, i) => dv.setBigUint64(i * 8, v, true));
		[x.getUint16(28, true), u32(20), u32(24), u32(4)].forEach((v, i) => dv.setUint32(16 + i * 4, v, true));
		dv.setBigUint64(32, BigInt(u32(16)), true);
		dv.setUint32(40, u32(128), true);
		dv.setUint32(44, u32(132), true);
		dv.setBigUint64(48, u64(40), true);
		dv.setBigUint64(56, u64(48), true);
		[ns(64), ns(112), ns(96), u32(0) & STATX_BTIME ? ns(80) : 0n].forEach((v, i) => dv.setBigInt64(64 + i * 8, v, true));
		return b;
	}
	/** R_SYSCALL's reply to a statfs() (i64 result, u32 length, arm64's struct statfs) as struct pf_statvfs. */
	#statvfsStruct(data: Uint8Array): Uint8Array {
		const f = new DataView(data.buffer, data.byteOffset + 12, 120), b = new Uint8Array(STATVFS_SIZE), dv = new DataView(b.buffer);
		const u64 = (i: number) => f.getBigUint64(i * 8, true), u32 = (i: number) => f.getUint32(i * 8, true);
		// type, bsize, blocks, bfree, bavail, files, ffree, fsid, namelen, frsize, flags
		dv.setUint32(0, u32(1), true);
		dv.setUint32(4, u32(9) || u32(1), true);
		// Linux keeps no files for root: favail is ffree.
		[u64(2), u64(3), u64(4), u64(5), u64(6), u64(6), u64(7)].forEach((v, i) => dv.setBigUint64(8 + i * 8, v, true));
		dv.setUint32(64, u32(10) & 3, true);
		dv.setUint32(68, u32(8), true);
		b.set(FS_TYPES.get(u32(0)) ?? [], 72);
		return b;
	}

	/** The descriptors' section: pd_*. */
	#descriptorCalls(): Record<string, (...a: any[]) => Maybe<number>> {
		return {
			// (i32 fds[2], u32 flags: 256 non-blocking): the reading and the writing end
			pipe: (out: number, flags: number) => this.#result(out >>>= 0, 8,
				() => flags & ~OPEN_NONBLOCK ? E.INVAL : this.#sys(SYS_pipe2, [[OUT, 8], O_CLOEXEC | (flags ? O_NONBLOCK : 0)]), (r) => {
					this.#u8.set(r.data.subarray(12, 20), out);
					return E.SUCCESS;
				}),
			// (i32 fd, i32 min, i32 *new)
			dup: (fd: number, min: number, out: number) => this.#result(out >>>= 0, 4,
				() => min < 0 ? E.INVAL : this.#sys(SYS_fcntl, [fd, F_DUPFD_CLOEXEC, min]), (r) => this.#put32(out, this.#u32(r))),
			// (i32 fd, i32 to). Close-on-exec but at 0, 1 and 2 (R_RENUMBER does so too, and only checks one put onto itself).
			dup2: (fd: number, to: number) => fd === to ? this.#simple(R_RENUMBER, new Enc().u32(fd).u32(to)) :
				then(this.#sys(SYS_dup3, [fd, to, to > 2 ? O_CLOEXEC : 0]), (r) => {
					if (!r.err) this.#preopens.delete(to);
					return r.err;
				}),
			// (i32 fd, u32 *flags), (i32 fd, u32 flags): 1 close-on-exec, 2 close-on-fork
			getfd: (fd: number, out: number) => this.#result(out >>>= 0, 4, () => this.#call(R_FDFLAGS, new Enc().u32(fd).u32(0).u32(0)), (r) => this.#put32(out, this.#u32(r))),
			setfd: (fd: number, flags: number) => flags & ~3 ? E.INVAL : this.#simple(R_FDFLAGS, new Enc().u32(fd).u32(1).u32(flags)),
			// (struct pd_pollfd *: i32 fd, u16 events, revents, u32 count, u64 ns: ~0 for ever, const u64 *mask or NULL, u32 *ready). The events' numbers are Linux's.
			poll: (fds: number, count: number, ns: bigint, mask: number, ready: number) => {
				fds >>>= 0, count >>>= 0, mask >>>= 0, ready >>>= 0;
				if (!this.#inside(fds, count * 8) || !this.#inside(ready, 4) || (mask && !this.#inside(mask, 8))) return E.FAULT;
				// The list as it is told, but for what is never told: a descriptor below 0 has no events, whatever they are.
				const list = count > POLL_MAX ? new Uint8Array() : this.#bytes(fds, count * 8), l = new DataView(list.buffer);
				const dv = this.#dv;
				for (let i = 0; i < count; i++) {
					const at = i * 8, events = dv.getInt32(fds + at, true) < 0 ? 0 : dv.getUint16(fds + at + 4, true);
					if (events & ~POLL_EVENTS) return E.INVAL;
					if (list.length) l.setUint16(at + 4, events & ~POLLRDBAND, true);
				}
				if (count > POLL_MAX) return E.INVAL;
				const req = new Enc(24 + list.length).u32(count).u64(ns).u32(mask ? 1 : 0).u64(mask ? dv.getBigUint64(mask, true) : 0n);
				return then(this.#call(R_PPOLL, req, [list]), (r) => {
					if (r.err) return r.err;
					const v = new DataView(r.data.buffer, r.data.byteOffset, r.data.byteLength), dv = this.#dv;
					for (let i = 0; i < count; i++) dv.setUint16(fds + i * 8 + 6, v.getUint16(4 + i * 2, true), true);
					return this.#put32(ready, this.#u32(r));
				});
			},
			// (i32 fd, u32 *kind: 1 a process, 2 a group, i32 *id), (i32 fd, u32 kind, i32 id): struct f_owner_ex, whose types these are. Linux keeps the type of one who is gone.
			getown: (fd: number, kind: number, id: number) => {
				kind >>>= 0, id >>>= 0;
				if (!this.#inside(kind, 4)) return E.FAULT;
				return this.#result(id, 4, () => this.#sys(SYS_fcntl, [fd, F_GETOWN_EX, [OUT, 8]]), (r) => {
					const v = new DataView(r.data.buffer, r.data.byteOffset + 12, 8), who = v.getInt32(4, true);
					this.#put32(kind, who ? v.getUint32(0, true) : 1);
					return this.#put32(id, who);
				});
			},
			setown: (fd: number, kind: number, id: number) => (kind !== 1 && kind !== 2) || id < 0 ? E.INVAL :
				then(this.#sys(SYS_fcntl, [fd, F_SETOWN_EX, [IN, 8]], [new Uint8Array(new Int32Array([kind, id]).buffer)]), (r) => r.err),
		};
	}

	/**
	 * The terminals' section: pt_*. struct pt_termios: u32 iflag, oflag, cflag, lflag,
	 * ispeed, ospeed, u8 cc[12]; the kernel's: u32 iflag, oflag, cflag (with
	 * the speeds), lflag, u8 line, cc[19].
	 */
	#terminalCalls(): Record<string, (...a: any[]) => Maybe<number>> {
		/** The arguments are checked, so an EINVAL is of a device that does not know the ioctl (/dev/urandom): no terminal. */
		const ioctl = (fd: number, cmd: number, arg: number | [number, number], data?: Uint8Array): Maybe<Reply> =>
			then(this.#sys(SYS_ioctl, [fd, cmd, arg], data && [data]), (r) => r.linux === EINVAL ? { ...r, err: wasiErrno(ENOTTY) } : r);
		/** An ioctl whose result is an i32 at `out`. */
		const i32 = (fd: number, cmd: number, out: number): Maybe<number> =>
			!this.#inside(out, 4) ? E.FAULT : then(ioctl(fd, cmd, [OUT, 4]), (r) => {
				if (!r.err) this.#u8.set(r.data.subarray(12, 16), out);
				return r.err;
			});
		const done = (r: Reply) => r.err;
		const speedOf = (bits: number) => {
			for (const [baud, b] of SPEEDS) if (b === (bits & CBAUD)) return baud;
			return SPEED_OTHER; // not reached: SPEEDS has all 32
		};
		return {
			// (i32 fd, struct pt_termios *, u32 size, u32 *known)
			tcgetattr: (fd: number, out: number, size: number, known: number) => this.#grown(out, size, known, () => then(ioctl(fd, TCGETS, [OUT, 36]), (r) => {
				if (r.err) return r.err;
				const t = r.data.subarray(12), v = new DataView(t.buffer, t.byteOffset, t.byteLength), b = new Uint8Array(TERMIOS_SIZE), dv = new DataView(b.buffer);
				TERMIOS_BITS.forEach((mask, i) => dv.setUint32(i * 4, v.getUint32(i * 4, true) & mask, true));
				// No input speed: the output's.
				const c = v.getUint32(8, true), ispeed = (c >>> 16) & CBAUD;
				dv.setUint32(16, speedOf(ispeed || c), true);
				dv.setUint32(20, speedOf(c), true);
				for (const i of TERMIOS_CC) b[24 + i] = t[17 + i]!;
				return b;
			})),
			// (i32 fd, u32 when: 0 now, 1 drain, 2 flush, const struct pt_termios *, u32 size): the terminal's own bits are read, and written back
			tcsetattr: (fd: number, when: number, ptr: number, size: number) => {
				const want = this.#given(ptr, size, TERMIOS_SIZE);
				if (typeof want === "number") return want;
				const w = new DataView(want.buffer);
				const ispeed = w.getUint32(16, true), ospeed = w.getUint32(20, true);
				if (when >>> 0 > 2 || want[24 + 7] || !SPEEDS.has(ispeed) || !SPEEDS.has(ospeed) || TERMIOS_BITS.some((mask, i) => w.getUint32(i * 4, true) & ~mask)) return E.INVAL;
				return then(ioctl(fd, TCGETS, [OUT, 36]), (r) => {
					if (r.err) return r.err;
					const t = r.data.slice(12, 48), v = new DataView(t.buffer);
					const old = v.getUint32(8, true), oldIn = (old >>> 16) & CBAUD, out = ospeed === SPEED_OTHER ? old & CBAUD : SPEEDS.get(ospeed)!;
					// An input speed that is the output's is 0; one that stays while the output's changes gets bits of its own (of BOTHER the kernel has the number).
					let inp = ispeed === SPEED_OTHER ? oldIn || (out === (old & CBAUD) ? 0 : old & CBAUD) : SPEEDS.get(ispeed)!;
					if (inp === out && inp !== BOTHER) inp = 0;
					TERMIOS_BITS.forEach((mask, i) => v.setUint32(i * 4, (v.getUint32(i * 4, true) & ~mask) | w.getUint32(i * 4, true), true));
					v.setUint32(8, (v.getUint32(8, true) & ~(CBAUD | (CBAUD << 16))) | out | (inp << 16), true);
					for (const i of TERMIOS_CC) t[17 + i] = want[24 + i]!;
					return then(ioctl(fd, TCSETS + when, [IN, 36], t), done);
				});
			},
			// (i32 fd, struct pt_winsize *: u16 rows, cols, xpixel, ypixel, u32 size, u32 *known), as the kernel's
			tcgetwinsize: (fd: number, out: number, size: number, known: number) =>
				this.#grown(out, size, known, () => then(ioctl(fd, TIOCGWINSZ, [OUT, WINSIZE_SIZE]), (r) => r.err || r.data.slice(12, 12 + WINSIZE_SIZE))),
			tcsetwinsize: (fd: number, ptr: number, size: number) => {
				const w = this.#given(ptr, size, WINSIZE_SIZE);
				return typeof w === "number" ? w : then(ioctl(fd, TIOCSWINSZ, [IN, WINSIZE_SIZE], w), done);
			},
			// (i32 fd, i32 *pgrp), (i32 fd, i32 *sid)
			tcgetpgrp: (fd: number, out: number) => i32(fd, TIOCGPGRP, out >>> 0),
			tcgetsid: (fd: number, out: number) => i32(fd, TIOCGSID, out >>> 0),
			// (i32 fd): 0: not another session's
			setctty: (fd: number) => then(ioctl(fd, TIOCSCTTY, 0), done),
			// (i32 fd, i32 pgrp). POSIX's errno for a group that is not there is that for one of another session.
			tcsetpgrp: (fd: number, pgrp: number) => pgrp < 0 ? E.INVAL :
				then(ioctl(fd, TIOCSPGRP, [IN, 4], new Uint8Array(new Int32Array([pgrp]).buffer)), (r) => r.linux === ESRCH ? wasiErrno(EPERM) : r.err),
			// (i32 fd): TCSBRK with a number that is not 0 only waits
			tcdrain: (fd: number) => then(ioctl(fd, TCSBRK, 1), done),
			// (i32 fd, u32 which: 0 input, 1 output, 2 both)
			tcflush: (fd: number, which: number) => which >>> 0 > 2 ? E.INVAL : then(ioctl(fd, TCFLSH, which), done),
			// (i32 fd, u32 action: 0 stop, 1 start, 2 send STOP, 3 send START), as the kernel's
			tcflow: (fd: number, action: number) => action >>> 0 > 3 ? E.INVAL : then(ioctl(fd, TCXONC, action), done),
			// (i32 fd, u32 duration: 0)
			tcsendbreak: (fd: number, duration: number) => duration ? E.INVAL : then(ioctl(fd, TCSBRK, 0), done),
			// (i32 fd, buf, u32 room, u32 *len): the path and its NUL, or RANGE and the size it needs
			ttyname: (fd: number, buf: number, room: number, len: number) => this.#string(buf, room, len, () => then(ioctl(fd, TCGETS, [OUT, 36]), (r) => r.err || this.#ttyPath(fd))),
			// (u32 flags: 0, i32 *master): devpts gives the terminal its owner and mode (grantpt()); unlocked here
			openpt: (flags: number, out: number) => {
				if (!this.#inside(out >>>= 0, 4)) return E.FAULT;
				if (flags) return E.INVAL;
				const path = new TextEncoder().encode("/dev/ptmx\0");
				return then(this.#sys(SYS_openat, [AT_FDCWD, [IN, path.length], O_RDWR | O_NOCTTY | O_CLOEXEC, 0], [path]), (r) => {
					if (r.err) return r.linux === ENOSPC ? wasiErrno(EAGAIN) : r.linux === ENOENT || r.linux === ENXIO ? wasiErrno(ENODEV) : r.err;
					const fd = this.#u32(r);
					return then(ioctl(fd, TIOCSPTLCK, [IN, 4], new Uint8Array(4)), (r) => {
						if (r.err) return then(this.#sys(SYS_close, [fd]), () => r.err);
						this.#dv.setInt32(out, fd, true);
						return E.SUCCESS;
					});
				});
			},
			// (i32 master, buf, u32 room, u32 *len): as ttyname
			ptsname: (fd: number, buf: number, room: number, len: number) => this.#string(buf, room, len, () => then(ioctl(fd, TIOCGPTN, [OUT, 4]), (r) => {
				if (r.err) return r.err;
				const n = r.data[12]! | r.data[13]! << 8 | r.data[14]! << 16, path = new TextEncoder().encode(`/dev/pts/${n}\0`);
				return then(this.#statx(AT_FDCWD, path, 0), (r) => {
					const rdev = (i: number) => new DataView(r.data.buffer, r.data.byteOffset).getUint32(12 + i, true);
					return !r.err && rdev(128) === PTS_MAJOR && rdev(132) === n ? path.subarray(0, -1) : wasiErrno(ENODEV);
				});
			})),
		};
	}

	/**
	 * The path of the terminal `fd`, or why it has none, as libc's ttyname() finds
	 * it: what /proc says the descriptor was opened as, if that still names the
	 * same file (it may be deleted, or another mount namespace's). /proc/self
	 * is kwwasi, whose descriptors are the program's.
	 */
	#ttyPath(fd: number): Maybe<Uint8Array | number> {
		const none = wasiErrno(ENODEV);
		const link = new TextEncoder().encode(`/proc/self/fd/${fd}`);
		return then(this.#call(R_READLINKAT, new Enc().u32(AT_FDCWD), [link]), (r) => {
			if (r.err || r.data[0] !== 0x2f) return none;
			const path = new Uint8Array(r.data.length + 1);
			path.set(r.data);
			// ino, and rdev's and dev's major and minor (copied: a reply lasts until the next request).
			const file = (r: Reply) => r.err ? undefined : [...r.data.subarray(12 + 32, 12 + 40), ...r.data.subarray(12 + 128, 12 + 144)].join();
			return then(this.#statx(AT_FDCWD, path, 0), (r) => {
				const named = file(r);
				return named === undefined ? none : then(this.#statx(fd, new Uint8Array(1), AT_EMPTY_PATH), (r) => file(r) === named ? path.subarray(0, -1) : none);
			});
		});
	}

	/** Why `ptr` is no word to wait for: outside of the memory or NULL (FAULT), or not aligned (INVAL); 0 if it is one. */
	#noWord(ptr: number): number {
		return !this.#inside(ptr, 4) ? E.FAULT : ptr & 3 ? E.INVAL : 0;
	}
	/**
	 * Wakes `count` of the threads that wait for `word` in thread_wait, which
	 * wait in kwwasi; how many there were. The program has changed the word before: who looks at it
	 * after WORD_WAITERS was read here sees that, and who looked before knows an earlier WORD_WAKES,
	 * by which kwwasi tells that this wake may be for it, also if it comes there first.
	 */
	#wake(word: number, count: number): Maybe<number> {
		const wake = Atomics.add(this.#words, WORD_WAKES, 1) + 1;
		if (!count || !Atomics.load(this.#words, WORD_WAITERS)) return 0;
		return then(this.#call(R_THREAD_WAKE, new Enc().u32(word).u32(count).u32(wake)), (r) => r.err ? 0 : this.#u32(r));
	}
	/**
	 * The locks of a thread that is over (struct ph_robust, at #robust): Linux's
	 * exit_robust_list(). What cannot be read, or is no word, ends the list.
	 */
	#orphan(): void {
		const OWNER = 0x3fffffff, OWNER_DIED = 0x40000000, WAITERS = 0x80000000, MOST = 2048;
		const list = this.#robust, mem = this.#i32;
		if (!list) return;
		const load = (ptr: number) => this.#noWord(ptr) ? undefined : Atomics.load(mem, ptr >>> 2) >>> 0;
		const offset = load(list + 4) ?? 0;
		/** The lock of `entry`, which is marked if it is this thread's; false if it is none. */
		const died = (entry: number, pending: boolean): boolean => {
			const word = (entry + offset) >>> 0;
			for (;;) {
				const had = load(word);
				if (had === undefined) return false;
				// Let go of, and nobody was told yet.
				if (pending && !(had & OWNER)) break;
				if ((had & OWNER) !== this.#tid) return true;
				if (Atomics.compareExchange(mem, word >>> 2, had | 0, had & WAITERS | OWNER_DIED) === (had | 0)) break;
			}
			this.#wake(word, 1);
			return true;
		};
		// The lowest bit of an entry says of Linux's that it is another kind of lock, which is not here.
		const pending = ((load(list + 8) ?? 0) & ~1) >>> 0;
		let entry: number | undefined = load(list);
		for (let i = 0; i < MOST && entry !== undefined; i++) {
			entry = (entry & ~1) >>> 0;
			if (entry === list) break;
			// Before the lock is let go of, whose memory is another's then.
			const next = load(entry);
			if (entry !== pending && !died(entry, false)) return;
			entry = next;
		}
		if (pending) died(pending, true);
	}

	/** The threads' section: ph_*. A thread that waits for a word, and one that a signal is for, is kwwasi's to know. */
	#threadCalls(): Record<string, (...a: any[]) => Maybe<number>> {
		const signal = (sig: number) => sig >>> 0 < 32 || (sig >= SIGRTMIN && sig <= SIGNALS);
		return {
			// (i32 *tid)
			thread_self: (out: number) => this.#inside(out >>>= 0, 4) ? this.#put32(out, this.#tid) : E.FAULT,
			// (i32 tid, u32 signal)
			thread_kill: (tid: number, sig: number) => !signal(sig) ? E.INVAL : this.#simple(R_THREAD_KILL, new Enc().u32(tid).u32(sig)),
			// (i32 tid)
			thread_interrupt: (tid: number) => this.#simple(R_THREAD_INTERRUPT, new Enc().u32(tid)),
			// (const u32 *word, u32 value, u64 ns: ~0 for ever)
			thread_wait: (word: number, value: number, ns: bigint) => {
				const bad = this.#noWord(word >>>= 0), words = this.#words;
				if (bad) return bad;
				ns = BigInt.asUintN(64, ns);
				Atomics.add(words, WORD_WAITERS, 1);
				const over = (err: number) => {
					Atomics.sub(words, WORD_WAITERS, 1);
					return err;
				};
				const wakes = Atomics.load(words, WORD_WAKES);
				if (Atomics.load(this.#i32, word >>> 2) !== (value | 0)) return over(wasiErrno(EAGAIN));
				if (!ns) return over(wasiErrno(ETIMEDOUT));
				return then(this.#simple(R_THREAD_WAIT, new Enc().u32(word).u32(wakes).u64(ns)), over);
			},
			// (const u32 *word, u32 count, u32 *woken)
			thread_wake: (word: number, count: number, out: number) => {
				const bad = this.#inside(out >>>= 0, 4) ? this.#noWord(word >>>= 0) : E.FAULT;
				return bad || then(this.#wake(word, count >>> 0), (n) => this.#put32(out, n));
			},
			// (i32 tid, u64 *ns)
			thread_cputime: (tid: number, out: number) => {
				if (!this.#inside(out >>>= 0, 8)) return E.FAULT;
				if (tid <= 0) return wasiErrno(ESRCH);
				return then(this.#cpuTime(tid), (ns) => {
					if (typeof ns === "number") return ns;
					this.#dv.setBigUint64(out, ns, true);
					return E.SUCCESS;
				});
			},
			// (i32 tid: 0 this one, u32 *policy, i32 *priority), (i32 tid, u32 policy: 0 other, 1 FIFO, 2 RR, i32 priority)
			thread_getscheduler: (tid: number, policy: number, priority: number) => {
				policy >>>= 0, priority >>>= 0;
				if (!this.#inside(policy, 4) || !this.#inside(priority, 4)) return E.FAULT;
				return tid < 0 ? E.INVAL : then(this.#call(R_THREAD_SCHED, new Enc().u32(tid).u32(0).u32(0).u32(0)), (r) => {
					if (!r.err) this.#u8.set(r.data.subarray(0, 4), policy), this.#u8.set(r.data.subarray(4, 8), priority);
					return r.err;
				});
			},
			thread_setscheduler: (tid: number, policy: number, priority: number) =>
				tid < 0 || policy >>> 0 > 2 || (policy ? priority < 1 || priority > 99 : priority !== 0) ? E.INVAL
					: this.#simple(R_THREAD_SCHED, new Enc().u32(tid).u32(1).u32(policy).u32(priority)),
			// (u32 *word): #threadOver(), once the stack is unwound
			thread_exit: (word: number) => {
				const bad = (word >>>= 0) && this.#noWord(word);
				if (bad) return bad;
				this.#leaving = word;
				return unwind();
			},
			// (const struct ph_robust *): u32 the first entry, i32 from one to its lock's word, u32 the one that is being taken or let go of
			thread_robust: (list: number) => {
				if ((list >>>= 0) && !this.#inside(list, 12)) return E.FAULT;
				this.#robust = list;
				return E.SUCCESS;
			},
		};
	}

	/** The ipc section: pi_*. */
	#ipcCalls(): Record<string, (...a: any[]) => Maybe<number>> {
		const CREATE = 4, EXCL = 8, NONBLOCK = 256, NOERROR = 0x10000, EXCEPT = 0x20000, SET = 1, STAT = 2;
		const failed = (r: Reply) => r.err;
		/** What is new is made as it says: no mode bits but permissions', and EXCL with CREATE only. */
		const making = (flags: number, mode: number) => !(flags & EXCL && !(flags & CREATE)) && !(flags & CREATE && mode & ~0o777);
		const creat = (flags: number) => (flags & CREATE ? O_CREAT : 0) | (flags & EXCL ? O_EXCL : 0);
		/** `call` with a name, with its slash and NUL, or why there is none: where it is not in the memory, before the other arguments are found not `valid`. `bare`: for one without a slash. */
		const named = (ptr: number, most: number, valid: boolean, call: (name: Uint8Array) => Maybe<number>, bare: number = E.INVAL): Maybe<number> => {
			const s = this.#cstr(ptr >>>= 0, PATH_MAX);
			if (!s && !this.#inside(ptr, PATH_MAX)) return E.FAULT;
			if (!valid) return E.INVAL;
			if (this.#u8[ptr] !== 0x2f) return bare;
			if (!s) return E.NAMETOOLONG;
			if (s.length === 2) return E.NOENT;
			if (s.indexOf(0x2f, 1) > 0) return E.ACCES;
			return s.length - 2 > most ? E.NAMETOOLONG : call(s);
		};
		/** A call whose result is a u32 at `out`, which was checked. */
		const u32 = (out: number, call: Maybe<Reply>) => then(call, (r) => r.err || this.#put32(out, this.#u32(r)));
		/** The `len` bytes at `ptr`, but none of what is too much. */
		const message = (ptr: number, len: number) => len > IPC_BYTES ? [] : [this.#bytes(ptr, len)];
		/** msgget() and semget(). */
		const get = (set: number, key: number, count: number, flags: number, mode: number, out: number) => this.#result(out >>>= 0, 4,
			() => flags & ~(CREATE | EXCL) || !making(flags, 0) || mode & ~0o777 ? E.INVAL :
				this.#call(R_IPC_GET, new Enc().u32(set).u32(key).u32(count).u32((flags & CREATE ? IPC_CREAT : 0) | (flags & EXCL ? IPC_EXCL : 0)).u32(mode)),
			(r) => this.#put32(out, this.#u32(r)));
		/** msgctl() and semctl(), whose struct has `want` bytes and its `zero` at `zero`. `command` says whether there is one. */
		const control = (set: number, want: number, zero: number, id: number, command: number, ptr: number, size: number, known: number): Maybe<number> => {
			const req = new Enc().u32(set).u32(id).u32(command);
			if (command >>> 0 > STAT) return E.INVAL;
			if (command === STAT) return this.#struct(ptr, size, known, want, () => this.#call(R_IPC_CTL, req), (r, _dv, b) => b.set(r.data.subarray(0, want)));
			if (command === SET) {
				const b = this.#given(ptr, size, want);
				if (typeof b === "number") return b;
				const v = new DataView(b.buffer), mode = v.getUint32(20, true);
				if (v.getUint32(zero, true) || mode & ~0o777) return E.INVAL;
				req.u32(v.getUint32(4, true)).u32(v.getUint32(8, true)).u32(mode).u32(set ? 0 : v.getUint32(32, true));
			}
			return this.#simple(R_IPC_CTL, req);
		};
		return {
			// (u32 which, u64 *value)
			ipc_limit: (which: number, out: number) => this.#result(out >>>= 0, 8, () => which >>> 0 >= IPC_LIMITS ? E.INVAL : this.#call(R_IPC_LIMIT, new Enc().u32(which)), (r) => {
				this.#dv.setBigUint64(out, this.#u64(r), true);
				return E.SUCCESS;
			}),
			// (name, u32 flags: 1 read, 2 write, 4 create, 8 only create, 256 nonblocking, u32 mode, u32 maxmsg, u32 msgsize, i32 *fd)
			mq_open: (name: number, flags: number, mode: number, maxmsg: number, msgsize: number, out: number) => !this.#inside(out >>>= 0, 4) ? E.FAULT :
				named(name, IPC_NAME_MAX, !!(flags & 3) && !(flags & ~(3 | CREATE | EXCL | NONBLOCK)) && making(flags, mode), (s) => {
					const fl = ((flags & 3) === 3 ? O_RDWR : flags & 2 ? O_WRONLY : 0) | creat(flags) | (flags & NONBLOCK ? O_NONBLOCK : 0);
					return u32(out, this.#call(R_MQ_OPEN, new Enc().u32(fl).u32(flags & CREATE ? mode : 0).u32(maxmsg).u32(msgsize).bytes(s)));
				}),
			// (name)
			mq_unlink: (name: number) => named(name, IPC_NAME_MAX, true, (s) => this.#simple(R_IPC_UNLINK, new Enc().u32(0).bytes(s))),
			// (i32 fd, data, u32 len, u32 priority, u64 deadline)
			mq_send: (fd: number, data: number, len: number, priority: number, deadline: bigint) => !this.#inside(data >>>= 0, len >>>= 0) ? E.FAULT : priority >>> 0 >= MQ_PRIO_MAX ? E.INVAL :
				then(this.#call(R_MQ_SEND, new Enc().u32(fd).u32(priority).u64(deadline).u32(len), message(data, len)), failed),
			// (i32 fd, buf, u32 room, u64 deadline, u32 *len, u32 *priority)
			mq_receive: (fd: number, buf: number, room: number, deadline: bigint, len: number, priority: number) => {
				if (!this.#inside(buf >>>= 0, room >>>= 0) || !this.#inside(len >>>= 0, 4) || !this.#inside(priority >>>= 0, 4)) return E.FAULT;
				return then(this.#call(R_MQ_RECEIVE, new Enc().u32(fd).u32(room).u64(deadline)), (r) => {
					if (r.err) return r.err;
					this.#u8.set(r.data.subarray(4), buf);
					this.#put32(len, r.data.length - 4);
					return this.#put32(priority, this.#u32(r));
				});
			},
			// (i32 fd, struct pi_mq_attr *, u32 size, u32 *known)
			mq_getattr: (fd: number, out: number, size: number, known: number) => this.#struct(out, size, known, MQ_ATTR_SIZE, () => this.#call(R_MQ_ATTR, new Enc().u32(fd).u32(0).u32(0)), (r, dv, b) => {
				b.set(r.data.subarray(0, MQ_ATTR_SIZE));
				dv.setUint32(0, this.#u32(r) & O_NONBLOCK ? NONBLOCK : 0, true);
			}),
			// (i32 fd, u32 flags: 256 or 0)
			mq_setflags: (fd: number, flags: number) => flags & ~NONBLOCK ? E.INVAL : this.#simple(R_MQ_ATTR, new Enc().u32(fd).u32(1).u32(flags ? O_NONBLOCK : 0)),
			// (i32 fd, u32 signal: 0 nothing is sent, ~0 ask no more, i32 value)
			mq_notify: (fd: number, signal: number, value: number) => this.#simple(R_MQ_NOTIFY, new Enc().u32(fd).u32(signal).u32(value)),
			// (name, u32 flags: 4 create, 8 only create, 1 and 2 say nothing, u32 mode, u32 value, i32 *sem)
			sem_open: (name: number, flags: number, mode: number, value: number, out: number) => !this.#inside(out >>>= 0, 4) ? E.FAULT :
				named(name, SEM_NAME_MAX, !(flags & ~(3 | CREATE | EXCL)) && making(flags, mode), (s) =>
					u32(out, this.#call(R_SEM_OPEN, new Enc().u32(creat(flags)).u32(flags & CREATE ? mode : 0).u32(value).bytes(s)))),
			// (i32 sem)
			sem_close: (sem: number) => this.#simple(R_SEM, new Enc().u32(sem).u32(0)),
			// (name)
			sem_unlink: (name: number) => named(name, SEM_NAME_MAX, true, (s) => this.#simple(R_IPC_UNLINK, new Enc().u32(1).bytes(s)), E.NOENT),
			// (i32 sem)
			sem_post: (sem: number) => this.#simple(R_SEM, new Enc().u32(sem).u32(1)),
			// (i32 sem, u32 flags: 256 does not wait, u64 deadline)
			sem_wait: (sem: number, flags: number, deadline: bigint) => flags & ~NONBLOCK ? E.INVAL : this.#simple(R_SEM_WAIT, new Enc().u32(sem).u32(flags ? 1 : 0).u64(deadline)),
			// (i32 sem, u32 *value)
			sem_getvalue: (sem: number, out: number) => this.#result(out >>>= 0, 4, () => this.#call(R_SEM, new Enc().u32(sem).u32(2)), (r) => this.#put32(out, this.#u32(r))),
			// (u32 key, u32 flags: 4 create, 8 only create, u32 mode, i32 *id)
			msgget: (key: number, flags: number, mode: number, out: number) => get(0, key, 0, flags, mode, out),
			// (i32 id, i32 type, data, u32 len, u32 flags: 256 does not wait)
			msgsnd: (id: number, type: number, data: number, len: number, flags: number) => !this.#inside(data >>>= 0, len >>>= 0) ? E.FAULT : flags & ~NONBLOCK || type < 1 ? E.INVAL :
				then(this.#call(R_MSGSND, new Enc().u32(id).u32(type).u32(flags ? 1 : 0).u32(len), message(data, len)), failed),
			// (i32 id, i32 type, buf, u32 room, u32 flags: 256 does not wait, 0x10000 cuts it, 0x20000 any but that type, u32 *len, i32 *found)
			msgrcv: (id: number, type: number, buf: number, room: number, flags: number, len: number, found: number) => {
				if (!this.#inside(buf >>>= 0, room >>>= 0) || !this.#inside(len >>>= 0, 4) || !this.#inside(found >>>= 0, 4)) return E.FAULT;
				if (flags & ~(NONBLOCK | NOERROR | EXCEPT) || (flags & EXCEPT && type < 1) || room > 0x7fffffff) return E.INVAL;
				const fl = (flags & NONBLOCK ? IPC_NOWAIT : 0) | (flags & NOERROR ? MSG_NOERROR : 0) | (flags & EXCEPT ? MSG_EXCEPT : 0);
				return then(this.#call(R_MSGRCV, new Enc().u32(id).u32(type).u32(room).u32(fl)), (r) => {
					if (r.err) return r.err;
					this.#u8.set(r.data.subarray(8), buf);
					this.#put32(len, r.data.length - 8);
					return this.#put32(found, new DataView(r.data.buffer, r.data.byteOffset).getUint32(4, true));
				});
			},
			// (i32 id, u32 command: 0 remove, 1 set, 2 stat, struct pi_msqid *, u32 size, u32 *known), and struct pi_semid *
			msgctl: (id: number, command: number, ptr: number, size: number, known: number) => control(0, MSQID_SIZE, 44, id, command, ptr, size, known),
			semctl: (id: number, command: number, ptr: number, size: number, known: number) => control(1, SEMID_SIZE, 28, id, command, ptr, size, known),
			// (u32 key, u32 count, u32 flags, u32 mode, i32 *id)
			semget: (key: number, count: number, flags: number, mode: number, out: number) => get(1, key, count, flags, mode, out),
			// (i32 id, const struct pi_sembuf *: u32 num, i32 op, u32 flags: 256 does not wait, 0x40000 undone at the end, u32 count, u64 timeout): kwwasi looks at the flags, but not of too many
			semop: (id: number, ops: number, count: number, timeout: bigint) => !this.#inside(ops >>>= 0, (count >>>= 0) * SEMBUF_SIZE) ? E.FAULT :
				then(this.#call(R_SEMOP, new Enc().u32(id).u32(count).u64(timeout), [this.#bytes(ops, Math.min(count, IPC_ELEMENTS) * SEMBUF_SIZE)]), failed),
			// (i32 id, u32 num, struct pi_sem *, u32 size, u32 *known)
			semval: (id: number, num: number, out: number, size: number, known: number) => this.#struct(out, size, known, SEM_SIZE, () => this.#call(R_SEMVAL, new Enc().u32(id).u32(num).u32(1)),
				(r, _dv, b) => b.set(r.data.subarray(0, SEM_SIZE))),
			// (i32 id, u32 num, const u32 *values, u32 count)
			semset: (id: number, num: number, values: number, count: number) => !this.#inside(values >>>= 0, (count >>>= 0) * 4) ? E.FAULT :
				then(this.#call(R_SEMVAL, new Enc().u32(id).u32(num).u32(0).u32(count), [this.#bytes(values, Math.min(count, IPC_ELEMENTS) * 4)]), failed),
		};
	}

	/** The sockets' section: ps_*. */
	#socketCalls(): Record<string, (...a: any[]) => Maybe<number>> {
		/** Is there a place for an address, `room` bytes at `addr` and its length at `len`? With no room neither need be there. */
		const place = (addr: number, room: number, len: number) => this.#inside(addr, room) && (len || room ? this.#inside(len, 4) : true);
		/** An address of `whole` bytes, cut to its place. */
		const putAddr = (b: Uint8Array, whole: number, addr: number, room: number, len: number) => {
			this.#u8.set(b.subarray(0, room), addr);
			if (len) this.#put32(len, whole);
		};
		const nonblock = (flags: number) => flags ? O_NONBLOCK : 0;
		/** (i32 fd, addr, u32 room, u32 *len) */
		const nameCall = (nr: number) => (fd: number, addr: number, room: number, len: number): Maybe<number> => {
			addr >>>= 0, room >>>= 0, len >>>= 0;
			if (!place(addr, room, len)) return E.FAULT;
			return then(this.#sys(nr, [fd, [OUT, ADDR_MAX], [INOUT, 4]], [new Uint8Array([ADDR_MAX, 0, 0, 0])]), (r) => {
				if (r.err) return r.err;
				const v = new DataView(r.data.buffer, r.data.byteOffset, r.data.byteLength), n = v.getUint32(8, true);
				putAddr(r.data.subarray(12, 12 + n), v.getUint32(12 + n + 4, true), addr, room, len);
				return E.SUCCESS;
			});
		};
		/** (i32 fd, const addr, u32 len): bind() or connect(). */
		const addrCall = (connect: number) => (fd: number, addr: number, len: number): Maybe<number> => {
			addr >>>= 0, len >>>= 0;
			if (!this.#inside(addr, len)) return E.FAULT;
			const a = this.#sockaddr(addr, len);
			return typeof a === "number" ? a : this.#simple(R_SOCK_ADDR, new Enc(16 + ADDR_MAX).u32(connect).u32(fd).bytes(a));
		};
		/** The type of a family's socket and its protocol, or why there is none. Linux has more of each. */
		const kind = (family: number, type: number, protocol: number, flags: number): number => {
			type >>>= 0;
			if (flags & ~OPEN_NONBLOCK || (type !== SOCK_STREAM && type !== SOCK_DGRAM && type !== SOCK_SEQPACKET)) return E.INVAL;
			if (family !== AF_UNIX && family !== AF_INET && family !== AF_INET6) return wasiErrno(EAFNOSUPPORT);
			if (family !== AF_UNIX && type === SOCK_SEQPACKET) return E.NOTSUP;
			return protocol && (family === AF_UNIX || protocol !== (type === SOCK_STREAM ? 6 : 17)) ? wasiErrno(EPROTONOSUPPORT) : E.SUCCESS;
		};
		/** `call`, if the socket has that option: ENOPROTOOPT, unless it is no socket. */
		const option = (fd: number, level: number, name: number, set: boolean, call: (size: number) => Maybe<number>): Maybe<number> => {
			const size = SOCK_OPTIONS.get(level)?.get(name), multicast = level === 0 && SOCK_MULTICAST.includes(name);
			const none = !size || (set ? level === SOL_SOCKET && SOCK_TELLS.includes(name) : level === 0 && (name === IP_ADD_MEMBERSHIP || name === IP_DROP_MEMBERSHIP));
			if (!none && !multicast) return call(size);
			return then(this.#sys(SYS_getsockopt, [fd, SOL_SOCKET, SO_TYPE, [OUT, 4], [INOUT, 4]], [new Uint8Array([4, 0, 0, 0])]), (r) => {
				if (r.err) return r.err;
				return none || r.data[12] !== SOCK_DGRAM ? wasiErrno(ENOPROTOOPT) : call(size);
			});
		};
		/** Linux has another errno too for an option that a socket does not have. */
		const optionErr = (r: Reply) => r.linux === EOPNOTSUPP ? wasiErrno(ENOPROTOOPT) : r.err;
		return {
			// (u32 which, u64 *value)
			socket_limit: (which: number, out: number) => {
				if (!this.#inside(out >>>= 0, 8)) return E.FAULT;
				which >>>= 0;
				const known = [0, IOV_MAX, SOCK_RIGHTS, SOCK_CONTROL][which];
				if (known === undefined) return E.INVAL;
				if (!which) return this.#scalar(R_SOCK_BACKLOG, new Enc(), out, true);
				this.#dv.setBigUint64(out, BigInt(known), true);
				return E.SUCCESS;
			},
			// (i32 family, u32 type, i32 protocol, u32 flags: 256 non-blocking, i32 *fd)
			socket: (family: number, type: number, protocol: number, flags: number, out: number) => this.#result(out >>>= 0, 4,
				() => kind(family, type, protocol, flags) || this.#sys(SYS_socket, [family, type | O_CLOEXEC | nonblock(flags), protocol]), (r) => this.#put32(out, this.#u32(r))),
			// (i32 family, u32 type, i32 protocol, u32 flags, i32 fds[2])
			socketpair: (family: number, type: number, protocol: number, flags: number, out: number) => this.#result(out >>>= 0, 8,
				() => kind(family, type, protocol, flags) || (family !== AF_UNIX ? E.NOTSUP : this.#sys(SYS_socketpair, [family, type | O_CLOEXEC | nonblock(flags), 0, [OUT, 8]])), (r) => {
					this.#u8.set(r.data.subarray(12, 20), out);
					return E.SUCCESS;
				}),
			bind: addrCall(0),
			connect: addrCall(1),
			// (i32 fd, i32 backlog). To Linux one below 0 is the most.
			listen: (fd: number, backlog: number) => then(this.#sys(SYS_listen, [fd, Math.max(0, backlog)]), (r) => r.err),
			// (i32 fd, u32 flags, addr, u32 room, u32 *len, i32 *made)
			accept: (fd: number, flags: number, addr: number, room: number, len: number, out: number) => {
				addr >>>= 0, room >>>= 0, len >>>= 0, out >>>= 0;
				if (!place(addr, room, len) || !this.#inside(out, 4)) return E.FAULT;
				if (flags & ~OPEN_NONBLOCK) return E.INVAL;
				return then(this.#call(R_SOCK_ACCEPT, new Enc().u32(fd).u32(flags ? 1 : 0)), (r) => {
					if (r.err) return r.err;
					putAddr(r.data.subarray(8), new DataView(r.data.buffer, r.data.byteOffset).getUint32(4, true), addr, room, len);
					return this.#put32(out, this.#u32(r));
				});
			},
			// (i32 fd, u32 how: 1 no more received, 2 no more sent)
			shutdown: (fd: number, how: number) => how < 1 || how > 3 ? E.INVAL : this.#simple(R_SHUTDOWN, new Enc().u32(fd).u32(how)),
			getsockname: nameCall(SYS_getsockname),
			getpeername: nameCall(SYS_getpeername),
			// (i32 fd, const data, u32 len, u32 flags, const addr, u32 addr_len, u32 *sent)
			sendto: (fd: number, data: number, len: number, flags: number, addr: number, addrLen: number, out: number) => {
				data >>>= 0, len >>>= 0, addr >>>= 0, addrLen >>>= 0, out >>>= 0;
				if (!this.#inside(data, len) || !this.#inside(addr, addrLen) || !this.#inside(out, 4)) return E.FAULT;
				if (flags & ~MSG_SEND) return E.INVAL;
				const a = addr || addrLen ? this.#sockaddr(addr, addrLen) : new Uint8Array();
				return typeof a === "number" ? a : this.#sockSend(fd, flags, a, [], [[data, len]], out);
			},
			// (i32 fd, buf, u32 room, u32 flags, addr, u32 addr_room, u32 *addr_len, u32 *len)
			recvfrom: (fd: number, buf: number, room: number, flags: number, addr: number, addrRoom: number, addrLen: number, out: number) => {
				buf >>>= 0, room >>>= 0, addr >>>= 0, addrRoom >>>= 0, addrLen >>>= 0, out >>>= 0;
				if (!this.#inside(buf, room) || !place(addr, addrRoom, addrLen) || !this.#inside(out, 4)) return E.FAULT;
				if (flags & ~MSG_RECV) return E.INVAL;
				return this.#sockRecv(fd, flags, [[buf, room]], -1, out, (_flags, name, whole) => putAddr(name, whole, addr, addrRoom, addrLen));
			},
			// (i32 fd, const struct ps_msg *, u32 size, u32 flags, u32 *sent)
			sendmsg: (fd: number, ptr: number, size: number, flags: number, out: number) => {
				const m = this.#psMsg(ptr >>>= 0, size, flags, out >>>= 0, true);
				if (typeof m === "number") return m;
				const a = m.name || m.namelen ? this.#sockaddr(m.name, m.namelen) : new Uint8Array();
				if (typeof a === "number") return a;
				if (!m.iovs) return wasiErrno(EMSGSIZE);
				if (m.controllen > SOCK_CONTROL) return wasiErrno(ENOBUFS);
				const fds = this.#rights(m.control, m.controllen);
				return fds ? this.#sockSend(fd, flags, a, fds, m.iovs, out) : E.INVAL;
			},
			// (i32 fd, struct ps_msg *, u32 size, u32 flags, u32 *len)
			recvmsg: (fd: number, ptr: number, size: number, flags: number, out: number) => {
				const m = this.#psMsg(ptr >>>= 0, size, flags, out >>>= 0, false);
				if (typeof m === "number") return m;
				if (!m.iovs) return wasiErrno(EMSGSIZE);
				const rights = Math.min(SOCK_RIGHTS, Math.max(0, Math.floor((m.controllen - CMSG_SIZE) / 4)));
				return this.#sockRecv(fd, flags, m.iovs, rights, out, (got, name, whole, fds) => {
					const dv = this.#dv;
					if (m.name) {
						this.#u8.set(name.subarray(0, m.namelen), m.name);
						dv.setUint32(ptr + 4, whole, true);
					}
					if (fds.length) {
						dv.setUint32(m.control, CMSG_SIZE + fds.length, true);
						dv.setInt32(m.control + 4, SOL_SOCKET, true);
						dv.setInt32(m.control + 8, 1, true); // PS_SCM_RIGHTS
						this.#u8.set(fds, m.control + CMSG_SIZE);
					}
					dv.setUint32(ptr + 20, fds.length && CMSG_SIZE + fds.length, true);
					dv.setUint32(ptr + 24, got, true);
				});
			},
			// (i32 fd, u32 *at)
			sockatmark: (fd: number, out: number) => this.#result(out >>>= 0, 4, () => this.#call(R_SOCK_MARK, new Enc().u32(fd)), (r) => this.#put32(out, this.#u32(r))),
			// (i32 fd, i32 level, i32 name, value, u32 room, u32 *len)
			getsockopt: (fd: number, level: number, name: number, value: number, room: number, len: number) => {
				value >>>= 0, room >>>= 0, len >>>= 0;
				if (!this.#inside(value, room) || !this.#inside(len, 4)) return E.FAULT;
				return option(fd, level, name, false, (size) => {
					// A timeout is Linux's struct timeval: i64 seconds, microseconds.
					const own = level === SOL_SOCKET ? name : -1, time = own === SO_RCVTIMEO || own === SO_SNDTIMEO, n = time ? 16 : size;
					return then(this.#sys(SYS_getsockopt, [fd, level, name, [OUT, n], [INOUT, 4]], [new Uint8Array([n, 0, 0, 0])]), (r) => {
						if (r.err) return optionErr(r);
						const b = r.data.slice(12, 12 + n), v = new DataView(b.buffer);
						if (time) v.setBigInt64(0, v.getBigInt64(0, true) * 1000000000n + v.getBigInt64(8, true) * 1000n, true);
						else if (own === SO_ERROR) v.setInt32(0, v.getInt32(0, true) && wasiErrno(v.getInt32(0, true)), true);
						// Linux tells twice what was set, with its own bookkeeping.
						else if (own === SO_SNDBUF || own === SO_RCVBUF) v.setInt32(0, v.getInt32(0, true) >> 1, true);
						const cut = Math.min(size, room);
						this.#u8.set(b.subarray(0, cut), value);
						return this.#put32(len, cut);
					});
				});
			},
			// (i32 fd, i32 level, i32 name, const value, u32 len)
			setsockopt: (fd: number, level: number, name: number, value: number, len: number) => {
				value >>>= 0, len >>>= 0;
				if (!this.#inside(value, len)) return E.FAULT;
				return option(fd, level, name, true, (size) => {
					if (len < size) return E.INVAL;
					let b: Uint8Array = this.#u8.slice(value, value + size);
					const v = new DataView(b.buffer), int = v.getInt32(0, true);
					if (level === SOL_SOCKET && (name === SO_RCVTIMEO || name === SO_SNDTIMEO)) {
						const ns = v.getBigInt64(0, true);
						if (ns < 0n) return wasiErrno(EDOM);
						// Rounded up: 0 is for ever.
						const us = (ns + 999n) / 1000n;
						b = new Uint8Array(new BigInt64Array([us / 1000000n, us % 1000000n]).buffer);
					}
					// What Linux takes besides, and a group that is none, also to leave.
					if (level === 0 && ((name === IP_TTL && int < 1) || (name === IP_MULTICAST_LOOP && int >>> 0 > 1) || (size === 8 && (b[0]! & 0xf0) !== 0xe0))) return E.INVAL;
					return then(this.#sys(SYS_setsockopt, [fd, level, name, [IN, b.length], b.length], [b]), optionErr);
				});
			},
			// (struct ps_interface *: u32 index, char name[16], u32 room, u32 *count)
			interfaces: (list: number, room: number, count: number) => {
				list >>>= 0, room >>>= 0, count >>>= 0;
				if (!this.#inside(list, room * INTERFACE_SIZE) || !this.#inside(count, 4)) return E.FAULT;
				return then(this.#call(R_INTERFACES, new Enc()), (r) => {
					if (r.err) return r.err;
					const n = r.data.length / INTERFACE_SIZE;
					this.#put32(count, n);
					if (n > room) return E.RANGE;
					this.#u8.set(r.data, list);
					return E.SUCCESS;
				});
			},
		};
	}
	/**
	 * The address that a program gives, as Linux has it (`len` bytes at `ptr`,
	 * which are in the memory), or why it is none: too short for its family, not 0
	 * in `zero`, or a local one that is no file's name (Linux has more of them).
	 */
	#sockaddr(ptr: number, len: number): Uint8Array | number {
		if (len < 2) return E.INVAL;
		const b = this.#u8.slice(ptr, ptr + Math.min(len, ADDR_MAX)), family = b[0]! | b[1]! << 8;
		if (family === AF_UNIX) return len > ADDR_UN ? E.NAMETOOLONG : b[2] ? b : wasiErrno(ENOENT);
		if (family === AF_INET) return len < ADDR_IN || b.subarray(8, ADDR_IN).some((x) => x !== 0) ? E.INVAL : b;
		return family === AF_INET6 && len < ADDR_IN6 ? E.INVAL : b;
	}
	/**
	 * struct ps_msg at `ptr`, `size` bytes: u32 name, namelen, iov, iovlen, control,
	 * controllen, flags. The size, each pointer (`out` too, the result's), and
	 * then the values and `flags`, or their error. Without `iovs`: there are too many.
	 */
	#psMsg(ptr: number, size: number, flags: number, out: number, send: boolean): number | { name: number; namelen: number; iovs?: Array<[number, number]>; control: number; controllen: number } {
		size >>>= 0;
		if (size < MSG_SIZE) return E.INVAL;
		if (!this.#inside(ptr, size) || !this.#inside(out, 4)) return E.FAULT;
		const dv = this.#dv, u32 = (i: number) => dv.getUint32(ptr + i * 4, true);
		const name = u32(0), namelen = name && u32(1), iov = u32(2), iovlen = u32(3), control = u32(4);
		const controllen = control || send ? u32(5) : 0;
		if (!this.#inside(name, namelen) || !this.#inside(iov, iovlen * 8) || !this.#inside(control, controllen)) return E.FAULT;
		const iovs = iovlen > IOV_MAX ? undefined : this.#iovs(iov, iovlen);
		if (iovs && !iovs.every(([p, l]) => this.#inside(p, l))) return E.FAULT;
		if (this.#more(ptr, size, MSG_SIZE) || flags & ~(send ? MSG_SEND : MSG_RECV)) return E.INVAL;
		return { name, namelen, iovs, control, controllen };
	}
	/** The descriptors in `len` bytes of control data (struct ps_cmsg: u32 len, i32 level, type), as Linux's i32s one after the other; undefined for any other kind, a wrong length or too many. */
	#rights(ptr: number, len: number): number[] | undefined {
		const dv = this.#dv, fds: number[] = [];
		for (let at = 0; at < len;) {
			const p = ptr + at, left = len - at;
			if (left < CMSG_SIZE) return undefined;
			const n = dv.getUint32(p, true);
			if (n < CMSG_SIZE || n > left || n % 4 || dv.getInt32(p + 4, true) !== SOL_SOCKET || dv.getInt32(p + 8, true) !== 1) return undefined;
			for (let i = CMSG_SIZE; i < n; i += 4) fds.push(dv.getInt32(p + i, true));
			at += n;
		}
		return fds.length > SOCK_RIGHTS ? undefined : fds;
	}
	/** The parts of `iovs` that are [from, from + n) of all of it. */
	#part(iovs: Array<[number, number]>, from: number, n: number): Array<[number, number]> {
		const part: Array<[number, number]> = [];
		for (const [p, l] of iovs) {
			if (!n) break;
			const skip = Math.min(from, l), take = Math.min(l - skip, n);
			from -= skip, n -= take;
			if (take) part.push([p + skip, take]);
		}
		return part;
	}
	/** ps_sendto() and ps_sendmsg() of what is at `iovs`, in as many requests as a stream's bytes take: kwwasi ends the first with an error, and the others with less than all. */
	#sockSend(fd: number, flags: number, addr: Uint8Array, fds: number[], iovs: Array<[number, number]>, out: number): Maybe<number> {
		const total = iovs.reduce((s, [, l]) => s + l, 0);
		const step = (done: number): Maybe<number> => {
			const n = Math.min(MAX_IO, total - done), first = !done;
			const req = new Enc(32 + ADDR_MAX + (first ? fds.length * 4 : 0)).u32(fd).u32(flags).u32(first ? 0 : 1).u32(Math.min(total - done, 0xffffffff)).u32(first ? addr.length : 0).u32(first ? fds.length : 0);
			if (first) {
				req.bytes(addr);
				for (const f of fds) req.u32(f);
			}
			const u8 = this.#u8;
			return then(this.#call(R_SOCK_SEND, req, this.#part(iovs, done, n).map(([p, l]) => u8.subarray(p, p + l))), (r) => {
				if (r.err) return r.err;
				const sent = this.#u32(r);
				return sent === n && done + n < total ? step(done + n) : this.#put32(out, done + sent);
			});
		};
		return step(0);
	}
	/** ps_recvfrom() (`rights` -1) and ps_recvmsg() into `iovs`, as #sockSend(). `beside` puts what comes with the bytes: flags, the address and its length, descriptors (i32s). */
	#sockRecv(fd: number, flags: number, iovs: Array<[number, number]>, rights: number, out: number, beside: (flags: number, name: Uint8Array, whole: number, fds: Uint8Array) => void): Maybe<number> {
		const total = iovs.reduce((s, [, l]) => s + l, 0), all = (flags & MSG_WAITALL) !== 0 && !(flags & MSG_PEEK);
		const step = (done: number): Maybe<number> => {
			const room = Math.min(MAX_IO, total - done);
			return then(this.#call(R_SOCK_RECV, new Enc().u32(fd).u32(flags).u32(done ? 1 : 0).u32(room).u32(rights)), (r) => {
				if (r.err) return r.err;
				const v = new DataView(r.data.buffer, r.data.byteOffset, r.data.byteLength), u32 = (i: number) => v.getUint32(i * 4, true);
				const n = u32(0), got = u32(1), whole = u32(2), nameEnd = 16 + Math.min(whole, ADDR_MAX), fdsEnd = nameEnd + u32(3) * 4;
				const u8 = this.#u8;
				let at = fdsEnd;
				for (const [p, l] of this.#part(iovs, done, n)) {
					u8.set(r.data.subarray(at, at + l), p);
					at += l;
				}
				if (all && n === room && done + n < total && fdsEnd === nameEnd && !(got & MSG_CTRUNC)) return step(done + n);
				beside(got, r.data.subarray(16, nameEnd), whole, r.data.subarray(nameEnd, fdsEnd));
				return this.#put32(out, done + n);
			});
		};
		return step(0);
	}

	/**
	 * LINUX_MODULE's functions. Pointers are the program's (u32), errors are
	 * negative Linux errnos (not WASI's), structs and numbers those of arm64.
	 * kwwasi checks each system call's arguments against what the call takes;
	 * here only that they are in the program's memory.
	 */
	#linuxCalls(): Record<string, (...a: any[]) => Maybe<number | bigint>> {
		return {
			// (u32 nr, u32 n, const struct lx_arg args[n]: u32 kind, u32 len, u64 value) -> i64
			syscall: (nr: number, n: number, args: number) => this.#syscall(nr >>> 0, n >>> 0, args >>> 0),
			// (i32 fd, const struct lx_msghdr *, u32 flags) -> i32 bytes
			sendmsg: (fd: number, msg: number, flags: number) => this.#sendmsg(fd, msg >>> 0, flags),
			// (i32 fd, struct lx_msghdr *, u32 flags) -> i32 bytes
			recvmsg: (fd: number, msg: number, flags: number) => this.#recvmsg(fd, msg >>> 0, flags),
			// (u32 nr, u32 cmd) -> i32: 1 if `syscall` does it (with this ioctl or fcntl command), else 0
			has_syscall: (nr: number, cmd: number) => nr === SYS_sendmsg || nr === SYS_recvmsg ? 0 :
				then(this.#call(R_HAS_SYSCALL, new Enc().u32(nr).u32(cmd)), (r) => r.linux ? 0 : 1),
			// (char *buf, u32 len, u32 *size) -> i32: 0, or -ERANGE for a `len` that is too small
			listeners: (buf: number, len: number, size: number) => {
				buf >>>= 0, len >>>= 0, size >>>= 0;
				if (!this.#inside(buf, len) || !this.#inside(size, 4)) return -EFAULT;
				return then(this.#call(R_LISTENERS, new Enc()), (r) => {
					if (r.linux) return -r.linux;
					this.#put32(size, r.data.length);
					if (r.data.length > len) return -ERANGE;
					this.#u8.set(r.data, buf);
					return 0;
				});
			},
		};
	}

	#syscall(nr: number, n: number, args: number): Maybe<bigint> {
		// Functions of their own: their msghdr has pointers, and R_SYSCALL's arguments for them are not Linux's.
		if (nr === SYS_sendmsg || nr === SYS_recvmsg) return BigInt(-ENOSYS);
		if (n > 6) return BigInt(-EINVAL);
		if (!this.#inside(args, n * 16)) return BigInt(-EFAULT);
		const u8 = this.#u8, dv = this.#dv;
		const req = new Enc(8 + n * 16).u32(nr).u32(n), data: Uint8Array[] = [], outs: Array<[number, number]> = [], imm: number[] = [];
		let total = 0;
		for (let i = 0; i < n; i++) {
			const p = args + i * 16, kind = dv.getUint32(p, true), value = dv.getBigUint64(p + 8, true);
			if (kind > 3) return BigInt(-EINVAL);
			if (kind === 0) {
				req.u32(0).u32(0).u64(value);
				imm[i] = Number(BigInt.asIntN(32, value));
				continue;
			}
			// A buffer (1 in, 2 out, 3 both): its bytes cross instead of its address.
			const len = dv.getUint32(p + 4, true), ptr = Number(value);
			total += len;
			if (total > LINUX_MAX) return BigInt(-EBIG);
			// NULL: the call gets it as such, and its size.
			if (!ptr) {
				req.u32(0).u32(len).u64(0n);
				imm[i] = 0;
				continue;
			}
			if (!this.#inside(ptr, len)) return BigInt(-EFAULT);
			req.u32(kind).u32(len).u64(0n);
			if (kind & 1) data.push(u8.subarray(ptr, ptr + len));
			if (kind & 2) outs.push([ptr, len]);
		}
		return then(this.#call(R_SYSCALL, req, data), (r) => {
			if (r.linux) return BigInt(-r.linux);
			const v = new DataView(r.data.buffer, r.data.byteOffset, r.data.byteLength);
			const mem = this.#u8;
			let at = 8;
			for (const [ptr, len] of outs) {
				const got = v.getUint32(at, true);
				mem.set(r.data.subarray(at + 4, at + 4 + Math.min(got, len)), ptr);
				at += 4 + got;
			}
			if (nr === SYS_close) this.#preopens.delete(imm[0]!);
			else if (nr === SYS_dup3) this.#preopens.delete(imm[1]!);
			return v.getBigInt64(0, true);
		});
	}

	/**
	 * struct lx_msghdr, a wasm32 msghdr: u32 name, namelen, iov, iovlen,
	 * control, controllen, flags; an iovec is u32 base, len. Everything is
	 * checked before the call, so that no message is taken and then lost. A
	 * negative errno if it is not one; `size`: the data's.
	 */
	#msghdr(ptr: number): number | { name: number; namelen: number; iovs: Array<[number, number]>; size: number; control: number; controllen: number } {
		if (!this.#inside(ptr, 28)) return -EFAULT;
		const dv = this.#dv, u32 = (i: number) => dv.getUint32(ptr + i * 4, true);
		const name = u32(0), iov = u32(2), iovlen = u32(3), control = u32(4), controllen = u32(5);
		if (name && u32(1) > 0x7fffffff) return -EINVAL;
		const namelen = name ? Math.min(u32(1), NAME_MAX) : 0;
		if (iovlen > IOV_MAX) return -EMSGSIZE;
		if (!this.#inside(iov, iovlen * 8)) return -EFAULT;
		const iovs = this.#iovs(iov, iovlen), size = iovs.reduce((s, [, l]) => s + l, 0);
		if (namelen + size + controllen > LINUX_MAX) return -EBIG;
		if (!this.#inside(name, namelen) || !iovs.every(([p, l]) => this.#inside(p, l))) return -EFAULT;
		if (control && !this.#inside(control, controllen)) return -EFAULT;
		return { name, namelen, iovs, size, control, controllen };
	}

	/** sendmsg() as kwwasi's R_SYSCALL has it: fd, in name, in data, in control, flags. */
	#sendmsg(fd: number, ptr: number, flags: number): Maybe<number> {
		const m = this.#msghdr(ptr);
		if (typeof m === "number") return m;
		const u8 = this.#u8;
		const data = m.iovs.map(([p, l]) => u8.subarray(p, p + l));
		if (m.name) data.unshift(u8.subarray(m.name, m.name + m.namelen));
		if (m.control) data.push(u8.subarray(m.control, m.control + m.controllen));
		// NULL is no buffer, whatever its length.
		const args: Array<number | [number, number]> = [fd, [m.name ? IN : IMM, m.namelen], [IN, m.size], [m.control ? IN : IMM, m.controllen], flags];
		return then(this.#sys(SYS_sendmsg, args, data), (r) => r.linux ? -r.linux : this.#u32(r) | 0);
	}

	/** recvmsg(): fd, out name, out data, out control, out u32 namelen, controllen, flags, then flags. */
	#recvmsg(fd: number, ptr: number, flags: number): Maybe<number> {
		const m = this.#msghdr(ptr);
		if (typeof m === "number") return m;
		const args: Array<number | [number, number]> = [fd, [m.name ? OUT : IMM, m.namelen], [OUT, m.size], [m.control ? OUT : IMM, m.controllen], [OUT, 12], flags];
		return then(this.#sys(SYS_recvmsg, args), (r) => {
			if (r.linux) return -r.linux;
			const v = new DataView(r.data.buffer, r.data.byteOffset, r.data.byteLength), mem = this.#u8, dv = this.#dv;
			let at = 8;
			const next = () => {
				const len = v.getUint32(at, true), b = r.data.subarray(at + 4, at + 4 + len);
				at += 4 + len;
				return b;
			};
			if (m.name) mem.set(next(), m.name);
			const data = next();
			let put = 0;
			for (const [p, l] of m.iovs) {
				if (put >= data.length) break;
				mem.set(data.subarray(put, put + l), p);
				put += l;
			}
			if (m.control) mem.set(next(), m.control);
			// The lengths and flags, after the rest: `at` is past their size.
			at += 4;
			if (m.name) dv.setUint32(ptr + 4, v.getUint32(at, true), true);
			dv.setUint32(ptr + 20, v.getUint32(at + 4, true), true);
			dv.setUint32(ptr + 24, v.getUint32(at + 8, true), true);
			return this.#u32(r) | 0;
		});
	}

	/**
	 * struct pp_spawn at `ptr`, `size` bytes, for a child, whose pid goes to `out`, or
	 * without it for another program in this one's place (kwwasi.c,
	 * read_plan()). An exec that runs has no reply: kwwasi's connections close,
	 * and the owner ends this worker where it waits.
	 *
	 * u32 path, argv, envp (0: the program's own), cwd (0: the same), actions,
	 * n_actions, flags (1 $PATH, 2 setsid, 4 setpgroup, 8 uid, 16 gid, 32
	 * groups, 64 envp's $PATH, 128 umask, 256 controlling terminal, 512 foreground, 1024 policy and priority, 2048 priority), pgroup, u64 sigmask, u64 sigdefault,
	 * u32 uid, gid, groups, n_groups, umask, tty, policy, i32 priority; an action is u32 op, fd, arg,
	 * mode, path.
	 */
	#launch(ptr: number, size: number, out?: number): Maybe<number> {
		if (size < SPAWN_SIZE) return E.INVAL;
		if (!this.#inside(ptr, size) || (out !== undefined && !this.#inside(out, 4))) return E.FAULT;
		const none = new Uint8Array(1), dv = this.#dv, u32 = (i: number) => dv.getUint32(ptr + i * 4, true);
		const envp = u32(2), acts = u32(4), nact = u32(5), flags = u32(6), umask = flags & SPAWN_UMASK ? u32(16) : 0;
		const groups = u32(14), ngroups = flags & SPAWN_GROUPS ? u32(15) : 0;
		// What is left of LINUX_MAX: once it is less than 0, no more strings are looked at.
		let room = LINUX_MAX, fault = !this.#inside(acts, nact * 20) || !this.#inside(groups, ngroups * 4);
		const str = (p: number): Uint8Array => {
			if (fault || room <= 0) return none;
			const s = this.#cstr(p, room);
			if (!s) this.#inside(p, room) ? (room = 0) : (fault = true);
			else room -= s.length + 4;
			return s ?? none;
		};
		const req = new Enc().u32(flags | (envp ? 0 : SPAWN_INHERIT_ENV)).u32(u32(7)).u32(umask);
		req.u64(dv.getBigUint64(ptr + 32, true)).u64(dv.getBigUint64(ptr + 40, true));
		req.str(str(u32(0))).str(u32(3) ? str(u32(3)) : none);
		/** The strings of the array at `p`, which ends with NULL. */
		const vector = (p: number) => {
			const list: Uint8Array[] = [];
			for (;; p += 4) {
				if (!this.#inside(p, 4)) fault = true;
				const s = fault || room <= 0 ? 0 : dv.getUint32(p, true);
				if (!s) break;
				list.push(str(s));
			}
			req.u32(list.length);
			for (const s of list) req.str(s);
		};
		vector(u32(1));
		if (envp) vector(envp);
		else req.u32(0);
		let bad = this.#more(ptr, size, SPAWN_SIZE) || (flags & ~SPAWN_FLAGS) !== 0 || (out === undefined && (flags & SPAWN_JOB) !== 0) || (flags & (SPAWN_SETCTTY | SPAWN_SETSID)) === SPAWN_SETCTTY || (umask & ~0o777) !== 0 || ngroups > GROUPS_MAX ||
			((flags & SPAWN_SCHEDULER) !== 0 && !schedulable(u32(18), u32(19) | 0));
		req.u32(nact);
		for (let i = 0; i < nact && !fault; i++) {
			const f = (j: number) => dv.getUint32(acts + i * 20 + j * 4, true), op = f(0), open = op === ACTION_OPEN;
			const arg = open ? openFlags(f(2)) : f(2);
			if (op < 1 || op > ACTIONS || arg === undefined || (open && f(2) & OPEN_CREATE && f(3) & ~0o777)) bad = true;
			const path = open || op === ACTION_CHDIR ? str(f(4)) : none;
			room -= 24;
			if (room > 0 && !bad) req.u32(op).u32(f(1)).u32(arg!).u32(f(3)).str(path);
		}
		if (fault) return E.FAULT;
		if (bad) return E.INVAL;
		if (room - ngroups * 4 <= 0) return E.TOOBIG;
		if (flags & SPAWN_TTY) req.u32(u32(17));
		if (flags & SPAWN_SCHED) req.u32(u32(18)).u32(u32(19));
		if (flags & SPAWN_IDS) req.u32(u32(12)).u32(u32(13)).u32(ngroups).bytes(this.#bytes(groups, ngroups * 4));
		return out === undefined ? this.#simple(R_EXEC, req) : this.#scalar(R_SPAWN_PROC, req, out, false);
	}

	/**
	 * The caught signals in `mask`, which are then taken, at `out`. Where the owner can tell this
	 * thread that there are any (CH_SIGNAL), a call without one costs no
	 * request. CH_SIGNAL is cleared first: a signal after kwwasi's answer sets
	 * it again, and one before it that sets it late only costs a request; so
	 * do signals outside of `mask`, which stay. Not in a program with `sigfd`:
	 * that can be seen readable, by any thread, before the owner has told. Nor in one with
	 * threads: another one that sent a signal, or saw what came of it, can say so before the owner has.
	 */
	#sigtake(mask: bigint, out: number): Maybe<number> {
		if (!this.#inside(out, 8)) return E.FAULT;
		// A timer by CPU time may go off now, which CH_SIGNAL tells once kwwasi has replied.
		if (this.#sigHint && this.#timed()) return then(this.#cpu(), () => this.#takeHinted(mask, out));
		return this.#takeHinted(mask, out);
	}
	#takeHinted(mask: bigint, out: number): Maybe<number> {
		if (this.#sigHint && !Atomics.exchange(this.#ctl!, CH_SIGNAL, 0)) {
			this.#dv.setBigUint64(out, 0n, true);
			return E.SUCCESS;
		}
		return then(this.#call(R_SIGTAKE, new Enc().u64(mask)), (r) => {
			if (r.err) return r.err;
			if (this.#sigHint && new DataView(r.data.buffer, r.data.byteOffset, r.data.byteLength).getBigUint64(8, true)) Atomics.store(this.#ctl!, CH_SIGNAL, 1);
			this.#dv.setBigUint64(out, this.#u64(r), true);
			return E.SUCCESS;
		});
	}

	/** The import object for `module`: the functions it imports from wasi_snapshot_preview1 and wasi_unstable (WASI0). */
	imports(module: WebAssembly.Module): WebAssembly.Imports {
		const self = this;
		// Calls that ask kwwasi (block on the shared channel, or suspend), then those answered here.
		const remote: Record<string, (...a: any[]) => Maybe<number>> = {
			fd_read: (fd: number, iovs: number, n: number, nread: number) => this.#read(fd, iovs, n, nread),
			fd_pread: (fd: number, iovs: number, n: number, off: bigint, nread: number) => this.#read(fd, iovs, n, nread, off),
			fd_write: (fd: number, iovs: number, n: number, nw: number) => this.#write(fd, iovs, n, nw),
			fd_pwrite: (fd: number, iovs: number, n: number, off: bigint, nw: number) => this.#write(fd, iovs, n, nw, off),
			// whence: SET 0, CUR 1, END 2, as Linux's lseek().
			fd_seek: (fd: number, off: bigint, whence: number, out: number) =>
				whence > 2 ? E.INVAL : this.#scalar(R_SEEK, new Enc().u32(fd).u32(whence).u64(off), out, true),
			fd_tell: (fd: number, out: number) => this.#scalar(R_SEEK, new Enc().u32(fd).u32(1).u64(0n), out, true),
			fd_close: (fd: number) =>
				then(this.#simple(R_CLOSE, new Enc().u32(fd)), (err) => {
					if (!err) self.#preopens.delete(fd);
					return err;
				}),
			fd_renumber: (from: number, to: number) =>
				then(this.#simple(R_RENUMBER, new Enc().u32(from).u32(to)), (err) => {
					if (!err && from !== to) {
						const p = self.#preopens.get(from);
						self.#preopens.delete(from);
						self.#preopens.delete(to);
						if (p) self.#preopens.set(to, p);
					}
					return err;
				}),
			fd_filestat_get: (fd: number, out: number) => this.#stat(R_FSTAT, new Enc().u32(fd), out, false),
			fd_fdstat_get: (fd: number, out: number) =>
				then(this.#call(R_FDSTAT, new Enc().u32(fd)), (r) => {
					if (r.err) return r.err;
					const v = new DataView(r.data.buffer, r.data.byteOffset, r.data.byteLength);
					const mode = v.getUint32(0, true), fl = v.getUint32(4, true), seeks = v.getUint32(8, true), sotype = v.getUint32(12, true);
					let flags = 0;
					if (fl & O_APPEND) flags |= 1;
					if (fl & O_DSYNC) flags |= 2;
					if (fl & O_NONBLOCK) flags |= 4;
					if ((fl & O_SYNC) === O_SYNC) flags |= 16;
					const dv = self.#dv, type = fileType(mode);
					// A socket: SOCK_DGRAM (2) is socket_dgram, any other socket_stream.
					dv.setUint8(out, type === FT_SOCK && sotype === 2 ? FT_SOCK_DGRAM : type);
					dv.setUint16(out + 2, flags, true);
					// No rights to seek and tell where that cannot be done: isatty() in wasi-libc is a character device without them.
					const rights = type === FT_SOCK ? RIGHTS_SOCKET : seeks ? RIGHTS_ALL : RIGHTS_ALL & ~(RIGHT_FD_SEEK | RIGHT_FD_TELL);
					dv.setBigUint64(out + 8, rights, true);
					dv.setBigUint64(out + 16, type === FT_SOCK ? RIGHTS_SOCKET : RIGHTS_ALL, true);
					return E.SUCCESS;
				}),
			// fdflags: 1 APPEND, 2 DSYNC, 4 NONBLOCK, 8 RSYNC, 16 SYNC. Linux cannot change the sync ones after open: kwwasi
			// refuses (NOTSUP) another state than the descriptor's, which fcntl(F_SETFL, F_GETFL's | O_NONBLOCK) keeps.
			fd_fdstat_set_flags: (fd: number, flags: number) => flags & ~31 ? E.INVAL : this.#simple(R_SETFL, new Enc().u32(fd).u32(
				(flags & 1 ? O_APPEND : 0) | (flags & 4 ? O_NONBLOCK : 0) | (flags & 24 ? O_SYNC : flags & 2 ? O_DSYNC : 0))),
			fd_allocate: (fd: number, off: bigint, len: bigint) => this.#simple(R_ALLOCATE, new Enc().u32(fd).u64(off).u64(len)),
			fd_filestat_set_size: (fd: number, size: bigint) => this.#simple(R_FTRUNCATE, new Enc().u32(fd).u64(size)),
			fd_filestat_set_times(fd: number, atim: bigint, mtim: bigint, flags: number) {
				const [a, m] = self.#times(atim, mtim, flags);
				return self.#simple(R_UTIMENS, new Enc().u32(fd).u32(0).u64(a).u64(m));
			},
			fd_sync: (fd: number) => this.#simple(R_FSYNC, new Enc().u32(fd).u32(0)),
			fd_datasync: (fd: number) => this.#simple(R_FSYNC, new Enc().u32(fd).u32(1)),
			fd_readdir: (fd: number, buf: number, len: number, cookie: bigint, used: number) =>
				this.#into(R_READDIR, new Enc().u32(fd).u32(len).u64(cookie), buf, len, used),
			path_open(dirfd: number, lookup: number, path: number, plen: number, oflags: number,
				base: bigint, _inheriting: bigint, fdflags: number, out: number) {
				let fl = 0;
				if (oflags & 2) fl |= O_DIRECTORY;
				else if (base & RIGHT_FD_WRITE) fl |= base & RIGHT_FD_READ ? O_RDWR : O_WRONLY;
				if (oflags & 1) fl |= O_CREAT;
				if (oflags & 4) fl |= O_EXCL;
				if (oflags & 8) fl |= O_TRUNC;
				if (fdflags & 1) fl |= O_APPEND;
				if (fdflags & 2) fl |= O_DSYNC;
				if (fdflags & 4) fl |= O_NONBLOCK;
				if (fdflags & 24) fl |= O_SYNC;
				if (!(lookup & 1)) fl |= O_NOFOLLOW;
				return self.#scalar(R_OPENAT, new Enc().u32(dirfd).u32(fl).bytes(self.#bytes(path, plen)), out, false);
			},
			path_filestat_get: (fd: number, lookup: number, path: number, plen: number, out: number) =>
				this.#stat(R_STATAT, new Enc().u32(fd).u32(lookup & 1 ? 0 : AT_SYMLINK_NOFOLLOW).bytes(this.#bytes(path, plen)), out, false),
			path_filestat_set_times(fd: number, lookup: number, path: number, plen: number, atim: bigint, mtim: bigint, flags: number) {
				const [a, m] = self.#times(atim, mtim, flags);
				const p = self.#bytes(path, plen);
				if (!p.length) return 44; // ENOENT, as utimensat("")
				return self.#simple(R_UTIMENS, new Enc().u32(fd).u32(lookup & 1 ? 0 : AT_SYMLINK_NOFOLLOW).u64(a).u64(m).bytes(p));
			},
			path_create_directory: (fd: number, path: number, plen: number) =>
				this.#simple(R_MKDIRAT, new Enc().u32(fd).bytes(this.#bytes(path, plen))),
			path_remove_directory: (fd: number, path: number, plen: number) =>
				this.#simple(R_UNLINKAT, new Enc().u32(fd).u32(AT_REMOVEDIR).bytes(this.#bytes(path, plen))),
			path_unlink_file: (fd: number, path: number, plen: number) =>
				this.#simple(R_UNLINKAT, new Enc().u32(fd).u32(0).bytes(this.#bytes(path, plen))),
			path_rename: (fd: number, old: number, olen: number, nfd: number, np: number, nlen: number) =>
				this.#simple(R_RENAMEAT, new Enc().u32(fd).u32(nfd).str(this.#bytes(old, olen)).str(this.#bytes(np, nlen))),
			path_link: (fd: number, lookup: number, old: number, olen: number, nfd: number, np: number, nlen: number) =>
				this.#simple(R_LINKAT, new Enc().u32(fd).u32(nfd).u32(lookup & 1 ? AT_SYMLINK_FOLLOW : 0)
					.str(this.#bytes(old, olen)).str(this.#bytes(np, nlen))),
			path_symlink: (old: number, olen: number, fd: number, np: number, nlen: number) =>
				this.#simple(R_SYMLINKAT, new Enc().u32(fd).str(this.#bytes(old, olen)).str(this.#bytes(np, nlen))),
			path_readlink: (fd: number, path: number, plen: number, buf: number, blen: number, used: number) =>
				this.#into(R_READLINKAT, new Enc().u32(fd).bytes(this.#bytes(path, plen)), buf, blen, used),
			poll_oneoff: (inp: number, out: number, n: number, nev: number) => this.#poll(inp, out, n, nev, false),
			// Sockets the program has (kwwasi's: inherited, or KWWASI_TCPLISTEN's). fdflags: only NONBLOCK (4).
			sock_accept: (fd: number, flags: number, out: number) =>
				flags & ~4 ? E.INVAL : this.#scalar(R_ACCEPT, new Enc().u32(fd).u32(flags & 4 ? O_NONBLOCK : 0), out, false),
			sock_recv: (fd: number, iovs: number, n: number, riflags: number, nread: number, roflags: number) =>
				this.#recv(fd, iovs, n, riflags, nread, roflags),
			sock_send: (fd: number, iovs: number, n: number, _siflags: number, nw: number) => this.#write(fd, iovs, n, nw, undefined, R_SEND),
			// sdflags: 1 RD, 2 WR.
			sock_shutdown: (fd: number, how: number) => how < 1 || how > 3 ? E.INVAL : this.#simple(R_SHUTDOWN, new Enc().u32(fd).u32(how)),
		};
		/**
		 * Preview 0 (`wasi_unstable`; WebAssembly/WASI's legacy preview0 witx,
		 * wasmtime crates/wasi/witx/p0): the same functions but for whence
		 * (CUR 0, END 1, SET 2), filestat (56 bytes, u32 nlink) and poll_oneoff's
		 * subscriptions (56 bytes); it has no sock_accept.
		 */
		const WASI0_WHENCE = [1, 2, 0];
		const remote0: Record<string, (...a: any[]) => Maybe<number>> = {
			...remote,
			fd_seek: (fd: number, off: bigint, whence: number, out: number) =>
				remote.fd_seek!(fd, off, WASI0_WHENCE[whence] ?? 3, out),
			fd_filestat_get: (fd: number, out: number) => this.#stat(R_FSTAT, new Enc().u32(fd), out, true),
			path_filestat_get: (fd: number, lookup: number, path: number, plen: number, out: number) =>
				this.#stat(R_STATAT, new Enc().u32(fd).u32(lookup & 1 ? 0 : AT_SYMLINK_NOFOLLOW).bytes(this.#bytes(path, plen)), out, true),
			poll_oneoff: (inp: number, out: number, n: number, nev: number) => this.#poll(inp, out, n, nev, true),
		};
		delete remote0.sock_accept;
		const local: Record<string, (...a: any[]) => Maybe<number>> = {
			args_sizes_get: (c: number, s: number) => this.#sizes(this.#args, c, s),
			args_get: (p: number, b: number) => this.#strings(this.#args, p, b),
			environ_sizes_get: (c: number, s: number) => this.#sizes(this.#env, c, s),
			environ_get: (p: number, b: number) => this.#strings(this.#env, p, b),
			fd_prestat_get(fd: number, out: number) {
				const name = self.#preopenName(fd);
				if (!name) return E.BADF;
				self.#dv.setUint32(out, self.#preopens.has(fd) ? 0 : 1, true); // tag 0: a directory; 1: none that preview 1 knows
				self.#dv.setUint32(out + 4, name.length, true);
				return E.SUCCESS;
			},
			fd_prestat_dir_name(fd: number, buf: number, len: number) {
				const name = self.#preopenName(fd);
				if (!name) return E.BADF;
				self.#u8.set(name.subarray(0, len), buf);
				return E.SUCCESS;
			},
			fd_advise: () => E.SUCCESS,
			fd_fdstat_set_rights: () => E.SUCCESS,
			// The CPU-time clocks count in us where the engine has them (threadCpuUs), else they are the monotonic clock's.
			clock_res_get(id: number, out: number) {
				const tid = self.#cpuClock(id);
				if (id < 0 && tid) {
					return then(tid === self.#tid ? 0 : self.#simple(R_THREAD_KILL, new Enc().u32(tid).u32(0)), (err) => {
						if (!err) self.#dv.setBigUint64(out, threadCpuUs ? 1000n : nowResolution(), true);
						return err ? E.INVAL : E.SUCCESS;
					});
				}
				if (id < 0 || id > 3) return E.INVAL;
				self.#dv.setBigUint64(out, id >= 2 && threadCpuUs ? 1000n : nowResolution(), true);
				return E.SUCCESS;
			},
			clock_time_get(id: number, _precision: bigint, out: number): Maybe<number> {
				const tid = self.#cpuClock(id);
				if (tid !== undefined) {
					return then(self.#cpuTime(tid), (ns) => {
						if (typeof ns === "number") return E.INVAL;
						self.#dv.setBigUint64(out, ns, true);
						return E.SUCCESS;
					});
				}
				const t = self.#now(id);
				if (t === undefined) return E.INVAL;
				self.#dv.setBigUint64(out, t, true);
				return E.SUCCESS;
			},
			random_get(buf: number, len: number) {
				const u8 = self.#u8;
				// getRandomValues() takes no view of a SharedArrayBuffer (a threads program's memory) in browsers.
				const shared = typeof SharedArrayBuffer !== "undefined" && u8.buffer instanceof SharedArrayBuffer;
				for (let at = 0; at < len; at += 65536) {
					const part = u8.subarray(buf + at, buf + Math.min(len, at + 65536));
					if (shared) part.set(crypto.getRandomValues(new Uint8Array(part.length)));
					else crypto.getRandomValues(part);
				}
				return E.SUCCESS;
			},
			sched_yield: () => E.SUCCESS,
			proc_raise: () => E.NOSYS,
			proc_exit(code: number) {
				throw new ProcExit(code);
			},
		};
		const host: Record<string, Record<string, (...a: any[]) => Maybe<number | bigint>>> = { [POSIX_MODULE]: this.#posixCalls(), [LINUX_MODULE]: this.#linuxCalls() };
		// The program names what it imports: no lookup by its names may find Object.prototype's members.
		const own = <T>(table: Record<string, T>, name: string): T | undefined => (Object.hasOwn(table, name) ? table[name] : undefined);
		const none = () => Object.create(null) as Record<string, unknown>;
		const out = Object.create(null) as Record<string, Record<string, unknown>>;
		for (const imp of WebAssembly.Module.imports(module)) {
			if (imp.module === WASI_MEMORY.module && imp.name === WASI_MEMORY.name && imp.kind === "memory") {
				(out[imp.module] ??= none())[imp.name] = this.memory;
				continue;
			}
			if (imp.module === WASI_THREAD_SPAWN.module && imp.name === WASI_THREAD_SPAWN.name && imp.kind === "function") {
				// The new thread's tid (kwwasi's pthread for it has connected; the owner starts it on "spawned"), or a negative errno.
				(out[imp.module] ??= none())[imp.name] = (arg: number) => {
					if (!this.#ch) return -E.NOTSUP;
					const r = this.#call(R_SPAWN, new Enc().u32(arg)) as Reply;
					if (r.err) return -r.err;
					const tid = this.#u32(r);
					const n = Atomics.load(this.#ctl!, CH_SPAWNED) + 1;
					this.#port.post({ t: "spawned", tid, n });
					Atomics.store(this.#ctl!, CH_SPAWNED, n);
					return tid | 0;
				};
				continue;
			}
			const absent = absentModule(imp.module) && !this.#embedded.includes(imp.module), ours = HOST_FUNCTIONS.has(imp.module) || absent;
			if ((!WASI_MODULES.includes(imp.module) && !ours) || imp.kind !== "function") continue;
			const ns = (out[imp.module] ??= none());
			if (ours) {
				const f = !absent && HOST_FUNCTIONS.get(imp.module)!.includes(imp.name) && own(host[imp.module]!, imp.name);
				if (f && imp.name === "sigfd") this.#sigHint = false;
				if (!f && (absent || HOST_NAMES.has(imp.module))) {
					// The module's header promises it: a program may be newer than its host. Said once, as it may not expect that.
					let said = false;
					ns[imp.name] = () => {
						if (!said) this.#port.post({ t: "log", msg: `[wasi] ${this.#name}: called ${imp.module}.${imp.name}, which this host does not have (ENOSYS)` });
						said = true;
						return E.NOSYS;
					};
				}
				if (f) ns[imp.name] = this.#ch || LOCAL_CALLS.has(imp.name) ? f : new WebAssembly.Suspending(f as (...a: any[]) => Promise<number>);
				continue;
			}
			const r = own(imp.module === "wasi_unstable" ? remote0 : remote, imp.name);
			const l = own(local, imp.name);
			if (r) {
				ns[imp.name] = this.#ch ? r : new WebAssembly.Suspending(r as (...a: any[]) => Promise<number>);
			} else if (l) {
				// The CPU clocks of a program with the POSIX module ask kwwasi.
				ns[imp.name] = this.#ch || !this.#posix || !imp.name.startsWith("clock_") ? l : new WebAssembly.Suspending(l as (...a: any[]) => Promise<number>);
			} else {
				this.#port.post({ t: "log", msg: `[wasi] ${imp.module}.${imp.name} is not implemented (ENOSYS)` });
				ns[imp.name] = () => E.NOSYS;
			}
		}
		return out as WebAssembly.Imports;
	}
}

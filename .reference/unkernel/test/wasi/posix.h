/* SPDX-License-Identifier: MIT */
/* Copyright (C) 2026 Pooya Parsa <pooya@pi0.io> */
/*
 * POSIX for a wasm32-wasi program (import module "posix_v0"): what it has and WASI preview 1
 * lacks. This file is the module's specification. A runtime provides it together with its
 * preview 1, whose functions work on the same files, descriptors and signals: what that has
 * to do for a program that imports this module is said once, in the comment after this one.
 *
 * There is a section for each part of it, marked ==== and in this order:
 *   processes    pp_, PP_  processes, signals, exec, limits, the working directory
 *   files        pf_, PF_  modes, owners, access, file systems, FIFOs, locks, paths
 *   descriptors  pd_, PD_  pipes, dup, their own flags, and waiting for more than one
 *   terminals    pt_, PT_  what <termios.h> has, and pseudoterminals
 *   threads      ph_, PH_  ending one, signals for one, waiting for a word of memory
 *   ipc          pi_, PI_  message queues and semaphores, by name and by key
 *   sockets      ps_, PS_  sockets, and the interfaces of the network
 * Those are C's names, and what goes for all of them begins with posix_ or POSIX_. A
 * section begins with what goes for all of it, and the properties that are about it; its
 * topics are marked ----.
 *
 * The host's name is the one in POSIX_IMPORT(), and all sections have one set of them. It
 * is POSIX's own name of the function wherever POSIX has one, as "sigqueue", "tcgetattr"
 * or "mq_open": without a "posix_" before it ("spawn", "openpt"), and with "thread_" where
 * that has "pthread_" ("thread_kill"). One that stands for several of POSIX's has a plain
 * name for them ("stat" is fstatat(), stat() and lstat(), "sigmask" is sigprocmask() and
 * pthread_sigmask()), and what POSIX has no function for has a name of its own
 * ("start_info", "setctty"). So pp_getsid() is "getsid" and pt_getsid() "tcgetsid". One
 * that sections would share says whose it is: pp_limit(), pi_limit() and ps_limit() are
 * "limit", "ipc_limit" and "socket_limit", and every function of the threads is
 * "thread_NAME".
 *
 * Where the text of a function names one of POSIX's ("as rename()", "getppid(): ..."), what
 * POSIX.1-2024 says of that one goes, its errors too, by the conventions below and except
 * where this file says otherwise. It is the text that says which, and not the name of the
 * import: "sigwait" and "alarm" are not as POSIX's of these names, and "wait" is waitid().
 * A function whose text names none of POSIX's is specified by that text alone.
 *
 * This file does not list all that POSIX leaves open. Where POSIX leaves a choice and this
 * file is silent, what Linux does is what a program may expect, and what hosts are tested for.
 * "A host may" is said of what hosts differ in, and a program that is to run on another
 * does not count on either way. Where it can ask which, there is a name for posix_has().
 *
 * The host has a file system and a table of processes of its own, and does not pass these
 * calls on to those of a system that it runs on. One that did could not do what this module
 * asks for anyway: signals for a program that has no handlers, what pp_spawn() does before a
 * program runs, and what the comment after this one asks of preview 1. So what is said here
 * is asked of every host, also where it is as Linux has it, unless it says that a host may.
 *
 * - Conventions are preview 1's: a function returns a WASI errno (0, or the number that
 *   wasi-libc's <errno.h> has), and its result goes to a pointer, written only on success,
 *   but where it is said otherwise: ERANGE writes how much there is.
 * - Layouts are wasm32's: a pointer, a size and a length have 32 bits, numbers are
 *   little-endian, and each field has its natural alignment, as the _Static_asserts say. For
 *   programs with a 64-bit memory there would be another module, and not another shape of
 *   this one.
 * - Numbers that are not this file's own, as those of errnos and signals, are wasi-libc's
 *   and preview 1's. They are listed at the end of the file, and those are the ones meant.
 * - A host that provides this module provides every function of this file as an import. One
 *   that it cannot do returns ENOSYS and does nothing, and so does one that it has never
 *   heard of, as of a later header: such a program runs, and can do without. posix_has()
 *   tells before a call. But these are never ENOSYS, as a C library and a shell cannot do
 *   without them:
 *     all          posix_has()
 *     processes    pp_start_info(), pp_start_cwd(), pp_start_exe(), pp_chdir(), pp_getcwd(),
 *                  pp_spawn(), pp_wait(), pp_kill(), pp_sigaction(), pp_sigmask(),
 *                  pp_sigtake(), pp_limit()
 *     files        pf_open(), pf_stat(), pf_access()
 *     descriptors  pd_pipe(), pd_dup(), pd_dup2(), pd_getfd(), pd_setfd()
 *   Of terminals, threads, ipc and sockets a host may have nothing.
 * - Every function of a module like this one that the host does not have at all returns
 *   ENOSYS too:
 *   one whose name is posix_vN or posix_NAME_vN (NAME of a-z, 0-9 and _, N a number). A
 *   program can import one that it can do without, and ask first with
 *   posix_has("posix_NAME_vN"). It changes nothing else for the program. This goes for
 *   functions; what else a program imports there may keep it from starting.
 * - A result struct that may get more fields is passed with its size (sizeof(the struct)):
 *   the host writes the fields that it knows and that fit, makes the rest of the given
 *   size 0, and reports in `known` how many bytes it knows. Fields are only ever added at
 *   the end. So a field whose end is beyond `known` is 0 because the host does not have
 *   it. A size that cuts a field in two leaves that one undefined; with size 0 the struct
 *   may be NULL.
 * - A struct that the program fills in is passed with its size too. Bytes beyond those that
 *   the host knows must be 0, else EINVAL: the program asks for what this host cannot do.
 *   Those that a program of an older header does not have count as 0, which in a field that
 *   is added means what was done before it was there. A size below that of the struct in
 *   this first version is EINVAL, before any pointer is looked at (the errors' order, below).
 * - An element of an array has no size of its own and never changes it: struct pp_action,
 *   pd_pollfd, pi_sembuf, ps_iovec and ps_interface are what they are for ever, and a new
 *   op, say, uses the fields there are. So is what lies inside of something else or is
 *   found by a pointer alone: struct pi_perm, ps_cmsg and ph_robust, and the addresses of
 *   sockets.
 * - No struct has padding without a name. A field called `zero` is 0, also in a struct
 *   that the program fills in (else EINVAL), and stays that for ever: what is added later
 *   goes elsewhere. So fill the whole of a struct, as `= { ... }` does.
 * - A buffer for the host to fill is a pointer and its `room`, in bytes for a string, data
 *   or an address, and in elements for a list; with 0 the pointer may be NULL. `*len`
 *   (bytes) or `*count` (elements) gets how much there is. A string's `*len` counts its NUL.
 *   A string or a list that does not fit is ERANGE, with nothing written but `*len` or
 *   `*count`, which is how to ask for the size. The address of a socket is cut to `room`,
 *   and `*len` is still that of all of it; with a `room` of 0 that pointer may be NULL too.
 *   Of what is received and of an option's value `*len` is what was written, and the
 *   function says what becomes of the rest.
 * - Data that the program gives is `data` and its `len`, a list its elements and their
 *   `count`. In a call with an address beside those, the address's have `addr_` before
 *   them.
 * - A time to wait for is a uint64_t of ns, and one of two. A `timeout` is from now on, by
 *   the monotonic clock, and 0 does not wait. A `deadline` is a moment of the wall clock,
 *   in ns since 1970, where POSIX has it so: pi_mq_send(), pi_mq_receive() and
 *   pi_sem_wait(). One that is past does not wait either. POSIX_FOREVER for any of them is
 *   no end. A call whose time is over is ETIMEDOUT, but pd_poll(), which has 0 ready then.
 *   It is not looked at where there is nothing to wait for. A C library says EAGAIN
 *   instead where POSIX does, as for sigtimedwait(). A socket's PS_SO_RCVTIMEO and
 *   PS_SO_SNDTIMEO are options and neither of the two: they say themselves how they are.
 * - Errors are looked for in this order, and up to ENOTCAPABLE nothing was done yet:
 *   1. ENOSYS; and of pp_fork() ENOTSUP, for a program that it is not for.
 *   2. The size of a struct that the program fills in: EINVAL for one that is too short.
 *   3. The pointers, each of them, those in such a struct too. EFAULT for one that is NULL
 *      where that is not said to mean something, or that is to an object, a string or an
 *      array that is not all in the memory. A path's is when the memory ends before its NUL
 *      and before PP_LIMIT_PATH (PF_PATH_MAX) bytes of it. A buffer with a length is bad if
 *      any of that length is outside; with length 0 it may be NULL.
 *   4. Flags, mode bits, commands and other values that this file does not define, and what
 *      is not 0 and has to be: EINVAL. A value that is said not to be looked at is not one of
 *      them, and one for which the function names another error is the call's own.
 *   5. ENOTCAPABLE, of a host that confines the program (the files' section).
 *   6. The call's own, in no order: a descriptor that is not open, a path that is too long,
 *      no such file.
 *   There are these exceptions:
 *   - pi_msgctl() and pi_semctl() look at `command` first of all, as it says whether there is
 *     a struct.
 *   - Of what is too much, the host need not look at the rest: the strings of pp_spawn() and
 *     pp_exec() (E2BIG), and it does not at the buffers of a ps_msg (EMSGSIZE) and the
 *     operations of pi_semop() (E2BIG).
 *   - A name without its slash is EINVAL as the call's own error, and for pi_sem_unlink()
 *     ENOENT.
 * - Descriptors are WASI's: the same numbers, in one set. One that is not open is EBADF. A
 *   new one has the lowest number that is free, and is EMFILE when none is. Who else gets
 *   them is said in the descriptors' section.
 * - The number of a process or a thread is above 0 and below 2^30 - 1, so that PH_CLOCK()
 *   and the words of ph_robust() have a place for each. 2^30 - 1 (0x3fffffff) is nobody's,
 *   for a C library to have a use for. No thread has the number of a process, but the first
 *   one of each, whose number is the pid.
 * - What the program may do, also to other processes, is what its host lets it: EPERM,
 *   EACCES.
 *
 * Until v0 is declared final it may change, and a program is built with the header of its
 * host's version. Once it is, nothing is removed and no number, layout or meaning changes:
 * what is added goes at the end of an enum or a struct, or is a function of its own, and
 * posix_has() tells whether a host has it.
 */
/*
 * What this module asks of the host's preview 1. Preview 1 leaves these open or has them
 * otherwise, and they hold for a program that imports a function of this module, whichever,
 * also where another part of it makes the call. The sections do not repeat them.
 *
 * Paths. The first of these is for a program that imports a function of the processes' or the
 * files' section, the second for every one:
 * - With the descriptor of a directory preopened as "/", a path of a path_* call is from the
 *   host's root for this program and nothing else: "etc/x" is "/etc/x", whatever the working
 *   directory is and has, and the descriptor itself is the root (fd_readdir). So an absolute
 *   path less its leading "/", which is what wasi-libc passes, reaches the same file as the
 *   whole path does in this module. The host may not guess that a working directory was
 *   meant. (It may for a program that imports neither, as that one cannot know its own.) A
 *   program with a relative path applies the directory itself: wasi-libc's chdir() with
 *   pp_getcwd()'s, or PF_CWD in this module.
 * - The first preopened directory is at the lowest descriptor from 3 on that the program did
 *   not inherit open (pp_start_info() has it). Those below it are what they were in its
 *   parent. So that who looks for preopens from 3 on gets past them, fd_prestat_get succeeds
 *   for each, with a type that is not a directory's (1, where that is 0), and with the
 *   length of a name that fd_prestat_dir_name then gives: "fd:3" for 3, and so on, no two
 *   the same. An error from either, or one name twice, ends the search of some (wasi-libc's
 *   looks at the type and skips it, the one of zig's std at the names alone). After the
 *   preopened ones it is EBADF.
 *
 * Files:
 * - path_open and path_create_directory make a file with the permission bits 0666 and a
 *   directory with 0777, less the umask (pf_umask()).
 * - `dev` and `ino` of a filestat are pf_stat()'s.
 * - fd_write, fd_pwrite, fd_filestat_set_size and fd_allocate are held to PP_RLIMIT_FSIZE,
 *   with EFBIG and SIGXFSZ, as pp_setrlimit() says: for a limit that this program sets
 *   itself, on a host that has "setrlimit.self". The last two are EFBIG without a signal
 *   beyond what the file system can have, as pf_truncate(); fd_allocate may be ENOTSUP.
 * - fd_pwrite to a file with PF_APPEND writes at its end, whatever the offset.
 * - fd_close ends the process's record locks on the file (pf_lock()). So does fd_renumber,
 *   on two files: the one that was at its second descriptor, and the one that it moves,
 *   whose first descriptor it closes.
 *
 * Descriptors:
 * - One that path_open or sock_accept makes is close-on-exec. fd_renumber is as pd_dup2()
 *   and then a close of the first descriptor, but onto its own number, where nothing
 *   happens. The descriptors' section says what that means for a child.
 * - Each descriptor of this module works in preview 1's calls: fd_read, fd_write and
 *   fd_close where it has something to read, write and close, and poll_oneoff for pipes,
 *   sockets, terminals, message queues and pp_sigfd()'s. On one with PF_EXEC or PF_SEARCH
 *   reads and writes are EBADF.
 * - fd_fdstat_get and fd_fdstat_set_flags have the flags of the open file: PF_NONBLOCK and
 *   PF_APPEND are theirs, for all of its descriptors. What cannot seek has neither the right
 *   to seek nor to tell, by which wasi-libc's isatty() knows a terminal.
 *
 * Signals and terminals:
 * - path_open of a terminal may make it the controlling one, as pf_open() without PF_NOCTTY:
 *   "open.setctty", of which the terminals' section says when.
 * - A call that waits ends with EINTR for a caught signal, as this module's do: fd_read,
 *   fd_write, poll_oneoff, sock_accept and the others, as pp_sigaction() says.
 * - fd_write to a pipe that nobody reads is EPIPE, with SIGPIPE. To a socket fd_write and
 *   sock_send never raise that signal, whatever ps_sendto() does.
 * - Job control is for them too. In a background process group of the controlling terminal,
 *   a read gets SIGTTIN, and is EIO where that is ignored; a write gets SIGTTOU where the
 *   terminal has PT_TOSTOP, else it is done. In all else they are as pt_setattr() there: the
 *   terminals' section has the rule.
 *
 * Clocks: clock_time_get and clock_res_get take PH_CLOCK()'s numbers. poll_oneoff takes none
 * of them. The clock of the process's CPU time (__WASI_CLOCKID_PROCESS_CPUTIME_ID) is
 * pp_getrusage()'s `user` and `system` together, with what its running threads have spent
 * since it was last counted, and that of the thread's
 * (__WASI_CLOCKID_THREAD_CPUTIME_ID) ph_cputime() of the thread that asks.
 */
#ifndef POSIX_V0_H
#define POSIX_V0_H
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define POSIX_IMPORT(name) __attribute__((import_module("posix_v0"), import_name(name)))

/* A `timeout` or a `deadline` that never comes (above). */
#define POSIX_FOREVER (~0ull)

/*
 * Does the host have `name`? `has` gets 1 or 0. A name is
 * - a function's import name, as "spawn" or "thread_wait";
 * - a constant's name in this header, as "PP_SPAWN_SETUMASK": the host takes it, or gives
 *   it, where the header says so;
 * - a property, with a dot in its name, as "exec.isolated": what some hosts do and others
 *   do not. Each section begins with those that are about it;
 * - an import module's name, as "posix_v0" or "wasi_snapshot_preview1": the host gives a
 *   program functions of that module. This goes for every module that it has, this one,
 *   WASI's and any other of its own alike, but not for one whose functions would all be
 *   ENOSYS (above), nor for one without any, as "env" with a memory alone. "wasi", whose
 *   thread-spawn is wasi-threads', is 1 only where the host can start threads.
 *
 * 0 also for a name that the host has never heard of, so it may be one of a later header.
 * 1 is not a promise that a call succeeds, or that every terminal has the flag. The
 * answers do not change while the program runs. Fields of result structs are not asked for
 * in this way (`known` tells), nor limits (pp_limit()).
 */
POSIX_IMPORT("has") int32_t posix_has(const char *name, uint32_t *has);

/* =============================== processes ================================ */
/*
 * Properties: "exec.isolated" (no thread sees anything of an exec before it is done,
 * pp_exec()), "setrlimit.self" (every limit acts on this program too, pp_setrlimit()) and
 * "sigaction.fault" (the signals of a fault, as SIGSEGV, can be caught or ignored,
 * pp_sigaction()).
 *
 * - Signal numbers are those of wasi-libc's <signal.h> (SIGCHLD is 17; all of them are at
 *   the end of the file), not of preview 1's `signal` type (16). In a mask, bit n-1 is
 *   signal n.
 * - Paths in this section are the host's, as the process that looks them up would name them
 *   (pp_spawn(): the new one), not relative to a preopened directory. A host that confines
 *   the program refuses one that leads outside with ENOTCAPABLE, as the files' section says.
 *   WASI's are another matter (preview 1, above).
 * - The working directory is the process's, for all its threads, and one: the directory it
 *   was started in, until pp_chdir() or pp_fchdir() sets another. pp_getcwd() names it, a
 *   child or pp_exec()'s program starts in it, and their relative `cwd` is from it. It is
 *   also PF_CWD. The one that wasi-libc's chdir() sets is another, libc's own, which only
 *   libc's calls know: who has both sets both, at the start from pp_start_cwd().
 *
 * There is no fork() for a program as a compiler makes it: the host cannot copy a running
 * wasm program. pp_fork() is for one that was made for that. What it is used for is done
 * otherwise:
 * - fork() and exec: pp_spawn(). What the child would do between the two is in the struct:
 *   descriptors, directory, umask, ids, groups, signals, session.
 * - A copy that goes on in the same program (a shell's subshell, a server's worker):
 *   pp_spawn() of the program's own file (pp_start_exe()), which is told its part through
 *   arguments, the environment or a pipe; or a thread.
 * - A daemon: pp_spawn() with PP_SPAWN_SETSID of the program itself, and exit.
 *
 * What a C library builds from this section and WASI:
 * - getpid(), getppid(): pp_start_info() (the parent may have changed since: pp_getppid()).
 * - sigaction()'s old action, signal(): from what it set itself, and `sigignored` at the
 *   start. Its handlers it calls after an EINTR, or where it looks, for what pp_sigwait()
 *   or pp_sigtake() gives.
 * - sigwait(), sigwaitinfo(), sigtimedwait(), sigsuspend(), pause(): pp_sigwait(), of
 *   signals that are caught and not blocked. Of blocked ones pp_sigaccept().
 * - times(): pp_getrusage() twice and the monotonic clock.
 * - alarm(), setitimer(ITIMER_REAL): pp_alarm(). timer_create() with SIGEV_SIGNAL: its own
 *   list of timers, over pp_alarm(), or pp_timer_create().
 * - killpg(), wait(), waitpid(), nice(), getpgrp(), seteuid(), setreuid(), popen(),
 *   system(): the functions of this section with other arguments, in turn.
 * - getlogin(), getpwuid(), getgrnam(): $LOGNAME, the ids of this section and the host's
 *   files, as /etc/passwd. ctermid(): "/dev/tty", where the host has that.
 */

/* -------------------------------- the host -------------------------------- */

/*
 * The host's limits, which this module does not set: `value` gets one, UINT64_MAX where
 * there is none or the host cannot tell. EINVAL for a `which` that the host does not know.
 * Those of the process are pp_getrlimit()'s.
 */
enum {
	/* the longest path, in bytes with its NUL. A longer one is ENAMETOOLONG */
	PP_LIMIT_PATH = 0,
	/*
	 * what the strings of pp_spawn() or pp_exec() may take together, in bytes with their
	 * NULs; pointers, actions and groups take of it too. More is E2BIG
	 */
	PP_LIMIT_ARGS = 1,
	PP_LIMIT_GROUPS = 2, /* supplementary groups */
	/*
	 * the lowest and the highest real-time signal, those that are queued (pp_sigqueue()).
	 * From 32 up to the lowest are none (pp_sigaction()), and no signal has a number above
	 * the highest. A host without real-time signals answers 0 for both, and then no signal
	 * has a number above 31
	 */
	PP_LIMIT_SIGRTMIN = 3,
	PP_LIMIT_SIGRTMAX = 4,
	PP_LIMIT_SIGQUEUE = 5,   /* how many real-time signals that came are kept until taken */
	PP_LIMIT_TIMERS = 6,     /* how many timers a process may have (pp_timer_create()) */
	PP_LIMIT_PROCESSES = 7,  /* how many processes there may be */
	PP_LIMIT_PROCESSORS = 8, /* how many processors there are */
	PP_LIMIT_MEMORY = 9,     /* how many bytes of memory */
};
POSIX_IMPORT("limit") int32_t pp_limit(uint32_t which, uint64_t *value);

/*
 * The system that it runs on, as uname(): `machine` is the name of the hardware's
 * architecture that the host reports. Each ends with a NUL, cut to fit; what follows that
 * is 0.
 */
struct pp_utsname {
	char sysname[256], nodename[256], release[256], version[256], machine[256];
};
_Static_assert(sizeof(struct pp_utsname) == 1280, "layout");
_Static_assert(__builtin_offsetof(struct pp_utsname, machine) == 1024, "layout");
POSIX_IMPORT("uname") int32_t pp_uname(struct pp_utsname *, uint32_t size, uint32_t *known);

/* -------------------------- who and where it is --------------------------- */

/* Who the program was at its start. */
struct pp_start_info {
	uint32_t pid, ppid, uid, euid, gid, egid;
	/*
	 * The signals it inherited blocked (they still are: pp_sigmask()), and ignored
	 * (pp_sigaction()).
	 */
	uint64_t sigmask, sigignored;
	/*
	 * The descriptor of its first preopened directory, or -1. Where that is, and what
	 * those below it are, is said above, of preview 1.
	 */
	int32_t preopen;
	uint32_t zero;
};
_Static_assert(sizeof(struct pp_start_info) == 48, "layout");
_Static_assert(__builtin_offsetof(struct pp_start_info, sigmask) == 24, "layout");
_Static_assert(__builtin_offsetof(struct pp_start_info, preopen) == 40, "layout");
_Static_assert(__builtin_offsetof(struct pp_start_info, zero) == 44, "layout");
POSIX_IMPORT("start_info")
int32_t pp_start_info(struct pp_start_info *, uint32_t size, uint32_t *known);
/*
 * Its working directory then, and the file that it was started from (the wasm module, not
 * what runs it): absolute paths, "" if unknown. The file's is the name it was started by,
 * so perhaps a symbolic link's, and is not looked up again if the file moves. ERANGE if
 * `room` is too small. argv[0] is another thing: what the parent chose to pass (struct
 * pp_spawn).
 */
POSIX_IMPORT("start_cwd") int32_t pp_start_cwd(char *buf, uint32_t room, uint32_t *len);
POSIX_IMPORT("start_exe") int32_t pp_start_exe(char *buf, uint32_t room, uint32_t *len);
/* getppid(): the parent now, 1 for an orphan. pp_start_info()'s was the one at the start. */
POSIX_IMPORT("getppid") int32_t pp_getppid(int32_t *pid);

/*
 * chdir(), fchdir() and getcwd(): the working directory (above) now. A relative `path` is
 * from the one before. pp_getcwd() is as pp_start_cwd(), with ENOENT for a directory that
 * has no path any more, as it was removed.
 */
POSIX_IMPORT("chdir") int32_t pp_chdir(const char *path);
POSIX_IMPORT("fchdir") int32_t pp_fchdir(int32_t fd);
POSIX_IMPORT("getcwd") int32_t pp_getcwd(char *buf, uint32_t room, uint32_t *len);

/* Its real, effective and saved user and group ids now: getuid() and the like. */
struct pp_ids {
	uint32_t uid, euid, suid, gid, egid, sgid;
};
_Static_assert(sizeof(struct pp_ids) == 24, "layout");
_Static_assert(__builtin_offsetof(struct pp_ids, gid) == 12, "layout");
POSIX_IMPORT("getids") int32_t pp_getids(struct pp_ids *, uint32_t size, uint32_t *known);
/*
 * Sets them, for the whole process with all its threads, or none: EPERM for what the host
 * does not let it. setuid and setgid are POSIX's: all three ids for a program with the
 * privilege, else the effective one alone. setresuid and setresgid set each, without
 * privilege only to one of the three that it has now; PP_KEEP leaves one as it is, and is
 * EINVAL for the first two. seteuid(e) is setresuid(PP_KEEP, e, PP_KEEP), and setreuid()
 * follows from these and pp_getids(). To drop privileges, first the groups, then the gid,
 * then the uid.
 */
#define PP_KEEP 0xffffffffu
POSIX_IMPORT("setuid") int32_t pp_setuid(uint32_t uid);
POSIX_IMPORT("setgid") int32_t pp_setgid(uint32_t gid);
POSIX_IMPORT("setresuid") int32_t pp_setresuid(uint32_t real, uint32_t effective, uint32_t saved);
POSIX_IMPORT("setresgid") int32_t pp_setresgid(uint32_t real, uint32_t effective, uint32_t saved);
/*
 * getgroups(): its supplementary groups now, in no order; whether its gid is one of them is
 * the host's. ERANGE if there are more than `room`.
 */
POSIX_IMPORT("getgroups") int32_t pp_getgroups(uint32_t *groups, uint32_t room, uint32_t *count);
/*
 * Sets them, by the rules of the ids above. EINVAL for more than the host has room for
 * (PP_LIMIT_GROUPS).
 */
POSIX_IMPORT("setgroups") int32_t pp_setgroups(const uint32_t *groups, uint32_t count);

/*
 * Sessions and process groups, as setsid(), setpgid(), getpgid() and getsid(), the first two
 * of this program or its children: a `pid` of 0 is this program, and a `pgid` of 0 is the
 * process's own pid. EPERM for a new session when this program leads a process group; EACCES
 * for the group of a child, which runs its program once pp_spawn() returned: use
 * PP_SPAWN_SETPGROUP. pp_getpgid() and pp_getsid() tell of any process, also in another
 * session.
 */
POSIX_IMPORT("setsid") int32_t pp_setsid(int32_t *sid);
POSIX_IMPORT("setpgid") int32_t pp_setpgid(int32_t pid, int32_t pgid);
POSIX_IMPORT("getpgid") int32_t pp_getpgid(int32_t pid, int32_t *pgid);
POSIX_IMPORT("getsid") int32_t pp_getsid(int32_t pid, int32_t *sid);

/* -------------------------- spawn, exec and fork -------------------------- */

/*
 * What pp_spawn() starts, and pp_exec() runs in this program's place: `path`, `argv` and
 * `envp`, and what is done before.
 *
 * In this order, the new process gets its session or process group, its policy and
 * priority, and its signals, sets its umask, changes to `cwd`, does the actions, takes its
 * terminal, then its groups, gid and uid, and runs `path`. So a relative `cwd` is from this
 * program's working directory, and a relative `path` or action's path from the new
 * process's `cwd`. Its limits and nice value are this program's (pp_setrlimit(),
 * pp_setpriority()), and without a flag for them its policy and priority too.
 *
 * It has those of this program's descriptors that are not close-on-exec, and what the
 * actions put there. What this program opened itself is close-on-exec, at 0, 1 and 2 as
 * elsewhere: the descriptors' section has the rule. To pass one on use PP_DUP2, onto the
 * same number to keep that.
 *
 * To run what is open at a descriptor, as fexecve() does, `path` is "/proc/self/fd/" and its
 * number. A PF_EXEC descriptor will do. S_ISUID and S_ISGID of the file change no id, unless
 * a host does that: it may.
 *
 * The `flags`:
 */
enum {
	/* a `path` without a slash is looked up in this program's $PATH, as it started */
	PP_SPAWN_SEARCH = 1,
	PP_SPAWN_SETSID = 2,     /* a session of its own */
	PP_SPAWN_SETPGROUP = 4,  /* the process group `pgroup`; 0: one of its own */
	PP_SPAWN_SETUID = 8,     /* `uid` */
	PP_SPAWN_SETGID = 16,    /* `gid` */
	PP_SPAWN_SETGROUPS = 32, /* `groups` */
	/*
	 * As PP_SPAWN_SEARCH, but in the $PATH of the new process's environment, as an execvp()
	 * there would. With both flags, this one counts.
	 */
	PP_SPAWN_SEARCH_ENV = 64,
	PP_SPAWN_SETUMASK = 128, /* `umask` */
	/*
	 * The terminal `tty` becomes the controlling one of the new session, and the new
	 * process's group its foreground one. EINVAL without PP_SPAWN_SETSID; ENOTTY for no
	 * terminal, EPERM for one that is another session's, or if an action's PP_OPEN gave the
	 * session another (PF_NOCTTY).
	 */
	PP_SPAWN_SETCTTY = 256,
	/*
	 * The new process's group becomes the foreground one of `tty`, its controlling
	 * terminal (ENOTTY for another), before the program runs, as a shell's job needs it:
	 * usually with PP_SPAWN_SETPGROUP. This program may be in the background: no signal
	 * comes of it. If the spawn fails, the group that was there is back.
	 */
	PP_SPAWN_FOREGROUND = 512,
	/*
	 * `policy` and `priority`, as pp_setscheduler() would by the new process: EINVAL for a
	 * pair that it does not take, EPERM without the privilege.
	 */
	PP_SPAWN_SETSCHEDULER = 1024,
	/*
	 * `priority` alone, for the policy that it has; beside the other flag it adds nothing
	 */
	PP_SPAWN_SETSCHEDPARAM = 2048,
};
/*
 * The two that search, where there is no $PATH, look in the host's default path (as
 * confstr(_CS_PATH) has it). With either, also for a `path` with a slash, a file that may be
 * executed but is no program that the host knows (ENOEXEC without them) is a script: the
 * host's shell runs it, with the file's path and then argv[1] and up as its arguments.
 */
enum {
	/*
	 * An `fd` greater than INT32_MAX (a negative one), or PP_DUP2's `arg`, can be no
	 * descriptor: EBADF for each of them, PP_CLOSE too, and nothing was done.
	 */
	PP_DUP2 = 1,  /* descriptor `arg` at `fd`; EBADF if `arg` is not open */
	PP_CLOSE = 2, /* closes `fd`; one that is not open, however high, is no error */
	/*
	 * `path` at `fd`, with the flags `arg`, and `mode` (permission bits, 0777, less the
	 * umask) for a new file. The flags are pf_open()'s, PF_READ and on, by its rules;
	 * PF_NOCTTY is about a new session ("open.setctty"). After one with PF_NONBLOCK,
	 * PP_BLOCKING leaves only the opening so.
	 */
	PP_OPEN = 3,
	/*
	 * Clears non-blocking mode of `fd`, as a new program expects it. The mode is the open
	 * file's: this program's descriptors of it change too, unless the call fails. EBADF if
	 * it is not open.
	 */
	PP_BLOCKING = 4,
	/* the working directory is `path`, for the actions after it and for the program */
	PP_CHDIR = 5,
	/*
	 * ... the directory that is open at `fd`: EBADF if it is not open, ENOTDIR for no
	 * directory
	 */
	PP_FCHDIR = 6,
};
struct pp_action {
	/* those that the op does not name are not looked at, `path` too */
	uint32_t op, fd, arg, mode;
	const char *path;
};
_Static_assert(sizeof(struct pp_action) == 20, "layout");
_Static_assert(__builtin_offsetof(struct pp_action, path) == 16, "layout");
struct pp_spawn {
	const char *path;
	/*
	 * Each ends with NULL; envp NULL: this program's environment as it started. The new
	 * program sees argv as it is, argv[0] too, which need not be the file's name (a login
	 * shell's is "-sh"): a wasm program that imports this module does, however it was
	 * started, and has pp_start_exe() for its file. One that does not import it cannot ask,
	 * and a host may give it the file's path as its argv[0] if that is the path's last part
	 * alone, as a shell passes it for a program that it found through $PATH.
	 */
	const char *const *argv, *const *envp;
	const char *cwd;                 /* NULL: this program's */
	const struct pp_action *actions; /* done in order; NULL if there are none */
	uint32_t n_actions, flags, pgroup;
	/*
	 * The signals blocked in it, whatever this program blocks, and those set to their
	 * default there though ignored in this one. Others that this program ignores stay
	 * ignored, and those it catches get their default.
	 */
	uint64_t sigmask, sigdefault;
	/*
	 * Read only with their flags. Nothing is implied: a uid alone leaves it this program's
	 * gid and groups. One that the host refuses fails the spawn.
	 */
	uint32_t uid, gid;
	const uint32_t *groups; /* with n_groups 0: no supplementary groups */
	uint32_t n_groups;
	uint32_t umask; /* permission bits (0777) */
	/*
	 * PP_SPAWN_SETCTTY, PP_SPAWN_FOREGROUND: a descriptor as the actions left it, in the new
	 * process, whether the program that runs there gets it or not; EBADF if it is not open.
	 */
	uint32_t tty;
	/*
	 * PP_SPAWN_SETSCHEDULER, PP_SPAWN_SETSCHEDPARAM: a PP_SCHED_* and what goes with it
	 * (pp_getscheduler())
	 */
	uint32_t policy;
	int32_t priority;
};
_Static_assert(sizeof(struct pp_spawn) == 80, "layout");
_Static_assert(__builtin_offsetof(struct pp_spawn, sigmask) == 32, "layout");
_Static_assert(__builtin_offsetof(struct pp_spawn, uid) == 48, "layout");
_Static_assert(__builtin_offsetof(struct pp_spawn, umask) == 64, "layout");
_Static_assert(__builtin_offsetof(struct pp_spawn, tty) == 68, "layout");
_Static_assert(__builtin_offsetof(struct pp_spawn, policy) == 72, "layout");
/*
 * A new process, as posix_spawn() starts one: its pid, or why it could not start, a program
 * that is not there or may not run included (ENOENT, EACCES), and then there is no process.
 *
 * E2BIG: the strings and actions are more than the host takes (PP_LIMIT_ARGS). It may stop
 * there, without a look at the strings after that.
 */
POSIX_IMPORT("spawn") int32_t pp_spawn(const struct pp_spawn *, uint32_t size, int32_t *pid);

/*
 * Runs a program in this one's place, as execve(), described as for pp_spawn(): what the
 * new process gets there, this one gets, in the same order. It returns only when that
 * failed, with why (ENOENT, EACCES, E2BIG ...), and then nothing of this process has
 * changed; what PP_OPEN did to a file stays. So PP_SPAWN_SETSID, PP_SPAWN_SETPGROUP,
 * PP_SPAWN_SETCTTY and PP_SPAWN_FOREGROUND, which others see at once, are EINVAL: call
 * pp_setsid() or pp_setpgid(), and pt_setctty() or pt_setpgrp(), first.
 *
 * The new program is the same process: its pid, parent, children, process group, session,
 * user and groups (but those set with the flags), and its exit status is what the parent
 * gets. A pp_alarm() goes on. It has the descriptors that a child would have. A caught
 * signal that was not taken yet is lost. All this program's threads end, whichever calls
 * this. Until then or until the call fails they run on, and a host may let them see `cwd`,
 * the umask and the actions' work meanwhile, unless it has "exec.isolated". Nothing else
 * runs in this program first: flush stdio's buffers before.
 */
POSIX_IMPORT("exec") int32_t pp_exec(const struct pp_spawn *, uint32_t size);

/*
 * fork(): a child that is a copy of this process, and goes on from this same call. It gets
 * 0 in `pid`, and the parent the child's number.
 *
 * Nobody can copy the stack of a running wasm program but itself, so this is for one that
 * was given Binaryen's Asyncify, `wasm-opt --asyncify
 * --pass-arg=asyncify-imports@posix_v0.fork`, and exports `asyncify_start_unwind`,
 * `asyncify_stop_unwind`, `asyncify_start_rewind`, `asyncify_stop_rewind` and
 * `asyncify_get_state`, as well as every global that it sets, `__stack_pointer` for one
 * (`-Wl,--export=__stack_pointer,--export=__tls_base`). posix_has("fork") is 1 for such a
 * program and where the host can enter it again, and 0 for any other, which is told ENOTSUP,
 * whatever the arguments are. The other posix_v0 functions are as they are
 * without: pp_spawn() starts a program from any, and costs less.
 *
 * `stack` is where the stack is put meanwhile: `room` bytes of the program's, 16 or more and
 * aligned to 4, that nothing else uses before the call has returned in both. Too few are a
 * trap, as Asyncify has it, so give it many. The host reads and writes them, and what the
 * stack did not need of them may be 0 in the child: the low end of the stack's own memory
 * that it has not grown into is a good place, and costs the least.
 *
 * What a child has is a copy of the memory, of the globals, and of all that POSIX says:
 * descriptors but those with PD_FD_CLOFORK, semaphores that were opened by name
 * (pi_sem_open()), by the same numbers, the directory, the mask, ids, limits, group,
 * session, and what is made of signals. What it has not: the parent's other threads, its
 * timers and pp_alarm(), its record locks, signals that came for the parent, and what it did
 * to its own table of functions, which is as the program starts with. It is one thread, the
 * first, whichever called: pp_start_info() has its number.
 *
 * EINVAL for flags or a `stack` that cannot be, EAGAIN beyond PP_LIMIT_PROCESSES, ENOTSUP
 * also from under a frame that is not the program's, such as a host's callback.
 *
 * PP_FORK_SHARED is vfork(): the child has the parent's own memory and stack, and the
 * parent's thread waits until the child has called pp_exec() or ended. Then it finds its
 * stack as it was, and the rest of its memory as the child left it. The child may do what it
 * would before pp_exec(), and return from the function that called as little as after
 * vfork(). It cannot start threads. What ends such a child while it computes ends it at its
 * next call. A host may make a copy all the same, and then nobody waits.
 */
enum { PP_FORK_SHARED = 1 };
POSIX_IMPORT("fork") int32_t pp_fork(uint32_t flags, void *stack, uint32_t room, int32_t *pid);

/* ---------------------------------- wait ---------------------------------- */

/*
 * Waits for what `flags` ask of the children that `kind` and `id` name, tells it once, and
 * forgets a child that ended: waitid(). ECHILD when there is no such child, EINTR for a
 * signal (pp_sigaction()). EINVAL for `flags` without any of PP_WAIT_EXITED, PP_WAIT_STOPPED
 * and PP_WAIT_CONTINUED, and for an `id` that the kind does not take. A SIGCHLD that came
 * for the child stays to be taken.
 *
 * waitpid(pid) is this with PP_WAIT_EXITED always: a `pid` above 0 is PP_P_PID, -1
 * PP_P_ALL, 0 PP_P_PGID with 0, and one below -1 PP_P_PGID with -pid.
 */
enum {
	PP_P_ALL = 0,  /* any child; `id` is not looked at */
	PP_P_PID = 1,  /* the child `id`, above 0 */
	PP_P_PGID = 2, /* any in the process group `id`; 0: this process's */
};
enum {
	/* does not wait: `pid` in the status is 0 when there is nothing to tell */
	PP_WAIT_NOHANG = 1,
	PP_WAIT_STOPPED = 2,   /* a child that was stopped */
	PP_WAIT_CONTINUED = 4, /* one that goes on after that */
	PP_WAIT_EXITED = 8,    /* one that ended, by itself or by a signal */
	PP_WAIT_NOWAIT = 16,   /* it stays as it is, to be waited for again */
};
enum { PP_EXITED = 1, PP_KILLED = 2, PP_STOPPED = 3, PP_CONTINUED = 4 };
enum { PP_COREDUMP = 1 };
struct pp_status {
	int32_t pid;    /* 0: all of this is 0 */
	/*
	 * PP_EXITED ... One that is not in this file comes only to who asks for it, with a
	 * flag that is not here either
	 */
	uint32_t state;
	/* PP_EXITED: the exit code (0 to 255); PP_KILLED, PP_STOPPED: the signal; else 0 */
	uint32_t value;
	/*
	 * PP_KILLED: PP_COREDUMP if it left a core dump; others may be set later
	 */
	uint32_t detail;
	/*
	 * The CPU time (ns) that it and the children it waited for took so far, in the program
	 * and in the system for it. A host may leave out what a wasm program computed
	 * (pp_getrusage()).
	 */
	uint64_t user, system;
};
_Static_assert(sizeof(struct pp_status) == 32, "layout");
_Static_assert(__builtin_offsetof(struct pp_status, detail) == 12, "layout");
_Static_assert(__builtin_offsetof(struct pp_status, user) == 16, "layout");
POSIX_IMPORT("wait")
int32_t pp_wait(uint32_t kind, int32_t id, uint32_t flags, struct pp_status *, uint32_t size,
	uint32_t *known);

/* -------------------------------- signals --------------------------------- */

/*
 * sigaction(), but for handlers, which cannot run in the middle of the program: what a signal
 * does. PP_SIG_DFL is SIG_DFL, the default that the table at the end of the file has for each
 * signal, and PP_SIG_IGN is SIG_IGN. PP_SIG_CATCH is in the place of a handler: the signal is
 * noted until pp_sigtake() takes it. It also ends one call that would wait with EINTR, the
 * one that waits or the next, WASI's calls too. Later calls wait again, so look for signals
 * after an EINTR. In a program with threads, count on this for calls of the first one
 * alone: a host may end no others.
 *
 * With SIGCHLD ignored, children that end are forgotten by themselves: a pp_wait() waits
 * until there are none left, and is ECHILD.
 *
 * EINVAL for what cannot be: SIGKILL and SIGSTOP always keep their default, and a host may
 * have others that do, those of a fault, as SIGSEGV, and SIGSYS ("sigaction.fault"). So it
 * is on every host for the numbers from 32 to below PP_LIMIT_SIGRTMIN, which C libraries
 * keep for themselves: they are no signals of a program's, and have no effect in a mask. Do
 * not send them, or have them sent: a host may let pp_kill(), pp_sigqueue(), ph_kill(),
 * pp_timer_create() and pi_mq_notify() do so, or have EINVAL for them, and they may end the
 * process that gets one. A number is a signal's from 1 to 31 and from PP_LIMIT_SIGRTMIN to
 * PP_LIMIT_SIGRTMAX, and one above those is EINVAL for these five.
 *
 * `flags` are SIGCHLD's, whatever is made of it: 0, or any of the two. They take the place
 * of those before, so a call without them ends both. EINVAL for one with another signal.
 * pp_exec()'s program starts with none.
 */
enum { PP_SIG_DFL = 0, PP_SIG_IGN = 1, PP_SIG_CATCH = 2 };
enum {
	PP_SA_NOCLDSTOP = 1, /* none comes for a child that stops or goes on */
	/*
	 * nothing is left of a child that ends: pp_wait() finds none and waits for all, as with
	 * SIGCHLD ignored
	 */
	PP_SA_NOCLDWAIT = 2,
};
#define PP_SIGBIT(n) (1ull << ((n) - 1))
#define PP_SIG_ALL (~0ull)
POSIX_IMPORT("sigaction") int32_t pp_sigaction(uint32_t signal, uint32_t how, uint32_t flags);
/*
 * Which signals are held back from this thread, as pthread_sigmask(): `old` gets its mask
 * before. A blocked signal does nothing, not its default either, and is not noted, until it
 * is unblocked in a thread. It waits also if it is ignored, by PP_SIG_IGN or by its default,
 * and is dropped if it still is once it is unblocked, or when pp_sigaction() makes that of it
 * meanwhile, again or anew. A program starts with those blocked that it inherited, and
 * a thread with its creator's. SIGKILL and SIGSTOP are never blocked, without an error.
 */
enum { PP_SIG_BLOCK = 0, PP_SIG_UNBLOCK = 1, PP_SIG_SETMASK = 2 };
POSIX_IMPORT("sigmask") int32_t pp_sigmask(uint32_t how, uint64_t set, uint64_t *old);
/*
 * The signals that came and that this thread holds back, for the process or for the thread
 * itself: sigpending().
 */
POSIX_IMPORT("sigpending") int32_t pp_sigpending(uint64_t *set);

/*
 * kill(): sends a signal (0: none, only checks) to a process, or to a group: 0 this
 * process's, less than -1 the group -pid, with EPERM if it may send one to none of them. -1
 * is every process that it may send one to but this one itself: ESRCH if there is no other,
 * but 0 if there are and it may to none, where POSIX has EPERM. A process that has
 * ended and was not waited for is still one: 0, and nothing comes of it. EINVAL for a number
 * that is no signal's (pp_sigaction()).
 */
POSIX_IMPORT("kill") int32_t pp_kill(int32_t pid, uint32_t signal);
/*
 * Sends a signal (0: none, only checks) and a number with it to one process, as sigqueue():
 * EINVAL for a `pid` that is not greater than 0 and for a number that is no signal's, EAGAIN
 * when too many wait there. Those from PP_LIMIT_SIGRTMIN to PP_LIMIT_SIGRTMAX are queued:
 * each one sent arrives, in its order. Of another signal, one that comes while the same is
 * not taken yet may be dropped with its number.
 */
POSIX_IMPORT("sigqueue") int32_t pp_sigqueue(int32_t pid, uint32_t signal, int32_t value);

/*
 * Takes the caught signals in `mask` (PP_SIGBIT()s, or PP_SIG_ALL): `taken` gets them (0:
 * none came); the others stay.
 */
POSIX_IMPORT("sigtake") int32_t pp_sigtake(uint64_t mask, uint64_t *taken);

/* What is known of a signal, to pp_sigwait() and pp_sigaccept(). Where it is from: */
enum {
	/*
	 * The system, or not known: a terminal's signals, SIGXFSZ and SIGXCPU for a limit,
	 * SIGPIPE for a write that nobody can read. A host whose kernel tells those of the last
	 * kinds as the program's own kill() gives this all the same.
	 */
	PP_SI_OTHER = 0,
	PP_SI_USER = 1,  /* pp_kill() */
	PP_SI_QUEUE = 2, /* pp_sigqueue(): `value` */
	PP_SI_TIMER = 3, /* pp_alarm(), or a timer (pp_timer_create()): `value` */
	/*
	 * a child ended, stopped or goes on: pp_wait(), until there are no more, as one SIGCHLD
	 * may stand for several
	 */
	PP_SI_CHILD = 4,
	PP_SI_MESGQ = 5, /* a message queue has a message (pi_mq_notify()): `value` */
};
struct pp_siginfo {
	uint32_t signal;
	uint32_t code; /* PP_SI_USER ...; take one that is not in this file as PP_SI_OTHER */
	/*
	 * PP_SI_USER, PP_SI_QUEUE: who sent it, PP_SI_MESGQ: who sent the message, PP_SI_CHILD:
	 * the child; 0: not known, and with the other codes
	 */
	int32_t pid;
	uint32_t uid;  /* ... and its real user id; 0 with a pid of 0 */
	int32_t value; /* PP_SI_QUEUE, PP_SI_MESGQ and a timer's PP_SI_TIMER, else 0 */
	/* PP_SI_CHILD: PP_EXITED, PP_KILLED, PP_STOPPED or PP_CONTINUED, else 0 */
	uint32_t state;
	uint32_t status; /* ... and the exit code or the signal */
	/* PP_SI_TIMER: pp_timer_create()'s number; -1 for pp_alarm(), and with the other codes */
	int32_t timer;
	uint32_t overrun; /* ... and how often it went off since, unheard, else 0 */
};
_Static_assert(sizeof(struct pp_siginfo) == 36, "layout");
_Static_assert(__builtin_offsetof(struct pp_siginfo, value) == 16, "layout");
_Static_assert(__builtin_offsetof(struct pp_siginfo, state) == 20, "layout");
_Static_assert(__builtin_offsetof(struct pp_siginfo, timer) == 28, "layout");
/*
 * Takes one caught signal in `mask` with what is known of it: the lowest number first, of
 * one number the oldest. If none came by the `timeout` it is ETIMEDOUT. EINTR for a caught
 * signal outside of `mask`, by the rule at pp_sigaction().
 *
 * If a real-time signal came more than once, the others stay for the next call, where
 * pp_sigtake() takes all of them at once. So a program that needs no details is better off
 * with pp_sigtake(). This call is also for waiting for some signals while others stay, for
 * which pp_sigfd() is no use: it would be readable all the time.
 *
 * The host keeps as many real-time signals as PP_LIMIT_SIGQUEUE says; one of a number that
 * is there already is lost beyond that. Other signals are kept once each, with the first
 * one's details. In a thread that is not the first a host may look for them only now and
 * then, every 20 ms, say.
 */
POSIX_IMPORT("sigwait")
int32_t pp_sigwait(uint64_t mask, uint64_t timeout, struct pp_siginfo *, uint32_t size,
	uint32_t *known);
/*
 * Takes one signal of `mask` whatever is made of it, caught or not, that is held back by
 * this thread or noted: sigtimedwait(), for which POSIX wants the mask blocked, and EAGAIN
 * for ETIMEDOUT. In all else pp_sigwait(). A program that asks for one that it does not
 * block and that has its default is ended by it.
 */
POSIX_IMPORT("sigaccept")
int32_t pp_sigaccept(uint64_t mask, uint64_t timeout, struct pp_siginfo *, uint32_t size,
	uint32_t *known);

/*
 * A new descriptor that is readable while any caught signal is not taken, for poll_oneoff in
 * any thread. Only taking them all (pp_sigtake(), pp_sigwait()) makes it unreadable: do not
 * read or write it. Close it as any other.
 */
POSIX_IMPORT("sigfd") int32_t pp_sigfd(int32_t *fd);
/*
 * A word of the program's for this thread, or NULL for none: it is set to 1 whenever a
 * caught signal is noted that this thread is to hear of, the one whose waiting call ends
 * with EINTR for it, and at once if one was noted before. So a program can look for signals
 * without a call, as often as it likes. It is never set to 0 but by the program, and that
 * before pp_sigtake(), or one that comes in between is missed. EINVAL for one that is not
 * aligned. It has to stay there until the thread ends, or another is given; a copy of the
 * process has it too, and pp_exec()'s program none.
 */
POSIX_IMPORT("sigword") int32_t pp_sigword(uint32_t *word);

/* --------------------------- alarms and clocks ---------------------------- */

/*
 * SIGALRM to this process in `ns`, then every `interval` ns (0: once), in place of the alarm
 * there was; with `ns` 0 there is none any more. PP_ALARM_KEEP leaves it as it is. `old`
 * gets what was left of the one before (0: there was none), and its interval. The time is
 * real time. It may be rounded up. A child has none, pp_exec()'s program this one. Not
 * caught or ignored, SIGALRM ends the program.
 */
#define PP_ALARM_KEEP (~0ull)
POSIX_IMPORT("alarm") int32_t pp_alarm(uint64_t ns, uint64_t interval, uint64_t old[2]);

/*
 * timer_create() and what goes with it: a timer of this process, which sends it `signal`
 * with `value` (PP_SI_TIMER), or with a signal of 0 nothing at all, only to be looked at.
 * EAGAIN beyond PP_LIMIT_TIMERS of them, EINVAL for a `signal` that is none. Neither a child
 * nor pp_exec()'s program has them. A signal that one sent and nobody took before it was
 * deleted may be dropped by a host, or stay, with -1 as its `timer`.
 *
 * `clock` is WASI's number: 0 the wall clock, 1 the monotonic one, 2 the process's CPU time
 * and 3 the calling thread's, or PH_CLOCK() of a thread; else EINVAL. CPU time may go on
 * only as the program's calls tell the host of it.
 *
 * One signal of a timer's waits at a time. Until it is taken, each more time that the timer
 * goes off is counted instead: pp_timer_getoverrun(), of the last signal that was taken.
 *
 * What the other functions take as `timer` is this one's result: EINVAL for none.
 */
enum { PP_TIMER_ABSTIME = 1 };
POSIX_IMPORT("timer_create")
int32_t pp_timer_create(uint32_t clock, uint32_t signal, int32_t value, int32_t *timer);
POSIX_IMPORT("timer_delete") int32_t pp_timer_delete(int32_t timer);
/*
 * timer_settime(): it goes off in `ns`, or with PP_TIMER_ABSTIME when its clock says so, then every
 * `interval`; with `ns` 0 not any more. `old` gets what was left and the interval, 0 and 0
 * if it was not going; it may be NULL. ESRCH for a timer by the clock of a thread that has
 * ended (PH_CLOCK()), also to turn it off: it goes off no more, pp_timer_gettime() has 0 and
 * 0, and pp_timer_delete() takes it away. timer_gettime(): what is left and the interval, in
 * the same way.
 */
POSIX_IMPORT("timer_settime")
int32_t pp_timer_settime(int32_t timer, uint32_t flags, uint64_t ns, uint64_t interval,
	uint64_t old[2]);
POSIX_IMPORT("timer_gettime") int32_t pp_timer_gettime(int32_t timer, uint64_t left[2]);
POSIX_IMPORT("timer_getoverrun") int32_t pp_timer_getoverrun(int32_t timer, uint32_t *count);

/*
 * clock_settime(): sets a clock to `ns` since its beginning: 0, the wall clock, and EINVAL
 * for any other. It is one for every program of the host's, and what waits for a moment of
 * it waits for the new one. EPERM without the privilege.
 */
POSIX_IMPORT("clock_settime") int32_t pp_clock_settime(uint32_t clock, uint64_t ns);

/* -------------------- processor time, limits, priority -------------------- */

/*
 * getrusage(): CPU time (ns) so far, of this process with all its threads, or of its
 * children that ended and were waited for, with theirs. `user` is the program's computation
 * and `system` the work of its calls, and both together are what the clock of the process's
 * CPU time says (preview 1, above). Of a
 * child that is a wasm program a host may know the calls' work alone, all of it.
 */
enum { PP_RUSAGE_SELF = 0, PP_RUSAGE_CHILDREN = 1 };
struct pp_rusage {
	uint64_t user, system;
};
_Static_assert(sizeof(struct pp_rusage) == 16, "layout");
_Static_assert(__builtin_offsetof(struct pp_rusage, system) == 8, "layout");
POSIX_IMPORT("getrusage")
int32_t pp_getrusage(uint32_t who, struct pp_rusage *, uint32_t size, uint32_t *known);
/*
 * The processor time of a process in ns, a `pid` of 0 for this one: what
 * clock_getcpuclockid()'s clock says. ESRCH without that one.
 */
POSIX_IMPORT("cputime") int32_t pp_cputime(int32_t pid, uint64_t *ns);

/*
 * getrlimit() and setrlimit(), the limits of the process: `soft` is the one that acts,
 * `hard` how far soft may be raised. EINVAL for a soft one above the hard one, EPERM to
 * raise the hard one without the privilege. Children and pp_exec()'s program have them too.
 *
 * A host may be unable to hold this program itself to a limit, as what runs it has needs of
 * its own: then the limit is what pp_getrlimit() tells, and acts on children and pp_exec()'s
 * program only ("setrlimit.self"). For the same reason a child that is a wasm program may
 * not start with too low a PP_RLIMIT_NOFILE (exit status 126), and an exec that failed late,
 * for what is in the file, may leave this program itself held to the hard limits.
 *
 * PP_RLIMIT_FSIZE holds for each call that writes or that makes a file longer: pf_truncate()
 * and preview 1's (above). A write that starts below the limit ends there, and is short; one
 * that starts at it or above is refused, also inside of a file that is longer already. A new
 * length above the limit is refused if the file is shorter than that; a longer file may be
 * cut to it. What is refused is EFBIG and changes nothing, and SIGXFSZ comes (PP_SI_OTHER),
 * which ends a program that neither ignores nor catches it.
 */
enum {
	PP_RLIMIT_CORE = 0, /* bytes of a core dump */
	/*
	 * seconds of CPU time: SIGXCPU when so many are spent and each second after, and the end
	 * at the hard limit. A program is told as pp_alarm() tells it, and a host may be able to
	 * end only one that calls or waits
	 */
	PP_RLIMIT_CPU = 1,
	PP_RLIMIT_DATA = 2, /* bytes of data */
	/*
	 * bytes of a file that is written or made longer, then SIGXFSZ, and EFBIG if that is
	 * ignored or caught
	 */
	PP_RLIMIT_FSIZE = 3,
	PP_RLIMIT_NOFILE = 4, /* the highest descriptor, plus 1 */
	PP_RLIMIT_STACK = 5,  /* bytes of the first thread's stack */
	PP_RLIMIT_AS = 6,     /* bytes of memory in all */
};
#define PP_RLIM_INFINITY (~0ull) /* none */
POSIX_IMPORT("getrlimit") int32_t pp_getrlimit(uint32_t which, uint64_t *soft, uint64_t *hard);
POSIX_IMPORT("setrlimit") int32_t pp_setrlimit(uint32_t which, uint64_t soft, uint64_t hard);

/*
 * getpriority() and setpriority(): the nice value, from -20 (served first) to 19, of a
 * process, of a process group (the lowest in it) or of a user's processes (the same); a
 * `who` of 0 is this program's. A value beyond the ends is set to the nearest. ESRCH for
 * none such, EACCES for a lower value without the privilege, EPERM for another user's
 * process. New children have this program's. A host may let it act on the program's calls
 * and on children and not on its own computation, and take a `who` of 0 in a program with
 * threads for the calling thread alone.
 */
enum { PP_PRIO_PROCESS = 0, PP_PRIO_PGRP = 1, PP_PRIO_USER = 2 };
POSIX_IMPORT("getpriority") int32_t pp_getpriority(uint32_t which, uint32_t who, int32_t *nice);
POSIX_IMPORT("setpriority") int32_t pp_setpriority(uint32_t which, uint32_t who, int32_t nice);

/*
 * sched_getscheduler(), sched_getparam() and sched_setscheduler(): how a process is to be
 * scheduled, a `pid` of 0 for this one: a policy and a priority, 1 to 99 for the two of real
 * time and 0 for the other. It is remembered, handed to children and checked as POSIX has
 * it, and a host may do no more with it: who runs when can be another's matter. EPERM
 * without the privilege.
 */
enum { PP_SCHED_OTHER = 0, PP_SCHED_FIFO = 1, PP_SCHED_RR = 2 };
POSIX_IMPORT("getscheduler")
int32_t pp_getscheduler(int32_t pid, uint32_t *policy, int32_t *priority);
POSIX_IMPORT("setscheduler")
int32_t pp_setscheduler(int32_t pid, uint32_t policy, int32_t priority);

/* ================================= files ================================== */
/*
 * Properties: "path.unconfined" (no path is refused with ENOTCAPABLE, below),
 * "lock.deadlock" (PF_LOCK_WAIT is EDEADLK for a wait that would never end, but with
 * PF_LOCK_OFD), "lock.woken" (one that waits has the lock as soon as it is free) and
 * "open.interrupted" (a caught signal ends pf_open()'s wait for a FIFO's other end).
 *
 * Modes are those of wasi-libc's <sys/stat.h>: S_IFMT and the S_IF* types (S_IFIFO and
 * S_IFSOCK too), S_ISUID, S_ISGID, S_ISVTX and the permission bits. pf_access()'s are its
 * <unistd.h>'s: R_OK, W_OK, X_OK, F_OK.
 *
 * Paths end with a NUL and take at most PF_PATH_MAX bytes with it, a name in them at most
 * PF_NAME_MAX (ENAMETOOLONG; pf_pathconf() tells both). An empty one is ENOENT. Each comes
 * with a `dirfd`:
 * - A path that starts with "/" is from the root directory, and `dirfd` is not looked at.
 * - Any other is from the directory that `dirfd` is open on (ENOTDIR if it is none), as in
 *   preview 1's path_* calls with that descriptor: with a preopened directory and the path
 *   that wasi-libc makes for it, both reach the same file. ".." may lead out of the
 *   directory.
 * - PF_CWD as `dirfd` is the process's working directory, of which the processes' section
 *   says what it is.
 *
 * So a path is the host's name for the file, not one inside of a directory that was
 * preopened: "/" is the host's root for this program, whatever is preopened, and ".." may
 * lead anywhere. A runtime that confines a program to what it preopened has to decide about
 * that. It may provide this module and refuse: a call with a path that leads out of what
 * the program was given, or with PF_CWD where there is no working directory, is ENOTCAPABLE
 * (76), as is a call on a descriptor without the right that it needs, whether there is such a
 * file or not (the errors' order is above). What such a runtime may not do is to find
 * another file than the one named: "/x" is never the "x" of a preopened directory that has
 * another name than "/".
 * EACCES and EPERM are for what the host's own rules forbid. posix_has() of
 * "path.unconfined" tells whether a host never refuses so.
 *
 * What WASI's own paths are, and where the preopened directory is, is said above, of preview
 * 1: importing a function of this section, or of the processes', settles the first, and one
 * of any section the second. So find that directory as wasi-libc does: fd_prestat_get from 3
 * on, past other types, until one is EBADF.
 *
 * Who owns a new file, whichever call makes it, is the effective user. Its group is that of
 * the directory it is made in if that has S_ISGID, which a new directory then has too, and
 * else the effective one; a host may give it the directory's all the same. In a directory
 * with S_ISVTX a name is removed or replaced only by the owner of the file, that of the
 * directory, or the privileged: else EPERM.
 *
 * Symbolic links: each function of this section that takes a path follows one that the path
 * ends in, unless told otherwise. Those with `flags` that take PF_NOFOLLOW can be told:
 * pf_stat() (then POSIX's lstat()), pf_chown() (lchown()), pf_utimens() and pf_link();
 * pf_open() with it refuses a link. What makes a new name (pf_mkfifo(), pf_mkdir(),
 * pf_symlink(), pf_link()'s second path) finds a link there to be EEXIST, wherever it leads,
 * and pf_unlink(), pf_rename() and pf_readlink() are always about the link itself. Links in
 * the middle of a path are always followed.
 *
 * Not in this section, as WASI has it: fsync() and fdatasync() (fd_sync, fd_datasync),
 * ftruncate(), reading a directory. Nor device nodes: POSIX's mknod() is portable for FIFOs
 * only, which pf_mkfifo() makes, and what a device's number means is each host's own affair.
 */

/* ------------------------- directories and flags -------------------------- */

/*
 * A `dirfd`: the working directory (above). The number is wasi-libc's AT_FDCWD. Any other
 * negative one is EBADF.
 */
#define PF_CWD (-2)

/*
 * Flags. Each function says which it takes. They are one set, not wasi-libc's O_* and AT_*,
 * whose numbers overlap, and the module's only one for this: PP_OPEN, pd_pipe(), and what
 * makes or waits for something in ipc and sockets take them too.
 */
enum {
	PF_READ = 1,
	PF_WRITE = 2,
	PF_CREATE = 4,      /* make the file if there is none */
	PF_EXCL = 8,        /* with PF_CREATE: EEXIST if there is one, or a symbolic link */
	PF_TRUNC = 16,      /* with PF_WRITE: empty it */
	PF_APPEND = 32,     /* each write goes to its end */
	PF_DIRECTORY = 64,  /* ENOTDIR if it is no directory */
	PF_NOFOLLOW = 128,  /* a symbolic link itself, not what it leads to */
	PF_NONBLOCK = 256,  /* neither the opening nor reads and writes wait: EAGAIN */
	PF_EFFECTIVE = 512, /* with the effective user and group */
	/*
	 * a write returns once its data is stored, and what is needed to read it again (O_DSYNC)
	 */
	PF_DSYNC = 1024,
	/*
	 * ... and all else of the file, such as its times (O_SYNC); PF_DSYNC beside it adds
	 * nothing
	 */
	PF_SYNC = 2048,
	PF_NOCTTY = 4096,   /* a terminal does not become the program's controlling one */
	/*
	 * pf_open()'s, and PP_OPEN's, in place of PF_READ and PF_WRITE: O_EXEC and O_SEARCH.
	 * Such a descriptor is there to be run, as pp_spawn() has it, or for paths to start
	 * from, and neither reads nor writes: EBADF. Whether this process may do so is asked
	 * now, with EACCES, and not again when it does: who may no longer search the directory
	 * still starts from it.
	 *
	 * PF_EXEC is for a regular file, EISDIR for a directory, and goes with PF_NOFOLLOW;
	 * PF_SEARCH is for a directory, else ENOTDIR, and goes with that and PF_DIRECTORY. Any
	 * other flag is EINVAL.
	 */
	PF_EXEC = 8192,
	PF_SEARCH = 16384,
};

/* -------------------------------- opening --------------------------------- */

/*
 * Opens a file as open(), for what preview 1's path_open has not: the permission bits `mode`
 * (0777, less the umask) of a new file. `fd` gets the lowest free descriptor. It is as one
 * from path_open, for all of WASI's calls.
 *
 * `flags`: PF_READ, PF_WRITE or both, and any of PF_CREATE to PF_NONBLOCK and PF_DSYNC to
 * PF_NOCTTY; or PF_EXEC or PF_SEARCH, as they say. There is none for O_CLOEXEC, as every new
 * descriptor has that (the descriptors' section). EINVAL for what POSIX leaves open: PF_EXCL
 * without PF_CREATE, PF_TRUNC without PF_WRITE, PF_CREATE with PF_DIRECTORY. `mode` is not
 * looked at without PF_CREATE.
 *
 * With PF_NOFOLLOW, a path that ends in a symbolic link is ELOOP (with PF_DIRECTORY it may
 * be ENOTDIR). A FIFO's opening waits for the other end; with PF_NONBLOCK it does not, and
 * one to write that nobody reads is ENXIO. With PF_READ and PF_WRITE it is both ends itself,
 * and never waits. Whether a caught signal ends that wait is "open.interrupted". PF_NOCTTY
 * is about "open.setctty".
 */
POSIX_IMPORT("open")
int32_t pf_open(int32_t dirfd, const char *path, uint32_t flags, uint32_t mode, int32_t *fd);

/*
 * sync(): what was written to files that are open goes on to where the host keeps them. It
 * says nothing of what failed: fsync() does. POSIX lets it return before anything is
 * written.
 */
POSIX_IMPORT("sync") int32_t pf_sync(void);

/* ----------------------------- what a file is ----------------------------- */

struct pf_stat {
	/* the file: the same numbers as in preview 1's filestat, to compare only */
	uint64_t dev, ino;
	/* its type (S_IFMT) and permission bits, with S_ISUID, S_ISGID and S_ISVTX */
	uint32_t mode;
	uint32_t uid, gid;
	uint32_t blksize; /* a good size for reads and writes */
	uint64_t nlink;
	/*
	 * S_IFCHR, S_IFBLK: which device, as `ls -l` shows it; else 0, 0. Of a host whose
	 * devices have one number: 0 and that
	 */
	uint32_t rdev_major;
	uint32_t rdev_minor;
	uint64_t size;    /* bytes */
	uint64_t blocks;  /* what it takes, in units of 512 bytes */
	/*
	 * ns since 1970 (negative: before it); the nearest that fits, for years before 1678 or
	 * after 2262
	 */
	int64_t atim, mtim, ctim;
	int64_t birthtim; /* when it was made, as those; 0: unknown */
};
_Static_assert(sizeof(struct pf_stat) == 96, "layout");
_Static_assert(__builtin_offsetof(struct pf_stat, mode) == 16, "layout");
_Static_assert(__builtin_offsetof(struct pf_stat, nlink) == 32, "layout");
_Static_assert(__builtin_offsetof(struct pf_stat, rdev_major) == 40, "layout");
_Static_assert(__builtin_offsetof(struct pf_stat, size) == 48, "layout");
_Static_assert(__builtin_offsetof(struct pf_stat, atim) == 64, "layout");
_Static_assert(__builtin_offsetof(struct pf_stat, birthtim) == 88, "layout");
/*
 * fstatat(), stat() and lstat(), and fstat(). `flags`: 0 or PF_NOFOLLOW. A host may set the
 * time of a read (`atim`) only if that before is not later than the last write.
 */
POSIX_IMPORT("stat")
int32_t pf_stat(int32_t dirfd, const char *path, uint32_t flags, struct pf_stat *, uint32_t size,
	uint32_t *known);
POSIX_IMPORT("fstat")
int32_t pf_fstat(int32_t fd, struct pf_stat *, uint32_t size, uint32_t *known);

/*
 * May the program do all of `mode` (R_OK, W_OK, X_OK) to the file, or with F_OK, is it
 * there? 0, or why not (EACCES, EROFS, ENOENT). As POSIX's access(), for the real user and
 * group, unless `flags` is PF_EFFECTIVE. The privileged have X_OK for a directory, and for
 * any other file if somebody has it by its mode.
 */
POSIX_IMPORT("access")
int32_t pf_access(int32_t dirfd, const char *path, uint32_t mode, uint32_t flags);

/*
 * chmod() and fchmod(): sets the permission bits, S_ISUID, S_ISGID and S_ISVTX to those in
 * `mode` (07777; the file type is not part of it: EINVAL). S_ISGID is left out, without an
 * error, for who has no privilege and is not of the file's group.
 */
POSIX_IMPORT("chmod") int32_t pf_chmod(int32_t dirfd, const char *path, uint32_t mode);
POSIX_IMPORT("fchmod") int32_t pf_fchmod(int32_t fd, uint32_t mode);

/*
 * chown() and fchown(): sets the owner and group; PF_KEEP leaves one as it is. `flags`: 0 or
 * PF_NOFOLLOW. It takes S_ISUID from what is no directory, whoever calls, and S_ISGID too
 * where the group may execute it, or where who calls has no privilege and is not of the
 * file's group. A write or another length takes the same from a regular file, if who does it
 * has no privilege.
 */
#define PF_KEEP UINT32_MAX /* POSIX's (uid_t)-1 */
POSIX_IMPORT("chown")
int32_t pf_chown(int32_t dirfd, const char *path, uint32_t uid, uint32_t gid, uint32_t flags);
POSIX_IMPORT("fchown") int32_t pf_fchown(int32_t fd, uint32_t uid, uint32_t gid);

/*
 * umask(): sets the permission bits (0777) that a new file does not get, however it is made
 * (WASI's calls and this module's), in this program and the children it starts from then on.
 * `old` gets those before.
 */
POSIX_IMPORT("umask") int32_t pf_umask(uint32_t mask, uint32_t *old);

/*
 * Sets when the file was last read and written, in ns since 1970, as utimensat() and
 * futimens(): preview 1's calls have no time before 1970. PF_TIME_NOW is the time now,
 * PF_TIME_OMIT leaves one as it is. A time is cut to what the file system keeps. With
 * PF_TIME_OMIT twice nothing is done, and POSIX leaves it to the host whether what is wrong
 * with the path or the descriptor is told then, as ENOENT or EBADF. `flags`: 0 or
 * PF_NOFOLLOW.
 */
#define PF_TIME_NOW INT64_MIN
#define PF_TIME_OMIT (INT64_MIN + 1)
POSIX_IMPORT("utimens")
int32_t pf_utimens(int32_t dirfd, const char *path, int64_t atim, int64_t mtim, uint32_t flags);
POSIX_IMPORT("futimens") int32_t pf_futimens(int32_t fd, int64_t atim, int64_t mtim);

/*
 * Makes the file `size` bytes long, as truncate(): what is beyond that is gone, what is new
 * is 0. EINVAL for less than 0, or what is no regular file; EISDIR. No descriptor of it is
 * opened and closed, so record locks stay. EFBIG, and the file is as it was, for a `size`
 * that makes it longer than
 * - the process's file size limit (PP_RLIMIT_FSIZE, or an inherited one): then SIGXFSZ comes
 *   too, as for a write;
 * - its file system can have a file: then no signal comes. (POSIX has EINVAL for this as
 *   well; in this module it is EFBIG only.) What is not beyond that is done, however large:
 *   what is new need not take any space.
 * ftruncate() is preview 1's fd_filestat_set_size, for which both hold as well.
 */
POSIX_IMPORT("truncate") int32_t pf_truncate(int32_t dirfd, const char *path, int64_t size);

/* ------------------------------ file systems ------------------------------ */

/* statvfs() and fstatvfs(): the file system that a file is on. What a host does not know is 0. */
enum { PF_RDONLY = 1, PF_NOSUID = 2 }; /* wasi-libc's ST_RDONLY and ST_NOSUID */
struct pf_statvfs {
	/* bytes: a good size for reads and writes, and the unit of the next three */
	uint32_t bsize, frsize;
	uint64_t blocks, bfree, bavail; /* all, the free ones, and those free to an ordinary user */
	uint64_t files, ffree, favail;  /* the same of files (inodes) */
	uint64_t fsid;
	uint32_t flags;                 /* PF_RDONLY, PF_NOSUID */
	uint32_t namemax;               /* the longest file name, in bytes */
	/*
	 * Its kind, by the host's own name for it, as "tmpfs", with NULs after it (a longer one
	 * is cut to 15 bytes); "" if unknown. To show, or to compare with names of hosts that
	 * the program knows: POSIX has none, and two hosts may differ. Kinds that the host does
	 * not tell apart have one name.
	 */
	char type[16];
};
_Static_assert(sizeof(struct pf_statvfs) == 88, "layout");
_Static_assert(__builtin_offsetof(struct pf_statvfs, blocks) == 8, "layout");
_Static_assert(__builtin_offsetof(struct pf_statvfs, flags) == 64, "layout");
_Static_assert(__builtin_offsetof(struct pf_statvfs, type) == 72, "layout");
POSIX_IMPORT("statvfs")
int32_t pf_statvfs(int32_t dirfd, const char *path, struct pf_statvfs *, uint32_t size,
	uint32_t *known);
POSIX_IMPORT("fstatvfs")
int32_t pf_fstatvfs(int32_t fd, struct pf_statvfs *, uint32_t size, uint32_t *known);

/*
 * As pathconf() and fpathconf(): a limit of the host for that file or directory, or for what
 * is in it. `value` gets -1 if there is none, or none that the host knows. A `name` that the
 * host does not know is EINVAL.
 */
enum {
	PF_NAME_MAX = 0,         /* bytes of a file name (without a NUL) */
	/* bytes of a path with its NUL: what this module takes, 256 or more */
	PF_PATH_MAX = 1,
	PF_LINK_MAX = 2,         /* names (hard links) of one file */
	PF_PIPE_BUF = 3,         /* bytes that a write to a pipe keeps together: 512 or more */
	PF_CHOWN_RESTRICTED = 4, /* 1: only the privileged give files away; 0: the owner may */
	/*
	 * The rest of _PC_*'s, without the prefix. Those that are options in POSIX are 1 for
	 * what is so of every file, and -1 for what is of none.
	 */
	PF_MAX_CANON = 5,
	PF_MAX_INPUT = 6,
	PF_NO_TRUNC = 7,
	PF_VDISABLE = 8, /* the character itself */
	PF_FILESIZEBITS = 9,
	PF_SYMLINK_MAX = 10,
	PF_2_SYMLINKS = 11,
	PF_SYNC_IO = 12,
	PF_ASYNC_IO = 13,
	PF_PRIO_IO = 14,
	PF_ALLOC_SIZE_MIN = 15,
	PF_REC_INCR_XFER_SIZE = 16,
	PF_REC_MAX_XFER_SIZE = 17,
	PF_REC_MIN_XFER_SIZE = 18,
	PF_REC_XFER_ALIGN = 19,
	PF_TIMESTAMP_RESOLUTION = 20, /* ns */
};
POSIX_IMPORT("pathconf")
int32_t pf_pathconf(int32_t dirfd, const char *path, uint32_t name, int64_t *value);
POSIX_IMPORT("fpathconf") int32_t pf_fpathconf(int32_t fd, uint32_t name, int64_t *value);

/* --------------------------------- names ---------------------------------- */

/* mkfifo(): makes a FIFO with the permission bits `mode` (0777), less the umask. */
POSIX_IMPORT("mkfifo") int32_t pf_mkfifo(int32_t dirfd, const char *path, uint32_t mode);
/*
 * mkdir(): makes a directory in the same way; preview 1's path_create_directory has no mode.
 * For S_ISVTX and the like, pf_chmod() after it.
 */
POSIX_IMPORT("mkdir") int32_t pf_mkdir(int32_t dirfd, const char *path, uint32_t mode);

/*
 * Names, as unlinkat(), renameat(), linkat(), symlinkat() and readlinkat(). Preview 1 has
 * these calls too, on a descriptor and with the paths described above; they are in this
 * module so that a C library can make all of POSIX's functions in one way: any path as it
 * was given, with PF_CWD or its `at` function's descriptor. (What only WASI has takes a
 * descriptor from pf_open() with PF_DIRECTORY, also of PF_CWD's ".".)
 */
/*
 * Removes a name. `flags`: 0, as unlink(), or PF_DIRECTORY for an empty directory (ENOTDIR,
 * ENOTEMPTY), as rmdir(). Without the flag a directory is EISDIR, for the privileged too; a
 * host may have EPERM for it. With it the directory may be in use, as a working directory or
 * open, and it is EINVAL for a last part of ".", ENOTEMPTY for "..", and EBUSY for the root
 * and for one that another file system is at.
 */
POSIX_IMPORT("unlink") int32_t pf_unlink(int32_t dirfd, const char *path, uint32_t flags);
/*
 * rename(): gives a file another name, whose file, if there was one, is gone in the same
 * moment. Nothing happens if both are names of one file. EXDEV for another file system,
 * EBUSY for the root and for a directory that another file system is at, and for a last part
 * of "." or ".." (a host may have EINVAL for these two), ENOTEMPTY for a directory in the
 * other's place that is not empty, EINVAL for one that is to go into itself. To give a
 * directory another parent takes the right to write to it: EACCES.
 */
POSIX_IMPORT("rename")
int32_t pf_rename(int32_t from_dirfd, const char *from, int32_t to_dirfd, const char *to);
/*
 * link(): a further name for a file. `flags`: 0, or PF_NOFOLLOW for a symbolic link itself.
 * EPERM for a directory, the privileged too.
 */
POSIX_IMPORT("link")
int32_t pf_link(int32_t from_dirfd, const char *from, int32_t to_dirfd, const char *to,
	uint32_t flags);
/*
 * symlink(): a symbolic link at `path` with the text `target`, which is not looked at, but
 * for an empty one: ENOENT.
 */
POSIX_IMPORT("symlink")
int32_t pf_symlink(const char *target, int32_t dirfd, const char *path);
/*
 * readlink(): a symbolic link's text, with a NUL. ERANGE if `room` is too small. EINVAL if
 * it is no symbolic link.
 */
POSIX_IMPORT("readlink")
int32_t pf_readlink(int32_t dirfd, const char *path, char *buf, uint32_t room, uint32_t *len);

/* --------------------------------- locks ---------------------------------- */

/*
 * Locks on ranges of a file's bytes, which need not be there, as fcntl()'s: advice between
 * processes. A range has any number of readers' locks or one writer's.
 *
 * A record lock (F_SETLK) is the process's, not the descriptor's: its own locks are never in
 * its way (a new one replaces them where they meet), its threads share them, and a child has
 * none of them. They end with PF_UNLCK, with the process, and all of the process's on a file
 * as soon as it closes any descriptor of that file, also one that was not used to lock.
 * pp_exec() closes too: each descriptor with PD_FD_CLOEXEC, and each that its actions close
 * or put something else at. The locks on the files of these end, and the program that runs
 * then has those on the others.
 *
 * With PF_LOCK_OFD a lock is the open file's (F_OFD_SETLK): of what one pf_open() or
 * path_open made, with all of its descriptors, those of pd_dup() and those that a child or
 * an exec was given too. It ends with PF_UNLCK or the last of these descriptors, not with
 * others of the file, and is in the way of any other open file's in the same program, and of
 * record locks.
 *
 * Locks are for regular files. Whether another kind of file has them, as a pipe or a device,
 * is the host's: EINVAL if not.
 */
enum { PF_RDLCK = 0, PF_WRLCK = 1, PF_UNLCK = 2 };
struct pf_lock {
	/* PF_RDLCK (`fd` is open to read, else EBADF), PF_WRLCK (to write), PF_UNLCK */
	uint32_t type;
	uint32_t whence; /* what `start` is from: wasi-libc's SEEK_SET, SEEK_CUR or SEEK_END */
	/* bytes; `len` 0: to the end, however far the file grows; less than 0: before `start` */
	int64_t start, len;
	int32_t pid;     /* pf_getlock()'s result; not looked at */
	uint32_t zero;
};
_Static_assert(sizeof(struct pf_lock) == 32, "layout");
_Static_assert(__builtin_offsetof(struct pf_lock, start) == 8, "layout");
_Static_assert(__builtin_offsetof(struct pf_lock, pid) == 24, "layout");
_Static_assert(__builtin_offsetof(struct pf_lock, zero) == 28, "layout");
enum {
	/*
	 * Waits until no lock is in the way. EINTR for a caught signal, EDEADLK where the host
	 * sees that it would never end (not with PF_LOCK_OFD): "lock.deadlock". Without
	 * "lock.woken" a waiting call may look again only now and then, every 20 ms, say, so
	 * that it has the lock that late, and those that wait need not be served in order.
	 */
	PF_LOCK_WAIT = 1,
	PF_LOCK_OFD = 2,
};
/*
 * Sets or ends a lock: EAGAIN if one is in the way that is not its own. `flags`: any of the
 * two.
 */
POSIX_IMPORT("lock")
int32_t pf_lock(int32_t fd, uint32_t flags, const struct pf_lock *, uint32_t size);
/*
 * What is in the way of the lock (PF_RDLCK or PF_WRLCK; PF_UNLCK is EINVAL)? If nothing,
 * `type` gets PF_UNLCK, and the rest stays. Else the struct gets one such lock, with
 * SEEK_SET, and in `pid` its process, or 0 or less if there is none to tell: -1 for an open
 * file's. The struct is filled in and a result: both rules for its size hold. `flags`: 0, or
 * PF_LOCK_OFD for one of that kind.
 */
POSIX_IMPORT("getlock")
int32_t pf_getlock(int32_t fd, uint32_t flags, struct pf_lock *, uint32_t size, uint32_t *known);

/* ============================== descriptors =============================== */
/*
 * What goes for a descriptor whatever is open at it.
 *
 * Two things are told apart, as POSIX has them. The open file is what one call opened: its
 * place, its PF_NONBLOCK, its owner. A descriptor is a number for it, of which there may be
 * several, in more than one process. Each has flags of its own (pd_getfd()).
 *
 * Which of them a child of pp_spawn() gets, and pp_exec()'s program, is a flag of each
 * descriptor, PD_FD_CLOEXEC: those that do not have it, at the same numbers.
 * - One that the program inherited does not have it.
 * - One that a call of this module or of WASI makes has it, received ones (ps_recvmsg())
 *   included, and no call has a flag for that. What pd_dup2() or fd_renumber puts at 0, 1 or
 *   2 does not; onto its own number either changes nothing.
 * - So it is the flag alone, and 0, 1 and 2 are as any other: a file that is opened there,
 *   as they were free, has it, and no child gets it before pd_setfd(), pd_dup2() or an
 *   action has cleared it.
 * - What a call of another module makes has it or not, as that module says.
 * - pd_setfd() sets or clears it.
 * - PP_DUP2 and PP_OPEN among the actions of pp_spawn() and pp_exec() clear it at the number
 *   where they put something, for the program that is to run.
 *
 * The child of a pp_fork() is a copy of the program, and has all of them with their flags,
 * but those with PD_FD_CLOFORK.
 */

/* ----------------------------- pipes and dup ------------------------------ */

/*
 * pipe(): fds[0] is its reading end, fds[1] its writing end, at the lowest free descriptors.
 * `flags` is 0, or PF_NONBLOCK: both are non-blocking.
 *
 * What is written at the one is read at the other, once and in order. A read waits until
 * there is something, and has 0 bytes when every descriptor of the writing end is closed. A
 * write to a pipe whose reading end is closed is EPIPE, with SIGPIPE.
 */
POSIX_IMPORT("pipe") int32_t pd_pipe(int32_t fds[2], uint32_t flags);

/*
 * As fcntl()'s F_DUPFD_CLOEXEC, another descriptor for what is open at `fd`: `to` gets the
 * lowest free one from `min` on. EBADF if `fd` is not open, EINVAL for a `min` that is
 * negative or more than there may be (PP_RLIMIT_NOFILE), EMFILE when none is free from there
 * on.
 */
POSIX_IMPORT("dup") int32_t pd_dup(int32_t fd, int32_t min, int32_t *to);
/*
 * dup2(): another descriptor for it at `to`, whose own file is closed first. It is
 * close-on-exec from 3 on, and not at 0, 1 and 2, as the section says. EBADF if `fd` is not
 * open, and then `to` is as it was, or for a `to` that can be no descriptor. When they are
 * the same number nothing happens, and its flags stay.
 */
POSIX_IMPORT("dup2") int32_t pd_dup2(int32_t fd, int32_t to);

/* ---------------------------------- poll ---------------------------------- */

/*
 * poll(), ppoll(), and with them select() and pselect(), of any descriptor: waits until one
 * of `count` in `fds` has something to tell.
 *
 * `ready` gets how many have an answer in `revents`, 0 after `timeout`, which is no error.
 * An `fd` below 0 is not looked at, nor its `events`, and its `revents` is 0; one that is
 * not open is no error either, but PD_POLLNVAL. With `count` 0 it only waits. EINVAL for a
 * `count` above PP_RLIMIT_NOFILE.
 *
 * `mask`, if it is not NULL, is this thread's for as long as the call takes, in one step
 * with the wait: a signal that only it lets through is EINTR, also with a `timeout` of 0,
 * and is then noted for pp_sigtake(). The mask before is back when the call returns, however
 * it does.
 *
 * `events` are what is asked for, of all but the three that are told unasked, and EINVAL for
 * a bit that is none of these. `revents` never has one that was neither asked for nor is one
 * of the three, so an event of a later header is told only to who asks for it. Of what is
 * open at `fd`:
 */
enum {
	/*
	 * a read would not wait: there is data, a connection to accept, or its end, which may be
	 * told as PD_POLLHUP alone
	 */
	PD_POLLIN = 1,
	PD_POLLPRI = 2,        /* urgent data (PS_MSG_OOB) */
	PD_POLLOUT = 4,        /* a write would not wait */
	PD_POLLERR = 8,        /* told unasked: an error waits, or nobody reads what is written */
	PD_POLLHUP = 0x10,     /* told unasked: the other end is gone */
	PD_POLLNVAL = 0x20,    /* told unasked: `fd` is not open */
	PD_POLLRDNORM = 0x40,  /* as PD_POLLIN */
	PD_POLLRDBAND = 0x80,  /* never told */
	PD_POLLWRNORM = 0x100, /* as PD_POLLOUT */
	PD_POLLWRBAND = 0x200, /* as PD_POLLOUT, which a host may tell of some sockets alone */
};
struct pd_pollfd {
	int32_t fd;
	uint16_t events, revents;
};
_Static_assert(sizeof(struct pd_pollfd) == 8, "layout");
_Static_assert(__builtin_offsetof(struct pd_pollfd, events) == 4, "layout");
_Static_assert(__builtin_offsetof(struct pd_pollfd, revents) == 6, "layout");
POSIX_IMPORT("poll")
int32_t pd_poll(struct pd_pollfd *fds, uint32_t count, uint64_t timeout, const uint64_t *mask,
	uint32_t *ready);

/* ------------------------ a descriptor's own flags ------------------------ */

/*
 * fcntl()'s F_GETFD and F_SETFD, of the descriptor and not of its open file, whose flags
 * preview 1 has (fd_fdstat_set_flags()). `flags` are any of the two, and pd_setfd() puts
 * them in the place of those before; EINVAL for others. PD_FD_CLOEXEC is set for a new one,
 * as the section says, so pd_dup() is F_DUPFD_CLOEXEC. PD_FD_CLOFORK is POSIX.1-2024's. No
 * other call sets it, and a pd_dup() of one has it not.
 */
enum {
	PD_FD_CLOEXEC = 1, /* neither a child of pp_spawn() nor pp_exec()'s program has it */
	PD_FD_CLOFORK = 2, /* a pp_fork() closes it in the child */
};
POSIX_IMPORT("getfd") int32_t pd_getfd(int32_t fd, uint32_t *flags);
POSIX_IMPORT("setfd") int32_t pd_setfd(int32_t fd, uint32_t flags);

/*
 * F_SETOWN and F_SETOWN_EX: who gets SIGURG when urgent data comes (PS_MSG_OOB), if this
 * process may send them signals now. It is the open file's, for each of its descriptors, and
 * at first nobody.
 *
 * `kind` says what `id` is. An `id` of 0 is nobody; ESRCH for a process or a group that
 * there is not, EINVAL for a negative one or another `kind`. pd_getown() gives what was set,
 * and PD_OWNER_PID with an `id` of 0 while it is nobody, also once who it was has ended.
 * Take a `kind` that is not in this file as somebody who is neither a process nor a group:
 * another program may have set it.
 */
enum {
	PD_OWNER_PID = 1,  /* the process `id` */
	PD_OWNER_PGRP = 2, /* each process of the group `id` */
};
POSIX_IMPORT("getown") int32_t pd_getown(int32_t fd, uint32_t *kind, int32_t *id);
POSIX_IMPORT("setown") int32_t pd_setown(int32_t fd, uint32_t kind, int32_t id);

/* =============================== terminals ================================ */
/*
 * Property: "open.setctty" (a terminal that is opened, by any call, path_open too, and
 * without PF_NOCTTY, becomes the controlling one of a program that leads its session and has
 * none; so does one that pp_spawn()'s PP_OPEN opens with PP_SPAWN_SETSID and without
 * PF_NOCTTY). Without it none does, and with PF_NOCTTY none does anywhere: pt_setctty() and
 * PP_SPAWN_SETCTTY ask for it.
 *
 * - A descriptor that is no terminal is ENOTTY.
 * - The numbers of flags and indices are this file's, not those of the <termios.h> of the
 *   host or another C library.
 * - Job control is POSIX's. A program in a background process group of its controlling
 *   terminal that calls pt_setattr(), pt_setpgrp(), pt_drain(), pt_flush(), pt_flow() or
 *   pt_sendbreak() gets SIGTTOU, which stops it by default; once it goes on, so does the
 *   call. Where SIGTTOU is ignored the call is done, where it is caught (pp_sigaction()) it
 *   is EINTR, and in an orphaned group EIO (pt_setpgrp(): ENOTTY). WASI's reads and writes
 *   are part of it, as is said above, of preview 1.
 * - A changed window size arrives as SIGWINCH (28 in wasi-libc's <signal.h>), ignored by
 *   default: catch it with pp_sigaction(), then ask with pt_getwinsize().
 * - Importing a function of this section does not settle what WASI's paths are from, as one
 *   of the processes' or the files' does. The rest of what is said above, of preview 1,
 *   holds.
 *
 * The flags and characters below are all that POSIX has, so none will be added to these
 * words later: that would turn off, in a program that does not know them, what the terminal
 * had. The host's other settings are kept and not shown (pt_getattr()).
 */

/* --------------------------------- modes ---------------------------------- */

/* iflag: input */
enum {
	PT_IGNBRK = 0x1, PT_BRKINT = 0x2, PT_IGNPAR = 0x4, PT_PARMRK = 0x8, PT_INPCK = 0x10,
	PT_ISTRIP = 0x20, PT_INLCR = 0x40, PT_IGNCR = 0x80, PT_ICRNL = 0x100, PT_IXON = 0x400,
	PT_IXANY = 0x800, PT_IXOFF = 0x1000,
};
/*
 * oflag: output. The *DLY are masks of delays after a character, for terminals that need
 * them, with fill characters (NUL, or DEL with PT_OFDEL) in place of time with PT_OFILL; but
 * PT_TAB3 turns tabs into spaces. A host keeps them all and may do nothing else with any but
 * PT_TAB3.
 */
enum {
	PT_OPOST = 0x1, PT_ONLCR = 0x4, PT_OCRNL = 0x8, PT_ONOCR = 0x10, PT_ONLRET = 0x20,
	PT_OFILL = 0x40, PT_OFDEL = 0x80,
	PT_NLDLY = 0x100, PT_NL0 = 0, PT_NL1 = 0x100,
	PT_CRDLY = 0x600, PT_CR0 = 0, PT_CR1 = 0x200, PT_CR2 = 0x400, PT_CR3 = 0x600,
	PT_TABDLY = 0x1800, PT_TAB0 = 0, PT_TAB1 = 0x800, PT_TAB2 = 0x1000, PT_TAB3 = 0x1800,
	PT_BSDLY = 0x2000, PT_BS0 = 0, PT_BS1 = 0x2000,
	PT_VTDLY = 0x4000, PT_VT0 = 0, PT_VT1 = 0x4000,
	PT_FFDLY = 0x8000, PT_FF0 = 0, PT_FF1 = 0x8000,
};
/* cflag: the line. PT_CSIZE is a mask: the bits of a byte. */
enum {
	PT_CSIZE = 0x30, PT_CS5 = 0, PT_CS6 = 0x10, PT_CS7 = 0x20, PT_CS8 = 0x30,
	PT_CSTOPB = 0x40, PT_CREAD = 0x80, PT_PARENB = 0x100, PT_PARODD = 0x200,
	PT_HUPCL = 0x400, PT_CLOCAL = 0x800,
};
/* lflag: lines, echo and signals */
enum {
	PT_ISIG = 0x1, PT_ICANON = 0x2, PT_ECHO = 0x8, PT_ECHOE = 0x10, PT_ECHOK = 0x20,
	PT_ECHONL = 0x40, PT_NOFLSH = 0x80, PT_TOSTOP = 0x100, PT_IEXTEN = 0x8000,
};
/*
 * cc: the characters, but for PT_VMIN (bytes) and PT_VTIME (tenths of a second). cc[7] is
 * none of them: 0. With PF_NONBLOCK a read that finds nothing is EAGAIN whatever PT_VTIME
 * is, but 0 bytes if both are 0.
 */
enum {
	PT_VINTR = 0, PT_VQUIT = 1, PT_VERASE = 2, PT_VKILL = 3, PT_VEOF = 4, PT_VTIME = 5,
	PT_VMIN = 6, PT_VSTART = 8, PT_VSTOP = 9, PT_VSUSP = 10, PT_VEOL = 11, PT_NCCS = 12,
};
#define PT_VDISABLE 0 /* a character that is this has no function */
/*
 * Speeds are in baud. An output speed of 0 hangs up, an input speed of 0 is the output
 * speed. pt_getattr() gives PT_SPEED_OTHER for a speed that the host cannot name, and
 * pt_setattr() with it leaves that speed as it is. The host has at least POSIX's (50, 75,
 * 110, 134, 150, 200, 300, 600, 1200, 1800, 2400, 4800, 9600, 19200, 38400); one that it has
 * not is EINVAL.
 */
#define PT_SPEED_OTHER 0xffffffffu

struct pt_termios {
	uint32_t iflag, oflag, cflag, lflag;
	uint32_t ispeed, ospeed;
	uint8_t cc[PT_NCCS];
};
_Static_assert(sizeof(struct pt_termios) == 36, "layout");
_Static_assert(__builtin_offsetof(struct pt_termios, ispeed) == 16, "layout");
_Static_assert(__builtin_offsetof(struct pt_termios, cc) == 24, "layout");

/*
 * As tcgetattr() and tcsetattr(). A terminal can have settings that are not defined in this
 * file (that its input is UTF-8, say, or a character that erases a word). They are the
 * host's: pt_getattr() does not show them, and pt_setattr() leaves each as the terminal has
 * it at that moment. So what pt_getattr() gave can be changed and set, and set again later
 * to restore it, and they survive that; and a struct made from nothing does not turn them
 * off.
 *
 * As tcsetattr(), pt_setattr() succeeds when it could do any of the changes (a
 * pseudoterminal may keep PT_CS8, say): pt_getattr() tells what became of them. It may read
 * the settings and write them in two steps, between which another process's change can be
 * lost.
 */
enum {
	PT_NOW = 0,   /* at once */
	PT_DRAIN = 1, /* once what was written is sent */
	PT_FLUSH = 2, /* then too, and input that was not read is dropped */
};
POSIX_IMPORT("tcgetattr")
int32_t pt_getattr(int32_t fd, struct pt_termios *, uint32_t size, uint32_t *known);
POSIX_IMPORT("tcsetattr")
int32_t pt_setattr(int32_t fd, uint32_t when, const struct pt_termios *, uint32_t size);

/*
 * tcgetwinsize() and tcsetwinsize(): the window's size, 0 for what is not known. Setting
 * another sends SIGWINCH to the terminal's foreground process group.
 */
struct pt_winsize {
	uint16_t rows, cols;
	uint16_t xpixel, ypixel; /* of the whole window */
};
_Static_assert(sizeof(struct pt_winsize) == 8, "layout");
_Static_assert(__builtin_offsetof(struct pt_winsize, xpixel) == 4, "layout");
POSIX_IMPORT("tcgetwinsize")
int32_t pt_getwinsize(int32_t fd, struct pt_winsize *, uint32_t size, uint32_t *known);
POSIX_IMPORT("tcsetwinsize")
int32_t pt_setwinsize(int32_t fd, const struct pt_winsize *, uint32_t size);

/* ---------------------------------- line ---------------------------------- */

/*
 * As tcdrain(): waits until what was written is sent. It, pt_sendbreak() and pt_setattr()
 * with PT_DRAIN or PT_FLUSH can wait for long (for a terminal whose output is stopped). A
 * signal that is caught may end that with EINTR or be noted only: look for signals after the
 * call. One that is not caught does what it does.
 */
POSIX_IMPORT("tcdrain") int32_t pt_drain(int32_t fd);
/* As tcflush(): drops input that was not read, output that was not sent, or both. */
enum { PT_FLUSH_IN = 0, PT_FLUSH_OUT = 1, PT_FLUSH_BOTH = 2 };
POSIX_IMPORT("tcflush") int32_t pt_flush(int32_t fd, uint32_t which);
/*
 * As tcflow(): stops the output to the terminal, so that writes wait (EAGAIN if they do
 * not), and starts it again; or sends the terminal's PT_VSTOP or PT_VSTART character, which
 * asks the other end to stop its own.
 */
enum { PT_FLOW_STOP = 0, PT_FLOW_START = 1, PT_FLOW_SEND_STOP = 2, PT_FLOW_SEND_START = 3 };
POSIX_IMPORT("tcflow") int32_t pt_flow(int32_t fd, uint32_t action);
/*
 * As tcsendbreak(): a break of a quarter to half a second, after what was written is sent;
 * nothing on a terminal that has no line to break. `duration` is 0: POSIX leaves others to
 * the host, so they are EINVAL.
 */
POSIX_IMPORT("tcsendbreak") int32_t pt_sendbreak(int32_t fd, uint32_t duration);

/* -------------------------- whose terminal it is -------------------------- */

/*
 * As tcgetpgrp() and tcsetpgrp(): the foreground process group of the program's controlling
 * terminal, 0 if there is none; ENOTTY for another terminal. EPERM for a group that is not
 * in the program's session or does not exist, EINVAL for a negative one. Take the terminal
 * back from a child's group with SIGTTOU ignored: the program is in the background then. To
 * give it to a child that is started, before its program runs, there is PP_SPAWN_FOREGROUND.
 */
POSIX_IMPORT("tcgetpgrp") int32_t pt_getpgrp(int32_t fd, int32_t *pgrp);
POSIX_IMPORT("tcsetpgrp") int32_t pt_setpgrp(int32_t fd, int32_t pgrp);
/*
 * As tcgetsid(): the session whose controlling terminal it is, which is the program's own;
 * ENOTTY for another terminal.
 */
POSIX_IMPORT("tcgetsid") int32_t pt_getsid(int32_t fd, int32_t *sid);
/*
 * Makes the terminal the program's controlling one, for which POSIX has no function. The
 * program leads its session (pp_setsid(), or it was started so) and has no controlling
 * terminal, and the terminal is no other session's: else EPERM. 0 if it is the program's
 * already. Where the host has "open.setctty", opening one does the same by itself. No call
 * gives the terminal up: pp_setsid() leaves the session, and so its terminal.
 */
POSIX_IMPORT("setctty") int32_t pt_setctty(int32_t fd);

/*
 * As ttyname(): an absolute path of the terminal, such as "/dev/pts/0". ERANGE if `room` is
 * too small. ENODEV if the terminal has no name that the program could open (it was removed,
 * say).
 */
POSIX_IMPORT("ttyname") int32_t pt_ttyname(int32_t fd, char *buf, uint32_t room, uint32_t *len);

/* ---------------------------- pseudoterminals ----------------------------- */

/*
 * A new pseudoterminal: posix_openpt(), grantpt() and unlockpt() in one, so its terminal can
 * be opened at once. `master` gets the lowest free descriptor, that of the end which plays
 * the terminal: what is written there is typed, what the terminal's programs write is read
 * there. It is as one from path_open, for WASI's calls, and never becomes the controlling
 * terminal. `flags` is 0. EAGAIN when there are none left, ENODEV if the host has none.
 *
 * pt_ptsname(), as ptsname(), tells the path to open the terminal by, with path_open or
 * pf_open(): as pt_ttyname(), and ENOTTY for a descriptor that is no pseudoterminal's
 * master.
 *
 * pt_getattr(), pt_setattr(), pt_getwinsize() and pt_setwinsize() work on the master too,
 * for its terminal. Whether the other calls do is the host's, and where one does not it is
 * ENOTTY: give them the terminal. Once no program has the terminal open any more, a read of
 * the master ends with no bytes or with EIO, as the host has it; before the first one opens
 * it, it may wait. With the master's end the terminal hangs up.
 *
 * To run a program on it, start that in a session of its own (pp_spawn() with
 * PP_SPAWN_SETSID) with the terminal at 0, 1 and 2: PP_OPEN of its path and PP_DUP2.
 * PP_SPAWN_SETCTTY makes it the controlling terminal, on any host that has that; with
 * "open.setctty" the PP_OPEN alone does.
 */
POSIX_IMPORT("openpt") int32_t pt_openpt(uint32_t flags, int32_t *master);
POSIX_IMPORT("ptsname")
int32_t pt_ptsname(int32_t master, char *buf, uint32_t room, uint32_t *len);

/* ================================ threads ================================= */
/*
 * What a host has to do with the threads of a program: the end of one, signals for one, and
 * waiting for a word of their memory in a way that a signal ends. They are started by
 * wasi-threads' "wasi.thread-spawn", whose numbers these are; the first one's is the pid.
 * Locks, keys and joining are a C library's, over these or over memory.atomic.wait32.
 *
 * Every function is thread_NAME to the host, as the processes have a kill, a wait and more
 * of their own. All of it is about threads of this process: a `tid` is one's number, and
 * ESRCH if there is none such, another process's and one that has ended included.
 */

/* --------------------- one thread, and signals for it --------------------- */

/* The calling thread's number; of the first one, the pid. */
POSIX_IMPORT("thread_self") int32_t ph_self(int32_t *tid);

/*
 * pthread_kill(): a signal for one thread of this process. A signal of 0 only looks whether
 * there is that thread; EINVAL for a number that is no signal's (pp_sigaction()).
 *
 * What the signal does is the process's to say (pp_sigaction()), so one that ends or stops
 * does so to all of it. One that is caught ends a wait of that thread, whichever it is, with
 * EINTR, and only that thread finds it: pp_sigtake(), pp_sigwait(). While the thread blocks
 * it, it waits for that thread: pp_sigpending() in it, and in no other, has it.
 */
POSIX_IMPORT("thread_kill") int32_t ph_kill(int32_t tid, uint32_t signal);

/*
 * Ends one call of that thread that waits, or the next that would, with EINTR, and does
 * nothing else: what pthread_cancel() needs, whose signal is a C library's own. A call that
 * does not have to wait is not ended, and leaves it for the next. More of them before that
 * count as one.
 */
POSIX_IMPORT("thread_interrupt") int32_t ph_interrupt(int32_t tid);

/* --------------------------- waiting for a word --------------------------- */

/*
 * Waits until somebody wakes `word`, if it has `value` still: EAGAIN if not, ETIMEDOUT after
 * `timeout`, EINTR for a signal. It may return without a reason. The word is looked at once,
 * in one step with the beginning of the wait, so that who changes it and then calls
 * ph_wake() is not missed; what is in it when the call returns is the program's to look at.
 * EINVAL for a word that is not aligned.
 *
 * Who waits with memory.atomic.wait32 is not among those that ph_wake() wakes, and
 * memory.atomic.notify wakes nobody that waits in ph_wait().
 */
POSIX_IMPORT("thread_wait")
int32_t ph_wait(const volatile uint32_t *word, uint32_t value, uint64_t timeout);
/*
 * Wakes `count` of the threads that wait for `word` in ph_wait(), all of them if they are
 * fewer, and `woken` gets how many there were. The word is not read, but has to be there, as
 * for ph_wait(): EFAULT for NULL. Who waited longest is first; a host may let one of a
 * higher real-time priority (ph_setscheduler()) go before. EINVAL for a word that is not
 * aligned.
 */
POSIX_IMPORT("thread_wake")
int32_t ph_wake(const volatile uint32_t *word, uint32_t count, uint32_t *woken);

/* ----------------------- its time and its schedule ------------------------ */

/* The CPU time (ns) of one thread of this process so far, in the program and in its calls. */
POSIX_IMPORT("thread_cputime") int32_t ph_cputime(int32_t tid, uint64_t *ns);
/*
 * The same as a clock, for pthread_getcpuclockid(): its number, for preview 1's
 * clock_time_get and clock_res_get and for pp_timer_create(), in this process alone. EINVAL
 * for a thread that there is not. A timer by the clock of one that has ended goes off no
 * more (pp_timer_settime(): ESRCH). pp_timer_create() takes preview 1's 3 too, the calling
 * thread's. Nothing can wait for a moment of one.
 */
#define PH_CLOCK(tid) (0x80000000u | (uint32_t)(tid))

/*
 * pthread_getschedparam() and pthread_setschedparam(), a `tid` of 0 for the calling thread:
 * pp_getscheduler()'s policy (PP_SCHED_*) and priority for one thread, 1 to 99 for the two
 * of real time and 0 for the other; EINVAL for another pair or a negative `tid`. Until it is
 * told, a thread has its process's, and one that is started what the one that started it was
 * told.
 *
 * EPERM without the privilege for a real-time policy other than the one it has, and for a
 * higher priority. It is remembered and checked. A host may serve who has a higher priority
 * first where several wait for the same thing, and need do nothing more.
 */
POSIX_IMPORT("thread_getscheduler")
int32_t ph_getscheduler(int32_t tid, uint32_t *policy, int32_t *priority);
POSIX_IMPORT("thread_setscheduler")
int32_t ph_setscheduler(int32_t tid, uint32_t policy, int32_t priority);

/* -------------------------------- its end --------------------------------- */

/*
 * Ends the calling thread, and nothing else of the process, from any depth of its calls: it
 * does not return but for an error, no handler of an exception runs, and the instance is
 * entered no more. Last of all `word` is set to 0, and whoever waits for it, in ph_wait() or
 * in memory.atomic.wait32, is woken: from then on the thread's stack is anybody's. It may be
 * NULL. EFAULT and EINVAL for one that is no word, and then the thread goes on.
 *
 * The first thread may end so, and the process goes on, as pthread_exit() in main() has it.
 * With the last of its threads a process ends with status 0, however that thread ended. A
 * library that has more to do then, atexit() above all, calls exit() in the last thread
 * instead.
 */
POSIX_IMPORT("thread_exit") int32_t ph_exit(uint32_t *word);

/*
 * Where this thread keeps a list of the locks it has, for a robust mutex, in place of the
 * one before; NULL for none, as at its start. It is read when the thread ends, however it
 * does, and whichever it is, the first one too: of each entry the word at `offset` from it
 * that has this thread's number (ph_self()) in its low 30 bits becomes PH_OWNER_DIED, with
 * PH_WAITERS as it was, and wakes one that waits for it in ph_wait(). Linux's
 * set_robust_list() with pointers of 32 bits: the last entry points to the list itself,
 * `pending` is one that is being taken or let go of, and at most 2048 are looked at. The
 * list stays the program's, and has to be there when the thread ends. pp_exec()'s program
 * has none.
 */
struct ph_robust {
	struct ph_robust *next; /* an entry is such a pointer, in the lock */
	int32_t offset;         /* from an entry to its lock's word, which is aligned to 4 */
	struct ph_robust *pending; /* an entry too, or NULL */
};
_Static_assert(sizeof(struct ph_robust) == 12, "layout");
_Static_assert(__builtin_offsetof(struct ph_robust, offset) == 4, "layout");
_Static_assert(__builtin_offsetof(struct ph_robust, pending) == 8, "layout");
#define PH_WAITERS 0x80000000u    /* somebody waits for it: the program sets it, and wakes */
#define PH_OWNER_DIED 0x40000000u /* who had it has ended */
POSIX_IMPORT("thread_robust") int32_t ph_robust(const struct ph_robust *);

/* ================================== ipc =================================== */
/*
 * POSIX's and XSI's ways for processes to meet: message queues and semaphores by name, and
 * System V's by key.
 *
 * - Shared memory is not in this module. Two programs have two memories, and no host can
 *   make one address in both the same byte. shm_open() is a file in /dev/shm, which
 *   pf_open() opens; what a C library maps of it is a copy.
 * - A call that waits ends with EINTR for a caught signal, as any other.
 * - Whatever has a name or a key stays until it is removed, or the machine ends.
 * - A name is a slash and then 1 to PI_LIMIT_NAME bytes with no other slash. EINVAL for one
 *   that does not begin so (pi_sem_unlink(): ENOENT), ENOENT for the slash alone, EACCES for
 *   a second one, ENAMETOOLONG for a longer one. Queues and semaphores do not have one set
 *   of them, and a host may show none of either in its file systems.
 * - Each has an owner, the effective user and group of who made it, and a `mode`: permission
 *   bits (0777, and EINVAL for any other), of which those to read and to write say who may
 *   do what. EACCES for who may not. To remove one is its owner's.
 * - `flags` are PF_*'s, and of msgrcv and semop PI_*'s beside them, whose numbers are beyond
 *   all of PF_*'s.
 */

/* --------------------------------- limits --------------------------------- */

/* The host's limits, by the rules of pp_limit(). */
enum {
	PI_LIMIT_MQ_PRIO = 0,   /* MQ_PRIO_MAX: a priority is below it */
	PI_LIMIT_SEM_VALUE = 1, /* SEM_VALUE_MAX, and the most of one of System V's */
	PI_LIMIT_NAME = 2,      /* bytes of a name after its slash; a semaphore's may be 4 less */
	PI_LIMIT_MSG_SIZE = 3,  /* bytes of a message, of either kind */
	/* messages that a queue may be made for, and bytes in one of System V's */
	PI_LIMIT_MSG_QUEUE = 4,
	PI_LIMIT_SEMS = 5,      /* semaphores of a System V set, and operations of a pi_semop() */
};
POSIX_IMPORT("ipc_limit") int32_t pi_limit(uint32_t which, uint64_t *value);

/* ----------------------------- message queues ----------------------------- */

/*
 * mq_open(): a descriptor of the queue `name`. It is polled as another, PD_POLLIN for a
 * message and PD_POLLOUT for room; close() closes it, and pd_dup() and pp_spawn() treat it
 * as their rules say.
 *
 * `flags`: PF_READ to receive, PF_WRITE to send, or both, and any of PF_CREATE, PF_EXCL and
 * PF_NONBLOCK. ENOENT without PF_CREATE if there is none, EEXIST with PF_CREATE and PF_EXCL
 * if there is one, EINVAL for PF_EXCL alone, EACCES if its mode does not let the program do
 * what it asks for.
 *
 * What follows is not looked at without PF_CREATE, and is for a new one: `mode`, less the
 * umask, and how many messages it takes, `maxmsg`, of at most `msgsize` bytes each. 0 and 0
 * are the host's own choice (10 and 8192, say); EINVAL for one of them 0, and for more than
 * PI_LIMIT_MSG_QUEUE or PI_LIMIT_MSG_SIZE.
 */
POSIX_IMPORT("mq_open")
int32_t pi_mq_open(const char *name, uint32_t flags, uint32_t mode, uint32_t maxmsg,
	uint32_t msgsize, int32_t *fd);
/*
 * mq_unlink(): removes the name: ENOENT if there is none, EACCES if it is another's. Who has the
 * queue open keeps it, and it is gone when the last has closed it. A new one of that name is
 * another.
 */
POSIX_IMPORT("mq_unlink") int32_t pi_mq_unlink(const char *name);

/*
 * mq_send() and mq_timedsend(): a message of `len` bytes, which may be 0. It goes behind
 * those of the same or a higher `priority`, and before those of a lower one. While the queue
 * is full it waits until the `deadline`; with PF_NONBLOCK a full queue is EAGAIN, whatever
 * the `deadline`.
 *
 * EBADF for a descriptor that is no queue or was not opened to send, EMSGSIZE for more than
 * the queue's `msgsize`, EINVAL for a priority that is not below PI_LIMIT_MQ_PRIO.
 */
POSIX_IMPORT("mq_send")
int32_t pi_mq_send(int32_t fd, const void *data, uint32_t len, uint32_t priority,
	uint64_t deadline);
/*
 * mq_receive() and mq_timedreceive(): takes the first message, the oldest of the highest
 * priority. `room` is at least the queue's `msgsize`, else EMSGSIZE, however short the
 * message is. `len` gets its length and `priority` its priority; neither may be NULL. While
 * the queue is empty it waits until the `deadline`; with PF_NONBLOCK an empty queue is
 * EAGAIN, whatever the `deadline`. EBADF for a descriptor that is no queue or was not opened
 * to receive.
 */
POSIX_IMPORT("mq_receive")
int32_t pi_mq_receive(int32_t fd, void *buf, uint32_t room, uint64_t deadline, uint32_t *len,
	uint32_t *priority);

/* mq_getattr(). EBADF for a descriptor that is no queue, as for all that take one. */
struct pi_mq_attr {
	uint32_t flags;           /* of the open file: PF_NONBLOCK or 0 */
	uint32_t maxmsg, msgsize; /* as it was made */
	uint32_t curmsgs;         /* how many messages are in it */
};
_Static_assert(sizeof(struct pi_mq_attr) == 16, "layout");
_Static_assert(__builtin_offsetof(struct pi_mq_attr, curmsgs) == 12, "layout");
POSIX_IMPORT("mq_getattr")
int32_t pi_mq_getattr(int32_t fd, struct pi_mq_attr *, uint32_t size, uint32_t *known);
/*
 * PF_NONBLOCK or 0, for the open file: all that mq_setattr() may change. What was there
 * before is pi_mq_getattr()'s to tell.
 */
POSIX_IMPORT("mq_setflags") int32_t pi_mq_setflags(int32_t fd, uint32_t flags);

/*
 * mq_notify(): the next message to come while the queue is empty and nobody waits for one
 * sends this process `signal` with `value` (PP_SI_MESGQ), or with a signal of 0 nothing.
 * That ends it, and so do PI_NOTIFY_NONE as `signal`, by the process that asked, and the
 * closing of any of that process's descriptors of the queue. EBUSY while a process has
 * asked, this one too. EINVAL for a number that is no signal's (pp_sigaction()).
 */
#define PI_NOTIFY_NONE (~0u)
POSIX_IMPORT("mq_notify") int32_t pi_mq_notify(int32_t fd, uint32_t signal, int32_t value);

/* --------------------------- semaphores by name --------------------------- */

/*
 * sem_open(): a number for the semaphore `name`, the same for every opening of one in this
 * process. It is no descriptor. Neither a child of pp_spawn() nor pp_exec()'s program has
 * it, but the child of a pp_fork() does, by the same number.
 *
 * `flags`: PF_CREATE and PF_EXCL, with ENOENT, EEXIST and EINVAL as for pi_mq_open();
 * PF_READ and PF_WRITE say nothing, as it is for both: EACCES if its mode does not let the
 * program read and write. `mode`, less the umask, and `value` are for a new one and not
 * looked at without PF_CREATE. EINVAL for a value above PI_LIMIT_SEM_VALUE, but if there is
 * one of that name already: then the value is not looked at.
 */
POSIX_IMPORT("sem_open")
int32_t pi_sem_open(const char *name, uint32_t flags, uint32_t mode, uint32_t value,
	int32_t *sem);
/*
 * sem_close(): undoes one pi_sem_open(). With the last of them the number is free. EINVAL
 * for a `sem` that is not open, as for all that take one.
 */
POSIX_IMPORT("sem_close") int32_t pi_sem_close(int32_t sem);
/*
 * sem_unlink(), as pi_mq_unlink(): who has the semaphore open keeps it. Its errors are
 * the same but for one: a name that does not begin with a slash is ENOENT here, not EINVAL.
 */
POSIX_IMPORT("sem_unlink") int32_t pi_sem_unlink(const char *name);
/* sem_post(): adds 1, and lets one that waits go on. EOVERFLOW at PI_LIMIT_SEM_VALUE. */
POSIX_IMPORT("sem_post") int32_t pi_sem_post(int32_t sem);
/*
 * sem_wait(), sem_trywait() and sem_timedwait(): takes 1 off. While it is 0 it waits until
 * the `deadline`. `flags`: 0, or PF_NONBLOCK, with which 0 is EAGAIN, whatever the
 * `deadline`.
 */
POSIX_IMPORT("sem_wait") int32_t pi_sem_wait(int32_t sem, uint32_t flags, uint64_t deadline);
/* sem_getvalue(): what it is now, 0 while somebody waits. */
POSIX_IMPORT("sem_getvalue") int32_t pi_sem_getvalue(int32_t sem, uint32_t *value);

/* ---------------------------- System V's keys ----------------------------- */

/*
 * System V's queues and sets of semaphores. pi_msgget() and pi_semget(), as msgget() and
 * semget(), give the `id` of the one with a key, which any process may use, however it came
 * by the number.
 *
 * A key of 0 (IPC_PRIVATE) makes a new one always, that no key finds. Else `flags` are any
 * of PF_CREATE and PF_EXCL: ENOENT without the first if there is none, EEXIST with both if
 * there is one. PF_EXCL alone is EINVAL, whatever the key. `mode` is the permissions of a
 * new one, of which the umask takes nothing; of one that is there, what the program is going
 * to do with it, and EACCES if it may not. ENOSPC when the host has no more of them.
 *
 * EINVAL for an `id` that there is not, and EIDRM for a call that waits while it is removed.
 * `id`s are used again, with another number each time.
 */
struct pi_perm {
	uint32_t key;        /* 0 for one without */
	uint32_t uid, gid;   /* its owner */
	uint32_t cuid, cgid; /* who made it, and may do what its owner may */
	uint32_t mode;       /* permission bits (0777) */
};
_Static_assert(sizeof(struct pi_perm) == 24, "layout");
_Static_assert(__builtin_offsetof(struct pi_perm, mode) == 20, "layout");

/*
 * What pi_msgctl() and pi_semctl() do, as msgctl() and semctl(), by `command`. `known` is
 * looked at for PI_STAT alone.
 */
enum {
	/*
	 * Removes it, at once: who waits has EIDRM. The struct is not looked at and may be NULL.
	 * EPERM for who is neither its owner nor who made it.
	 */
	PI_RMID = 0,
	/*
	 * Sets `uid`, `gid` and `mode` of `perm`, and a queue's `qbytes`, from the struct, and
	 * looks at nothing else in it but `zero`. EPERM as for PI_RMID, and to raise `qbytes`
	 * without the privilege; EINVAL for more of them than PI_LIMIT_MSG_QUEUE.
	 */
	PI_SET = 1,
	PI_STAT = 2, /* Fills the struct in. EACCES for who may not read it. */
};

/* --------------------------- System V's queues ---------------------------- */

POSIX_IMPORT("msgget")
int32_t pi_msgget(uint32_t key, uint32_t flags, uint32_t mode, int32_t *id);
/*
 * msgsnd(): a message of `len` bytes, which may be 0, and a `type` that is greater than 0,
 * which is beside the text and not before it. While the queue has no place for it, by its
 * `qbytes`, the call waits, for as long as that takes. `flags`: 0, or PF_NONBLOCK, which is
 * EAGAIN then. EINVAL for a `type` below 1, and for more bytes than PI_LIMIT_MSG_SIZE or the
 * queue's `qbytes`; EACCES for who may not write to it.
 */
POSIX_IMPORT("msgsnd")
int32_t pi_msgsnd(int32_t id, int32_t type, const void *data, uint32_t len, uint32_t flags);
/*
 * msgrcv(): takes the first message for a `type` of 0, the first of that type for one above
 * 0, and for one below 0 the first of the lowest type up to -type. `len` gets how many bytes
 * were written, and `found` the message's type; neither may be NULL. If there is no such
 * message the call waits for one. EACCES for who may not read the queue, EINVAL for a `room`
 * above INT32_MAX.
 *
 * One that is longer than `room` is E2BIG and stays, but with PI_NOERROR.
 */
enum {
	/* beside them PF_NONBLOCK: ENOMSG rather than a wait */
	PI_NOERROR = 0x10000, /* one that is too long is cut to `room`, and its rest is gone */
	PI_EXCEPT = 0x20000,  /* the first of any type but `type`, which is above 0, else EINVAL */
};
POSIX_IMPORT("msgrcv")
int32_t pi_msgrcv(int32_t id, int32_t type, void *buf, uint32_t room, uint32_t flags,
	uint32_t *len, int32_t *found);
struct pi_msqid {
	struct pi_perm perm;
	uint32_t cbytes, qnum;       /* bytes and messages in it */
	uint32_t qbytes;             /* how many bytes it takes */
	int32_t lspid, lrpid;        /* who sent and who received last; 0: nobody */
	uint32_t zero;
	int64_t stime, rtime, ctime; /* when, and when it was made or set: seconds; 0: never */
};
_Static_assert(sizeof(struct pi_msqid) == 72, "layout");
_Static_assert(__builtin_offsetof(struct pi_msqid, cbytes) == 24, "layout");
_Static_assert(__builtin_offsetof(struct pi_msqid, zero) == 44, "layout");
_Static_assert(__builtin_offsetof(struct pi_msqid, stime) == 48, "layout");
POSIX_IMPORT("msgctl")
int32_t pi_msgctl(int32_t id, uint32_t command, struct pi_msqid *, uint32_t size,
	uint32_t *known);

/* ---------------------------- System V's sets ----------------------------- */

/*
 * A new set has `count` semaphores, 1 to PI_LIMIT_SEMS, each of them 0. For one that is
 * there `count` may be 0; EINVAL for more than it has.
 */
POSIX_IMPORT("semget")
int32_t pi_semget(uint32_t key, uint32_t count, uint32_t flags, uint32_t mode, int32_t *id);
/*
 * semop() and semtimedop(): does all of the `count` operations in one step, in their order,
 * or none. While one of them cannot be done the call waits, until `timeout`: ETIMEDOUT, for
 * which semtimedop() has EAGAIN. An operation with PF_NONBLOCK that would wait is EAGAIN,
 * whatever the `timeout`.
 *
 * EINVAL for no operations, E2BIG for more than PI_LIMIT_SEMS (without a look at the `flags`
 * in them), EFBIG for a `num` that the set does not have, ERANGE for a value that would be
 * above PI_LIMIT_SEM_VALUE. EACCES for who may not write to the set, or, if every `op` is 0,
 * not read it.
 */
struct pi_sembuf {
	uint32_t num;   /* which of the set, from 0 on */
	int32_t op;     /* what to add; below 0 waits until there is as much; 0 waits for 0 */
	uint32_t flags; /* PF_NONBLOCK, PI_UNDO */
};
enum { PI_UNDO = 0x40000 }; /* what it did is undone when this process ends */
_Static_assert(sizeof(struct pi_sembuf) == 12, "layout");
_Static_assert(__builtin_offsetof(struct pi_sembuf, flags) == 8, "layout");
POSIX_IMPORT("semop")
int32_t pi_semop(int32_t id, const struct pi_sembuf *ops, uint32_t count, uint64_t timeout);

/*
 * Of one semaphore, for which semctl() has GETVAL, GETPID, GETNCNT and GETZCNT. EACCES for
 * who may not read the set, EINVAL for a `num` that it does not have.
 */
struct pi_sem {
	uint32_t value;
	int32_t pid;         /* the last process to act on it; 0: none */
	uint32_t ncnt, zcnt; /* how many wait for more, and for 0 */
};
_Static_assert(sizeof(struct pi_sem) == 16, "layout");
_Static_assert(__builtin_offsetof(struct pi_sem, ncnt) == 8, "layout");
POSIX_IMPORT("semval")
int32_t pi_semval(int32_t id, uint32_t num, struct pi_sem *, uint32_t size, uint32_t *known);
/*
 * SETVAL and SETALL: sets the values of `count` from `num` on, and forgets what was to be
 * undone of them. EACCES for who may not write to the set, EINVAL for a `count` of 0 or
 * beyond its end, ERANGE for a value above PI_LIMIT_SEM_VALUE, and then none is set.
 */
POSIX_IMPORT("semset")
int32_t pi_semset(int32_t id, uint32_t num, const uint32_t *values, uint32_t count);

struct pi_semid {
	struct pi_perm perm;
	uint32_t nsems; /* how many it has */
	uint32_t zero;
	/* the last pi_semop(), and when it was made or set: seconds; 0: never */
	int64_t otime, ctime;
};
_Static_assert(sizeof(struct pi_semid) == 48, "layout");
_Static_assert(__builtin_offsetof(struct pi_semid, zero) == 28, "layout");
_Static_assert(__builtin_offsetof(struct pi_semid, otime) == 32, "layout");
POSIX_IMPORT("semctl")
int32_t pi_semctl(int32_t id, uint32_t command, struct pi_semid *, uint32_t size,
	uint32_t *known);

/* ================================ sockets ================================= */
/*
 * POSIX's sockets, which pd_poll() waits for as for any descriptor. ps_NAME() is as POSIX's
 * NAME(), but for ps_limit() and ps_interfaces().
 *
 * - The numbers in this section are this file's, whatever the C library's headers have:
 *   wasi-libc's own differ. What a host has beyond POSIX, as names without a file,
 *   credentials or timestamps, is another module's, whose sockets may be the same ones by
 *   the same descriptors.
 * - `flags` of a call that makes a descriptor are 0 or PF_NONBLOCK.
 * - What waits does not with PF_NONBLOCK, but is EAGAIN. It ends with EINTR for a caught
 *   signal, as any other; but one that has moved bytes answers how many.
 * - ps_sendto() and ps_sendmsg() raise SIGPIPE for a stream that can take no more (EPIPE),
 *   unless PS_MSG_NOSIGNAL; for no other kind of socket. What preview 1's calls do is said
 *   above.
 * - A descriptor that is no socket is ENOTSOCK.
 */

/* --------------------------------- limits --------------------------------- */

/* The host's limits, by the rules of pp_limit(). */
enum {
	PS_LIMIT_BACKLOG = 0, /* SOMAXCONN */
	PS_LIMIT_IOV = 1,     /* buffers of one message */
	PS_LIMIT_RIGHTS = 2,  /* descriptors of one message */
	PS_LIMIT_CONTROL = 3, /* bytes of control data that are looked at */
};
POSIX_IMPORT("socket_limit") int32_t ps_limit(uint32_t which, uint64_t *value);

/* ------------------------------- addresses -------------------------------- */

enum { PS_AF_UNSPEC = 0, PS_AF_UNIX = 1, PS_AF_INET = 2, PS_AF_INET6 = 10 };

/*
 * An address is one of these and its length, `family` first. EINVAL for one that is too short
 * for its family, EAFNOSUPPORT for a family that is not the socket's (a local socket may have
 * EINVAL for that).
 *
 * A port and an address of IPv4 are in network order. PS_AF_INET6 may be cut after `addr`,
 * and a host may take no notice of `flowinfo` and `scope`, and answer them as 0. An IPv4
 * address is one of an IPv6 socket's as ::ffff:a.b.c.d, unless PS_IPV6_V6ONLY.
 *
 * A local socket (PS_AF_UNIX) is a file, whose name is `path` from the working directory. It
 * has no NUL or one that ends it, and the length says how much of it there is. One that is
 * empty or begins with a NUL is ENOENT, one that is too long ENAMETOOLONG.
 */
struct ps_sockaddr_in {
	uint16_t family, port;
	uint8_t addr[4], zero[8];
};
_Static_assert(sizeof(struct ps_sockaddr_in) == 16, "layout");
_Static_assert(__builtin_offsetof(struct ps_sockaddr_in, addr) == 4, "layout");
_Static_assert(__builtin_offsetof(struct ps_sockaddr_in, zero) == 8, "layout");
struct ps_sockaddr_in6 {
	uint16_t family, port;
	uint32_t flowinfo;
	uint8_t addr[16];
	uint32_t scope;
};
_Static_assert(sizeof(struct ps_sockaddr_in6) == 28, "layout");
_Static_assert(__builtin_offsetof(struct ps_sockaddr_in6, addr) == 8, "layout");
_Static_assert(__builtin_offsetof(struct ps_sockaddr_in6, scope) == 24, "layout");
struct ps_sockaddr_un {
	uint16_t family;
	char path[108];
};
_Static_assert(sizeof(struct ps_sockaddr_un) == 110, "layout");
_Static_assert(__builtin_offsetof(struct ps_sockaddr_un, path) == 2, "layout");

/* ------------------------------ one is made ------------------------------- */

/*
 * What is sent over PS_SOCK_STREAM has no edges and comes in order. PS_SOCK_DGRAM has
 * messages, each by itself: over UDP one may be lost, and nobody is told. PS_SOCK_SEQPACKET
 * has messages over a connection, and is for PS_AF_UNIX.
 */
enum { PS_SOCK_STREAM = 1, PS_SOCK_DGRAM = 2, PS_SOCK_SEQPACKET = 5 };
/* These are also levels of options. */
enum { PS_IPPROTO_IP = 0, PS_IPPROTO_TCP = 6, PS_IPPROTO_UDP = 17, PS_IPPROTO_IPV6 = 41 };

/*
 * A socket of a `family` (PS_AF_UNIX, PS_AF_INET or PS_AF_INET6) and a `type`. `protocol` is
 * 0, or the one that the two have anyway: TCP for a stream, UDP for datagrams. EAFNOSUPPORT
 * for another family, EPROTONOSUPPORT for another protocol, EINVAL for another type,
 * EOPNOTSUPP for one that is not the family's.
 */
POSIX_IMPORT("socket")
int32_t ps_socket(int32_t family, uint32_t type, int32_t protocol, uint32_t flags, int32_t *fd);
/*
 * Two of them that are connected with each other, and have no name. Of PS_AF_UNIX:
 * EOPNOTSUPP for the other two. PF_NONBLOCK is for both.
 */
POSIX_IMPORT("socketpair")
int32_t ps_socketpair(int32_t family, uint32_t type, int32_t protocol, uint32_t flags,
	int32_t fds[2]);

/* ------------------------------ connections ------------------------------- */

/*
 * Gives the socket its own address. A port of 0 is any that is free, and an address of
 * zeros every one that the machine has: ps_getsockname() tells what it is. Of an IPv6 socket
 * that is IPv4's too, unless PS_IPV6_V6ONLY.
 *
 * EADDRINUSE for one that another has (PS_SO_REUSEADDR, PS_SO_REUSEPORT), EADDRNOTAVAIL for
 * one that the machine does not have, EINVAL for a socket that has one.
 *
 * Of PS_AF_UNIX it makes the file, with the permission bits 0777 less the umask, so there
 * must be none of that name: EADDRINUSE. The file stays when the socket is closed, until
 * pf_unlink().
 */
POSIX_IMPORT("bind") int32_t ps_bind(int32_t fd, const void *addr, uint32_t len);
/*
 * Lets others connect to it. `backlog` is how many connections may wait for ps_accept(); one
 * below 0 is 0, and one above PS_LIMIT_BACKLOG is that. It may be called again, to set
 * another. EOPNOTSUPP for datagrams, EINVAL for a socket that is connected or a local one
 * without a name. TCP's without a port gets one.
 */
POSIX_IMPORT("listen") int32_t ps_listen(int32_t fd, int32_t backlog);
/*
 * Takes the first connection that waits, or waits for one: `made` gets a new descriptor, and
 * `addr` the address of the other end. EINVAL for a socket that does not listen, EOPNOTSUPP
 * for datagrams.
 *
 * With PF_NONBLOCK in `flags` the new one does not wait; what accept() makes has none of the
 * listener's flags. The options that were set on the listener it may have.
 */
POSIX_IMPORT("accept")
int32_t ps_accept(int32_t fd, uint32_t flags, void *addr, uint32_t room, uint32_t *len,
	int32_t *made);
/*
 * Connects to who listens at the address, and waits until that is done.
 *
 * ECONNREFUSED if nobody listens there, ENETUNREACH if there is no way there, EISCONN for a
 * socket that is connected. Over TCP it is EINPROGRESS without a wait if the descriptor is
 * PF_NONBLOCK: it is writable once that is over, and PS_SO_ERROR says how. EALREADY until
 * then. After an EINTR it goes on by itself, too. After one that failed the socket can
 * connect again.
 *
 * A local one is ENOENT without the file and EACCES for who may not write to it, and
 * EPROTOTYPE for a socket of another type. If too many wait there already it waits, and is
 * EAGAIN with PF_NONBLOCK, and does not go on by itself.
 *
 * Of a datagram socket nothing is sent: the address is where ps_sendto() without one sends
 * to, and the only one that it receives from. It may be called again with another, and
 * PS_AF_UNSPEC undoes it. For a stream PS_AF_UNSPEC may be refused, or end the connection.
 */
POSIX_IMPORT("connect") int32_t ps_connect(int32_t fd, const void *addr, uint32_t len);
/*
 * Ends one direction of a connection, or both, for all of its descriptors. ENOTCONN for a
 * socket that is not connected; of a local one a host may take it all the same.
 */
enum {
	PS_SHUT_RD = 1, /* nothing more is received */
	PS_SHUT_WR = 2, /* nothing more is sent (EPIPE): the other end reads to the end of it */
};
/* `how`: one of them, or both, which is SHUT_RDWR; else EINVAL. */
POSIX_IMPORT("shutdown") int32_t ps_shutdown(int32_t fd, uint32_t how);

/*
 * The address of this end, and of the other: ENOTCONN if there is none. An end without an
 * address is told as its family and zeros, and a local one as its `family` alone. A `path`
 * is told with its NUL.
 */
POSIX_IMPORT("getsockname")
int32_t ps_getsockname(int32_t fd, void *addr, uint32_t room, uint32_t *len);
POSIX_IMPORT("getpeername")
int32_t ps_getpeername(int32_t fd, void *addr, uint32_t room, uint32_t *len);

/* ---------------------------- send and receive ---------------------------- */

/* The `flags` of the four functions below. EINVAL for one that the function does not take. */
enum {
	/*
	 * The last of the bytes that are sent is urgent, on TCP: with it a receive gets that one
	 * byte, once, and the others go past it unless PS_SO_OOBINLINE. EOPNOTSUPP where there
	 * is no such thing, but a receive over UDP may take no notice of it; EINVAL to receive
	 * when there is none. PD_POLLPRI and pd_setown() tell of it, ps_sockatmark() where it is.
	 */
	PS_MSG_OOB = 1,
	PS_MSG_PEEK = 2,          /* received only: it stays */
	PS_MSG_DONTROUTE = 4,     /* sent only: as PS_SO_DONTROUTE */
	PS_MSG_CTRUNC = 8,        /* only in ps_msg.flags: no place for all of `control` */
	PS_MSG_TRUNC = 0x20,      /* only in ps_msg.flags: ... of the message, whose rest is gone */
	PS_MSG_DONTWAIT = 0x40,   /* as if it were PF_NONBLOCK */
	PS_MSG_EOR = 0x80,        /* sent only; every message is a record */
	PS_MSG_WAITALL = 0x100,   /* received only: all that there is place for */
	PS_MSG_NOSIGNAL = 0x4000, /* sent only: no SIGPIPE */
};
/*
 * send() and sendto(): `sent` gets how many bytes were taken.
 *
 * A stream takes all of them, and waits for room until it has; with PF_NONBLOCK as many as
 * there is room for, and EAGAIN for none. A message is sent whole or not at all: EMSGSIZE for
 * one that is too long. One of 0 bytes is one too.
 *
 * `addr` is where a datagram goes, that of a connected socket too; with NULL and 0 it goes
 * to whom the socket is connected. EDESTADDRREQ (local: ENOTCONN) if it is not. A stream
 * needs none: a local one is EISCONN for it, or EOPNOTSUPP if it is not connected, and TCP
 * may not look at it. That nobody is at the other end of a connected datagram socket may be
 * told by a later call, as ECONNREFUSED.
 *
 * EPIPE for what can take no more, or never could, as a TCP socket that is not connected; a
 * local one is ENOTCONN. ECONNRESET, once, for a connection that the other end broke off.
 * EACCES for a broadcast without PS_SO_BROADCAST.
 */
POSIX_IMPORT("sendto")
int32_t ps_sendto(int32_t fd, const void *data, uint32_t len, uint32_t flags, const void *addr,
	uint32_t addr_len, uint32_t *sent);
/*
 * recv() and recvfrom(): `len` gets how many bytes came, and `addr` who sent them. The
 * address's length is 0 where nobody is named, as by a stream or a local socket without a
 * name.
 *
 * It waits until there is something. A stream gives what there is, up to `room`; with
 * PS_MSG_WAITALL it waits for all of `room`, but for the end, an error or a signal. A message
 * is given one at a time, and what `room` has no place for is gone. 0 bytes are the end of
 * what the other end sent, or a message of none.
 *
 * ENOTCONN for a stream that is not connected (a local one may be EINVAL), ECONNRESET for a
 * connection that the other end broke off, once. Descriptors that came with it are closed.
 */
POSIX_IMPORT("recvfrom")
int32_t ps_recvfrom(int32_t fd, void *buf, uint32_t room, uint32_t flags, void *addr,
	uint32_t addr_room, uint32_t *addr_len, uint32_t *len);

/* As wasi-libc's struct msghdr, but for what the numbers in it are. */
struct ps_iovec {
	void *base;
	uint32_t len;
};
_Static_assert(sizeof(struct ps_iovec) == 8, "layout");
_Static_assert(__builtin_offsetof(struct ps_iovec, len) == 4, "layout");
struct ps_msg {
	void *name; /* an address, or NULL */
	uint32_t namelen;
	const struct ps_iovec *iov; /* buffers, which are one after the other */
	/* EMSGSIZE for more than PS_LIMIT_IOV, without a look at what they point to */
	uint32_t iovlen;
	/* or NULL, for ps_recvmsg() whatever controllen is: there is place for none */
	void *control;
	uint32_t controllen;
	uint32_t flags; /* received, and not read. Take no notice of one that is not in this file */
};
_Static_assert(sizeof(struct ps_msg) == 28, "layout");
_Static_assert(__builtin_offsetof(struct ps_msg, iov) == 8, "layout");
_Static_assert(__builtin_offsetof(struct ps_msg, control) == 16, "layout");
_Static_assert(__builtin_offsetof(struct ps_msg, flags) == 24, "layout");
/*
 * In `control` each message is this, its data and padding to a multiple of 4. There is one
 * kind: PS_SCM_RIGHTS at the level PS_SOL_SOCKET, of int32_t descriptors, on PS_AF_UNIX.
 * Another is EINVAL, and so is a `len` that is too short or goes beyond `controllen`.
 */
struct ps_cmsg {
	uint32_t len; /* of this header and the data, without the padding */
	int32_t level, type;
};
_Static_assert(sizeof(struct ps_cmsg) == 12, "layout");
_Static_assert(__builtin_offsetof(struct ps_cmsg, type) == 8, "layout");
enum { PS_SCM_RIGHTS = 1 };
#define PS_CMSG_SPACE(n) (sizeof(struct ps_cmsg) + (((n) + 3) & ~3u))
/*
 * As ps_sendto(), from several buffers and with descriptors. The other end gets new ones for
 * what is open at those, which this program may close at once. EBADF for one that is not
 * open, or is a PF_EXEC or PF_SEARCH one; EINVAL for more than PS_LIMIT_RIGHTS, ENOBUFS for
 * more `controllen` than PS_LIMIT_CONTROL. On a stream they go with the first of the bytes,
 * of which there has to be one.
 */
POSIX_IMPORT("sendmsg")
int32_t ps_sendmsg(int32_t fd, const struct ps_msg *, uint32_t size, uint32_t flags,
	uint32_t *sent);
/*
 * As ps_recvfrom(), into several buffers and with descriptors. It sets namelen (unless `name`
 * is NULL), controllen and flags, and nothing else of the struct: namelen as an address's
 * length, controllen to what was written, flags to any of PS_MSG_TRUNC, PS_MSG_CTRUNC and
 * PS_MSG_OOB. If a signal ended it after some bytes, these three are 0.
 *
 * Received descriptors that there is no place for are closed. On a stream one call gives
 * those of one ps_sendmsg() at most, and no bytes that were sent after them by another.
 */
POSIX_IMPORT("recvmsg")
int32_t ps_recvmsg(int32_t fd, struct ps_msg *, uint32_t size, uint32_t flags, uint32_t *len);

/*
 * sockatmark(): 1 when the next byte to read is the urgent one, else 0. ENOTTY for what can
 * have none, also where that is no socket.
 */
POSIX_IMPORT("sockatmark") int32_t ps_sockatmark(int32_t fd, uint32_t *at);

/* -------------------------------- options --------------------------------- */

/*
 * Options, by their level. A value is an int32_t but where it says otherwise, and one that
 * is on or off is 1 or 0, and on for any that is not 0; one said to be 0 or 1 is only those.
 * An option that is not in this file, or that the socket does not have, is ENOPROTOOPT, and
 * so is setting one that only tells. A host may keep one that has nothing to do there, and
 * tell what it was set to.
 */
enum { PS_SOL_SOCKET = 1 };
/* PS_SOL_SOCKET */
enum {
	PS_SO_DEBUG = 1,     /* on or off: EACCES without the privilege. A host may only keep it */
	PS_SO_REUSEADDR = 2, /* on or off: several that set it may share one, if none listens */
	PS_SO_TYPE = 3,      /* tells: PS_SOCK_* */
	PS_SO_ERROR = 4,     /* tells: a WASI errno, once; 0 for none */
	PS_SO_DONTROUTE = 5, /* on or off. A host with one way to go may only keep it */
	PS_SO_BROADCAST = 6, /* on or off: it may send to everybody */
	/*
	 * bytes that may wait to be sent, and to be received. What it was set to is what it
	 * tells, but for the least and the most that a host has
	 */
	PS_SO_SNDBUF = 7,
	PS_SO_RCVBUF = 8,
	/* on or off. A host may only keep it, as where no connection is lost unheard */
	PS_SO_KEEPALIVE = 9,
	PS_SO_OOBINLINE = 10, /* on or off: urgent data is received with the other */
	/*
	 * int32_t[2]: on, and seconds. 0 of them reset the connection when it is closed, and a
	 * host may do nothing for others
	 */
	PS_SO_LINGER = 13,
	/* on or off: several that set it may have one address. A local socket may not have it */
	PS_SO_REUSEPORT = 15,
	PS_SO_RCVLOWAT = 18, /* bytes that a stream has to have before a wait for some is over */
	PS_SO_SNDLOWAT = 19, /* tells */
	/*
	 * int64_t: ns, 0 for ever, EDOM below 0. A receive or a ps_accept() that waited so long is
	 * EAGAIN; one that has moved bytes answers how many
	 */
	PS_SO_RCVTIMEO = 20,
	PS_SO_SNDTIMEO = 21,   /* as that one, of what sends; a TCP ps_connect() is EINPROGRESS */
	PS_SO_ACCEPTCONN = 30, /* tells: 1 for one that listens */
	PS_SO_PROTOCOL = 38,   /* tells: PS_IPPROTO_*, 0 for a local one */
	PS_SO_DOMAIN = 39,     /* tells: PS_AF_* */
};
/* PS_IPPROTO_TCP */
enum {
	/* on or off: nothing is held back to be sent with more, as a host may never do */
	PS_TCP_NODELAY = 1,
};
/*
 * PS_IPPROTO_IP. Those of multicast are for datagrams. A group is joined at an interface, and
 * this has to be done to receive what is sent to it.
 */
enum {
	PS_IP_TTL = 2,               /* 1 to 255 */
	PS_IP_MULTICAST_IF = 32,     /* uint8_t[4]: an interface's address, else EADDRNOTAVAIL */
	PS_IP_MULTICAST_TTL = 33,    /* 0 to 255, or -1 for the host's */
	PS_IP_MULTICAST_LOOP = 34,   /* 0 or 1, else EINVAL: what is sent to a group comes back */
	/*
	 * uint8_t[2][4]: the group, and an interface's address, or zeros for any. EINVAL for what
	 * is no group, ENODEV for no interface, EADDRINUSE for one that it is in, ENOBUFS for too
	 * many. It can only be set
	 */
	PS_IP_ADD_MEMBERSHIP = 35,
	PS_IP_DROP_MEMBERSHIP = 36,  /* as that one: EADDRNOTAVAIL for one that it is not in */
};
/* PS_IPPROTO_IPV6, of an IPv6 socket: as those of IPv4 */
enum {
	PS_IPV6_UNICAST_HOPS = 16,   /* 0 to 255, or -1 for the host's */
	PS_IPV6_MULTICAST_IF = 17,   /* the number of an interface, or 0 for any; else ENODEV */
	PS_IPV6_MULTICAST_HOPS = 18, /* 0 to 255, or -1 for the host's */
	PS_IPV6_MULTICAST_LOOP = 19, /* 0 or 1 */
	/* uint8_t[16], uint32_t: the group, and an interface's number, or 0 for any */
	PS_IPV6_JOIN_GROUP = 20,
	PS_IPV6_LEAVE_GROUP = 21,
	PS_IPV6_V6ONLY = 26, /* on or off: nothing of IPv4. EINVAL once it has an address */
};
/*
 * As much of the value as `room` has place for, and how much that is: `len` is not the length
 * of all of it.
 */
POSIX_IMPORT("getsockopt")
int32_t ps_getsockopt(int32_t fd, int32_t level, int32_t name, void *value, uint32_t room,
	uint32_t *len);
/* EINVAL for a `len` that is less than the value has, and for a value out of its range. */
POSIX_IMPORT("setsockopt")
int32_t ps_setsockopt(int32_t fd, int32_t level, int32_t name, const void *value, uint32_t len);

/* ------------------------------- interfaces ------------------------------- */

/*
 * if_nameindex(): every interface of the network. ERANGE if there are more than `room`.
 * if_nametoindex() and if_indextoname() are a search of it.
 */
struct ps_interface {
	uint32_t index; /* its number, above 0 */
	char name[16];  /* with its NUL */
};
_Static_assert(sizeof(struct ps_interface) == 20, "layout");
_Static_assert(__builtin_offsetof(struct ps_interface, name) == 4, "layout");
POSIX_IMPORT("interfaces")
int32_t ps_interfaces(struct ps_interface *list, uint32_t room, uint32_t *count);

/*
 * Numbers from elsewhere that this file relies on. They are preview 1's and wasi-libc's, and
 * are here so that none of them depends on a version of those. A program has the clocks from
 * preview 1's header (<wasi/api.h>), as wasi-libc's CLOCK_REALTIME is no number, and the
 * others from its C library's.
 *
 * Errnos, what a function returns and PS_SO_ERROR tells. EOPNOTSUPP is ENOTSUP, and
 * EWOULDBLOCK is EAGAIN:
 *   E2BIG 1, EACCES 2, EADDRINUSE 3, EADDRNOTAVAIL 4, EAFNOSUPPORT 5, EAGAIN 6, EALREADY 7,
 *   EBADF 8, EBADMSG 9, EBUSY 10, ECANCELED 11, ECHILD 12, ECONNABORTED 13,
 *   ECONNREFUSED 14, ECONNRESET 15, EDEADLK 16, EDESTADDRREQ 17, EDOM 18, EDQUOT 19,
 *   EEXIST 20, EFAULT 21, EFBIG 22, EHOSTUNREACH 23, EIDRM 24, EILSEQ 25, EINPROGRESS 26,
 *   EINTR 27, EINVAL 28, EIO 29, EISCONN 30, EISDIR 31, ELOOP 32, EMFILE 33, EMLINK 34,
 *   EMSGSIZE 35, EMULTIHOP 36, ENAMETOOLONG 37, ENETDOWN 38, ENETRESET 39, ENETUNREACH 40,
 *   ENFILE 41, ENOBUFS 42, ENODEV 43, ENOENT 44, ENOEXEC 45, ENOLCK 46, ENOLINK 47,
 *   ENOMEM 48, ENOMSG 49, ENOPROTOOPT 50, ENOSPC 51, ENOSYS 52, ENOTCONN 53, ENOTDIR 54,
 *   ENOTEMPTY 55, ENOTRECOVERABLE 56, ENOTSOCK 57, ENOTSUP 58, ENOTTY 59, ENXIO 60,
 *   EOVERFLOW 61, EOWNERDEAD 62, EPERM 63, EPIPE 64, EPROTO 65, EPROTONOSUPPORT 66,
 *   EPROTOTYPE 67, ERANGE 68, EROFS 69, ESPIPE 70, ESRCH 71, ESTALE 72, ETIMEDOUT 73,
 *   ETXTBSY 74, EXDEV 75, ENOTCAPABLE 76.
 *
 * Signals. SIGIO is SIGPOLL too. 32 to 64 have no names (PP_LIMIT_SIGRTMIN):
 *   SIGHUP 1, SIGINT 2, SIGQUIT 3, SIGILL 4, SIGTRAP 5, SIGABRT 6, SIGBUS 7, SIGFPE 8,
 *   SIGKILL 9, SIGUSR1 10, SIGSEGV 11, SIGUSR2 12, SIGPIPE 13, SIGALRM 14, SIGTERM 15,
 *   SIGSTKFLT 16, SIGCHLD 17, SIGCONT 18, SIGSTOP 19, SIGTSTP 20, SIGTTIN 21, SIGTTOU 22,
 *   SIGURG 23, SIGXCPU 24, SIGXFSZ 25, SIGVTALRM 26, SIGPROF 27, SIGWINCH 28, SIGIO 29,
 *   SIGPWR 30, SIGSYS 31.
 * What each does by default (PP_SIG_DFL):
 *   ends the process      SIGHUP, SIGINT, SIGKILL, SIGUSR1, SIGUSR2, SIGPIPE, SIGALRM,
 *                         SIGTERM, SIGSTKFLT, SIGVTALRM, SIGPROF, SIGIO, SIGPWR, and those
 *                         of real time
 *   ... with a core dump  SIGQUIT, SIGILL, SIGTRAP, SIGABRT, SIGBUS, SIGFPE, SIGSEGV,
 *                         SIGXCPU, SIGXFSZ, SIGSYS. A host may leave none (PP_COREDUMP)
 *   nothing               SIGCHLD, SIGURG, SIGWINCH
 *   stops the process     SIGSTOP, SIGTSTP, SIGTTIN, SIGTTOU: but for SIGSTOP not in an
 *                         orphaned process group
 *   lets it go on         SIGCONT, also where that is blocked, ignored or caught
 *
 * Of a file's `mode`, in octal. The type is in the bits of S_IFMT, 0170000:
 *   S_IFIFO 0010000, S_IFCHR 0020000, S_IFDIR 0040000, S_IFBLK 0060000, S_IFREG 0100000,
 *   S_IFLNK 0120000, S_IFSOCK 0140000. S_ISUID 04000, S_ISGID 02000, S_ISVTX 01000. To read,
 *   write and execute: the owner's 0400, 0200, 0100, the group's 040, 020, 010, the others' 04,
 *   02, 01.
 *
 * pf_access()'s `mode`: F_OK 0, X_OK 1, W_OK 2, R_OK 4.
 * pf_lock()'s `whence`: SEEK_SET 0, SEEK_CUR 1, SEEK_END 2.
 * Clocks, as preview 1 numbers them: __WASI_CLOCKID_REALTIME 0, __WASI_CLOCKID_MONOTONIC 1,
 * __WASI_CLOCKID_PROCESS_CPUTIME_ID 2, __WASI_CLOCKID_THREAD_CPUTIME_ID 3. Beside them there
 * are PH_CLOCK()'s.
 */

#ifdef __cplusplus
}
#endif
#endif

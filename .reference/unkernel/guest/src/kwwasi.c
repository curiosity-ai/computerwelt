// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>
/*
 * kwwasi: run a WebAssembly WASI program (wasm32-wasi, preview 1 or 0) on the
 * host's wasm engine (static aarch64 musl), /usr/lib/kw/kwwasi in the
 * base's kw layer (a link to kwbox, kwbox.c). /usr/lib/kw/rc registers it
 * with binfmt_misc for the magic "\0asm\1\0\0\0" with flag P, so the
 * kernel runs it as
 *
 *   kwwasi PATH ARGV0 [ARG...]
 *
 * for an executable .wasm file. PATH is the file name exec was given (for
 * a program found through $PATH, the shell's full path; a symlink's own
 * name, not its target). START tells the host ARGV0 as it is, and PATH
 * beside it. The program's argv[0] is ARGV0; but one that does not import the
 * POSIX module (below), so cannot ask for its file, sees PATH, absolute, if
 * ARGV0 is only PATH's last part: a shell passes that for a program found
 * through $PATH, and one that finds its files from argv[0] (CPython's stdlib)
 * works so. The host side is js/core/wasi-exec.ts. This process stays the
 * program as far as the guest can tell: it connects to the host (AF_VSOCK, CID 2, port
 * 1021), sends the module (unless the host has it already), its arguments,
 * its environment and its preopened directory, and then does every file
 * operation the program asks for itself, with its own descriptors, cwd and
 * credentials, until the host says the program exited. It exits with that
 * code. A signal that kills it (Ctrl-C, SIGKILL, SIGPIPE) closes the
 * connection, and the host terminates the program's worker at once, even
 * in the middle of a computation.
 *
 * WASI descriptors are this process's: 0, 1 and 2 are inherited, and the
 * one preopened directory, "/", is descriptor 3 (an inherited descriptor 3
 * is replaced, but not for a program with one of the modules below; 4 and up
 * stay). The connections and kwwasi's own descriptors sit at 512 or above.
 *
 * Sockets are this process's too: one the program inherited (a listening
 * one, or a connection, as `nc -l -e` gives its program on 0 and 1) works
 * with preview 1's sock_accept, sock_recv, sock_send and sock_shutdown and
 * with fd_read, fd_write, fd_close, fd_fdstat_get (socket_stream or
 * socket_dgram), fd_fdstat_set_flags (O_NONBLOCK) and poll_oneoff. Preview 1
 * has no socket(), bind(), listen() or connect(), so for a program to have a
 * listening socket of its own, KWWASI_TCPLISTEN=ADDR:PORT[,ADDR:PORT...]
 * (as wasmtime's --tcplisten) opens each as a listening TCP socket at
 * descriptors 4, 5, ... in order (exit 126 when one of those is already
 * open, inherited); ADDR is a numeric IPv4 address, [IPv6] or empty (any IPv4 address). A
 * write to a socket whose peer has gone fails with EPIPE instead of raising
 * SIGPIPE (send() with MSG_NOSIGNAL): a WASI program cannot ignore a signal.
 * Writes to pipes still raise it, as for any process.
 *
 * Paths and the cwd: a WASI program has no cwd. wasi-libc (and so Rust's
 * std and CPython) keeps its own, which starts as "/", makes a relative
 * path absolute against it, strips the leading "/" and hands the rest to
 * the preopen with the longest matching name: "/etc/hostname" and
 * "etc/hostname" both reach path_open as (3, "etc/hostname"). Only where
 * chdir() is not linked does a "./x" arrive as "./x". So what the program
 * meant cannot be told, and in a cwd other than "/" (KWWASI_CWD unset or
 * "auto"), resolve() picks for each path on descriptor 3 by what exists
 * now: "/x" is absolute, ".", "./x", "../x" are the cwd's; otherwise the
 * first component goes where it exists (the cwd for a new name); where both
 * the cwd and "/" have it, where the whole path (else its parent) exists in
 * only one; still undecided, the cwd. Such a collision prints one warning
 * per run on stderr. Descriptor 3 itself (fd_readdir, fstat) is the cwd.
 * KWWASI_CWD: "auto" (as unset, no warning), "root" (undecided collisions
 * go to "/", no warning), "cwd" (no guessing: "/x" is absolute and every
 * other path is the cwd's, for a program that keeps the leading "/", as
 * Zig's std does; wasi-libc's absolute paths then miss), "off" (no cwd: descriptor 3 is "/" and every path
 * is from "/", as for a WASI runtime with only "/" preopened). A cwd this
 * process may not search gives EACCES for paths in it, as on Linux.
 *
 * Threads (wasi-threads: a module that imports wasi.thread-spawn and a
 * shared env.memory): each wasm thread has a connection of its own, served
 * by a pthread of this process, so that a thread blocked in a read of its
 * stdin holds up no other thread's calls, and they all share this process's
 * descriptors, cwd and credentials. A thread-spawn is a request on the
 * spawning thread's connection (R_SPAWN): kwwasi starts the pthread, which
 * connects anew and sends THREAD (the program's token, which MODULE gave,
 * its tid and the start argument) before R_SPAWN is answered with the tid;
 * the tid is that pthread's Linux tid (positive, unique among the program's
 * live threads, and what ps shows). EXIT comes on the program's connection
 * and ends the process, every thread with it; the host closes a thread's
 * connection when the wasm thread returned, which ends only its pthread
 * (lost()). The state of a connection (sock, rx, host_spoke) is
 * thread-local, so a program without threads pays nothing for them: no
 * locks and no other system calls.
 *
 * The POSIX and the Linux module: preview 1 cannot spawn, signal, change a
 * mode, set a terminal or make a socket, and tells neither the cwd nor a pid.
 * A program can import modules for that, either or both:
 *
 *   posix_v0 (test/wasi/posix.h): what POSIX has and preview 1 lacks, in
 *   sections: processes, files, descriptors, terminals, threads, ipc and
 *   sockets, with WASI's errnos and results through pointers. Nothing in it
 *   is Linux's: the host (wasi-program.ts) makes it from the requests here,
 *   many of them R_SYSCALLs, and turns errnos into its own. What it does not
 *   have yet is ENOSYS, without a request.
 *   linux_v0 (test/wasi/linux.h): this kernel's system calls, with arm64's
 *   numbers and structs and negative errnos.
 *
 * For a program that imports any of them the host sends EXTEND, and then
 * takes the requests from R_SYSCALL on, but R_SPAWN and R_ALLOCATE, for it:
 * one mode here, one set of descriptors and one state of signals. None of
 * this is there for a program that imports none. One without the POSIX
 * module cannot catch a signal, so none of what is said of those below
 * happens to it.
 *
 * - System calls run here, in this process, which is not the program's
 *   alone: it has threads, connections to the host, a heap. So there is a
 *   list of those that are done (rules[], do_syscall()); any other is
 *   ENOSYS. A list of refused ones would not do. A pointer argument crosses
 *   as bytes, and only a rule per call tells which arguments are pointers
 *   and how much the kernel reads or writes there: a call nobody described
 *   could write past its buffer into this process's heap, and the program
 *   would hang or fail later, somewhere else. Not on the list: what would
 *   act on this process instead of the program (fork, clone, execve, exit,
 *   mmap, brk, rt_sigaction, prctl, seccomp, setrlimit (below), and set*id, which
 *   as a bare system call changes one thread: below), and what WASI has (read,
 *   write, lseek...: a descriptor works in both). An ioctl or fcntl is
 *   listed by its command.
 * - An argument is a number, or a buffer that the kernel reads (in),
 *   writes (out) or both. NULL is the number 0, or with a length, a NULL
 *   buffer of that size, which the call gets as Linux's would (EFAULT, or
 *   no output where NULL is optional). A buffer may be larger than
 *   the call needs, not smaller (EFAULT), nor may an address be given as a
 *   number (EFAULT). A program asks whether a call is on the list with
 *   R_HAS_SYSCALL. A struct with pointers in it cannot be expressed (so
 *   no readv, sendmmsg or recvmmsg); ppoll's array has none. Nor can a
 *   socket option through which the kernel would write past the buffer, or
 *   use it after the call (SO_ZEROCOPY): ENOPROTOOPT. Buffers are at most
 *   LINUX_MAX (1 MiB) per call together, else E2BIG.
 * - sendmsg and recvmsg are functions of their own to the program, which
 *   gives them a msghdr with iovecs. The host gathers and scatters those
 *   and sends R_SYSCALL with the msghdr's parts as arguments:
 *   (fd, in name, in data, in control, flags) and (fd, out name, out data,
 *   out control, out u32 namelen, controllen, flags, then flags), a length
 *   being the buffer's. So they need no op or marshalling of their own here,
 *   and no pointer crosses. The program's `syscall` refuses both (ENOSYS).
 *   Control messages have arm64's layout and are copied one by one, those
 *   of cmsg_ok() only: SCM_RIGHTS, SCM_CREDENTIALS (sent, the kernel checks
 *   what they claim), IP_PKTINFO, IPV6_PKTINFO, and received SCM_PIDFD.
 *   Another is EINVAL to send, and left out with MSG_CTRUNC when received.
 *   SCM_RIGHTS with a descriptor of this process's own is EBADF; received
 *   descriptors are the program's as any other, close-on-exec if it asked
 *   (MSG_CMSG_CLOEXEC). Control is at most CONTROL_MAX bytes a call.
 * - Descriptors are one set: the program's WASI descriptors are this
 *   process's, number for number, so a socket from R_SYSCALL works with
 *   fd_read, fd_write and poll_oneoff, and a WASI one in a system call. This
 *   process's own (own[]) are EBADF there, for WASI's calls (with or without
 *   these modules), and as a child's. Descriptors that WASI makes are close-on-exec,
 *   and so are the POSIX module's, wherever they are; what a renumber or
 *   pd_dup2() puts at 0, 1 or 2 is not. Those of a system call are if it
 *   asked, so without O_CLOEXEC a child has them too. R_FDFLAGS reads and
 *   sets that flag, and close-on-fork, which Linux does not have: clofork[]
 *   keeps it until the descriptor is closed or replaced.
 * - "/" is the lowest descriptor from 3 on that was not inherited (preopen_fd),
 *   so 3 as well if it was open: a shell's `prog 3< file` works. START says
 *   which, extend() does it, and the host answers fd_prestat_get for
 *   those below with a type that is no directory, and fd_prestat_dir_name with
 *   "fd:3" and so on, which the searches from 3 on of wasi-libc and zig's std
 *   go past (BADF would end them). A program without these modules
 *   has "/" at 3.
 * - Paths: every path on that descriptor is from "/", and KWWASI_CWD
 *   does not apply: no guess, as the program can learn its cwd (START told
 *   the POSIX module's start_cwd, and there is getcwd()) or name it (PF_CWD),
 *   against which it makes a relative path absolute (wasi-libc: chdir(cwd)
 *   first). Only the processes' and the files' section have these, so a
 *   program that imports a function of neither, nor the Linux module, keeps
 *   its paths as they are without a module, on the descriptor where "/" is
 *   then: EXTEND says which.
 *   As a WASI call's directory or a system call's, AT_FDCWD (-100) is this
 *   process's cwd, which chdir() changes, and which a child starts in.
 * - A call that blocks (accept4, connect, recvfrom, sendto, recvmsg, sendmsg,
 *   ppoll, epoll_pwait, wait4, R_WAIT's waitid, flock, fcntl's F_SETLKW and F_OFD_SETLKW)
 *   holds up its connection, so its thread, as a WASI read does. It does
 *   not block in the kernel: each waits in wait_fds(), a poll() that also
 *   watches the connection, so that a host that ended the program ends the
 *   wait, and a caught signal. Hence a blocking sendto or MSG_WAITALL may
 *   be short, SO_RCVTIMEO and SO_SNDTIMEO are kept here (WASI's calls and
 *   the POSIX module's go by sock_send() and sock_recv(), which are not short), and wait4 knows WNOHANG, WUNTRACED and WCONTINUED
 *   only. Opening a FIFO does block in the kernel, as WASI's path_open does,
 *   and so do the terminal ioctls that wait until its output is sent
 *   (TCSBRK, TCSETSW, TCSETSF): a signal that kills ends them, one that is
 *   caught TCSBRK only, and a host that is gone is seen after them. A
 *   pseudoterminal has nothing to wait for, a serial port whose output is
 *   stopped has.
 * - File locks: no poll() reports a lock that became free, so one that
 *   waits is tried again, after 1 ms at first and every LOCK_NS (20 ms) in
 *   the end: it may come that late, and waiters are not served in order.
 *   flock's and F_OFD_ locks belong to the open file, F_SETLK's to the
 *   process. The latter is right here too: this process is the program's
 *   alone, its threads share such locks on Linux as well, and kwwasi opens
 *   and closes no file behind the program's back (closing any descriptor of
 *   a file drops them) once it runs. But F_SETLKW finds no deadlock
 *   (EDEADLK), as the kernel never sees it wait.
 * - Signals keep their defaults (SIGTERM kills this process and so the
 *   program) until R_SIGACTION ignores or catches one. A handler cannot run
 *   in the program, whose stack is in the host's engine, in a computation or
 *   a call: a caught signal is a bit that the program takes (R_SIGTAKE) at
 *   a point of its choice. EV_SIGNAL tells the host, so that looking for one
 *   costs a computing program no request. A caught signal that is not taken
 *   yet ends one call that would wait with EINTR (WASI's too, a poll_oneoff
 *   that only sleeps too), the one that waits or the next: one that comes
 *   between the program's look and its call is not missed. Only one, so that
 *   a library that calls again after EINTR (Rust's read_exact()) goes on
 *   waiting, as on Linux, and does not spin; the bit stays until it is
 *   taken. Signals that come before that call end it together, a later one
 *   ends another. SIGTTIN and SIGTTOU, caught, also end each read, write and
 *   ioctl of a terminal that the kernel sent them for (from the background),
 *   with EINTR every time (tty_signal()). A program with an event loop, or a thread that waits for
 *   signals, polls the descriptor R_SIGFD gives instead: an eventfd that is
 *   readable while a caught signal is not taken (sig_sync()). A signal for the
 *   process is the first thread's to hear of, so whose call it ends: another
 *   one's only if the first one blocks it, or is over, and the kernel gives it
 *   to that one. SIGCHLD has a handler (for wait4 and waitid) unless it
 *   is ignored, by the program or from its start: then the kernel reaps the
 *   children, and a wait looks every 20 ms whether any are left. So it does
 *   while SIGCHLD is blocked, and for what does not come with one
 *   (PP_SA_NOCLDSTOP, PP_SA_NOCLDWAIT, which are the handler's SA_ flags). The signals of a fault (SIGSEGV...) can be
 *   neither caught nor ignored.
 * - A thread (posix.h's threads; struct thread) is known here by its pthread's
 *   tid. A signal for one (R_THREAD_KILL) is the kernel's for that pthread, so
 *   its mask holds it back; caught, it is that thread's alone to hear of and to
 *   take (`own`, note_for[]). R_THREAD_INTERRUPT ends a call as a signal does,
 *   and leaves none. One that waits for a word of the program's memory does so
 *   in wait_fds() (R_THREAD_WAIT), and is woken by another's request. A thread
 *   says when it is over (R_THREAD_END), before the program can know. The first
 *   one's pthread and connection stay until the program's end, as EXIT comes there.
 * - The signal mask (R_SIGMASK) is the kernel's of the thread that serves the
 *   calling wasm thread, which starts with its creator's: what
 *   pthread_sigmask() is to a native program. It means something although no
 *   handler runs: a blocked SIGTERM does not kill, and a program could not
 *   lift a mask it inherited otherwise. Signals 32 to 34 are libc's here and
 *   stay unblocked.
 * - Who sent a caught signal, and sigqueue()'s number, are kept with its bit
 *   (notes[]) for R_SIGWAIT, which takes one signal and may wait for it. Of a real-time
 *   signal (35 to 64) each that comes is kept, up to NOTES_MAX more than the first of
 *   each number: beyond that one is lost, as the kernel, which had it queued
 *   and could have refused it to the sender, has delivered it to on_signal().
 * - The program's alarm (pp_alarm()) is this process's ITIMER_REAL, set with
 *   R_SYSCALL: so an exec keeps it, a child has none, and SIGALRM ends a
 *   program that does not catch it, all by the kernel. kwwasi uses no such timer.
 * - Its timers (pp_timer_create()) are the kernel's too, but those by a CPU time
 *   (timers[]), which go off at one of the program's calls: only then does the host tell what
 *   it has computed (R_CPU, before each request once there is such a timer).
 *   A signal of a timer that is noted and not taken yet stands for the later
 *   ones, which are counted. A moment of the wall clock that is waited for
 *   (poll_oneoff's, R_POLL_WALL) or that a timer has follows that clock when it is set.
 * - Limits (R_RLIMIT): of a core dump's and a file's size they are this
 *   process's own. The others would hit kwwasi, not the program, whose memory and
 *   computation are the host's: they are kept here, and put in force in a
 *   child and at an exec (exec_limited()). A Linux call (prlimit64) reads this
 *   process's. A program started with a low RLIMIT_NOFILE fails: this process's
 *   own descriptors start at 512.
 * - CPU time: getrusage() of this process is the calls' work alone, and the
 *   host adds the program's computation, which it knows. Of a child that is
 *   a WASI program too, nobody here knows it.
 * - Ids (R_SETIDS) are set with libc's functions, not system calls: the
 *   kernel's change one thread, and the wasm threads' pthreads would stay
 *   who they were. musl has each of them do the call, in a signal handler;
 *   what they wait in goes on after it.
 * - A child (do_spawn_proc()) is made as posix_spawn() does, with vfork's
 *   clone: a copy of the program would be of no use to it. It has this
 *   process's credentials, or the groups, gid and uid asked for, set in the
 *   child just before the exec (become()): the kernel refuses there what it
 *   refuses this user, and the spawn fails with that. The umask, the cwd and
 *   the file actions come before them, so with this process's rights; the
 *   $PATH search and the exec after. Between the actions and the ids it takes
 *   its controlling terminal, or the terminal's foreground, which a failed one
 *   gives back. Not posix_spawn() itself, which has no
 *   umask, no way to clear O_NONBLOCK, and a child that failed is one that
 *   another thread's wait4 and SIGCHLD see.
 * - A program at a descriptor ("/proc/self/fd/N", for fexecve()) is run by its
 *   own path where that still names the file (exec_found()): the descriptor is
 *   most often close-on-exec, and a script's interpreter, or kwwasi for a
 *   wasm program, opens the path only after the exec.
 * - An exec (do_exec()) is this process's own execve(), so the new program has
 *   its pid, parent, children, group and session, and what is not
 *   close-on-exec: 0, 1, 2 and the descriptors it inherited. A thread made for
 *   it does what a child would (become()), after an unshare() of its cwd,
 *   umask and, if there are file actions, descriptors: so one that fails
 *   leaves nothing to undo, not even ids, and no other thread sees anything
 *   meanwhile. The kernel ends the other threads and closes every connection
 *   to the host, which ends the program there; there is no REPLY. A session,
 *   process group or terminal would be the process's at once: refused. The process's
 *   F_SETLK locks belong to the descriptor table that was left, so the new
 *   program has them after an exec without file actions only.
 * - A fork (R_FORK, do_fork()) is this process's own fork(), made by the thread that
 *   serves the wasm thread which asked: so the child has the descriptors, cwd,
 *   umask, ids, limits, mask and dispositions, and has no other thread, timer, record lock,
 *   nor signal that came for the parent, all by the kernel, and what is kept here is a copy
 *   too (forked() drops what is not the child's). The program's memory and
 *   stack are the host's to copy: the child connects anew and sends
 *   FORKED, and the host runs a copy of the program on that connection. R_FORK
 *   is answered once FORKED was sent.
 * - This gives the program nothing that its user lacks: this process has
 *   the caller's credentials (binfmt_misc runs it without its C flag), the
 *   guest's kernel checks each call as it would the user's own program's,
 *   and no call here is made by the host. What a guest process can reach on
 *   the host (its vsock ports, its network), this one can.
 *
 * Protocol (version 12): frames both ways, u32 op, u32 payload length, then
 * the payload; integers little-endian. Strings are a u32 length and bytes.
 * Requests go one at a time on each connection.
 *
 *   guest -> host  1 START    u32 version (12), u32 argc, u32 envc, u32
 *                             preopens, the module's identity, u64
 *                             CLOCK_REALTIME, u64 CLOCK_MONOTONIC (ns, read
 *                             just before START is sent), u32 pid, ppid,
 *                             uid, euid, gid, egid, then argc strings, envc
 *                             strings, preopens x (u32 fd, string name),
 *                             string cwd ("" when it cannot be told),
 *                             string the program's file (absolute, or ""),
 *                             u32 the preopen's fd after EXTEND
 *                  7 THREAD   the first frame of a wasm thread's
 *                             connection: u32 version, the program's
 *                             token (TOKEN bytes), u32 tid, u32 start
 *                             argument
 *                  2 REPLY    i32 errno (Linux, 0 for success), then the
 *                             request's result
 *                  5 DATA     the next piece of the module (at most
 *                             CHUNK bytes), after MODULE asked for it
 *                  6 END      the module's identity once it was read (the
 *                             host remembers the identity only when it is
 *                             the one START gave)
 *                  9 EV_SIGNAL (empty) a signal that the program catches has
 *                             come, and this connection's thread is to
 *                             hear of it; between requests, or before a
 *                             REPLY
 *                 10 FORKED   the first frame of a forked child's connection:
 *                             u32 version, the parent's token (TOKEN
 *                             bytes), u32 pid, u32 ppid, u32 n, n x u32 fd:
 *                             the descriptors that it has not, as they
 *                             were close-on-fork. The host answers with MODULE
 *                             (0, the child's own token)
 *                 11 EV_NOTED (empty) as EV_SIGNAL, to the first thread, of
 *                             one that another one hears of
 *   host -> guest  4 MODULE   u32 1: send the module (DATA until its size,
 *                             then END), 0: the host has it; then the
 *                             program's token (TOKEN bytes)
 *                  3 EXIT     u32 status, then a message for stderr
 *                             (may be empty); the guest exits with status
 *                  8 EXTEND   u32 flags; the program imports one of the
 *                             modules above; before its first
 *                             request. "/" goes where START said. 1
 *                             (EXTEND_PATHS): the Linux module, or a function
 *                             of the POSIX module's processes or files, so
 *                             its paths are from "/"
 *                  16.. requests, one at a time, each answered by REPLY;
 *                             the ops and their layouts are the R_ values
 *                             below (wasi-program.ts has the same table)
 *
 * The module's identity is u64 size, dev, ino, mtime (ns), ctime (ns) of
 * the opened file and u64 flags: 1 (UNSETTLED) when its ctime is less than
 * SETTLE_NS before kwwasi opened it. The host keeps compiled modules by the
 * SHA-256 of their bytes and maps the settled identities it was sent to
 * those, for this machine only; so a program run again is not sent again,
 * and the module is read in CHUNK pieces, never held whole here. A
 * replacement changes the inode, an in-place rewrite the ctime, but only
 * by the file system's timestamp granularity (the initramfs's is a clock
 * tick, and a rewrite within one keeps it): so, as git does for racily
 * clean files, an identity counts only once its ctime is older than any
 * granularity (FAT's 2 s; a 9p mount's host file system's too), which also
 * covers a rewrite while kwwasi reads it. A host-side change of a file on a
 * 9p mount shows once the mount's attribute cache expires (1 s), as for
 * reading it.
 *
 * The program's realtime and monotonic clocks are this machine's: the host
 * keeps START's readings as offsets from its own monotonic clock and
 * answers clock calls itself (no request each), so they lag this side's by
 * at most START's delivery (wasi-exec.ts, programClock()), and a later
 * change of the guest's time (date -s) is not seen by a running program.
 * Its threads use the same offsets.
 *
 * stat results are u64 dev, ino, nlink, size, atime, mtime, ctime (ns),
 * then u32 mode. READDIR answers WASI dirents (u64 d_next, u64 d_ino, u32
 * d_namlen, u8 d_type, 3 bytes padding, name), cut at the asked length as
 * fd_readdir expects. Exit 0, the program's status, or 126 with
 * "kwwasi: what: error" on stderr when there is no host to run it or the
 * connection to it is lost (lost()). The host sends nothing on a
 * connection while a request is in flight there except EXIT, so a read,
 * write, accept, recv or send that may block waits for the connection too
 * (wait_ready()): a lost host ends this process even while it waits for
 * its stdin. One that cannot block (a
 * directory, a regular file on a disk, tmpfs or 9p file system, /dev/null
 * and the like: may_block()) skips that wait, as pread and pwrite always
 * did.
 *
 * Each request costs as few system calls as it can, because each is slow
 * under emulation: a frame is sent with one send() (its header is kept in
 * front of the payload) and received with one recv() when it has arrived
 * whole, into buffers kept from one request to the next (rx, out), and the
 * program's data is read and written in place there, never copied.
 */
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <poll.h>
#include <pthread.h>
#include <sched.h>
#include <semaphore.h>
#include <signal.h>
#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/epoll.h>
#include <sys/eventfd.h>
#include <sys/file.h>
#include <sys/ioctl.h>
#include <sys/ipc.h>
#include <sys/mman.h>
#include <sys/msg.h>
#include <sys/resource.h>
#include <sys/sem.h>
#include <sys/signalfd.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/statfs.h>
#include <sys/syscall.h>
#include <sys/sysinfo.h>
#include <sys/sysmacros.h>
#include <sys/timerfd.h>
#include <sys/uio.h>
#include <sys/wait.h>
#include <termios.h>
#include <time.h>
#include <unistd.h>
#include <linux/capability.h>
#include <linux/futex.h>
#include <linux/vm_sockets.h>
#include <net/if.h>
#include "kwconnect.h"

#define KWWASI_PORT 1021
#define KWWASI_VERSION 12
#define MAX_FRAME (64u << 20)
#define CHUNK (256u << 10)
#define SETTLE_NS 2000000000ull
#define UNSETTLED 1
/* EXTEND's flag (the top). */
#define EXTEND_PATHS 1
/* A frame's header: u32 op, u32 payload length. */
#define HDR 8
/* The program's token (MODULE), which THREAD frames carry. */
#define TOKEN 16
/* rx's size to start with (it grows to the largest frame), and the most rx and out keep between requests. */
#define RX_MIN (4u << 10)
#define KEEP (4u << 20)
/* The most argument bytes (in and out together) one R_SYSCALL or R_SPAWN_PROC carries (wasi-program.ts LINUX_MAX). */
#define LINUX_MAX (1u << 20)
/* The most control bytes a sendmsg or recvmsg has here (253 descriptors, the kernel's limit, take 1032). */
#define CONTROL_MAX 4096
/* The most groups a spawned process is given (the kernel's NGROUPS_MAX). */
#define GROUPS_MAX 65536
/* How long a wait for a file lock sleeps between two tries, at most. */
#define LOCK_NS 20000000

/* A signal's bit in a mask, and those of the signals that libc keeps for itself (32 to 34), which must not be blocked: setuid() signals each thread with one. */
#define BIT(sig) (1ull << ((sig) - 1))
#define LIBC_SIGS (BIT(32) | BIT(33) | BIT(34))
#define SIGSYNCCALL 34
/* How many real-time signals are kept beside the first of each (wasi-program.ts LIMITS). */
#define NOTES_MAX 128
#ifndef AT_EXECVE_CHECK
#define AT_EXECVE_CHECK 0x10000
#endif

enum {
	OP_START = 1,
	OP_REPLY = 2,
	OP_EXIT = 3,
	OP_MODULE = 4,
	OP_DATA = 5,
	OP_END = 6,
	OP_THREAD = 7,
	OP_EXTEND = 8,
	EV_SIGNAL = 9,
	EV_NOTED = 11,
	OP_FORKED = 10,
	R_READ = 16,      /* u32 fd, u32 len -> bytes */
	R_PREAD = 17,     /* u32 fd, u32 len, u64 off -> bytes */
	R_WRITE = 18,     /* u32 fd, bytes -> u32 n */
	R_PWRITE = 19,    /* u32 fd, u64 off, bytes -> u32 n */
	R_SEEK = 20,      /* u32 fd, u32 whence, i64 off -> u64 pos */
	R_CLOSE = 21,     /* u32 fd */
	R_FSTAT = 22,     /* u32 fd -> stat */
	R_FDSTAT = 23,    /* u32 fd -> u32 mode, u32 open flags, u32 whether it can seek, u32 SO_TYPE (0: not a socket) */
	R_SETFL = 24,     /* u32 fd, u32 flags (O_APPEND, O_NONBLOCK; O_DSYNC, O_SYNC only as they are) */
	R_OPENAT = 25,    /* u32 dirfd, u32 flags, path -> u32 fd */
	R_STATAT = 26,    /* u32 dirfd, u32 at flags, path -> stat */
	R_READDIR = 27,   /* u32 fd, u32 len, u64 cookie -> WASI dirents */
	R_MKDIRAT = 28,   /* u32 dirfd, path */
	R_UNLINKAT = 29,  /* u32 dirfd, u32 at flags, path */
	R_RENAMEAT = 30,  /* u32 olddirfd, u32 newdirfd, string old, string new */
	R_READLINKAT = 31, /* u32 dirfd, path -> bytes */
	R_SYMLINKAT = 32, /* u32 dirfd, string target, string path */
	R_FTRUNCATE = 33, /* u32 fd, u64 size */
	R_FSYNC = 34,     /* u32 fd, u32 datasync */
	R_UTIMENS = 35,   /* u32 dirfd, u32 at flags, i64 atime, i64 mtime (ns; -1 now, -2 omit), path ("": the fd) */
	R_LINKAT = 36,    /* u32 olddirfd, u32 newdirfd, u32 at flags, string old, string new */
	R_POLL = 37,      /* i32 timeout ms, u32 n, n x (u32 fd, u32 events) -> n x u32 revents */
	R_RENUMBER = 38,  /* u32 from, u32 to */
	R_ACCEPT = 39,    /* u32 fd, u32 flags (O_NONBLOCK) -> u32 fd */
	R_RECV = 40,      /* u32 fd, u32 len, u32 WASI riflags (1 peek, 2 waitall) -> u32 WASI roflags (1 truncated), bytes */
	R_SEND = 41,      /* u32 fd, u32 WASI siflags (none), bytes -> u32 n */
	R_SHUTDOWN = 42,  /* u32 fd, u32 WASI sdflags (1 read, 2 write) */
	R_SPAWN = 43,     /* u32 start argument -> u32 tid (its THREAD came on a connection of its own) */
	R_ALLOCATE = 44,  /* u32 fd, u64 offset, u64 len (posix_fallocate: fallocate mode 0) */
	/* Only after OP_EXTEND (the POSIX and Linux modules), else ENOSYS. */
	R_SYSCALL = 45,   /* u32 nr, u32 n, n x (u32 kind, u32 len, u64 value; kind 0 with a len: a NULL buffer), the in and inout bytes -> i64 result, per out and inout u32 len, bytes */
	R_SPAWN_PROC = 46, /* a process (not R_SPAWN's thread): read_plan(), do_spawn_proc() -> u32 pid */
	R_SIGACTION = 47, /* u32 signal, u32 0 default, 1 ignore, 2 catch, u32 PP_SA_* */
	R_SIGTAKE = 48,   /* u64 mask -> u64 the caught signals in it that were not taken (bit n-1: signal n), u64 those left */
	R_SIGFD = 49,     /* -> u32 fd, readable while a caught signal is not taken */
	R_HAS_SYSCALL = 50, /* u32 nr, u32 cmd (an ioctl's or fcntl's) -> nothing, or ENOSYS: R_SYSCALL does not do it */
	R_EXEC = 51,      /* another program in this process: read_plan(), do_exec() -> no REPLY but for one that failed */
	R_SETIDS = 52,    /* u32 what, u32 a, b, c (0 setuid(a), 1 setgid(a), 2 setresuid(a, b, c), 3 setresgid(a, b, c)), or u32 4, u32 n, n x u32 group (setgroups) */
	R_SIGMASK = 53,   /* u32 how (0 block, 1 unblock, 2 set), u64 mask -> u64 this thread's mask before */
	R_START_SIGNALS = 54, /* -> u64 the signals that were blocked at the start, u64 those that were ignored */
	R_SIGQUEUE = 55,  /* i32 pid, u32 signal, i32 value */
	R_SIGWAIT = 56,   /* u64 mask, u64 ns (~0: for ever) -> one caught signal in it (struct note, which is struct pp_siginfo); ETIMEDOUT when the time is up */
	R_RLIMIT = 57,    /* u32 a limit of Linux's (RLIMIT_*), u32 1: set it to u64 soft, u64 hard -> u64 soft, u64 hard */
	R_WAIT = 58,      /* u32 PP_P_*, i32 id, u32 PP_WAIT_* -> struct status (struct pp_status) */
	R_OPEN = 59,      /* u32 dirfd, u32 flags (this architecture's; O_PATH: open_file()), u32 mode, path with its NUL -> u32 fd */
	R_FDFLAGS = 60,   /* u32 fd, u32 1: set them to u32 PD_FD_* -> u32 the flags */
	R_LIMIT = 61,     /* u32 PP_LIMIT_PROCESSES, _PROCESSORS or _MEMORY -> u64 */
	R_THREAD_KILL = 64, /* i32 tid, u32 signal (0: only looks whether there is that thread) */
	R_THREAD_INTERRUPT = 65, /* i32 tid */
	R_THREAD_WAIT = 66, /* u32 the word's address, u32 how many wakes there were before it was looked at, u64 ns (~0: for ever) */
	R_THREAD_WAKE = 67, /* u32 the word's address, u32 the most to wake, u32 which wake this is -> u32 how many were woken */
	R_THREAD_CPU = 68, /* i32 tid -> u64 ns of CPU time here */
	R_THREAD_SCHED = 69, /* i32 tid (0: the caller), u32 1: set it to u32 PP_SCHED_*, i32 priority -> u32 policy, i32 priority */
	R_THREAD_END = 70, /* the calling thread is over, but for the wakes that this connection may still ask for */
	/* Processes. */
	R_SIGACCEPT = 112, /* as R_SIGWAIT, but also one that this thread holds back, whatever is made of it */
	R_TIMER_CREATE = 113, /* u32 WASI's clock (3: this thread's), u32 signal, i32 value -> u32 timer */
	R_TIMER_DELETE = 114, /* u32 timer */
	R_TIMER_SET = 115, /* u32 timer, u32 1: `ns` is a moment, u64 ns, u64 interval, u64 the program's wall clock now, u64 its monotonic one -> u64 ns that were left, u64 interval */
	R_TIMER_GET = 116, /* u32 timer -> u64 ns left, u64 interval */
	R_TIMER_OVERRUN = 117, /* u32 timer -> u32 */
	R_CPU = 118,      /* u64 what the program computed so far (ns), u64 this thread of it, u32 1: what was done here for them is in both -> u64, u64 the same with what was done here for them; sends the signals of the timers by those clocks */
	R_CLOCK_SET = 119, /* u64 ns -> i64 how far the wall clock is ahead of the monotonic one */
	R_POLL_WALL = 120, /* i64 timeout ns (-1: none), i64 ns until a moment of the wall clock, u32 n, n x (u32 fd, u32 events) -> u32 1: that moment has come, i64 as R_CLOCK_SET, n x u32 revents */
	R_SIGHEARD = 121, /* -> u32 1: a caught signal is noted that this thread was to hear of (EV_SIGNAL) */
	/* From here on, numbers by section of posix.h: 64 to 79 threads, 80 to 95 ipc, 96 to 111 sockets, 112 to 127 processes, 128 to 143 descriptors. */
	R_IPC_LIMIT = 80,  /* u32 PI_LIMIT_* -> u64 */
	R_MQ_OPEN = 81,    /* u32 O_* flags, u32 mode, u32 maxmsg, u32 msgsize, name with its slash and its NUL -> u32 fd */
	R_IPC_UNLINK = 82, /* u32 0 a queue, 1 a semaphore, name as above */
	R_MQ_SEND = 83,    /* u32 fd, u32 priority, u64 deadline (ns since 1970, ~0: none), u32 len, bytes (none if they are more than IPC_BYTES) */
	R_MQ_RECEIVE = 84, /* u32 fd, u32 room, u64 deadline -> u32 priority, bytes */
	R_MQ_ATTR = 85,    /* u32 fd, u32 1: set u32 O_NONBLOCK or 0 -> u32 O_NONBLOCK or 0, u32 maxmsg, u32 msgsize, u32 messages in it */
	R_MQ_NOTIFY = 86,  /* u32 fd, u32 signal (0: none is sent, ~0: ask no more), i32 value */
	R_SEM_OPEN = 87,   /* u32 O_CREAT, O_EXCL, u32 mode, u32 value, name as above -> u32 its number */
	R_SEM = 88,        /* u32 number, u32 0 close, 1 post, 2 look -> u32 value (0 but for the last) */
	R_SEM_WAIT = 89,   /* u32 number, u32 1: do not wait, u64 deadline */
	R_IPC_GET = 90,    /* u32 0 a queue, 1 a set, u32 key, u32 count (a set's), u32 IPC_CREAT, IPC_EXCL, u32 mode -> u32 id */
	R_MSGSND = 91,     /* u32 id, i32 type, u32 1: do not wait, u32 len, bytes (as R_MQ_SEND's) */
	R_MSGRCV = 92,     /* u32 id, i32 type, u32 room, u32 IPC_NOWAIT, MSG_NOERROR, MSG_EXCEPT -> i32 type, bytes */
	R_IPC_CTL = 93,    /* u32 0 a queue, 1 a set, u32 id, u32 PI_RMID, PI_SET or PI_STAT, for PI_SET u32 uid, gid, mode, qbytes -> for PI_STAT struct pi_msqid or pi_semid */
	R_SEMOP = 94,      /* u32 id, u32 count, u64 timeout (ns, ~0: none), count x (u32 num, i32 op, u32 flags: struct pi_sembuf; fewer if they are too many) */
	R_SEMVAL = 95,     /* u32 id, u32 num, u32 1 -> struct pi_sem; or 0, u32 count, count x u32 value (fewer if they are too many): set them */
	/* The sockets' (do_sock_*()); addresses and flags are struct sockaddr's and MSG_*. */
	R_SOCK_ADDR = 96, /* u32 0 bind, 1 connect, u32 fd, an address */
	R_SOCK_ACCEPT = 97, /* u32 fd, u32 1: the new one is O_NONBLOCK -> u32 fd, u32 the address's length, the address */
	R_SOCK_SEND = 98, /* u32 fd, u32 flags, u32 1: goes on after bytes that were sent, u32 how many bytes there are with those of later requests, u32 the address's length (0: none), u32 n, the address, n x i32 fd to pass, bytes -> u32 n */
	R_SOCK_RECV = 99, /* u32 fd, u32 flags, u32 1: goes on after bytes that came, u32 room, i32 room for descriptors (-1: recvfrom()) -> u32 n, u32 flags, u32 the address's length, u32 descriptors, the address, the descriptors, bytes */
	R_SOCK_MARK = 100, /* u32 fd -> u32 sockatmark() */
	R_SOCK_BACKLOG = 101, /* -> u64 the longest that listen() takes */
	R_INTERFACES = 102, /* -> per interface u32 its number, its name in 16 bytes */
	R_FORK = 126,     /* -> u32 the child's pid; its FORKED came on a connection of its own */
	R_PPOLL = 128,    /* u32 n, u64 ns (~0: for ever), u32 1: with u64 mask (else 0), n x struct pollfd -> u32 how many are ready, n x u16 revents */
	R_LISTENERS = 129, /* -> bytes: "ADDRESS:PORT\n" for each address at which the machine listens for TCP */
	R_READ_ON = 130,  /* u32 fd, u32 len, u64 offset (~0: where the file is) -> bytes: a read goes on whose request got all that it had room for, but not where it would wait */
	R_WRITE_ON = 131, /* u32 fd, u64 offset as above, bytes -> u32 count: a write goes on after a request that wrote all of its bytes. What ends it is no error, nor SIGXFSZ */
};

/*
 * The connection this thread serves, one request at a time: the program's
 * (main()), or one wasm thread's (wasm_thread(), thread_conn). Per thread,
 * as is what came on it (rx) and host_spoke, so a single-threaded program
 * pays nothing for threads.
 */
static __thread int sock = -1, thread_conn;
/* The program's token, from MODULE. */
static uint8_t token[TOKEN];
/* The program's "/" while its paths are resolved (resolve()), else -1; and "/" for those that go there. */
static int virt_fd = -1, root_fd = -1;
/* KWWASI_CWD: undecided collisions go to "/" ("root"); warn about the first one (unset); no guessing ("cwd"). */
static int prefer_root, warn_collision, strict_cwd;

/*
 * kwwasi's own descriptors (its connections, "/", the module, sig_ev), which
 * the program may not name (own_fd()). They start at 512, but a program
 * with that many open gets some of its own there too.
 */
#define OWN_MAX 65536
static _Atomic uint8_t own[OWN_MAX];

static int own_fd(int fd)
{
	return fd >= 0 && fd < OWN_MAX && own[fd];
}

/* What to poll() for a descriptor the program names: one that is not open (POLLNVAL) for kwwasi's own. */
static int poll_fd(int fd)
{
	return own_fd(fd) ? INT32_MAX : fd;
}

/* The program imports the POSIX or the Linux module (OP_EXTEND). */
static int extended;
/* It started a wasm thread, or catches a signal: its first connection's idle wait watches sig_ev too (idle()), as each other thread's does its own eventfd. */
static _Atomic int threaded, sig_on;
/*
 * SIGCHLD does not wake a wait for a child (chld_nap()): it is ignored, or the
 * kernel reaps the children (PP_SA_NOCLDWAIT); none comes for one that stops
 * (PP_SA_NOCLDSTOP); or it is blocked in this thread.
 */
static _Atomic int chld_ignored, chld_nostop;
static __thread int chld_blocked;
/* The signals that were blocked when this process started (extend()). */
static uint64_t mask0;
/* This thread is do_exec()'s, whose descriptors may be the new program's already: on_signal() writes to none. */
static __thread int in_exec;
/* The signals the program catches, and those that came and that it has not taken (R_SIGTAKE); bit n-1 is signal n. */
static _Atomic uint64_t sig_caught, sig_pending;
/* Those of sig_pending that have ended no call yet: the next that would wait is EINTR (wait_fds()), but not for those in sig_quiet (do_sigwait()). */
static _Atomic uint64_t sig_new;
static __thread uint64_t sig_quiet;
/*
 * The program's threads: the first one, and each of wasm_thread()'s until it
 * is over. The list changes with threads_lock held, which no handler takes;
 * under it a thread's tid is one of this process.
 */
struct thread {
	struct thread *next;
	int tid;
	_Atomic int ev;          /* an eventfd as sig_ev, for one that is not the first (thread_ev()), or -1 */
	_Atomic int interrupted; /* R_THREAD_INTERRUPT: the next call that would wait is EINTR */
	/*
	 * The caught signals that were sent to it and not to the process
	 * (R_THREAD_KILL), which it alone finds; and, if it is not the first, those
	 * of these and of sig_pending that are to end a call of its (sig_new is
	 * the first one's). Both change as sig_pending does.
	 */
	_Atomic uint64_t own, fresh;
	/* Those of both that it was to hear of, whether they have ended a call or not (R_SIGHEARD); also the first one's. */
	_Atomic uint64_t heard;
	_Atomic int untold; /* what its host is not told yet (tell()) */
	int over;           /* thread_over() was here */
	/* The word it waits for (R_THREAD_WAIT; 0: none, or it was woken), and when it began, against the others. */
	_Atomic uint32_t word;
	uint64_t since;
	/* What R_THREAD_SCHED set, if it did. */
	int told, policy, priority;
};
/* `untold`: a caught signal was noted, and that thread hears of it. */
enum { UNTOLD_NOTED = 1, UNTOLD_HEARD = 2 };
static struct thread first_thread = { .ev = -1 };
static struct thread *threads = &first_thread;
static __thread struct thread *me = &first_thread;
static pthread_mutex_t threads_lock = PTHREAD_MUTEX_INITIALIZER;
/* The signals that the first thread blocks, all once it is over: another one hears of those that the kernel gives it (on_signal()). */
static _Atomic uint64_t first_blocks;
static void thread_over(void);
/*
 * What is known of each signal in sig_pending (R_SIGWAIT), in the order they
 * came: at least one of each, and of a real-time one those after it, up to
 * NOTES_MAX in all. These, sig_pending and sig_new change with notes_busy
 * held, which on_signal() takes too: with every signal blocked, so that no
 * handler waits for the thread that it interrupted.
 */
static struct note { /* struct pp_siginfo */
	uint32_t sig, code;
	int32_t pid;
	uint32_t uid;
	int32_t value;
	uint32_t state, status;
	int32_t timer;
	uint32_t overrun;
} notes[1024];
static int n_notes;
/* Which thread each was sent to, 0 for the process; and how many bits there are in all threads' `own`. */
static int note_for[sizeof(notes) / sizeof(*notes)], n_own;
static atomic_flag notes_busy = ATOMIC_FLAG_INIT;
enum { SI_IS_OTHER, SI_IS_USER, SI_IS_QUEUE, SI_IS_TIMER, SI_IS_CHILD, SI_IS_MESGQ }; /* struct pp_siginfo's code */
enum { CHILD_EXITED = 1, CHILD_KILLED, CHILD_STOPPED, CHILD_CONTINUED }; /* PP_EXITED ... */
/* An eventfd that on_signal() writes: a poll() that includes it misses no signal. */
static int sig_ev = -1;
/*
 * pp_timer_create()'s timers, by their number. One by the wall clock or the
 * monotonic one is the kernel's (kid), which does all that a signal's
 * being blocked or ignored means for it, and takes it away at an exec. One by
 * CPU time is kept here (kid -1), as only the host knows what the program
 * computes, and tells it with R_CPU (do_cpu()). The signal of either carries
 * timer_mark(), not `value`. All this changes with notes_busy held (hold()).
 */
#define TIMERS_MAX 256 /* wasi-program.ts LIMITS */
static struct timer {
	int used, kid, real; /* real: by the wall clock */
	uint32_t gen, sig; /* gen: of those that had this number */
	int32_t value;
	uint32_t unheard, last; /* how often it went off beside the signal that waits here, and beside the last that was taken */
	uint64_t every;
	uint64_t skipped; /* the kernel's: went off meanwhile without a signal (went_off()) */
	/* By CPU time: */
	int thread;       /* a thread's, not the process's */
	pid_t tid;        /* that thread, -1 when it has ended */
	uint64_t at, now; /* when it goes off next (0: not), and what its clock was last */
	int fresh;        /* `at` counts from what the thread will tell first */
	int sent;         /* it has sent a signal */
} timers[TIMERS_MAX];
/* How many of them go by CPU time, and what the process's was last. */
static _Atomic int cpu_timers;
static uint64_t process_cpu;
/* si_code of those timers' signals: one that is nobody's (the kernel takes any below 0 from a process for itself). */
#define SI_CPUTIMER (-100)
/* Unheard, a timer with a shorter interval than this (ns) goes off once in as long: its signals would leave this process no time for anything else. */
#define TIMER_PACE 1000000
/* The eventfd behind R_SIGFD's descriptors, once there is one: readable while sig_pending is not 0. */
static _Atomic int sig_fd = -1;
/* Held by what takes signals or makes sig_fd (any thread), never by on_signal(). */
static pthread_mutex_t sig_lock = PTHREAD_MUTEX_INITIALIZER;

static void die(const char *what)
{
	fprintf(stderr, "kwwasi: %s: %s\n", what, strerror(errno));
	exit(126);
}

/* Growable output buffer. */
struct buf {
	uint8_t *p;
	size_t len, cap;
};

/* Room for `size` bytes in all. */
static void breserve(struct buf *b, size_t size)
{
	if (size > b->cap) {
		size_t cap = b->cap ? b->cap : 256;

		while (cap < size)
			cap *= 2;
		b->p = realloc(b->p, cap);
		if (!b->p) {
			errno = ENOMEM;
			die("realloc");
		}
		b->cap = cap;
	}
}

static void *bspace(struct buf *b, size_t n)
{
	breserve(b, b->len + n);
	b->len += n;
	return b->p + b->len - n;
}

/* Drop a buffer that grew beyond KEEP (an unusually large request), so it does not stay with this process. */
static void btrim(struct buf *b)
{
	if (b->cap > KEEP) {
		free(b->p);
		*b = (struct buf){ 0 };
	}
}

static void bput(struct buf *b, const void *p, size_t n)
{
	memcpy(bspace(b, n), p, n);
}

static void bu32(struct buf *b, uint32_t v)
{
	bput(b, &v, 4); /* the guest is little-endian */
}

static void bu64(struct buf *b, uint64_t v)
{
	bput(b, &v, 8);
}

static void bstr(struct buf *b, const char *s)
{
	bu32(b, strlen(s));
	bput(b, s, strlen(s));
}

/* What came from the host: rx.p[rx_at, rx.len) is not used yet (it came with the frame before it). */
static __thread struct buf rx;
static __thread size_t rx_at;

/*
 * The connection to the host is gone (err: why, 0 for an orderly close):
 * the host ended the program (its machine stopped, or it was killed
 * there), or this machine was restored from a snapshot, which keeps no
 * running WASI program (the kernel resets every vsock connection the host
 * does not keep).
 */
static void lost(int err)
{
	/* A wasm thread's connection ends this thread only: the host closes it when that thread returned, and the program's decides the rest. */
	if (thread_conn) {
		thread_over();
		own[sock] = 0;
		close(sock);
		free(rx.p);
		rx = (struct buf){ 0 };
		pthread_exit(NULL);
	}
	if (err)
		fprintf(stderr, "kwwasi: lost the connection to the host (%s): the host ended the program, "
			"or the machine was restored from a snapshot, which does not keep running WASI programs\n", strerror(err));
	else
		fprintf(stderr, "kwwasi: the host closed the connection\n");
	exit(126);
}

/* Has the host sent more than the frames taken so far? */
static int rx_pending(void)
{
	return rx_at < rx.len;
}

/* Read from the host until rx holds `want` bytes, taking whatever else has come too; -1 at the connection's end (errno, 0 for an orderly close). */
static int rx_fill(size_t want)
{
	breserve(&rx, want > RX_MIN ? want : RX_MIN);
	while (rx.len < want) {
		ssize_t r = recv(sock, rx.p + rx.len, rx.cap - rx.len, 0);

		if (r < 0 && errno == EINTR)
			continue;
		if (r == 0)
			errno = 0; /* an orderly close */
		if (r <= 0)
			return -1;
		rx.len += r;
	}
	return 0;
}

/* The program ended on the host (an EXIT frame's payload): its message to stderr, its status. */
static void host_exit(const uint8_t *payload, uint32_t len)
{
	uint32_t code = 1;

	if (len >= 4)
		memcpy(&code, payload, 4);
	if (len > 4)
		fprintf(stderr, "%.*s\n", (int)(len - 4), payload + 4);
	exit(code & 0xff);
}

/* The next frame from the host: op and payload length in h, and its payload (valid until the next call). */
static void idle(void);
static int high(int fd, int at);

static uint8_t *recv_frame(uint32_t h[2])
{
	if (rx_at == rx.len) {
		btrim(&rx);
		rx.len = rx_at = 0;
	} else if (rx_at) {
		memmove(rx.p, rx.p + rx_at, rx.len - rx_at);
		rx.len -= rx_at;
		rx_at = 0;
	}
	if (rx.len < HDR && (thread_conn ? extended && !me->over : threaded || sig_on))
		idle();
	if (rx_fill(HDR))
		lost(errno);
	memcpy(h, rx.p, HDR);
	if (h[1] > MAX_FRAME) {
		fprintf(stderr, "kwwasi: oversized frame from the host\n");
		exit(126);
	}
	if (rx_fill(HDR + h[1]))
		lost(errno);
	rx_at = HDR + h[1];
	return rx.p + HDR;
}

/*
 * A send to the host failed (err). When the host ended the program while
 * a request was in flight (its worker failed), it sent EXIT and then shut
 * the connection: exit as it said. Else the connection is lost.
 */
static void send_failed(int err)
{
	for (;;) {
		ssize_t r;

		while (rx.len - rx_at >= HDR) {
			uint32_t h[2];

			memcpy(h, rx.p + rx_at, HDR);
			if (h[1] > MAX_FRAME)
				lost(err);
			if (h[1] > rx.len - rx_at - HDR)
				break;
			if (h[0] == OP_EXIT)
				host_exit(rx.p + rx_at + HDR, h[1]);
			rx_at += HDR + h[1];
		}
		breserve(&rx, rx.len + RX_MIN);
		r = recv(sock, rx.p + rx.len, rx.cap - rx.len, MSG_DONTWAIT);
		if (r < 0 && errno == EINTR)
			continue;
		if (r <= 0)
			break;
		rx.len += r;
	}
	lost(err);
}

/* Set when the host sent a frame while a request was in flight (wait_ready()): that request gets no reply. */
static __thread int host_spoke;

static void send_all(const void *p, size_t n);

static void notes_lock(void)
{
	/* Not sched_yield(): a thread with a real-time policy (pp_setscheduler()) would never let the other one go on. */
	while (atomic_flag_test_and_set(&notes_busy))
		nanosleep(&(struct timespec){ .tv_nsec = 20000 }, NULL);
}

static void notes_unlock(void)
{
	atomic_flag_clear(&notes_busy);
}

/*
 * SIGXFSZ and SIGPIPE, which the kernel sends to the thread whose call was
 * refused as if the process had sent it with kill(): those that may come so
 * now, in a call that can raise them, or that did and are still blocked (serve_call()).
 */
#define CALL_SIGS (1ull << (SIGXFSZ - 1) | 1ull << (SIGPIPE - 1))
static __thread volatile uint64_t by_kernel;

/* A CLD_* as struct pp_status and pp_siginfo have it. */
static uint32_t child_state(int code)
{
	return code == CLD_EXITED ? CHILD_EXITED : code == CLD_KILLED || code == CLD_DUMPED ? CHILD_KILLED : code == CLD_CONTINUED ? CHILD_CONTINUED : CHILD_STOPPED;
}

/* What the signal of timer `i` carries, by which timer_of() knows it, or that another has its number now. */
static int timer_mark(int i)
{
	return (int)(timers[i].gen << 8 | (uint32_t)i);
}

static int timer_of(int mark)
{
	int i = mark & (TIMERS_MAX - 1);

	return timers[i].used && timer_mark(i) == mark ? i : -1;
}

/* n + m, as an overrun is counted. */
static uint32_t add_overrun(uint64_t n, uint64_t m)
{
	return n + m < INT32_MAX ? n + m : INT32_MAX;
}

static int timer_noted(int i)
{
	for (int j = 0; j < n_notes; j++)
		if (notes[j].timer == i)
			return 1;
	return 0;
}

/* A signal of the kernel's timer `t` came while one of it is noted: counted, as the kernel counts those of one that is blocked. */
static void went_off(struct timer *t, const struct note *n)
{
	t->unheard = add_overrun(t->unheard, 1ull + n->overrun);
	if (t->every && t->every < TIMER_PACE) {
		struct itimerspec it = { .it_interval.tv_nsec = t->every };

		t->skipped = TIMER_PACE / t->every;
		it.it_value.tv_nsec = (t->skipped + 1) * t->every;
		syscall(SYS_timer_settime, t->kid, 0, &it, NULL);
	}
}

/* The signal in `n` is the program's now: what pp_timer_getoverrun() says of its timer. */
static void heard(struct note *n)
{
	if (n->timer < 0)
		return;
	n->overrun = timers[n->timer].last = timers[n->timer].unheard;
	timers[n->timer].unheard = 0;
}

/* What a signal's siginfo says, as struct pp_siginfo has it; `sig` 0 for that of a timer which is no more. With notes_busy held. */
static struct note note_of(int sig, const siginfo_t *si)
{
	struct note n = { .sig = sig, .timer = -1 };

	if (si->si_code == SI_TIMER || si->si_code == SI_CPUTIMER) {
		int i = timer_of(si->si_value.sival_int);
		struct timer *t = &timers[i < 0 ? 0 : i];

		if (i < 0)
			return (struct note){ 0 };
		n.timer = i;
		n.code = SI_IS_TIMER;
		n.value = t->value;
		if (t->kid >= 0) {
			n.overrun = add_overrun(si->si_overrun, t->skipped);
			t->skipped = 0;
		}
		return n;
	}
	if (sig == SIGCHLD && si->si_code > 0 && si->si_code != SI_KERNEL)
		n.code = SI_IS_CHILD;
	else if (si->si_code == SI_USER && (by_kernel & (1ull << (sig - 1))) && si->si_pid == getpid())
		by_kernel &= ~(1ull << (sig - 1));
	else if (si->si_code == SI_USER || si->si_code == SI_TKILL)
		n.code = SI_IS_USER;
	else if (si->si_code == SI_QUEUE)
		n.code = SI_IS_QUEUE;
	else if (si->si_code == SI_MESGQ)
		n.code = SI_IS_MESGQ;
	else if (sig == SIGALRM && si->si_code == SI_KERNEL) /* setitimer()'s */
		n.code = SI_IS_TIMER;
	if (n.code == SI_IS_CHILD || n.code == SI_IS_USER || n.code == SI_IS_QUEUE || n.code == SI_IS_MESGQ) {
		n.pid = si->si_pid;
		n.uid = n.pid ? si->si_uid : 0;
	}
	if (n.code == SI_IS_QUEUE || n.code == SI_IS_MESGQ)
		n.value = si->si_value.sival_int;
	if (n.code == SI_IS_CHILD) {
		n.state = child_state(si->si_code);
		n.status = si->si_status;
	}
	return n;
}

/* A signal the program catches, or a child's end (extend()): note it, and wake whichever poll() waits. Every signal is blocked (catch()). */
static void on_signal(int sig, siginfo_t *si, void *context)
{
	int e = errno;
	uint64_t one = 1, bit = 1ull << (sig - 1);

	(void)context;
	if (sig_caught & bit) {
		/* One for this thread alone (R_THREAD_KILL), or for the process: that is the first thread's to hear of, unless it blocks it. */
		int alone = si->si_code == SI_TKILL, here = thread_conn && (alone || (first_blocks & bit));
		_Atomic uint64_t *to = alone ? &me->own : &sig_pending;
		struct note n;
		int again;

		notes_lock();
		n = note_of(sig, si);
		again = n.timer >= 0 && timer_noted(n.timer);
		if (again)
			went_off(&timers[n.timer], &n);
		if (!n.sig || again) {
			notes_unlock();
			errno = e;
			return;
		}
		if (n_notes < (int)(sizeof(notes) / sizeof(*notes)) &&
			(!(*to & bit) || (sig > SIGSYNCCALL && n_notes - __builtin_popcountll(sig_pending) - n_own < NOTES_MAX))) {
			if (n.timer >= 0 && timers[n.timer].kid >= 0)
				timers[n.timer].unheard = n.overrun;
			note_for[n_notes] = alone ? me->tid : 0;
			notes[n_notes++] = n;
			if (alone && !(*to & bit))
				n_own++;
			*to |= bit;
		}
		if (*to & bit) {
			struct thread *hears = here ? me : &first_thread;

			*(here ? &me->fresh : &sig_new) |= bit;
			hears->heard |= bit;
			hears->untold |= UNTOLD_NOTED | UNTOLD_HEARD;
			if (!alone)
				first_thread.untold |= UNTOLD_NOTED;
		}
		notes_unlock();
		if (here && me->ev >= 0)
			(void)!write(me->ev, &one, sizeof(one));
		if (sig_fd >= 0 && !in_exec)
			(void)!write(sig_fd, &one, sizeof(one));
	}
	if (!in_exec)
		(void)!write(sig_ev, &one, sizeof(one));
	errno = e;
}

/* sigaction() to on_signal(). */
static int catch(int sig, int flags)
{
	struct sigaction sa = { .sa_sigaction = on_signal, .sa_flags = flags | SA_SIGINFO };

	sigfillset(&sa.sa_mask);
	return sigaction(sig, &sa, NULL);
}

/*
 * With sig_lock, after signals left sig_pending: sig_fd is readable only if
 * some are still there. One that comes before the read is seen after it.
 * The program shares the open file, and may have made it blocking.
 */
static void sig_sync(void)
{
	uint64_t n = 1;

	if (sig_fd < 0)
		return;
	if (!sig_pending && !n_own)
		(void)!syscall(SYS_preadv2, sig_fd, &(struct iovec){ &n, sizeof(n) }, 1, -1L, -1L, RWF_NOWAIT);
	n = 1;
	if (sig_pending || n_own)
		(void)!write(sig_fd, &n, sizeof(n));
}

/* Those of the caught signals that this thread may take, and those that are to end a call of its. */
static uint64_t sig_mine(void)
{
	return sig_pending | me->own;
}

static _Atomic uint64_t *sig_fresh(void)
{
	return thread_conn ? &me->fresh : &sig_new;
}

/* An eventfd that ends this thread's poll() for a signal, R_THREAD_INTERRUPT or R_THREAD_WAKE. Whoever writes it has said why before, and this thread looks for that once it is there. */
static int thread_ev(void)
{
	return thread_conn ? me->ev : sig_ev;
}

/* Make that of a new thread: 0 if there is no descriptor for it. */
static int thread_ev_made(void)
{
	int fd = eventfd(0, EFD_CLOEXEC | EFD_NONBLOCK), hi = fd < 0 ? -1 : fcntl(fd, F_DUPFD_CLOEXEC, 540);

	if (fd >= 0)
		close(fd);
	if (hi >= 0 && hi < OWN_MAX)
		own[hi] = 1;
	me->ev = hi;
	return hi >= 0;
}

/*
 * Tell the host of a signal that was noted since the last time and is not taken yet: EV_SIGNAL
 * for one that this thread hears of, and to the first one EV_NOTED for another's, which it may
 * take all the same.
 */
static void tell(void)
{
	int what = atomic_exchange(&me->untold, 0);

	if (what && sig_mine())
		send_all((uint32_t[2]){ what & UNTOLD_HEARD ? EV_SIGNAL : EV_NOTED, 0 }, HDR);
}

/* This thread's eventfd was readable: a program that computes makes no request, so the host is told now. */
static void announce(void)
{
	uint64_t n;

	(void)!read(thread_ev(), &n, sizeof(n));
	tell();
}

/* Wait for the next request, announcing the signals that come meanwhile. */
static void idle(void)
{
	struct pollfd p[2] = { { .fd = sock, .events = POLLIN }, { .fd = thread_ev(), .events = POLLIN } };

	do {
		p[0].revents = p[1].revents = 0;
		if (poll(p, 2, -1) < 0)
			continue;
		if (p[1].revents)
			announce();
	} while (!p[0].revents);
}

static int64_t mono_ns(void)
{
	struct timespec ts;

	clock_gettime(CLOCK_MONOTONIC, &ts);
	return ts.tv_sec * 1000000000ll + ts.tv_nsec;
}

/* What wait_fds()'s last -EINTR was for, on this thread; and that for a call which was done all the same: the next one that would wait ends. */
static __thread struct { uint64_t fresh; int interrupted; } ended;

static void not_ended(void)
{
	*sig_fresh() |= ended.fresh & sig_mine();
	me->interrupted |= ended.interrupted;
}

/*
 * poll() p[0, n) for `ns` (-1: for ever) together with the connection, so
 * that a program whose host went away does not keep this process waiting,
 * and this thread's eventfd (thread_ev()). p has room for two more.
 * The host sends nothing while a request is in flight, except EXIT for a
 * program that ended there. Returns how many are ready (0: the time is up),
 * or -errno: -EINTR, once, when a signal that this thread hears of has come, is
 * not taken yet and nothing is ready, or for R_THREAD_INTERRUPT; -ECANCELED when the host spoke (host_spoke: the
 * request is dropped, no reply).
 */
static int wait_fds(struct pollfd *p, int n, int64_t ns)
{
	int sig = extended;
	int64_t end = ns > 0 ? mono_ns() + ns : 0;

	p[n] = (struct pollfd){ .fd = sock, .events = POLLIN };
	if (sig)
		p[n + 1] = (struct pollfd){ .fd = thread_ev(), .events = POLLIN };
	/* It came with the request (recv_frame() takes what has arrived). */
	if (rx_pending()) {
		host_spoke = 1;
		return -ECANCELED;
	}
	for (;;) {
		int pending = sig && (me->interrupted || (*sig_fresh() & sig_mine() & ~sig_quiet)), ms = pending || !ns ? 0 : -1, last = !ns, k;

		if (!pending && ns > 0) {
			int64_t left = end - mono_ns();

			left = left > 0 ? (left + 999999) / 1000000 : 0;
			last = left <= INT32_MAX;
			ms = last ? left : INT32_MAX;
		}
		k = poll(p, n + 1 + sig, ms);
		if (k < 0 && errno == EINTR)
			continue;
		if (k < 0)
			return -errno;
		if (!k && last)
			return 0;
		if (p[n].revents) {
			char c;
			ssize_t r = recv(sock, &c, 1, MSG_PEEK | MSG_DONTWAIT);

			if (r > 0) {
				host_spoke = 1;
				return -ECANCELED;
			}
			if (r == 0 || (errno != EAGAIN && errno != EINTR))
				lost(r < 0 ? errno : 0);
			k--;
		}
		if (sig && p[n + 1].revents) {
			announce();
			k--;
		}
		if (k > 0)
			return k;
		if (pending) {
			ended.fresh = atomic_fetch_and(sig_fresh(), sig_quiet) & ~sig_quiet;
			ended.interrupted = atomic_exchange(&me->interrupted, 0);
			return -EINTR;
		}
	}
}

/*
 * Has a read or write of a terminal ended with EINTR for SIGTTIN or SIGTTOU,
 * which the program catches? The kernel sends them for one from the
 * background, and would again each time it is tried: so that EINTR is the
 * program's. Any other EINTR is not, and the call is tried again.
 */
static int tty_signal(void)
{
	const uint64_t bits = 1ull << (SIGTTIN - 1) | 1ull << (SIGTTOU - 1);

	/* Also one that this thread was given, and the first one is to hear of. */
	if (!((*sig_fresh() | sig_new) & sig_mine() & bits))
		return 0;
	sig_new &= ~bits;
	*sig_fresh() &= ~bits; /* it has ended this call */
	return 1;
}

/*
 * Before an operation that may block for long (a read or write of a
 * blocking pipe, tty or socket), wait until fd is ready (wait_fds()).
 * Returns 0 to go on with the operation, else the errno to answer. Or -1:
 * a read of a terminal that a program with one of the modules has in raw
 * mode with VMIN 0 (tcsetattr()) has nothing after VTIME, which
 * poll() does not tell, and ends so. Nor does poll() tell that such a
 * program is in the background of its terminal, where a read is SIGTTIN (or
 * EIO) at once, with input or without: a read of no bytes is that alone.
 * Neither is of a pseudoterminal's master, though that shows its terminal's
 * settings and foreground group.
 */
static int wait_ready(int fd, short events)
{
	struct pollfd p[3] = { { .fd = fd, .events = events } };
	int fl = fcntl(fd, F_GETFL), k;
	struct termios t;
	int64_t ns = -1;
	unsigned int pts;

	if (fl < 0 || (fl & O_NONBLOCK))
		return 0;
	if (extended && events == POLLIN && !tcgetattr(fd, &t) && ioctl(fd, TIOCGPTN, &pts)) {
		pid_t fg = tcgetpgrp(fd);

		if (fg > 0 && fg != getpgrp())
			while (read(fd, &t, 0) < 0)
				if (errno != EINTR || tty_signal())
					return errno;
		if (!(t.c_lflag & ICANON) && !t.c_cc[VMIN])
			ns = t.c_cc[VTIME] * 100000000ll;
	}
	k = wait_fds(p, 1, ns);
	if (!k)
		return -1;
	return k == -EINTR || k == -ECANCELED ? -k : 0;
}

/*
 * What a read or write of a program's descriptor can do, for may_block():
 * not known yet, it cannot block, it may, or it may and the descriptor is
 * a socket (written with send(), below). A descriptor's file never changes,
 * so this is kept until the program closes or replaces it.
 */
enum { KIND_UNKNOWN, KIND_NEVER, KIND_MAY, KIND_SOCK };
#define KINDS 512 /* kwwasi's own descriptors are at 512 and above */
static uint8_t kind[KINDS];
/* The descriptors that are close-on-fork (R_FDFLAGS): the flag is kept here alone. As many as fs.nr_open is, unless it was raised, and none that has the flag is at clofork_end or above. */
#define CLOFORK_MAX (1 << 20)
static _Atomic uint8_t clofork[CLOFORK_MAX];
static _Atomic int clofork_end;

/* The descriptor was closed, or is another file's now. */
static void forget_kind(int fd)
{
	if (fd >= 0 && fd < KINDS)
		kind[fd] = KIND_UNKNOWN;
	if (fd >= 0 && fd < CLOFORK_MAX && clofork[fd])
		clofork[fd] = 0;
}

/*
 * Can a read or write of fd block for long, so that wait_ready() must
 * watch the connection meanwhile? Not for a directory, /dev/null, zero,
 * full or urandom, or a regular file on a file system whose files are
 * always ready (poll() reports them so at once, which is all wait_ready()
 * would see); a regular file elsewhere (procfs's kmsg, tracefs's
 * trace_pipe, FUSE) may, as may pipes, ttys, sockets and other devices.
 */
static int fd_kind(int fd)
{
	struct stat st;
	struct statfs fs;
	int k = KIND_MAY;

	if (fd >= 0 && fd < KINDS && kind[fd])
		return kind[fd];
	if (fstat(fd, &st) < 0)
		return KIND_MAY; /* wait_ready() and the operation report it */
	if (S_ISSOCK(st.st_mode)) {
		k = KIND_SOCK;
	} else if (S_ISDIR(st.st_mode)) {
		k = KIND_NEVER;
	} else if (S_ISCHR(st.st_mode)) {
		/* drivers/char/mem.c: 3 null, 5 zero, 7 full, 9 urandom (not 8 random, 11 kmsg) */
		unsigned int mi = minor(st.st_rdev);

		if (major(st.st_rdev) == 1 && (mi == 3 || mi == 5 || mi == 7 || mi == 9))
			k = KIND_NEVER;
	} else if (S_ISREG(st.st_mode) && fstatfs(fd, &fs) == 0) {
		switch ((unsigned long)fs.f_type) {
		case 0x01021994: /* tmpfs */
		case 0x858458f6: /* ramfs (the initramfs) */
		case 0x0000ef53: /* ext2, ext3, ext4 */
		case 0x794c7630: /* overlayfs */
		case 0x01021997: /* 9p */
		case 0x73717368: /* squashfs */
		case 0xe0f5e1e2: /* erofs */
		case 0x00004d44: /* vfat */
		case 0x9123683e: /* btrfs */
		case 0x58465342: /* xfs */
		case 0x19800202: /* mqueue: a read is a line about the queue, and never waits, though poll() tells of messages */
			k = KIND_NEVER;
			break;
		}
	}
	if (fd >= 0 && fd < KINDS)
		kind[fd] = k;
	return k;
}

static int may_block(int fd)
{
	return fd_kind(fd) != KIND_NEVER;
}

static void send_all(const void *p, size_t n)
{
	const uint8_t *c = p;

	while (n) {
		ssize_t w = send(sock, c, n, MSG_NOSIGNAL);

		if (w < 0 && errno == EINTR)
			continue;
		if (w <= 0)
			send_failed(w < 0 ? errno : 0);
		c += w;
		n -= w;
	}
}

/* Start a frame in b: room for its header, which send_frame() fills in. */
static void bframe(struct buf *b)
{
	b->len = 0;
	bspace(b, HDR);
}

/* Send the frame begun in b with bframe(), header and payload with one send(). */
static void send_frame(uint32_t op, struct buf *b)
{
	uint32_t h[2] = { op, b->len - HDR };

	memcpy(b->p, h, HDR);
	send_all(b->p, b->len);
}

/* A request's payload, read front to back. */
struct req {
	const uint8_t *p, *end;
	int bad;
};

static uint32_t ru32(struct req *r)
{
	uint32_t v = 0;

	if (r->end - r->p < 4) {
		r->bad = 1;
		return 0;
	}
	memcpy(&v, r->p, 4);
	r->p += 4;
	return v;
}

static uint64_t ru64(struct req *r)
{
	uint64_t v = 0;

	if (r->end - r->p < 8) {
		r->bad = 1;
		return 0;
	}
	memcpy(&v, r->p, 8);
	r->p += 8;
	return v;
}

/* A string as a NUL-terminated copy (freed with the request). */
static char *rstr(struct req *r, char **owned)
{
	uint32_t n = ru32(r);
	char *s;

	if (r->bad || (size_t)(r->end - r->p) < n) {
		r->bad = 1;
		return "";
	}
	s = malloc(n + 1);
	memcpy(s, r->p, n);
	s[n] = 0;
	r->p += n;
	for (int i = 0; i < 2; i++)
		if (!owned[i]) {
			owned[i] = s;
			break;
		}
	return s;
}

/* The rest of the payload as a NUL-terminated path. */
static char *rrest(struct req *r, char **owned)
{
	size_t n = r->end - r->p;
	char *s = malloc(n + 1);

	memcpy(s, r->p, n);
	s[n] = 0;
	r->p = r->end;
	for (int i = 0; i < 2; i++)
		if (!owned[i]) {
			owned[i] = s;
			break;
		}
	return s;
}

static void put_stat(struct buf *b, const struct stat *st)
{
	bu64(b, st->st_dev);
	bu64(b, st->st_ino);
	bu64(b, st->st_nlink);
	bu64(b, st->st_size);
	bu64(b, (uint64_t)st->st_atim.tv_sec * 1000000000u + st->st_atim.tv_nsec);
	bu64(b, (uint64_t)st->st_mtim.tv_sec * 1000000000u + st->st_mtim.tv_nsec);
	bu64(b, (uint64_t)st->st_ctim.tv_sec * 1000000000u + st->st_ctim.tv_nsec);
	bu32(b, st->st_mode);
}

/*
 * Open flags cross the connection with their asm-generic values, whatever
 * the guest's architecture uses (arm64 has its own O_DIRECTORY and
 * O_NOFOLLOW). The access mode is the low two bits everywhere.
 */
static const struct { int wire, flag; } open_flags[] = {
	{ 0x40, O_CREAT }, { 0x80, O_EXCL }, { 0x200, O_TRUNC }, { 0x400, O_APPEND },
	{ 0x800, O_NONBLOCK }, { 0x1000, O_DSYNC }, { 0x101000, O_SYNC },
	{ 0x10000, O_DIRECTORY }, { 0x20000, O_NOFOLLOW },
};

static int flags_from_wire(int wire)
{
	int fl = wire & O_ACCMODE;

	for (size_t i = 0; i < sizeof(open_flags) / sizeof(*open_flags); i++)
		if ((wire & open_flags[i].wire) == open_flags[i].wire)
			fl |= open_flags[i].flag;
	return fl;
}

static int flags_to_wire(int fl)
{
	int wire = fl & O_ACCMODE;

	for (size_t i = 0; i < sizeof(open_flags) / sizeof(*open_flags); i++)
		if ((fl & open_flags[i].flag) == open_flags[i].flag)
			wire |= open_flags[i].wire;
	return wire;
}

static uint8_t wasi_type(unsigned char d_type)
{
	switch (d_type) {
	case DT_BLK: return 1;
	case DT_CHR: return 2;
	case DT_DIR: return 3;
	case DT_REG: return 4;
	case DT_SOCK: return 6;
	case DT_LNK: return 7;
	default: return 0;
	}
}

struct linux_dirent64 {
	uint64_t d_ino;
	int64_t d_off;
	unsigned short d_reclen;
	unsigned char d_type;
	char d_name[];
};

/* fd_readdir: entries from `cookie` on, as WASI dirents, cut at `len`. */
#define RAW 32768
static int do_readdir(int fd, uint32_t len, uint64_t cookie, struct buf *out)
{
	static __thread char *raw;
	size_t start = out->len;

	if (!raw && !(raw = malloc(RAW)))
		return ENOMEM;

	if (lseek(fd, cookie, SEEK_SET) < 0)
		return errno;
	while (out->len - start < len) {
		long n = syscall(SYS_getdents64, fd, raw, RAW);

		if (n < 0)
			return errno;
		if (n == 0)
			break;
		for (long at = 0; at < n && out->len - start < len;) {
			struct linux_dirent64 *d = (void *)(raw + at);
			size_t nl = strlen(d->d_name), room = len - (out->len - start);
			uint8_t ent[24] = { 0 };
			uint64_t next = d->d_off;
			uint32_t nl32 = nl;

			memcpy(ent, &next, 8);
			memcpy(ent + 8, &d->d_ino, 8);
			memcpy(ent + 16, &nl32, 4);
			ent[20] = wasi_type(d->d_type);
			bput(out, ent, room < 24 ? room : 24);
			room = len - (out->len - start);
			bput(out, d->d_name, room < nl ? room : nl);
			at += d->d_reclen;
		}
	}
	return 0;
}

static struct timespec ts_of(int64_t ns)
{
	if (ns == -1)
		return (struct timespec){ .tv_nsec = UTIME_NOW };
	if (ns == -2)
		return (struct timespec){ .tv_nsec = UTIME_OMIT };
	return (struct timespec){ .tv_sec = ns / 1000000000, .tv_nsec = ns % 1000000000 };
}

/* The module's identity (see the top). */
static void put_identity(struct buf *b, const struct stat *st, uint64_t flags)
{
	bu64(b, st->st_size);
	bu64(b, st->st_dev);
	bu64(b, st->st_ino);
	bu64(b, (uint64_t)st->st_mtim.tv_sec * 1000000000u + st->st_mtim.tv_nsec);
	bu64(b, (uint64_t)st->st_ctim.tv_sec * 1000000000u + st->st_ctim.tv_nsec);
	bu64(b, flags);
}

/* MODULE asked for the module (fd, `size` bytes as START said): DATA pieces, then END. */
static void send_module(int fd, const char *path, uint64_t size)
{
	static uint8_t piece[HDR + CHUNK];
	struct buf end = { 0 };
	struct stat st;

	for (uint64_t at = 0; at < size;) {
		size_t want = size - at < CHUNK ? size - at : CHUNK;
		ssize_t n = pread(fd, piece + HDR, want, at);
		uint32_t h[2] = { OP_DATA, n };

		if (n < 0 && errno == EINTR)
			continue;
		if (n <= 0) {
			if (!n)
				errno = ESTALE; /* shorter than when it was opened */
			die(path);
		}
		memcpy(piece, h, HDR);
		send_all(piece, HDR + n);
		at += n;
	}
	if (fstat(fd, &st) < 0)
		die(path);
	bframe(&end);
	put_identity(&end, &st, 0);
	send_frame(OP_END, &end);
	free(end.p);
}

/* Does the first n bytes of path name something under dirfd (not following a last symlink)? */
static int exists(int dirfd, const char *path, size_t n)
{
	char p[4096];
	struct stat st;

	if (n >= sizeof(p))
		return 0;
	memcpy(p, path, n);
	p[n] = 0;
	return fstatat(dirfd, n ? p : ".", &st, AT_SYMLINK_NOFOLLOW) == 0;
}

/*
 * The directory a path on dirfd is resolved from (see the top): dirfd
 * itself, or for the program's "/" (virt_fd), AT_FDCWD or root_fd.
 * `creating`: the path names a new entry (O_CREAT, mkdir, a link's or
 * rename's new name).
 */
static int resolve(int dirfd, const char *path, int creating)
{
	size_t x, n, d;
	int c, r, use;

	if (dirfd != virt_fd || virt_fd < 0)
		return dirfd;
	if (path[0] == '/')
		return root_fd;
	if (strict_cwd || !path[0] || !strcmp(path, ".") || !strcmp(path, "..") || !strncmp(path, "./", 2) || !strncmp(path, "../", 3))
		return AT_FDCWD;
	x = strcspn(path, "/");
	c = exists(AT_FDCWD, path, x);
	r = exists(root_fd, path, x);
	if (!c && !r)
		return AT_FDCWD;
	n = strlen(path);
	while (n > x && path[n - 1] == '/')
		n--;
	if (c != r) {
		use = c ? AT_FDCWD : root_fd;
		/* Only a new entry named like one in "/" ("mkdir lib") may have meant the cwd. */
		if (!creating || c || n > x)
			return use;
	} else {
		/* Both have it: where the whole path, else its parent, exists in only one. */
		int fc = exists(AT_FDCWD, path, n), fr = exists(root_fd, path, n);

		if (fc == fr && !fc) {
			for (d = n; d > x && path[d - 1] != '/'; d--)
				;
			while (d > x && path[d - 1] == '/')
				d--;
			fc = exists(AT_FDCWD, path, d);
			fr = exists(root_fd, path, d);
		}
		use = fc != fr ? (fc ? AT_FDCWD : root_fd) : prefer_root ? root_fd : AT_FDCWD;
	}
	if (warn_collision) {
		warn_collision = 0;
		fprintf(stderr, "kwwasi: warning: \"%s\" may mean ./%s or /%s (a WASI program cannot say which); used %s%s. "
			"KWWASI_CWD=auto, root, cwd or off chooses and silences this\n", path, path, path, use == AT_FDCWD ? "./" : "/", path);
	}
	return use;
}

static int spawn_thread(uint32_t arg, int *tid);
static int connect_host(void);
static uint64_t kmask(int how, uint64_t set);

/*
 * R_SYSCALL's system calls (the top), by arm64 number. An argument is a
 * number (KIND_IMM) or a buffer whose bytes cross the connection (in, out,
 * both), which becomes a pointer here; `struct sarg` says for each call what each argument must be, so that no call reads or
 * writes memory of this process beyond the program's own bytes.
 */
enum { KIND_IMM, KIND_IN, KIND_OUT, KIND_INOUT };

enum {
	T_INT,   /* a number */
	T_FD,    /* a descriptor (not one of kwwasi's own) */
	T_NULL,  /* a pointer this side takes as NULL only */
	T_STR,   /* a NUL-terminated string */
	T_FIXED, /* `n` bytes (a struct) */
	T_COUNT, /* as many elements of `n` bytes as argument `k` says */
	T_LEN,   /* a socklen_t, the size of the buffer before it (T_SOCK), updated */
	T_SOCK,  /* as many bytes as the T_LEN that is argument `k` says */
	T_ANY,   /* any number of bytes: the call is told how many (do_msg()) */
};

struct sarg {
	uint8_t t, dir, k;
	uint16_t n;
};

#define I { T_INT, 0, 0, 0 }
#define F { T_FD, 0, 0, 0 }
#define NUL { T_NULL, 0, 0, 0 }
#define S { T_STR, KIND_IN, 0, 0 }
#define IN(n) { T_FIXED, KIND_IN, 0, n }
#define OUT(n) { T_FIXED, KIND_OUT, 0, n }
#define INOUT(n) { T_FIXED, KIND_INOUT, 0, n }
#define INN(k, n) { T_COUNT, KIND_IN, k, n }
#define OUTN(k, n) { T_COUNT, KIND_OUT, k, n }
#define INOUTN(k, n) { T_COUNT, KIND_INOUT, k, n }
#define SOCKN(k) { T_SOCK, KIND_OUT, k, 0 }
#define LEN { T_LEN, KIND_INOUT, 0, 4 }
#define INANY { T_ANY, KIND_IN, 0, 0 }
#define OUTANY { T_ANY, KIND_OUT, 0, 0 }

#define ANY 0xffffffffu

/* `cmd`: for this second argument only (ioctl, fcntl). `count`: its result counts the elements of a T_COUNT output that it wrote. */
static const struct syscall_rule {
	uint16_t nr;
	uint8_t nargs, count;
	uint32_t cmd;
	struct sarg a[6];
} rules[] = {
	/* This process. */
	{ SYS_getpid, 0, 0, ANY, { I } },
	{ SYS_getppid, 0, 0, ANY, { I } },
	{ SYS_gettid, 0, 0, ANY, { I } },
	{ SYS_getuid, 0, 0, ANY, { I } },
	{ SYS_geteuid, 0, 0, ANY, { I } },
	{ SYS_getgid, 0, 0, ANY, { I } },
	{ SYS_getegid, 0, 0, ANY, { I } },
	{ SYS_getresuid, 3, 0, ANY, { OUT(4), OUT(4), OUT(4) } },
	{ SYS_getresgid, 3, 0, ANY, { OUT(4), OUT(4), OUT(4) } },
	{ SYS_getgroups, 2, 1, ANY, { I, OUTN(0, 4) } },
	{ SYS_setpgid, 2, 0, ANY, { I, I } },
	{ SYS_getpgid, 1, 0, ANY, { I } },
	{ SYS_getsid, 1, 0, ANY, { I } },
	{ SYS_setsid, 0, 0, ANY, { I } },
	{ SYS_umask, 1, 0, ANY, { I } },
	{ SYS_getpriority, 2, 0, ANY, { I, I } },
	{ SYS_setpriority, 3, 0, ANY, { I, I, I } },
	{ SYS_sched_getscheduler, 1, 0, ANY, { I } },
	{ SYS_sched_getparam, 2, 0, ANY, { I, OUT(4) } },
	{ SYS_sched_setscheduler, 3, 0, ANY, { I, I, IN(4) } },
	{ SYS_clock_gettime, 2, 0, ANY, { I, OUT(16) } },
	{ SYS_rt_sigpending, 2, 0, ANY, { OUT(8), I } },
	{ SYS_getrusage, 2, 0, ANY, { I, OUT(144) } },
	{ SYS_prlimit64, 4, 0, ANY, { I, I, NUL, OUT(16) } }, /* reads only: this process needs its own limits (R_RLIMIT) */
	{ SYS_times, 1, 0, ANY, { OUT(32) } },
	{ SYS_getcwd, 2, 1, ANY, { OUTN(1, 1), I } },
	{ SYS_chdir, 1, 0, ANY, { S } },
	{ SYS_fchdir, 1, 0, ANY, { F } },
	/* Others. */
	{ SYS_kill, 2, 0, ANY, { I, I } },
	{ SYS_wait4, 4, 0, ANY, { I, OUT(4), I, OUT(144) } },
	{ SYS_pidfd_open, 2, 0, ANY, { I, I } },
	{ SYS_pidfd_send_signal, 4, 0, ANY, { F, I, NUL, I } },
	/* The system. */
	{ SYS_uname, 1, 0, ANY, { OUT(390) } },
	{ SYS_sysinfo, 1, 0, ANY, { OUT(112) } },
	{ SYS_sched_getaffinity, 3, 1, ANY, { I, I, OUTN(1, 1) } },
	{ SYS_sched_setaffinity, 3, 0, ANY, { I, I, INN(1, 1) } },
	/* Descriptors. */
	{ SYS_close, 1, 0, ANY, { F } },
	{ SYS_dup, 1, 0, ANY, { F } },
	{ SYS_dup3, 3, 0, ANY, { F, F, I } },
	{ SYS_pipe2, 2, 0, ANY, { OUT(8), I } },
	{ SYS_ppoll, 5, 0, ANY, { INOUTN(1, 8), I, IN(16), NUL, I } },
	{ SYS_fcntl, 3, 0, F_DUPFD, { F, I, I } },
	{ SYS_fcntl, 3, 0, F_DUPFD_CLOEXEC, { F, I, I } },
	{ SYS_fcntl, 3, 0, F_GETFD, { F, I, I } },
	{ SYS_fcntl, 3, 0, F_SETFD, { F, I, I } },
	{ SYS_fcntl, 3, 0, F_GETFL, { F, I, I } },
	{ SYS_fcntl, 3, 0, F_SETFL, { F, I, I } },
	/* struct flock is arm64's: i16 type, whence, 4 bytes, i64 start, len, i32 pid, 4 bytes. */
	{ SYS_fcntl, 3, 0, F_GETLK, { F, I, INOUT(32) } },
	{ SYS_fcntl, 3, 0, F_SETLK, { F, I, IN(32) } },
	{ SYS_fcntl, 3, 0, F_SETLKW, { F, I, IN(32) } },
	{ SYS_fcntl, 3, 0, F_OFD_GETLK, { F, I, INOUT(32) } },
	{ SYS_fcntl, 3, 0, F_OFD_SETLK, { F, I, IN(32) } },
	{ SYS_fcntl, 3, 0, F_OFD_SETLKW, { F, I, IN(32) } },
	/* struct f_owner_ex: i32 type, pid. */
	{ SYS_fcntl, 3, 0, F_SETOWN_EX, { F, I, IN(8) } },
	{ SYS_fcntl, 3, 0, F_GETOWN_EX, { F, I, OUT(8) } },
	{ SYS_flock, 2, 0, ANY, { F, I } },
	/* struct epoll_event is arm64's, not packed: u32 events, 4 bytes, u64 data. */
	{ SYS_epoll_create1, 1, 0, ANY, { I } },
	{ SYS_epoll_ctl, 4, 0, ANY, { F, I, F, IN(16) } },
	{ SYS_epoll_pwait, 6, 1, ANY, { F, OUTN(2, 16), I, I, NUL, I } },
	{ SYS_eventfd2, 2, 0, ANY, { I, I } },
	/* struct itimerspec: i64 interval s, ns, value s, ns. */
	{ SYS_timerfd_create, 2, 0, ANY, { I, I } },
	{ SYS_timerfd_settime, 4, 0, ANY, { F, I, IN(32), OUT(32) } },
	{ SYS_timerfd_gettime, 2, 0, ANY, { F, OUT(32) } },
	/* struct itimerval: i64 interval s, us, value s, us. */
	{ SYS_getitimer, 2, 0, ANY, { I, OUT(32) } },
	{ SYS_setitimer, 3, 0, ANY, { I, IN(32), OUT(32) } },
	{ SYS_ioctl, 3, 0, TCGETS, { F, I, OUT(36) } },
	{ SYS_ioctl, 3, 0, TCSETS, { F, I, IN(36) } },
	{ SYS_ioctl, 3, 0, TCSETSW, { F, I, IN(36) } },
	{ SYS_ioctl, 3, 0, TCSETSF, { F, I, IN(36) } },
	{ SYS_ioctl, 3, 0, TCSBRK, { F, I, I } },
	{ SYS_ioctl, 3, 0, TCXONC, { F, I, I } },
	{ SYS_ioctl, 3, 0, TCFLSH, { F, I, I } },
	{ SYS_ioctl, 3, 0, TIOCGWINSZ, { F, I, OUT(8) } },
	{ SYS_ioctl, 3, 0, TIOCSWINSZ, { F, I, IN(8) } },
	{ SYS_ioctl, 3, 0, TIOCGPGRP, { F, I, OUT(4) } },
	{ SYS_ioctl, 3, 0, TIOCSPGRP, { F, I, IN(4) } },
	{ SYS_ioctl, 3, 0, TIOCGSID, { F, I, OUT(4) } },
	{ SYS_ioctl, 3, 0, TIOCSCTTY, { F, I, I } },
	{ SYS_ioctl, 3, 0, TIOCGPTN, { F, I, OUT(4) } },
	{ SYS_ioctl, 3, 0, TIOCSPTLCK, { F, I, IN(4) } },
	{ SYS_ioctl, 3, 0, FIONREAD, { F, I, OUT(4) } },
	{ SYS_ioctl, 3, 0, FIONBIO, { F, I, IN(4) } },
	{ SYS_ioctl, 3, 0, SIOCATMARK, { F, I, OUT(4) } },
	{ SYS_ioctl, 3, 0, SIOCGIFINDEX, { F, I, INOUT(40) } },
	{ SYS_ioctl, 3, 0, SIOCGIFNAME, { F, I, INOUT(40) } },
	/* Files, where WASI has no call or says less (st_mode, modes, a FIFO, the cwd). */
	{ SYS_sync, 0, 0, ANY, { I } },
	{ SYS_openat, 4, 0, ANY, { F, S, I, I } },
	{ SYS_fstat, 2, 0, ANY, { F, OUT(128) } },
	{ SYS_newfstatat, 4, 0, ANY, { F, S, OUT(128), I } },
	{ SYS_statx, 5, 0, ANY, { F, S, I, I, OUT(256) } },
	{ SYS_statfs, 2, 0, ANY, { S, OUT(120) } },
	{ SYS_fstatfs, 2, 0, ANY, { F, OUT(120) } },
	{ SYS_faccessat, 3, 0, ANY, { F, S, I } },
	{ SYS_faccessat2, 4, 0, ANY, { F, S, I, I } },
	{ SYS_truncate, 2, 0, ANY, { S, I } },
	{ SYS_utimensat, 4, 0, ANY, { F, S, IN(32), I } }, /* the path may be NULL: the descriptor's own file */
	{ SYS_fchmod, 2, 0, ANY, { F, I } },
	{ SYS_fchmodat, 3, 0, ANY, { F, S, I } },
	{ SYS_fchown, 3, 0, ANY, { F, I, I } },
	{ SYS_fchownat, 5, 0, ANY, { F, S, I, I, I } },
	{ SYS_mknodat, 4, 0, ANY, { F, S, I, I } },
	{ SYS_mkdirat, 3, 0, ANY, { F, S, I } },
	{ SYS_inotify_init1, 1, 0, ANY, { I } },
	{ SYS_inotify_add_watch, 3, 0, ANY, { F, S, I } },
	{ SYS_inotify_rm_watch, 2, 0, ANY, { F, I } },
	/* Sockets. */
	{ SYS_socket, 3, 0, ANY, { I, I, I } },
	{ SYS_socketpair, 4, 0, ANY, { I, I, I, OUT(8) } },
	{ SYS_bind, 3, 0, ANY, { F, INN(2, 1), I } },
	{ SYS_listen, 2, 0, ANY, { F, I } },
	{ SYS_accept4, 4, 0, ANY, { F, SOCKN(2), LEN, I } },
	{ SYS_connect, 3, 0, ANY, { F, INN(2, 1), I } },
	{ SYS_getsockname, 3, 0, ANY, { F, SOCKN(2), LEN } },
	{ SYS_getpeername, 3, 0, ANY, { F, SOCKN(2), LEN } },
	{ SYS_sendto, 6, 0, ANY, { F, INN(2, 1), I, I, INN(5, 1), I } },
	{ SYS_recvfrom, 6, 1, ANY, { F, OUTN(2, 1), I, I, SOCKN(5), LEN } },
	/* The msghdr's parts, not a msghdr (the top). */
	{ SYS_sendmsg, 5, 0, ANY, { F, INANY, INANY, INANY, I } },
	{ SYS_recvmsg, 6, 0, ANY, { F, OUTANY, OUTANY, OUTANY, OUT(12), I } },
	{ SYS_setsockopt, 5, 0, ANY, { F, I, I, INN(4, 1), I } },
	{ SYS_getsockopt, 5, 0, ANY, { F, I, I, SOCKN(4), LEN } },
	{ SYS_shutdown, 2, 0, ANY, { F, I } },
};

#undef I
#undef F
#undef NUL
#undef S
#undef IN
#undef OUT
#undef INOUT
#undef INN
#undef OUTN
#undef INOUTN
#undef SOCKN
#undef LEN
#undef INANY
#undef OUTANY

static const struct syscall_rule *rule_for(uint32_t nr, uint32_t cmd)
{
	for (size_t i = 0; i < sizeof(rules) / sizeof(*rules); i++)
		if (rules[i].nr == nr && (rules[i].cmd == ANY || rules[i].cmd == cmd))
			return &rules[i];
	return NULL;
}

/* A socket's SO_RCVTIMEO or SO_SNDTIMEO (ns, -1 for none), which wait_fds() waits for in the kernel's place. */
static int64_t sock_timeout(int fd, int opt)
{
	struct timeval tv = { 0 };
	socklen_t n = sizeof(tv);

	if (getsockopt(fd, SOL_SOCKET, opt, &tv, &n) < 0 || (!tv.tv_sec && !tv.tv_usec))
		return -1;
	return tv.tv_sec > INT32_MAX ? -1 : tv.tv_sec * 1000000000ll + tv.tv_usec * 1000ll;
}

/* When a call that begins to wait now has to end for that timeout (mono_ns()), 0 for never. */
static int64_t sock_end(int fd, int opt)
{
	int64_t ns = sock_timeout(fd, opt);

	return ns < 0 ? 0 : mono_ns() + ns;
}

/*
 * Wait for a blocking socket: 0 to try again, else the call's -errno
 * (`late` once it is `end`, sock_end()'s). `blind`: for what poll() does
 * not tell, a Unix socket's receiver whose queue is full; try again in
 * 10 ms.
 */
static long sock_wait(int fd, short events, int64_t end, int late, int blind)
{
	struct pollfd p[3] = { { .fd = fd, .events = events } };
	int64_t left = end ? end - mono_ns() : -1;
	int nap = blind && (!end || left > 10000000), k;

	if (end && left <= 0)
		return -late;
	k = wait_fds(p, !blind, nap ? 10000000 : left);
	return k > 0 || (!k && nap) ? 0 : k ? k : -late;
}

static int blocking(int fd)
{
	int fl = fcntl(fd, F_GETFL);

	return fl >= 0 && !(fl & O_NONBLOCK);
}

/* Does accept() wait on it? On any other descriptor it fails at once. */
static int listening(int fd)
{
	int on = 0;
	socklen_t n = sizeof(on);

	return !getsockopt(fd, SOL_SOCKET, SO_ACCEPTCONN, &on, &n) && on;
}

/* A system call's result as the kernel gives it (-errno). */
static long raw(long r)
{
	return r < 0 ? -errno : r;
}

static long wait_call(long (*call)(void *), void *arg, int64_t ns);

struct accept_call {
	int fd, flags;
	struct sockaddr *addr;
	socklen_t *n;
};

static long accept_now(void *p)
{
	struct accept_call *c = p;

	return raw(accept4(c->fd, c->addr, c->n, c->flags));
}

/*
 * accept4() that waits in wait_fds(). Another thread or process may take the
 * connection that poll() told of, and no flag of the call's has the kernel not
 * wait for the next one then (O_NONBLOCK is the open file's, so everybody's who has the
 * listener): so a second thread makes it (wait_call()), and that wait ends as any.
 */
static long do_accept(int fd, struct sockaddr *addr, socklen_t *n, int flags)
{
	struct accept_call c = { fd, flags, addr, n };
	int64_t end;
	long r;

	if (!blocking(fd) || !listening(fd))
		return raw(accept4(fd, addr, n, flags));
	end = sock_end(fd, SO_RCVTIMEO);
	/* First here, as most waits are over without a signal or a timeout to look at, and those that are not need no second thread. */
	r = sock_wait(fd, POLLIN, end, EAGAIN, 0);
	if (r)
		return r;
	if (end && (end -= mono_ns()) <= 0)
		end = 1;
	r = wait_call(accept_now, &c, end ? end : -1);
	return r == -ETIMEDOUT ? -EAGAIN : r;
}

static int is_tcp(int fd)
{
	int proto = 0;
	socklen_t n = sizeof(proto);

	return !getsockopt(fd, SOL_SOCKET, SO_PROTOCOL, &proto, &n) && proto == IPPROTO_TCP;
}

static int has_peer(int fd)
{
	struct sockaddr_storage a;

	return !getpeername(fd, (struct sockaddr *)&a, &(socklen_t){ sizeof(a) });
}

/* A blocking connect() that waits in wait_fds(): the connection goes on after an EINTR, as Linux's does. */
static long do_connect(int fd, const void *addr, socklen_t n)
{
	int fl = fcntl(fd, F_GETFL), err = 0;
	socklen_t en = sizeof(err);
	int64_t end = 0;
	long r;

	if (fl < 0 || (fl & O_NONBLOCK)) {
		r = raw(connect(fd, addr, n));
		return r == -EAGAIN && has_peer(fd) ? -EISCONN : r;
	}
	for (int first = 1;; first = 0) {
		fcntl(fd, F_SETFL, fl | O_NONBLOCK);
		r = raw(connect(fd, addr, n));
		fcntl(fd, F_SETFL, fl);
		if (r != -EAGAIN)
			break;
		/* A Unix socket whose backlog is full, which Linux looks at before it looks if this one is connected. */
		if (has_peer(fd))
			return -EISCONN;
		if (first)
			end = sock_end(fd, SO_SNDTIMEO);
		r = sock_wait(fd, 0, end, EAGAIN, 1);
		if (r)
			return r;
	}
	/* EALREADY: begun by a call that a signal or its timeout ended. */
	if (r != -EINPROGRESS && r != -EALREADY)
		return r;
	r = sock_wait(fd, POLLOUT, sock_end(fd, SO_SNDTIMEO), -r, 0);
	if (r)
		return r;
	if (getsockopt(fd, SOL_SOCKET, SO_ERROR, &err, &en) < 0)
		return -errno;
	/* A blocking connect() that fails leaves the socket ready for another; this one, begun as a nonblocking one, would fail the next too. */
	if (err)
		connect(fd, &(struct sockaddr){ .sa_family = AF_UNSPEC }, sizeof(struct sockaddr));
	/* ... and one that succeeds is told only once: the next is EISCONN. */
	else if (is_tcp(fd))
		return raw(connect(fd, addr, n));
	return -err;
}

/*
 * Wait in wait_fds() for something of a child, `stops` also that one stops or
 * goes on: SIGCHLD writes sig_ev, which the program's own thread watches;
 * others, and that one where none comes, look again every 20 ms.
 */
static int chld_nap(int stops)
{
	/* sig_ev also as a descriptor of the call's own, so that its event ends the wait. */
	struct pollfd p[3] = { { .fd = sig_ev, .events = POLLIN } };

	return thread_conn || chld_ignored || chld_blocked || (stops && chld_nostop) ? wait_fds(p, 0, 20000000) : wait_fds(p, 1, -1);
}

/* wait4() that waits in chld_nap(). */
static long do_wait4(pid_t pid, int *status, int options, void *usage)
{
	if (options & ~(WNOHANG | WUNTRACED | WCONTINUED))
		return -EINVAL;
	for (int nap = 0;;) {
		long r = raw(syscall(SYS_wait4, pid, status, options | WNOHANG, usage));

		if (r && nap == -EINTR)
			not_ended();
		if (r || (options & WNOHANG))
			return r;
		if (nap)
			return nap;
		/* As do_wait(). */
		nap = chld_nap(options & (WUNTRACED | WCONTINUED));
		if (nap > 0)
			nap = 0;
	}
}

/* struct pp_status. */
struct status {
	int32_t pid;
	uint32_t state, value, detail;
	uint64_t user, system;
};

static uint64_t tv_ns(struct timeval t)
{
	return (t.tv_sec * 1000000ull + t.tv_usec) * 1000;
}

/* R_WAIT: waitid(), whose ids are pp_wait()'s, that waits in chld_nap(). An errno, or ECANCELED (wait_fds()). */
static int do_wait(uint32_t which, int32_t id, uint32_t flags, struct status *st)
{
	enum { NOHANG = 1, STOPPED = 2, CONTINUED = 4, EXITED = 8, NOWAIT = 16 };
	int options = WNOHANG | (flags & STOPPED ? WSTOPPED : 0) | (flags & CONTINUED ? WCONTINUED : 0) | (flags & EXITED ? WEXITED : 0) | (flags & NOWAIT ? WNOWAIT : 0);

	int nap = 0;

	*st = (struct status){ 0 };
	if (which > P_PGID || (flags & ~31u) || !(flags & (STOPPED | CONTINUED | EXITED)) || (which == P_PID && id <= 0) || (which == P_PGID && id < 0))
		return EINVAL;
	for (;;) {
		siginfo_t si = { 0 };
		struct rusage ru = { 0 };
		int e = syscall(SYS_waitid, which, which == P_ALL ? 0 : id, &si, options, &ru) < 0 ? errno : 0;

		if (nap == -EINTR && (e || si.si_pid))
			not_ended();
		if (e)
			return e;
		if (si.si_pid) {
			st->pid = si.si_pid;
			st->state = child_state(si.si_code);
			st->value = st->state == CHILD_CONTINUED ? 0 : si.si_status;
			st->detail = si.si_code == CLD_DUMPED;
			st->user = tv_ns(ru.ru_utime);
			st->system = tv_ns(ru.ru_stime);
		}
		if (si.si_pid || (flags & NOHANG))
			return 0;
		if (nap)
			return -nap;
		nap = chld_nap(flags & (STOPPED | CONTINUED));
		/* The signal that ends it may be that of the child, which is told then all the same, as by Linux: once more. */
		if (nap > 0)
			nap = 0;
	}
}

/* epoll_pwait() that waits in wait_fds() for the epoll descriptor, which is readable while an event is ready. */
static long do_epoll_pwait(int ep, void *events, int max, int ms)
{
	int64_t end = ms > 0 ? mono_ns() + ms * 1000000ll : 0;

	for (;;) {
		struct pollfd p[3] = { { .fd = ep, .events = POLLIN } };
		int64_t left = -1;
		long r = raw(syscall(SYS_epoll_pwait, ep, events, max, 0, NULL, 0));
		int k;

		if (r || !ms)
			return r;
		if (ms > 0 && (left = end - mono_ns()) <= 0)
			return 0;
		k = wait_fds(p, 1, left);
		if (k <= 0)
			return k;
		/* Ready, unless another thread takes the event first. */
	}
}

/* flock() or fcntl()'s locks, `cmd` one that does not wait: with `wait`, tried until it is had (the top). */
static long do_lock(long nr, int fd, int cmd, void *arg, int wait)
{
	for (int64_t ns = 1000000;; ns = ns * 2 < LOCK_NS ? ns * 2 : LOCK_NS) {
		struct pollfd p[2];
		long r = raw(syscall(nr, fd, cmd, arg));
		int k;

		if (r != -EAGAIN || !wait)
			return r;
		k = wait_fds(p, 0, ns);
		if (k < 0)
			return k;
	}
}

/* A control message as arm64's kernel has it: this, then the data, then up to 7 bytes to a multiple of 8. */
struct cmsg {
	uint64_t len; /* with this header */
	int32_t level, type;
};
#ifndef SCM_PIDFD
#define SCM_PIDFD 4
#endif

/* May a control message with `n` bytes of data cross (the top)? */
static int cmsg_ok(const struct cmsg *c, size_t n, int send)
{
	if (c->level == SOL_SOCKET)
		return c->type == SCM_RIGHTS ? n % 4 == 0 : c->type == SCM_CREDENTIALS ? n == 12 : c->type == SCM_PIDFD && !send;
	return (c->level == IPPROTO_IP && c->type == IP_PKTINFO && n == 12) || (c->level == IPPROTO_IPV6 && c->type == IPV6_PKTINFO && n == 20);
}

/*
 * The control messages in `from` (n bytes), those that may cross, one after
 * the other in `to`, which has room for n: how many bytes, or -errno. One
 * that may not is an error to send, else left out and noted in *flags.
 */
static long copy_control(uint8_t *to, const uint8_t *from, size_t n, int send, int *flags)
{
	size_t out = 0;

	for (size_t at = 0; at < n;) {
		struct cmsg c;
		size_t room = n - at, size;

		if (room < sizeof(c)) {
			if (send)
				return -EINVAL;
			break;
		}
		memcpy(&c, from + at, sizeof(c));
		if (c.len < sizeof(c) || c.len > room) {
			if (send)
				return -EINVAL;
			break;
		}
		size = (c.len + 7) & ~7ull;
		if (size > room)
			size = room; /* the last one's padding may be missing */
		if (cmsg_ok(&c, c.len - sizeof(c), send)) {
			for (size_t i = sizeof(c); send && c.type == SCM_RIGHTS && c.level == SOL_SOCKET && i < c.len; i += 4) {
				int fd;

				memcpy(&fd, from + at + i, 4);
				if (own_fd(fd))
					return -EBADF;
			}
			memmove(to + out, from + at, size);
			out += size;
		} else if (send) {
			return -EINVAL;
		} else {
			*flags |= MSG_CTRUNC;
		}
		at += size;
	}
	return out;
}

/*
 * sendmsg() and recvmsg() of the name, data and control in p[1..3] (n their
 * sizes), waiting as sendto() does. A recvmsg() leaves in n what it wrote
 * of each, and the rest of the msghdr in `res`: u32 namelen, controllen, flags.
 */
static long do_msg(int fd, uint8_t *const p[], uint32_t n[], uint8_t *res, unsigned int flags)
{
	int send = !res, once = (flags & (send ? MSG_DONTWAIT : MSG_DONTWAIT | MSG_ERRQUEUE | MSG_OOB)) || !blocking(fd);
	int64_t end = 0;
	_Alignas(8) uint8_t control[CONTROL_MAX];
	struct iovec iov = { p[2], n[2] }; /* NULL with a size is the kernel's EFAULT */
	struct msghdr m;
	int proto = 0;
	socklen_t pl = sizeof(proto);
	long r, cn = 0;

	if (send) {
		if (!p[3] && n[3])
			return -EFAULT;
		if (p[3] && n[3] > sizeof(control))
			return -ENOBUFS;
		if (p[3] && (cn = copy_control(control, p[3], n[3], 1, NULL)) < 0)
			return cn;
		flags = (flags | MSG_NOSIGNAL) & ~MSG_ZEROCOPY; /* as sendto() */
	} else if (p[3]) {
		cn = n[3] < sizeof(control) ? n[3] : sizeof(control);
		memset(control, 0, cn); /* what the kernel leaves out (padding) */
	}
	for (int first = 1;; first = 0) {
		m = (struct msghdr){ .msg_name = p[1], .msg_namelen = p[1] ? n[1] : 0, .msg_iov = &iov, .msg_iovlen = 1,
			.msg_control = cn ? control : NULL, .msg_controllen = cn };
		r = raw(syscall(send ? SYS_sendmsg : SYS_recvmsg, fd, &m, flags | MSG_DONTWAIT));
		if (r != -EAGAIN || once)
			break;
		if (first)
			end = sock_end(fd, send ? SO_SNDTIMEO : SO_RCVTIMEO);
		r = sock_wait(fd, send ? POLLOUT : POLLIN, end, EAGAIN, send && !first);
		if (r)
			break;
	}
	if (r < 0 || send)
		return r;
	cn = copy_control(control, control, m.msg_controllen, 0, &m.msg_flags);
	if (p[3])
		memcpy(p[3], control, cn);
	memcpy(res, (uint32_t[3]){ m.msg_namelen, cn, m.msg_flags }, 12);
	n[1] = m.msg_namelen;
	n[2] = r; /* more than the buffer for a datagram cut with MSG_TRUNC (do_syscall() bounds it) */
	n[3] = cn;
	if ((flags & MSG_TRUNC) && !getsockopt(fd, SOL_SOCKET, SO_PROTOCOL, &proto, &pl) && proto == IPPROTO_TCP)
		n[2] = 0; /* TCP counts the bytes it drops, and writes none */
	return r;
}

/* R_SYSCALL. The reply has only what the call wrote; a call that fails replies with its errno alone. */
static int do_syscall(struct req *r, struct buf *out)
{
	uint32_t nr = ru32(r), n = ru32(r), kind[6], len[6];
	uint64_t v[6] = { 0 }, total = 0;
	uint32_t msgn[6]; /* do_msg()'s sizes */
	size_t base = out->len, off[6], at;
	const struct syscall_rule *rule;
	uint8_t *p[6] = { 0 };
	long ret;
	int fd;

	if (r->bad || n > 6)
		return EINVAL;
	for (uint32_t i = 0; i < n; i++) {
		kind[i] = ru32(r);
		len[i] = ru32(r);
		v[i] = ru64(r);
		/* A number with a length is a NULL buffer of that size. */
		if (kind[i] > KIND_INOUT || (kind[i] == KIND_IMM && len[i] && v[i]))
			return EINVAL;
		total += len[i];
	}
	if (r->bad)
		return EINVAL;
	if (total > LINUX_MAX)
		return E2BIG;
	rule = rule_for(nr, v[1]);
	if (!rule)
		return ENOSYS;
	if (n != rule->nargs)
		return EINVAL;

	/* Where each buffer is: an in one in the request, one with output in the reply, at its full size for now. */
	at = base + 8;
	for (uint32_t i = 0; i < n; i++)
		if (kind[i] & KIND_OUT) {
			off[i] = at + 4;
			at += 4 + len[i];
		}
	bspace(out, at - base);
	memset(out->p + base, 0, 8);
	for (uint32_t i = 0; i < n; i++) {
		if (kind[i] == KIND_IMM)
			continue;
		if (kind[i] & KIND_OUT)
			p[i] = out->p + off[i];
		if (kind[i] & KIND_IN) {
			if ((size_t)(r->end - r->p) < len[i])
				return EINVAL;
			if (p[i])
				memcpy(p[i], r->p, len[i]);
			else
				p[i] = (uint8_t *)r->p;
			r->p += len[i];
		} else if ((!rule->count || rule->a[i].t != T_COUNT) && rule->a[i].t != T_ANY) {
			memset(p[i], 0, len[i]);
		}
	}

	for (uint32_t i = 0; i < n; i++) {
		const struct sarg *a = &rule->a[i];
		uint64_t need = 0;

		if (a->t == T_INT || a->t == T_FD) {
			if (kind[i] != KIND_IMM || len[i])
				return EINVAL;
			if (a->t == T_FD && own_fd((int)v[i]))
				return EBADF;
			continue;
		}
		if (kind[i] == KIND_IMM) {
			/* A pointer: only NULL can be given as a number. */
			if (v[i])
				return EFAULT;
			continue;
		}
		if (a->t == T_NULL || (kind[i] & a->dir) != a->dir)
			return EINVAL;
		switch (a->t) {
		case T_STR:
			if (!memchr(p[i], 0, len[i]))
				return EFAULT;
			break;
		case T_COUNT:
			if (v[a->k] > LINUX_MAX)
				return EFAULT;
			need = v[a->k] * a->n;
			break;
		case T_ANY:
			break;
		case T_SOCK:
			if (p[a->k] && len[a->k] >= 4) {
				uint32_t sl;

				memcpy(&sl, p[a->k], 4);
				need = sl;
			}
			break;
		default:
			need = a->n;
		}
		if (need > len[i])
			return EFAULT;
	}
	for (uint32_t i = 0; i < n; i++)
		if (p[i])
			v[i] = (uintptr_t)p[i];

	fd = (int)v[0];
	memcpy(msgn, len, sizeof(msgn));
	switch (nr) {
	case SYS_wait4:
		ret = do_wait4(fd, (int *)p[1], (int)v[2], p[3]);
		break;
	case SYS_ppoll: {
		struct timespec ts = { 0 };
		struct pollfd *pf;
		int64_t ns = -1;

		if (p[2]) {
			memcpy(&ts, p[2], sizeof(ts));
			if (ts.tv_sec < 0 || ts.tv_nsec < 0 || ts.tv_nsec >= 1000000000)
				return EINVAL;
			if (ts.tv_sec < INT32_MAX)
				ns = ts.tv_sec * 1000000000ll + ts.tv_nsec;
		}
		if (v[1] && !p[0])
			return EFAULT;
		pf = calloc(v[1] + 2, sizeof(*pf)); /* and wait_fds()'s two */
		if (!pf)
			return ENOMEM;
		if (v[1])
			memcpy(pf, p[0], v[1] * sizeof(*pf));
		for (uint64_t i = 0; i < v[1]; i++) {
			pf[i].fd = poll_fd(pf[i].fd);
			pf[i].revents = 0;
		}
		ret = wait_fds(pf, v[1], ns);
		for (uint64_t i = 0; i < v[1]; i++)
			memcpy(p[0] + i * sizeof(*pf) + offsetof(struct pollfd, revents), &pf[i].revents, sizeof(pf[i].revents));
		free(pf);
		break;
	}
	case SYS_epoll_pwait:
		ret = do_epoll_pwait(fd, p[1], (int)v[2], (int)v[3]);
		break;
	case SYS_flock:
		ret = do_lock(nr, fd, (int)v[1] | LOCK_NB, NULL, !(v[1] & LOCK_NB));
		break;
	case SYS_fcntl: {
		int cmd = (int)v[1], wait = cmd == F_SETLKW || cmd == F_OFD_SETLKW;

		ret = do_lock(nr, fd, cmd == F_SETLKW ? F_SETLK : cmd == F_OFD_SETLKW ? F_OFD_SETLK : cmd, (void *)(uintptr_t)v[2], wait);
		break;
	}
	case SYS_sendmsg:
		ret = do_msg(fd, p, msgn, NULL, v[4]);
		break;
	case SYS_recvmsg:
		if (!p[4])
			return EFAULT;
		ret = do_msg(fd, p, msgn, p[4], v[5]);
		break;
	case SYS_connect:
		ret = do_connect(fd, p[1], v[2]);
		break;
	case SYS_accept4:
		ret = do_accept(fd, (void *)p[1], (void *)p[2], v[3]);
		break;
	case SYS_sendto:
		v[3] |= MSG_NOSIGNAL; /* EPIPE, not SIGPIPE, as for WASI's writes to a socket */
		v[3] &= ~(uint64_t)MSG_ZEROCOPY; /* on a socket inherited with SO_ZEROCOPY: see SYS_setsockopt */
		/* fallthrough */
	case SYS_recvfrom: {
		int send = nr == SYS_sendto;
		/* The error queue and urgent data are not waited for, on a blocking socket either. */
		int once = (v[3] & (send ? MSG_DONTWAIT : MSG_DONTWAIT | MSG_ERRQUEUE | MSG_OOB)) || !blocking(fd);
		int64_t end = 0;

		for (int first = 1;; first = 0) {
			ret = raw(syscall(nr, fd, v[1], v[2], v[3] | MSG_DONTWAIT, v[4], v[5]));
			if (ret != -EAGAIN || once)
				break;
			if (first)
				end = sock_end(fd, send ? SO_SNDTIMEO : SO_RCVTIMEO);
			ret = sock_wait(fd, send ? POLLOUT : POLLIN, end, EAGAIN, send && !first);
			if (ret)
				break;
		}
		/* TCP drops the bytes that MSG_TRUNC counts, and writes none. */
		if (!send && (v[3] & MSG_TRUNC) && is_tcp(fd))
			v[2] = 0;
		break;
	}
	case SYS_ioctl: {
		/* A child's end would end TCSBRK's wait with EINTR, for the handler that SIGCHLD always has, though the program does not catch it. */
		int hold = v[1] == TCSBRK && !(sig_caught & BIT(SIGCHLD));
		uint64_t old = hold ? kmask(SIG_BLOCK, BIT(SIGCHLD)) : 0;

		ret = raw(syscall(nr, v[0], v[1], v[2]));
		if (hold)
			kmask(SIG_SETMASK, old);
		break;
	}
	case SYS_setsockopt:
		/* The kernel would send from the request's buffer (rx) after this call, when it holds another request. */
		if ((int)v[1] == SOL_SOCKET && (int)v[2] == SO_ZEROCOPY)
			return ENOPROTOOPT;
		ret = raw(syscall(nr, v[0], v[1], v[2], v[3], v[4]));
		break;
	case SYS_getsockopt:
		/*
		 * Those whose output optlen does not bound, so that it could go past
		 * the buffer: TCP_ZEROCOPY_RECEIVE's struct holds addresses that the
		 * kernel writes to, SO_GET_FILTER's optlen counts instructions of 8
		 * bytes, and IP_MSFILTER and MCAST_MSFILTER (IPv6's too) write as many
		 * sources as their struct says.
		 */
		if (((int)v[1] == IPPROTO_TCP && (int)v[2] == 35) || ((int)v[1] == SOL_SOCKET && (int)v[2] == SO_GET_FILTER) ||
			((int)v[1] == IPPROTO_IP && ((int)v[2] == IP_MSFILTER || (int)v[2] == MCAST_MSFILTER)) ||
			((int)v[1] == IPPROTO_IPV6 && (int)v[2] == MCAST_MSFILTER))
			return ENOPROTOOPT;
		/* fallthrough */
	default:
		ret = raw(syscall(nr, v[0], v[1], v[2], v[3], v[4], v[5]));
	}
	if (ret < 0)
		return -ret;
	if (nr == SYS_close || nr == SYS_dup3)
		forget_kind((int)v[nr == SYS_dup3]);

	/* What was written, one buffer after the other. */
	memcpy(out->p + base, &(int64_t){ ret }, 8);
	at = base + 8;
	for (uint32_t i = 0; i < n; i++) {
		const struct sarg *a = &rule->a[i];
		uint32_t used;

		if (!(kind[i] & KIND_OUT))
			continue;
		used = a->t == T_FIXED || a->t == T_LEN ? a->n : len[i];
		if (a->t == T_ANY && msgn[i] < used)
			used = msgn[i];
		if (a->t == T_COUNT && rule->count) {
			/* The result can be more than was asked for (MSG_TRUNC, getgroups(0)): then only that was written. */
			uint64_t wrote = (uint64_t)ret < v[a->k] ? (uint64_t)ret : v[a->k];

			if (wrote * a->n < used)
				used = wrote * a->n;
		}
		if (a->t == T_SOCK && p[a->k]) {
			uint32_t sl;

			memcpy(&sl, p[a->k], 4);
			if (sl < used)
				used = sl;
		}
		/* The first is in its place already, and memmove() would still copy all of it (recvfrom's data). */
		if (at + 4 != off[i])
			memmove(out->p + at + 4, out->p + off[i], used);
		memcpy(out->p + at, &used, 4);
		at += 4 + used;
	}
	out->len = at;
	return 0;
}

/* A string of R_SPAWN_PROC: u32 length and bytes, the last a NUL, used in place. */
static char *rcstr(struct req *r)
{
	uint32_t n = ru32(r);
	char *s = (char *)r->p;

	if (r->bad || !n || (size_t)(r->end - r->p) < n || s[n - 1]) {
		r->bad = 1;
		return "";
	}
	r->p += n;
	return s;
}

/* R_SPAWN_PROC's and R_EXEC's flags: struct pp_spawn's (wasi-program.ts), from bit 0 up, and from bit 31 down SP_INHERIT_ENV, for this process's environment. */
enum { SP_PATH = 1, SP_SETSID = 2, SP_SETPGROUP = 4, SP_SETUID = 8, SP_SETGID = 16, SP_SETGROUPS = 32, SP_ENVPATH = 64, SP_UMASK = 128, SP_SETCTTY = 256, SP_FOREGROUND = 512, SP_SETSCHEDULER = 1024, SP_SETSCHEDPARAM = 2048, SP_PUBLIC = 4095 };
#define SP_INHERIT_ENV (1u << 31)
#define SP_ALL (SP_PUBLIC | SP_INHERIT_ENV)
#define SP_TTY (SP_SETCTTY | SP_FOREGROUND)
#define SP_SCHED (SP_SETSCHEDULER | SP_SETSCHEDPARAM)
#define SP_IDS (SP_SETUID | SP_SETGID | SP_SETGROUPS)

/* A file action: 1 `arg` at `fd`, 2 close `fd`, 3 open `path` there with the flags `arg` and `mode`, 4 clear O_NONBLOCK of `fd`, 5 change to the directory `path`, 6 to that at `fd`. */
struct action {
	uint32_t op, fd, arg, mode;
	const char *path;
	int undo; /* 4: a descriptor of the file whose O_NONBLOCK was cleared, or -1 */
};

/* What R_SPAWN_PROC and R_EXEC ask for (read_plan()). */
struct plan {
	uint32_t flags, pgroup, umask, tty, uid, gid, n_groups, n_actions, policy;
	int priority;
	uint64_t mask, dfl;
	const char *path, *cwd;
	char **vec[2], **envp; /* argv and the environment sent, and the one to use */
	struct action *actions;
	const uint8_t *groups;
	const char *dirs; /* a $PATH, or NULL: the path is used as it is */
	char *file;       /* room for the path in any of them */
	char **shell;     /* sh's argv for a file that is no program, or NULL: that is an error */
	struct rlimit lim[RLIM_NLIMITS]; /* those in `lims`, to put in force (do_rlimit()) */
	uint32_t lims;
	char link[40], real[4096]; /* by_descriptor()'s */
	char **nameless;  /* exec_nameless()'s argv, if the path is a descriptor's */
	int err;          /* why it failed */
};

/* A signal's disposition by the system call: libc's sigaction() refuses its own signals, and keeps state that a child which shares this memory must not touch. */
struct ksigaction {
	void *handler;
	unsigned long flags;
	void *restorer;
	uint64_t mask;
};

static long ksigaction(int sig, const struct ksigaction *to, struct ksigaction *old)
{
	return syscall(SYS_rt_sigaction, sig, to, old, 8);
}

/* This thread's signal mask, all 64 bits of it: changed, and as it was. */
static uint64_t kmask(int how, uint64_t set)
{
	uint64_t old = 0;

	syscall(SYS_rt_sigprocmask, how, &set, &old, 8);
	return old;
}

/* Where to look for the program, by execvp()'s rules (not with a slash in its name): p->dirs, file and shell; an errno. */
static int find_dirs(struct plan *p)
{
	size_t n = 0;

	while (p->vec[0][n])
		n++;
	if (!strncmp(p->path, "/proc/self/fd/", 14)) {
		p->nameless = calloc(n + 4, sizeof(char *));
		if (!p->nameless)
			return ENOMEM;
		p->nameless[2] = "";
		memcpy(p->nameless + 2, p->vec[0], n * sizeof(char *));
	}
	if (!(p->flags & (SP_PATH | SP_ENVPATH)))
		return 0;
	p->shell = calloc(n + 3, sizeof(char *));
	if (!p->shell)
		return ENOMEM;
	p->shell[0] = "/bin/sh";
	if (n > 1)
		memcpy(p->shell + 2, p->vec[0] + 1, (n - 1) * sizeof(char *));
	if (!*p->path || strchr(p->path, '/'))
		return 0;
	if (p->flags & SP_ENVPATH) {
		for (char **e = p->envp; !p->dirs && *e; e++)
			if (!strncmp(*e, "PATH=", 5))
				p->dirs = *e + 5;
	} else {
		p->dirs = getenv("PATH");
	}
	if (!p->dirs)
		p->dirs = "/usr/local/bin:/bin:/usr/bin"; /* musl's execvp()'s */
	p->file = malloc(strlen(p->dirs) + strlen(p->path) + 2);
	return p->file ? 0 : ENOMEM;
}

/*
 * R_RLIMIT: the program's limits, by Linux's number, where they are not this
 * process's: those in lim_own, which are put in force for a child and at an exec
 * only (exec_limited()). This process has needs of its own: descriptors from 512 on, a
 * heap, and no share in the program's computation. None is above this process's own hard
 * limit, so putting one in force needs no privilege.
 */
static struct rlimit lim[RLIM_NLIMITS];
static uint32_t lim_own;
static pthread_mutex_t lim_lock = PTHREAD_MUTEX_INITIALIZER;

static int do_rlimit(uint32_t which, int set, struct rlimit *l)
{
	const uint32_t direct = 1u << RLIMIT_CORE | 1u << RLIMIT_FSIZE;
	struct rlimit now, old;
	int e = 0;

	if (which >= RLIM_NLIMITS || (set && l->rlim_cur > l->rlim_max))
		return EINVAL;
	if (direct & 1u << which) {
		if (set && setrlimit(which, l) < 0)
			return errno;
		return getrlimit(which, l) < 0 ? errno : 0;
	}
	pthread_mutex_lock(&lim_lock);
	if (getrlimit(which, &now) < 0)
		e = errno;
	old = lim_own & 1u << which ? lim[which] : now;
	if (!e && set) {
		struct __user_cap_header_struct h = { .version = _LINUX_CAPABILITY_VERSION_3 };
		struct __user_cap_data_struct cap[2] = { 0 };

		if (l->rlim_max > now.rlim_max) {
			/* More than this process has: the kernel's to allow. */
			now.rlim_max = l->rlim_max;
			if (setrlimit(which, &now) < 0)
				e = errno;
		} else if (l->rlim_max > old.rlim_max && (syscall(SYS_capget, &h, cap) < 0 || !(cap[0].effective & 1u << CAP_SYS_RESOURCE))) {
			e = EPERM;
		}
		if (!e) {
			lim[which] = old = *l;
			lim_own |= 1u << which;
		}
	}
	*l = old;
	pthread_mutex_unlock(&lim_lock);
	return e;
}

/*
 * execve() with the program's limits. In do_exec()'s thread they are this
 * process's at once, and a lower hard limit cannot be taken back without
 * the privilege, only the soft one as far as that lets it: so whether the file may run is
 * asked first.
 */
static void exec_limited(const struct plan *p, const char *file, char *const *argv)
{
	struct rlimit was[RLIM_NLIMITS];
	int e;

	if (p->lims && syscall(SYS_execveat, AT_FDCWD, file, argv, p->envp, AT_EXECVE_CHECK) < 0 && errno != EINVAL)
		return;
	for (int i = 0; i < RLIM_NLIMITS; i++)
		if (p->lims & 1u << i) {
			prlimit(0, i, NULL, &was[i]);
			prlimit(0, i, &p->lim[i], NULL);
		}
	execve(file, argv, p->envp);
	e = errno;
	for (int i = 0; i < RLIM_NLIMITS; i++)
		if ((p->lims & 1u << i) && prlimit(0, i, &was[i], NULL) < 0) {
			if (was[i].rlim_cur > p->lim[i].rlim_max)
				was[i].rlim_cur = p->lim[i].rlim_max;
			was[i].rlim_max = p->lim[i].rlim_max;
			prlimit(0, i, &was[i], NULL);
		}
	errno = e;
}

/* The exec; a file that is no program is run by sh, if the program was to be looked for (as execvp()). */
static void exec_file(const struct plan *p, const char *file)
{
	exec_limited(p, file, p->vec[0]);
	if (errno != ENOEXEC || !p->shell)
		return;
	p->shell[1] = (char *)file;
	exec_limited(p, p->shell[0], p->shell);
	errno = ENOEXEC;
}

/*
 * The path to run for `path`: itself, but for "/proc/self/fd/N" the file's own
 * (the top), or if it has none any more, that descriptor of this thread, whose
 * descriptors may be another set than the process's (exec_thread()).
 */
static const char *by_descriptor(struct plan *p, const char *path)
{
	static const char self[] = "/proc/self/fd/", thread[] = "/proc/thread-self/fd/";
	const char *n = path + sizeof(self) - 1;
	struct stat a, b;
	ssize_t len;

	if (strncmp(path, self, sizeof(self) - 1) || !*n || n[strspn(n, "0123456789")] || strlen(n) >= sizeof(p->link) - sizeof(thread))
		return path;
	strcpy(p->link, thread);
	strcat(p->link, n);
	len = readlink(p->link, p->real, sizeof(p->real) - 1);
	if (len <= 0)
		return p->link;
	p->real[len] = 0;
	return !stat(p->link, &a) && !stat(p->real, &b) && a.st_dev == b.st_dev && a.st_ino == b.st_ino ? p->real : p->link;
}

/* How this process was started, and what it is told in place of the path of a module that has none any more: with the number of a descriptor which it was given for that alone. */
static char *own_name = "kwwasi";
#define NAMELESS "/proc/self/fd/./"

/*
 * A wasm program at a descriptor (p->link) whose file has no name any more: binfmt_misc
 * gives kwwasi a path that is gone by then, as the descriptor is close-on-exec. So this
 * runs it as the kernel would, with one that stays. Returns, with errno, if it could not, and with ENOEXEC for any other file.
 */
static void exec_nameless(struct plan *p)
{
	char magic[8], path[40];
	int fd = open(p->link, O_RDONLY | O_CLOEXEC), hi, e = ENOEXEC;

	if (fd >= 0 && pread(fd, magic, 8, 0) == 8 && !memcmp(magic, "\0asm\1\0\0", 8)) {
		hi = fcntl(fd, F_DUPFD, 530);
		if (hi < 0 || syscall(SYS_faccessat2, fd, "", X_OK, AT_EMPTY_PATH | AT_EACCESS) < 0) {
			e = errno;
		} else {
			snprintf(path, sizeof(path), NAMELESS "%d", hi);
			p->nameless[0] = own_name;
			p->nameless[1] = path;
			exec_limited(p, "/proc/self/exe", p->nameless);
			e = errno;
		}
		if (hi >= 0)
			close(hi);
	}
	if (fd >= 0)
		close(fd);
	errno = e;
}

/* exec_file() of the program, the first in p->dirs if there are any (an empty one is the cwd): why it failed. */
static int exec_found(struct plan *p)
{
	int denied = 0;

	if (!p->dirs) {
		const char *file = by_descriptor(p, p->path);

		if (file == p->link && p->nameless) {
			exec_nameless(p);
			if (errno != ENOEXEC)
				return errno;
		}
		exec_file(p, file);
		return errno;
	}
	for (const char *d = p->dirs;; d++) {
		size_t n = strcspn(d, ":");

		memcpy(p->file, d, n);
		p->file[n] = '/';
		strcpy(p->file + n + (n > 0), p->path);
		exec_file(p, p->file);
		if (errno == EACCES)
			denied = 1;
		else if (errno != ENOENT && errno != ENOTDIR)
			return errno;
		d += n;
		if (!*d)
			break;
	}
	return denied ? EACCES : ENOENT;
}

/*
 * openat(), close-on-exec, for pf_open() and PP_OPEN: with O_PATH, for a file to
 * run (PF_EXEC), or with O_DIRECTORY too for paths to start from (PF_SEARCH),
 * which is EACCES for who may not. -1 with errno.
 */
static int open_file(int dirfd, const char *path, int flags, mode_t mode)
{
	int fd = openat(dirfd, path, flags | O_CLOEXEC, mode), e = 0;
	struct stat st;

	if (fd < 0 || !(flags & O_PATH))
		return fd;
	if (fstat(fd, &st) < 0)
		e = errno;
	else if (S_ISLNK(st.st_mode)) /* with O_NOFOLLOW */
		e = ELOOP;
	else if (!(flags & O_DIRECTORY) && !S_ISREG(st.st_mode))
		e = S_ISDIR(st.st_mode) ? EISDIR : EACCES;
	else if (syscall(SYS_faccessat2, fd, "", X_OK, AT_EMPTY_PATH | AT_EACCESS) < 0)
		e = errno;
	if (!e)
		return fd;
	close(fd);
	errno = e;
	return -1;
}

/* One file action, in become(): an errno. */
static int act(struct action *a)
{
	int fd, fl;

	switch (a->op) {
	case 1:
		/* Onto itself: it is only no longer close-on-exec. */
		return (a->arg == a->fd ? fcntl(a->fd, F_SETFD, 0) : dup3(a->arg, a->fd, 0)) < 0 ? errno : 0;
	case 2:
		close(a->fd);
		return 0;
	case 3:
		fd = open_file(AT_FDCWD, a->path, a->arg, a->mode);
		if (fd < 0)
			return errno;
		if (fd != (int)a->fd) {
			int e = dup3(fd, a->fd, 0) < 0 ? errno : 0;

			close(fd);
			return e;
		}
		return fcntl(fd, F_SETFD, 0) < 0 ? errno : 0;
	case 5:
		return chdir(a->path) < 0 ? errno : 0;
	case 6:
		return fchdir(a->fd) < 0 ? errno : 0;
	default:
		fl = fcntl(a->fd, F_GETFL);
		if (fl < 0)
			return errno;
		if (fl & O_NONBLOCK) {
			a->undo = fcntl(a->fd, F_DUPFD_CLOEXEC, 512);
			if (a->undo < 0 || fcntl(a->fd, F_SETFL, fl & ~O_NONBLOCK) < 0)
				return errno;
		}
		return 0;
	}
}

/*
 * Turn into the program of `p`, in a child or do_exec()'s thread, whose
 * descriptors, cwd, umask and credentials are its own (the memory is this
 * process's: so system calls for the ids, as libc's setuid() would have every
 * thread do it). Every signal is blocked. Returns only when it failed, with
 * why. The kernel marks this memory undumpable at a change of ids, so that
 * nobody with the new ones can ptrace who shares it; that stays with this
 * process.
 */
static int become(struct plan *p)
{
	int e = 0, front = 0;

	if (p->flags & SP_UMASK)
		umask(p->umask);
	if (*p->cwd && chdir(p->cwd) < 0)
		return errno;
	/* kwwasi's own descriptors are close-on-exec, but no action (or `tty`) is to find them. */
	for (const uint8_t *o = (const uint8_t *)own; (p->n_actions || p->flags & SP_TTY) && (o = memchr(o, 1, (const uint8_t *)own + OWN_MAX - o)); o++)
		close(o - (const uint8_t *)own);
	for (uint32_t i = 0; !e && i < p->n_actions; i++)
		e = act(&p->actions[i]);
	if (!e && (p->flags & SP_SETCTTY) && ioctl(p->tty, TIOCSCTTY, 0) < 0)
		e = errno;
	/* SIGTTOU is blocked, so this is done from the background too. */
	if (!e && (p->flags & SP_FOREGROUND) && (ioctl(p->tty, TIOCGPGRP, &front) < 0 || ioctl(p->tty, TIOCSPGRP, &(pid_t){ getpgrp() }) < 0))
		e = errno;
	if (!e && (((p->flags & SP_SETGROUPS) && syscall(SYS_setgroups, p->n_groups, p->groups)) ||
			((p->flags & SP_SETGID) && syscall(SYS_setgid, p->gid)) ||
			((p->flags & SP_SETUID) && syscall(SYS_setuid, p->uid))))
		e = errno;
	if (!e) {
		kmask(SIG_SETMASK, p->mask);
		e = exec_found(p);
		kmask(SIG_SETMASK, ~LIBC_SIGS);
	}
	/* O_NONBLOCK is the open file's, which the program has too. */
	for (uint32_t i = p->n_actions; i--;)
		if (p->actions[i].undo >= 0)
			fcntl(p->actions[i].undo, F_SETFL, fcntl(p->actions[i].undo, F_GETFL) | O_NONBLOCK);
	/* The terminal, as it was. Given up, not left to this session's end, which would hang up one that is no pseudoterminal. */
	if (front > 0)
		ioctl(p->tty, TIOCSPGRP, &front);
	if (p->flags & SP_SETCTTY)
		ioctl(p->tty, TIOCNOTTY);
	return e;
}

/*
 * R_SPAWN_PROC and R_EXEC: u32 flags (SP_*), u32 pgroup, u32 umask, u64
 * signal mask, u64 signals set to their default, string path, string cwd ("":
 * this process's), u32 argc, strings, u32 envc, strings, u32 n, then n file
 * actions (struct action), each u32 op, fd, arg, mode, string path, with any of
 * SP_TTY u32 the terminal's descriptor, with any of SP_SCHED u32 policy, i32
 * priority, and with any of SP_IDS u32 uid, u32 gid, u32 n, n x u32 group. A string has its length and its NUL, and is used in place. An errno; free_plan() in any case.
 */
static int read_plan(struct req *r, struct plan *p)
{
	extern char **environ;

	*p = (struct plan){ .flags = ru32(r), .n_actions = 0 };
	p->pgroup = ru32(r);
	p->umask = ru32(r);
	p->mask = ru64(r) & ~LIBC_SIGS;
	p->dfl = ru64(r);
	p->path = rcstr(r);
	p->cwd = rcstr(r);
	if (r->bad || (p->flags & ~SP_ALL) || (p->flags & (SP_SETCTTY | SP_SETSID)) == SP_SETCTTY)
		return EINVAL;
	if (r->end - r->p > LINUX_MAX)
		return E2BIG;
	for (int i = 0; i < 2; i++) {
		uint32_t n = ru32(r);

		if (r->bad || n > (size_t)(r->end - r->p) / 4)
			return EINVAL;
		p->vec[i] = calloc(n + 1, sizeof(char *));
		if (!p->vec[i])
			return ENOMEM;
		for (uint32_t j = 0; j < n; j++)
			p->vec[i][j] = rcstr(r);
	}
	p->envp = p->flags & SP_INHERIT_ENV ? environ : p->vec[1];
	uint32_t n = ru32(r);
	if (r->bad || n > (size_t)(r->end - r->p) / 16)
		return EINVAL;
	p->actions = calloc(n + 1, sizeof(*p->actions));
	if (!p->actions)
		return ENOMEM;
	for (uint32_t i = 0; i < n; i++) {
		struct action *a = &p->actions[i];

		*a = (struct action){ .op = ru32(r), .undo = -1 };
		a->fd = ru32(r);
		a->arg = ru32(r);
		a->mode = ru32(r);
		a->path = rcstr(r);
		if (r->bad || a->op < 1 || a->op > 6)
			return EINVAL;
		if ((a->op != 5 && a->fd > INT32_MAX) || (a->op == 1 && a->arg > INT32_MAX))
			return EBADF;
	}
	p->n_actions = n;
	if (p->flags & SP_TTY) {
		p->tty = ru32(r);
		if (r->bad)
			return EINVAL;
	}
	if (p->flags & SP_SCHED) {
		p->policy = ru32(r);
		p->priority = ru32(r);
		if (r->bad)
			return EINVAL;
	}
	if (p->flags & SP_IDS) {
		p->uid = ru32(r);
		p->gid = ru32(r);
		p->n_groups = ru32(r);
		p->groups = r->p;
		if (r->bad || p->n_groups > GROUPS_MAX || p->n_groups * 4ull > (size_t)(r->end - r->p))
			return EINVAL;
	}
	pthread_mutex_lock(&lim_lock);
	memcpy(p->lim, lim, sizeof(lim));
	p->lims = lim_own;
	pthread_mutex_unlock(&lim_lock);
	return find_dirs(p);
}

static void free_plan(struct plan *p)
{
	free(p->vec[0]);
	free(p->vec[1]);
	free(p->actions);
	free(p->file);
	free(p->shell);
	free(p->nameless);
}

/*
 * The policy and priority of a new program, in its child or do_exec()'s thread:
 * those asked for (an errno), or the process's (`pid`, this one). The kernel
 * gives it those of the thread that makes it, which may have its own.
 */
static int schedule(const struct plan *p, pid_t pid)
{
	int policy = syscall(SYS_sched_getscheduler, pid), priority = 0;

	if (p->flags & SP_SCHED)
		return syscall(SYS_sched_setscheduler, 0, p->flags & SP_SETSCHEDULER ? (int)p->policy : policy, &p->priority) < 0 ? errno : 0;
	if (policy >= 0 && !syscall(SYS_sched_getparam, pid, &priority))
		syscall(SYS_sched_setscheduler, 0, policy, &priority);
	return 0;
}

/* The child of do_spawn_proc(), every signal blocked, until its exec or its end. */
static int child(void *arg)
{
	struct plan *p = arg;
	/* No handler of this process may run in it. What is ignored stays so unless `dfl` has it. */
	const uint64_t handled = sig_caught | BIT(SIGCHLD) | BIT(SIGSYNCCALL);

	for (int sig = 1; sig <= 64; sig++) {
		struct ksigaction sa = { 0 };

		if (!(p->dfl & BIT(sig)) && (!(handled & BIT(sig)) || ksigaction(sig, NULL, &sa) || sa.handler == SIG_IGN))
			continue;
		sa = (struct ksigaction){ 0 };
		ksigaction(sig, &sa, NULL);
	}
	if (((p->flags & SP_SETSID) && setsid() < 0) || ((p->flags & SP_SETPGROUP) && setpgid(0, p->pgroup) < 0))
		p->err = errno;
	else if (!(p->err = schedule(p, getppid())))
		p->err = become(p);
	_exit(127);
}

/*
 * R_SPAWN_PROC -> u32 pid; an exec that failed is the errno here, and leaves no
 * child. The child is vfork()'s: it shares this memory while this thread
 * waits, thread-local variables too. Until its exec it is none to wait4() and
 * SIGCHLD, which other threads may use meanwhile (no exit signal: the kernel
 * sets SIGCHLD at the exec, and only __WCLONE finds it before).
 */
static int do_spawn_proc(struct req *r, struct buf *out)
{
	struct plan p;
	_Alignas(16) char stack[16384];
	int e = read_plan(r, &p);

	if (!e) {
		uint64_t old = kmask(SIG_BLOCK, ~0ull);
		pid_t pid = clone(child, stack + sizeof(stack), CLONE_VM | CLONE_VFORK, &p), dead;

		e = pid < 0 ? errno : p.err;
		kmask(SIG_SETMASK, old);
		if (pid > 0) {
			while ((dead = waitpid(pid, NULL, __WCLONE | (e ? 0 : WNOHANG))) < 0 && errno == EINTR)
				;
			/* A signal killed it before its exec. */
			if (!e && dead == pid)
				e = EAGAIN;
		}
		if (!e)
			bu32(out, pid);
	}
	free_plan(&p);
	return e;
}

/* Held by an exec and by a change of ids: libc's setuid() kills the process when its threads have different ones. */
static pthread_mutex_t exec_lock = PTHREAD_MUTEX_INITIALIZER;

static void *exec_thread(void *arg)
{
	struct plan *p = arg;

	in_exec = 1;
	p->err = unshare(CLONE_FS | (p->n_actions ? CLONE_FILES : 0)) < 0 ? errno : schedule(p, getpid());
	if (!p->err)
		p->err = become(p);
	return NULL;
}

static void on_nothing(int sig)
{
	(void)sig;
}

static uint64_t started_ignored(void);
static void mq_asked(int before);

/*
 * R_EXEC: returns only when it failed, with the errno, and nothing of this
 * process has changed. For that a thread of its own does it, with a cwd, a
 * umask, descriptors and credentials that it shares with no other (kwwasi's
 * top): they become the process's if the exec succeeds, and else end with it.
 */
static int do_exec(struct req *r)
{
	struct plan p;
	pthread_attr_t a;
	pthread_t t;
	uint64_t old, ign = 0;
	int e = read_plan(r, &p);

	if (!e && (p.flags & (SP_SETSID | SP_SETPGROUP | SP_TTY)))
		e = EINVAL;
	if (!e) {
		started_ignored();
		pthread_mutex_lock(&exec_lock);
		if (p.n_actions)
			mq_asked(1);
		/* A handler becomes the default at the exec, and until then this one is as good as ignoring. */
		for (int sig = 1; sig <= 64; sig++) {
			struct ksigaction sa;

			if ((p.dfl & BIT(sig)) && !ksigaction(sig, NULL, &sa) && sa.handler == SIG_IGN &&
				!sigaction(sig, &(struct sigaction){ .sa_handler = on_nothing, .sa_flags = SA_RESTART }, NULL))
				ign |= BIT(sig);
		}
		pthread_attr_init(&a);
		pthread_attr_setstacksize(&a, 128 << 10);
		old = kmask(SIG_BLOCK, ~LIBC_SIGS);
		e = pthread_create(&t, &a, exec_thread, &p);
		kmask(SIG_SETMASK, old);
		pthread_attr_destroy(&a);
		if (!e) {
			pthread_join(t, NULL);
			e = p.err;
		}
		for (int sig = 1; sig <= 64; sig++)
			if (ign & BIT(sig))
				signal(sig, SIG_IGN);
		if (p.n_actions)
			mq_asked(0);
		pthread_mutex_unlock(&exec_lock);
		/* One that came to that thread. */
		if (sig_pending) {
			(void)!write(sig_ev, &(uint64_t){ 1 }, 8);
			pthread_mutex_lock(&sig_lock);
			sig_sync();
			pthread_mutex_unlock(&sig_lock);
		}
	}
	free_plan(&p);
	return e;
}

/* R_SETIDS: by libc's functions, which change every thread's (the kernel's change the caller's alone). */
static int do_setids(struct req *r)
{
	uint32_t what = ru32(r), n = ru32(r), b = 0, c = 0;
	const uint8_t *groups = r->p;
	struct ksigaction sa;
	int e;

	if (what < 4) {
		b = ru32(r);
		c = ru32(r);
	}
	if (r->bad || what > 4 || (what == 4 && (n > GROUPS_MAX || n * 4ull > (size_t)(r->end - r->p))))
		return EINVAL;
	pthread_mutex_lock(&exec_lock);
	/* With threads, libc leaves its signal for this ignored, which a child or an exec would inherit. */
	ksigaction(SIGSYNCCALL, NULL, &sa);
	e = what == 0 ? setuid(n) : what == 1 ? setgid(n) : what == 2 ? setresuid(n, b, c) : what == 3 ? setresgid(n, b, c) : setgroups(n, (const gid_t *)groups);
	e = e < 0 ? errno : 0;
	ksigaction(SIGSYNCCALL, &sa, NULL);
	pthread_mutex_unlock(&exec_lock);
	return e;
}

/* The signals that were ignored when this process started: looked up before the first change of one (do_sigaction(), do_exec()), as few programs ask. */
static uint64_t started_ignored(void)
{
	static uint64_t ign;
	static int known;

	pthread_mutex_lock(&sig_lock);
	for (int sig = 1; !known && sig <= 64; sig++) {
		struct ksigaction sa;

		if (!ksigaction(sig, NULL, &sa) && sa.handler == SIG_IGN)
			ign |= BIT(sig);
	}
	known = 1;
	pthread_mutex_unlock(&sig_lock);
	return ign;
}

/* R_SIGMASK: this thread's signal mask, as pthread_sigmask(). */
static int do_sigmask(uint32_t how, uint64_t set, uint64_t *old)
{
	if (how > 2)
		return EINVAL;
	/* arm64's SIG_BLOCK, SIG_UNBLOCK and SIG_SETMASK are 0, 1 and 2. */
	*old = kmask(how, how == SIG_UNBLOCK ? set : set & ~LIBC_SIGS);
	set = kmask(SIG_BLOCK, 0);
	chld_blocked = !!(set & BIT(SIGCHLD));
	if (!thread_conn)
		first_blocks = set;
	return 0;
}

/* With threads_lock and notes_lock: signals of `mask` were taken, and end no call of a thread that has none of them left. */
static void unhear(uint64_t mask)
{
	sig_new &= ~mask | sig_pending | first_thread.own;
	for (struct thread *t = threads; t; t = t->next) {
		t->fresh &= ~mask | sig_pending | t->own;
		t->heard &= ~mask | sig_pending | t->own;
	}
}

/* The caught signals in `mask`, which are taken, with all that is known of them; the others stay, in `left` (R_SIGTAKE). */
static uint64_t take(uint64_t mask, uint64_t *left)
{
	uint64_t old = sig_mine(), held;
	int n = 0;

	*left = old & ~mask;
	if (!(old & mask))
		return 0;
	pthread_mutex_lock(&sig_lock);
	held = kmask(SIG_BLOCK, ~LIBC_SIGS);
	pthread_mutex_lock(&threads_lock);
	notes_lock();
	old = sig_mine();
	sig_pending &= ~mask;
	n_own -= __builtin_popcountll(me->own & mask);
	me->own &= ~mask;
	unhear(mask);
	for (int i = 0; i < n_notes; i++)
		if ((mask & BIT(notes[i].sig)) && (!note_for[i] || note_for[i] == me->tid)) {
			heard(&notes[i]);
		} else {
			note_for[n] = note_for[i];
			notes[n++] = notes[i];
		}
	n_notes = n;
	notes_unlock();
	pthread_mutex_unlock(&threads_lock);
	kmask(SIG_SETMASK, held);
	sig_sync();
	pthread_mutex_unlock(&sig_lock);
	*left = old & ~mask;
	return old & mask;
}

/* The caught signals in `mask` that were sent to thread `t` alone, or (NULL) to any one, are gone. */
static void drop_own(struct thread *t, uint64_t mask)
{
	uint64_t held;
	int n = 0;

	if (!n_own)
		return;
	pthread_mutex_lock(&sig_lock);
	held = kmask(SIG_BLOCK, ~LIBC_SIGS);
	pthread_mutex_lock(&threads_lock);
	notes_lock();
	for (int i = 0; i < n_notes; i++)
		if (!note_for[i] || (t && note_for[i] != t->tid) || !(mask & BIT(notes[i].sig))) {
			note_for[n] = note_for[i];
			notes[n++] = notes[i];
		}
	n_notes = n;
	for (struct thread *u = threads; u; u = u->next)
		if (!t || t == u) {
			n_own -= __builtin_popcountll(u->own & mask);
			u->own &= ~mask;
		}
	unhear(mask);
	notes_unlock();
	pthread_mutex_unlock(&threads_lock);
	kmask(SIG_SETMASK, held);
	sig_sync();
	pthread_mutex_unlock(&sig_lock);
}

/* One of them: the lowest signal, the oldest of its number. 0 if there is none. */
static int take_one(uint64_t mask, struct note *out)
{
	int at = -1, more = 0;
	uint64_t held;

	if (!(sig_mine() & mask))
		return 0;
	pthread_mutex_lock(&sig_lock);
	held = kmask(SIG_BLOCK, ~LIBC_SIGS);
	pthread_mutex_lock(&threads_lock);
	notes_lock();
	for (int i = 0; i < n_notes; i++)
		if ((mask & BIT(notes[i].sig)) && (!note_for[i] || note_for[i] == me->tid) && (at < 0 || notes[i].sig < notes[at].sig))
			at = i;
	if (at >= 0) {
		int alone = note_for[at];

		*out = notes[at];
		heard(out);
		n_notes--;
		memmove(notes + at, notes + at + 1, (n_notes - at) * sizeof(*notes));
		memmove(note_for + at, note_for + at + 1, (n_notes - at) * sizeof(*note_for));
		for (int i = at; i < n_notes; i++)
			more |= notes[i].sig == out->sig && note_for[i] == alone;
		if (!more) {
			if (alone) {
				me->own &= ~BIT(out->sig);
				n_own--;
			} else {
				sig_pending &= ~BIT(out->sig);
			}
			unhear(BIT(out->sig));
		}
	}
	notes_unlock();
	pthread_mutex_unlock(&threads_lock);
	kmask(SIG_SETMASK, held);
	sig_sync();
	pthread_mutex_unlock(&sig_lock);
	return at >= 0;
}

/* R_SIGACTION: what a signal does: its default, nothing, or a bit that R_SIGTAKE gives; `sa`: PP_SA_NOCLDSTOP (1) and PP_SA_NOCLDWAIT (2). */
static int do_sigaction(uint32_t sig, uint32_t how, uint32_t sa)
{
	int flags = SA_RESTART | (sa & 1 ? SA_NOCLDSTOP : 0) | (sa & 2 ? SA_NOCLDWAIT : 0);
	uint64_t bit, old;

	if (!sig || sig > 64 || (LIBC_SIGS & BIT(sig)) || sig == SIGKILL || sig == SIGSTOP || how > 2 || sa > (sig == SIGCHLD ? 3 : 0))
		return EINVAL;
	/* A fault here is kwwasi's, not the program's, and returning from its handler would repeat it. */
	if (sig == SIGSEGV || sig == SIGBUS || sig == SIGILL || sig == SIGFPE || sig == SIGTRAP || sig == SIGSYS)
		return EINVAL;
	started_ignored();
	bit = 1ull << (sig - 1);
	/* The kernel sends them for a terminal's read, write or ioctl from the background, which would send them again for ever: EINTR, as POSIX has it. */
	if (sig == SIGTTIN || sig == SIGTTOU)
		flags = 0;
	/*
	 * SIGCHLD's default is a handler here too (chld_nap()), but one that waits
	 * blocked is dropped, as by any default that ignores a signal. Ignored, or with
	 * SA_NOCLDWAIT, the kernel reaps the children, and a wait ends with ECHILD.
	 */
	if (sig == SIGCHLD) {
		if (how == 0)
			signal(sig, SIG_DFL);
		chld_ignored = how == 1 || (sa & 2);
		chld_nostop = sa & 1;
	}
	if (how == 2) {
		sig_caught |= bit;
		sig_on = 1;
	}
	if (how == 2 || (how == 0 && sig == SIGCHLD) ? catch(sig, flags) < 0 : signal(sig, how ? SIG_IGN : SIG_DFL) == SIG_ERR) {
		sig_caught &= ~bit;
		return errno;
	}
	/* A child's end that came while there was no handler. */
	if (how == 0 && sig == SIGCHLD)
		(void)!write(sig_ev, &(uint64_t){ 1 }, 8);
	if (how != 2) {
		if (how == 1)
			by_kernel &= ~bit;
		sig_caught &= ~bit;
		take(bit, &old);
		drop_own(NULL, bit);
	}
	return 0;
}

/* R_SIGQUEUE: sigqueue(). A process, not a group. */
static int do_sigqueue(int32_t pid, uint32_t sig, int32_t value)
{
	if (pid <= 0 || sig > 64)
		return EINVAL;
	return sigqueue(pid, sig, (union sigval){ .sival_int = value }) < 0 ? errno : 0;
}

/* What was just opened, as a descriptor of kwwasi's own: at 512 or above, close-on-exec; -1 with errno. */
static int own_new(int fd)
{
	int hi = fd < 0 ? -1 : fcntl(fd, F_DUPFD_CLOEXEC, 512), e = errno;

	if (fd >= 0)
		close(fd);
	if (hi >= 0 && hi < OWN_MAX)
		own[hi] = 1;
	errno = e;
	return hi;
}

static void own_close(int fd)
{
	if (fd >= 0 && fd < OWN_MAX)
		own[fd] = 0;
	if (fd >= 0)
		close(fd);
}

/* Every signal is blocked and notes_busy held, until let_go() of what this gives. */
static uint64_t hold(void)
{
	uint64_t old = kmask(SIG_BLOCK, ~LIBC_SIGS);

	notes_lock();
	return old;
}

static void let_go(uint64_t old)
{
	notes_unlock();
	kmask(SIG_SETMASK, old);
}

/* take_one() for R_SIGACCEPT: from the kernel if this thread holds back a lower one. */
static int accept_one(uint64_t mask, struct note *n)
{
	uint64_t held = 0, noted = sig_mine() & mask;

	syscall(SYS_rt_sigpending, &held, 8);
	held &= mask;
	if (held && (!noted || (held & -held) < (noted & -noted))) {
		uint64_t one = held & -held, old;
		siginfo_t si;
		int sig;

		old = hold();
		sig = syscall(SYS_rt_sigtimedwait, &one, &si, &(struct timespec){ 0 }, 8);
		if (sig > 0) {
			*n = note_of(sig, &si);
			if (n->timer >= 0 && timers[n->timer].kid >= 0)
				timers[n->timer].unheard = n->overrun;
			heard(n);
		}
		let_go(old);
		/* Else another thread was first, or it is of a timer that is no more. */
		if (sig > 0 && n->sig)
			return 1;
	}
	return take_one(mask, n);
}

/*
 * R_SIGWAIT: one caught signal in `mask`, waiting `ns` (-1: for ever) for it: 0, ETIMEDOUT, EINTR for another, or ECANCELED (wait_fds()).
 * With `held` (R_SIGACCEPT), also one that this thread blocks: a signalfd tells of those.
 */
static int await_signal(uint64_t mask, int64_t ns, struct note *n, int held, int *sfd)
{
	int64_t end = ns > 0 ? mono_ns() + ns : 0, left = ns;

	for (;;) {
		/* As chld_nap(): the event of thread_ev() ends the wait, but in another thread only for a signal that it hears of. */
		struct pollfd p[4] = { { .fd = -1 }, { .fd = thread_ev(), .events = POLLIN } };
		int k, nap;

		if (held ? accept_one(mask, n) : take_one(mask, n))
			return 0;
		if (!left)
			return ETIMEDOUT;
		if (held && *sfd < 0)
			*sfd = own_new(syscall(SYS_signalfd4, -1, &mask, 8, SFD_CLOEXEC | SFD_NONBLOCK));
		if (held)
			p[0] = (struct pollfd){ .fd = *sfd, .events = POLLIN };
		nap = (thread_conn || (held && *sfd < 0)) && (left < 0 || left > 20000000);
		sig_quiet = mask;
		k = wait_fds(p, 2, nap ? 20000000 : left);
		sig_quiet = 0;
		if (k < 0)
			return -k;
		if (ns > 0) {
			left = end - mono_ns();
			if (left < 0)
				left = 0;
		}
	}
}

static int do_sigwait(uint64_t mask, int64_t ns, struct note *n, int held)
{
	int fd = -1, e = await_signal(mask, ns, n, held, &fd);

	own_close(fd);
	return e;
}

/*
 * R_SIGFD: a new descriptor of sig_fd. on_signal() writes to kwwasi's own,
 * so the program may close its one, whose number then is another file's.
 */
static int do_sigfd(int *fd)
{
	int e = 0;

	pthread_mutex_lock(&sig_lock);
	if (sig_fd < 0) {
		int ev = eventfd(0, EFD_CLOEXEC | EFD_NONBLOCK), hi = ev < 0 ? -1 : fcntl(ev, F_DUPFD_CLOEXEC, 540);

		e = hi < 0 ? errno : 0;
		if (ev >= 0)
			close(ev);
		if (!e) {
			if (hi < OWN_MAX)
				own[hi] = 1;
			sig_fd = hi;
			sig_sync();
		}
	}
	if (!e && (*fd = fcntl(sig_fd, F_DUPFD_CLOEXEC, 0)) < 0)
		e = errno;
	pthread_mutex_unlock(&sig_lock);
	return e;
}

/* An inherited descriptor 3, kept while preopen() has "/" there, and the lowest number from 3 on that was not inherited. */
static int kept_fd = -1, preopen_fd = 3;

/*
 * OP_EXTEND: the program imports the POSIX or the Linux module. It has every
 * descriptor that was inherited, and its "/" at preopen_fd: with EXTEND_PATHS
 * the root, with no guess at what a path meant (KWWASI_CWD), else as preopen() made it.
 */
static void extend(uint32_t flags)
{
	struct ksigaction chld = { 0 };

	sig_ev = high(eventfd(0, EFD_CLOEXEC | EFD_NONBLOCK), 540);
	own[sig_ev] = 1;
	extended = 1;
	if (flags & EXTEND_PATHS)
		virt_fd = -1;
	if (flags & EXTEND_PATHS ? dup3(root_fd, preopen_fd, O_CLOEXEC) < 0 : preopen_fd != 3 && dup3(3, preopen_fd, O_CLOEXEC) < 0)
		die("dup3");
	if (virt_fd >= 0)
		virt_fd = preopen_fd;
	if (kept_fd >= 0) {
		if (dup3(kept_fd, 3, 0) < 0)
			die("dup3");
		own[kept_fd] = 0;
		close(kept_fd);
		kept_fd = -1;
	}
	forget_kind(3);
	forget_kind(preopen_fd);
	ksigaction(SIGCHLD, NULL, &chld);
	chld_ignored = chld.handler == SIG_IGN;
	if (!chld_ignored)
		catch(SIGCHLD, SA_RESTART);
	mask0 = kmask(SIG_UNBLOCK, LIBC_SIGS);
	chld_blocked = !!(mask0 & BIT(SIGCHLD));
	first_blocks = mask0 & ~LIBC_SIGS;
}

/*
 * R_FDFLAGS: a descriptor's own flags, PD_FD_CLOEXEC (1), the kernel's, and
 * PD_FD_CLOFORK (2, clofork[]).
 */
static int do_fdflags(int fd, int set, uint32_t *flags)
{
	int now = own_fd(fd) ? -1 : fcntl(fd, F_GETFD);

	if (now < 0)
		return EBADF;
	if (set) {
		if (*flags > 3)
			return EINVAL;
		if (*flags > 1 && fd >= CLOFORK_MAX)
			return ENOMEM;
		if (fcntl(fd, F_SETFD, *flags & 1 ? FD_CLOEXEC : 0) < 0)
			return errno;
		if (fd < CLOFORK_MAX)
			clofork[fd] = *flags >> 1;
		for (int end = clofork_end; *flags > 1 && end <= fd && !atomic_compare_exchange_weak(&clofork_end, &end, fd + 1);)
			;
	} else {
		*flags = (now & FD_CLOEXEC ? 1 : 0) | (fd < CLOFORK_MAX && clofork[fd] ? 2 : 0);
	}
	return 0;
}

/* R_LIMIT: PP_LIMIT_PROCESSES (7), PP_LIMIT_PROCESSORS (8) and PP_LIMIT_MEMORY (9), ~0 where it cannot be told. */
static int do_limit(uint32_t which, uint64_t *value)
{
	*value = ~0ull;
	if (which == 7) {
		FILE *f = fopen("/proc/sys/kernel/pid_max", "re");
		unsigned long max;

		if (f && fscanf(f, "%lu", &max) == 1)
			*value = max;
		if (f)
			fclose(f);
	} else if (which == 8) {
		long n = sysconf(_SC_NPROCESSORS_ONLN);

		if (n > 0)
			*value = n;
	} else if (which == 9) {
		struct sysinfo si;

		if (!sysinfo(&si))
			*value = (uint64_t)si.totalram * si.mem_unit;
	} else {
		return EINVAL;
	}
	return 0;
}

/* ------------------------------ descriptors ------------------------------- */

/*
 * wait_fds() of the program's own list, whose length poll() holds to
 * RLIMIT_NOFILE: where it leaves no room for the two more, what is looked at
 * is once each descriptor that is open, of which there are fewer.
 */
static int wait_list(struct pollfd *p, uint32_t n, int64_t ns)
{
	struct rlimit l;
	struct pollfd *q;
	uint32_t *at, m = 0, none = 0;
	int k;

	if (getrlimit(RLIMIT_NOFILE, &l) < 0 || n + 2ull <= l.rlim_cur)
		return wait_fds(p, n, ns);
	/* at[fd]: 1 more than its place in q. */
	q = calloc(l.rlim_cur + 2, sizeof(*q));
	at = calloc(l.rlim_cur, sizeof(*at));
	if (!q || !at) {
		free(q);
		free(at);
		return -ENOMEM;
	}
	for (uint32_t i = 0; i < n; i++) {
		int fd = p[i].fd;

		if (fd < 0)
			continue;
		if ((rlim_t)fd >= l.rlim_cur || (!at[fd] && fcntl(fd, F_GETFD) < 0)) {
			p[i].revents = POLLNVAL;
			none++;
			continue;
		}
		if (!at[fd]) {
			q[m].fd = fd;
			at[fd] = ++m;
		}
		q[at[fd] - 1].events |= p[i].events;
	}
	k = wait_fds(q, m, none ? 0 : ns);
	if (k >= 0) {
		k = none;
		for (uint32_t i = 0; i < n; i++)
			if (p[i].fd >= 0 && !p[i].revents) {
				p[i].revents = q[at[p[i].fd] - 1].revents & (p[i].events | POLLERR | POLLHUP | POLLNVAL);
				k += p[i].revents != 0;
			}
	}
	free(q);
	free(at);
	return k;
}

/*
 * R_PPOLL: ppoll(). With a mask, that is this thread's from the moment at which
 * nothing was ready: as on Linux, one held back stays so if there was. Those that only
 * the mask lets through are noted as it is set (on_signal()), before the wait: so no
 * wait is needed for them, nor time for one.
 */
static int do_ppoll(struct req *r, struct buf *out)
{
	uint32_t n = ru32(r);
	uint64_t ns = ru64(r);
	uint32_t masked = ru32(r);
	uint64_t mask = ru64(r), old, held = 0;
	struct rlimit l = { 0 };
	struct pollfd *p;
	int k, e;

	if (r->bad || (uint64_t)(r->end - r->p) != n * 8ull)
		return EINVAL;
	/* The program's own limit. */
	e = do_rlimit(RLIMIT_NOFILE, 0, &l);
	if (e || n > l.rlim_cur)
		return e ? e : EINVAL;
	p = calloc(n + 2ull, sizeof(*p)); /* and wait_fds()'s two */
	if (!p)
		return ENOMEM;
	if (n)
		memcpy(p, r->p, n * sizeof(*p));
	for (uint32_t i = 0; i < n; i++) {
		p[i].fd = poll_fd(p[i].fd);
		p[i].revents = 0;
	}
	/* 146 years are for ever. */
	k = wait_list(p, n, masked || !ns ? 0 : ns >> 62 ? -1 : (int64_t)ns);
	if (masked && !k) {
		syscall(SYS_rt_sigpending, &held, sizeof(held));
		/* One for the process that this mask holds back is another thread's to hear of (on_signal()). */
		if (!thread_conn)
			first_blocks = mask & ~LIBC_SIGS;
		old = kmask(SIG_SETMASK, mask & ~LIBC_SIGS);
		held &= ~mask & sig_caught & sig_mine();
		if (held) {
			*sig_fresh() &= ~held;
			k = -EINTR;
		} else if (ns) {
			k = wait_list(p, n, ns >> 62 ? -1 : (int64_t)ns);
		}
		kmask(SIG_SETMASK, old);
		if (!thread_conn)
			first_blocks = old;
	}
	if (k >= 0) {
		bu32(out, k);
		for (uint32_t i = 0; i < n; i++)
			bput(out, &p[i].revents, 2);
	}
	free(p);
	return k < 0 ? -k : 0;
}

static long sock_send(int fd, const uint8_t *data, size_t n, size_t whole, int flags, int moved, const void *addr, socklen_t addr_n, const int *fds, uint32_t n_fds);

/* R_READ_ON. */
static int read_on(struct req *r, struct buf *out)
{
	int fd = ru32(r);
	uint32_t len = ru32(r);
	uint64_t off = ru64(r);
	ssize_t n = 0;
	void *p;

	if (r->bad || own_fd(fd))
		return EBADF;
	if (len > MAX_FRAME / 2)
		len = MAX_FRAME / 2;
	p = bspace(out, len);
	if (!may_block(fd))
		n = off == ~0ull ? read(fd, p, len) : pread(fd, p, len, off);
	out->len -= len - (n > 0 ? n : 0);
	return 0;
}

/* R_WRITE_ON. */
static int write_on(struct req *r, struct buf *out)
{
	int fd = ru32(r), fl = fcntl(fd, F_GETFL);
	uint64_t off = ru64(r);
	size_t len = r->end - r->p;
	struct rlimit l;
	struct stat st;
	ssize_t n = 0;

	if (r->bad || own_fd(fd))
		return EBADF;
	if (off == ~0ull && fd_kind(fd) == KIND_SOCK) {
		n = sock_send(fd, r->p, len, 0, MSG_NOSIGNAL, 1, NULL, 0, NULL, 0);
	} else if (!fstat(fd, &st) && S_ISREG(st.st_mode) && !getrlimit(RLIMIT_FSIZE, &l) &&
		(uint64_t)(fl & O_APPEND ? st.st_size : off == ~0ull ? lseek(fd, 0, SEEK_CUR) : (off_t)off) >= l.rlim_cur) {
		/* All in one, the write would have ended at the limit, short. */
	} else if (!may_block(fd) || !wait_ready(fd, POLLOUT)) {
		n = off == ~0ull ? write(fd, r->p, len) : pwrite(fd, r->p, len, off);
	}
	bu32(out, n > 0 ? n : 0);
	return 0;
}

/*
 * R_LISTENERS, from /proc/net/tcp and tcp6: on each line an address and a port in
 * hexadecimal, the first in words as they are in memory, those of the other end, and the
 * state, 0A for one that listens. Each address once: with SO_REUSEPORT several have it.
 */
static int do_listeners(struct buf *out)
{
	static const char *const files[] = { "/proc/net/tcp", "/proc/net/tcp6" };
	size_t base = out->len, cap = 0;
	char *line = NULL;
	int found = 0;

	for (int six = 0; six < 2; six++) {
		FILE *f = fopen(files[six], "re");

		if (!f) {
			/* A kernel without one of them. */
			if (errno == ENOENT)
				continue;
			free(line);
			return errno;
		}
		found = 1;
		while (getline(&line, &cap, f) > 0) {
			uint32_t a[4] = { 0 };
			unsigned int port, state;
			char ip[INET6_ADDRSTRLEN], text[INET6_ADDRSTRLEN + 16];
			size_t n, at = base;

			if ((six ? sscanf(line, " %*[^:]: %8x%8x%8x%8x:%x %*[^ ] %x", &a[0], &a[1], &a[2], &a[3], &port, &state) != 6 :
				sscanf(line, " %*[^:]: %8x:%x %*[^ ] %x", &a[0], &port, &state) != 3) || state != 0x0a)
				continue;
			inet_ntop(six ? AF_INET6 : AF_INET, a, ip, sizeof(ip));
			n = snprintf(text, sizeof(text), six ? "[%s]:%u\n" : "%s:%u\n", ip, port);
			while (at < out->len) {
				size_t have = (uint8_t *)memchr(out->p + at, '\n', out->len - at) - (out->p + at) + 1;

				if (have == n && !memcmp(out->p + at, text, n))
					break;
				at += have;
			}
			if (at == out->len)
				bput(out, text, n);
		}
		fclose(f);
	}
	free(line);
	return found ? 0 : ENOSYS;
}

/* ---------------------------------- fork ---------------------------------- */

/* Held while a thread connects to the host, whose descriptor is not marked as this process's own (own[]) from its start, and by do_fork(). */
static pthread_mutex_t connect_lock = PTHREAD_MUTEX_INITIALIZER;
/* Of the semaphores by name (sems[]). */
static pthread_mutex_t sems_lock = PTHREAD_MUTEX_INITIALIZER;
static void ipc_forked(void), threads_forked(uint64_t blocked);

/* Which eventfd is open at fd (the kernel's number of it), or -1 for no eventfd. */
static long eventfd_id(int fd)
{
	char path[48], line[128];
	long id = -1;
	ssize_t n;
	FILE *f;

	snprintf(path, sizeof(path), "/proc/self/fd/%d", fd);
	n = readlink(path, line, sizeof(line) - 1);
	if (n < 0)
		return -1;
	line[n] = 0;
	if (strcmp(line, "anon_inode:[eventfd]"))
		return -1;
	snprintf(path, sizeof(path), "/proc/self/fdinfo/%d", fd);
	f = fopen(path, "re");
	while (f && id < 0 && fgets(line, sizeof(line), f))
		sscanf(line, "eventfd-id: %ld", &id);
	if (f)
		fclose(f);
	return id;
}

/* Another eventfd at fd, with its flags; an errno. */
static int renew_eventfd(int fd)
{
	int cloexec = fcntl(fd, F_GETFD), fl = fcntl(fd, F_GETFL), ev = eventfd(0, EFD_CLOEXEC), e = 0;

	if (ev < 0 || fcntl(ev, F_SETFL, fl) < 0 || dup3(ev, fd, cloexec & FD_CLOEXEC ? O_CLOEXEC : 0) < 0)
		e = errno;
	if (ev >= 0)
		close(ev);
	return e;
}

/*
 * In a child of do_fork(), whose one thread this is, with every signal
 * blocked (which `blocked` will be again): what is still the parent's is
 * dropped, and the child gets a connection of its own. An errno.
 */
static int forked(uint64_t blocked)
{
	struct buf f = { 0 };
	uint32_t n = 0;
	size_t count;
	int e;

	/* It is the program's own thread now, whichever asked: with the process's schedule, which the kernel gave to the parent's first one. */
	if (thread_conn)
		schedule(&(struct plan){ 0 }, getppid());
	thread_conn = 0;
	threaded = 0;
	/* Signals that came for the parent. */
	sig_pending = sig_new = 0;
	sig_quiet = by_kernel = 0;
	n_notes = 0;
	/* The kernel's are the parent's alone too. */
	memset(timers, 0, sizeof(timers));
	cpu_timers = 0;
	process_cpu = 0;
	threads_forked(blocked);
	ipc_forked();
	/* The parent's connections, which are not to outlive it here, and what its threads wait with. */
	for (int fd = 0; fd < OWN_MAX; fd++)
		if (own[fd] && fd != root_fd && fd != sig_ev && fd != sig_fd) {
			close(fd);
			own[fd] = 0;
		}
	rx.len = rx_at = 0;
	/* The eventfds are shared with the parent: its signals are not to be seen here, nor this one's there. The program may have sig_fd at any number. */
	e = renew_eventfd(sig_ev);
	if (!e && sig_fd >= 0) {
		long id = eventfd_id(sig_fd);
		DIR *d = id < 0 ? NULL : opendir("/proc/self/fd");
		int was = sig_fd;

		e = renew_eventfd(was);
		for (struct dirent *at; !e && d && (at = readdir(d));) {
			int fd = atoi(at->d_name), cloexec;

			if (at->d_name[0] == '.' || fd == was || eventfd_id(fd) != id)
				continue;
			cloexec = fcntl(fd, F_GETFD) & FD_CLOEXEC;
			if (dup3(was, fd, cloexec ? O_CLOEXEC : 0) < 0)
				e = errno;
		}
		if (d)
			closedir(d);
	}
	if (e)
		return e;

	bframe(&f);
	bu32(&f, KWWASI_VERSION);
	bput(&f, token, TOKEN);
	bu32(&f, getpid());
	bu32(&f, getppid());
	count = f.len;
	bu32(&f, 0);
	for (int fd = 0; fd < clofork_end; fd++)
		if (clofork[fd]) {
			close(fd);
			forget_kind(fd);
			bu32(&f, fd);
			n++;
		}
	clofork_end = 0;
	memcpy(f.p + count, &n, 4);
	memcpy(f.p, (uint32_t[2]){ OP_FORKED, f.len - HDR }, HDR);
	sock = connect_host();
	if (sock < 0)
		e = errno;
	/* Not send_all(): a failure goes to the parent as an error. */
	for (size_t at = 0; !e && at < f.len;) {
		ssize_t w = send(sock, f.p + at, f.len - at, MSG_NOSIGNAL);

		if (w > 0)
			at += w;
		else if (!w || errno != EINTR)
			e = w ? errno : EPIPE;
	}
	free(f.p);
	return e;
}

/*
 * R_FORK: this process's fork(), whose errno it is, or EAGAIN for a child that ended before
 * the host knew of it. Returns in both: in the child, which serves its own
 * connection from here on, as a request that has no REPLY (host_spoke). The locks are held so that
 * no other thread is in the middle of what they guard: it is not there in the child to finish it.
 */
static int do_fork(struct buf *out)
{
	pthread_mutex_t *const locks[] = { &exec_lock, &lim_lock, &sig_lock, &connect_lock, &sems_lock, &threads_lock };
	const int n_locks = sizeof(locks) / sizeof(*locks);
	int p[2], e = 0;
	uint64_t held;
	pid_t pid;

	for (int i = 0; i < n_locks; i++)
		pthread_mutex_lock(locks[i]);
	held = kmask(SIG_BLOCK, ~LIBC_SIGS);
	pid = socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, p) < 0 ? -1 : 0;
	if (pid < 0) {
		e = EAGAIN; /* no descriptor for it, which is no error of fork()'s */
	} else {
		notes_lock();
		pid = fork();
		if (pid < 0)
			e = errno;
		notes_unlock();
		if (!pid) {
			close(p[0]);
			e = forked(held);
			send(p[1], &e, sizeof(e), MSG_NOSIGNAL); /* no signal if the parent was killed meanwhile */
			if (e)
				_exit(127);
		}
		close(p[1]);
		if (pid) {
			ssize_t n = 0;

			while (pid > 0 && (n = read(p[0], &e, sizeof(e))) < 0 && errno == EINTR)
				;
			close(p[0]);
			if (pid > 0 && n != sizeof(e))
				e = EAGAIN;
			if (pid > 0 && e)
				while (waitpid(pid, NULL, 0) < 0 && errno == EINTR)
					;
		}
	}
	kmask(SIG_SETMASK, held);
	for (int i = n_locks; i--;)
		pthread_mutex_unlock(locks[i]);
	if (!pid)
		host_spoke = 1;
	else if (!e)
		bu32(out, pid);
	return e;
}

/* --------------------------- timers and clocks ---------------------------- */

static struct thread *thread_of(int tid);

static uint64_t clock_ns(clockid_t id)
{
	struct timespec ts;

	clock_gettime(id, &ts);
	return ts.tv_sec * 1000000000ull + ts.tv_nsec;
}

static struct timespec duration(uint64_t ns)
{
	return (struct timespec){ .tv_sec = ns / 1000000000, .tv_nsec = ns % 1000000000 };
}

/* R_TIMER_CREATE: `clock` is WASI's (0 to 3), or 0x80000000 and a thread's number. */
static int timer_new(uint32_t clock, uint32_t sig, int32_t value, uint32_t *id)
{
	pid_t tid = clock == 3 ? gettid() : (pid_t)(clock & INT32_MAX);
	int thread = clock >= 3, i, e = 0;
	uint64_t old;

	if (clock > 3 && !(clock >> 31))
		return EINVAL;
	/* The thread ends after this, which then sees the timer (thread_over()), or it has ended. */
	pthread_mutex_lock(&threads_lock);
	if (thread && !thread_of(tid)) {
		pthread_mutex_unlock(&threads_lock);
		return EINVAL;
	}
	old = hold();
	for (i = 0; i < TIMERS_MAX && timers[i].used; i++)
		;
	if (i < TIMERS_MAX)
		timers[i] = (struct timer){ .used = 1, .kid = -1, .real = !clock, .gen = timers[i].gen + 1, .sig = sig, .value = value, .thread = thread, .tid = thread ? tid : 0 };
	if (i < TIMERS_MAX && clock < 2) {
		struct sigevent ev = { .sigev_notify = sig ? SIGEV_SIGNAL : SIGEV_NONE, .sigev_signo = sig, .sigev_value.sival_int = timer_mark(i) };

		if (syscall(SYS_timer_create, clock ? CLOCK_MONOTONIC : CLOCK_REALTIME, &ev, &timers[i].kid) < 0) {
			e = errno;
			timers[i].used = 0;
		}
	}
	let_go(old);
	pthread_mutex_unlock(&threads_lock);
	if (i == TIMERS_MAX)
		return EAGAIN;
	if (!e && clock >= 2)
		cpu_timers++;
	*id = i;
	return e;
}

/* R_TIMER_DELETE. A signal of it that was noted stays, as one of no timer. */
static int timer_end(uint32_t id)
{
	uint64_t old = hold();
	struct timer *t = id < TIMERS_MAX && timers[id].used ? &timers[id] : NULL;

	if (t) {
		if (t->kid >= 0)
			syscall(SYS_timer_delete, t->kid);
		else
			cpu_timers--;
		t->used = 0;
		for (int i = 0; i < n_notes; i++)
			if (notes[i].timer == (int)id) {
				notes[i].timer = -1;
				notes[i].overrun = 0;
			}
	}
	let_go(old);
	return t ? 0 : EINVAL;
}

/* Has the thread ended by whose CPU time `t` goes (thread_over())? */
static int timer_dead(const struct timer *t)
{
	return t->thread && t->tid < 0;
}

/* What is left of `t` and its interval, 0 and 0 if it is not going. */
static void timer_left(struct timer *t, uint64_t left[2])
{
	left[0] = left[1] = 0;
	if (t->kid >= 0) {
		struct itimerspec it = { 0 };

		syscall(SYS_timer_gettime, t->kid, &it);
		left[0] = it.it_value.tv_sec * 1000000000ull + it.it_value.tv_nsec;
		/* Put off (went_off()). */
		if (t->skipped && left[0] > t->every)
			left[0] = (left[0] - 1) % t->every + 1;
	} else if (t->at && !timer_dead(t)) {
		left[0] = t->fresh ? t->at : t->at > t->now ? t->at - t->now : 1;
	}
	if (left[0])
		left[1] = t->every;
}

/* The timer `t` by CPU time, whose clock says `now`: the signal if it goes off. With hold(). */
static void timer_ring(struct timer *t, uint64_t now)
{
	uint64_t times = 1, pending = 0;
	siginfo_t si = { .si_signo = t->sig, .si_code = SI_CPUTIMER };
	int i = t - timers;

	t->now = now;
	if (t->fresh) {
		t->fresh = 0;
		t->at = t->at < ~now ? t->at + now : ~0ull;
	}
	if (!t->at || now < t->at)
		return;
	if (t->every)
		times += (now - t->at) / t->every;
	t->at = t->every ? t->at + times * t->every : 0;
	if (!t->sig)
		return;
	/* One that was sent and is neither here nor held back was ignored. */
	syscall(SYS_rt_sigpending, &pending, 8);
	if (t->sent && (timer_noted(i) || (pending & BIT(t->sig)))) {
		t->unheard = add_overrun(t->unheard, times);
		return;
	}
	si.si_pid = getpid();
	si.si_uid = getuid();
	si.si_value.sival_int = timer_mark(i);
	t->unheard = add_overrun(0, times - 1);
	t->sent = !syscall(SYS_rt_sigqueueinfo, getpid(), t->sig, &si);
}

/*
 * R_TIMER_SET. A moment of the program's clock is one of this machine's by how
 * far off it is (`now`: the program's wall clock and its monotonic one), as they lag it
 * a little (the top): the timer is not to go off before the program's clock says so.
 */
static int timer_set(uint32_t id, uint32_t abs, uint64_t ns, uint64_t every, const uint64_t now[2], uint64_t left[2])
{
	uint64_t old = hold();
	struct timer *t = id < TIMERS_MAX && timers[id].used ? &timers[id] : NULL;
	int e = !t ? EINVAL : timer_dead(t) ? ESRCH : 0;

	if (e) {
		let_go(old);
		return e;
	}
	timer_left(t, left);
	t->every = ns ? every : 0;
	t->skipped = 0;
	t->last = 0;
	if (t->kid >= 0) {
		struct itimerspec it = { .it_interval = duration(t->every) };

		if (abs && ns) {
			int64_t at = (ns >> 62 ? 1ull << 62 : ns) - now[!t->real] + clock_ns(t->real ? CLOCK_REALTIME : CLOCK_MONOTONIC);

			ns = at > 0 ? at : 1;
		}
		it.it_value = duration(ns);
		if (syscall(SYS_timer_settime, t->kid, abs ? TIMER_ABSTIME : 0, &it, NULL) < 0)
			e = errno;
	} else {
		/* Of another thread it is not known what its clock says now, but once it calls. */
		t->fresh = ns && !abs && t->thread && t->tid != gettid();
		t->at = !ns || abs || t->fresh ? ns : ns < ~t->now ? t->now + ns : ~0ull;
		if (t->at && !t->fresh)
			timer_ring(t, t->now);
	}
	let_go(old);
	return e;
}

static int timer_get(uint32_t id, uint64_t left[2])
{
	uint64_t old = hold();
	int e = id < TIMERS_MAX && timers[id].used ? 0 : EINVAL;

	if (!e)
		timer_left(&timers[id], left);
	let_go(old);
	return e;
}

/* R_CPU: the clocks of the process and of this thread, by what the host counts of them (`all`: with what was done here). */
static void do_cpu(uint64_t cpu[2], int all)
{
	uint64_t old;

	if (!all) {
		cpu[0] += clock_ns(CLOCK_PROCESS_CPUTIME_ID);
		cpu[1] += clock_ns(CLOCK_THREAD_CPUTIME_ID);
	}
	if (!cpu_timers)
		return;
	old = hold();
	/* Threads may differ in what the others have spent. */
	if (cpu[0] > process_cpu)
		process_cpu = cpu[0];
	for (int i = 0; i < TIMERS_MAX; i++)
		if (timers[i].used && timers[i].kid < 0 && (!timers[i].thread || timers[i].tid == gettid()))
			timer_ring(&timers[i], timers[i].thread ? cpu[1] : process_cpu);
	let_go(old);
}

/* How far the wall clock is ahead of the monotonic one. */
static uint64_t wall_ahead(void)
{
	return clock_ns(CLOCK_REALTIME) - clock_ns(CLOCK_MONOTONIC);
}

/* R_CLOCK_SET. */
static int set_clock(uint64_t ns, uint64_t *ahead)
{
	struct timespec ts = duration(ns);

	if (clock_settime(CLOCK_REALTIME, &ts) < 0)
		return errno;
	*ahead = wall_ahead();
	return 0;
}

/* wait_fds() of p[0, n) that also ends at a moment of the wall clock, `left` from now, wherever that is set meanwhile: *due. p has room for one more. */
static int wait_wall(struct pollfd *p, int n, int64_t ns, int64_t left, uint32_t *due)
{
	int64_t at = (int64_t)clock_ns(CLOCK_REALTIME) + left;
	struct itimerspec it = { .it_value = duration(at > 0 ? at : 1) };
	int fd = own_new(timerfd_create(CLOCK_REALTIME, TFD_CLOEXEC | TFD_NONBLOCK)), k;

	if (fd < 0 || timerfd_settime(fd, TFD_TIMER_ABSTIME, &it, NULL) < 0) {
		k = -errno;
	} else {
		p[n] = (struct pollfd){ .fd = fd, .events = POLLIN };
		k = wait_fds(p, n + 1, ns);
		*due = !!p[n].revents;
	}
	own_close(fd);
	return k;
}

/* -------------------------------- threads --------------------------------- */

/* How many wakes there were for a word (do_thread_wait()). */
static uint32_t wakes[256];

/* With threads_lock: end the poll() of a thread, which has been given the reason. */
static void thread_ring(struct thread *t)
{
	int fd = t == &first_thread ? sig_ev : t->ev;

	if (fd >= 0)
		(void)!write(fd, &(uint64_t){ 1 }, 8);
}

/* This thread is one of the program's. */
static void thread_begin(void)
{
	pthread_mutex_lock(&threads_lock);
	me->next = threads;
	threads = me;
	pthread_mutex_unlock(&threads_lock);
}

/*
 * It is one no more (R_THREAD_END, lost()), whose number is ESRCH from now on.
 * Its pthread stays until the host closes its connection, or the first one's as long as the
 * process, but blocks every signal: what is sent to the process is another's
 * to hear of. So is what it has heard of itself and nobody has taken. A timer
 * by its CPU time goes off no more.
 */
static void thread_over(void)
{
	uint64_t left, fresh;

	me->over = 1;
	pthread_mutex_lock(&threads_lock);
	for (struct thread **t = &threads;; t = &(*t)->next) {
		if (!*t) {
			pthread_mutex_unlock(&threads_lock);
			return;
		}
		if (*t == me)
			break;
	}
	pthread_mutex_unlock(&threads_lock);
	kmask(SIG_BLOCK, ~LIBC_SIGS);
	if (!thread_conn)
		first_blocks = ~0ull;
	drop_own(me, ~0ull);
	pthread_mutex_lock(&threads_lock);
	for (struct thread **t = &threads; *t; t = &(*t)->next)
		if (*t == me) {
			*t = me->next;
			break;
		}
	left = me->heard & sig_pending;
	fresh = *sig_fresh() & sig_pending;
	*sig_fresh() = me->heard = 0;
	me->untold = 0;
	/* Its number is another's one day. */
	notes_lock();
	for (int i = 0; i < TIMERS_MAX; i++)
		if (timers[i].thread && timers[i].tid == me->tid)
			timers[i].tid = -1;
	notes_unlock();
	if (left && threads) {
		struct thread *heir = threads;

		for (struct thread *t = threads; t; t = t->next)
			if (t == &first_thread)
				heir = t;
		notes_lock();
		*(heir == &first_thread ? &sig_new : &heir->fresh) |= fresh;
		heir->heard |= left;
		heir->untold |= UNTOLD_NOTED | UNTOLD_HEARD;
		notes_unlock();
		thread_ring(heir);
	}
	pthread_mutex_unlock(&threads_lock);
	if (me->ev >= 0) {
		own[me->ev] = 0;
		close(me->ev);
		me->ev = -1;
	}
}

/* In do_fork()'s child: its one thread is the first, with the schedule of the one that forked, and nobody has waited for a word, or waked who does. */
static void threads_forked(uint64_t blocked)
{
	first_thread = (struct thread){ .tid = getpid(), .ev = -1, .told = me->told, .policy = me->policy, .priority = me->priority };
	me = threads = &first_thread;
	n_own = 0;
	first_blocks = blocked;
	memset(wakes, 0, sizeof(wakes));
}

/* With threads_lock: the thread with that number, or NULL. */
static struct thread *thread_of(int tid)
{
	struct thread *t = threads;

	while (t && t->tid != tid)
		t = t->next;
	return t;
}

/* R_THREAD_KILL: what comes of it is the kernel's to say, which gives it to that thread alone, and on_signal()'s. */
static int do_thread_kill(int tid, uint32_t sig)
{
	int e = 0;

	pthread_mutex_lock(&threads_lock);
	if (!thread_of(tid))
		e = ESRCH;
	else if (sig && syscall(SYS_tgkill, getpid(), tid, sig) < 0)
		e = errno;
	pthread_mutex_unlock(&threads_lock);
	return e;
}

static int do_thread_interrupt(int tid)
{
	struct thread *t;

	pthread_mutex_lock(&threads_lock);
	t = thread_of(tid);
	if (t) {
		t->interrupted = 1;
		thread_ring(t);
	}
	pthread_mutex_unlock(&threads_lock);
	return t ? 0 : ESRCH;
}

/* What a thread is told to have (R_THREAD_SCHED), or else its process, whose is the first thread's here. */
static void sched_of(const struct thread *t, int *policy, int *priority)
{
	struct sched_param p = { 0 };

	*policy = t->policy;
	*priority = t->priority;
	if (t->told)
		return;
	/* Not libc's functions, which are ENOSYS. */
	*policy = syscall(SYS_sched_getscheduler, getpid());
	syscall(SYS_sched_getparam, getpid(), &p);
	*priority = p.sched_priority;
	/* 0 to 2 are PP_SCHED_*. Those that POSIX does not have are kinds of the first, and a flag above them says what a child has. */
	*policy &= 0xff;
	if (*policy > SCHED_RR)
		*policy = SCHED_OTHER;
}

/*
 * R_THREAD_SCHED: kept here, and not the kernel's of the thread that serves
 * it: that one computes nothing, and the children it makes are to have the
 * process's. A change is checked as the kernel's, and says who is woken first.
 */
static int do_thread_sched(int tid, int set, int *policy, int *priority)
{
	int e = 0, had, prio;
	struct thread *t;

	pthread_mutex_lock(&threads_lock);
	t = tid ? thread_of(tid) : me;
	if (!t) {
		e = ESRCH;
	} else {
		sched_of(t, &had, &prio);
		if (set) {
			struct __user_cap_header_struct h = { .version = _LINUX_CAPABILITY_VERSION_3 };
			struct __user_cap_data_struct cap[2] = { 0 };

			if (*policy != SCHED_OTHER && (*policy != had || *priority > prio) &&
				(syscall(SYS_capget, &h, cap) < 0 || !(cap[0].effective & 1u << CAP_SYS_NICE))) {
				e = EPERM;
			} else {
				t->policy = *policy;
				t->priority = *priority;
				t->told = 1;
			}
		} else {
			*policy = had;
			*priority = prio;
		}
	}
	pthread_mutex_unlock(&threads_lock);
	return e;
}

/* The CPU time of a thread's calls, whose clock's number is Linux's CPUCLOCK_PERTHREAD | CPUCLOCK_SCHED. The caller's own and the process's: do_cpu(). */
static int do_thread_cpu(int tid, uint64_t *ns)
{
	struct timespec ts = { 0 };
	int e = 0;

	pthread_mutex_lock(&threads_lock);
	if (!thread_of(tid))
		e = ESRCH;
	else if (clock_gettime((clockid_t)(~(unsigned int)tid << 3 | 6), &ts) < 0)
		e = errno;
	pthread_mutex_unlock(&threads_lock);
	*ns = ts.tv_sec * 1000000000ull + ts.tv_nsec;
	return e;
}

/*
 * Waiting for a word of the program's memory, which is not here. The waiting
 * thread's worker looks at the word, and before that at the number of wakes
 * that there were, which each thread_wake raises after the program has changed the word and before
 * its request: one after that number that is here already may have been for
 * this wait, which then ends at once. So none is missed. The numbers are
 * kept by the word's address, some of which share one.
 */
static uint64_t wait_began;

static uint32_t *wakes_of(uint32_t word)
{
	return &wakes[(word >> 2 ^ word >> 10) & 255];
}

/* R_THREAD_WAIT: 0, ETIMEDOUT, EINTR, or ECANCELED (wait_fds()). */
static int do_thread_wait(uint32_t word, uint32_t before, int64_t ns)
{
	struct pollfd p[3] = { { .fd = thread_ev(), .events = POLLIN } };
	int64_t end = ns > 0 ? mono_ns() + ns : 0, left = ns;
	int k = 0, woken;

	pthread_mutex_lock(&threads_lock);
	if ((int32_t)(*wakes_of(word) - before) > 0) {
		pthread_mutex_unlock(&threads_lock);
		return 0;
	}
	me->since = wait_began++;
	me->word = word;
	pthread_mutex_unlock(&threads_lock);
	/* As chld_nap(): the event of the thread's own ends wait_fds(). */
	while (me->word && (k = wait_fds(p, 1, left)) > 0)
		if (ns > 0 && (left = end - mono_ns()) < 0)
			left = 0;
	pthread_mutex_lock(&threads_lock);
	woken = !me->word;
	me->word = 0;
	pthread_mutex_unlock(&threads_lock);
	if (woken && k != -ECANCELED) {
		/* Both: the wake is this call's, and the next one's the end. */
		if (k == -EINTR)
			not_ended();
		return 0;
	}
	return k ? -k : ETIMEDOUT;
}

/* R_THREAD_WAKE: the one with the highest real-time priority first, as Linux's futexes, and of those who waited longest. */
static uint32_t do_thread_wake(uint32_t word, uint32_t count, uint32_t wake)
{
	uint32_t woken = 0, *last = wakes_of(word);
	int process = -1; /* what a thread has that was told nothing, once it matters */

	pthread_mutex_lock(&threads_lock);
	if ((int32_t)(wake - *last) > 0)
		*last = wake;
	for (; woken < count; woken++) {
		struct thread *next = NULL;

		for (struct thread *t = threads; t; t = t->next) {
			int more = 0;

			if (t->word != word)
				continue;
			if (next && (t->told || next->told)) {
				int policy;

				if (process < 0)
					sched_of(&(struct thread){ 0 }, &policy, &process);
				more = (t->told ? t->priority : process) - (next->told ? next->priority : process);
			}
			if (!next || more > 0 || (!more && t->since < next->since))
				next = t;
		}
		if (!next)
			break;
		next->word = 0;
		thread_ring(next);
	}
	pthread_mutex_unlock(&threads_lock);
	return woken;
}


/* ---------------------------------- ipc ----------------------------------- */

/*
 * posix.h's ipc. Queues by name and all that has a key are the kernel's own
 * (mq_open() needs no mount of mqueue), and semaphores by name are files (below).
 *
 * The kernel has no poll() for most of these waits, and to try again and again would
 * not do: who waits counts, for mq_notify() (a message that somebody
 * waits for tells nobody) and for pi_semval()'s ncnt and zcnt. So a call is tried without
 * waiting, and only if it has to wait a second thread makes it, which blocks in the
 * kernel while this one is in wait_fds() (wait_call()). A signal that the
 * program catches, or the end of the connection, has the second thread
 * interrupted (SIG_NUDGE), and what the call says then goes: it was done or it was not. That thread is made for the first wait
 * and kept for the next. The threads of a process share what SEM_UNDO undoes (CLONE_SYSVSEM), so it is the
 * process's end that undoes it, whichever thread did it.
 */
#define SIG_NUDGE 32 /* one of libc's (LIBC_SIGS), which musl uses for SIGEV_THREAD timers alone: there are none here */
/* The most bytes of a message that the host sends, or `room` that is looked at (wasi-program.ts IPC_BYTES): the kernel has none that are longer by name (HARD_MSGSIZEMAX). */
#define IPC_BYTES (16u << 20)

/* Who blocks for a thread that serves a connection. */
struct waiter {
	pthread_t thread;
	pid_t tid;
	int ev; /* an eventfd: the call has returned */
	sem_t go;
	_Atomic int stop, quit;
	long (*call)(void *);
	void *arg;
	long result;
};
static __thread struct waiter *waiter;
static pthread_key_t waiter_key;

static void *waiter_thread(void *p)
{
	struct waiter *w = p;

	w->tid = gettid();
	for (;;) {
		while (sem_wait(&w->go) && errno == EINTR)
			;
		if (w->quit)
			return NULL;
		/* An EINTR without `stop` is libc's own signal (setuid()). */
		do
			w->result = w->stop ? -EINTR : w->call(w->arg);
		while (w->result == -EINTR && !w->stop);
		(void)!write(w->ev, &(uint64_t){ 1 }, 8);
	}
}

/* Have its call end: again and again, as the signal may come just before the system call. */
static void nudge(struct waiter *w)
{
	w->stop = 1;
	if (w->tid)
		syscall(SYS_tgkill, getpid(), w->tid, SIG_NUDGE);
}

/* The thread that it is for has ended (pthread_exit(), in lost()), perhaps in wait_call(). */
static void waiter_end(void *p)
{
	struct waiter *w = p;

	w->quit = 1;
	sem_post(&w->go);
	do
		nudge(w);
	while (pthread_tryjoin_np(w->thread, NULL) && !usleep(1000));
	if (w->ev < OWN_MAX)
		own[w->ev] = 0;
	close(w->ev);
	free(w);
}

static void ipc_init(void)
{
	pthread_key_create(&waiter_key, waiter_end);
	ksigaction(SIG_NUDGE, &(struct ksigaction){ .handler = on_nothing }, NULL);
}
static pthread_once_t ipc_once = PTHREAD_ONCE_INIT;

static struct waiter *new_waiter(void)
{
	struct waiter *w = calloc(1, sizeof(*w));
	int ev = eventfd(0, EFD_CLOEXEC | EFD_NONBLOCK);
	pthread_attr_t a;
	uint64_t old;
	int e;

	pthread_once(&ipc_once, ipc_init);
	if (w)
		w->ev = ev < 0 ? -1 : fcntl(ev, F_DUPFD_CLOEXEC, 540);
	if (ev >= 0)
		close(ev);
	if (!w || w->ev < 0 || sem_init(&w->go, 0, 0)) {
		free(w);
		return NULL;
	}
	if (w->ev < OWN_MAX)
		own[w->ev] = 1;
	pthread_attr_init(&a);
	pthread_attr_setstacksize(&a, 64 << 10);
	/* The program's signals are for the threads that serve it. */
	old = kmask(SIG_BLOCK, ~LIBC_SIGS);
	e = pthread_create(&w->thread, &a, waiter_thread, w);
	kmask(SIG_SETMASK, old);
	pthread_attr_destroy(&a);
	if (e) {
		if (w->ev < OWN_MAX)
			own[w->ev] = 0;
		close(w->ev);
		free(w);
		return NULL;
	}
	pthread_setspecific(waiter_key, w);
	return waiter = w;
}

/* call(arg), which may block, for at most `ns` (-1: for ever): its result (-errno), or wait_fds()'s -EINTR or -ECANCELED, or -ETIMEDOUT, and then it did nothing. */
static long wait_call(long (*call)(void *), void *arg, int64_t ns)
{
	struct waiter *w = waiter ? waiter : new_waiter();
	struct pollfd p[3];
	uint64_t n;
	int k;

	if (!w)
		return -ENOMEM;
	w->call = call;
	w->arg = arg;
	w->stop = 0;
	sem_post(&w->go);
	p[0] = (struct pollfd){ .fd = w->ev, .events = POLLIN };
	k = wait_fds(p, 1, ns);
	if (k <= 0) {
		struct pollfd done = { .fd = w->ev, .events = POLLIN };

		do
			nudge(w);
		while (poll(&done, 1, 1) <= 0);
	}
	(void)!read(w->ev, &n, sizeof(n));
	if (k > 0)
		return w->result;
	if (w->result == -EINTR || k == -ECANCELED)
		return k ? k : -ETIMEDOUT;
	/* It was done as the signal came, which is to end the next one then. */
	if (k == -EINTR)
		not_ended();
	return w->result;
}

/* A `deadline` for the kernel (NULL: none), or -1 if it is past. */
static int until(uint64_t deadline, struct timespec *ts, const struct timespec **to)
{
	struct timespec now;

	*to = NULL;
	if (deadline == ~0ull)
		return 0;
	*ts = (struct timespec){ deadline / 1000000000, deadline % 1000000000 };
	*to = ts;
	clock_gettime(CLOCK_REALTIME, &now);
	return ts->tv_sec < now.tv_sec || (ts->tv_sec == now.tv_sec && ts->tv_nsec <= now.tv_nsec) ? -1 : 0;
}

/* The number at `at` in a file of /proc/sys. */
static uint64_t sysctl(const char *path, int at, uint64_t otherwise)
{
	FILE *f = fopen(path, "re");
	unsigned long v = otherwise;

	for (int i = 0; f && i <= at; i++)
		if (fscanf(f, "%lu", &v) != 1) {
			v = otherwise;
			break;
		}
	if (f)
		fclose(f);
	return v;
}

/* System V's highest value (the kernel's SEMVMX), which posix.h has for the semaphores by name too; bytes of a semaphore's file. */
enum { SEM_MAX = 32767, SEM_FILE = 32 };

/* R_IPC_LIMIT, by PI_LIMIT_*: where one stands for two things, the lower one. */
static int ipc_limit(uint32_t which, uint64_t *value)
{
	uint64_t a, b;

	switch (which) {
	case 0: /* the kernel's MQ_PRIO_MAX */
		*value = 32768;
		return 0;
	case 1:
		*value = SEM_MAX;
		return 0;
	case 2:
		*value = 255;
		return 0;
	case 3:
		a = sysctl("/proc/sys/kernel/msgmax", 0, 8192);
		b = sysctl("/proc/sys/fs/mqueue/msgsize_max", 0, 8192);
		break;
	case 4:
		/* Not fs.mqueue.msg_max, which holds for who lacks CAP_SYS_RESOURCE, and may be 10: no System V queue would do with that. The kernel's own is HARD_MSGMAX. */
		a = sysctl("/proc/sys/kernel/msgmnb", 0, 16384);
		b = 65536;
		break;
	case 5:
		a = sysctl("/proc/sys/kernel/sem", 0, 32000);
		b = sysctl("/proc/sys/kernel/sem", 2, 500);
		break;
	default:
		return EINVAL;
	}
	*value = a < b ? a : b;
	return 0;
}

static uint64_t limit_of(uint32_t which)
{
	uint64_t v = 0;

	ipc_limit(which, &v);
	return v;
}

/* Another file, 1, or none left, 0, for the EMFILE of a call that has it for more than that. */
static int fd_left(void)
{
	int fd = fcntl(root_fd, F_DUPFD_CLOEXEC, 0);

	if (fd >= 0)
		close(fd);
	return fd >= 0;
}

/* R_MQ_OPEN; an errno. */
static int do_mq_open(const char *name, int fl, uint32_t mode, uint32_t maxmsg, uint32_t msgsize, int *fd)
{
	struct mq_attr { long flags, maxmsg, msgsize, curmsgs, zero[4]; } a = { .maxmsg = maxmsg, .msgsize = msgsize };
	int own_choice = !maxmsg && !msgsize;

	/* These are for a new one only; the kernel has other limits for who is privileged. */
	if ((fl & O_CREAT) && !own_choice && (!maxmsg || !msgsize || maxmsg > limit_of(4) || msgsize > limit_of(3))) {
		*fd = syscall(SYS_mq_open, name + 1, (fl & ~(O_CREAT | O_EXCL)) | O_CLOEXEC, 0, NULL);
		if (*fd >= 0 && (fl & O_EXCL)) {
			close(*fd);
			return EEXIST;
		}
		return *fd >= 0 ? 0 : errno == ENOENT ? EINVAL : (fl & O_EXCL) && errno == EACCES ? EEXIST : errno;
	}
	*fd = syscall(SYS_mq_open, name + 1, fl | O_CLOEXEC, mode, own_choice ? NULL : &a);
	if (*fd >= 0)
		return 0;
	/* Beyond RLIMIT_MSGQUEUE it is EMFILE too, which POSIX has for descriptors. */
	return errno == EMFILE && fd_left() ? ENOSPC : errno;
}

struct mq_io {
	int nr, fd;
	void *p;
	size_t n;
	uintptr_t priority; /* or where it goes */
	const struct timespec *until;
};

static long mq_io(void *arg)
{
	struct mq_io *c = arg;

	return raw(syscall(c->nr, c->fd, c->p, c->n, c->priority, c->until));
}

/* mq_timedsend() and mq_timedreceive(). A time of 0 is long past, and the kernel does not sleep for it: ETIMEDOUT where it would wait. */
static long do_mq_io(struct mq_io *c, uint64_t deadline)
{
	const struct timespec zero = { 0 };
	struct timespec ts;
	void *copy = NULL;
	long r;

	c->until = &zero;
	do
		r = mq_io(c);
	while (r == -EINTR);
	if (r != -ETIMEDOUT || until(deadline, &ts, &c->until))
		return r;
	/* Not in the request's buffer, which lost() frees. */
	if (c->nr == SYS_mq_timedsend && c->n) {
		copy = malloc(c->n);
		if (!copy)
			return -ENOMEM;
		c->p = memcpy(copy, c->p, c->n);
	}
	r = wait_call(mq_io, c, -1);
	free(copy);
	return r;
}

/*
 * mq_notify()s of this process that may still stand. The kernel ends one when any of the
 * process's descriptors of the queue is closed, and so when do_exec()'s thread, which has a
 * copy of the descriptors for its file actions, ends without an exec. So they are asked for
 * again after that (mq_asked()), with exec_lock.
 */
static struct mq_note {
	int fd, live;
	uint32_t sig;
	int32_t value;
} *mq_notes;
static size_t n_mq_notes;

static int mq_notify_(int fd, uint32_t sig, int32_t value)
{
	/* No signal 0: the kernel has EINVAL for it. */
	struct sigevent ev = { .sigev_notify = sig ? SIGEV_SIGNAL : SIGEV_NONE, .sigev_signo = sig };

	ev.sigev_value.sival_int = value;
	return syscall(SYS_mq_notify, fd, sig == ~0u ? NULL : &ev) < 0 ? errno : 0;
}

/* `before` the exec: which do stand, for which asking is EBUSY. After one that failed: again. */
static void mq_asked(int before)
{
	size_t n = 0;

	for (size_t i = 0; i < n_mq_notes; i++) {
		struct mq_note *a = &mq_notes[i];

		if (before) {
			int e = mq_notify_(a->fd, 0, 0);

			if (!e)
				mq_notify_(a->fd, ~0u, 0);
			if (e == EBUSY)
				mq_notes[n++] = *a;
		} else {
			mq_notify_(a->fd, a->sig, a->value);
		}
	}
	if (before)
		n_mq_notes = n;
}

/* R_MQ_NOTIFY; an errno. */
static int do_mq_notify(int fd, uint32_t sig, int32_t value)
{
	struct mq_note *a;
	size_t i;
	int e;

	if (sig != ~0u && (sig > 64 || (sig && (LIBC_SIGS & BIT(sig)))))
		return EINVAL;
	pthread_mutex_lock(&exec_lock);
	e = mq_notify_(fd, sig, value);
	if (!e) {
		for (i = 0; i < n_mq_notes && mq_notes[i].fd != fd; i++)
			;
		if (sig == ~0u) {
			if (i < n_mq_notes)
				mq_notes[i] = mq_notes[--n_mq_notes];
		} else if (i < n_mq_notes || (a = realloc(mq_notes, (n_mq_notes + 1) * sizeof(*a)))) {
			if (i == n_mq_notes) {
				mq_notes = a;
				n_mq_notes++;
			}
			mq_notes[i] = (struct mq_note){ .fd = fd, .sig = sig, .value = value };
		}
	}
	pthread_mutex_unlock(&exec_lock);
	return e;
}

/*
 * Semaphores by name, of which the kernel has none: a file "sem.NAME" in /dev/shm for each,
 * mapped, with a futex in it, as C libraries have them. Name and layout are those of
 * glibc on 64 bits, so its programs meet these by the same names (musl has others): u64 `data`,
 * the value in its low half and how many wait in the high one, u32 128 (the futex is
 * shared between processes), 0 up to SEM_FILE. Its owner, mode and removal are the file's. A number is
 * an index of sems[]; an exec ends them, a fork()'s child has them.
 */
#define SEM_DIR "/dev/shm"
#define SEM_WAITER (1ull << 32)
struct sem {
	dev_t dev;
	ino_t ino;
	_Atomic uint64_t *data;
	int opens, refs; /* how often it is open; and who uses it: 1 while it is open, and each call */
};
static struct sem **sems;
static size_t n_sems;

/* In do_fork()'s child, which has this thread alone: it blocks for nobody, no mq_notify() is its own, and nobody is in a call with a semaphore. The descriptors are forked()'s to close. */
static void ipc_forked(void)
{
	n_mq_notes = 0;
	for (size_t i = 0; i < n_sems; i++)
		if (sems[i])
			sems[i]->refs = 1;
	if (waiter) {
		pthread_setspecific(waiter_key, NULL);
		free(waiter);
		waiter = NULL;
	}
}

/* With sems_lock. */
static void sem_unref(struct sem *s)
{
	if (--s->refs)
		return;
	munmap((void *)s->data, SEM_FILE);
	free(s);
}

/* The semaphore `id`, for sem_put(), or NULL. */
static struct sem *sem_get(uint32_t id)
{
	struct sem *s;

	pthread_mutex_lock(&sems_lock);
	s = id < n_sems ? sems[id] : NULL;
	if (s)
		s->refs++;
	pthread_mutex_unlock(&sems_lock);
	return s;
}

static void sem_put(struct sem *s)
{
	pthread_mutex_lock(&sems_lock);
	sem_unref(s);
	pthread_mutex_unlock(&sems_lock);
}

/* A new file for one at `path`; its descriptor, or -1 with errno. Nobody sees it before it is whole. */
static int sem_make(const char *path, uint32_t mode, uint32_t value)
{
	const union {
		struct { uint64_t data; uint32_t shared; } s;
		uint8_t bytes[SEM_FILE];
	} new = { .s = { value, 128 } };
	int fd = open(SEM_DIR, O_TMPFILE | O_RDWR | O_CLOEXEC, mode), e;
	char link[40];

	if (fd < 0)
		return -1;
	snprintf(link, sizeof(link), "/proc/self/fd/%d", fd);
	if (write(fd, &new, sizeof(new)) == sizeof(new) && !linkat(AT_FDCWD, link, AT_FDCWD, path, AT_SYMLINK_FOLLOW))
		return fd;
	e = errno;
	close(fd);
	errno = e;
	return -1;
}

/* R_SEM_OPEN; an errno. ENOSYS on a machine without a /dev/shm. */
static int do_sem_open(const char *name, int fl, uint32_t mode, uint32_t value, uint32_t *id)
{
	char path[sizeof(SEM_DIR "/sem.") + 256];
	struct stat st;
	struct sem *s = NULL;
	size_t at, room;
	int fd, e = 0;

	pthread_once(&ipc_once, ipc_init);
	snprintf(path, sizeof(path), SEM_DIR "/sem.%s", name + 1);
	for (;;) {
		/* With O_EXCL only to see whether there is one, which whoever may not open it is told too. */
		fd = fl & O_EXCL ? open(path, O_PATH | O_NOFOLLOW | O_CLOEXEC) : open(path, O_RDWR | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
		if (fd >= 0 && (fl & O_EXCL)) {
			close(fd);
			return EEXIST;
		}
		if (fd >= 0)
			break;
		if (errno != ENOENT)
			return errno;
		if (stat(SEM_DIR, &st))
			return ENOSYS;
		if (!(fl & O_CREAT))
			return ENOENT;
		if (value > SEM_MAX)
			return EINVAL;
		fd = sem_make(path, mode, value);
		if (fd >= 0)
			break;
		if (errno != EEXIST)
			return errno == EOPNOTSUPP ? ENOSYS : errno;
	}
	if (fstat(fd, &st) || !S_ISREG(st.st_mode) || st.st_size < SEM_FILE) {
		close(fd);
		return EINVAL;
	}
	pthread_mutex_lock(&sems_lock);
	for (at = 0, room = n_sems; at < n_sems; at++) {
		if (sems[at] && sems[at]->dev == st.st_dev && sems[at]->ino == st.st_ino)
			break;
		if (!sems[at] && room == n_sems)
			room = at;
	}
	if (at == n_sems) {
		void *p = mmap(NULL, SEM_FILE, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
		struct sem **more = sems;

		at = room;
		s = malloc(sizeof(*s));
		if (at == n_sems && (more = realloc(sems, (n_sems + 1) * sizeof(*sems)))) {
			sems = more;
			sems[n_sems++] = NULL;
		}
		if (p == MAP_FAILED || !s || !more) {
			if (p != MAP_FAILED)
				munmap(p, SEM_FILE);
			free(s);
			e = ENOMEM;
		} else {
			*s = (struct sem){ .dev = st.st_dev, .ino = st.st_ino, .data = p, .refs = 1 };
			sems[at] = s;
		}
	}
	if (!e) {
		sems[at]->opens++;
		*id = at;
	}
	pthread_mutex_unlock(&sems_lock);
	close(fd);
	return e;
}

static int sem_shut(uint32_t id)
{
	struct sem *s;

	pthread_mutex_lock(&sems_lock);
	s = id < n_sems ? sems[id] : NULL;
	if (s && !--s->opens) {
		sems[id] = NULL;
		sem_unref(s);
	}
	pthread_mutex_unlock(&sems_lock);
	return s ? 0 : EINVAL;
}

static int sem_up(struct sem *s)
{
	uint64_t d = *s->data;

	do
		if ((uint32_t)d >= SEM_MAX)
			return EOVERFLOW;
	while (!atomic_compare_exchange_weak(s->data, &d, d + 1));
	if (d >> 32)
		syscall(SYS_futex, s->data, FUTEX_WAKE, 1, NULL, NULL, 0);
	return 0;
}

/* Takes 1 off, and `more` of `data`, if there is one. */
static int sem_down(struct sem *s, uint64_t more)
{
	uint64_t d = *s->data;

	while ((uint32_t)d)
		if (atomic_compare_exchange_weak(s->data, &d, d - 1 - more))
			return 1;
	return 0;
}

struct sem_nap {
	struct sem *s;
	const struct timespec *until;
};

static long sem_nap(void *arg)
{
	struct sem_nap *n = arg;

	atomic_fetch_add(n->s->data, SEM_WAITER);
	while (!sem_down(n->s, SEM_WAITER)) {
		long r = raw(syscall(SYS_futex, n->s->data, FUTEX_WAIT_BITSET | FUTEX_CLOCK_REALTIME, 0, n->until, NULL, FUTEX_BITSET_MATCH_ANY));

		if (r < 0 && r != -EAGAIN) {
			atomic_fetch_sub(n->s->data, SEM_WAITER);
			return r;
		}
	}
	return 0;
}

/* R_SEM_WAIT; an errno. */
static int do_sem_wait(uint32_t id, int nowait, uint64_t deadline)
{
	struct sem *s = sem_get(id);
	struct sem_nap n = { .s = s };
	struct timespec ts;
	int e = 0;

	if (!s)
		return EINVAL;
	if (!sem_down(s, 0))
		e = nowait ? EAGAIN : until(deadline, &ts, &n.until) ? ETIMEDOUT : -wait_call(sem_nap, &n, -1);
	sem_put(s);
	return e;
}

/* System V's queues and sets: struct pi_perm, pi_msqid, pi_sem and pi_semid of posix.h. */
struct perm {
	uint32_t key, uid, gid, cuid, cgid, mode;
};
struct msqid {
	struct perm perm;
	uint32_t cbytes, qnum, qbytes;
	int32_t lspid, lrpid;
	uint32_t zero;
	int64_t stime, rtime, ctime;
};
struct semid {
	struct perm perm;
	uint32_t nsems, zero;
	int64_t otime, ctime;
};
union semun {
	int val;
	struct semid_ds *buf;
	unsigned short *array;
};
#ifndef MSG_STAT_ANY
#define MSG_STAT_ANY 13
#endif
#ifndef SEM_STAT_ANY
#define SEM_STAT_ANY 20
#endif
#ifndef MSG_EXCEPT
#define MSG_EXCEPT 020000
#endif

static struct perm perm_of(const struct ipc_perm *p)
{
	return (struct perm){ p->__key, p->uid, p->gid, p->cuid, p->cgid, p->mode & 0777 };
}

/* One that this user may not read too, by its place in the kernel's table, which is the low 15 bits of its id; 0: there is none. */
static int msg_look(int id, struct msqid_ds *ds)
{
	return id >= 0 && msgctl(id & 0x7fff, MSG_STAT_ANY, ds) == id;
}

static int sem_look(int id, struct semid_ds *ds)
{
	return id >= 0 && semctl(id & 0x7fff, 0, SEM_STAT_ANY, (union semun){ .buf = ds }) == id;
}

/* R_IPC_GET: an id, or -errno. */
static long do_ipc_get(int set, uint32_t key, uint32_t count, int fl, uint32_t mode)
{
	if (set && count > limit_of(5))
		return -EINVAL;
	for (;;) {
		long r = raw(set ? semget(key, count, fl | mode) : msgget(key, fl | mode));

		/* Of one that is there the kernel also asks for the right to execute, which says nothing here. */
		if (r != -EACCES || !(mode & 0111))
			return r;
		r = raw(set ? semget(key, count, mode & 0666) : msgget(key, mode & 0666));
		if (r != -ENOENT)
			return r;
	}
}

/* R_IPC_CTL with PI_SET; an errno. */
static int do_ipc_set(int set, int id, uint32_t uid, uint32_t gid, uint32_t mode, uint32_t qbytes)
{
	struct __user_cap_header_struct h = { .version = _LINUX_CAPABILITY_VERSION_3 };
	struct __user_cap_data_struct cap[2] = { 0 };
	struct semid_ds s = { .sem_perm = { .uid = uid, .gid = gid, .mode = mode } };
	struct msqid_ds m = { 0 };

	if (set)
		return semctl(id, 0, IPC_SET, (union semun){ .buf = &s }) < 0 ? errno : 0;
	if (!msg_look(id, &m) || qbytes > limit_of(4))
		return EINVAL;
	/* The kernel lets the owner raise it as far as kernel.msgmnb. */
	if (qbytes > m.msg_qbytes && (syscall(SYS_capget, &h, cap) < 0 || !(cap[0].effective & 1u << CAP_SYS_RESOURCE)))
		return EPERM;
	m.msg_perm.uid = uid;
	m.msg_perm.gid = gid;
	m.msg_perm.mode = mode;
	m.msg_qbytes = qbytes;
	return msgctl(id, IPC_SET, &m) < 0 ? errno : 0;
}

/* ... with PI_STAT. */
static int do_ipc_stat(int set, int id, struct buf *out)
{
	struct semid_ds s;
	struct msqid_ds m;

	if (set) {
		if (semctl(id, 0, IPC_STAT, (union semun){ .buf = &s }) < 0)
			return errno;
		bput(out, &(struct semid){ perm_of(&s.sem_perm), s.sem_nsems, 0, s.sem_otime, s.sem_ctime }, sizeof(struct semid));
		return 0;
	}
	if (msgctl(id, IPC_STAT, &m) < 0)
		return errno;
	bput(out, &(struct msqid){ perm_of(&m.msg_perm), m.msg_cbytes, m.msg_qnum, m.msg_qbytes, m.msg_lspid, m.msg_lrpid, 0, m.msg_stime, m.msg_rtime, m.msg_ctime }, sizeof(struct msqid));
	return 0;
}

/* wait_call() for something with an id that was there a moment ago: that it is not now is EIDRM, as for one that is removed later. */
static long wait_id(long (*call)(void *), void *arg)
{
	long r = wait_call(call, arg, -1);

	return r == -EINVAL ? -EIDRM : r;
}

struct msg_io {
	int id, flags, send;
	int32_t type; /* to receive */
	void *p;      /* struct msgbuf: a long, the type, then the text */
	size_t n;
};

static long msg_io(void *arg)
{
	struct msg_io *c = arg;

	return raw(c->send ? msgsnd(c->id, c->p, c->n, c->flags) : msgrcv(c->id, c->p, c->n, c->type, c->flags));
}

/* msgsnd() and msgrcv(): bytes, or -errno. */
static long do_msg_io(struct msg_io *c, int nowait)
{
	struct msqid_ds ds;
	long r;

	c->flags |= IPC_NOWAIT;
	r = msg_io(c);
	if (r != (c->send ? -EAGAIN : -ENOMSG))
		return r;
	/* What will never fit the kernel would wait for all the same. */
	if (c->send && msg_look(c->id, &ds) && c->n > ds.msg_qbytes)
		return -EINVAL;
	if (nowait)
		return r;
	c->flags &= ~IPC_NOWAIT;
	return wait_id(msg_io, c);
}

struct sem_io {
	int id;
	struct sembuf *ops;
	size_t n;
	int64_t end; /* mono_ns(), 0: none */
};

static long sem_io(void *arg)
{
	struct sem_io *c = arg;
	int64_t left = c->end ? c->end - mono_ns() : 0;
	struct timespec ts;

	if (left < 0)
		left = 0;
	ts = (struct timespec){ left / 1000000000, left % 1000000000 };
	return raw(semtimedop(c->id, c->ops, c->n, c->end ? &ts : NULL));
}

/*
 * Is the first of the operations that cannot be done now one with IPC_NOWAIT? The kernel has
 * EAGAIN for that and for a time that is over. Two more operations that together
 * go beyond the highest value make it try those before them and do none: ERANGE where all of
 * these could be done, EAGAIN where not. `ops` has room for them.
 */
static int stuck_nowait(int id, const struct sembuf *ops, size_t n, size_t most)
{
	struct sembuf *t;
	size_t lo = 1, hi = n;
	int alter = 0;

	for (size_t i = 0; i < n; i++)
		alter |= ops[i].sem_op;
	if (!alter) {
		/* The right to read is all that these need. */
		for (size_t i = 0; i < n; i++)
			if (semctl(id, ops[i].sem_num, GETVAL) > 0)
				return !!(ops[i].sem_flg & IPC_NOWAIT);
		return 0;
	}
	t = malloc((n + 2) * sizeof(*t));
	if (!t)
		return 0;
	while (lo < hi) {
		size_t mid = (lo + hi) / 2;

		if (mid + 2 > most)
			break;
		memcpy(t, ops, mid * sizeof(*t));
		t[mid] = t[mid + 1] = (struct sembuf){ .sem_num = ops[0].sem_num, .sem_op = SEM_MAX };
		for (size_t i = 0; i < mid; i++)
			t[i].sem_flg = IPC_NOWAIT;
		if (semop(id, t, mid + 2) < 0 && errno == EAGAIN)
			hi = mid;
		else
			lo = mid + 1;
	}
	free(t);
	return !!(ops[hi - 1].sem_flg & IPC_NOWAIT);
}

/* R_SEMOP, with `count` struct pi_sembuf at `p` (`have` bytes); an errno. */
static int do_semop(int id, uint32_t count, uint64_t timeout, const uint8_t *p, size_t have)
{
	enum { NONBLOCK = 256, UNDO = 0x40000 }; /* PF_NONBLOCK, PI_UNDO */
	/* The kernel's default, below which it has the last word itself. */
	const uint64_t most = count > 256 ? limit_of(5) : 500;
	const struct timespec zero = { 0 };
	struct sem_io c = { .id = id };
	uint32_t nowait = 0;
	long r;

	if (!count)
		return EINVAL;
	if (count > most)
		return E2BIG;
	if (have / 12 < count)
		return EINVAL;
	c.ops = malloc((count + 1) * sizeof(*c.ops));
	if (!c.ops)
		return ENOMEM;
	r = 0;
	for (uint32_t i = 0, more = 1; i < count; i++) {
		struct { uint32_t num; int32_t op; uint32_t flags; } o;

		memcpy(&o, p + i * 12, 12);
		if (o.flags & ~(NONBLOCK | UNDO)) {
			free(c.ops);
			return EINVAL;
		}
		if (o.num > UINT16_MAX)
			r = EFBIG;
		if (!more)
			continue;
		/* A sem_op has 16 bits. No value is as low as to be taken more off than those have, and as much as two of the highest is always too much: what comes after that does not matter. */
		c.ops[c.n++] = (struct sembuf){ o.num, o.op > SEM_MAX ? SEM_MAX : o.op < INT16_MIN ? INT16_MIN : o.op, (o.flags & NONBLOCK ? IPC_NOWAIT : 0) | (o.flags & UNDO ? SEM_UNDO : 0) };
		nowait += !!(o.flags & NONBLOCK);
		if (o.op > SEM_MAX) {
			c.ops[c.n] = c.ops[c.n - 1];
			nowait += !!(o.flags & NONBLOCK);
			if (++c.n > most)
				r = ERANGE;
			more = 0;
		}
	}
	if (r)
		goto out;
	do
		r = -raw(semtimedop(id, c.ops, c.n, &zero));
	while (r == EINTR);
	if (r != EAGAIN || nowait == c.n)
		goto out;
	/* With more time than this the kernel's EAGAIN comes well before its end, if it is for IPC_NOWAIT. */
	if (nowait && timeout < 10000000 && stuck_nowait(id, c.ops, c.n, most))
		goto out;
	r = ETIMEDOUT;
	if (!timeout)
		goto out;
	/* 146 years are for ever. */
	c.end = timeout >> 62 ? 0 : mono_ns() + (int64_t)timeout;
	r = -wait_id(sem_io, &c);
	if (r == EAGAIN && c.end && mono_ns() >= c.end)
		r = ETIMEDOUT;
out:
	free(c.ops);
	return r;
}

/* R_SEMVAL, to look; an errno. The four are not of one moment. */
static int do_semval(int id, uint32_t num, struct buf *out)
{
	static const int what[] = { GETVAL, GETPID, GETNCNT, GETZCNT };

	if (num > INT32_MAX)
		return EINVAL;
	for (int i = 0; i < 4; i++) {
		int v = semctl(id, num, what[i]);

		if (v < 0)
			return errno;
		bu32(out, v);
	}
	return 0;
}

/* ... and to set `count` from `num` on, all of them in one step, or else one after the other. */
static int do_semset(int id, uint32_t num, uint32_t count, const uint8_t *p, size_t have)
{
	struct semid_ds ds;
	unsigned short *v;
	int e = 0;

	/* The kernel lets who may write do this, not read alone. */
	if (!sem_look(id, &ds) || !count || num > ds.sem_nsems || count > ds.sem_nsems - num || have / 4 < count)
		return EINVAL;
	v = malloc(count * sizeof(*v));
	if (!v)
		return ENOMEM;
	for (uint32_t i = 0; i < count; i++) {
		uint32_t value;

		memcpy(&value, p + i * 4, 4);
		if (value > SEM_MAX)
			e = ERANGE;
		v[i] = value;
	}
	if (!e && count == ds.sem_nsems)
		e = semctl(id, 0, SETALL, (union semun){ .array = v }) < 0 ? errno : 0;
	else
		for (uint32_t i = 0; !e && i < count; i++)
			e = semctl(id, num + i, SETVAL, (union semun){ .val = v[i] }) < 0 ? errno : 0;
	free(v);
	return e;
}


/* -------------------------------- sockets --------------------------------- */

#ifndef POLLRDHUP
#define POLLRDHUP 0x2000
#endif
#ifndef SIOCATMARK
#define SIOCATMARK 0x8905
#endif
/* The most descriptors of one message (the kernel's SCM_MAX_FD; wasi-program.ts SOCK_RIGHTS). */
#define RIGHTS_MAX 253

/* An option of SOL_SOCKET that is an int, or -errno. */
static int sock_opt(int fd, int opt)
{
	int v = 0;
	socklen_t n = sizeof(v);

	return getsockopt(fd, SOL_SOCKET, opt, &v, &n) < 0 ? -errno : v;
}

/* Of sock_send() and sock_recv(), once bytes have moved: has the connection an error or an end, or what else `events` asks for? The next call is to tell it, so it is not tried here. */
static int sock_over(int fd, short events)
{
	return poll(&(struct pollfd){ .fd = fd, .events = events }, 1, 0) > 0;
}

/*
 * sendmsg() of `n` bytes, and with them `n_fds` descriptors, that waits as
 * wait_fds() does: how many went, or -errno. A stream takes all of them, if
 * no error, signal or timeout ends it before. `whole`: how many
 * bytes the caller has, where that is more than one request carries. `moved`: some of
 * them have gone before, so what ends this is no error, and no SIGPIPE.
 */
static long sock_send(int fd, const uint8_t *data, size_t n, size_t whole, int flags, int moved, const void *addr, socklen_t addr_n, const int *fds, uint32_t n_fds)
{
	_Alignas(struct cmsghdr) uint8_t control[CMSG_SPACE(RIGHTS_MAX * sizeof(int))] = { 0 };
	int type = 0, naps = 0;
	int64_t end = 0;
	size_t at = 0;

	if (((flags & MSG_OOB) || n_fds) && (type = sock_opt(fd, SO_DOMAIN)) < 0)
		return type;
	/* Linux has urgent data for a Unix stream too, which is not POSIX's; and descriptors over another socket would be lost. */
	if ((flags & MSG_OOB) && !is_tcp(fd))
		return -EOPNOTSUPP;
	if (n_fds && type != AF_UNIX)
		return -EINVAL;
	for (uint32_t i = 0; i < n_fds; i++) {
		int fl = own_fd(fds[i]) ? -1 : fcntl(fds[i], F_GETFL);

		if (fl < 0 || (fl & O_PATH))
			return -EBADF;
	}
	if (n_fds) {
		struct cmsghdr *c = (struct cmsghdr *)control;

		c->cmsg_len = CMSG_LEN(n_fds * sizeof(int));
		c->cmsg_level = SOL_SOCKET;
		c->cmsg_type = SCM_RIGHTS;
		memcpy(CMSG_DATA(c), fds, n_fds * sizeof(int));
	}
	if (whole > n) {
		if ((type = sock_opt(fd, SO_TYPE)) < 0)
			return type;
		if (type != SOCK_STREAM)
			return -EMSGSIZE;
		flags &= ~MSG_OOB; /* the last byte's */
	}
	for (;;) {
		int first = !at && !moved, fl = flags | MSG_DONTWAIT | (first ? 0 : MSG_NOSIGNAL);
		size_t part = n - at;
		struct iovec iov;
		struct msghdr m = { .msg_iov = &iov, .msg_iovlen = 1 };
		long r;

		if (!first && sock_over(fd, 0))
			return at;
		/* The mark goes where a call ends, also one that took less: so the urgent byte by itself. */
		if ((flags & MSG_OOB) && part > 1) {
			part--;
			fl &= ~MSG_OOB;
		}
		iov = (struct iovec){ (void *)(data + at), part };
		if (first && addr_n) {
			m.msg_name = (void *)addr;
			m.msg_namelen = addr_n;
		}
		if (first && n_fds) {
			m.msg_control = control;
			m.msg_controllen = CMSG_SPACE(n_fds * sizeof(int));
		}
		r = raw(sendmsg(fd, &m, fl));
		if (r == -EINTR)
			continue;
		if (r >= 0) {
			at += r;
			if (at >= n)
				return at;
			if ((size_t)r == part)
				continue;
		} else if (r != -EAGAIN) {
			return first ? r : (long)at;
		}
		if ((flags & MSG_DONTWAIT) || !blocking(fd))
			return at || moved ? (long)at : -EAGAIN;
		if (!end)
			end = sock_end(fd, SO_SNDTIMEO);
		/* poll() does not tell of a Unix datagram's receiver whose queue is full (sock_wait()). */
		r = sock_wait(fd, POLLOUT, end, EAGAIN, naps && r < 0 && sock_opt(fd, SO_TYPE) != SOCK_STREAM);
		naps = 1;
		if (r)
			return at || moved ? (long)at : r;
	}
}

/* What came beside the bytes. */
struct came {
	uint32_t flags, name_n, n_fds;
	uint8_t name[sizeof(struct sockaddr_storage)];
	int fds[RIGHTS_MAX];
};

/* The descriptors in `m`'s control data: the first `room` are the program's. Other kinds, which the Linux module can turn on, are not this one's. */
static int take_rights(struct msghdr *m, int room, struct came *c)
{
	int any = 0;

	for (struct cmsghdr *h = CMSG_FIRSTHDR(m); h; h = CMSG_NXTHDR(m, h)) {
		size_t n = (h->cmsg_len - CMSG_LEN(0)) / sizeof(int);

		if (h->cmsg_level != SOL_SOCKET || (h->cmsg_type != SCM_RIGHTS && h->cmsg_type != SCM_PIDFD))
			continue;
		for (size_t i = 0; i < n; i++) {
			int fd;

			memcpy(&fd, CMSG_DATA(h) + i * sizeof(int), sizeof(int));
			if (h->cmsg_type == SCM_RIGHTS)
				any = 1;
			if (h->cmsg_type == SCM_RIGHTS && c->n_fds < (uint32_t)room && c->n_fds < RIGHTS_MAX) {
				forget_kind(fd);
				c->fds[c->n_fds++] = fd;
			} else {
				close(fd);
				if (h->cmsg_type == SCM_RIGHTS)
					c->flags |= MSG_CTRUNC;
			}
		}
	}
	return any;
}

/*
 * recvmsg() of at most `room` bytes and `rights` descriptors (-1: it is
 * recvfrom(), which closes them) that waits as wait_fds() does: how many
 * bytes came, or -errno. `moved` as sock_send()'s. The kernel is
 * never asked to wait, so MSG_WAITALL and SO_RCVLOWAT are done here.
 */
static long sock_recv(int fd, uint8_t *to, size_t room, int flags, int moved, int rights, struct came *c)
{
	int all = flags & MSG_WAITALL, peek = flags & MSG_PEEK, oob = flags & MSG_OOB;
	int64_t end = 0;
	size_t at = 0;

	c->flags = c->name_n = c->n_fds = 0;
	if (moved && sock_opt(fd, SO_TYPE) != SOCK_STREAM)
		return 0;
	/* As sock_send(). A receive over UDP takes no notice of it. */
	if (oob && !is_tcp(fd)) {
		int domain = sock_opt(fd, SO_DOMAIN);

		if (domain < 0 || domain == AF_UNIX)
			return domain < 0 ? domain : -EOPNOTSUPP;
		oob = 0;
	}
	for (;;) {
		_Alignas(struct cmsghdr) uint8_t control[CMSG_SPACE(RIGHTS_MAX * sizeof(int)) + 512];
		size_t from = peek ? 0 : at, least;
		struct iovec iov = { to + from, room - from };
		struct msghdr m = { .msg_name = c->name, .msg_namelen = sizeof(c->name), .msg_iov = &iov, .msg_iovlen = 1,
			.msg_control = rights < 0 ? NULL : control, .msg_controllen = rights < 0 ? 0 : sizeof(control) };
		int went = at || moved, last = 0, mark = 0, left = 0, low;
		long r;

		/* What has moved is the answer, before an error (which the next call tells), and up to the mark of urgent data. */
		if (went && peek)
			last = sock_over(fd, POLLRDHUP | POLLPRI); /* a peek sees all that there is: one more, and no other */
		else if (went && ((is_tcp(fd) && !ioctl(fd, SIOCATMARK, &mark) && mark) || (sock_over(fd, POLLRDHUP) && (ioctl(fd, FIONREAD, &left) < 0 || !left))))
			return at;
		r = raw(recvmsg(fd, &m, (flags & ~MSG_WAITALL) | MSG_DONTWAIT | MSG_CMSG_CLOEXEC));
		if (r == -EINTR)
			continue;
		if (r >= 0) {
			int any = take_rights(&m, rights, c);

			c->flags |= m.msg_flags & (MSG_TRUNC | MSG_OOB | (rights < 0 ? 0 : MSG_CTRUNC));
			c->name_n = m.msg_namelen;
			/* A stream names nobody; Linux tells a Unix one's name. */
			if (c->name_n >= 2 && *(sa_family_t *)c->name == AF_UNIX && sock_opt(fd, SO_TYPE) == SOCK_STREAM)
				c->name_n = 0;
			at = from + r;
			if (at >= room || !r || oob || any || last || (rights >= 0 && (c->flags & MSG_CTRUNC)))
				return at;
			least = room;
			if (!all) {
				low = sock_opt(fd, SO_RCVLOWAT);
				if (low < (int64_t)room)
					least = low > 0 ? low : 0;
			}
			if (at >= least || sock_opt(fd, SO_TYPE) != SOCK_STREAM)
				return at;
		} else if (r != -EAGAIN) {
			return went ? (long)at : r;
		}
		if ((flags & MSG_DONTWAIT) || !blocking(fd))
			return at || moved ? (long)at : -EAGAIN;
		if (!end)
			end = sock_end(fd, SO_RCVTIMEO);
		/* poll() tells of SO_RCVLOWAT bytes, or of any: not of the fewer that are left to come, or beside those that a peek saw. */
		low = sock_opt(fd, SO_RCVLOWAT);
		/* Of an urgent byte by itself, at which this ends once something has moved, POLLIN does not tell. */
		r = sock_wait(fd, oob ? POLLPRI : at || moved ? POLLIN | POLLPRI : POLLIN, end, EAGAIN, (peek && at) || (low > 1 && (at || moved || room < (size_t)low)));
		if (r)
			return at || moved ? (long)at : r;
	}
}

/* Was it for its family that an address of `family` was EINVAL? A short one of another family is too short for Linux's look at the family. */
static int other_family(int fd, int family)
{
	int domain = sock_opt(fd, SO_DOMAIN);

	return domain > 0 && domain != AF_UNIX && domain != family;
}

/* bind() and connect(). `a` has room for a struct sockaddr_storage, and zeros after its `n` bytes. */
static long sock_addr(int fd, int is_connect, struct sockaddr *a, socklen_t n)
{
	int family = a->sa_family;
	long r;

	/* Linux takes AF_UNSPEC for AF_INET's where the address is all zeros. */
	if (!is_connect && family == AF_UNSPEC)
		a->sa_family = 0xffff;
	r = is_connect ? do_connect(fd, a, n) : raw(bind(fd, a, n));
	/* One that was begun without a wait, and failed, fails the next connect() too, with this if its own error was told. */
	if (is_connect && r == -ECONNABORTED && is_tcp(fd))
		r = do_connect(fd, a, n);
	if (r == -EINVAL && !(is_connect && family == AF_UNSPEC) && other_family(fd, family))
		r = -EAFNOSUPPORT;
	return r;
}

/* sockatmark(): of TCP's alone, as Linux's urgent data of a Unix stream is not POSIX's. */
static long sock_mark(int fd)
{
	int at = 0;

	if (own_fd(fd) || fcntl(fd, F_GETFD) < 0)
		return -EBADF;
	if (!is_tcp(fd))
		return -ENOTTY;
	return ioctl(fd, SIOCATMARK, &at) < 0 ? -errno : at != 0;
}

/* R_SOCK_ADDR to R_INTERFACES: an errno. */
static int do_sock(uint32_t op, struct req *r, struct buf *out)
{
	_Alignas(struct sockaddr_storage) uint8_t name[sizeof(struct sockaddr_storage)] = { 0 };
	int is_connect = op == R_SOCK_ADDR ? ru32(r) : 0, fd = op == R_SOCK_BACKLOG || op == R_INTERFACES ? -1 : (int)ru32(r);
	long n;

	if (own_fd(fd))
		return EBADF;
	switch (op) {
	case R_SOCK_ADDR: {
		size_t len = r->end - r->p;

		if (r->bad || len < sizeof(sa_family_t) || len > sizeof(name))
			return EINVAL;
		memcpy(name, r->p, len);
		return -sock_addr(fd, is_connect, (struct sockaddr *)name, len);
	}
	case R_SOCK_ACCEPT: {
		int flags = SOCK_CLOEXEC | (ru32(r) ? SOCK_NONBLOCK : 0);
		socklen_t len = sizeof(name);

		if (r->bad)
			return EINVAL;
		n = do_accept(fd, (struct sockaddr *)name, &len, flags);
		if (n < 0)
			return -n;
		forget_kind(n);
		bu32(out, n);
		bu32(out, len);
		bput(out, name, len < sizeof(name) ? len : sizeof(name));
		return 0;
	}
	case R_SOCK_SEND: {
		uint32_t flags = ru32(r), moved = ru32(r), whole = ru32(r), len = ru32(r), n_fds = ru32(r);
		int fds[RIGHTS_MAX];

		if (r->bad || len > sizeof(name) || n_fds > RIGHTS_MAX || (size_t)(r->end - r->p) < len + n_fds * sizeof(int))
			return EINVAL;
		memcpy(name, r->p, len);
		memcpy(fds, r->p + len, n_fds * sizeof(int));
		r->p += len + n_fds * sizeof(int);
		/* As sock_addr()'s bind(). */
		if (len && ((struct sockaddr *)name)->sa_family == AF_UNSPEC)
			((struct sockaddr *)name)->sa_family = 0xffff;
		n = sock_send(fd, r->p, r->end - r->p, whole, flags, moved, name, len, fds, n_fds);
		if (n == -EINVAL && len && other_family(fd, ((struct sockaddr *)name)->sa_family))
			n = -EAFNOSUPPORT;
		if (n < 0)
			return -n;
		bu32(out, n);
		return 0;
	}
	case R_SOCK_RECV: {
		uint32_t flags = ru32(r), moved = ru32(r), room = ru32(r);
		int rights = ru32(r);
		size_t at = out->len, len;
		struct came c;
		uint8_t *to;

		if (r->bad || room > MAX_FRAME / 2)
			return EINVAL;
		/* The bytes where they go when nothing comes beside them, as nearly always. */
		to = (uint8_t *)bspace(out, 16 + room) + 16;
		n = sock_recv(fd, to, room, flags, moved, rights, &c);
		if (n < 0)
			return -n;
		len = c.name_n < sizeof(c.name) ? c.name_n : sizeof(c.name);
		out->len = at + 16 + n;
		bspace(out, len + c.n_fds * sizeof(int));
		to = out->p + at + 16;
		if (len + c.n_fds)
			memmove(to + len + c.n_fds * sizeof(int), to, n);
		memcpy(to, c.name, len);
		memcpy(to + len, c.fds, c.n_fds * sizeof(int));
		memcpy(out->p + at, (uint32_t[4]){ n, c.flags, c.name_n, c.n_fds }, 16);
		return 0;
	}
	case R_SOCK_MARK:
		n = r->bad ? -EINVAL : sock_mark(fd);
		if (n < 0)
			return -n;
		bu32(out, n);
		return 0;
	case R_SOCK_BACKLOG: {
		FILE *f = fopen("/proc/sys/net/core/somaxconn", "re");
		unsigned long max;

		bu64(out, f && fscanf(f, "%lu", &max) == 1 ? max : ~0ull);
		if (f)
			fclose(f);
		return 0;
	}
	default: { /* R_INTERFACES */
		struct if_nameindex *all = if_nameindex();
		size_t at = out->len;

		if (!all)
			return errno;
		for (struct if_nameindex *i = all; i->if_index; i++) {
			struct { uint32_t index; char name[16]; } one = { .index = i->if_index };
			int twice = 0;

			/* libc tells an address's label, as "eth0:1", as one more of the same number. */
			for (size_t k = at; k < out->len; k += sizeof(one))
				twice |= !memcmp(out->p + k, &one.index, 4);
			strncpy(one.name, i->if_name, sizeof(one.name) - 1);
			if (!twice)
				bput(out, &one, sizeof(one));
		}
		if_freenameindex(all);
		return 0;
	}
	}
}

/* ------------------------------ the requests ------------------------------ */

/* Does a WASI request name a descriptor of kwwasi's own? It is the first word of all but some, the second too of those with two. R_POLL has a list (poll_fd()). */
static int names_own(uint32_t op, struct req r)
{
	if (op == R_POLL || op == R_SPAWN || op >= R_SYSCALL)
		return 0;
	return own_fd(ru32(&r)) || ((op == R_RENAMEAT || op == R_LINKAT || op == R_RENUMBER) && own_fd(ru32(&r)));
}

/* One request; the result goes to `out` (after the errno word). */
static int serve(uint32_t op, struct req *r, struct buf *out)
{
	char *owned[2] = { 0 };
	int e = 0;

	if (op >= R_SYSCALL && !extended)
		return ENOSYS;
	if (names_own(op, *r))
		return EBADF;
#define SYS(x) do { if ((x) < 0) e = errno; } while (0)
	switch (op) {
	case R_READ:
	case R_PREAD: {
		int fd = ru32(r);
		uint32_t len = ru32(r);
		uint64_t off = op == R_PREAD ? ru64(r) : 0;
		ssize_t n;

		if (r->bad)
			return EINVAL;
		if (len > MAX_FRAME / 2)
			len = MAX_FRAME / 2;
		if (op == R_READ && len && fd_kind(fd) == KIND_SOCK) {
			struct came c;

			n = sock_recv(fd, bspace(out, len), len, 0, 0, -1, &c);
			out->len -= len - (n > 0 ? n : 0);
			return n < 0 ? -n : 0;
		}
		if (op == R_READ && may_block(fd) && (e = wait_ready(fd, POLLIN)))
			return e < 0 ? 0 : e;
		void *p = bspace(out, len);
		do
			n = op == R_PREAD ? pread(fd, p, len, off) : read(fd, p, len);
		while (n < 0 && errno == EINTR && !tty_signal());
		out->len -= len - (n > 0 ? n : 0);
		if (n < 0)
			e = errno;
		break;
	}
	case R_WRITE:
	case R_PWRITE: {
		int fd = ru32(r);
		uint64_t off = op == R_PWRITE ? ru64(r) : 0;
		int k = op == R_WRITE && !r->bad ? fd_kind(fd) : KIND_NEVER;
		ssize_t n;

		if (r->bad)
			return EINVAL;
		/* A socket whose peer went away: EPIPE, not SIGPIPE (see the top). */
		if (k == KIND_SOCK) {
			n = sock_send(fd, r->p, r->end - r->p, 0, MSG_NOSIGNAL, 0, NULL, 0, NULL, 0);
			if (n >= 0)
				bu32(out, n);
			return n < 0 ? -n : 0;
		}
		if (k != KIND_NEVER && (e = wait_ready(fd, POLLOUT)))
			return e;
		do
			n = op == R_PWRITE ? pwrite(fd, r->p, r->end - r->p, off) : write(fd, r->p, r->end - r->p);
		while (n < 0 && errno == EINTR && !tty_signal());
		if (n < 0)
			e = errno;
		else
			bu32(out, n);
		break;
	}
	case R_SEEK: {
		int fd = ru32(r), whence = ru32(r);
		off_t pos = lseek(fd, (int64_t)ru64(r), whence);

		if (pos < 0)
			e = errno;
		else
			bu64(out, pos);
		break;
	}
	case R_CLOSE: {
		int fd = ru32(r);

		SYS(close(fd));
		forget_kind(fd);
		if (!e && fd == virt_fd)
			virt_fd = -1;
		break;
	}
	case R_FSTAT:
	case R_FDSTAT: {
		int fd = ru32(r), fl;
		struct stat st;

		if (fstat(fd, &st) < 0 || (fl = fcntl(fd, F_GETFL)) < 0) {
			e = errno;
			break;
		}
		if (op == R_FSTAT) {
			put_stat(out, &st);
		} else {
			int type = 0;
			socklen_t tl = sizeof(type);

			if (S_ISSOCK(st.st_mode) && getsockopt(fd, SOL_SOCKET, SO_TYPE, &type, &tl) < 0)
				type = 0;
			bu32(out, st.st_mode);
			bu32(out, flags_to_wire(fl));
			bu32(out, lseek(fd, 0, SEEK_CUR) >= 0);
			bu32(out, type);
		}
		break;
	}
	case R_SETFL: {
		int fd = ru32(r), fl = flags_from_wire(ru32(r)), cur = fcntl(fd, F_GETFL);

		if (cur < 0)
			e = errno;
		/* Linux cannot change O_DSYNC or O_SYNC after open (F_SETFL ignores them): another state than the descriptor's fails rather than pretend. */
		else if ((fl & (O_DSYNC | O_SYNC)) != (cur & (O_DSYNC | O_SYNC)))
			e = EOPNOTSUPP;
		else
			SYS(fcntl(fd, F_SETFL, (cur & ~(O_APPEND | O_NONBLOCK)) | (fl & (O_APPEND | O_NONBLOCK))));
		break;
	}
	case R_OPENAT: {
		int dirfd = ru32(r), fl = flags_from_wire(ru32(r)), fd;
		char *path = rrest(r, owned);

		/* Close-on-exec, which WASI cannot ask for: R_SPAWN_PROC's child gets what the program names, and R_EXEC's program what this one inherited. */
		fd = openat(resolve(dirfd, path, fl & O_CREAT), path, fl | O_CLOEXEC, 0666);
		if (fd < 0) {
			e = errno;
		} else {
			forget_kind(fd);
			bu32(out, fd);
		}
		break;
	}
	case R_STATAT: {
		int dirfd = ru32(r), fl = ru32(r);
		char *path = rrest(r, owned);
		struct stat st;

		if (fstatat(resolve(dirfd, path, 0), path, &st, fl & AT_SYMLINK_NOFOLLOW) < 0)
			e = errno;
		else
			put_stat(out, &st);
		break;
	}
	case R_READDIR: {
		int fd = ru32(r);
		uint32_t len = ru32(r);
		uint64_t cookie = ru64(r);

		if (len > MAX_FRAME / 2)
			len = MAX_FRAME / 2;
		e = r->bad ? EINVAL : do_readdir(fd, len, cookie, out);
		break;
	}
	case R_MKDIRAT: {
		int dirfd = ru32(r);

		char *path = rrest(r, owned);

		SYS(mkdirat(resolve(dirfd, path, 1), path, 0777));
		break;
	}
	case R_UNLINKAT: {
		int dirfd = ru32(r), fl = ru32(r);

		char *path = rrest(r, owned);

		SYS(unlinkat(resolve(dirfd, path, 0), path, fl & AT_REMOVEDIR));
		break;
	}
	case R_RENAMEAT: {
		int a = ru32(r), b = ru32(r);
		char *from = rstr(r, owned), *to = rstr(r, owned);

		SYS(renameat(resolve(a, from, 0), from, resolve(b, to, 1), to));
		break;
	}
	case R_READLINKAT: {
		int dirfd = ru32(r);
		char *path = rrest(r, owned), tmp[4096];
		ssize_t n = readlinkat(resolve(dirfd, path, 0), path, tmp, sizeof(tmp));

		if (n < 0)
			e = errno;
		else
			bput(out, tmp, n);
		break;
	}
	case R_SYMLINKAT: {
		int dirfd = ru32(r);
		char *target = rstr(r, owned), *path = rstr(r, owned);

		SYS(symlinkat(target, resolve(dirfd, path, 1), path));
		break;
	}
	case R_FTRUNCATE: {
		int fd = ru32(r);

		SYS(ftruncate(fd, ru64(r)));
		break;
	}
	case R_FSYNC: {
		int fd = ru32(r);

		SYS(ru32(r) ? fdatasync(fd) : fsync(fd));
		break;
	}
	case R_UTIMENS: {
		int dirfd = ru32(r), fl = ru32(r);
		struct timespec ts[2];

		ts[0] = ts_of(ru64(r));
		ts[1] = ts_of(ru64(r));
		char *path = rrest(r, owned);

		if (*path)
			SYS(utimensat(resolve(dirfd, path, 0), path, ts, fl & AT_SYMLINK_NOFOLLOW));
		else
			SYS(futimens(dirfd, ts));
		break;
	}
	case R_LINKAT: {
		int a = ru32(r), b = ru32(r), fl = ru32(r);
		char *from = rstr(r, owned), *to = rstr(r, owned);

		SYS(linkat(resolve(a, from, 0), from, resolve(b, to, 1), to, fl & AT_SYMLINK_FOLLOW));
		break;
	}
	case R_POLL: {
		int timeout = ru32(r);
		uint32_t n = ru32(r);
		struct pollfd *p;

		if (r->bad || n > 4096)
			return EINVAL;
		p = calloc(n + 2, sizeof(*p)); /* and wait_fds()'s two */
		for (uint32_t i = 0; i < n; i++) {
			p[i].fd = poll_fd(ru32(r));
			p[i].events = ru32(r);
		}
		int k = wait_fds(p, n, timeout < 0 ? -1 : timeout * 1000000ll);

		if (k < 0)
			e = -k;
		else
			for (uint32_t i = 0; i < n; i++)
				bu32(out, p[i].revents);
		free(p);
		break;
	}
	case R_RENUMBER: {
		int from = ru32(r), to = ru32(r);

		/* As R_OPENAT's: only standard descriptors are for a spawned child. */
		if (from == to ? fcntl(from, F_GETFD) < 0 : dup3(from, to, extended && to > 2 ? O_CLOEXEC : 0) < 0) {
			e = errno;
		} else if (from != to) {
			forget_kind(from);
			forget_kind(to);
			close(from);
			virt_fd = from == virt_fd ? to : to == virt_fd ? -1 : virt_fd;
		}
		break;
	}
	case R_ACCEPT: {
		int fd = ru32(r), fl = flags_from_wire(ru32(r));
		long nfd;

		if (r->bad)
			return EINVAL;
		nfd = do_accept(fd, NULL, NULL, SOCK_CLOEXEC | (fl & O_NONBLOCK ? SOCK_NONBLOCK : 0));
		if (nfd < 0) {
			e = -nfd;
		} else {
			forget_kind(nfd);
			bu32(out, nfd);
		}
		break;
	}
	case R_RECV: {
		int fd = ru32(r);
		uint32_t len = ru32(r), fl = ru32(r);
		size_t at = out->len;
		struct came c;
		long n;

		if (r->bad)
			return EINVAL;
		if (len > MAX_FRAME / 2)
			len = MAX_FRAME / 2;
		n = sock_recv(fd, (uint8_t *)bspace(out, 4 + len) + 4, len, (fl & 1 ? MSG_PEEK : 0) | (fl & 2 ? MSG_WAITALL : 0), 0, -1, &c);
		if (n < 0)
			return -n;
		out->len = at + 4 + n;
		memcpy(out->p + at, &(uint32_t){ (c.flags & MSG_TRUNC) != 0 }, 4);
		break;
	}
	case R_SEND: {
		int fd = ru32(r);
		long n;

		ru32(r); /* siflags: none defined */
		if (r->bad)
			return EINVAL;
		n = sock_send(fd, r->p, r->end - r->p, 0, MSG_NOSIGNAL, 0, NULL, 0, NULL, 0);
		if (n < 0)
			e = -n;
		else
			bu32(out, n);
		break;
	}
	case R_SHUTDOWN: {
		int fd = ru32(r);
		uint32_t how = ru32(r);

		if (r->bad || !how || how > 3)
			return EINVAL;
		SYS(shutdown(fd, how == 1 ? SHUT_RD : how == 2 ? SHUT_WR : SHUT_RDWR));
		break;
	}
	case R_ALLOCATE: {
		int fd = ru32(r);
		int64_t off = ru64(r), len = ru64(r);

		if (r->bad)
			return EINVAL;
		/* posix_fallocate() is fallocate() mode 0 (musl's falls back to nothing; zig 0.16's returns -1, not the error). */
		SYS(fallocate(fd, 0, off, len));
		break;
	}
	case R_SPAWN: {
		uint32_t arg = ru32(r);
		int tid = 0;

		if (r->bad)
			return EINVAL;
		threaded = extended;
		e = spawn_thread(arg, &tid);
		if (!e)
			bu32(out, tid);
		break;
	}
	case R_SYSCALL:
		e = do_syscall(r, out);
		break;
	case R_HAS_SYSCALL: {
		uint32_t nr = ru32(r), cmd = ru32(r);

		e = r->bad ? EINVAL : rule_for(nr, cmd) ? 0 : ENOSYS;
		break;
	}
	case R_SPAWN_PROC:
		e = do_spawn_proc(r, out);
		break;
	case R_EXEC:
		e = do_exec(r);
		break;
	case R_FORK:
		e = do_fork(out);
		break;
	case R_SETIDS:
		e = do_setids(r);
		break;
	case R_SIGMASK: {
		uint32_t how = ru32(r);
		uint64_t set = ru64(r), old;

		e = r->bad ? EINVAL : do_sigmask(how, set, &old);
		if (!e)
			bu64(out, old);
		break;
	}
	case R_START_SIGNALS:
		bu64(out, mask0);
		bu64(out, started_ignored());
		break;
	case R_SIGACTION: {
		uint32_t sig = ru32(r), how = ru32(r), sa = ru32(r);

		e = r->bad ? EINVAL : do_sigaction(sig, how, sa);
		break;
	}
	case R_SIGTAKE: {
		uint64_t mask = ru64(r), left;

		if (r->bad)
			break;
		bu64(out, take(mask, &left));
		bu64(out, left);
		break;
	}
	case R_SIGQUEUE: {
		int32_t pid = ru32(r);
		uint32_t sig = ru32(r), value = ru32(r);

		e = r->bad ? EINVAL : do_sigqueue(pid, sig, value);
		break;
	}
	case R_SIGWAIT:
	case R_SIGACCEPT: {
		uint64_t mask = ru64(r), ns = ru64(r);
		struct note n;

		/* 146 years are for ever. */
		e = r->bad ? EINVAL : do_sigwait(mask, ns >> 62 ? -1 : (int64_t)ns, &n, op == R_SIGACCEPT);
		if (!e)
			bput(out, &n, sizeof(n));
		break;
	}
	case R_RLIMIT: {
		uint32_t which = ru32(r), set = ru32(r);
		struct rlimit l = { .rlim_cur = ru64(r) };

		l.rlim_max = ru64(r);
		e = r->bad ? EINVAL : do_rlimit(which, set, &l);
		if (!e) {
			bu64(out, l.rlim_cur);
			bu64(out, l.rlim_max);
		}
		break;
	}
	case R_SIGFD: {
		int fd;

		e = do_sigfd(&fd);
		if (!e) {
			forget_kind(fd);
			bu32(out, fd);
		}
		break;
	}
	case R_WAIT: {
		uint32_t which = ru32(r);
		int32_t id = ru32(r);
		uint32_t flags = ru32(r);
		struct status st;

		e = r->bad ? EINVAL : do_wait(which, id, flags, &st);
		if (!e)
			bput(out, &st, sizeof(st));
		break;
	}
	case R_LIMIT: {
		uint32_t which = ru32(r);
		uint64_t value;

		e = r->bad ? EINVAL : do_limit(which, &value);
		if (!e)
			bu64(out, value);
		break;
	}
	/* Files. */
	case R_OPEN: {
		int dirfd = ru32(r), fl = ru32(r), fd;
		uint32_t mode = ru32(r);

		if (r->bad || r->p == r->end || r->end[-1])
			return EINVAL;
		if (own_fd(dirfd))
			return EBADF;
		fd = open_file(dirfd, (const char *)r->p, fl, mode);
		if (fd < 0) {
			e = errno;
		} else {
			forget_kind(fd);
			bu32(out, fd);
		}
		break;
	}
	/* Descriptors. */
	case R_FDFLAGS: {
		int fd = ru32(r), set = ru32(r);
		uint32_t flags = ru32(r);

		e = r->bad ? EINVAL : do_fdflags(fd, set, &flags);
		if (!e)
			bu32(out, flags);
		break;
	}
	case R_PPOLL:
		e = do_ppoll(r, out);
		break;
	case R_READ_ON:
		return read_on(r, out);
	case R_WRITE_ON:
		return write_on(r, out);
	case R_LISTENERS:
		e = do_listeners(out);
		break;
	/* Processes. */
	case R_SIGHEARD:
		bu32(out, me->heard != 0);
		break;
	case R_TIMER_CREATE: {
		uint32_t clock = ru32(r), sig = ru32(r), value = ru32(r), id;

		e = r->bad ? EINVAL : timer_new(clock, sig, value, &id);
		if (!e)
			bu32(out, id);
		break;
	}
	case R_TIMER_DELETE: {
		uint32_t id = ru32(r);

		e = r->bad ? EINVAL : timer_end(id);
		break;
	}
	case R_TIMER_SET:
	case R_TIMER_GET: {
		uint32_t id = ru32(r), abs = op == R_TIMER_SET ? ru32(r) : 0;
		uint64_t v[4] = { 0 }, left[2];

		for (int i = 0; op == R_TIMER_SET && i < 4; i++)
			v[i] = ru64(r);
		e = r->bad ? EINVAL : op == R_TIMER_SET ? timer_set(id, abs, v[0], v[1], v + 2, left) : timer_get(id, left);
		if (!e)
			bput(out, left, sizeof(left));
		break;
	}
	case R_TIMER_OVERRUN: {
		uint32_t id = ru32(r);
		int n;

		if (r->bad || id >= TIMERS_MAX || !timers[id].used)
			return EINVAL;
		n = timers[id].last;
		/* One that is not caught goes past on_signal(): dropped as it was let through, it was taken as far as the kernel counts. */
		if (timers[id].kid >= 0 && timers[id].sig && !(sig_caught & BIT(timers[id].sig)))
			n = syscall(SYS_timer_getoverrun, timers[id].kid);
		bu32(out, n < 0 ? 0 : n);
		break;
	}
	case R_CPU: {
		uint64_t cpu[2];
		uint32_t all;

		cpu[0] = ru64(r);
		cpu[1] = ru64(r);
		all = ru32(r);
		if (r->bad)
			return EINVAL;
		do_cpu(cpu, all);
		bput(out, cpu, sizeof(cpu));
		break;
	}
	case R_CLOCK_SET: {
		uint64_t ns = ru64(r), ahead;

		e = r->bad ? EINVAL : set_clock(ns, &ahead);
		if (!e)
			bu64(out, ahead);
		break;
	}
	case R_POLL_WALL: {
		int64_t ns = ru64(r), left = ru64(r);
		uint32_t n = ru32(r), due = 0;
		struct pollfd *p;

		if (r->bad || n > 4096)
			return EINVAL;
		p = calloc(n + 3, sizeof(*p)); /* with wait_wall()'s and wait_fds()'s */
		for (uint32_t i = 0; i < n; i++) {
			p[i].fd = poll_fd(ru32(r));
			p[i].events = ru32(r);
		}
		int k = wait_wall(p, n, ns, left, &due);

		if (k < 0)
			e = -k;
		bu32(out, due);
		/* The clock may have been set to it just now, by a program whose host has not told the others yet. */
		bu64(out, wall_ahead());
		for (uint32_t i = 0; i < n; i++)
			bu32(out, p[i].revents);
		free(p);
		break;
	}
	/* Threads. */
	case R_THREAD_KILL: {
		int tid = ru32(r);
		uint32_t sig = ru32(r);

		e = r->bad ? EINVAL : do_thread_kill(tid, sig);
		break;
	}
	case R_THREAD_INTERRUPT: {
		int tid = ru32(r);

		e = r->bad ? EINVAL : do_thread_interrupt(tid);
		break;
	}
	case R_THREAD_WAIT: {
		uint32_t word = ru32(r), before = ru32(r);
		uint64_t ns = ru64(r);

		e = r->bad || !word ? EINVAL : do_thread_wait(word, before, ns >> 62 ? -1 : (int64_t)ns);
		break;
	}
	case R_THREAD_WAKE: {
		uint32_t word = ru32(r), count = ru32(r), wake = ru32(r);

		if (r->bad)
			return EINVAL;
		bu32(out, do_thread_wake(word, count, wake));
		break;
	}
	case R_THREAD_CPU: {
		int tid = ru32(r);
		uint64_t ns = 0;

		e = r->bad ? EINVAL : do_thread_cpu(tid, &ns);
		if (!e)
			bu64(out, ns);
		break;
	}
	case R_THREAD_SCHED: {
		int tid = ru32(r), set = ru32(r), policy = ru32(r), priority = ru32(r);

		e = r->bad ? EINVAL : do_thread_sched(tid, set, &policy, &priority);
		if (!e) {
			bu32(out, policy);
			bu32(out, priority);
		}
		break;
	}
	case R_THREAD_END:
		thread_over();
		break;
	/* Ipc. */
	case R_IPC_LIMIT: {
		uint32_t which = ru32(r);
		uint64_t value;

		e = r->bad ? EINVAL : ipc_limit(which, &value);
		if (!e)
			bu64(out, value);
		break;
	}
	case R_MQ_OPEN: {
		int fl = ru32(r), fd;
		uint32_t mode = ru32(r), maxmsg = ru32(r), msgsize = ru32(r);

		if (r->bad || r->end - r->p < 2 || r->end[-1])
			return EINVAL;
		e = do_mq_open((const char *)r->p, fl, mode, maxmsg, msgsize, &fd);
		if (!e) {
			forget_kind(fd);
			bu32(out, fd);
		}
		break;
	}
	case R_IPC_UNLINK: {
		int sem = ru32(r);
		char path[sizeof(SEM_DIR "/sem.") + 256];

		if (r->bad || r->end - r->p < 2 || r->end[-1])
			return EINVAL;
		snprintf(path, sizeof(path), SEM_DIR "/sem.%s", (const char *)r->p + 1);
		SYS(sem ? unlink(path) : syscall(SYS_mq_unlink, r->p + 1));
		/* Both directories are everybody's, and sticky. */
		if (e == EPERM)
			e = EACCES;
		break;
	}
	case R_MQ_SEND: {
		struct mq_io c = { .nr = SYS_mq_timedsend };
		uint64_t deadline;

		c.fd = ru32(r);
		c.priority = ru32(r);
		deadline = ru64(r);
		c.n = ru32(r);
		if (r->bad)
			return EINVAL;
		if (own_fd(c.fd))
			return EBADF;
		c.p = (void *)r->p;
		/* Too many to be here; first, whether it is a queue to send to at all. */
		if (c.n > (size_t)(r->end - r->p))
			e = syscall(SYS_mq_getsetattr, c.fd, NULL, NULL) < 0 || (fcntl(c.fd, F_GETFL) & O_ACCMODE) == O_RDONLY ? EBADF : EMSGSIZE;
		else
			e = -do_mq_io(&c, deadline);
		break;
	}
	case R_MQ_RECEIVE: {
		struct mq_io c = { .nr = SYS_mq_timedreceive };
		uint64_t deadline;
		size_t at = out->len;
		uint32_t priority = 0;
		long n;

		c.fd = ru32(r);
		c.n = ru32(r);
		deadline = ru64(r);
		if (r->bad)
			return EINVAL;
		if (own_fd(c.fd))
			return EBADF;
		if (c.n > IPC_BYTES)
			c.n = IPC_BYTES;
		bspace(out, 4 + c.n);
		c.p = out->p + at + 4;
		c.priority = (uintptr_t)&priority;
		n = do_mq_io(&c, deadline);
		if (n < 0) {
			e = -n;
			break;
		}
		memcpy(out->p + at, &priority, 4);
		out->len = at + 4 + n;
		break;
	}
	case R_MQ_ATTR: {
		int fd = ru32(r), set = ru32(r);
		long nonblock[8] = { ru32(r) }, a[8];

		if (r->bad)
			return EINVAL;
		if (own_fd(fd))
			return EBADF;
		SYS(syscall(SYS_mq_getsetattr, fd, set ? nonblock : NULL, a));
		for (int i = 0; !e && i < 4; i++)
			bu32(out, a[i]);
		break;
	}
	case R_MQ_NOTIFY: {
		int fd = ru32(r);
		uint32_t sig = ru32(r), value = ru32(r);

		e = r->bad ? EINVAL : do_mq_notify(own_fd(fd) ? -1 : fd, sig, value);
		break;
	}
	case R_SEM_OPEN: {
		int fl = ru32(r);
		uint32_t mode = ru32(r), value = ru32(r), id;

		if (r->bad || r->end - r->p < 2 || r->end[-1])
			return EINVAL;
		e = do_sem_open((const char *)r->p, fl, mode, value, &id);
		if (!e)
			bu32(out, id);
		break;
	}
	case R_SEM: {
		uint32_t id = ru32(r), what = ru32(r), value = 0;
		struct sem *s;

		if (r->bad || what > 2)
			return EINVAL;
		if (!what) {
			e = sem_shut(id);
		} else if ((s = sem_get(id))) {
			if (what == 1)
				e = sem_up(s);
			else
				value = *s->data;
			sem_put(s);
		} else {
			e = EINVAL;
		}
		if (!e)
			bu32(out, value);
		break;
	}
	case R_SEM_WAIT: {
		uint32_t id = ru32(r), nowait = ru32(r);
		uint64_t deadline = ru64(r);

		e = r->bad ? EINVAL : do_sem_wait(id, nowait, deadline);
		break;
	}
	case R_IPC_GET: {
		uint32_t set = ru32(r), key = ru32(r), count = ru32(r), fl = ru32(r), mode = ru32(r);
		long id = r->bad || (fl & ~(IPC_CREAT | IPC_EXCL)) || mode > 0777 ? -EINVAL : do_ipc_get(set, key, count, fl, mode);

		if (id < 0)
			e = -id;
		else
			bu32(out, id);
		break;
	}
	case R_MSGSND: {
		struct msg_io c = { .send = 1, .id = ru32(r) };
		long type = (int32_t)ru32(r);
		uint32_t nowait = ru32(r);

		c.n = ru32(r);
		/* Fewer than `n`: too many. */
		if (r->bad || c.n > (size_t)(r->end - r->p))
			return EINVAL;
		c.p = malloc(sizeof(long) + c.n);
		if (!c.p)
			return ENOMEM;
		memcpy(c.p, &type, sizeof(type));
		memcpy((char *)c.p + sizeof(type), r->p, c.n);
		e = -do_msg_io(&c, nowait);
		free(c.p);
		break;
	}
	case R_MSGRCV: {
		struct msg_io c = { 0 };
		size_t at = out->len;
		int32_t type;
		long n;

		c.id = ru32(r);
		c.type = ru32(r);
		c.n = ru32(r);
		c.flags = ru32(r);
		if (r->bad || (c.flags & ~(IPC_NOWAIT | MSG_NOERROR | MSG_EXCEPT)))
			return EINVAL;
		if (c.n > IPC_BYTES)
			c.n = IPC_BYTES;
		bspace(out, 8 + c.n);
		c.p = out->p + at;
		n = do_msg_io(&c, c.flags & IPC_NOWAIT);
		if (n < 0) {
			e = -n;
			break;
		}
		/* The type is a long there: its low half goes just before the text. */
		memcpy(&type, out->p + at, 4);
		memcpy(out->p + at + 4, &type, 4);
		out->len = at + 8 + n;
		break;
	}
	case R_IPC_CTL: {
		uint32_t set = ru32(r), id = ru32(r), command = ru32(r);

		if (r->bad || command > 2)
			return EINVAL;
		if (command == 2) {
			e = do_ipc_stat(set, id, out);
		} else if (command == 1) {
			uint32_t uid = ru32(r), gid = ru32(r), mode = ru32(r), qbytes = ru32(r);

			e = r->bad ? EINVAL : do_ipc_set(set, id, uid, gid, mode, qbytes);
		} else {
			SYS(set ? semctl(id, 0, IPC_RMID) : msgctl(id, IPC_RMID, NULL));
		}
		break;
	}
	case R_SEMOP: {
		int id = ru32(r);
		uint32_t count = ru32(r);
		uint64_t timeout = ru64(r);

		e = r->bad ? EINVAL : do_semop(id, count, timeout, r->p, r->end - r->p);
		break;
	}
	case R_SEMVAL: {
		int id = ru32(r);
		uint32_t num = ru32(r), look = ru32(r), count = look ? 0 : ru32(r);

		e = r->bad ? EINVAL : look ? do_semval(id, num, out) : do_semset(id, num, count, r->p, r->end - r->p);
		break;
	}
	/* Sockets. */
	case R_SOCK_ADDR:
	case R_SOCK_ACCEPT:
	case R_SOCK_SEND:
	case R_SOCK_RECV:
	case R_SOCK_MARK:
	case R_SOCK_BACKLOG:
	case R_INTERFACES:
		e = do_sock(op, r, out);
		break;
	default:
		e = ENOSYS;
	}
#undef SYS
	free(owned[0]);
	free(owned[1]);
	return r->bad ? EINVAL : e;
}

/* serve(), with by_kernel right for a call that can raise CALL_SIGS: any write, a file made longer, a system call but the program's own kill(). */
static int serve_call(uint32_t op, struct req *r, struct buf *out)
{
	uint64_t held = by_kernel, pending = 0;
	int e;

	if (op != R_WRITE && op != R_PWRITE && op != R_WRITE_ON && op != R_SOCK_SEND && op != R_FTRUNCATE && op != R_ALLOCATE && (op != R_SYSCALL || ru32(&(struct req){ r->p, r->end, 0 }) == SYS_kill))
		return serve(op, r, out);
	by_kernel = CALL_SIGS;
	e = serve(op, r, out);
	/* One that is blocked comes with the R_SIGMASK that lets it. */
	if (e == EFBIG || e == EPIPE)
		syscall(SYS_rt_sigpending, &pending, sizeof(pending));
	by_kernel = held | (pending & (1ull << ((e == EFBIG ? SIGXFSZ : SIGPIPE) - 1)));
	return e;
}

static int open_dir(const char *path)
{
	int fd = open(path, O_RDONLY | O_DIRECTORY);

	if (fd < 0)
		fd = open(path, O_PATH | O_DIRECTORY);
	return fd;
}

/* Move fd to `at` or above (close-on-exec); dies on failure. */
static int high(int fd, int at)
{
	int hi = fd < 0 ? -1 : fcntl(fd, F_DUPFD_CLOEXEC, at);

	if (hi < 0)
		die("fcntl");
	close(fd);
	return hi;
}

/* Descriptor 3, the program's "/" (extend() may move it), and how its paths are resolved (the top, resolve()). */
static void preopen(void)
{
	const char *mode = getenv("KWWASI_CWD");
	struct stat c, r;
	char cwd[4096];
	int fd;

	root_fd = high(open_dir("/"), 520);
	own[root_fd] = 1;
	if (mode && !strcmp(mode, "root"))
		prefer_root = 1;
	if (mode && !strcmp(mode, "cwd"))
		strict_cwd = 1;
	warn_collision = !mode || !*mode;
	if ((mode && !strcmp(mode, "off")) || (stat(".", &c) == 0 && stat("/", &r) == 0 && c.st_dev == r.st_dev && c.st_ino == r.st_ino)) {
		fd = dup(root_fd);
	} else {
		/* The cwd; one this process may not search can still be had by its path, else a stand-in. */
		fd = open_dir(".");
		if (fd < 0 && getcwd(cwd, sizeof(cwd)))
			fd = open(cwd, O_PATH | O_DIRECTORY);
		if (fd < 0)
			fd = open("/dev/null", O_RDONLY);
		virt_fd = 3;
	}
	fd = high(fd, 600);
	kept_fd = fcntl(3, F_DUPFD_CLOEXEC, 610);
	if (kept_fd >= 0) {
		if (kept_fd < OWN_MAX)
			own[kept_fd] = 1;
		while (fcntl(++preopen_fd, F_GETFD) >= 0)
			;
	}
	if (dup3(fd, 3, O_CLOEXEC) < 0)
		die("dup3");
	close(fd);
}

/* A listening TCP socket for "ADDR:PORT" (KWWASI_TCPLISTEN, the top); -1 with errno (EINVAL: not ADDR:PORT). */
static int listen_on(char *spec)
{
	union {
		struct sockaddr sa;
		struct sockaddr_in in;
		struct sockaddr_in6 in6;
	} a = { 0 };
	char *port = strrchr(spec, ':'), *host = spec, *end;
	socklen_t alen = sizeof(a.in);
	long pn;
	int s, one = 1;

	if (!port || !port[1])
		goto bad;
	*port++ = 0;
	pn = strtol(port, &end, 10);
	if (*end || pn < 0 || pn > 65535)
		goto bad;
	if (host[0] == '[') {
		size_t n = strlen(host);

		if (n < 2 || host[n - 1] != ']')
			goto bad;
		host[n - 1] = 0;
		a.in6.sin6_family = AF_INET6;
		a.in6.sin6_port = htons(pn);
		if (inet_pton(AF_INET6, host + 1, &a.in6.sin6_addr) != 1)
			goto bad;
		alen = sizeof(a.in6);
	} else {
		a.in.sin_family = AF_INET;
		a.in.sin_port = htons(pn);
		if (*host && inet_pton(AF_INET, host, &a.in.sin_addr) != 1)
			goto bad;
	}
	s = socket(a.sa.sa_family, SOCK_STREAM, 0);
	if (s < 0)
		return -1;
	setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &one, sizeof(one));
	if (bind(s, &a.sa, alen) < 0 || listen(s, 128) < 0) {
		int e = errno;

		close(s);
		errno = e;
		return -1;
	}
	return s;
bad:
	errno = EINVAL;
	return -1;
}

/* KWWASI_TCPLISTEN's sockets, at descriptors 4, 5, ... (the top). */
static void tcp_listen(void)
{
	const char *spec = getenv("KWWASI_TCPLISTEN");
	int next = 4;

	for (const char *p = spec ? spec : ""; *p;) {
		size_t n = strcspn(p, ",");
		char item[128], what[128];
		int s;

		snprintf(item, sizeof(item), "%.*s", (int)n, p);
		memcpy(what, item, sizeof(what)); /* listen_on() cuts item up */
		p += n + (p[n] == ',');
		if (!n)
			continue;
		/* kwwasi's own descriptors are at 512 and above: an open one here is inherited. */
		if (fcntl(next, F_GETFD) >= 0) {
			fprintf(stderr, "kwwasi: KWWASI_TCPLISTEN %s: descriptor %d is already open (inherited)\n", what, next);
			exit(126);
		}
		s = n < sizeof(item) ? listen_on(item) : (errno = EINVAL, -1);
		if (s < 0) {
			fprintf(stderr, "kwwasi: KWWASI_TCPLISTEN %s: %s\n", what,
				errno == EINVAL ? "not ADDR:PORT (a numeric IPv4 address, [IPv6] or none, and a port)" : strerror(errno));
			exit(126);
		}
		s = high(s, 600);
		if (dup3(s, next++, O_CLOEXEC) < 0)
			die("dup3");
		close(s);
	}
}

/* A connection to the host (vsock port KWWASI_PORT), at 512 or above (close-on-exec); -1 with errno. */
static int connect_host(void)
{
	int s = kw_connect(VMADDR_CID_HOST, KWWASI_PORT), hi;

	if (s < 0)
		return -1;
	hi = fcntl(s, F_DUPFD_CLOEXEC, 512);
	if (hi >= 0) {
		close(s);
		s = hi;
	}
	if (s < OWN_MAX)
		own[s] = 1;
	return s;
}

/* The module, kept open (above the program's descriptors) until the host has it; its path and size. */
static int mod_fd = -1;
static const char *mod_path;
static uint64_t mod_size;

/* MODULE (the program's connection): send the module if asked, and keep the program's token. */
static void module_asked(const uint8_t *payload, uint32_t len)
{
	uint32_t want = 1;

	if (len >= 4)
		memcpy(&want, payload, 4);
	if (len >= 4 + TOKEN)
		memcpy(token, payload + 4, TOKEN);
	if (mod_fd < 0)
		return;
	if (want)
		send_module(mod_fd, mod_path, mod_size);
	own[mod_fd] = 0;
	close(mod_fd);
	mod_fd = -1;
}

/* Serve this thread's connection: requests until EXIT, or for a wasm thread's, until it ends (lost()). */
static _Noreturn void serve_requests(void)
{
	struct buf out = { 0 }; /* kept from one reply to the next, as rx (btrim()) */

	for (;;) {
		uint32_t h[2];
		uint8_t *payload = recv_frame(h);
		struct req r;
		int e;

		if (h[0] == OP_EXIT)
			host_exit(payload, h[1]);
		if (h[0] == OP_MODULE && !thread_conn) {
			module_asked(payload, h[1]);
			continue;
		}
		if (h[0] == OP_EXTEND && !thread_conn) {
			uint32_t flags = 0;

			if (h[1] >= 4)
				memcpy(&flags, payload, 4);
			extend(flags);
			continue;
		}
		if (kept_fd >= 0 && !thread_conn) {
			/* No EXTEND before the first request: the inherited 3 is replaced. */
			own[kept_fd] = 0;
			close(kept_fd);
			kept_fd = -1;
		}
		r = (struct req){ payload, payload + h[1], 0 };
		bframe(&out);
		bu32(&out, 0);
		e = serve_call(h[0], &r, &out);
		if (e)
			out.len = HDR + 4; /* the errno alone */
		memcpy(out.p + HDR, &e, 4);
		/* A signal that came during the call, or by it (the program's own kill(), a mask), is known to the host before the reply. */
		if (!host_spoke)
			tell();
		if (!host_spoke)
			send_frame(OP_REPLY, &out);
		host_spoke = 0;
		btrim(&out);
	}
}

/* R_SPAWN's handover to the new thread: its start argument, then its tid or why it failed. */
struct spawn {
	uint32_t arg;
	uint64_t mask; /* its signal mask, the spawner's */
	int told, policy, priority; /* the spawner's (R_THREAD_SCHED), which it starts with */
	int tid, err;
	sem_t done;
};

/* A wasm thread's pthread: its own connection (THREAD), then that thread's requests. */
static void *wasm_thread(void *p) /* with every signal blocked, until it is one of the program's: before, one would be the first thread's (on_signal()) */
{
	struct spawn *sp = p;
	struct buf f = { 0 };
	struct thread self = { .tid = gettid(), .ev = -1, .told = sp->told, .policy = sp->policy, .priority = sp->priority };
	int s;

	pthread_mutex_lock(&connect_lock);
	s = connect_host();
	pthread_mutex_unlock(&connect_lock);
	me = &self;
	thread_conn = 1;
	if (s < 0) {
		sp->err = errno;
		sem_post(&sp->done);
		return NULL;
	}
	sock = s;
	if (extended && !thread_ev_made()) {
		sp->err = EAGAIN; /* no descriptor for it */
		own[sock] = 0;
		close(sock);
		sem_post(&sp->done);
		return NULL;
	}
	sp->tid = self.tid;
	thread_begin();
	kmask(SIG_SETMASK, sp->mask);
	bframe(&f);
	bu32(&f, KWWASI_VERSION);
	bput(&f, token, TOKEN);
	bu32(&f, sp->tid);
	bu32(&f, sp->arg);
	memcpy(f.p, (uint32_t[2]){ OP_THREAD, f.len - HDR }, HDR);
	/* Not send_all(): a failure goes to the spawner as an error. */
	for (size_t at = 0; at < f.len;) {
		ssize_t w = send(sock, f.p + at, f.len - at, MSG_NOSIGNAL);

		if (w < 0 && errno == EINTR)
			continue;
		if (w <= 0) {
			sp->err = w < 0 ? errno : EPIPE;
			thread_over();
			own[sock] = 0;
			close(sock);
			free(f.p);
			sem_post(&sp->done);
			return NULL;
		}
		at += w;
	}
	free(f.p);
	sem_post(&sp->done); /* sp is the spawner's, gone after this */
	serve_requests();
}

/* thread-spawn (R_SPAWN): a pthread for the new wasm thread, once it has connected; its Linux tid is the wasm thread's id. */
static int spawn_thread(uint32_t arg, int *tid)
{
	struct spawn sp = { .arg = arg, .told = me->told, .policy = me->policy, .priority = me->priority };
	pthread_attr_t a;
	pthread_t t;
	int e;

	if (sem_init(&sp.done, 0, 0))
		return errno;
	sp.mask = kmask(SIG_BLOCK, ~LIBC_SIGS);
	pthread_attr_init(&a);
	pthread_attr_setdetachstate(&a, PTHREAD_CREATE_DETACHED);
	pthread_attr_setstacksize(&a, 256 << 10);
	e = pthread_create(&t, &a, wasm_thread, &sp);
	kmask(SIG_SETMASK, sp.mask);
	pthread_attr_destroy(&a);
	if (!e) {
		while (sem_wait(&sp.done) && errno == EINTR)
			;
		e = sp.err;
		*tid = sp.tid;
	}
	sem_destroy(&sp.done);
	return e;
}

int main(int argc, char **argv)
{
	int fd;
	struct buf start = { 0 };
	extern char **environ;
	struct stat st;
	int envc = 0;
	size_t clocks;
	char cwd[4096];

	first_thread.tid = getpid();
	if (argc < 3) {
		fprintf(stderr, "usage: kwwasi PATH ARGV0 [ARG...] (run by binfmt_misc with flag P)\n");
		return 2;
	}
	own_name = argv[0];
	if (!strncmp(argv[1], NAMELESS, sizeof(NAMELESS) - 1))
		fd = atoi(argv[1] + sizeof(NAMELESS) - 1);
	else
		fd = open(argv[1], O_RDONLY | O_CLOEXEC);
	if (fd < 0 || fstat(fd, &st) < 0)
		die(argv[1]);
	mod_fd = high(fd, 530);
	own[mod_fd] = 1;
	mod_path = argv[1];
	mod_size = st.st_size;

	tcp_listen();
	sock = connect_host();
	if (sock < 0)
		die("connect to the host (vsock port 1021)");

	preopen();

	while (environ && environ[envc])
		envc++;
	bframe(&start);
	bu32(&start, KWWASI_VERSION);
	bu32(&start, argc - 2);
	bu32(&start, envc);
	bu32(&start, 1); /* preopens */
	put_identity(&start, &st, 0);
	clocks = start.len;
	bspace(&start, 16); /* the clocks, read last (below) */
	bu32(&start, getpid());
	bu32(&start, getppid());
	bu32(&start, getuid());
	bu32(&start, geteuid());
	bu32(&start, getgid());
	bu32(&start, getegid());
	for (int i = 2; i < argc; i++)
		bstr(&start, argv[i]);
	for (int i = 0; i < envc; i++)
		bstr(&start, environ[i]);
	bu32(&start, 3);
	bstr(&start, "/");
	if (!getcwd(cwd, sizeof(cwd)))
		cwd[0] = 0;
	bstr(&start, cwd);
	{
		/* PATH, made absolute as it is: a symlink's own name. */
		const char *exe = argv[1], *slash = *exe != '/' && strcmp(cwd, "/") ? "/" : "";

		while (!strncmp(exe, "./", 2))
			for (exe += 2; *exe == '/'; exe++)
				;
		if (*exe == '/')
			cwd[0] = 0, slash = "";
		if (!strncmp(exe, NAMELESS, sizeof(NAMELESS) - 1) || (*exe != '/' && !cwd[0]))
			exe = slash = ""; /* it cannot be told */
		bu32(&start, strlen(cwd) + strlen(slash) + strlen(exe));
		bput(&start, cwd, strlen(cwd));
		bput(&start, slash, strlen(slash));
		bput(&start, exe, strlen(exe));
	}
	bu32(&start, preopen_fd);
	{
		/* As late as can be, so the host's offsets lag the guest's clocks only by the frame's delivery. */
		struct timespec rt, mt;
		uint64_t real, mono, ctime = (uint64_t)st.st_ctim.tv_sec * 1000000000u + st.st_ctim.tv_nsec, fl;

		clock_gettime(CLOCK_REALTIME, &rt);
		clock_gettime(CLOCK_MONOTONIC, &mt);
		real = (uint64_t)rt.tv_sec * 1000000000u + rt.tv_nsec;
		mono = (uint64_t)mt.tv_sec * 1000000000u + mt.tv_nsec;
		fl = ctime + SETTLE_NS <= real ? 0 : UNSETTLED;
		memcpy(start.p + clocks - 8, &fl, 8); /* the identity's flags */
		memcpy(start.p + clocks, &real, 8);
		memcpy(start.p + clocks + 8, &mono, 8);
	}
	send_frame(OP_START, &start);
	free(start.p);

	serve_requests();
}

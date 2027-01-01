// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/mount.h>
#include <sys/wait.h>
#include <unistd.h>

static void require(int ok, const char *what)
{
    if (!ok) { fprintf(stderr, "FAIL mixed: %s (%s)\n", what, strerror(errno)); exit(1); }
}

/* Reuse data/code VAs and allocate sparse page tables between unmaps. Each
 * process checks COW isolation before its exit tears all those mappings down.
 * Pointer-shaped data makes stale translations into reused page tables visible.
 */
static void reuse(void)
{
    for (unsigned round = 0; round < 12; round++) {
        uint64_t *p[32];
        for (unsigned i = 0; i < 32; i++) {
            void *va = (void *)(uintptr_t)(0x200000000UL + i * 0x200000UL);
            p[i] = mmap(va, 4096, PROT_READ | PROT_WRITE,
                        MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
            require(p[i] == va, "sparse mmap");
            for (unsigned j = 0; j < 512; j++) p[i][j] = (uintptr_t)p[i] + round + j;
        }
        pid_t child = fork();
        require(child >= 0, "COW fork");
        if (!child) {
            for (unsigned i = 0; i < 32; i++) {
                require(p[i][0] == (uintptr_t)p[i] + round, "child COW input");
                p[i][0] = 0x5555b524c5e0UL;
            }
            _exit(0);
        }
        int status;
        require(waitpid(child, &status, 0) == child && status == 0, "COW child exit");
        for (unsigned i = 0; i < 32; i++) {
            for (unsigned j = 0; j < 512; j++)
                require(p[i][j] == (uintptr_t)p[i] + round + j, "parent COW contents");
            require(mprotect(p[i], 4096, PROT_READ) == 0, "mprotect read");
            require(mprotect(p[i], 4096, PROT_READ | PROT_WRITE) == 0, "mprotect write");
            p[i][0] = round;
            require(munmap(p[i], 4096) == 0, "sparse munmap");
        }
        unsigned char *code = mmap((void *)0x300000000UL, 4096,
            PROT_READ | PROT_WRITE | PROT_EXEC,
            MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
        require(code == (void *)0x300000000UL, "code mmap");
#ifdef __x86_64__
        unsigned char insn[] = {0xb8, round, 0, 0, 0, 0xc3};
#else
        uint32_t insn[] = {0x52800000U | (round << 5), 0xd65f03c0U};
#endif
        memcpy(code, insn, sizeof(insn));
        __builtin___clear_cache((char *)code, (char *)code + sizeof(insn));
        for (unsigned j = 0; j < 64; j++)
            require(((unsigned (*)(void))code)() == round, "reused code VA");
        require(munmap(code, 4096) == 0, "code munmap");
    }
}

int main(int argc, char **argv)
{
    /* One pid repeatedly crosses both exec paths. A64 busybox is not involved
     * in selecting the peer, and no binfmt_misc interpreter is registered.
     */
    if (getpid() == 1) {
        mount("proc", "/proc", "proc", 0, NULL);
        alarm(150);
    }
    setvbuf(stdout, NULL, _IONBF, 0);
    unsigned remaining = argc > 1 ? strtoul(argv[1], NULL, 10) : 8;
    int same = argc > 2 && !strcmp(argv[2], "same");
    reuse();
#ifdef __x86_64__
    const char *isa = "x86_64", *peer = "/usr/bin/mixed-a64";
#else
    const char *isa = "a64", *peer = "/usr/bin/mixed-x86_64";
#endif
    if (same) peer = argv[0];
    printf("mixed: %s reuse/COW/code ok remaining=%u\n", isa, remaining);
    if (remaining) {
        char n[16];
        unsigned char header[64];
        int fd = open(peer, O_RDONLY);
        require(fd >= 0 && read(fd, header, sizeof(header)) == sizeof(header), "peer ELF header");
        if (memcmp(header, "\177ELF\2\1", 6)) {
            fprintf(stderr, "mixed: bad peer %s bytes=", peer);
            for (unsigned i = 0; i < sizeof(header); i++) fprintf(stderr, "%02x", header[i]);
            unsigned char *image = mmap(NULL, 4096, PROT_READ, MAP_PRIVATE, fd, 0);
            fprintf(stderr, " mmap=");
            if (image != MAP_FAILED) {
                for (unsigned i = 0; i < sizeof(header); i++) fprintf(stderr, "%02x", image[i]);
                munmap(image, 4096);
            }
            fprintf(stderr, "\n");
            pid_t probe = fork();
            if (!probe) {
                execl("/bin/busybox", "busybox", "sha256sum", peer, NULL);
                _exit(127);
            }
            int status;
            require(probe > 0 && waitpid(probe, &status, 0) == probe && status == 0, "peer hash probe");
        }
        close(fd);
        require(!memcmp(header, "\177ELF\2\1", 6), "peer ELF magic/class");
        snprintf(n, sizeof(n), "%u", remaining - 1);
        execl(peer, peer, n, same ? "same" : NULL, NULL);
        fprintf(stderr, "mixed: exec errno=%d header=", errno);
        for (unsigned i = 0; i < sizeof(header); i++) fprintf(stderr, "%02x", header[i]);
        fprintf(stderr, "\n");
        require(0, "cross-ISA exec");
    }
    puts("mixed: 0 failure(s)");
    return 0;
}

// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
#define _GNU_SOURCE
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

static unsigned char *memory;
static pthread_barrier_t ready;
struct work { unsigned offset, count, cpu; };

static void *add(void *arg)
{
    struct work *w = arg;
    unsigned long mask = 1UL << w->cpu;
    /* Pin only when that CPU exists; UP still checks every access shape. */
    if (sysconf(_SC_NPROCESSORS_ONLN) > w->cpu)
        pthread_setaffinity_np(pthread_self(), sizeof(mask), (void *)&mask);
    pthread_barrier_wait(&ready);
    for (unsigned i = 0; i < w->count; i++) {
        uint32_t one = 1;
        __asm__ volatile("lock xaddl %0,(%1)" : "+r"(one) : "r"(memory + w->offset) : "cc", "memory");
    }
    return NULL;
}

int main(void)
{
    int failures = 0;
    alarm(120);
    memory = mmap(NULL, 8192, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (memory == MAP_FAILED) return 1;
    const unsigned offsets[] = {1, 5, 63, 4093};
    for (unsigned i = 0; i < sizeof(offsets) / sizeof(offsets[0]); i++) {
        unsigned offset = offsets[i], base = offset & ~3U;
        unsigned count = offset >= 63 ? 32 : 20000;
        memset(memory, 0, 8192);
        pthread_t a, b;
        struct work wa = {base, count, 0}, wb = {offset, count, 1};
        if (pthread_barrier_init(&ready, NULL, 2) || pthread_create(&a, NULL, add, &wa) ||
            pthread_create(&b, NULL, add, &wb)) return 1;
        pthread_join(a, NULL);
        pthread_join(b, NULL);
        pthread_barrier_destroy(&ready);
        uint64_t value;
        memcpy(&value, memory + base, sizeof(value));
        uint64_t expected = count * (1ULL + (1ULL << (8 * (offset - base))));
        int ok = value == expected;
        printf("atomic-audit: offset=%u ok=%d\n", offset, ok);
        if (!ok) fprintf(stderr, "FAIL atomic offset=%u got=%llx expected=%llx\n",
                         offset, (unsigned long long)value, (unsigned long long)expected);
        failures += !ok;
    }
    printf("atomic-audit: %d failure(s)\n", failures);
    return !!failures;
}

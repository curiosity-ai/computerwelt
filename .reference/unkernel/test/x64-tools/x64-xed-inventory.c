// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Jeremy Su
/* Offline reference tool. Link against Intel XED on the audit host only;
 * neither XED nor this program is linked into kwemu or the kernel. */
#include <stdio.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include "xed-interface.h"

static uint64_t seen[1u << 21];
static unsigned char selected[XED_ISA_SET_LAST];
static FILE *cases;
static xed_chip_features_t profile;
static unsigned long candidates, emitted;

static unsigned width_code(unsigned bits) {
    return bits == 16 ? 0 : bits == 32 ? 1 : bits == 64 ? 2 : 3;
}

static int first_key(uint64_t key) {
    if (emitted >= (1u << 20)) { fputs("inventory representative limit exceeded\n", stderr); exit(3); }
    uint64_t hash = key;
    hash ^= hash >> 30; hash *= UINT64_C(0xbf58476d1ce4e5b9);
    hash ^= hash >> 27; hash *= UINT64_C(0x94d049bb133111eb);
    hash ^= hash >> 31;
    unsigned slot = hash & ((1u << 21) - 1);
    while (seen[slot] && seen[slot] != key) slot = (slot + 1) & ((1u << 21) - 1);
    if (seen[slot] == key) return 0;
    seen[slot] = key;
    return 1;
}

static void consider(unsigned mode, unsigned encoding, unsigned variant, const unsigned char bytes[15]) {
    xed_state_t state;
    xed_state_init2(&state, mode == 64 ? XED_MACHINE_MODE_LONG_64 : XED_MACHINE_MODE_LEGACY_32,
        mode == 64 ? XED_ADDRESS_WIDTH_64b : XED_ADDRESS_WIDTH_32b);
    xed_decoded_inst_t insn;
    xed_decoded_inst_zero_set_mode(&insn, &state);
    ++candidates;
    if (xed_decode_with_features(&insn, bytes, 15, &profile) != XED_ERROR_NONE) return;
    // REX2 retains the base instruction's ISA-set label in XED. APX is not
    // advertised by this CPU, so the prefix needs its own feature filter.
    if (xed3_operand_get_rex2(&insn)) return;
    xed_isa_set_enum_t isa = xed_decoded_inst_get_isa_set(&insn);
    if (!selected[isa]) return;
    const xed_inst_t *template = xed_decoded_inst_inst(&insn);
    unsigned index = (unsigned)(template - xed_inst_table_base());
    unsigned len = xed_decoded_inst_get_length(&insn);
    unsigned osz = xed_decoded_inst_get_operand_width(&insn);
    unsigned asz = xed_operand_values_get_effective_address_width(xed_decoded_inst_operands_const(&insn));
    unsigned memory = xed_decoded_inst_number_of_memory_operands(&insn) != 0;
    unsigned shape = memory ? 1 : 0;
    if (memory && xed_decoded_inst_get_base_reg(&insn, 0) == XED_REG_RIP) shape = 2;
    else if (memory && xed_decoded_inst_get_index_reg(&insn, 0) != XED_REG_INVALID) shape = 3;
    unsigned high8 = 0;
    for (unsigned i = XED_OPERAND_REG0; i <= XED_OPERAND_REG8; ++i) {
        xed_reg_enum_t reg = xed_decoded_inst_get_reg(&insn, (xed_operand_enum_t)i);
        high8 |= reg == XED_REG_AH || reg == XED_REG_BH || reg == XED_REG_CH || reg == XED_REG_DH;
    }
    uint64_t key = 1 + index + ((uint64_t)(mode == 64) << 16) + ((uint64_t)width_code(osz) << 17)
        + ((uint64_t)width_code(asz) << 19) + ((uint64_t)encoding << 21) + ((uint64_t)len << 23)
        + ((uint64_t)shape << 27) + ((uint64_t)high8 << 29) + ((uint64_t)variant << 30);
    if (!first_key(key)) return;
    ++emitted;
    fprintf(cases, "%u\t%u\t", mode, len);
    for (unsigned i = 0; i < len; ++i) fprintf(cases, "%02x", bytes[i]);
    fprintf(cases, "\t%s\t%s\t%s\t%u\t%u\t%u\t%u\n",
        xed_iclass_enum_t2str(xed_decoded_inst_get_iclass(&insn)),
        xed_iform_enum_t2str(xed_decoded_inst_get_iform_enum(&insn)),
        xed_isa_set_enum_t2str(isa), osz, asz, index,
        xed_inst_get_attribute(template, XED_ATTRIBUTE_RING0));
}

static void enumerate(void) {
    static const unsigned char prefixes[][2] = {{0,0},{0x66,0},{0xf2,0},{0xf3,0},
        {0x66,0xf2},{0x66,0xf3},{0xf0,0},{0x66,0xf0}};
    static const unsigned char rex[] = {0,0x40,0x48,0x4f};
    for (unsigned mode = 32; mode <= 64; mode += 32) for (unsigned address = 0; address < 2; ++address) {
        for (unsigned p = 0; p < sizeof(prefixes)/sizeof(prefixes[0]); ++p)
        for (unsigned r = 0; r < (mode == 64 ? 4u : 1u); ++r)
        for (unsigned map = 0; map < 4; ++map) for (unsigned op = 0; op < 256; ++op)
        for (unsigned mr = 0; mr < 256; ++mr) {
            unsigned char bytes[15] = {0}; unsigned n = 0;
            if (address) bytes[n++] = 0x67;
            if (prefixes[p][0]) bytes[n++] = prefixes[p][0];
            if (prefixes[p][1]) bytes[n++] = prefixes[p][1];
            if (rex[r]) bytes[n++] = rex[r];
            if (map) bytes[n++] = 0x0f;
            if (map >= 2) bytes[n++] = map == 2 ? 0x38 : 0x3a;
            bytes[n++] = op; bytes[n++] = mr;
            if ((mr & 7) == 4 && (mr >> 6) != 3 && !(mode == 32 && address)) bytes[n] = 0x24;
            consider(mode, 0, r, bytes);
        }
        for (unsigned map = 1; map <= 3; ++map) for (unsigned pp = 0; pp < 4; ++pp)
        for (unsigned l = 0; l < 2; ++l) for (unsigned w = 0; w < 2; ++w)
        for (unsigned v = 0; v < 2; ++v) for (unsigned hi = 0; hi < (mode == 64 ? 2u : 1u); ++hi)
        for (unsigned encoding = 1; encoding <= 2; ++encoding) {
            if (encoding == 2 && (map != 1 || w || hi)) continue;
            for (unsigned op = 0; op < 256; ++op) for (unsigned mr = 0; mr < 256; ++mr) {
                unsigned char bytes[15] = {0}; unsigned n = 0;
                if (address) bytes[n++] = 0x67;
                if (encoding == 1) {
                    bytes[n++] = 0xc4; bytes[n++] = (hi ? 0 : 0xe0) | map;
                } else bytes[n++] = 0xc5;
                bytes[n++] = (encoding == 2 ? 0x80 : 0) | (w << 7) | (v ? 0x70 : 0x78) | (l << 2) | pp;
                bytes[n++] = op; bytes[n++] = mr;
                if ((mr & 7) == 4 && (mr >> 6) != 3 && !(mode == 32 && address)) bytes[n] = 0x24;
                consider(mode, encoding, hi | (l << 1) | (w << 2) | (v << 3), bytes);
            }
        }
    }
}

int main(int argc, char **argv) {
    xed_tables_init();
    if (argc == 4 && !strcmp(argv[1], "--encodings")) {
        FILE *sets = fopen(argv[2], "r");
        cases = fopen(argv[3], "w");
        if (!sets || !cases) return 2;
        char line[128];
        while (fgets(line, sizeof(line), sets)) {
            line[strcspn(line, "\r\n")] = 0;
            xed_isa_set_enum_t isa = str2xed_isa_set_enum_t(line);
            if (isa == XED_ISA_SET_INVALID) { fprintf(stderr, "unknown ISA set: %s\n", line); return 2; }
            selected[isa] = 1;
        }
        fclose(sets);
        // These feature controls select PAUSE/LZCNT/TZCNT and other encodings
        // sharing opcodes with older instructions, instead of XED's defaults.
        xed_get_chip_features(&profile, XED_CHIP_ALL);
        for (unsigned isa=1; isa<XED_ISA_SET_LAST; ++isa)
            xed_modify_chip_features(&profile, (xed_isa_set_enum_t)isa, selected[isa]);
        enumerate();
        fclose(cases);
        fprintf(stderr, "XED: %lu encoding probes, %lu representative forms\n", candidates, emitted);
        return 0;
    }
    for (unsigned i = 0; i < XED_MAX_INST_TABLE_NODES; ++i) {
        const xed_inst_t *insn = xed_inst_table_base() + i;
        if (xed_inst_iform_enum(insn) == XED_IFORM_INVALID) continue;
        printf("%u\t%s\t%s\t%s\t%s\t%s\t%u\t", i,
            xed_iclass_enum_t2str(xed_inst_iclass(insn)),
            xed_iform_enum_t2str(xed_inst_iform_enum(insn)),
            xed_isa_set_enum_t2str(xed_inst_isa_set(insn)),
            xed_extension_enum_t2str(xed_inst_extension(insn)),
            xed_category_enum_t2str(xed_inst_category(insn)),
            xed_inst_get_attribute(insn, XED_ATTRIBUTE_RING0));
        for (unsigned j = 0; j < xed_inst_noperands(insn); ++j) {
            const xed_operand_t *op = xed_inst_operand(insn, j);
            if (j) putchar(';');
            printf("%s,%s,%s,%s,%s,%u,%u,%u,%s,%s",
                xed_operand_enum_t2str(xed_operand_name(op)),
                xed_operand_type_enum_t2str(xed_operand_type(op)),
                xed_operand_visibility_enum_t2str(xed_operand_operand_visibility(op)),
                xed_operand_action_enum_t2str(xed_operand_rw(op)),
                xed_operand_width_enum_t2str(xed_operand_width(op)),
                xed_operand_width_bits(op, 1), xed_operand_width_bits(op, 2), xed_operand_width_bits(op, 3),
                xed_nonterminal_enum_t2str(xed_operand_nonterminal_name(op)),
                xed_reg_enum_t2str(xed_operand_type(op) == XED_OPERAND_TYPE_REG ? xed_operand_reg(op) : XED_REG_INVALID));
        }
        putchar('\t');
        for (unsigned j = 0; j < xed_attribute_max(); ++j) {
            xed_attribute_enum_t attr = xed_attribute(j);
            if (xed_inst_get_attribute(insn, attr)) printf("%s,", xed_attribute_enum_t2str(attr));
        }
        putchar('\n');
    }
    return 0;
}

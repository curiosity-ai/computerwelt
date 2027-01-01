#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
"""Generate independent 160-digit decimal bounds for x87 reduced arguments.

Each non-exact result is bracketed by adjacent binary80 values. Checking both
bounds permits the SDM's <1 ulp approximation error at round-to-nearest without
requiring different physical processors to produce identical final bits.
"""
from decimal import Decimal, localcontext, ROUND_HALF_EVEN
from pathlib import Path
import sys

D = Decimal
PI = D('3.1415926535897932384626433832795028841971693993751058209749445923078164062862089986280348253421170679821480865132823066470938446095505822317253594081284811174502841027019385')


def series_sin(x):
    term = total = x
    for n in range(1, 180):
        term *= -x*x/D((2*n)*(2*n+1))
        new = total+term
        if new == total:
            break
        total = new
    return total


def series_cos(x):
    term = total = D(1)
    for n in range(1, 180):
        term *= -x*x/D((2*n-1)*(2*n))
        new = total+term
        if new == total:
            break
        total = new
    return total


def series_atan(x):
    if x < 0:
        return -series_atan(-x)
    if x > 1:
        return PI/2-series_atan(1/x)
    if x > D('0.4'):
        return PI/4+series_atan((x-1)/(x+1))
    term = total = x
    for n in range(3, 401, 2):
        term *= -x*x
        new = total+term/n
        if new == total:
            break
        total = new
    return total


def trig_model(x):
    internal_pi = D(int('3243f6a8885a308d3',16))*(D(2)**-64)
    z = x*PI/internal_pi if abs(x)>1 else x
    q = (z/(PI/2)).to_integral_value(rounding=ROUND_HALF_EVEN)
    r = z-q*(PI/2)
    sine, cosine = series_sin(r), series_cos(r)
    return ((sine,cosine),(cosine,-sine),(-sine,-cosine),(-cosine,sine))[int(q)%4]


def log1p(x):
    u = x/(2+x)
    term = total = u
    for n in range(3, 401, 2):
        term *= u*u
        new = total+term/n
        if new == total:
            break
        total = new
    return 2*total/D(2).ln()


def expm1(x):
    z = x*D(2).ln()
    term = total = z
    for n in range(2, 401):
        term *= z/n
        new = total+term
        if new == total:
            break
        total = new
    return total


def bounds(value):
    sign = 0x8000 if value < 0 else 0
    value = abs(value)
    if not value:
        return (0, sign), (0, sign)
    power = 0
    while value < 1:
        value *= 2
        power -= 1
    while value >= 2:
        value /= 2
        power += 1
    fraction = value*(D(2)**63)
    sig = int(fraction)
    lo = (sig, (power+16383)|sign)
    high = sig+(fraction != sig)
    hi = (high, (power+16383)|sign) if high < 1 << 64 else (1 << 63, (power+16384)|sign)
    return lo, hi


def neighbor(bits, direction):
    sig, exponent = bits
    sign, exponent = exponent & 0x8000, exponent & 0x7fff
    if not sig:
        return bits
    if direction < 0:
        if sig == 1 << 63:
            return ((1<<64)-1, (exponent-1)|sign)
        return sig-1, exponent|sign
    if sig == (1<<64)-1:
        return 1 << 63, (exponent+1)|sign
    return sig+1, exponent|sign


def literal(value):
    return '{UINT64_C(0x%016x),0x%04x}' % value


with localcontext() as ctx:
    ctx.prec = 160
    vectors = []
    for op in range(9):
        if op in (0, 1, 2, 7, 8):
            inputs = [D(n)/64 for n in range(-32, 33)]
        elif op == 3:
            inputs = [D(n)/64 for n in range(-64, 65)]
        elif op == 4:
            inputs = [D(n)/32 for n in range(1, 65)]
        elif op == 5:
            inputs = [D(n)/256 for n in range(-64, 65)]
        else:
            inputs = [D(n)/16 for n in range(-32, 33)]
        if op in (0, 2, 3, 5, 6, 8):
            inputs += [D(sign)*D(2)**exponent for exponent in (-80, -200, -1000) for sign in (-1, 1)]
        if op in (0, 1, 2, 7, 8):
            inputs += [D(sign)*(D(2)**power) for power in range(0,63,3) for sign in (-1,1)]
            random = 0x123456789abcdef
            for power in range(63):
                random = (random*6364136223846793005+1) & ((1<<64)-1)
                inputs.append(D(random | (1<<63))*(D(2)**(power-63)))
            inputs += [PI/2*(D(2)**power) for power in range(0,62,7)]
        if op in (4, 6):
            inputs += [D(2)**power for power in (-1000,-200,-80,80,200,1000)]
        for x in inputs:
            input_low, input_high = bounds(x)
            def decimal_input(bits):
                sig, exponent = bits
                value = D(sig)*(D(2)**((exponent & 0x7fff)-16383-63))
                return -value if exponent & 0x8000 else value
            encoded = min((input_low,input_high), key=lambda v: abs(decimal_input(v)-x))
            x = decimal_input(encoded)
            sine, cosine = trig_model(x) if op in (0,1,2,7,8) else (D(0),D(0))
            result = (sine if op in (0, 8) else cosine if op in (1, 7)
                      else sine/cosine if op == 2 else expm1(x) if op == 3
                      else x.ln()/D(2).ln() if op == 4 else log1p(x) if op == 5 else series_atan(x))
            low, high = bounds(result)
            if not result:
                mask = 0
            elif low == high:
                mask = 3
            else:
                fraction = abs(result)/(D(2)**((low[1]&0x7fff)-16383-63))-low[0]
                mask = (1 if fraction < D('0.5') else 0)|(2 if fraction > D('0.5') else 0)
            vectors.append((op, encoded, low, high, neighbor(low,-1),neighbor(high,1),mask))
    output = ['// SPDX-License-Identifier: GPL-2.0-or-later', '// Copyright (C) 2026 Jeremy Su',
              '// Generated by test/x64-transcend-vectors.py, Decimal precision = 160.',
              'static const struct {unsigned op;struct f80 input,low,high,lower,upper;unsigned directed;} transcend_vectors[]={']
    output += [' {%u,%s,%s,%s,%s,%s,%u},' % (op,literal(x),literal(lo),literal(hi),literal(lower),literal(upper),mask) for op,x,lo,hi,lower,upper,mask in vectors]
    output += ['};', '']
    Path(sys.argv[1]).write_text('\n'.join(output))
    print('generated %u binary80 bounds' % len(vectors))

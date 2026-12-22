using System.Numerics;

namespace Computerwelt.Emulation.Python.Runtime;

/// <summary>
/// The big-integer operations whose time grows faster than their operands, kept within reach
/// of the run's deadline and cancellation.
/// </summary>
/// <remarks>
/// One <see cref="BigInteger"/> call is one call into the host's code, which nothing can
/// interrupt: a modular power of twenty thousand bits is fifteen seconds, and of four hundred
/// thousand, hours. So a large product and a large modular power are taken in steps with a
/// checkpoint between them, and a division or a greatest common divisor — which have no such
/// steps — is refused past the size where one call takes seconds, as an exponent that is too
/// large already is.
/// </remarks>
internal static class BigMath
{
    /// <summary>Products with a factor smaller than this, in bits, are one host call: about a tenth of a second.</summary>
    private const long DirectProductBits = 1_000_000;

    /// <summary>The largest divisor and quotient one division may have, in bits; past it a division takes seconds.</summary>
    private const long MaxDivisionBits = 8_000_000;

    /// <summary>The largest operand of a gcd, in bits. The host's algorithm is quadratic: a second or two here.</summary>
    private const long MaxGcdBits = 1_500_000;

    /// <summary>The modular power, in word products, that is done in one host call: about a tenth of a second.</summary>
    private const double DirectPowerCost = 5e7;

    /// <summary><c>x * y</c>, checking the clock between the parts of a large one.</summary>
    public static BigInteger Multiply(BigInteger x, BigInteger y)
    {
        var smaller = Math.Min(x.GetBitLength(), y.GetBitLength());

        if (smaller < DirectProductBits)
        {
            return x * y;
        }

        VirtualMachine.Running?.CheckClock();

        if (x.Sign < 0 || y.Sign < 0)
        {
            var product = Multiply(BigInteger.Abs(x), BigInteger.Abs(y));
            return x.Sign == y.Sign ? product : -product;
        }

        // Karatsuba, as the host itself multiplies, down to the size one call may have.
        var half = (int)(Math.Max(x.GetBitLength(), y.GetBitLength()) / 2);
        var mask = (BigInteger.One << half) - 1;
        var (xHigh, xLow, yHigh, yLow) = (x >> half, x & mask, y >> half, y & mask);
        var high = Multiply(xHigh, yHigh);
        var low = Multiply(xLow, yLow);
        var middle = Multiply(xHigh + xLow, yHigh + yLow) - high - low;

        return (((high << half) + middle) << half) + low;
    }

    /// <summary><see cref="BigInteger.DivRem(BigInteger, BigInteger, out BigInteger)"/>, refused when it would take too long.</summary>
    public static BigInteger DivRem(BigInteger dividend, BigInteger divisor, out BigInteger remainder)
    {
        CheckDivision(dividend, divisor);
        return BigInteger.DivRem(dividend, divisor, out remainder);
    }

    /// <summary><see cref="BigInteger.Remainder"/>, refused when it would take too long.</summary>
    public static BigInteger Remainder(BigInteger dividend, BigInteger divisor)
    {
        CheckDivision(dividend, divisor);
        return BigInteger.Remainder(dividend, divisor);
    }

    private static void CheckDivision(BigInteger dividend, BigInteger divisor)
    {
        var bits = divisor.GetBitLength();

        if (bits > MaxDivisionBits && dividend.GetBitLength() - bits > MaxDivisionBits)
        {
            throw TooLarge("division");
        }
    }

    /// <summary><see cref="BigInteger.GreatestCommonDivisor"/>, refused when it would take too long.</summary>
    public static BigInteger Gcd(BigInteger x, BigInteger y)
    {
        var (large, small) = x.GetBitLength() >= y.GetBitLength() ? (x, y) : (y, x);

        if (small.IsZero || small.GetBitLength() <= 64)
        {
            return BigInteger.GreatestCommonDivisor(large, small);
        }

        VirtualMachine.Running?.CheckClock();

        // One step of Euclid's first: what is left is as small as the smaller of the two.
        if (large.GetBitLength() > small.GetBitLength() + 64)
        {
            large = Remainder(large, small);
        }

        return Math.Min(large.GetBitLength(), small.GetBitLength()) > MaxGcdBits
            ? throw TooLarge("gcd")
            : BigInteger.GreatestCommonDivisor(large, small);
    }

    /// <summary>
    /// <c>pow(value, exponent, modulus)</c> for an exponent that is not negative, with the
    /// sign <see cref="BigInteger.ModPow"/> gives it.
    /// </summary>
    public static BigInteger ModPow(BigInteger value, BigInteger exponent, BigInteger modulus)
    {
        var words = (modulus.GetBitLength() / 32) + 1;
        var bits = exponent.GetBitLength();

        if (bits * (((double)words * words) + 20) <= DirectPowerCost)
        {
            return BigInteger.ModPow(value, exponent, modulus);
        }

        var machine = VirtualMachine.Running;
        var magnitude = BigInteger.Abs(modulus);
        var reduced = Remainder(value, magnitude);
        var powers = new BigInteger[16];
        powers[0] = Remainder(BigInteger.One, magnitude);

        for (var i = 1; i < powers.Length; i++)
        {
            machine?.CheckClock();
            powers[i] = Remainder(Multiply(powers[i - 1], reduced), magnitude);
        }

        // Four bits of the exponent at a time, the highest first.
        var digits = exponent.ToByteArray(isUnsigned: true, isBigEndian: true);
        var result = powers[0];

        foreach (var digit in digits)
        {
            Step(digit >> 4);
            Step(digit & 15);
        }

        return result;

        void Step(int digit)
        {
            for (var i = 0; i < 4; i++)
            {
                machine?.CheckClock();
                result = Remainder(Multiply(result, result), magnitude);
            }

            if (digit != 0)
            {
                result = Remainder(Multiply(result, powers[digit]), magnitude);
            }
        }
    }

    private static PyRaise TooLarge(string operation) =>
        new(new PyException(PyExceptionType.OverflowError, $"integers too large for {operation}"));
}

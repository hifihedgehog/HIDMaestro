using System;
using System.Runtime.CompilerServices;


namespace HIDMaestro.Internal;

/// <summary>The one arithmetic by which the SDK turns a normalized value
/// into a wire value: the descriptor path, the report codec, the XUSB slice
/// and the Switch packers all call it.
///
/// <para>A value v in [0, 1], 0 at the left and the top as the SDK runs its
/// axes, goes on the wire as <c>min + RoundHalfEven(v' x (max - min))</c>
/// computed in double, where v' is v clamped to [0, 1], or 1 minus that for
/// a field whose wire grows the other way. A float carries 24 significant
/// bits, so the product is exact in double for any span below 2^29 and the
/// only rounding is the last one. Every raw value a consumer reads from a
/// device and normalizes back, by double division, float division or a
/// float reciprocal, then returns as that value. Truncation, which the
/// descriptor path used, sends a float that lands a hair under its raw
/// value one count low.</para>
///
/// <para>A NaN input has no place in [0, 1]. It writes the field's rest
/// value, the value the field takes when the program leaves it unwritten:
/// 0.5 on a stick or a centered axis, 0 on a trigger, before any inversion.
/// A NaN in <see cref="HMGamepadState.Axes"/> takes the same rest where the
/// SDK reads it (<see cref="Normalized"/>), so one stick never has two
/// answers.</para></summary>
internal static class WireArith
{
    /// <summary>The wire value of <paramref name="v"/> on a field running
    /// from <paramref name="min"/> at 0 to <paramref name="max"/> at 1, or
    /// the other way when <paramref name="invert"/>. A NaN takes
    /// <paramref name="rest"/>, the field's unwritten value: 0.5 for a stick
    /// or a centered axis, 0 for a trigger.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Linear(double v, int min, int max, bool invert, double rest)
    {
        if (double.IsNaN(v)) v = rest;
        // Min and Max rather than Clamp: the same value for an input that
        // is not NaN, in two instructions and no branch.
        double c = Math.Max(0.0, Math.Min(v, 1.0));
        if (invert) c = 1.0 - c;
        // The span is below 2^32, so the product is under 2^51 and the
        // bias rounds it. The sum wraps back into the field's range.
        return unchecked(min + (int)BitConverter.DoubleToInt64Bits(c * ((long)max - min) + RoundingBias));
    }

    /// <summary><see cref="Linear"/> from 0 for an input the caller has
    /// already clamped to [0, 1], never NaN: <c>RoundHalfEven(c x span)</c>.
    /// The XUSB slice's six conversions take it on values ResolveSimpleSlots
    /// gives, and the descriptor path on values GetAxisValue gives, each a
    /// NaN already replaced by its rest (<see cref="Normalized"/>), so a
    /// frame pays no second clamp and no NaN test. A span of 2^31 or more
    /// returns the low 32 bits, which the descriptor path's min + Unit wraps
    /// back into the field's range.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Unit(double c, double span) =>
        (int)BitConverter.DoubleToInt64Bits(c * span + RoundingBias);

    /// <summary>The wire value of <paramref name="v"/> on a field whose
    /// hosts read <paramref name="center"/> as the stick at rest, with the
    /// field's two slopes from <see cref="Slopes"/>. With t = v' - 0.5 the
    /// value is <c>center + RoundHalfEven(t x sL + max(t, 0) x (sH - sL))</c>,
    /// rounded once as a distance from the center, so 0.5 gives the center
    /// and so does a tie beside it. A NaN rests at the center.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Centered(double v, int min, int center, int max, double slopeLow, double slopeStep, bool invert)
    {
        if (double.IsNaN(v)) return center;
        double c = Math.Max(0.0, Math.Min(v, 1.0));
        if (invert) c = 1.0 - c;
        double t = c - 0.5;
        return center + (int)Math.Round(t * slopeLow + Math.Max(t, 0.0) * slopeStep);
    }

    /// <summary><see cref="Centered"/> for an input the caller has already
    /// clamped to [0, 1] and that is not NaN, uninverted.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CenteredUnit(double c, int center, double slopeLow, double slopeStep)
    {
        double t = c - 0.5;
        return center + (int)BitConverter.DoubleToInt64Bits(t * slopeLow + Math.Max(t, 0.0) * slopeStep + RoundingBias);
    }

    /// <summary>1.5 x 2^52. Added to a double y with |y| below 2^51, the
    /// sum lies where doubles are one apart, so the addition itself rounds
    /// y to the nearest integer, ties to even, by IEEE 754's default
    /// rounding, and the low 32 bits of the sum are that integer in two's
    /// complement. Math.Round and a conversion give the same integer, at
    /// the cost of the saturating conversion.</summary>
    private const double RoundingBias = 6755399441055744.0;

    /// <summary>The two slopes of a centered field, computed once when its
    /// profile compiles: sL = 2 (c - min) below the center c, and the step
    /// sH - sL with sH = 2 (max - c) above it.</summary>
    public static (double SlopeLow, double SlopeStep) Slopes(int min, int center, int max)
    {
        double low = 2.0 * ((long)center - min);
        double high = 2.0 * ((long)max - center);
        return (low, high - low);
    }

    /// <summary>The wire value of one field that both triggers move, as
    /// Windows' Xbox 360 driver (xusb22) fills it: the middle of the field's
    /// range plus <paramref name="steps"/> steps of 1/512 of it.
    /// <paramref name="steps"/> is the difference of the two XInput
    /// triggers, -255 to 255. A 16-bit field rests at 32768 and ends at
    /// 65408 and 128, the values measured on Windows 11 26H1.</summary>
    public static int Shared(int steps, int min, int max)
    {
        double size = (long)max - min + 1;
        return unchecked(min + (int)(long)Math.Clamp(Math.Round((256 + steps) * size / 512.0), 0.0, size - 1.0));
    }

    /// <summary>A calibrated value, g or degrees per second, as signed
    /// 16-bit counts: <c>RoundHalfEven(v x numerator / denominator)</c> in
    /// double, clamped to the int16 range. A ratio such as 13371/936 is one
    /// exact product and one correctly rounded division.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static short Scaled(float v, double numerator, double denominator)
    {
        if (float.IsNaN(v)) return 0;
        return Counts((double)v * numerator / denominator);
    }

    /// <summary>A product as int16 counts: RoundHalfEven, clamped to the
    /// int16 range. The value is clamped first and rounded by
    /// <see cref="RoundingBias"/> after, which gives the same count: the
    /// bounds are whole, so a value inside them rounds as it would unclamped,
    /// and one past a bound rounds to it or past it, where the clamp takes
    /// it back. The generated kernels write the same (Emitter, GpScaledOp).
    /// Not for NaN, which the callers take to 0 first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short Counts(double x) =>
        (short)(int)BitConverter.DoubleToInt64Bits(Math.Min(Math.Max(x, -32768.0), 32767.0) + RoundingBias);

    /// <summary><see cref="Scaled"/> for a ratio whose denominator is a power
    /// of two, 1 among them, as <paramref name="multiplier"/>, numerator over
    /// denominator, computed once when the profile compiles. Dividing by a
    /// power of two only moves the exponent, so v x multiplier is the
    /// correctly rounded v x numerator / denominator itself, and the value
    /// is the one <see cref="Scaled"/> gives, without its division.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static short ScaledBy(float v, double multiplier)
    {
        if (float.IsNaN(v)) return 0;
        return Counts((double)v * multiplier);
    }

    /// <summary>The multiplier <see cref="ScaledBy"/> takes for
    /// <paramref name="numerator"/> / <paramref name="denominator"/>, or 0
    /// when the denominator is not a positive power of two and the value
    /// needs the division.</summary>
    public static double ExactMultiplier(double numerator, double denominator)
    {
        if (!(denominator > 0) || !double.IsFinite(denominator) || !double.IsFinite(numerator)) return 0;
        long bits = BitConverter.DoubleToInt64Bits(denominator);
        bool powerOfTwo = (bits & 0xFFFFFFFFFFFFFL) == 0 && ((bits >> 52) & 0x7FF) is > 0 and < 0x7FF;
        if (!powerOfTwo) return 0;
        double m = numerator / denominator;
        // A quotient that underflows or overflows is not the exact scaling
        // the rule rests on.
        return double.IsNormal(m) ? m : 0;
    }

    /// <summary>The least float c with <c>Linear(c, 0, max, false, 0)</c> at
    /// least <paramref name="at"/>, for 1 &lt;= at &lt;= max. Linear only
    /// grows with c, and a nonnegative float's bits order as its value, so a
    /// search over the bits from 0 to 1.0 finds it, and for every input v,
    /// <c>v &gt;= c</c> is exactly <c>Linear(v, 0, max, false, 0) &gt;= at</c>:
    /// past 1 both hold, below 0 and for NaN neither does. Computed once,
    /// when a profile compiles.</summary>
    public static float LeastAtLeast(int max, int at)
    {
        uint lo = 0, hi = BitConverter.SingleToUInt32Bits(1f);
        while (lo < hi)
        {
            uint mid = lo + (hi - lo) / 2;
            if (Linear(BitConverter.UInt32BitsToSingle(mid), 0, max, false, 0) >= at) hi = mid;
            else lo = mid + 1;
        }
        return BitConverter.UInt32BitsToSingle(lo);
    }

    /// <summary>A value a program wrote into HMGamepadState.Axes, clamped to
    /// [0, 1], or <paramref name="rest"/>, the value of the axis left
    /// unwritten, for NaN.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Normalized(float v, double rest) => float.IsNaN(v) ? rest : Math.Clamp(v, 0f, 1f);
}

using System;

namespace HIDMaestro.Internal.Programs;

/// <summary>A run of bits in the orientation block, the lowest first.</summary>
internal readonly record struct BitRun(int At, int Bits)
{
    public uint Mask => Bits == 32 ? uint.MaxValue : (1u << Bits) - 1;

    /// <summary>Writes the value's low bits over a block whose bits here are
    /// clear.</summary>
    public void Put(Span<byte> block, uint value)
    {
        ulong v = (ulong)(value & Mask) << (At & 7);
        for (int i = At >> 3; v != 0; i++, v >>= 8) block[i] |= (byte)v;
    }
}

/// <summary>A profile's <c>protocol.orientation</c>, compiled: how the device
/// turns its orientation between two reports, and the block of bytes a
/// layout's program copies it from. The orientation is a unit quaternion x,
/// y, z, w. The protocol engine holds the current one and calls this for each
/// report.</summary>
internal sealed class OrientationForm
{
    /// <summary>When the device keeps an orientation, or null for
    /// always.</summary>
    public required Condition? While { get; init; }

    /// <summary>The state block offsets of the rates about x, y and z, each a
    /// signed 16-bit little-endian word.</summary>
    public required int[] RateAt { get; init; }

    /// <summary>Radians a second in one count of each rate, negative for a
    /// rate the profile negates.</summary>
    public required double[] RadiansPerCount { get; init; }

    public required int SamplesPerSecond { get; init; }

    /// <summary>The orientation before the first sample, a unit
    /// quaternion.</summary>
    public required double[] Initial { get; init; }

    /// <summary>The bytes of the block.</summary>
    public required int Size { get; init; }

    public required BitRun Sample { get; init; }
    public required BitRun Step { get; init; }
    public required BitRun Largest { get; init; }
    public required BitRun[] Others { get; init; }

    /// <summary>The samples the sensor has taken when the device sends its
    /// report number <paramref name="reports"/>, one report every
    /// <paramref name="periodUs"/> microseconds. In whole numbers, so the
    /// rate holds over any run.</summary>
    public long SamplesAt(long reports, long periodUs) => reports * SamplesPerSecond * periodUs / 1_000_000;

    /// <summary>Turns <paramref name="q"/> by the state block's rates over
    /// <paramref name="samples"/> samples. The turn is applied from the left,
    /// so the change between two orientations, the later one times the
    /// earlier one's inverse, is the turn about the device's own axes.</summary>
    public void Turn(Span<double> q, ReadOnlySpan<byte> state, long samples)
    {
        double t = (double)samples / SamplesPerSecond;
        double rx = Radians(state, 0) * t, ry = Radians(state, 1) * t, rz = Radians(state, 2) * t;
        double angle = Math.Sqrt(rx * rx + ry * ry + rz * rz);
        if (angle == 0) return;
        var (sin, cos) = Math.SinCos(angle / 2);
        double k = sin / angle, dx = rx * k, dy = ry * k, dz = rz * k;
        double qx = q[0], qy = q[1], qz = q[2], qw = q[3];
        double x = cos * qx + dx * qw + dy * qz - dz * qy;
        double y = cos * qy - dx * qz + dy * qw + dz * qx;
        double z = cos * qz + dx * qy - dy * qx + dz * qw;
        double w = cos * qw - dx * qx - dy * qy - dz * qz;
        // Back to unit length on every step, so rounding never adds up.
        double unit = 1 / Math.Sqrt(x * x + y * y + z * z + w * w);
        q[0] = x * unit;
        q[1] = y * unit;
        q[2] = z * unit;
        q[3] = w * unit;
    }

    double Radians(ReadOnlySpan<byte> state, int axis) =>
        (short)(state[RateAt[axis]] | state[RateAt[axis] + 1] << 8) * RadiansPerCount[axis];

    /// <summary>Writes the block: the newest sample's number, the samples
    /// since the last report, and the orientation as the index of its largest
    /// component and the three that follow it in the order x, y, z, w, each
    /// divided by the largest. A quotient of -1 is all zeros and 1 all
    /// ones.</summary>
    public void Write(ReadOnlySpan<double> q, long newest, long samples, Span<byte> block)
    {
        block.Clear();
        int largest = 0;
        for (int i = 1; i < 4; i++)
            if (Math.Abs(q[i]) > Math.Abs(q[largest])) largest = i;
        Sample.Put(block, unchecked((uint)newest));
        Step.Put(block, unchecked((uint)samples));
        Largest.Put(block, (uint)largest);
        for (int i = 0; i < 3; i++)
        {
            double full = Others[i].Mask;
            double v = (q[(largest + 1 + i) & 3] / q[largest] + 1) * 0.5 * full;
            Others[i].Put(block, (uint)Math.Clamp(Math.Floor(v + 0.5), 0, full));
        }
    }
}

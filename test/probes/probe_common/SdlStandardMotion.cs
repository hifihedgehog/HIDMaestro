// Report 0x09's motion block, read as SDL reads it.
//
// SDL through November 2026 put a Switch 2 controller on report 0x05, which
// carries the accelerometer and the gyro as counts. Since commit c6153337 of
// 2026-11-17 it selects each controller's own report, 0x09 for the Pro
// Controller 2, and works the gyro out of the orientation that report holds.
// Steam's client of December 2026 selects the same report. This copy of SDL's
// arithmetic lets a test read the block without an SDL build that has it.

using System;

/// <summary>Report 0x09's motion block as SDL reads it since November 2026:
/// the motion part of SDL_hidapi_switch2.c's report handler at commit
/// c6153337, in the same single precision and in the same order.</summary>
internal sealed class SdlStandardMotion
{
    static readonly int[][] Swiz = { new[] { 1, 2, 3, 0 }, new[] { 2, 3, 0, 1 }, new[] { 3, 0, 1, 2 }, new[] { 0, 1, 2, 3 } };
    readonly float[] _last = new float[4];
    uint _ticks;
    public readonly float[] Gyro = new float[3], Accel = new float[3];
    public int Sample, Delta, Largest;
    public long TimestampNs;

    /// <summary>False when the report carries no motion block.</summary>
    public bool Read(ReadOnlySpan<byte> data)
    {
        if (data[15] != 30) return false;
        var m = data.Slice(16, 30);
        Sample = m[0] | (m[1] & 0xF) << 8;
        Delta = m[1] >> 4 | m[2] << 4;
        if (Sample < (_ticks & 0xFFF)) { _ticks &= ~0xFFFu; _ticks += (uint)Sample + 0x1000; }
        else { _ticks &= ~0xFFFu; _ticks |= (uint)Sample; }
        const float scale = (float)(9.80665f * 8.0 / int.MaxValue);
        Accel[0] = BitConverter.ToInt32(m[0x10..]) * scale;
        Accel[1] = BitConverter.ToInt32(m[0x18..]) * scale;
        Accel[2] = BitConverter.ToInt32(m[0x14..]) * -scale;
        Largest = m[4] & 3;
        var q = new float[4];
        q[Swiz[Largest][0]] = 0x1FFFFFF;
        q[Swiz[Largest][1]] = m[5] >> 1 | m[6] << 7 | m[7] << 15 | (m[8] & 0x3) << 23;
        q[Swiz[Largest][2]] = m[9] | m[10] << 8 | m[11] << 16 | (m[12] & 0x1) << 24;
        q[Swiz[Largest][3]] = m[12] >> 7 | m[13] << 1 | m[14] << 9 | m[15] << 17;
        for (int i = 0; i < 4; i++) q[i] = q[i] / 0x1FFFFFF * 2 - 1;
        if (q[0] < 0) for (int i = 0; i < 4; i++) q[i] = -q[i];
        float norm = MathF.Sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
        for (int i = 0; i < 4; i++) q[i] /= norm;
        var l = _last;
        float d0 = q[0] * l[0] + q[1] * l[1] + q[2] * l[2] + q[3] * l[3];
        float d1 = q[1] * l[0] - q[0] * l[1] - q[2] * l[3] + q[3] * l[2];
        float d2 = -q[0] * l[2] + q[1] * l[3] + q[2] * l[0] - q[3] * l[1];
        float d3 = -q[0] * l[3] - q[1] * l[2] + q[2] * l[1] + q[3] * l[0];
        Gyro[0] = MathF.Atan2(2 * (d0 * d3 + d1 * d2), 1 - 2 * (d2 * d2 + d3 * d3)) * (800 / Delta);
        Gyro[1] = -MathF.Atan2(2 * (d0 * d1 + d2 * d3), 1 - 2 * (d1 * d1 + d2 * d2)) * (800 / Delta);
        Gyro[2] = MathF.Asin(2 * (d0 * d2 - d1 * d3)) * (800 / Delta);
        q.CopyTo(_last, 0);
        TimestampNs = _ticks * 1250000L;
        return true;
    }
}

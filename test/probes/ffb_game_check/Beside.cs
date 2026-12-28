// The published state for two other kinds of program: one that reads the
// controller's reports itself while input frames go by, and one that plays
// forces with Windows.Gaming.Input.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HIDMaestro;
using Microsoft.Win32.SafeHandles;
using Windows.Gaming.Input;
using Windows.Gaming.Input.ForceFeedback;

internal static class Beside
{
    const PidStateFlags Ready = PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower, Plays = Ready | PidStateFlags.EffectPlaying;

    /// <summary>Forty effects start and end while frames go out without a
    /// pause. The reader gets each state and the frames after it, and in the
    /// end the last frame.</summary>
    internal static void Frames(HMController pad, ushort vid, ushort pid, string label, Action<string, bool, string> check)
    {
        int length = pad.Profile.InputReportSize;
        using var reader = new Reader($"vid_{vid:x4}&pid_{pid:x4}", length);
        bool stop = false;
        ushort sent = 0;
        // Windows keeps 512 reports for the reader, so no more than 200
        // frames go out ahead of the one it saw last. The first control is
        // the stick, whose X carries the count.
        var sender = new Thread(() =>
        {
            var frame = new byte[length - 1];
            while (!Volatile.Read(ref stop))
            {
                if ((ushort)(sent - reader.Frame) >= 200) { Thread.Yield(); continue; }
                sent++;
                frame[0] = (byte)sent;
                frame[1] = (byte)(sent >> 8);
                pad.SubmitRawReport(frame);
            }
        }) { IsBackground = true, Name = "input frames" };
        sender.Start();
        string missing = "";
        try
        {
            for (int n = 1; n <= 40 && missing.Length == 0; n++)
                foreach (var flags in new[] { Plays, Ready })
                {
                    pad.PublishPidState((byte)n, flags);
                    if (!reader.Wait(() => reader.State(n) == (int)flags)) { missing = $"effect {n}, {flags}: the reader has {reader.State(n):X2}"; break; }
                    ushort at = reader.Frame;
                    if (!reader.Wait(() => reader.Frame != at)) { missing = $"no frame came after the state of effect {n}"; break; }
                }
        }
        finally { Volatile.Write(ref stop, true); sender.Join(); }
        if (missing.Length == 0 && !reader.Wait(() => reader.Frame == sent)) missing = $"the last frame is {sent}, the reader has {reader.Frame}";
        check($"{label}: a program that reads the controller gets the start and the end of 40 effects among the input frames, and the last frame",
            missing.Length == 0 && reader.Others == 0, missing.Length > 0 ? missing : $"{reader.Frames} frames, {reader.States} states, {reader.Others} other reports");
    }

    /// <summary>Windows.Gaming.Input in this process. It opens every
    /// controller it lists and resets those with force feedback, so it comes
    /// after the DirectInput games.</summary>
    internal static void Wgi(HMController pad, ushort vid, ushort pid, string label, Func<Func<bool>, bool> until, Action<string, bool, string> check)
    {
        RawGameController.RawGameControllerAdded += (_, _) => { };
        RawGameController? raw = null;
        until(() => (raw = RawGameController.RawGameControllers.FirstOrDefault(r => r.HardwareVendorId == vid && r.HardwareProductId == pid)) != null);
        var motors = raw?.ForceFeedbackMotors;
        check($"{label}: Windows.Gaming.Input lists the controller with one motor", motors?.Count == 1, raw == null ? "it is not listed" : $"{motors!.Count} motors");
        if (motors?.Count != 1) return;
        var motor = motors[0];

        var force = new ConstantForceEffect();
        force.SetParameters(new Vector3(0.5f, 0, 0), TimeSpan.FromMilliseconds(300));
        string loaded = Load(motor, force);
        byte number = pad.GetCurrentPidBlockLoad().EffectBlockIndex;
        force.Start();
        var started = force.State;
        pad.PublishPidState(number, Plays);
        pad.PublishPidState(number, Ready);
        bool ended = until(() => force.State == ForceFeedbackEffectState.Stopped);
        check($"{label}: a Windows.Gaming.Input effect runs until the program says it has ended",
            loaded == "Succeeded" && number == 1 && started == ForceFeedbackEffectState.Running && ended, $"loaded {loaded} as number {number}, {started}, then {force.State}");

        var held = new List<ConstantForceEffect> { force };
        string last;
        while (true)
        {
            var next = new ConstantForceEffect();
            next.SetParameters(new Vector3(0.1f, 0, 0), TimeSpan.FromSeconds(1));
            last = Load(motor, next);
            if (last != "Succeeded" || held.Count > 60) break;
            held.Add(next);
        }
        var load = pad.GetCurrentPidBlockLoad();
        check($"{label}: a Windows.Gaming.Input program holds 40 effects, and the 41st does not load",
            held.Count == 40 && load.EffectBlockIndex == 41 && load.LoadStatus == PidLoadStatus.Full, $"{held.Count} held, then {last}, Block Load {load.EffectBlockIndex} {load.LoadStatus}");
        foreach (var e in held) motor.TryUnloadEffectAsync(e).AsTask().Wait();
    }

    static string Load(ForceFeedbackMotor motor, IForceFeedbackEffect effect)
    {
        try { return motor.LoadEffectAsync(effect).AsTask().GetAwaiter().GetResult().ToString(); }
        catch (COMException e) { return $"refused with 0x{e.HResult:X8}"; }
    }

    /// <summary>A program that opens the controller and reads its input
    /// reports.</summary>
    sealed class Reader : IDisposable
    {
        const int WaitMs = 60_000;

        readonly object _gate = new();
        readonly Dictionary<int, int> _states = new();
        readonly FileStream _stream;
        readonly Task _loop;
        int _frame;
        public int Frames, States, Others;

        public Reader(string ids, int length)
        {
            HidD_GetHidGuid(out Guid hid);
            CM_Get_Device_Interface_List_SizeW(out uint size, ref hid, null, 0);
            var list = new char[size];
            CM_Get_Device_Interface_ListW(ref hid, null, list, size, 0);
            string path = new string(list).Split('\0').FirstOrDefault(p => p.Contains(ids, StringComparison.OrdinalIgnoreCase)) ?? throw new IOException($"no HID device with {ids}");
            var handle = CreateFileW(path, 0x80000000 /* GENERIC_READ */, 3, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0x40000000 /* FILE_FLAG_OVERLAPPED */, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException($"{path} does not open, Windows error {Marshal.GetLastPInvokeError()}");
            if (!HidD_SetNumInputBuffers(handle, 512)) throw new IOException($"512 input buffers refused, Windows error {Marshal.GetLastPInvokeError()}");
            _stream = new FileStream(handle, FileAccess.Read, 0, isAsync: true);
            _loop = Task.Run(async () =>
            {
                // One report a read: a longer buffer can get two.
                var report = new byte[length];
                try
                {
                    while (await _stream.ReadAsync(report) > 0)
                        lock (_gate)
                        {
                            if (report[0] == 0x01) { Volatile.Write(ref _frame, report[1] | report[2] << 8); Frames++; }
                            else if (report[0] == 0x14) { _states[report[1]] = report[2]; States++; }
                            else Others++;
                            Monitor.PulseAll(_gate);
                        }
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            });
        }

        /// <summary>The count in the last frame read.</summary>
        public ushort Frame => (ushort)Volatile.Read(ref _frame);

        /// <summary>An effect's last state, -1 before the first.</summary>
        public int State(int number) { lock (_gate) return _states.GetValueOrDefault(number, -1); }

        /// <summary>A liveness limit, which only a report that never comes
        /// reaches.</summary>
        public bool Wait(Func<bool> there)
        {
            long end = Environment.TickCount64 + WaitMs;
            lock (_gate)
            {
                while (!there())
                {
                    if (Environment.TickCount64 >= end) return false;
                    Monitor.Wait(_gate, 100);
                }
                return true;
            }
        }

        public void Dispose()
        {
            _stream.Dispose();
            _loop.Wait();
        }

        [DllImport("hid.dll")]
        static extern void HidD_GetHidGuid(out Guid guid);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        static extern bool HidD_SetNumInputBuffers(SafeFileHandle device, int count);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_List_SizeW(out uint size, ref Guid of, string? device, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_ListW(ref Guid of, string? device, [Out] char[] list, uint size, uint flags);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    }
}

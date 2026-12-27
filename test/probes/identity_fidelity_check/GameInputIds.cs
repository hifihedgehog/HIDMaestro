// What GameInput lists for an Xbox pad on a cable: one entry, under the
// pad's own IDs. Windows gives the HID device of every such pad 045E:02FF,
// and its driver answers with those IDs as an XUSB device. GameInput does
// not take them for the pad's. It reads the name of the node above that
// Windows' USB driver for these pads is on, or, with none, of the node
// xinputhid is on, at the first "VID" in it, as VID_xxxx&PID_yyyy or
// VID&xxxx_PID&yyyy, and lists a pad whose name has neither form as
// 0000:0000 (read in GameInputRedist.dll and on the development laptop on
// 2026-12-27). 2.4.3 and before gave no such name on the UMDF2 driver.
//
// GameInput needs no window for this. A Windows without it is left out with
// a note.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;

internal static class GameInputIds
{
    // GameInput.h of the Windows SDK: GameInputKindController and
    // GameInputKindGamepad, GameInputDeviceConnected,
    // GameInputBlockingEnumeration.
    const uint Kinds = 0x0000000E | 0x00040000, Connected = 1, Blocking = 2;

    [DllImport("GameInput.dll")] static extern int GameInputCreate(out IntPtr gameInput);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void DeviceCallback(ulong token, IntPtr context, IntPtr device, ulong timestamp, uint current, uint previous);
    // IGameInput's tenth method and its fourteenth, and IGameInputDevice's fourth.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int RegisterDeviceCallback(IntPtr self, IntPtr device, uint kinds, uint status, uint enumeration, IntPtr context, IntPtr callback, out ulong token);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.U1)]
    delegate bool UnregisterCallback(IntPtr self, ulong token, ulong timeoutMicroseconds);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr GetDeviceInfo(IntPtr self);

    static T Method<T>(IntPtr o, int n) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), n * IntPtr.Size));

    static readonly Dictionary<IntPtr, string> s_listed = new();
    static readonly DeviceCallback s_callback = OnDevice;

    static void OnDevice(ulong token, IntPtr context, IntPtr device, ulong timestamp, uint current, uint previous)
    {
        lock (s_listed)
        {
            if ((current & Connected) == 0) { s_listed.Remove(device); return; }
            if (s_listed.ContainsKey(device)) return;
            // Held to the end of the process, so no later device gets its address.
            Marshal.AddRef(device);
            IntPtr info = Method<GetDeviceInfo>(device, 3)(device);
            s_listed[device] = $"{(ushort)Marshal.ReadInt16(info, 4):X4}:{(ushort)Marshal.ReadInt16(info, 6):X4}";
        }
    }

    static List<string> Since(HashSet<IntPtr> before)
    {
        lock (s_listed) return s_listed.Where(d => !before.Contains(d.Key)).Select(d => d.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    public static void Run(HMContext ctx, HMBackend backend, IEnumerable<HMProfile> profiles, double scale, Action<string, bool, string> check)
    {
        var pads = profiles.Where(p => p.Inner.HidPid != null).ToList();
        if (pads.Count == 0) return;
        int hr;
        IntPtr gameInput = IntPtr.Zero;
        try { hr = GameInputCreate(out gameInput); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { hr = e.HResult; }
        if (hr < 0 || gameInput == IntPtr.Zero)
        {
            Console.WriteLine($"  [note] this machine has no GameInput (0x{hr:X8}), so what it lists for {pads.Count} Xbox pad(s) on a cable is not read");
            return;
        }
        hr = Method<RegisterDeviceCallback>(gameInput, 9)(gameInput, IntPtr.Zero, Kinds, Connected, Blocking, IntPtr.Zero,
                                                          Marshal.GetFunctionPointerForDelegate(s_callback), out ulong token);
        check("GameInput: it lists its devices", hr >= 0, $"0x{hr:X8}");
        if (hr < 0) return;
        try
        {
            // XInput has four slots, and a pad past them has none.
            foreach (var group in pads.Chunk(4))
            {
                HashSet<IntPtr> before;
                lock (s_listed) before = s_listed.Keys.ToHashSet();
                var want = group.Select(p => $"{p.VendorId:X4}:{p.ProductId:X4}").OrderBy(x => x, StringComparer.Ordinal).ToList();
                var made = new List<HMController>();
                var got = new List<string>();
                var sw = Stopwatch.StartNew();
                long readMs = 0;
                try
                {
                    foreach (var p in group) made.Add(ctx.CreateController(p, "fidelity:gameinput:" + p.Id, backend));
                    // The list has to stay right for a second, since a
                    // second entry for a pad can come after the first.
                    sw.Restart();
                    long right = -1;
                    while (sw.ElapsedMilliseconds < 8000 * scale)
                    {
                        got = Since(before);
                        readMs = sw.ElapsedMilliseconds;
                        if (!got.SequenceEqual(want)) right = -1;
                        else if (right < 0) right = readMs;
                        else if (readMs - right >= 1000 * scale) break;
                        Thread.Sleep(20);
                    }
                }
                finally { foreach (var c in made) c.Dispose(); }
                check($"GameInput: lists {string.Join(", ", group.Select(p => p.Id))} once each, under their own IDs", got.SequenceEqual(want),
                      $"read {string.Join(" ", got)}" + (got.SequenceEqual(want) ? $" in {readMs} ms" : $", not {string.Join(" ", want)}"));
                sw.Restart();
                while (Since(before).Count > 0 && sw.ElapsedMilliseconds < 8000 * scale) Thread.Sleep(20);
                if (Since(before) is { Count: > 0 } left) check("GameInput: it drops the pads after their dispose", false, string.Join(" ", left));
            }
        }
        finally { Method<UnregisterCallback>(gameInput, 13)(gameInput, token, 1_000_000); }
    }
}

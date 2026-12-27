// The controllers GameInput lists in this program, each with its family:
// "045E:028E=Xbox360". GameInput needs no window for this.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

internal static class GameInputList
{
    // GameInput.h of the Windows SDK: GameInputKindController and
    // GameInputKindGamepad, GameInputDeviceConnected,
    // GameInputBlockingEnumeration.
    const uint Kinds = 0x0000000E | 0x00040000, Connected = 1, Blocking = 2;
    // The offset of deviceFamily in GameInputDeviceInfo.
    const int FamilyOffset = 96;

    [DllImport("GameInput.dll")] static extern int GameInputCreate(out IntPtr gameInput);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void DeviceCallback(ulong token, IntPtr context, IntPtr device, ulong timestamp, uint current, uint previous);
    // IGameInput's tenth method, and IGameInputDevice's fourth.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int RegisterDeviceCallback(IntPtr self, IntPtr device, uint kinds, uint status, uint enumeration, IntPtr context, IntPtr callback, out ulong token);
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
            string family = Marshal.ReadInt32(info, FamilyOffset) switch { -1 => "Virtual", 0 => "Aggregate", 1 => "XboxOne", 2 => "Xbox360", 3 => "Hid", 4 => "I8042", var f => $"{f}" };
            s_listed[device] = $"{(ushort)Marshal.ReadInt16(info, 4):X4}:{(ushort)Marshal.ReadInt16(info, 6):X4}={family}";
        }
    }

    /// <summary>Has GameInput tell of every controller and gamepad. False on
    /// a machine without GameInput.</summary>
    public static bool Start()
    {
        int hr;
        IntPtr gameInput = IntPtr.Zero;
        try { hr = GameInputCreate(out gameInput); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
        if (hr < 0 || gameInput == IntPtr.Zero) return false;
        return Method<RegisterDeviceCallback>(gameInput, 9)(gameInput, IntPtr.Zero, Kinds, Connected, Blocking, IntPtr.Zero,
                                                            Marshal.GetFunctionPointerForDelegate(s_callback), out _) >= 0;
    }

    /// <summary>What it lists at the moment, in order. A program that has
    /// just started is told of some devices after the call above has
    /// returned.</summary>
    public static List<string> Now()
    {
        lock (s_listed) return s_listed.Values.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }
}

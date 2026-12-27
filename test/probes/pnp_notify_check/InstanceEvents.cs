// What Windows tells of devices and of their interfaces while a check runs
// (CM_Register_Notification), by ID, with the library's own lines beside it.
// "killed" and "once" count with it how often a device came and went.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

internal sealed class InstanceEvents : IDisposable
{
    internal const int Arrived = 0, Left = 1, Enumerated = 7, Started = 8, Removed = 9;

    readonly NotifyCallback _callback;
    readonly IntPtr[] _registrations;
    readonly List<(double Ms, int Action, string Id)> _events = new();
    readonly List<(double Ms, string Line)> _lines = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();

    internal InstanceEvents()
    {
        _callback = OnEvent;
        // Every device instance (type 2, flag 2) and every device interface
        // (type 0, flag 1).
        _registrations = new[] { Register(type: 2, flags: 2), Register(type: 0, flags: 1) };
    }

    IntPtr Register(int type, int flags)
    {
        // CM_NOTIFY_FILTER, 416 bytes: the size, the flags, the type, a
        // reserved word, and no ID and no class.
        var filter = new byte[416];
        BitConverter.GetBytes(filter.Length).CopyTo(filter, 0);
        BitConverter.GetBytes(flags).CopyTo(filter, 4);
        BitConverter.GetBytes(type).CopyTo(filter, 8);
        int cr = CM_Register_Notification(filter, IntPtr.Zero, _callback, out IntPtr notify);
        return cr == 0 ? notify : throw new InvalidOperationException($"CM_Register_Notification answered 0x{cr:X}");
    }

    internal void Clear()
    {
        lock (_events)
        {
            _events.Clear();
            _lines.Clear();
        }
        _clock.Restart();
    }

    /// <summary>Clears the events, and gives the interfaces of the pad with
    /// <paramref name="token"/> and <paramref name="prefix"/> that were there
    /// at that moment, of those that arrived since the clear before.</summary>
    internal HashSet<string> Clear(string token, string prefix)
    {
        lock (_events)
        {
            var there = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in _events.Where(e => IsOf(e.Id, token, prefix)))
                if (e.Action == Arrived) there.Add(e.Id);
                else if (e.Action == Left) there.Remove(e.Id);
            Clear();
            return there;
        }
    }

    internal void Say(string line)
    {
        lock (_events) _lines.Add((_clock.Elapsed.TotalMilliseconds, line));
    }

    /// <summary>The library's lines since the last clear with
    /// <paramref name="part"/> in them.</summary>
    internal List<string> Lines(string part)
    {
        lock (_events) return _lines.Where(l => l.Line.Contains(part, StringComparison.OrdinalIgnoreCase)).Select(l => l.Line.Trim()).ToList();
    }

    /// <summary>Everything since the last clear, for a case that failed: the
    /// library's lines, and the events of the devices and interfaces with
    /// <paramref name="token"/> or <paramref name="prefix"/> in their
    /// names.</summary>
    internal void Print(string token, string prefix)
    {
        lock (_events)
            foreach (var (ms, line) in _events.Where(e => IsOf(e.Id, token, prefix)).Select(e => (e.Ms, $"Windows: {Word(e.Action)} {e.Id}"))
                                              .Concat(_lines).OrderBy(l => l.Item1))
                Console.WriteLine($"    {ms,8:0.0} ms  {line.Trim()}");
    }

    static bool IsOf(string id, string token, string prefix)
        => id.Contains(token, StringComparison.OrdinalIgnoreCase) || id.Contains(prefix, StringComparison.OrdinalIgnoreCase);

    static string Word(int action) => action switch
    {
        Arrived => "interface arrived",
        Left => "interface left",
        Enumerated => "enumerated",
        Started => "started",
        _ => "removed",
    };

    internal int Count(string id, int action)
    {
        lock (_events) return _events.Count(e => e.Action == action && string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The interfaces of the pad with <paramref name="token"/> and
    /// <paramref name="prefix"/> that arrived or left since the last clear,
    /// by name.</summary>
    internal List<string> Interfaces(int action, string token, string prefix)
    {
        lock (_events) return _events.Where(e => e.Action == action && IsOf(e.Id, token, prefix)).Select(e => e.Id).ToList();
    }

    /// <summary>The interfaces of the pad that arrived again since the last
    /// clear: they were <paramref name="there"/> at the clear, or had left
    /// since.</summary>
    internal List<string> CameBack(HashSet<string> there, string token, string prefix)
    {
        var known = new HashSet<string>(there, StringComparer.OrdinalIgnoreCase);
        var back = new List<string>();
        lock (_events)
            foreach (var e in _events.Where(e => IsOf(e.Id, token, prefix)))
                if (e.Action == Left) known.Add(e.Id);
                else if (e.Action == Arrived && known.Contains(e.Id)) back.Add(e.Id);
        return back;
    }

    /// <summary>The device's events since the last clear, in order.</summary>
    internal string Of(string id)
    {
        lock (_events)
        {
            var own = _events.Where(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
            return own.Count == 0 ? "no event" : string.Join(", ", own.Select(e => $"{Word(e.Action)} at {e.Ms:0} ms"));
        }
    }

    int OnEvent(IntPtr notify, IntPtr context, int action, IntPtr eventData, int size)
    {
        // CM_NOTIFY_EVENT_DATA: two words, then a device's ID, or an
        // interface's class GUID and its name.
        if (action is Arrived or Left or Enumerated or Started or Removed)
        {
            string id = Marshal.PtrToStringUni(eventData + (action is Arrived or Left ? 24 : 8)) ?? "";
            lock (_events) _events.Add((_clock.Elapsed.TotalMilliseconds, action, id));
        }
        return 0;
    }

    public void Dispose()
    {
        foreach (var r in _registrations) CM_Unregister_Notification(r);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int NotifyCallback(IntPtr notify, IntPtr context, int action, IntPtr eventData, int size);
    [DllImport("cfgmgr32.dll")] static extern int CM_Register_Notification(byte[] filter, IntPtr context, NotifyCallback callback, out IntPtr notify);
    [DllImport("cfgmgr32.dll")] static extern int CM_Unregister_Notification(IntPtr notify);
}

// A DirectInput program that plays forces on one controller, one command at a
// time: a line on its standard input is one call, a line on its standard
// output is that call's answer, the HRESULT first. FfbGameCheck starts it.
//
// It is written for the C# 5 compiler that is part of Windows, so the project
// builds it as a 32-bit and as a 64-bit program on any PC (FfbGameCheck.csproj).
// It has no window that shows and stops for no message box. A crash inside a
// call ends the program without an answer.
//
//   open <PID><VID>        find the controller, set the format, list the axes
//   effects                the effects DirectInput offers on it
//   autocenter <0|1>, acquire, unacquire, command <flags>
//   state                  GetForceFeedbackState
//   feature <id>           a feature report, read beside DirectInput
//   input <id>             an input report, asked for in the same way
//   make <name> <kind> axes= dir= type= [duration= envelope= ...]
//   set <name> <what+what> [the same]
//   start, stop, status, drop <name>
//   close                  every effect released, then the controller
//   quit
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

internal static class FfbGame
{
    [DllImport("dinput8.dll")]
    static extern int DirectInput8Create(IntPtr instance, uint version, ref Guid iid, out IntPtr di, IntPtr outer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll")]
    static extern uint SetErrorMode(uint mode);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_GetFeature(IntPtr device, byte[] report, int length);
    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_GetInputReport(IntPtr device, byte[] report, int length);
    [DllImport("hid.dll")]
    static extern bool HidD_GetPreparsedData(IntPtr device, out IntPtr data);
    [DllImport("hid.dll")]
    static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")]
    static extern int HidP_GetCaps(IntPtr data, ushort[] caps);
    [DllImport("hid.dll")]
    static extern int HidP_GetScaledUsageValue(int kind, ushort page, ushort collection, ushort usage, out int value, IntPtr data, byte[] report, int length);
    [DllImport("hid.dll")]
    static extern int HidP_GetUsageValue(int kind, ushort page, ushort collection, ushort usage, out uint value, IntPtr data, byte[] report, int length);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint Release(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateDevice(IntPtr self, ref Guid instance, out IntPtr device, IntPtr outer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumCallback(IntPtr item, IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumDevices(IntPtr self, uint kind, EnumCallback callback, IntPtr context, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumItems(IntPtr self, EnumCallback callback, IntPtr context, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetProperty(IntPtr self, IntPtr property, IntPtr header);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Plain(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int OnePointer(IntPtr self, IntPtr p);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Cooperate(IntPtr self, IntPtr window, uint level);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateEffect(IntPtr self, ref Guid kind, IntPtr effect, out IntPtr created, IntPtr outer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int OutNumber(IntPtr self, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int OneNumber(IntPtr self, uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetParameters(IntPtr self, IntPtr effect, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int StartEffect(IntPtr self, uint iterations, uint flags);

    static T Method<T>(IntPtr self, int slot) where T : class
    {
        IntPtr table = Marshal.ReadIntPtr(self);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), typeof(T));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DIEFFECT
    {
        public uint dwSize, dwFlags, dwDuration, dwSamplePeriod, dwGain, dwTriggerButton, dwTriggerRepeatInterval, cAxes;
        public IntPtr rgdwAxes, rglDirection, lpEnvelope;
        public uint cbTypeSpecificParams;
        public IntPtr lpvTypeSpecificParams;
        public uint dwStartDelay;
    }

    sealed class Slot
    {
        public IntPtr Effect;
        public string Kind;
        public DIEFFECT E;
        public IntPtr Block = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(DIEFFECT)));
        public IntPtr Axes = Marshal.AllocHGlobal(32), Dirs = Marshal.AllocHGlobal(32), Type = Marshal.AllocHGlobal(256), Envelope = Marshal.AllocHGlobal(20);
    }

    static readonly Dictionary<string, Slot> s_slots = new Dictionary<string, Slot>();
    static readonly List<EnumCallback> s_keep = new List<EnumCallback>();
    static IntPtr s_di, s_dev;
    static readonly Dictionary<string, uint> s_axis = new Dictionary<string, uint>();   // name -> object id
    static readonly List<string> s_felt = new List<string>();                           // the axes with a motor, as listed

    static Guid Kind(string k)
    {
        string[] names = { "constant", "ramp", "square", "sine", "triangle", "sawup", "sawdown", "spring", "damper", "inertia", "friction", "custom" };
        int i = Array.IndexOf(names, k);
        if (i < 0) throw new Exception("no effect kind " + k);
        return new Guid(0x13541C20 + i, unchecked((short)0x8E33), 0x11D0, 0x9A, 0xD0, 0x00, 0xA0, 0xC9, 0xA0, 0x6E, 0x35);
    }

    static string AxisName(Guid g)
    {
        string s = g.ToString().ToUpperInvariant();
        if (s.EndsWith("-C9F3-11CF-BFC7-444553540000"))
            switch (s.Substring(0, 8))
            {
                case "A36D02E0": return "X";
                case "A36D02E1": return "Y";
                case "A36D02E2": return "Z";
                case "A36D02E3": return "Rz";
                case "A36D02E4": return "Slider";
                case "A36D02F4": return "Rx";
                case "A36D02F5": return "Ry";
                case "A36D02F0": return "Button";
                case "A36D02F2": return "Hat";
            }
        return s;
    }

    static int Open(string product, StringBuilder text)
    {
        var iid = new Guid("BF798031-483A-4DA2-AA99-5D64ED369700");
        int hr;
        if (s_di == IntPtr.Zero)
        {
            hr = DirectInput8Create(GetModuleHandleW(null), 0x0800, ref iid, out s_di, IntPtr.Zero);
            if (hr < 0) return hr;
        }
        string want = product.ToUpperInvariant();
        Guid instance = Guid.Empty;
        string name = null;
        bool force = false;
        // Every attached game controller, then those with force feedback.
        EnumCallback every = delegate (IntPtr p, IntPtr c)
        {
            var g = (Guid)Marshal.PtrToStructure(IntPtr.Add(p, 20), typeof(Guid));
            if (g.ToString("N").ToUpperInvariant().StartsWith(want))
            {
                instance = (Guid)Marshal.PtrToStructure(IntPtr.Add(p, 4), typeof(Guid));
                name = Marshal.PtrToStringUni(IntPtr.Add(p, 560));
                return 0;
            }
            return 1;
        };
        EnumCallback withForce = delegate (IntPtr p, IntPtr c)
        {
            if ((Guid)Marshal.PtrToStructure(IntPtr.Add(p, 4), typeof(Guid)) == instance) { force = true; return 0; }
            return 1;
        };
        for (int i = 0; i < 80 && instance == Guid.Empty; i++)
        {
            hr = Method<EnumDevices>(s_di, 4)(s_di, 4, every, IntPtr.Zero, 1);
            if (hr < 0) return hr;
            if (instance == Guid.Empty) System.Threading.Thread.Sleep(250);
        }
        if (instance == Guid.Empty) { text.Append(" not-found"); return unchecked((int)0x80070002); }
        Method<EnumDevices>(s_di, 4)(s_di, 4, withForce, IntPtr.Zero, 0x101);
        text.Append(" name=\"" + name + "\" force=" + (force ? "yes" : "no"));

        hr = Method<CreateDevice>(s_di, 3)(s_di, ref instance, out s_dev, IntPtr.Zero);
        if (hr < 0) return hr;
        hr = SetFormat();
        if (hr < 0) { text.Append(" format"); return hr; }
        IntPtr window = CreateWindowExW(0, "Static", "FfbGame", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        hr = Method<Cooperate>(s_dev, 13)(s_dev, window, 9);   // background, exclusive
        if (hr < 0) { text.Append(" cooperative-level"); return hr; }
        List(text);
        return 0;
    }

    /// <summary>The axes, in the order Windows lists them, with the ones that
    /// take a force marked.</summary>
    static void List(StringBuilder text)
    {
        s_axis.Clear();
        s_felt.Clear();
        var all = new List<string>();
        EnumCallback one = delegate (IntPtr p, IntPtr c)
        {
            string n = AxisName((Guid)Marshal.PtrToStructure(IntPtr.Add(p, 4), typeof(Guid)));
            uint id = (uint)Marshal.ReadInt32(p, 24), flags = (uint)Marshal.ReadInt32(p, 28);
            bool felt = (flags & 1) != 0;   // DIDOI_FFACTUATOR
            string key = n;
            for (int i = 2; s_axis.ContainsKey(key); i++) key = n + i;
            s_axis[key] = id;
            if (felt) s_felt.Add(key);
            all.Add(key + (felt ? "*" : "") + "#" + ((id >> 8) & 0xFFFF).ToString(CultureInfo.InvariantCulture)
                + (felt ? "/" + ((uint)Marshal.ReadInt32(p, 552)).ToString(CultureInfo.InvariantCulture) : ""));
            return 1;
        };
        Method<EnumItems>(s_dev, 4)(s_dev, one, IntPtr.Zero, 3);
        text.Append(" axes=" + string.Join(",", all.ToArray()) + " felt=" + string.Join(",", s_felt.ToArray()));
    }

    /// <summary>The state layout of DIJOYSTATE: eight axes, four hats, 32
    /// buttons, each object optional, as most games ask for it.</summary>
    static int SetFormat()
    {
        const uint Any = 0x80FFFF00;
        string[] axes = { "A36D02E0", "A36D02E1", "A36D02E2", "A36D02F4", "A36D02F5", "A36D02E3", "A36D02E4", "A36D02E4" };
        int count = 8 + 4 + 32, size = IntPtr.Size == 8 ? 24 : 16;
        IntPtr rows = Marshal.AllocHGlobal(count * size), guids = Marshal.AllocHGlobal(9 * 16);
        for (int i = 0; i < 8; i++) Marshal.StructureToPtr(new Guid(axes[i] + "-C9F3-11CF-BFC7-444553540000"), IntPtr.Add(guids, i * 16), false);
        Marshal.StructureToPtr(new Guid("A36D02F2-C9F3-11CF-BFC7-444553540000"), IntPtr.Add(guids, 8 * 16), false);
        for (int i = 0; i < count; i++)
        {
            IntPtr row = IntPtr.Add(rows, i * size);
            int offset = i < 12 ? i * 4 : 48 + (i - 12);
            Marshal.WriteIntPtr(row, i < 8 ? IntPtr.Add(guids, i * 16) : i < 12 ? IntPtr.Add(guids, 8 * 16) : IntPtr.Zero);
            Marshal.WriteInt32(row, IntPtr.Size, offset);
            Marshal.WriteInt32(row, IntPtr.Size + 4, unchecked((int)(Any | (i < 8 ? 3u : i < 12 ? 0x10u : 0x0Cu))));
            Marshal.WriteInt32(row, IntPtr.Size + 8, i < 8 ? 0x100 : 0);
        }
        // DIDATAFORMAT: size, object size, flags, data size, object count, objects.
        IntPtr format = Marshal.AllocHGlobal(32);
        Marshal.WriteInt32(format, 0, IntPtr.Size == 8 ? 32 : 24);
        Marshal.WriteInt32(format, 4, size);
        Marshal.WriteInt32(format, 8, 1);
        Marshal.WriteInt32(format, 12, 80);
        Marshal.WriteInt32(format, 16, count);
        Marshal.WriteIntPtr(format, IntPtr.Size == 8 ? 24 : 20, rows);
        return Method<OnePointer>(s_dev, 11)(s_dev, format);
    }

    static int Property(int which, uint value)
    {
        IntPtr p = Marshal.AllocHGlobal(20);
        Marshal.WriteInt32(p, 0, 20);
        Marshal.WriteInt32(p, 4, 16);
        Marshal.WriteInt32(p, 8, 0);
        Marshal.WriteInt32(p, 12, 0);
        Marshal.WriteInt32(p, 16, unchecked((int)value));
        try { return Method<SetProperty>(s_dev, 6)(s_dev, new IntPtr(which), p); }
        finally { Marshal.FreeHGlobal(p); }
    }

    /// <summary>One feature report as a program reads it from the HID device
    /// DirectInput plays on, and the values Windows takes from it.</summary>
    static int Report(byte id, bool input, StringBuilder text)
    {
        IntPtr p = Marshal.AllocHGlobal(16 + 16 + 520);
        Marshal.WriteInt32(p, 0, 552);
        Marshal.WriteInt32(p, 4, 16);
        Marshal.WriteInt32(p, 8, 0);
        Marshal.WriteInt32(p, 12, 0);
        int hr = Method<SetProperty>(s_dev, 5)(s_dev, new IntPtr(12), p);   // GetProperty, DIPROP_GUIDANDPATH
        if (hr < 0) return hr;
        IntPtr h = CreateFileW(Marshal.PtrToStringUni(IntPtr.Add(p, 32)), 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == new IntPtr(-1)) return unchecked((int)(0x80070000u | (uint)Marshal.GetLastWin32Error()));
        IntPtr data;
        HidD_GetPreparsedData(h, out data);
        var caps = new ushort[32];
        HidP_GetCaps(data, caps);
        var report = new byte[caps[input ? 2 : 4]];
        report[0] = id;
        int type = input ? 0 : 2;
        bool ok = input ? HidD_GetInputReport(h, report, report.Length) : HidD_GetFeature(h, report, report.Length);
        int error = Marshal.GetLastWin32Error();
        text.Append(ok ? " " + BitConverter.ToString(report) : " error " + error);
        if (ok)
            foreach (ushort usage in new ushort[] { 0x22, 0xAC, 0x80, 0x83 })
            {
                int scaled; uint raw;
                int a = HidP_GetUsageValue(type, 0x0F, 0, usage, out raw, data, report, report.Length);
                int b = HidP_GetScaledUsageValue(type, 0x0F, 0, usage, out scaled, data, report, report.Length);
                if (a == 0x110000 || b == 0x110000) text.Append(" | " + usage.ToString("X2") + ": " + raw + ", scaled " + (b == 0x110000 ? scaled.ToString() : "refused 0x" + b.ToString("X8")));
            }
        HidD_FreePreparsedData(data);
        CloseHandle(h);
        return ok ? 0 : unchecked((int)(0x80070000u | (uint)error));
    }

    static int Effects(StringBuilder text)
    {
        var names = new List<string>();
        EnumCallback one = delegate (IntPtr p, IntPtr c) { names.Add(Marshal.PtrToStringUni(IntPtr.Add(p, 32))); return 1; };
        int hr = Method<EnumItems>(s_dev, 19)(s_dev, one, IntPtr.Zero, 0);
        text.Append(" count=" + names.Count + " " + string.Join(",", names.ToArray()));
        return hr;
    }

    static int Int(string s) { return int.Parse(s, CultureInfo.InvariantCulture); }

    /// <summary>One parameter of an effect, "name=value".</summary>
    static void Fill(Slot s, IDictionary<string, string> a)
    {
        string v;
        if (a.TryGetValue("axes", out v))
        {
            // By object: X,Y. By offset in the state layout: @X,@Y.
            string[] list = v.Split(',');
            bool offsets = list[0].StartsWith("@");
            for (int i = 0; i < list.Length; i++)
            {
                string n = list[i].TrimStart('@');
                if (n == "first") n = s_felt[0];
                if (n == "second") n = s_felt[1];
                Marshal.WriteInt32(s.Axes, i * 4, offsets ? Array.IndexOf(new[] { "X", "Y", "Z", "Rx", "Ry", "Rz", "Slider", "Slider2" }, n) * 4 : unchecked((int)s_axis[n]));
            }
            s.E.cAxes = (uint)list.Length;
            s.E.dwFlags = (s.E.dwFlags & ~3u) | (offsets ? 2u : 1u);
        }
        if (a.TryGetValue("dir", out v))
        {
            // Cartesian "c:1,0", polar "p:9000,0", spherical "s:0,0".
            s.E.dwFlags = (s.E.dwFlags & ~0x70u) | (v[0] == 'c' ? 0x10u : v[0] == 'p' ? 0x20u : 0x40u);
            string[] list = v.Substring(2).Split(',');
            for (int i = 0; i < list.Length; i++) Marshal.WriteInt32(s.Dirs, i * 4, Int(list[i]));
        }
        if (a.TryGetValue("duration", out v)) s.E.dwDuration = unchecked((uint)Int(v));
        if (a.TryGetValue("gain", out v)) s.E.dwGain = (uint)Int(v);
        if (a.TryGetValue("delay", out v)) s.E.dwStartDelay = (uint)Int(v);
        if (a.TryGetValue("envelope", out v))
        {
            // Attack level, attack time, fade level, fade time.
            string[] list = v.Split(',');
            Marshal.WriteInt32(s.Envelope, 0, 20);
            for (int i = 0; i < 4; i++) Marshal.WriteInt32(s.Envelope, 4 + i * 4, Int(list[i]));
            s.E.lpEnvelope = s.Envelope;
        }
        if (a.TryGetValue("type", out v))
        {
            string[] list = v.Split(',');
            for (int i = 0; i < list.Length; i++) Marshal.WriteInt32(s.Type, i * 4, Int(list[i]));
            s.E.cbTypeSpecificParams = (uint)(list.Length * 4);
        }
    }

    static IntPtr Pack(Slot s)
    {
        s.E.dwSize = (uint)Marshal.SizeOf(typeof(DIEFFECT));
        s.E.rgdwAxes = s.Axes;
        s.E.rglDirection = s.Dirs;
        s.E.lpvTypeSpecificParams = s.Type;
        Marshal.StructureToPtr(s.E, s.Block, false);
        return s.Block;
    }

    static uint Flags(string list)
    {
        uint f = 0;
        foreach (string n in list.Split('+'))
            switch (n)
            {
                case "duration": f |= 0x1; break;
                case "sample": f |= 0x2; break;
                case "gain": f |= 0x4; break;
                case "button": f |= 0x8; break;
                case "repeat": f |= 0x10; break;
                case "axes": f |= 0x20; break;
                case "direction": f |= 0x40; break;
                case "envelope": f |= 0x80; break;
                case "type": f |= 0x100; break;
                case "delay": f |= 0x200; break;
                case "start": f |= 0x20000000; break;
                case "norestart": f |= 0x40000000; break;
                case "nodownload": f |= 0x80000000; break;
                case "all": f |= 0x3FF; break;
                default: throw new Exception("no flag " + n);
            }
        return f;
    }

    static int Run(string line, StringBuilder text)
    {
        string[] w = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var a = new Dictionary<string, string>();
        for (int i = 1; i < w.Length; i++) { int eq = w[i].IndexOf('='); if (eq > 0) a[w[i].Substring(0, eq)] = w[i].Substring(eq + 1); }
        Slot s;
        int hr;
        uint n;
        switch (w[0])
        {
            case "open": return Open(w[1], text);
            case "effects": return Effects(text);
            case "acquire": return Method<Plain>(s_dev, 7)(s_dev);
            case "unacquire": return Method<Plain>(s_dev, 8)(s_dev);
            case "autocenter": return Property(9, (uint)Int(w[1]));
            case "command": return Method<OneNumber>(s_dev, 22)(s_dev, (uint)Int(w[1]));
            case "feature": return Report(Convert.ToByte(w[1], 16), false, text);
            case "input": return Report(Convert.ToByte(w[1], 16), true, text);
            case "state": hr = Method<OutNumber>(s_dev, 21)(s_dev, out n); text.Append(" state=0x" + n.ToString("X8")); return hr;
            case "make":
                s = new Slot();
                s.Kind = w[2];
                s.E.dwFlags = 0x12;
                s.E.dwDuration = 0xFFFFFFFF;
                s.E.dwGain = 10000;
                s.E.dwTriggerButton = 0xFFFFFFFF;
                Fill(s, a);
                Guid kind = Kind(w[2]);
                hr = Method<CreateEffect>(s_dev, 18)(s_dev, ref kind, Pack(s), out s.Effect, IntPtr.Zero);
                if (s.Effect != IntPtr.Zero) s_slots[w[1]] = s;
                return hr;
            case "set":
                s = s_slots[w[1]];
                Fill(s, a);
                return Method<SetParameters>(s.Effect, 6)(s.Effect, Pack(s), Flags(w[2]));
            case "start": s = s_slots[w[1]]; return Method<StartEffect>(s.Effect, 7)(s.Effect, 1, 0);
            case "stop": s = s_slots[w[1]]; return Method<Plain>(s.Effect, 8)(s.Effect);
            case "status": s = s_slots[w[1]]; hr = Method<OutNumber>(s.Effect, 9)(s.Effect, out n); text.Append(" status=" + n); return hr;
            case "drop": s = s_slots[w[1]]; s_slots.Remove(w[1]); text.Append(" left=" + Method<Release>(s.Effect, 2)(s.Effect)); return 0;
            case "close":
                foreach (Slot x in s_slots.Values) Method<Release>(x.Effect, 2)(x.Effect);
                s_slots.Clear();
                if (s_dev != IntPtr.Zero) { Method<Plain>(s_dev, 8)(s_dev); Method<Release>(s_dev, 2)(s_dev); s_dev = IntPtr.Zero; }
                return 0;
        }
        throw new Exception("no command " + w[0]);
    }

    [STAThread]
    static int Main()
    {
        SetErrorMode(3);   // no message box, also when a call crashes
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        output.WriteLine("ready " + (IntPtr.Size * 8).ToString(CultureInfo.InvariantCulture));
        string line;
        while ((line = Console.In.ReadLine()) != null && line != "quit")
        {
            var text = new StringBuilder();
            string answer;
            try { int hr = Run(line, text); answer = "0x" + hr.ToString("X8") + text; }
            catch (Exception ex) { answer = "failed " + ex.GetType().Name + ": " + ex.Message.Replace('\r', ' ').Replace('\n', ' ') + text; }
            output.WriteLine(answer);
        }
        return 0;
    }
}

// What a press in Quick Settings or on a shortcut turns on and off, read
// without changing any of it. The battery reads it before its first scenario
// and after its last.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Principal;
using Microsoft.Win32;
using Windows.Devices.Radios;

internal static class Switches
{
    // Bit 0 of each Flags value is the feature's own ON flag (HCF_HIGHCONTRASTON,
    // SKF_STICKYKEYSON, FKF_FILTERKEYSON, TKF_TOGGLEKEYSON and MKF_MOUSEKEYSON
    // in winuser.h).
    static readonly (string Name, string Key)[] s_flags =
    {
        ("contrast theme", "HighContrast"), ("sticky keys", "StickyKeys"), ("filter keys", "Keyboard Response"),
        ("toggle keys", "ToggleKeys"), ("mouse keys", "MouseKeys"),
    };
    static readonly (string Name, string Key, string Value)[] s_values =
    {
        ("color filter", @"Software\Microsoft\ColorFiltering", "Active"),
        ("mono audio", @"Software\Microsoft\Multimedia\Audio", "AccessibilityMonoMixState"),
    };
    static readonly (string Name, string Program)[] s_programs =
    {
        ("Live captions", "LiveCaptions"), ("Magnifier", "Magnify"), ("Narrator", "Narrator"), ("Voice access", "VoiceAccess"), ("on-screen keyboard", "osk"),
    };

    public static List<(string Name, string State)> Read(uint session, string user)
    {
        var all = new List<(string, string)>();
        static string Say(bool on) => on ? "on" : "off";
        try
        {
            foreach (var kind in Radio.GetRadiosAsync().AsTask().GetAwaiter().GetResult().GroupBy(r => r.Kind).OrderBy(k => k.Key))
            {
                int n = 0;
                foreach (var r in kind.OrderBy(r => r.Name, StringComparer.Ordinal)) all.Add(($"{kind.Key}{(++n == 1 ? "" : $" {n}")}", r.State.ToString().ToLowerInvariant()));
            }
        }
        catch (Exception e) { all.Add(("radios", "not read, " + e.Message)); }
        if (user == "") return all;

        try
        {
            // The user's own hive, since the battery can run as another account.
            string sid = new NTAccount(user).Translate(typeof(SecurityIdentifier)).Value;
            foreach (var (name, key) in s_flags)
            {
                using var k = Registry.Users.OpenSubKey($@"{sid}\Control Panel\Accessibility\{key}");
                all.Add((name, Say(int.TryParse(k?.GetValue("Flags") as string, out int flags) && (flags & 1) != 0)));
            }
            foreach (var (name, key, value) in s_values)
            {
                using var k = Registry.Users.OpenSubKey($@"{sid}\{key}");
                all.Add((name, Say(k?.GetValue(value) is int on && on != 0)));
            }
        }
        catch (Exception e) { all.Add(("accessibility settings", "not read, " + e.Message)); }
        foreach (var (name, program) in s_programs)
            all.Add((name, Say(Process.GetProcessesByName(program).Any(p => p.SessionId == (int)session))));
        return all;
    }
}

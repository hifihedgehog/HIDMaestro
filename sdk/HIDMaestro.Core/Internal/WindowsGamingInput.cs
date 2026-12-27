using System;
using System.IO;

namespace HIDMaestro.Internal;

/// <summary>What this Windows' Windows.Gaming.Input does with the HID child
/// of a wired Xbox One or Series pad
/// (<see cref="PresentationPlan.WgiOnCompanion"/>).</summary>
internal static class WindowsGamingInput
{
    /// <summary>Stands in for the library's answer in a check. Null outside
    /// one.</summary>
    internal static bool? DropsGipDuplicatesForTest;

    static readonly Lazy<bool> s_drops = new(ReadLibrary);

    /// <summary>Whether it knows the setup class XboxComposite, by which
    /// 10.0.26100.9818 drops the HID child of a pad whose GIP device it
    /// reads. A library without that class would list the pad twice, once on
    /// the child and once on the companion, so on such a Windows the pad gets
    /// no companion and Windows.Gaming.Input reads the HID device's
    /// PID.</summary>
    internal static bool DropsGipDuplicates => DropsGipDuplicatesForTest ?? s_drops.Value;

    static bool ReadLibrary()
    {
        try
        {
            byte[] library = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "Windows.Gaming.Input.dll"));
            return library.AsSpan().IndexOf(PresentationPlan.XboxCompositeClass.ToByteArray()) >= 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

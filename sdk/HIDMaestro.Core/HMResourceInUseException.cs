using System;

namespace HIDMaestro;

/// <summary>
/// A create asked for something it cannot have now: an identity key a live
/// controller holds, a transport index or a USB/IP port when none is free or
/// another program takes it during the create, a device path another
/// program's device has, a key under which a program left a device that
/// stays after its removal, or the USB/IP host controller while a program
/// keeps an older driver on it. Derived from
/// <see cref="InvalidOperationException"/>, so code that catches that keeps
/// working.
///
/// <para>Two programs that embed HIDMaestro can run on one machine side by
/// side. Each identity is held by one live controller on the whole machine,
/// in whichever program created it. For a key a program built on HIDMaestro
/// 2.0.0 or later holds, the message names the holder: its process id, image
/// path and SDK version. For a device that is in the way or stays after its
/// removal, the message names the device, and no holder is known.</para>
/// </summary>
public sealed class HMResourceInUseException : InvalidOperationException
{
    /// <summary>What was asked for, such as <c>identity key 'slot-1'</c>, or
    /// the device that stands in the way of it.</summary>
    public string Resource { get; }

    /// <summary>The holder's process id. Null when the holder is a program
    /// built on HIDMaestro 1.12.0 or older, which names none, and when no
    /// holder is known, as for a transport index, a USB/IP port, a device in
    /// the way or one that stays after its removal.</summary>
    public int? OwnerProcessId { get; }

    /// <summary>The holder's executable path, when known.</summary>
    public string? OwnerImagePath { get; }

    /// <summary>The holder's HIDMaestro version, when known.</summary>
    public string? OwnerSdkVersion { get; }

    internal HMResourceInUseException(string message, string resource, Internal.MachineClaims.OwnerRecord? holder, Exception? inner = null)
        : base(message, inner)
    {
        Resource = resource;
        if (holder != null)
        {
            OwnerProcessId = holder.Pid;
            OwnerImagePath = holder.Image;
            OwnerSdkVersion = holder.SdkVersion;
        }
    }
}

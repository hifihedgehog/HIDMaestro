using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HIDMaestro.Internal;

/// <summary>Keeps the upper filter xinputhid off the records of a running
/// controller. A program on v1.3.16 to v2.4.3 that makes an Xbox 360 pad
/// writes the string on the records of other programs' controllers too
/// (<see cref="DeviceOrchestrator.TakeXinputhidOffRecord"/>).
/// Windows.Gaming.Input reads it on the record as a program starts, whatever
/// the running driver stack holds: a running DualShock 4 was missing in every
/// program that started after such a write. GameInput reads an Xbox 360
/// pad's companion the same way and took the pad for an Xbox One pad.
///
/// <para>Windows signals a change of the record's values, and one wait of the
/// thread pool stands for each record, so nothing runs until some program
/// writes there. The watch lives from the end of the create to the start of
/// the teardown.</para></summary>
internal sealed partial class RecordFilterWatch : IDisposable
{
    private readonly List<Record> _records = new();

    private RecordFilterWatch() { }

    /// <summary>The records of a running controller that such a program
    /// writes on: the HID parent's, that of an XUSB companion above it, and
    /// that of the device above a wired Xbox One or Series pad's parent. It
    /// goes by the start of the name and passes over ROOT\HIDClass and a
    /// Bluetooth device's name. A USB/IP device has no such record.</summary>
    internal static IEnumerable<string> RecordsOf(PresentationPlan plan, string parentId, string token)
    {
        if (plan.XinputhidOnParent || plan.Enumerator is not { } name
            || !(name.StartsWith("VID_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("HIDMAESTRO", StringComparison.OrdinalIgnoreCase)))
            yield break;
        yield return parentId;
        if (plan.CompanionAbove) yield return $@"SWD\HIDMAESTRO\{token}";
        if (plan.WgiOnCompanion) yield return $@"SWD\{PresentationPlan.GipParentEnumerator}\{token}";
    }

    /// <summary>Starts the watch, once the create has finished with the
    /// records, and looks at each of them. A record that cannot be watched is
    /// one line in the log and fails no create.</summary>
    internal static RecordFilterWatch? Start(PresentationPlan plan, string parentId, string token)
    {
        var watch = new RecordFilterWatch();
        foreach (string id in RecordsOf(plan, parentId, token))
            try
            {
                var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}");
                if (key == null) { DeviceOrchestrator.LogDiag($"    the record of {id} is not watched: it is not there"); continue; }
                watch._records.Add(new Record(id, key));
            }
            catch (Exception e) { DeviceOrchestrator.LogDiag($"    the record of {id} is not watched: {e.Message}"); }
        return watch._records.Count > 0 ? watch : null;
    }

    /// <summary>Ends the watch. It waits for no handler that still runs: a
    /// teardown can hold the PnP lock.</summary>
    public void Dispose()
    {
        foreach (var record in _records) record.Dispose();
    }

    private sealed class Record : IDisposable
    {
        private readonly string _id;
        private readonly RegistryKey _key;
        private readonly SafeRegistryHandle _handle;
        private readonly AutoResetEvent _changed = new(false);
        private readonly RegisteredWaitHandle _wait;

        internal Record(string id, RegistryKey key)
        {
            _id = id;
            _key = key;
            _handle = key.Handle;
            _wait = ThreadPool.UnsafeRegisterWaitForSingleObject(_changed, static (state, _) => ((Record)state!).Look(),
                this, Timeout.Infinite, executeOnlyOnce: false);
            Look();
        }

        /// <summary>Arms the notification, then takes the string off, so a
        /// write between the two signals again. It takes no lock and never
        /// waits: a teardown that holds the PnP lock does not end the watch
        /// behind a handler that wants the lock.</summary>
        private void Look()
        {
            try
            {
                int error = RegNotifyChangeKeyValue(_handle, false, ChangeLastSet | ThreadAgnostic, _changed.SafeWaitHandle, true);
                if (error != 0) DeviceOrchestrator.LogDiag($"    the record of {_id} is watched no longer: error {error}");
                DeviceOrchestrator.TakeXinputhidOffRecord(_id);
            }
            catch (ObjectDisposedException) { }   // the teardown has ended the watch
            catch (Exception e) { DeviceOrchestrator.LogDiag($"    the record of {_id} is watched no longer: {e.Message}"); }
        }

        public void Dispose()
        {
            _wait.Unregister(null);
            _key.Dispose();
            _changed.Dispose();
        }
    }

    // winnt.h: REG_NOTIFY_CHANGE_LAST_SET and REG_NOTIFY_THREAD_AGNOSTIC. The
    // second keeps the notification when the thread that asked for it ends, as
    // a thread of the pool can.
    private const uint ChangeLastSet = 0x00000004, ThreadAgnostic = 0x10000000;

    [LibraryImport("advapi32.dll")]
    private static partial int RegNotifyChangeKeyValue(SafeRegistryHandle key, [MarshalAs(UnmanagedType.Bool)] bool watchSubtree,
        uint notifyFilter, SafeWaitHandle changed, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
}

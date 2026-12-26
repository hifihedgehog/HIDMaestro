# OEM name override

How `HMOemNameOverride` stores, writes and restores the name that `joy.cpl`
and DirectInput show for a vendor and product ID. How to use it is in the
[documentation](https://hidmaestro.org/docs/sdk/oem-name-override/).

## The three places

Windows keeps the name in three registry values. All of them are under
`SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties`.

| | Hive | Key | Value | Read by |
|---|---|---|---|---|
| 1 | HKLM | `DirectInput\VID_####&PID_####\OEM` | `OEM Name`, with a space | DirectInput (`DIPROP_PRODUCTNAME`) |
| 2 | HKLM | `Joystick\OEM\VID_####&PID_####` | `OEMName` | `joy.cpl` |
| 3 | HKCU | `Joystick\OEM\VID_####&PID_####` | `OEMName` | `joy.cpl`, ahead of the second one |

Windows fills the third one for common IDs, such as "PC TWIN SHOCK Gamepad" for
`VID_0079&PID_0006`. On Windows 11 a write to the first one alone changes what
DirectInput returns, and `joy.cpl` goes on showing the user's value. `Set`
writes all three, so both agree.

The `productString` of a profile is what `IOCTL_HID_GET_STRING` returns. It
overrides none of the three.

## The record

`Set` saves what it is about to replace, then writes:

1. It reads all three values into
   `HKLM\SOFTWARE\HIDMaestroOemOverrides\VID_####&PID_####`:

   | Value | Holds |
   |---|---|
   | `OriginalOemName`, `OriginalKeyExisted` | The first place |
   | `OriginalJoystickOemName_HKLM`, `OriginalJoystickKeyExisted_HKLM` | The second place |
   | `OriginalJoystickOemName_HKCU`, `OriginalJoystickKeyExisted_HKCU` | The third place |
   | `WrittenLabel` | The name `Set` last wrote, since 2.0.1 |
   | `UserSid` | The account whose user value the record holds, since 2.0.1 |
   | `WrittenUserLabel` | The name last written for that account, since 2.0.1 |
   | `ClaimedAtFileTime` (REG_QWORD) | When the record was made |

2. It writes the new name to all three.

`Clear` restores each place from the record and deletes the record. Without one
it does nothing. `RecoverOrphans` does the same for every record and returns how
many it restored.

When a program dies between the two steps, the record equals what stands in the
registry, so restoring it changes nothing. When it dies later, the next
`RecoverOrphans` restores all three.

A record belongs to the account that made it. While it is there, a `Set` from
another account writes the two HKLM places alone, and `Clear` or
`RecoverOrphans` from another account restores those two and leaves the user's
part for its owner. A record of 2.0.0 names no account. It counts as this
account's while this account's value is the one HIDMaestro wrote.

A record of an early build has the first place only. The values it lacks mean
that nothing has to be restored there, which is right, because that build never
wrote the other two.

The records are beside HIDMaestro's own key, `HKLM\SOFTWARE\HIDMaestro`, and not
in it. A full removal deletes that key, and the records have to outlive it.

## Rights and locks

`Set` needs an elevated process and throws `UnauthorizedAccessException` without
one. `Clear` and `RecoverOrphans` need one when a record is there, and return
without the lock when none is. `ListActive` takes no lock.

`Set` also takes the program's claim on HIDMaestro. A full removal refuses while
that program runs, and a `Set` made during another program's removal waits until
the removal is over.

Every write and restore holds the lock of the registry ledger,
`HIDMaestro.Admin\Ledger`, a mutex in a namespace that only an elevated process
can open. The lock also takes `Global\HIDMaestro-OEM-Recovery`, the mutex of
v1.12.0, so a program built on v1.12.0 waits for this one.

Any program can create that second name first. When SYSTEM or Administrators own
it, the lock waits for it without a limit. When somebody else does, or its owner
cannot be read, the lock waits five seconds and goes on without it. Later calls
in the same process wait 500 ms, until one gets the mutex or finds it owned by
SYSTEM or Administrators. The calls of `HMOemNameOverride` set no limit of their
own, so this mutex never makes them throw. While such a program holds the name,
a write by v1.12.0 can overlap this one.

## The name a controller gets without an override

Creating a controller writes the second place alone. The name is the profile's
`joystickName`, else its `deviceDescription`, else its `productString`. The key
is that of the controller's HID device (`HMProfile.HidProductId`), which is the
profile's `hidPid`, else its `pid`. The wired Xbox One and Series profiles set
`hidPid` to 0x02FF, as Windows does for the real pads, so their name goes under
`VID_045E&PID_02FF`, and an override for one of them takes that ID. When the
last controller with these IDs is gone, HIDMaestro puts back what stood there
before.

The user's value is never written there. It would replace the name Windows came
with, and without a record nothing could bring it back.

Two deletions in the user's key do happen, and each takes only a name that is
HIDMaestro's own. The first time `joy.cpl` or DirectInput meets a device the
user's key has no name for, Windows copies the second place into the third and
reads the copy from then on.

- A profile lists the names of earlier releases in `replacesJoystickNames`. Creating a controller of that profile deletes the user's `OEMName` for the same IDs when it is exactly one of them.
- When the user's key held no `OEMName` at the create, removing the controller deletes the copy Windows made. The name does not stay behind for a real device with the same IDs.

Each deletion removes the `OEMName` value alone, and Windows then copies the name
that the second place holds. A value that differs stays, and so does a name that
was there before the create or one that an active `HMOemNameOverride` holds.
Nothing is put back afterward.

So for IDs whose name Windows ships in the user's key, that name shows in
`joy.cpl` until the program calls `Set`.

## Limits

- The third place belongs to the user who called `Set`. Other users of the computer go on seeing their own value in `joy.cpl`. The first place holds the override for all of them.
- The name belongs to the IDs and not to one device. A real device with the same IDs shows it too while the override is active.
- `joy.cpl` and DirectInput read a name once for each process. A window or a game that was open before the change shows the old name until it starts again.
- `RecoverOrphans` takes every record for a leftover. A second running copy of the same program would undo the first one's names, so such a program allows one copy at a time.

## Check it by hand

`HIDMaestroTest` has the same calls:

```
HIDMaestroTest oem set 0x0079 0x0006 "My Custom Label"
HIDMaestroTest oem list
HIDMaestroTest oem clear 0x0079 0x0006
HIDMaestroTest oem recover
```

After `set`, all three places have the name:

```
reg query "HKLM\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\DirectInput\VID_0079&PID_0006\OEM" /v "OEM Name"
reg query "HKLM\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_0079&PID_0006" /v OEMName
reg query "HKCU\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_0079&PID_0006" /v OEMName
```

`clear` puts all three back.

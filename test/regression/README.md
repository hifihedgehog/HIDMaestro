# regression_battery.ps1: the regression battery

Runs 115 scenarios and verifies every one leaves zero HIDMaestro PnP
devnodes in the `PRESENT` state. S01 to S23 drive `HIDMaestroTest.exe`
through single- and multi-controller create/swap/remove/force-kill
sequences, and S24 and up run the probe programs under `test/probes`.
The sequences catch the symptom that v1.1.31 fixed
(`SwDeviceLifetimeParentPresent` resurrection after `DIF_REMOVE`) and
any future regression in the same area.

Covers all five controller archetypes a real consumer (PadForge etc.)
deploys: Xbox 360 Wired (non-xinputhid + XUSB SwDevice companion),
Xbox Series Bluetooth (xinputhid SwDevice gamepad), DualSense (Sony
plain HID), Switch Pro (Nintendo plain HID), and a runtime-built
custom profile (BEEF:F000) authored via the SDK's `HMProfileBuilder`
+ `HidDescriptorBuilder` API surface, mirroring PadForge's
`HMaestroProfileCatalog.BuildCustomProfile` exactly.

## How to run

```powershell
# from an ELEVATED PowerShell, repo root or anywhere
./test/regression/regression_battery.ps1

# specific scenario only (wildcard match on scenario name)
./test/regression/regression_battery.ps1 -Filter 'S08*'

# verbose: prints every stdin command sent to the test app
./test/regression/regression_battery.ps1 -Verbose

# point at a non-default exe (e.g. a published build)
./test/regression/regression_battery.ps1 -Exe C:\path\to\HIDMaestroTest.exe

# stop at the first failure, as the release gate does
./test/regression/regression_battery.ps1 -StopOnFailure

# every create of the run on the USB/IP backend (or Umdf2)
./test/regression/regression_battery.ps1 -Backend Usbip

# leave the desktop of the signed-in user uncovered ("The screen guard" below)
./test/regression/regression_battery.ps1 -NoScreenGuard
```

`-Backend` is `Auto` by default: each create resolves as it does in a
program that names no backend, the UMDF2 driver where Windows installs
HIDMaestro's package and the USB/IP backend elsewhere, and an
`HIDMAESTRO_BACKEND` already in the environment stays in force. `Umdf2` or
`Usbip` sets `HIDMAESTRO_BACKEND` for every process the battery starts, so
`Auto` resolves to that backend in every probe, and passes `--backend` to
the test app, whose contexts ask for it. S17's USB/IP pass asks for `Auto`
under `Umdf2`, since its profiles have only the USB/IP backend. The log
opens with what `Auto` resolves to on the machine, the override in force,
and the backend each profile of S01 to S23 resolves to, or the exception
its create would throw.

The battery takes the machine's bench lock, the named mutex
`Global\HIDMaestro.Bench`, before its first scenario and holds it to the
end, so no other live run on the machine overlaps it. It waits up to 60
minutes for another holder. A caller that holds the lock already passes
`-BenchLockHeld`.

Exit code: `0` if every scenario passed, `1` if any failed.

`scripts\pre-tag-validate.cmd` runs the battery with `-StopOnFailure`: the
first scenario that fails ends the run, with its transcript, and the
rest do not run.

## Sharing the machine

The battery runs beside whatever else the machine is doing. Load,
Steam, browsers and other controllers never stop a scenario, and the
probes find their own devices by their own identity, never by VID and PID
alone or by a fixed transport index.

Another program that embeds HIDMaestro is different: it changes the
machine-wide state the scenarios measure (devnodes, sweeps, XInput slots,
Windows.Gaming.Input lists, the registry ledger). Before each scenario
the battery waits for every such program to exit, printing
`waiting: <program> (<pid>) embeds HIDMaestro and is running` once a
minute. A scenario during which one appeared prints `[RERUN]` instead of
a verdict and runs again once it has gone. `HMForeign.cs` finds them: a
process outside the battery's own process tree with `HIDMaestro.Core.dll`
loaded. A process the battery started stays its own after its parent
exits, so one a crashed probe leaves running fails the scenario that left
it and is stopped, instead of holding the battery back.

Xbox Game Bar is the other exception. Where a controller's Xbox button
opens it for the user signed in at the console, the scenarios' presses of
that button on virtual Xbox controllers bring up its controller bar, and
while the bar is up no other program reads input from the controllers.
The battery checks this when it starts and stops with the command that
turns the button off, run as that user:

```
reg add HKCU\Software\Microsoft\GameBar /v UseNexusForGameBarEnabled /t REG_DWORD /d 0 /f
```

A machine with no one signed in at the console runs no Game Bar.

### The screen guard

A virtual controller belongs to the whole machine. A battery started over
SSH runs in session 0, and what its controllers, touchscreens and
keyboards send still goes to the window in front at the console. The
taskbar, Start, Search, Quick Settings and the notification center take a
controller as navigation: the left stick and the D-pad move the focus, and
A presses the button that has it.

So a battery in session 0 beside an unlocked desktop covers that desktop
before its first scenario. [screen_guard](../probes/screen_guard/) puts a
dark window over every monitor, holds the front, keeps every key, click
and touch for itself, and writes each window that comes to the front
anyway to `%TEMP%\HIDMaestro_screen_guard.log`. The battery asks it
before and after each scenario, and a scenario during which another
window came to the front fails with that window's program and class. Where
Start, Search, Quick Settings or the notification center keeps the front,
the guard closes it with Esc.

To close the guard, hold Esc for two seconds, or press the text in the
middle of the screen for three. The battery then stops, with the probe
that is running, since nothing keeps their input from the desktop any
more. The guard ends with the battery's process, whichever way that ends,
and after six hours at the latest. `-NoScreenGuard` runs without it. A
battery in the signed-in user's own session never starts it.

On every machine S01 to S23 run the test app with
`emulate --no-navigation`. Its controllers press nothing, the left stick
and the D-pad rest, and the right stick and the triggers move inside
their dead zones, so every frame differs from the one before it and no
window acts on any of them.

The battery also reads what a press in Quick Settings turns on and off,
before the first scenario and after the last: each radio, such as Wi-Fi and
Bluetooth, and for the user at the console the contrast theme, the color
filter, mono audio, sticky, filter, toggle and mouse keys, Live captions,
Magnifier, Narrator, Voice access and the on-screen keyboard. The log opens
with that list, `Switches: WiFi on, Bluetooth on, ...`, and the summary
names each one that changed, with both readings.

Every step ends at a deadline: a probe's run, the test app's answer to a
command, and the test app's exit after quit get 3600 s, S71 6300 s and S73
2700 s from its start, all scaled by `HIDMAESTRO_TIMEOUT_SCALE`. A step
still running then fails its scenario as a hang, with the probe's
transcript, and its process tree is stopped.

Total wall time at 2.4.4, with 115
scenarios: 48 minutes on the development laptop, a Lenovo Legion Pro 7 16AFR10H, which runs
every scenario, and 28 minutes on an ARM64 Microsoft Surface Pro. At 2.4.2 it was 39 minutes on a
desktop PC with an AMD Ryzen 9 9950X3D and 81 minutes on a MeLE PCG02 GLE stick PC at
`HIDMAESTRO_TIMEOUT_SCALE=2`. The last three run without the scenarios they skip. Use `-Filter`
to run one scenario when iterating.

The battery runs the test app and the probes built for the machine's
own architecture: `test\bin\Release\net10.0-windows10.0.26100.0\win-x64`
or `win-arm64` by `RuntimeInformation.OSArchitecture`, unless `-Exe`
names another, and each probe's own build output, which an ARM64
machine gets from a build with `-p:HMTargetArchitecture=arm64`.

### Building for ARM64

Build each architecture in a tree of its own: one worktree for x64 and
another for arm64. `PlatformTarget` is not an input of the compile step,
so a tree built for x64 and then with `-p:HMTargetArchitecture=arm64`
keeps its x64 assemblies beside arm64 app hosts, and the reverse after a
source change. Before the first scenario the battery reads the machine
type of every probe built for the target architecture, its app host and
its own assembly, and stops with the names of the probes built for
another architecture.

## Expected skips

A probe that leaves a part unrun prints `[SKIP]`, `[LIMIT]` or `SKIP:` and
the condition in its own words. The battery judges every such line. A skip
the tables below name for its scenario passes: it prints with its reason,
and the summary lists it apart from the passes. Any other skip fails its
scenario, as a failure does, since a part that did not run measured
nothing.

A part qualifies on a machine unless the machine lacks something the part
needs that cannot be staged. Before the first scenario the battery reads
those facts, each the way the part's probe reads it, and lists the parts
that do not qualify there. Their skip lines pass only on a machine that
lacks what they need.

| What the machine lacks | What does not qualify |
|---|---|
| Windows Sandbox (`wsb.exe`) | `S73_Usbip_Clean_Install`, and the sandbox part of `S101_Uninstall` |
| The Steam client | `S54_Valve_Steam`, and the Steam part of `S65_Switch2_Composite` |
| Steam's hardware updater | `S62_Valve_Firmware` |
| SteamVR | phase 2 of `S50_Vr_Controller_Smoke`, and parts I11 and OF7 of `S72_Protected_Staging` |
| A desktop session, since the battery runs in session 0, as over SSH | the two Raw Input checks of microsoft-designer-keyboard in `S37_Layout_Audit_Check`, the legacy reader app of `S50_Vr_Controller_Smoke`, WGI's readings of the XUSB pad in `S67_Wgi_Mapping`, `S70_Kbm_Raw_Input`, and sections C and Y of `S71_Coexistence` |
| A driver package Windows installs, since Windows on ARM64 refuses HIDMaestro's, with which its signing certificate is made | the signing parts of `S61_Driver_Catalog` |

What can be staged or set must be there, and the battery starts no
scenario while one is missing:

- No Windows Sandbox server already running, where Windows Sandbox is:
  `S73_Usbip_Clean_Install` and the sandbox part of `S101_Uninstall`.
- No Steam client already running, since it turns off the motion that
  `S53_Valve_Sdl` reads. The scenarios that need the client start it.
- `HIDMAESTRO_UNINSTALL_FIXTURE=1` where Windows Sandbox is not, so the
  fixture part of `S101_Uninstall` runs the removal there.
- HIDMaestro's signing certificate in `LocalMachine\My` on x64, for the
  signing parts of `S61_Driver_Catalog`.
- The SDL builds beside the repository: `SDL3-build` (S48, S100), its
  `build-stock` (S53, S55, S63, S64), `build-unfiltered` (S65) and
  `build-unfiltered-91e1a5a` (S103), and `SDL3-release-3.4.18`, with
  `-arm64` on ARM64 (S108, S112, S115).

`-Filter` selects the scenarios a machine can run.

| By-design skip | What skips | Where |
|---|---|---|
| The part needs the UMDF2 backend or HIDMaestro's driver packages | sections E, F, M, N, O, P, Q, R, S, T, U, Y and Z2 and part W8 of `S71_Coexistence`, section I of `S72_Protected_Staging`, the removal checks of `S77_Pnp_Notify`, and the UMDF2 removal checks of `S87_Interop_Decl`'s live run (its USB/IP checks run instead) | a USB/IP backend: ARM64, or `-Backend Usbip` |
| The part needs a package Windows on ARM64 refuses | section J, parts W5, W6 and W11 to W13, and parts Z9, Ze and Zf of `S71_Coexistence` | ARM64 |
| The JIT on ARM64 shows a kernel or Run called from BuildNext only once that call has run | the `[LIMIT]` of `S94_Program_Equivalence`, whose NativeAOT part reads every path | ARM64 |
| An unregister with no `HKLM\SOFTWARE\HIDMaestro` runs where HIDMaestro's driver never made the key | one check of `S68_Vr_Driver_Conflict` | x64 |
| The part is for the other driver policy | `S104_Driver_Signing`: the refusing-machine part where Windows installs HIDMaestro's driver package, and the installed-catalog part where it refuses it | every machine, one part each |
| Windows Sandbox is available, so the removal runs inside it | the fixture part of `S101_Uninstall` | machines with Windows Sandbox |
| GameInput's key for 054C:0CE6 holds `HapticFeedback = DS5`, which the battery never edits | the two listing checks of `S67_Wgi_Mapping` | where GameInput wrote that value |

## Why elevated

`HIDMaestroTest.exe` self-elevates via UAC if launched without admin
rights. Self-elevation re-launches as a NEW process, breaking the
stdin pipe the regression script depends on for sending swap commands.
The script aborts up front rather than producing silent garbage when
not run elevated.

## What each scenario catches

| Scenario | Pattern | Catches |
|---|---|---|
| `S01_Single_360_BT_360`           | 360 -> BT -> 360 | The original bug user reported. SwDevice teardown leaving a phantom xinputhid-bound BT child. |
| `S02_Single_360_BT_360_BT`        | + -> BT      | Secondary regression: leftover surfacing only after a 4th swap. |
| `S03_Single_LongCycle_8swaps`     | 8 alternating swaps | Repeated DIF_REMOVE and hmswd-remove path under a fixed identity token. |
| `S04_Single_BT_360_BT`            | BT first    | Initial xinputhid bind path before any non-xinputhid create. |
| `S05_Single_Mixed_Families`       | 360 -> DS -> Switch -> BT -> 360 | Cross-family swaps (XUSB companion, plain HID, xinputhid gamepad). |
| `S06_Single_SameProfileSwap`      | BT -> BT (same id) | Recreating the identical profile at the same identity binds again at the same paths. |
| `S07_Multi_CreateAll_Idle`        | 4 mixed, idle, quit | Baseline multi-slot teardown via clean process exit. |
| `S08_Multi_SwapOneSlot`           | 4 wired, swap slot 1 | Single-slot swap does not leak across siblings. |
| `S09_Multi_SwapAllSlots`          | 4 wired, swap each slot to a different family | Concurrent live-swap of every slot. |
| `S10_Multi_RemoveOne`             | 3 mixed, `remove 1` | `HMController.Dispose` without replacement leaves no residue. |
| `S11_Multi_MultipleXinputhid`     | 3 different xinputhid profiles + swap | xinputhid INF-match handling under multiple concurrent xinputhid binds. |
| `S12_ForceKill_Recovery`          | Hard-kill, then clean session | Next session's `RemoveAllVirtualControllers` purges orphans from a force-kill. |
| `S13_AcrossProcess_Recreation`    | proc1 (BT+360) -> quit -> proc2 (BT+360) + swaps | The same identity token recreates across processes. An identical (enumerator + token + ContainerID) tuple is the kernel's reuse-existing trap. |
| `S14_Single_RapidSwaps_NoSettle`  | 4 swaps queued back-to-back, no inter-command sleep | Per-controllerIndex teardown gate + reentrancy in Setup/Teardown. |
| `S15_Multi_SixControllers`        | 6 mixed (beyond XInput's 4) + swap slot 5 | Slot-allocator skip and ContainerID encoding for high indices. The HM "6-controller baseline" use case. |
| `S16_Single_SameVidPid`           | xbox-360-wired <-> xbox-360-arcade-stick (both 045E:028E) | Registry-reuse path when only profile-level metadata differs. |
| `S17_ForceKill_MidCascade`        | Hard-kill as a teardown starts: the moment the first of the swapped pad's own devnodes leaves after the swap command. Twice: a Series BT pad swapped for an Xbox 360 pad, then the USB/IP composite `dualsense-composite` swapped for `steam-controller-2` | Worst-case force-kill timing: phantoms left in mid-cascade state, and on USB/IP the next device's import cut short after the persona's plugout. Each pass prints how many of the pad's devnodes, and of the next pad's, were present at the kill. |
| `S18_Single_AlternatingPattern`   | A->B->A->C->A->B->A | Registry and devnode state when revisiting prior profiles at one identity. |
| `S19_Multi_RapidMultiSlotSwap`    | 4 controllers, swap each slot's profile back-to-back, no settle | Closest stdin proxy for PadForge's `ApplyAscendingIndexPreemption` async-dispose path. |
| `S20_Multi_HeterogeneousCascade`  | 4 controllers, every kind of device in one batch, then `quit` | `HMContext.DisposeControllersInParallel` takes down every kind at once: an Xbox 360 pad's XUSB companion with the HID parent below it, the software devices of two xinputhid pads, and a plain pad's software device. |
| `S21_Custom_CreateIdle`           | Custom (BEEF:F000) create + idle + quit | `HMProfileBuilder` + `HidDescriptorBuilder` round-trip: runtime-built profile loads, binds, and tears down through the same path as embedded profiles. |
| `S22_Custom_SwapCycle`            | Custom <-> 360 -> Custom <-> BT -> Custom <-> DualSense | Cross-family swaps to and from a profile outside the catalog. The create path handles BEEF:F000 beside real vendor IDs. |
| `S23_Multi_CustomInMix`           | 5 mixed: 360 + Series BT + DualSense + Switch Pro + Custom, then swap the custom slot | Real PadForge-shape consumer config: every archetype the SDK supports, all live, plus a swap on the custom slot. |
| `S24_PidFfb_RoundTrip`            | DI PID FFB shared-section round-trip on a custom HOTAS profile | `PublishPidPool` / `PublishPidState` reach the driver's HID feature replies. `Block Load` auto-allocation lands in the shared section. |
| `S25_PidFfb_AllocFree`            | PID FFB allocate-then-free under burst load + multi-controller | Two controllers keep separate effect tables. A full pool returns the right HID error. |
| `S26_PidFfb_FfbTest`              | DI PID FFB end-to-end via SharpDX/DI8 (`FfbTest`) | The PID FFB invariants S24/S25 cover at the SDK boundary reach a real DirectInput program. |
| `S27_Xbox360_Dpad_XInput`         | xbox-360-wired d-pad through the XUSB companion (`XInputGetState`) | Closes #19: `wButtons.DPAD_*` matches the expected mask for each `HMHat` direction. |
| `S28_Hat_Resolution_Encoder`      | Pure encoder unit-test across hat resolutions 8 / 16 / 360 | v1.3.4 hat-input priority chain: each of `HMHat` / `HatRaw` / `HatHundredths` / `HatDegrees` produces the correct descriptor field value. An angle goes to the nearest position, and 4,320 angles over three turns give the same one in degrees and in hundredths. |
| `S29_Sony_BT_Report31_Encoder`    | Encoder unit-test, `dualsense-bt-full` report 0x31 | The extended input encoder's byte layout for the 78-byte Sony BT vendor blob. |
| `S30_Sony_BT_Output_RoundTrip`    | Sony BT output codec, encode then decode | The output codec gives every field back unchanged. |
| `S31_Sony_Data_Driven_Coverage`   | DS4 BT and USB output codec | Every shipped Sony output block gives its fields back unchanged. |
| `S32_V135_Features_Check`         | The v1.3.5 fix set, no device | Each v1.3.5 invariant (vendor blob, versionNumber gate, output encoder) still holds. |
| `S33_Trigger_Classifier_Check`    | Trigger classifier, no device | `triggerMode` classification stays correct across every profile shape. |
| `S34_Trigger_Live_Check`          | Trigger wire fidelity end to end | What a consumer reads back matches what was submitted, through the real stack. |
| `S35_Sidewinder_Ffb_Check`        | SideWinder PID FFB end to end | The PID FFB path on a classic Microsoft force-feedback stick, and an offline run of the PID block over the USB/IP wire, with the PID State report where a descriptor declares it as an input report, and a device's own input report 0x14. |
| `S36_Axis_Addressing_Check`       | `HMAxis` / `ExtraAxes` / `AvailableAxes` / `AddAxis` | Arbitrary-axis addressing keeps its contract across the dictionary lanes. |
| `S37_Layout_Audit_Check`          | Layout schema against descriptor, no device | A profile's declared layout and its HID descriptor cannot disagree. The presentation plan of every profile (enumerator, hardware and compatible IDs, companion) changes only as `presentation-plan-changes.txt` lists. Then, with no device, every catalog report descriptor's input, output and feature lengths against hid-tools', the report and length the driver is given for each profile, and hand-made descriptors for Push and Pop, long items and the other items a walker can get wrong, and every catalog descriptor through the machine's own hidparse.sys, which HID class runs at a device's start, where only gamecube-adapter and gamecube-adapter-hid are refused, as the real adapter is, for collections with Usage 0. Last, live: genesis-nso arrives as report 0x3F and never 0x21, microsoft-designer-keyboard's raw frame as its keyboard report 0x01, beside dualshock-4-v2's unchanged 0x01, then logitech-wingman-formula-gp's 5-byte report, then ps-move's and xbox-360-flight-stick's collections, report lengths and trigger bytes against their captured descriptors. |
| `S38_Sony_BT_Axis_Role_Check`     | Sony BT axis roles | Stick and trigger roles do not swap or mis-resolve on the BT blob. |
| `S39_Foreign_Devnode_Survival`    | A foreign root devnode, and another program's software device under the `SWD\VID_054C&PID_0CE6` name a DualSense's parent has, present while a DualSense is created and disposed | The ownership guard: our sweeps never change a devnode we do not own (issue #28). |
| `S40_Xbox_Combined_Trigger`       | Xbox 360 controls against Windows' own driver, no device | Z, the axis both triggers move, goes up from 32768 with the left trigger and down with the right one, and Vx and Vy carry each trigger alone (PadForge#130). Every control of the pads, the racing wheels, the flight stick and the guitars lands in the HID report and in XInput where xusb22 puts it. |
| `S41_Xbox_Gip_Trigger_Resolver`   | GIP-side trigger resolver | The GIP buffer's trigger resolution matches the HID side. |
| `S42_Usb_Composite_Schema`        | Composite persona schema and the derived USB presentation, no device | Each composite persona matches its hardware dump, and none leaks into the UMDF2 path. Every other profile with a descriptor derives its USB device on the USB/IP backend, except the Xbox profiles that reach XInput through the XUSB companion or xinputhid, and every derived descriptor matches the golden record. The pins of a `usbConfiguration` without blobs land in their fields, and one that does not fit is refused at its path. |
| `S43_Usbip_Server_Protocol`       | USB/IP wire contract, no device | Descriptors, HID in both directions, isochronous pacing, an OUT transfer's PCM once at its arrival and once at its end, in order and with nothing more from one the host takes back, unlink handling, and stream state both with SET_INTERFACE and with only the audio traffic to go on. What the keyboards and mice of a program send when it ends with keys or buttons down: one that returns, exits or ends on an unhandled exception sends the release reports, whole and in order, before the connection ends, and one that is killed sends nothing. The program has started no process. A start of the HID function with no selection of a configuration before it is told from an ordinary start, and an interface that keeps carrying sound while SET_INTERFACE has it parked reads as open. Whether SET_INTERFACE starts a stream or only its traffic does, the stream is whole from its first transfer, holds nothing the program fed before it, and takes its times from the clock the root hub has then. |
| `S44_Usbip_Bundle_Deploy`         | The bundled transport | It is present, its hash matches the pinned SHA-256, and the deploy path refuses tampered bytes. |
| `S45_Usbip_E2E_Composite`         | A composite persona through the real USB stack | Enumeration, HID, and the audio endpoints end to end, each of the host's transfers at its arrival and at its end, with the time between the two in the output. A recording from the composite's microphone holds as much sound as it lasted, each packet carries the time it was recorded, and a WAV file made the way Sound Recorder makes one has that length. On a root hub whose bus time still comes from another filter, the packets' times are not checked until that hub next starts, and the output says so. A composite that Windows restarts, as Device Manager does, has the root hub's filter back on it within 30 s, and its sound reaches the program again. A DualSense with sound and an Xbox 360 pad are taken off five times while a program writes to them, and a device whose connection drops is plugged in again. |
| `S46_Sony_Feature_Gate`           | Sony feature reports and the VID gate | Calibration never goes degenerate on the driver lane and is the identity for 8192 per g and 16 per degree/second. Bluetooth personas end their calibration, pairing and firmware reports in a valid CRC, the DS4's Bluetooth calibration is in its own field order, and the VID gate holds (issue #64). |
| `S47_Switch2_Pro_Profile`         | Switch 2 Pro profile against its references | The reconstructed profile has not drifted from the two sources it came from. |
| `S48_Switch2_Pro_Sdl3`            | Stock SDL3 reading a Switch 2 Pro | SDL still sees it as a full gamepad, reaching the joystick layer and the mapping. |
| `S49_Sony_Extra_Buttons`          | Sony extra-button wire placement | Mic mute (0x04) and the Edge paddles and Fn buttons (0x10-0x80) stay where they belong. |
| `S50_Vr_Controller_Smoke`         | The OpenVR controller subsystem, live SteamVR | IPC protocol parity between the C# and C++ mirrors, driver registration, enumeration, hand roles, haptics. |
| `S51_Valve_Personas`              | Valve persona descriptors, no device | Descriptor sets, endpoints, declared report ids and the feature stubs Steam interrogates. |
| `S52_Valve_Wire`                  | Valve personas emitting input | Each persona puts correct frames on the wire, its sticks, triggers, trackpads, pad pressures, calibrated motion and trigger bits, reports at its declared cadence, and carries only a raw consumer's own frames. |
| `S53_Valve_Sdl`                   | Stock SDL reading a Valve persona | Enumeration, the Valve driver binding, sticks, triggers, rear buttons, trackpads, pad pressure, touch sensors and calibrated motion, and under 1 kHz, 250 Hz and 125 Hz submits the sensor time SDL credits each report matches the time between reports at the HID layer. |
| `S54_Valve_Steam`                 | The Steam client claiming a Valve persona | Steam claims it, classifies it as the right model, and keeps it. A second Deck and a second 2026 controller each get their own config set, and Steam drives the Deck's haptics. |
| `S55_Valve_Multi`                 | Three Valve models at once, and two of one | Personas coexist, and the per-instance identity holds. |
| `S56_Valve_Raw_Path`              | The Triton raw path | Frames land on the declared report id instead of falling back to the lizard-mode layout. |
| `S57_Xusb_Wgi_Single`             | One XUSB pad through WGI | Windows.Gaming.Input lists exactly one Gamepad for an Xbox 360 pad, whose HID device stands below its XUSB companion as a real pad's stands below its XUSB device, and a program that listens for HID devices hears it arrive once. The same holds while another program has the new pad open. In thirty quick create-and-dispose cycles under one identity key, no XInput slot reads connected again after Dispose returns. |
| `S58_Identity_Derivation`         | Identity key derivation, no device (issue #60) | The default key reproduces the index-shaped ids, a consumer key derives deterministic collision-free ids, and persona serials derive as documented. The 0xCA rival scan on recorded device trees: a parent on the identity's ParentIdPrefix, or with its token, under any ROOT enumerator this release or an earlier one creates parents under (`HIDClass`, every `VID_xxxx&PID_yyyy&IG_00`) is removed, refused when its owner runs, and left alone with the create refused when HIDMaestro does not own it. The parent an earlier release made for a plain Bluetooth profile under `ROOT`, 2.4.2 for a mouse and 2.4.2 or 2.4.3 for the others, and this version's under `SWD` give their HID children one path, so the scan treats the first as a rival of the second. Every enumerator a catalog profile's plan makes a parent under is walked by the full cleanup's Device Parameters and HID orphan phases. A ROOT parent whose identity's child path holds a record left without its driver takes the next prefix of its identity whose path holds none, `1&hash&1` to `1&hash&3`, and keeps its own when all four paths hold one. No prefix or alternate of 16 indexes and 20,000 keys belongs to two tokens, and once a parent's record is gone the sweep owns each index's and each recorded token's alternates up to the third. |
| `S59_Identity_Battery`            | One controller per family across five lives (issue #60) | Parent id, ParentIdPrefix, ContainerId, HID children, interface paths, DirectInput GUID, SDL3 path and USB serial stay identical across every life. Also empty shells, two pads of one VID/PID overlapping, and a profile change at one key. |
| `S60_Xusb_Battery`                | The XUSB battery reply on xbox-360-wired (issue #61) | The four bytes position by position, the LED reply's own version word, what `XInputGetBatteryInformation` hands a caller, and SDL's power-state mapping over those values. |
| `S61_Driver_Catalog`              | Driver catalogs for both architectures, no device (issue #63) | The SDK's own catalog writer and signer on the x64 and ARM64 driver packages and a WinUSB package: each catalog read back with the probe's own ASN.1 reader, compared with Inf2Cat's element for element where the WDK is installed, and each signature compared with signtool's byte for byte where the Windows SDK is installed and verified by WinVerifyTrust. A changed INF, a changed HWID and a missing certificate are caught. |
| `S62_Valve_Firmware`              | steam-controller-2 against Steam's firmware updater (issue #62) | Steam's own `hardwareupdater.exe` enumerates the persona with the build its config names and does not offer it an update. The same persona answering with the v1.9.0 capture is offered one, in the same run. Skips without a Steam install. |
| `S63_Ds4_Report`                  | DualShock 4 reports against SDL and Linux (issue #64) | All five DS4 maps put every field where SDL's `PS4StatePacket_t` and Linux's `dualshock4_input_report_common` read it, with the Bluetooth flag and CRC, battery and cable bits, the touch report and an advancing sensor timestamp. The live Bluetooth persona sends report 0x11 once armed, and stock SDL3 keeps reading it after arming the persona itself, with 1 g and no rotation at rest and a near-zero trigger read as released. Skips the SDL part without the stock SDL3 build. |
| `S64_Ds3_Sixaxis`                 | The DualShock 3 with pressure-sensitive buttons (PadForge discussion 476) | `dualshock-3-full` presents the form sixaxis.sys and DsHidMini's SXS mode present. Its native report matches the offsets SDL, Linux and RPCS3 read, including the twelve pressure bytes and the motion RPCS3 derives from a DS4. The live persona's joystick report and report 0 feature reply match DsHidMini's conversions, RPCS3's read sequence and output reports work, and stock SDL3 with PCSX2's sixaxis hint opens a PS3 controller with 16 axes and 11 buttons and reads every pressure axis. The native-descriptor `dualshock-3` decodes the output report 0x01 a host writes through `WriteFile` and `HidD_SetOutputReport` onto `OutputDecoded` (issue #65). It sends its native input report 0x01 whole (issue #78): each HMButton bit alone, each hat direction, the triggers at four values and the right stick at its corner give, offline through the codec and live through `ReadFile`, the bytes SDL's PS3 driver, hid-sony.c and DsHidMini read, with the D-pad as buttons 4 to 7, L2 and R2 at bytes 18 and 19 with their buttons, and the pressure bytes. Its `buttonMap` puts each bit on the same button in a report built from the descriptor. Skips the SDL part without the stock SDL3 build. |
| `S65_Switch2_Composite`           | The Switch 2 Pro Controller with motion (issue #66) | `switch2-pro-controller-composite` against a link-layer capture of a console driving a real pad: both descriptors, the Microsoft OS 1.0 requests, silence until command 03/0D, the command table, the flash image, one report every 4 ms, reports 0x09 and 0x05 and the motion gate, with the probe in the driver's place. The live persona comes up with HidUsb on interface 0 and WinUSB on interface 1 from its own descriptors, answers over WinUSB and decodes rumble. SDL3 with libusb opens it as a Nintendo Switch Pro Controller and reads 1 g and 100 deg/s back within 1 percent on every axis. Two personas each answer their own handle. Steam adds it and keeps reading its 250 reports a second. The SDL parts need the sibling `SDL3-build/build-unfiltered` build, which is PadForge's SDL fork compiled with libusb and with its HIDMaestro device filter off, and the Steam part needs a Steam install. Each skips without its dependency. |
| `S66_Registry_Ownership`          | Registry keys a virtual shares with real devices (foundation-sunshine #1138) | A real pad's joy.cpl OEM key (OEMName, OEMData, an Axes subkey) under an identity a virtual uses, OEM keys of pads the run never creates under the vendor prefixes the cleanup once deleted wholesale in HKLM and HKCU, a vendor's GameInput mapping, and a control key outside those prefixes all read back as planted after virtuals of the same identities are created and disposed, `RemoveAllVirtualControllers` runs and a fresh context starts. A GameInput table written the way v1.11.0 wrote it is removed. A pad built in code holds its table while it lives, shares it with a second pad and drops it with the last one. `HMOemNameOverride` claimed before or after a live virtual and released in either order leaves the original `OEMName`. A create of a profile whose `replacesJoystickNames` lists the per-user `OEMName` an earlier release wrote deletes that value alone and writes the profile's `joystickName` to HKLM, while a per-user name the list does not hold and a listed name an `HMOemNameOverride` holds stay, and nothing is put back after the dispose. A consumer killed with its virtual alive has its writes undone by the next consumer's first create. A second run, `--usb-ledger`, follows a USB/IP persona: the usbflags value Windows keeps for its identity is put back as it was, and every device record it caused is named in its owner record and removed by that name. |
| `S67_Wgi_Mapping`                 | What WGI reads from a virtual pad (foundation-sunshine #1056) | With the XUSB Xbox 360 pad as the same-window positive control, read correctly at rest and on every control. On USB/IP, where Windows' own xusb22 drives the pad and WGI gives the probe's process no reading of it, WGI must list it as a Gamepad and XInput must read the feed, and the pads after it are WGI's control. A DualSense stays a RawGameController with no GameInput key, as a real one does. Where GameInput has written HapticFeedback = DS5 to its key for 054C:0CE6, Windows.Gaming.Input lists no DualSense, real or virtual (microsoftconnect/GameInput #61), and the two listing checks are skipped. A DualShock 4 v1 reads correctly at rest and on every control through the mapping Windows ships for it. A game pad built in code with the one shape the table fits holds the table while it lives, reads correctly through it and drops it on dispose. A joystick built in code gets neither. |
| `S68_Vr_Driver_Conflict`          | A foreign OpenVR driver under HIDMaestro's driver name | `HMVR.FindDriverNameConflicts` lists another driver folder registered under `hidmaestro` in the user's OpenVR path registry or SteamVR's drivers folder, and never HIDMaestro's own. The probe points `VR_PATHREG_OVERRIDE` at a registry file of its own, so the real one is never read or written. Elevated, an unregister on a machine with no `HKLM\SOFTWARE\HIDMaestro` makes no key, and the run leaves that key as it found it. Needs neither SteamVR nor elevation. |
| `S69_Kbm_Descriptors`             | Keyboard and mouse descriptors and packers, no device (issue #67) | `HidDescriptorBuilder` recipes that worked before v1.12.0 build the same bytes, pinned against what v1.11.0 built. The Mouse, Keyboard, KeyboardNkro, ConsumerControl and VendorButtons starters and the guards on combining them. The packers against bytes worked out by hand from each descriptor, relative movement split across reports, ErrorRollOver, extra buttons in a second collection and LED decoding. Every catalog keyboard and mouse parses, packs, reads back and fits the 80-byte extended lane. |
| `S70_Kbm_Raw_Input`               | Keyboards and mice through Raw Input (issues #67 and #81) | Four mice with one VID and PID are four Raw Input devices with four paths, and each identity key gets its own path back when the four are created again in reverse order. A 600-report burst and four threads at 250 Hz lose no counts. An absolute mouse arrives flagged `MOUSE_MOVE_ABSOLUTE`, and buttons six and eight arrive through the vendor collection. Two keyboards, one without report IDs and one with Report ID 2, each hold the LED state Windows sent on arrival, and a Scroll Lock pressed on one reaches both as the new state, then is restored. A consumer usage arrives as a HID report. An output or feature report written through `HidD_SetFeature`, `HidD_SetOutputReport` and `WriteFile` reaches `OutputReceived` split at its first byte, with and without report IDs. Every catalog keyboard and mouse starts as its kind, acknowledges delivery and sits in a container of its own, which on USB/IP is read from the USB device on the controller's port. A mouse's left click arrives with no key before it, 100 ms after K, 100 ms after Space and while K is held, three times each, while low-level hooks hold the button and both keys so that no program gets them. On UMDF2 a mouse made under `ROOT`, in the computer's own container, is the control: the output says whether it lost its clicks after K, and where it kept them the click checks prove nothing on that PC. A click it makes with no key before it is made again when someone types on the PC meanwhile. Also on UMDF2, one identity turns from a mouse into a DualShock 4, a Bluetooth mouse, an Xbox 360 controller and the first mouse again, and at each step only the new device is present. `Dispose` with a key held sends it up first, and on UMDF2 a consumer killed while holding F24, mouse button 6 and an absolute pointer leaves both released and the pointer where it was. On USB/IP the three devices leave with the consumer, and nothing arrives after them. On both no process stays beside the consumer. The cleanup after it removes all three of that consumer's devices, the keyboard included, which Windows will not disable. A consumer that exits with F24 held and disposes nothing, and one that ends on an unhandled exception, let it go before the keyboard goes, and a second thread that still submits the key does not press it again, on both backends. Moves the cursor and puts it back. In any session, a disposed keyboard delivers its release frame before the device goes, and with a desktop F24 is up in Windows after each of eight disposals, held until then or let go right before, after a context disposes three such keyboards together, and after the program's own `Everything` sweep removes one while a thread still submits the key. |
| `S71_Coexistence`                 | Programs that embed HIDMaestro, side by side (coexist_check sections A to H and J to Z) | Two keyless programs get their own transport indices and identities, and each device carries only its own program's input. A create of an identity key a live program holds throws `HMResourceInUseException` and leaves the holder's devices untouched. A second program's `InstallDriver` and create leave the first program's devnodes, XInput slot, WGI and Raw Input entries and frame gaps as they were. A killed program's devices go at the next sweep while a live program's stay. A program that has already swept creates another kind of controller under a killed program's key, for ten pairs: the old devices go first, the new controller takes their transport index, and its disposal leaves no device of the key. XInput reads a wireless Xbox 360 pad made over a wired one as wireless, and a create of an Xbox 360 pad writes the filter `xinputhid` on no record. A killed program's Xbox Series Bluetooth pad that the probe still has open is made again by a create of the same pad under its key, and the new pad answers HID calls and XInput. Peers built on v1.12.0 and v1.11.0 run beside this release through each branch of the install policy. A v1.12.0 program's create sets its own driver up and can write the filter `xinputhid` on other controllers' records. The program of a running controller takes it off again, so a program that starts then lists a DualShock 4, an Xbox 360 pad and a wired Xbox Series pad in Windows.Gaming.Input and GameInput as before. The next create over a record an earlier life left takes it off too and installs this release's driver again. Also: two `InstallDriver` calls at once on a machine without the driver, two programs' USB/IP composites, records a killed program left, sweeps and the exit handler beside running programs and a create in flight, a running v1.12.0 program's later creates, deploys against other programs' creates and the public `DriverBuilder` steps, machine-wide names a program that is not elevated creates first, the driver's StopEvent and OutputEvent, and transport and WinUSB work under their locks. Each program is a peer process, and the older releases are built against their own HIDMaestro.Core.dll. |
| `S72_Protected_Staging`           | Staging of everything the SDK runs elevated (coexist_check section I) | The driver payload and `hmswd.exe` stage under `%ProgramFiles%\HIDMaestro\Staging` in directories only Administrators and SYSTEM can write, and nothing is left in `%TEMP%`. A `%ProgramFiles%\HIDMaestro` with a wrong ACL is reset in place when Administrators or SYSTEM own it, and refused when another program does. A staged tool overwritten with other bytes of the same length is restored from the embedded copy, a directory replaced by a link is moved aside, and a deploy prunes the staging of versions no running program uses and never what another build's program reaches while the prune runs. |
| `S73_Usbip_Clean_Install`         | usbip-win2's host controller installed, used and removed with no vendor installer, in Windows Sandbox started without a window | The first sandbox: a composite create installs the host controller from the package the SDK carries. The result is one `ROOT\USBIP_WIN2\UDE` devnode with HIDMaestro's stamp, the package in the driver store, and an install record naming the devnode, its owner token and the package's DriverVer. HIDMaestro's service `HIDMaestroUsbipFilter` holds the pinned `usbip2_filter.sys`, runs on that host controller's root hub and is listed on no other. No usbip2_filter package or service, Apps entry, program folder, task, shortcut or KMDF debug value is left. A planted usbip-win2 uninstall entry is left as it was, and its uninstaller never runs. When two programs create their first composites at the same moment, the host controller is installed once. S45's and S65's probes then run over that install, with that filter on the root hub. S45's microphone energy check is a skip there, since the sandbox's audio engine silences every stream. Eight further sandboxes, five on ARM64, each start with a different profile as the first game controller its Windows ever installs: on `Usbip` a plain HID pad, the XUSB function, the GIP function and two Bluetooth Xbox pads, and on x64 a plain HID pad, an xinputhid pad and the XUSB companion on `Umdf2`. Windows starts that first controller's HID collection before it can install it and restarts it at the install. `first_create_check` checks that Windows logged the first install, that the devnodes and HID handles the create handed back stay as they are for four seconds, that a plain pad's read keeps delivering reports, and that an XInput pad holds its slot at the return and on every read after. The last sandbox runs the usbip-win2 part of a full removal. When a driver install binds after its timeout, the next create records the package, unless the record names another DriverVer (another date or another version) or usbip-win2's Apps entry changed since. When another release's package is forced onto HIDMaestro's devnode, neither the next create nor the record update after a move records it, and a default removal keeps the devnode and the package. That package is usbip-win2 0.9.8.0, which the probe's build fetches and checks against `ForeignUsbipPackage.json`. An install cut short before its driver install leaves a driverless devnode, which a default removal takes with its record. Without a record, or with one a program on another pin wrote, the next install finishes the same devnode, and the record then carries this release's DriverVer. When the record is lost and the next install writes it again beside a user's identical package, a default removal keeps that package. R1 to R4: a preview changes nothing, a removal the record proves takes everything, and a reinstall works. An install no record proves is kept, taken when usbip-win2 is included, and refused while another program that uses usbip-win2 is installed. A host controller used since Windows started is kept until a restart, with its persona's records. A held file or folder under usbip-win2's folders, or its held link on the Public desktop, fails the removal with nothing queued for the next start, and the next removal takes it. Five more sandboxes each start on a host controller of an older usbip-win2 that has carried no device since Windows started, and a program's first `CreateController` of a USB/IP profile moves it to the pinned release. On 0.9.8.0 and on 0.9.7.5, which the build fetches and checks against `LegacyUsbipPackage.json`, that create and a second one work, a HID read of each controller returns the submitted state, the driver that answers and the image in the kernel are the pinned release's, and the older package leaves the driver store. Two programs whose creates come at the same moment move it once. While another program holds the host controller open the way usbip-win2's own window does, every create works through the older driver, which stays whole. On a host controller whose move Windows refused before, a create fails and names the program that holds it open, and once that one has ended the same program's next create finishes the move. The host part never loads HIDMaestro.Core.dll, so the probes that run beside it do not skip. Skips where Windows Sandbox is not available. The battery starts it before S01 and collects its result at its slot, since a sandbox is a machine of its own. Its fifteen sandboxes, twelve on ARM64, run one after the other. |
| `S74_NativeAot_Smoke`             | HIDMaestro.Core in a NativeAOT app | The whole catalog loads, the driver installs, `dualshock-4-v2` on the UMDF2 driver and `dualsense-composite` on USB/IP each deliver the submitted state to a HID read and raise `OutputReceived` for an output report, and both go away on dispose. Delivery is judged on content, against a neutral window. |
| `S75_SingleFile_Smoke`            | HIDMaestro.Core in a trimmed, self-contained, single-file app | The S74 checks in the other kind of app. |
| `S76_Json_Parity`                 | Source-generated JSON, no device | Every embedded profile reads into the same objects v1.12.0's reflection-based reading built. Also fails when an enum the JSON contract reaches has no converter, or a model type has no generated metadata. |
| `S77_Pnp_Notify`                  | PnP notifications reach the SDK's create and dispose waits | First, with no device, feeds the removal test and the registration gate recorded sequences through the SDK's hooks, and fails when either answers before the DEVICEINSTANCEREMOVED notification and the PHANTOM record's removal, or a locate cancels a removal. It also checks the PnP lock's bounds during the exit and that no devnode change is made outside the lock except the listed ones. A create removes what a closed program left under its key before it makes a device, and when one of those cannot be removed it is refused and gives its key back. A software device whose close fails is not waited for: the create's error gives the reason, a sweep hands the device to its retry, and a dispose keeps the key until a later create finds the device gone. A device on a transport index that a running v1.12.0 program holds is left alone. So is a device whose record has the index of the controller being disposed of but whose identity another controller holds. Then counts the events the SDK's waits receive, inside its own callback and by filter kind, while a plain HID controller is created and disposed, and requires every removal of a DualShock 4, an Xbox 360 wired and an Xbox Series BT dispose to end with its devnode gone, and each devnode in the tree when its removal test started to leave on DEVICEINSTANCEREMOVED. A HID child removed with its parent counts on the parent's notification, and a registration held open through each dispose fails the run when a child's own notification comes after the removal let the PnP lock go. A stand-in for hmswd.exe (swd_bound_check) shows, with no device, that a software device's create and remove wait for the helper by the steps it prints, up to the SDK's bound to reach its close and 8 s for the close, run it once, and name why they failed, with the HRESULT, and that the deploy's pnputil adds get Windows' device installation time-out and fail when stopped. The removal of HIDMaestro's packages waits for this program's cleanup of removed devices' records, and runs a delete again when a record went during it. The wait for the driver hosts of removed devices, before a package goes, has one limit of 10 s for all of them, on a clock of the check's own. Then, on UMDF2, a controller is disposed while a second handle keeps its HID child open, once with a holder that never reads and once with one that closes at its read error, each as the software device it is and under `ROOT`, where 2.4.3 made it and a touchscreen's parent still is. The device must go, and the next create at its identity must start. A create of the software device must start while the handle is still open too. An Xbox 360 pad meets the same two holders, and both of its software devices must go. Next a program that has an Xbox 360 pad is killed, in half of the cases while another program has the pad's HID device open, and a sweep or the next create under its key takes the pad down. The HID parent must leave by its own close, before the XUSB companion above it, and must not come back beside the next pad. A wired Xbox Series pad goes the same way where it has the device with the setup class. Then six pads are created and disposed of twice each while Windows' own device events are read: an Xbox 360 pad, a wired Xbox Series pad and one over Bluetooth, and a DualShock 4 over USB, over Bluetooth and without a product string. A `Dispose` must remove each device of a pad once and start none again. Last, a pad is disposed of beside a running pad whose records have the same index, as they can for a moment while a create brings that pad back on another index: an Xbox 360 pad, a wired Xbox Series pad and one over Bluetooth. Every device of the running pad must stay started. |
| `S78_Build_Info`                  | What a build of the SDK carries | The release build carries the driver and the USB/IP transport for x64 and ARM64 and the OpenVR driver, its four INFs carry one DriverVer stamp, and it carries no tool from a Windows kit. A variant built with `HMSkipArm64` and `HMSkipUsbip` embeds nothing stale, refuses what it lacks before any machine-wide step, and still runs a UMDF2 controller on x64. |
| `S79_GameCube_Descriptors`        | The Wii U GameCube adapter persona's bytes | Every catalog profile compiles as a device model, and copies of the persona with one mistake each are refused before anything machine-wide with a message naming the profile, the JSON path and the limit. The three 057E:0337 profiles carry the corrected descriptors and one Full. The persona's descriptors are a real WUP-028's as it serves them, as Windows enumerates them before any driver loads, and as libusb reads them through WinUSB. |
| `S80_GameCube_Protocol`           | The adapter's protocol through WinUSB | SET_PROTOCOL, no input before 0x13, each port's input, connection and rumble apart from the others, the origins, stalls and ignored commands, SET_REPORT as one command, GET_REPORT, 0x15 and the port reset, and the 8 ms and 1 ms report rates. Also runs the generic port and protocol model in process on exact clock ticks. |
| `S81_GameCube_WinUsb`             | `BindWinUsb` on one virtual adapter and no real one | The package ranks below input.inf, a second adapter stays on input.inf, and the bound devnode carries no reinstall flag. Dispose, and the reclaim after a killed program, flag the instance once its devnode is gone, so the next adapter on it installs by rank. An adapter arrives before the reclaim and after it. The package is the x64 path. On a machine that refuses HIDMaestro's driver package the binding comes from the Microsoft OS descriptors the persona serves, and on x64 `--os-descriptors` runs that path after the package sections. A controller disposed while its device is unplugged for that binding ends the bind, and nothing is plugged in after it. |
| `S82_GameCube_Dolphin`            | Dolphin and Slippi | Their own adapter code, compiled unmodified with the libusb each pins, reads all four ports, sends rumble to each wired port alone and none to a WaveBird, and sees a port leave and return. Measures submit-to-read latency and the delivered report rate at 8 ms and 1 ms. |
| `S83_GameCube_Sdl`                | SDL | The official SDL3 3.4.18 lists nothing for the adapter beside a DualShock 4 it lists. SDL 3.4.18 built with libusb lists one gamepad per port with SDL's mapping, refuses rumble on a WaveBird and without rumble power, and sends each port's rumble to that port. Measures latency and the report rate as S82 does. |
| `S84_Perf_Budget`                 | No submit path allocates | `SubmitState` and `SubmitRawReport` on a DualShock 4, `SubmitState` on an Xbox 360, `SubmitKeyboard`, `SubmitMouse`, and a GameCube adapter port's `SubmitState` and the controller's, each called thousands of times on a live controller. A USB/IP device's frames on its three send paths, a DualSense composite's output and audio transfers, and the control requests a host sends a DualSense and a Switch 2 Pro composite, answered or stalled, allocate nothing in the median run. With an Xbox 360 up, the census finds what the configuration manager lists: on UMDF2 the pad's two devnodes among them, on USB/IP none of the pad's, since a USB device Windows' own drivers own has no devnode of HIDMaestro's. |
| `S85_Handler_Isolation`           | An exception an event handler throws stops nothing else | A throwing handler ahead of a counting one on `OutputReceived`, `OutputDecoded` and `KeyboardLedsChanged`: the counting handler gets every event, the keyboard's LED state follows Scroll Lock, and a Bluetooth DualSense still switches to report 0x31. A handler still running when Dispose's join gives up meets nothing Dispose released, and a handler that disposes its own controller does not wait for its own thread. Offline, a `DisposeControllersInParallel` callback that throws for each of 256 controllers, or for a set of one, still has every controller disposed and comes out as one `AggregateException`. |
| `S87_Interop_Decl`                | Interop declarations and the method names in the SDK's text | No `DllImport` is left, `SetupDiGetClassDevsW` takes its Enumerator as a pointer, and every method a message or XML doc names exists as written. 33 string-form fixtures check the argument counter. The live run reads each XInput slot of an Xbox 360 persona through the SDK's `XInputGetState` declaration and through xinput.h's, which must agree with a slot connected, then disposes it and runs the phantom sweep, which must remove at least the record the dispose leaves. On USB/IP the pad's USB device must leave the tree within 5 s and the sweep must leave its USB record, which a dispose keeps for the identity's next life. There is no S86. |
| `S88_Device_Shortcut`             | No device shortcut in the SDK or the drivers | No declared name, file name or string carries a device or vendor word from the catalog outside the probe's allowed names, no vendor or product ID is compared, switched on or assigned in any form, no device name is searched, no profile field set by one catalog profile alone is read, and no region of the 24 device regions and the default device's five is left in a driver source. It failed by design until the last device code became profile data, and passes at 2.0.0. Offline |
| `S89_Device_Oracle`               | The device code gives the bytes it gave before the conversion | Replays nine recorded cases, the submit and decode paths, the packers, the Switch 2 Pro responder, the USB/IP feature answers, the UMDF2 driver and companion compiled natively, and the physical descriptors of the reference clones, and passes a difference only when `changes.txt` lists it with its lane and reason. Beside the submit case it gives every catalog profile, in the form each backend presents, and a copy of each of the 22 Xbox pads with a descriptor from `HidDescriptorBuilder`, its D-pad in the four ways a state can give it, `Hat`, `HatDegrees`, `HatHundredths` and `HatRaw`. The four have to give the same reports, also between two directions, and an angle that is no number has to give rest (`hat-contract`, 268 profiles in 282 forms). It also moves each stick and each trigger alone, and the others have to stay at rest (`slot-contract`, 2,206 moves on 206 profiles). Offline |
| `S90_Arith_Roundtrip`             | Every raw value comes back | Every raw value of every catalog conversion, normalized three ways, returns through the SDK's own code. A NaN writes the rest, an unwritten stick rests at its center, and the rounding matches `Math.Round`. Offline. Its `diff` mode holds every float in [0, 1] to the design note's table, in about 10 seconds |
| `S91_Vendor_Blob_Golden`          | Vendor-blob reports against golden bytes | Every Sony, Valve and Nintendo vendor-blob report encodes and decodes to its golden SHA-256, and the codec vocabulary refuses the removed `ds3-battery` type, a missing `max` or `invert`, and parameters an output field ignores. Offline |
| `S92_Profile_Model`               | Profiles and device models as data, no device | The catalog and a user's directory load strictly: every defect a file can carry is refused at its JSON path and listed in `HMContext.ProfileLoadIssues`, a create and a build meet `HMProfileException` for a bad profile, and the catalog files of every earlier v1.x tag load but for the removed spellings. Answer tables, value sources and patches, model resolution by name and by identity (no catalog profile takes a group from an identity default), the SDK's half of the version contract, the HID device's attributes a profile gives (`hidPid`, `hidVersionNumber`, `hidProductString`) reaching the driver's values, their copy rule and the forms that drop them, the 2.0.0 deploy floor and its policy, the start wait's hold of a failed start while Windows has a device installation pending or the device settles after a start it refused itself, a USB/IP create that fails with the driver package's name when that package binds the device as a composite and its HID interface fails its start, the last step of a UMDF2 create, which waits out an install that restarts a later HID collection and waits for nothing when none is pending, and `FromProfile`'s whole copy. Offline |
| `S93_Contract_Live`               | The version contract on the live driver | A fresh-token controller's driver reads its index from the identity entry before its first start, for a plain HID device and an xinputhid pad, a device without report IDs answers its message after HID class's leading 0, and each catalog profile with a model, read back by `HMDeviceExtractor`, names the model its identity gives it, and created on the same index answers each feature report as the device did. ps3-remote, tinyusb-generic-gamepad and nacon-bigben-ps4 start, and a create whose descriptor Windows' parser refuses fails with problem code 10 and removes the device it made. Live, elevated |
| `S94_Program_Equivalence`         | Every report program three ways | Each catalog program, decoder and layout set through its generated kernel, the interpreter and a naive evaluator written from the design note, on random states and recorded inputs, a seeded corpus of 1,000 random programs, the negative corpus and planted defects, every validation rule with its JSON path, under the JIT and NativeAOT, where every catalog program must bind its generated kernel. Offline |
| `S95_Protocol_Engine`             | The protocol engine and the device clock | Conditions, matches, register stores, memory, bitmap and prefix replies, bulk replies in read-sized chunks, the overflow rules, GET_REPORT of the layout that would go out, counters, no allocation per command, reply or report, a program's frame that waits for the reply before it, the Triton's IMU register, the clock's grid under each missed-tick rule, and the idle repeat's period, condition and timestamps. Offline |
| `S96_Capture_Fidelity`            | Catalog data and driver text against their sources | The INF comments are ASCII, the Xbox 360 profiles carry a real pad's manufacturer string, and xbox-360-flight-stick and ps-move carry their captured descriptors, with the Move's controls, battery and motion where psmoveapi and RPCS3 read them. Offline |
| `S97_Switch_Family`               | A second device on the Switch Pro's mechanisms | `joycon-l-proof`, a Joy-Con (L) built from `switch-pro`'s protocol, state block and report programs, loads, answers SDL's Joy-Con open with nxbt's device info, and its 0x3F stick hat follows dekuNukem's grid in all eight directions and reads centered inside its dead zone. Offline |
| `S98_Switch_Pro_Protocol`         | The Switch Pro's protocol, as SDL3 drives it over Bluetooth | Over raw HID under the real Bluetooth descriptor, the init SDL3's `HIDAPI_DriverSwitch` runs (device info, stick and IMU calibration, vibration, input mode) gets a real pad's answers, the 0x30 stream runs, input and IMU arrive as submitted, rumble decodes, and the USB-only 0x80 family answers nothing, as on a real Bluetooth pad. Live, elevated |
| `S99_Switch_Descriptor_Idle`      | The Switch Pro before its handshake | The idle stream is the real pad's 12-byte 0x3F simple-mode report, the one report DirectInput can parse through the Bluetooth descriptor, and the first 0x01 subcommand switches the stream to the 49-byte 0x30. Live, elevated |
| `S100_Switch_Pro_Sdl3`            | The Switch Pro through real SDL3 | SDL3's `HIDAPI_DriverSwitch`, from the unfiltered SDL3 build beside the repository, opens the virtual pad, completes init, reads calibrated sticks and buttons, and reports gyro and accel through `SDL_GetGamepadSensorData`. Prints `[SKIP]` where no SDL3 build is beside the repository. Live, elevated |
| `S101_Uninstall`                  | Removing HIDMaestro: `HIDMaestroUninstall.exe` and `HMUninstall` | Every machine: the tool's `--preview --json` and `HMUninstall.Preview` change nothing against a snapshot of devices, packages, the certificate, registry keys and files, and the preview lists every HIDMaestro package the snapshot finds in the driver store and in both registry hives of Windows' driver database. Where Windows Sandbox exists, the real removal runs inside it, started after S73 and collected at this slot: the desktop link usbip-win2's installer leaves is removed from the Public profile. With a program running that holds six controllers (a composite and two mice among them), an OEM name override and the OpenVR registration, the tool exits 2, names it and changes nothing. Once it is killed, the removal leaves no device record, package, certificate, private key, registry key or folder, puts the OEM targets back, puts GameInputSvc back to starting on demand with its start triggers after the first create set it to start automatically and recorded the type it had, takes the OpenVR registration, names each driver package it removed, takes the `DeviceOverrides` keys of earlier releases and leaves other programs' keys there, restarts no USB root hub, keeps a `%TEMP%` that is a junction and its target's file, and deletes a junction under a HIDMaestro name as a link. Where the removal keeps the USB/IP host controller because it carried a device since Windows started, it notes that use for the rest of the Windows session, and a preview after it keeps the host controller for the same reason though the device records are gone. With the removal held at the driver deploy lock, a program that installs and one that creates from two threads at once both wait at the removal gate, hold no owner record and have installed and created nothing until the lock goes, and do not block the removal. Each install and create then returns with the removal's lock free, and both programs keep their controllers. The installing program calls back into the gate from the gate's own wait, and the call returns. A running program that only set an OEM name override, registered the OpenVR driver or installed the USB/IP transport blocks a removal, and one that asked for the OpenVR registration with no SteamVR present does not. A junction at `%ProgramData%\HIDMaestro` goes as a link with its target's file kept. A program removes HIDMaestro in its own process with its controller open, then installs and creates again. A file held open under `%ProgramFiles%\HIDMaestro` waits for the next start and one under `%ProgramData%\HIDMaestro` stays, reported failed. OEM override records older than 2.0.1, or set from another account, keep what they cannot prove. A record as 2.0.0 wrote it gets no write to this account's hive from a Set or a Clear unless that hive holds its label, and one whose label it holds is taken over by a Set and put back by a removal. With `HIDMAESTRO_UNINSTALL_FIXTURE=1` on a machine without Windows Sandbox: the real removal, a clean read of the machine, and a reinstall with one controller created and disposed. The sandbox part skips where `wsb.exe` is missing, and the fixture part where Windows Sandbox exists or the variable is not 1. Live, elevated |
| `S102_Loop_Containment`           | The SDK's loops on a pass that fails | The device clock, the protocol host's tick, the USB/IP input and audio pumps, the audio event thread, the server's accept loop, a connection that ends on the server's own exception, the VR haptic reader and the output reader each outlive a failing pass, wait between passes, log the failures at powers of two and the end of the episode, and cost under 5% of a spinning thread's cycles. A protocol clock period under 0.125 ms is refused, and the audio pump with no waitable timer sleeps instead of spinning. Each case runs in a child process. Offline |
| `S103_Sinput_Persona`             | The SInput personas, against SDL's SInput driver | Over raw HID, on a controller with a nonzero index, `sinput` answers SDL's features command (output report 0x03, command 0x02) with the issue's 64-byte input report 0x02, SINPUT-LIB-HID's layout with OpenPuck's one finger per touchpad, and `joypad-steam-input` with joypad-os's bytes 0 to 19 and a serial of its own, the last serial byte the controller's index. Data-only frames arrive as report 0x01. Type 2 haptics decode to `leftMotor` and `rightMotor`, type 1 on `sinput` to the louder amplitude's high byte per side, and RGB on `joypad-steam-input` to `lightbarRed`, `lightbarGreen` and `lightbarBlue`. The features command, a player LED write, RGB on `sinput` and type 1 on `joypad-steam-input` decode nothing. With 20 raw frames 0.1 ms apart after each of 100 features commands, every command gets its reply. The unfiltered SDL3 build of PadForge's fork, its revision stamped, then opens two `sinput` pads: their name, standard type, a serial each, accelerometer and gyroscope, two touchpads, rumble without player LED or RGB capabilities, South and the left stick from a submitted frame, rumble decoded on its own pad, a refused color, and no player LED or color on the wire. Then two `joypad-steam-input` pads: their name, a serial each, no sensors and no touchpads, rumble, player LED and RGB capabilities, South and the left stick, rumble and a color decoded on their own pad, and on the wire the features command, each pad's player number, haptics and the color. [SKIP] for the SDL part without that build. Live, elevated |
| `S104_Driver_Signing`             | Whether Windows installs HIDMaestro's driver package, and which backend a create resolves to | The decision over its inputs: the code integrity options the test machines read, the four states the ARM64 Surface was measured in on 2026-11-18, and each condition taken away in turn. The machine rule for `Auto` over the build's payloads and the verdict, a create's resolution over the profile's data and the request, the process override, and the neutral `HMDriverSigningException` of an explicit `Umdf2` request on a refusing machine of the probe's own. On this machine, the verdict agrees with the probe's own read of `SystemCodeIntegrityInformation`, `MachineBackend` with the rule, and `IsDriverInstalled` with the backend it answers for. Windows' own answer (`WinVerifyTrust`) for HIDMaestro's installed catalog and for a catalog of Windows itself, without and with `WTD_CODE_INTEGRITY_DRIVER_MODE`, and for a catalog signed as HIDMaestro signs, with a certificate of the probe's own that it removes. On a machine whose Windows refuses the package and that holds none, an explicit `Umdf2` request throws and writes no certificate, package or payload record, and a program that names no backend installs the USB/IP host controller and creates a controller on it. That part skips where Windows installs the driver and runs on the ARM64 Surface. The certificate part and the last part need elevation, and the last creates a device, under the battery's bench lock. Live, elevated |
| `S105_Xusb_Persona`               | The Xbox 360 profiles on USB/IP, under Windows' own XUSB driver | The ten profiles whose `xinput.via` is `xusbCompanion` present XUSB functions on the USB/IP backend, model data in `profiles/models/xusb-companion.json`. Offline: each function's descriptors against the retail dumps (a wired pad's four interfaces with the profile's subtype, and for `xbox-360-wireless` the 045E:0719 receiver's eight), the subtype against the UMDF2 companion's answer, a revision the profile names in bytes 12 and 13 of a wired pad's device descriptor, the input report's XInput state against the companion's for 20,000 states, the output rules, the compatible ID XUSB10 (XUSB20 for a receiver) for an identity `xusb22.inf` does not list by hardware ID, and the identities `xinputhid.inf` and `dc1-controller.inf` bind refused at load, a receiver's `xinput.information` among them. On each of the 17 profiles with an XUSB companion on the UMDF2 driver, 4,000 random states sent as raw frames give the companion the bytes `SubmitState` gave it. On the wire, a USB/IP client as the host reads both functions' descriptors and strings, the receiver's `08 80`, link control packet, with a revision the profile names in byte 15, and battery status and its answers to connection requests, the input reports from interrupt IN, and writes rumble and LED requests, which reach the output ring as the companion's 5-byte XInput packets. Live, for `xbox-360-wired` and `xbox-360-wireless` on USB/IP: the devnode starts under the USB/IP root hub with service `xusb22` from `xusb22.inf`, the create returns with the XInput slot taken, every button, the d-pad, Guide, both triggers and both sticks read back through XInputGetState, XInputSetState arrives as the companion's packet, a raw frame of another length is refused, a second pad takes a slot of its own, and `dualsense-composite` beside them reads back over HID. Exit 2 when another program that embeds HIDMaestro is running. Live, elevated |
| `S106_Gip_Persona`                | The wired Xbox One S pad as a USB device, under Windows' own GIP driver | `xbox-one-s-full` runs on the USB/IP backend with no HID interface and speaks the Gaming Input Protocol. Offline: its descriptor set is the device Microsoft's GIP specification describes, its metadata is Santroller's with the persona's own firmware version, and a mis-authored copy is refused at its mistake. On the wire, a USB/IP client as the host sees Hello every 500 ms until answered, the metadata in fragments paced by the host's acknowledgements, Start, Status and the first input report, Guide and Share, and the Direct Motor command on the output ring in the UMDF2 form's shape. Live: Windows' inbox `dc1-controller` and `xboxgip` bind the device, `xboxgip` holds the metadata it served, a submitted state reads back through XInputGetState, Share reads in the XUSB gamepad state, XInputSetState arrives as the Direct Motor command, GameInput's trigger levels are recorded, Windows.Gaming.Input lists the pad once, and `dualsense-composite` beside it reads back over HID. `family`: each xinputhid profile created as its GIP form reads through XInput, WGI and the HID child's haptics output report. Exit 2 when another program that embeds HIDMaestro is running. Live, elevated |
| `S107_Backend_Parity`             | One profile on both backends | `parity`: every deployable profile both backends present is created on each backend the machine runs, both on x64 and the USB/IP backend where Windows refuses HIDMaestro's driver, and starts with no problem code. Where both run, the HID class reads the same attributes, button and value caps of every report type and product string on each, and an output report written to the device reaches the program as the same packet. A profile that presents another profile's form on USB/IP is compared with that form on UMDF2, and a form only USB/IP presents, the Joy-Cons' Charging Grip, must show a collection for each HID interface it declares, with its own product string. A backend that shows fewer collections than the other is created again and read once it has as many, for up to 10 s, since Windows restarts a collection to install a vendor's package that names it. On USB/IP every HID collection opens the moment the create returns, a form's as a derived device's, each collection of a descriptor that declares several, and one under an interface node where a driver package binds the device as a composite. A USB/IP device that a driver package on the machine binds in place of HID class, as it binds the real device, is named and left out of the USB/IP checks. The output report goes to the first collection that is not a keyboard's, a keypad's or a mouse's, which Windows holds. `long`: input reports over 64 bytes read whole in one `ReadFile` on USB/IP and output reports arrive whole, at the derived speed and pinned to full speed, for a raw-frame device of the probe's own, a device that builds a 362-byte report (joycon-l's Bluetooth profile without its USB form) and a catalog keyboard. `ports`: the create past the host controller's last USB 2.0 port is refused by name and the controllers on the other ports keep their HID interface. `start`: each derived device's HID interface opens the moment its create returns. `late`: a DualSense, an Xbox 360 pad, a wired and a Bluetooth Series pad and a Joy-Con, each made again under its key while Windows is busy starting a third device and still has the one before it in the tree. The create returns with the new device there, and it answers. `oem`: the identity's joy.cpl name while a USB/IP controller lives, and the value before it once it goes. `identity`: one key's HID interface path is the same after a dispose and after a process restart. `twoprograms`: two programs on one host controller keep their own bus locations, and one's dispose leaves the other's device. Exit 2 when another program that embeds HIDMaestro is running. `killedattach`: a program is killed inside the host controller's attach request, the host controller still holds its connection to that program a second later, and the next program's create completes. Live, elevated |
| `S108_Bluetooth_Identity`         | A Bluetooth profile is a Bluetooth device on every backend | `offline`: what each of the catalog's 26 Bluetooth profiles presents on each backend, its USB device, the marker of its transport and the bus hidapi's rule reads from the node. Then on each backend the machine runs, UMDF2 and USB/IP on x64 and USB/IP on ARM64. `live`: every Bluetooth profile but the Xbox pads is created and its node read as hidapi reads it, with its version, product string and reports, and `dualsense` and `dualsense-composite` as the USB controls. `sdl`: SDL 3.4.18's official release DLL for the machine's architecture, staged beside the tree as `SDL3-release-3.4.18` on x64 and `SDL3-release-3.4.18-arm64` on ARM64, opens each Sony, Nintendo, Stadia and Luna pad and each one's USB profile, reads the bus and the connection, and drives input, rumble and LEDs. `serial`: two each of the Luna, Stadia, Series and Elite Bluetooth LE pads at once carry their address and maker on the node when their HID device arrives, and the hidapi in SDL's DLL gives both. Live, elevated |
| `S109_Xusb_Family`                | The ten Xbox 360 profiles on each backend | Each profile is created on each backend the machine runs and takes a slot. Where both run, XInputGetCapabilities, one input's XInput state, XInputSetState's packet and the product string are the same on both, and UMDF2's HID device has the layout of the profile's descriptor. On USB/IP, xusb22's HID device has that layout too unless the profile's notes state the difference. Live, elevated |
| `S110_Xusb_Battery_Receiver`      | The battery of the pad behind the receiver | `xusb_battery_check --profile xbox-360-wireless`: the battery the profile states, which is xusb22's answer for the receiver's battery status on USB/IP and the companion's on UMDF2. Live, elevated |
| `S111_Xusb_Wgi_Family`            | One WGI device for each Xbox 360 profile | `xusb_wgi_single_check --profiles family`: three fresh creates of each of the ten, one RawGameController each, one Gamepad for a pad of the gamepad subtype and none for the others. Live, elevated |
| `S112_Standard_Axes`              | What a profile's axes are called, where they rest and which way they count | `offline`: every catalog profile with a stick keeps each stick axis's value through `StandardAxes`, and `switch-pro-usb`, `dualshock-3`, `hori-horipad-switch`, `logitech-f310` and `logitech-f710` keep their right stick. `StandardAxes` with its default values gives the report of an empty `Axes`, no axis is listed as two controls, every stick and steering wheel rests in the middle, and 51 profiles have their controls and resting axes where the drivers that read the devices have them. A released and a pressed pedal or throttle of 28 profiles read as on the real device, `HMProfile.AxesThatCountDown` lists the axes that count down, 50 whole reports of 30 profiles equal those recorded on a real device or given by the code that reads one, and the button numbers in the layouts are the real ones. `live auto`: the right stick read back in the HID report of `dualshock-3`, `hori-horipad-switch`, `logitech-f310` and `logitech-f710`, and five whole reports of `logitech-g29`, `saitek-x52` and `sega-mega-drive-mini`. `sdl auto`: the right stick through SDL 3.4.18's release DLL for `switch-pro-usb`, `hori-horipad-switch` and `dualshock-3`, with SDL's PS3 hint on. Live, elevated |
| `S113_Bluetooth_Xbox_Hid`         | A Bluetooth Xbox pad is the HID device it is over Bluetooth, on both drivers | `offline`: each of the five profiles' `bluetoothHid` form, its version, and where each button, stick, trigger and hat direction lands in the report against SDL's and xpadneo's parsers. A copy with only another name keeps that form on both drivers, and so does one with a descriptor xinputhid cannot read. A copy with a button map or an axis map of its own, or with another pad's descriptor, which xinputhid reads, keeps it on the USB/IP driver alone. The twelve catalog profiles that reach XInput through xinputhid have the one layout it reads. A copy of each of the seven wired ones with a descriptor it cannot read, and a copy of that copy, have the source's descriptor and button map on the UMDF2 driver and its GIP function on USB/IP, and a profile made from nothing has Windows' own descriptor for an Xbox One pad. `live`: each on USB/IP with xinputhid on the device's node as Windows installs it for a real pad: the device tree, XInput control by control, what XInput and Windows.Gaming.Input report it as, the rumble packet, a second create and a plain profile on the same record. Then one pad's re-plug held at each of its steps: a create waits out the start its device refused, and a device taken off meanwhile leaves the next controller's device and record alone. `hold` and `guide`: the Xbox button of `xbox-one-s-bt`, which sends it in a report of its own, held through a moved stick and pressed fifty times. `umdf2`, on x64: each profile on the default driver, with xinputhid on the software device's own node: the names of the device and of its HID device, the same readings through XInput and Windows.Gaming.Input, both of which report the pad wireless, a raw frame of the pad's Bluetooth report and one of the profile's own, the Share bit, XInput's power-off request, nothing left in the tree after the dispose, a second create on the same path, and two pads at once. Then copies of `xbox-series-xs-bt` and `xbox-series-xs` with a descriptor xinputhid cannot read: XInput reads every control as from the pad itself, the D-pad given as `HatDegrees`, `HatHundredths` and `HatRaw`, a raw frame of the copy's own format, and the pad as wireless or wired like its source, and rumble arrives. Last a copy of `xbox-series-xs-bt` with A and B swapped in its button map: XInput reads A as B, and the pad as wired. Live, elevated |
| `S114_Create_Stands`              | What a create hands back stays as it is | On each backend the machine runs, UMDF2 and USB/IP on x64 and USB/IP on ARM64, one profile of each way a controller reaches Windows is created while another thread reads XInput as a running game does. From the create's return and for four seconds the devnodes under the device are the same ones and started, the handles opened on its HID collections at the return answer, a plain pad's read keeps delivering reports, and an XInput pad holds its slot on every read. On UMDF2 a last part forces the software companion's race: an xinputhid pad's ParentIdPrefix is written only once its HID child has arrived under a prefix of Windows' own and XInput holds it, and the create must still hand back a device whose child carries the identity's prefix and stays as it is. S73's part F runs the same check with each profile as its Windows' first game controller. Live, elevated |
| `S115_Identity_Fidelity`          | Every profile reads to the programs that name controllers as its pins say, on each backend | `offline`: `identity-pins.txt` covers every deployable profile, a line that holds for one backend only, or from one Windows build on, follows a comment that says why, no reader is pinned to another device's IDs without a reason, the USB/IP pins read what the real devices on record read (`real-devices.txt`), and every profile whose IDs and connection an inbox INF of the machine names (`xinputhid.inf`'s Bluetooth and Bluetooth LE nodes, `dc1-controller.inf`'s and `xusb22.inf`'s USB nodes) carries that INF's name as its `deviceDescription`, read from the INF's `[Strings]`. An ID the machine's INF does not name is not checked and the output says so: a Windows 10 `xinputhid.inf` can lack the Bluetooth LE IDs, and `xusb22.inf` names the receiver 045E:0719, not `xbox-360-wireless`'s 045E:02A1. `live`, on UMDF2 and USB/IP on x64 and on USB/IP on ARM64: each profile is created and read through the HID class with the bus hidapi's rule gives, XInput, Windows.Gaming.Input, SDL 3.4.18 with its default hints, and the id Chrome builds, computed with Chromium's own rules and tables. GameInput lists a DualShock 4 on a cable and on Bluetooth, a DualSense, a Switch Pro on a cable, a G29, the Switch Online Genesis pad, each Xbox 360 profile, each wired Xbox One and Series pad and three of the Bluetooth ones once, with the IDs and the revision of the real device, in a program that listened before the device came and in one that starts after it. An Xbox 360 profile is an Xbox 360 pad with two motors there, and an Xbox One or Series pad has four. On USB/IP the wireless Xbox 360 pad is two devices, the receiver and the pad, as under Windows' own driver. Of two classic Bluetooth pads of one vendor it lists one on UMDF2, as it does of two real ones. A Windows without GameInput leaves that part out with a note. Each HID device gives the profile's manufacturer string, or none where Windows' own driver of the real device gives none, and on UMDF2 the strings by index are the manufacturer, the product and the serial. On UMDF2 the HID device of a profile without a `hidDeviceDescription` keeps the name Windows gives it, a name written there as releases before 2.4.4 wrote it goes at the next naming pass, and a friendly name of another program's stays. A profile whose device a driver package from outside Windows and HIDMaestro drives on the machine is named and not compared. Live, elevated |
| `S116_Digitizer`                  | Touchscreens, touchpads and pens reach Windows as the devices they are | `offline`: the touch and pen packer over real touchscreen, touchpad and pen descriptors, read back by the probe's own walk of each descriptor, `HidDescriptorBuilder`'s three starters with their feature answers, and the release slots, which take each report whole or not at all. `live`, on each backend the machine runs: Windows writes Device Mode 2 to a touchscreen and Input Mode 3 to a precision touchpad, contacts and pen states read back through HidP, a 116-byte touch report goes whole, and a 1024-byte report reads back byte for byte while a 1025-byte one is refused. `kill`: on UMDF2 the contacts a killed consumer left down come up with their identifiers, and on USB/IP the device leaves with the consumer. A console session in use gets contacts in range only, with no tip and no click. Live, elevated |

## What "PASS" means

Per scenario:

1. Snapshot every HIDMaestro controller devnode that
   `CM_Locate_DevNodeW(NORMAL)` reports as `PRESENT` BEFORE the scenario
   runs (the baseline): each `SWD` or `ROOT` parent whose hardware IDs
   include `root\HIDMaestro`, `root\HIDMaestroGamepad`,
   `root\HIDMaestroXUSB` or `root\HIDMaestroGipParent`, whatever its
   enumerator (`SWD\VID_xxxx&PID_yyyy`, with `&REV_rrrr&IG_00` after it
   for an Xbox 360 pad, a Bluetooth profile's segment under `SWD`,
   `SWD\HIDMAESTRO*`, a digitizer's `ROOT\HIDClass`), and its children.
   A USB/IP controller carries no HIDMaestro ID. It is a USB device on
   the root hub of a usbip-win2 host controller whose hardware IDs
   include `ROOT\HIDMAESTRO_UDE`, and an owner record of a program built
   on HIDMaestro (`HKLM\SOFTWARE\HIDMaestroOwners`) names it: by its USB
   instance id, which the create records for every persona whose serial
   names it, or, for a persona that shares its serial and that Windows
   names by port, by its vhci port, its port on the root hub. The device,
   its interfaces, their HID collections and audio endpoints count. The
   SDK stamps every usbip-win2 host controller present, so the stamp
   alone does not make a device HIDMaestro's, and a device another
   program attaches through usbip-win2 does not count. A program's
   record goes when it exits, so the battery keeps every USB instance id
   a record has named since it started, read every 100 ms, and a persona
   a program left behind still counts. The host controller and its root
   hub are the transport and are left out, and nothing below a host
   controller without the stamp counts. `HMDevnodes.ps1` holds the rule,
   and `devnode_owner_check.ps1` checks it offline (no device, no
   elevation): a pad's and a mouse's `SWD\VID_xxxx&PID_yyyy` parent, an
   Xbox 360 pad's below its XUSB companion, a digitizer's `ROOT\HIDClass`
   parent and an older release's `IG_00` parent under `ROOT` are reported
   with their HID children, a composite persona
   its record names is reported whole, a shared-serial persona by its
   port, a persona left behind is a leftover, and a foreign
   `ROOT\HIDClass` device, another program's software device under the
   `SWD` name of a pad, a real mouse of a virtual one's VID and PID, a
   phantom, the host controller, its root hub, a device another program
   attached through the same host controller, a persona no record names
   and an unstamped host controller are not.
2. Run the scenario, then call `Wait-CascadeSettle`: wait until the test
   app has acknowledged the last command the scenario sent, which it does
   after running it. A UMDF2 teardown returns once Windows has removed
   the devnodes. A USB/IP teardown returns once the host controller has
   unplugged the device, before Windows removes its devnodes, so the
   settle then waits for each USB device the command took away to leave
   the device tree (120 s scaled). Then it waits for two consecutive
   200 ms samples of the devnode set to agree (about 600 ms on a fast
   box, 60 s scaled cap). `-Verbose` prints how the first wait ended and
   whether the command changed the set. While the test app runs, each
   of its slots is then checked against the backend it runs on: the
   test app prints a `[SLOT]` line for every create, swap and removal
   with the profile, the backend the create resolved to and the device
   it made. The backend must be the one the run resolves the profile to
   (the log's opening lines). On UMDF2 the devnode must be a present
   HIDMaestro controller devnode, and on USB/IP the USB device must be
   present on HIDMaestro's host controller with an owner record naming
   it. An `[ERROR]` line, a create, swap or `InstallDriver` the app could
   not run, fails the scenario with the app's exception, so a profile
   the run cannot present on its backend fails where it is created and
   is never skipped.
3. Snapshot the same set AFTER.
4. PASS iff `(after \ before) == empty` (i.e. no new `PRESENT` entries
   leaked across the scenario).

`PHANTOM` entries (registry residue with no live devnode) are ignored.
They do not occupy XInput slots, do not show in active-controller
lists, and are cosmetic-only registry leftovers from the historic
SwDevice behavior. Only `PRESENT` is what programs see.

## Diagnosing a FAIL

The script prints the leftover instance IDs when a scenario fails:

```
[FAIL] S08_Multi_SwapOneSlot 47832ms
       Leftover: SWD\{00001812-0000-1000-8000-00805f9b34fb}&Dev&VID_045e&PID_0b13&REV_0523&000000000000&IG_00\HM_0001
```

For deeper inspection, every test process runs with `HIDMAESTRO_DIAG=1`
in its environment, so `%TEMP%\HIDMaestro\teardown_diag.log` records
every `TeardownController` call (entry/exit/timing) and every
`SwdDeviceFactory.Remove` outcome (`hr` plus `present`-after-remove).
On a FAIL, grep that log for the leftover instance ID to see exactly
what the SDK did.

## Adding a new scenario

1. Add a `Scenario-...` function near the existing ones. It must:
   - spawn a test process via `Start-HMTestProcess`
   - drive its stdin via `Send-Cmd`
   - end with `Stop-HMTestProcess` in a `finally`
2. Append an entry to the `$scenarios` array at the bottom of the
   runner.
3. Run with `-Filter` matching just the new scenario to iterate.

The verification (`Test-Scenario`) wraps your scenario function
automatically. You do not write the assertions yourself.

## Profile coverage

The battery exercises every meaningful teardown code path through
`$Profiles`:

- **Xbox 360 wired**: non-xinputhid, SWD XUSB companion with the SWD HID
  parent below it
- **Xbox Series BT, Xbox One S BT, Xbox Elite v2 BT**: three different
  xinputhid INF matches, all SWD gamepad-companion path
- **DualSense (USB), DualSense (BT), Switch Pro**: plain HID, one
  software device each, no companions, simplest teardown path
- **Custom (PadForge-style, BEEF:F000)**: runtime-synthesized HID
  descriptor (2x16-bit sticks + 2x16-bit triggers + hat + 11 buttons)
  built via `HidDescriptorBuilder`, wrapped in an `HMProfile` via
  `HMProfileBuilder`, written to disk by `HIDMaestroTest
  make-custom-profile <out-dir>`, and loaded by the test app via
  `emulate --profile-dir <dir>`. Mirrors PadForge's
  `HMaestroProfileCatalog.BuildCustomProfile` exactly.

Add more profile slots in `$Profiles` as new families warrant testing.

<p align="center">
  <a href="https://hidmaestro.org/"><img src="docs/readme/header.png" alt="HIDMaestro. Virtual controllers. Real identity. The picture shows a DualSense, its left half drawn in thin lines of light and its right half solid, with a glowing seam between them." width="100%"></a>
</p>

*"And we talk of Christ, we rejoice in Christ, we preach of Christ, we prophesy of Christ, and we write according to our prophecies, that our children may know to what source they may look for a remission of their sins."* 2 Nephi 25:26

*Glory, honor, and praise to the Lord Jesus Christ, the source of all joy, truth, and salvation, forever and ever.*

*You are warmly invited to visit [ComeUntoChrist.org](https://www.comeuntochrist.org) and learn more about Him and The Church of Jesus Christ of Latter-day Saints.*

---

<p align="center">
  <a href="https://github.com/hifihedgehog/HIDMaestro/releases/latest"><img src="https://img.shields.io/github/v/release/hifihedgehog/HIDMaestro?label=version&labelColor=18202e&color=263142" alt="Newest version"></a>
  <a href="https://somsubhra.github.io/github-release-stats/?username=hifihedgehog&repository=HIDMaestro"><img src="https://img.shields.io/github/downloads/hifihedgehog/HIDMaestro/total?label=downloads&labelColor=18202e&color=263142" alt="Total downloads"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-263142?labelColor=18202e" alt="MIT license"></a>
  <a href="https://discord.gg/qawTZHVhNH"><img src="https://img.shields.io/discord/1507059039844962425?label=Discord&logo=discord&logoColor=white&labelColor=18202e&color=5865F2" alt="People on the Discord server"></a>
</p>

<h3 align="center">Your program asks for a controller,<br>and Windows has one.</h3>

<p align="center">HIDMaestro is a C# library that creates game controllers, keyboards, mice, touchscreens and pens that do not exist. Games, Steam and browsers read the name, the IDs and the layout of the real device. What they send back, from rumble to sound, reaches your code.</p>

<p align="center"><b>344</b> device profiles · <b>62</b> projects on the adopter list · <b>82 µs</b> from your call to the game · <b>x64</b> and <b>ARM64</b> · <b>$0</b></p>

<p align="center">
  <a href="https://github.com/hifihedgehog/HIDMaestro/releases/latest"><img src="docs/readme/download.png" alt="Download the SDK" height="56"></a>
  <br>
  Free under the MIT license, for commercial products too.
  <br>
  One DLL holds the drivers. Your users install nothing else.
</p>

<p align="center"><a href="#quick-start">Quick start</a> · <a href="#learn-c-with-a-controller">Lessons</a> · <a href="https://hidmaestro.org/docs/">Documentation</a> · <a href="https://hidmaestro.org/specs.html">Specifications</a> · <a href="https://hidmaestro.org/performance.html">Performance</a> · <a href="https://hidmaestro.org/">hidmaestro.org</a></p>

---

## One device. Every gaming API.

<a href="https://hidmaestro.org/docs/reference/cross-api-coverage/"><img src="docs/readme/reads.jpg" alt="A DualSense beside five lines: HID, SDL3, Chrome, Windows.Gaming.Input and DirectInput, each with what it reads. Four say DualSense Wireless Controller, and Windows.Gaming.Input says 15 buttons, 6 axes, 1 hat." width="100%"></a>

DirectInput, XInput, SDL3, Raw Input, GameInput, Windows.Gaming.Input, Steam and the browser each find one controller, with the vendor and product ID, the product name, the axes, the buttons and the bus of the real one. A Bluetooth pad reports as Bluetooth. A DualSense answers the questions about firmware, pairing and calibration that a PlayStation game asks before it accepts a pad. [What each API reads](https://hidmaestro.org/docs/reference/cross-api-coverage/)

## 344 devices. Each one a file.

<a href="https://hidmaestro.org/docs/profiles/catalog/"><img src="docs/readme/orchestra.jpg" alt="A conductor in front of a half circle of 344 seats: 51 keyboards, 52 mice, 101 gamepads, 86 wheels and pedals, 28 for flight and 26 more. 247 seats are filled." width="100%"></a>

Gamepads, wheels, pedals, flight sticks, arcade sticks, keyboards and mice from 74 vendors. 247 of them can be created as they are. The other 97 carry the names and the IDs and wait for a descriptor. A profile is a JSON file, and neither the SDK nor the drivers hold code for a single device, so a new one needs no new build. Point the Profile Extractor at a controller on your PC and get its profile back, build a device from nothing, or ship the DualSense with a sixteenth button. [The catalog](https://hidmaestro.org/docs/profiles/catalog/) · [Profile Extractor](https://hidmaestro.org/docs/profiles/profile-extractor/) · [Custom profiles](https://hidmaestro.org/docs/profiles/custom-profiles/)

## The game answers.

<a href="https://hidmaestro.org/docs/sdk/output-passthrough/"><img src="docs/readme/answers.jpg" alt="An Xbox Series controller that shakes, and a DualSense with rings of sound around its speaker" width="100%"></a>

Rumble, force feedback, trigger effects, lightbar and player lights reach your code as events about 0.15 ms after a game writes them, as raw bytes and as decoded values. The DualSense, the DualSense Edge and the DualShock 4 also come with their sound. Windows shows the pad's own speaker and microphone, and the DualSense's haptic track arrives beside them. [Output](https://hidmaestro.org/docs/sdk/output-passthrough/) · [Force feedback](https://hidmaestro.org/docs/sdk/force-feedback/) · [Controller audio](https://hidmaestro.org/docs/sdk/usb-audio-composite/)

## Keyboards, mice, fingers and a pen.

<a href="https://hidmaestro.org/docs/sdk/keyboards-and-mice/"><img src="docs/readme/desk.jpg" alt="A keyboard, a mouse and a tablet with a pen, each with its left half drawn in light and its right half solid" width="100%"></a>

51 keyboards and 52 mice have the report descriptor of the real device. Touchscreens take up to 20 contacts in one report, touchpads turn on Windows' own gestures, and pens have pressure and tilt. A mouse keeps its clicks while a key is down, and when a program ends with a key or a finger down, the driver lets go of it. [Keyboards and mice](https://hidmaestro.org/docs/sdk/keyboards-and-mice/) · [Touch and pen](https://hidmaestro.org/docs/sdk/touch-and-pen/)

## 82 µs from your call to the game.

<a href="https://hidmaestro.org/performance.html"><img src="docs/readme/speed.jpg" alt="82 µs from your call to the game, beside one frame at 240 Hz, which takes 4,167 µs" width="100%"></a>

That is the median of 10,000 button presses with version 2.4.3 on a laptop, from `SubmitState` until XInput reads the button. One command times your own PC: `HIDMaestroTest.exe latency xbox-360-wired`. Every release is timed beside the one before it on 20 paths, and the slower steps are published too. [How it is measured](docs/testing/latency.md) · [Performance, release by release](https://hidmaestro.org/performance.html)

## One DLL. Two drivers. No setup.

<a href="https://hidmaestro.org/docs/start/platform-support/"><img src="docs/readme/flow.jpg" alt="Your program calls CreateController and SubmitState and listens to OutputReceived. HIDMaestro, one DLL with two drivers, stands in the middle. DirectInput, XInput, SDL3, Raw Input, GameInput, Windows.Gaming.Input, Steam and browsers read the controller, and rumble, force feedback, lights and sound go back." width="100%"></a>

Most profiles on x64 run on HIDMaestro's own driver. It stays in user mode, where a bug cannot crash Windows, and `InstallDriver()` signs it on the PC itself, without test mode and without a restart. Controllers with sound, and every device on Windows on ARM64, run on the host controller of [usbip-win2](https://github.com/vadimgrn/usbip-win2), a signed kernel-mode driver that HIDMaestro carries and installs the first time it is needed. Programs that use HIDMaestro run side by side, and `HIDMaestroUninstall.exe` takes everything off again. [Installation](https://hidmaestro.org/docs/start/installation/) · [Platform support](https://hidmaestro.org/docs/start/platform-support/) · [Programs side by side](https://hidmaestro.org/docs/sdk/programs-side-by-side/) · [Removing HIDMaestro](https://hidmaestro.org/docs/start/removing-hidmaestro/)

## Controllers with more to say

| Controller | What it has |
|:--|:--|
| [Steam Deck](https://hidmaestro.org/docs/sdk/steam-devices/) | All five interfaces of a real unit. Steam files it under Valve's own hardware, with gyro and trackpads |
| [Both Steam Controllers](https://hidmaestro.org/docs/sdk/steam-devices/) | The one from 2015 and the one from 2026, each virtual unit with a serial number of its own |
| [Switch 2 Pro Controller](https://hidmaestro.org/docs/sdk/switch2-pro/) | Both USB interfaces. Steam and SDL start it with its own commands and read its motion |
| [GameCube adapter](https://hidmaestro.org/docs/sdk/gamecube-adapter/) | Four ports for Dolphin and Slippi, and no Zadig |
| [DualShock 3](https://hidmaestro.org/docs/sdk/dualshock-3/) | Pressure from 0 to 255 on the face buttons, the shoulder buttons and the D-pad |
| [VR controllers](https://hidmaestro.org/docs/sdk/vr-controllers/) | A left and a right hand for SteamVR, with haptics and the headset's position |

---

## Quick start

1. Download `HIDMaestro-v….zip` from the [latest release](https://github.com/hifihedgehog/HIDMaestro/releases/latest) and add `HIDMaestro.Core.dll` to a .NET 10 project. On an ARM64 PC take the ZIP that ends in `-arm64`.
2. Write five lines.

   ```csharp
   using HIDMaestro;

   using var ctx = new HMContext();
   ctx.LoadDefaultProfiles();
   ctx.InstallDriver();
   using var pad = ctx.CreateController(ctx.GetProfile("dualsense")!);
   pad.SubmitState(new HMGamepadState { Buttons = HMButton.A });   // Cross
   ```

3. Run the program as administrator. The DualSense is in `joy.cpl`, in Steam and in the browser until `pad` is disposed.
4. Listen for what comes back.

   ```csharp
   pad.OutputReceived += (sender, output) => Console.WriteLine($"{output.Source}: {output.Data.Length} bytes");
   ```

Without a line of code, `HIDMaestroTest.exe emulate dualsense` from the same ZIP does it too, and `HIDMaestroTest.exe list` names every profile. The [quick start in the documentation](https://hidmaestro.org/docs/start/quickstart/) goes on from here. To use virtual controllers without programming at all, get [PadForge](https://padforge.org/).

---

## Learn C# with a controller

<a href="https://hidmaestro.org/education/"><img src="docs/readme/lessons.jpg" alt="Seven lines of C#. Six of them press a button each, and beside each stands a lit lamp with that button's sign. On the right a DualShock 4, its left half drawn in light and its right half solid." width="100%"></a>

Twelve free lessons and two projects teach C# with a game controller, from grade 6 to a first college course. A student writes a few lines, and the controller does what they say. It opens a lock, keeps a beat, draws a circle and steers a car along a road. All of it runs in the browser, without an account. On a Windows PC the same file runs on HIDMaestro, and Windows lists the controller.

Each lesson has a plan, slides, a student sheet, a quiz, the answers and a guide for families at home, as PDF, Word and PowerPoint files. [The lessons](https://hidmaestro.org/education/) · [Set up a PC](https://hidmaestro.org/education/setup/) · [Lessons in math, science and more](https://padforge.org/education/) · [Support the maker of these lessons](https://padforge.org/education/support/)

---

## New in 2.4

- Touchscreens, precision touchpads and pens, on both drivers, from the descriptor builder or from a real device's descriptor (2.4.0).
- Every form in which a game writes to a DualSense over Bluetooth reaches `OutputReceived` decoded: report 0x31 in both of its framings, and the state packet in reports 0x32 to 0x39 (2.4.2).
- Virtual mice keep their clicks while somebody types. Each one has a device container of its own, as a separate USB mouse does (2.4.3).
- The virtual Switch 2 Pro carries its motion in report 0x09, which Steam's client of December 21, 2026 reads (2.4.3).
- Every button of the `dualshock-3` profile stands where the real pad sends it, with the D-pad and analog L2 and R2 (2.4.1).
- 23 Xbox profiles carry the names that Windows' own drivers give the real controllers (2.4.1).
- The triggers of the Xbox 360 pads, and the pedals, rudders and dials of wheels and flight sticks, move the axes they move on the real devices, and an axis that a program leaves out rests where its control rests (2.4.4).
- A pedal or throttle that counts down on the real device counts down in the report too, so a game reads an untouched pedal as released. A program writes 0 for released on every device (2.4.4).
- 13 wheels and the T.Flight HOTAS One carry the report descriptor of the real device, and `HMGamepadState.HighButtons` holds buttons 33 to 96 (2.4.4).
- XInput and Windows.Gaming.Input read the Bluetooth Xbox pads as wireless on both drivers (2.4.4).
- A game that is already running sees a new controller through GameInput on both drivers, under the controller's own vendor and product ID (2.4.4).
- A controller on the UMDF2 driver gives its manufacturer's name to programs that ask for it (2.4.4).
- `HMAudioOutput.FramesSubmitted` hands over the sound a game sends to a virtual DualSense as it arrives, about 20 ms before `FramesReceived`, for a program that plays it on another controller (2.4.4).
- On the USB/IP driver that HIDMaestro installs, input and sound keep their pace while the processor is fully busy (2.4.4).
- A profile whose extended report no program can receive is listed in `HMContext.ProfileLoadIssues`, and `HIDMaestroProfileCheck` prints it (2.4.4).
- A virtual DualSense or DualSense Edge reports what its adaptive triggers do, as the real pad does: the effect on each trigger and how far the pull has come in it, so a game can read that a trigger's weapon has fired. A program changes nothing for it, even one that builds its own USB reports and leaves those bytes at zero (2.4.4).
- A key or mouse button that a program holds goes up when the program exits or ends on an unhandled exception, on both drivers (2.4.4).
- Each force a DirectInput game plays has its own number in every report. A game can hold 40 forces at once, and learns from `PublishPidState` when one has ended (2.4.5).
- `AddPidFfbBlock` gives force feedback to gamepads as well as joysticks, from any place among the builder's calls, and `sidewinder-force-feedback-2` has the real stick's own report descriptor (2.4.5).
- `HMDeviceExtractor` and the profile extractor rebuild a connected controller's descriptor with every report, field and range that Windows keeps of it (2.4.5).

The [release notes](https://github.com/hifihedgehog/HIDMaestro/releases) have every other change and how each was tested.

<details>
<summary><b>What was new before 2.4</b></summary>

<br>

- **2.3.0** runs every profile on Windows on ARM64, each as the device it is, and lets any profile on x64 run on either driver. The DLL builds and signs its driver catalogs itself.
- **2.2.0** adds `sinput`, a gamepad that SDL opens through its SInput driver.
- **2.1.0** fixes frames that arrived late, out of order or twice, keeps the Xbox 360 profiles alive while the PC sleeps, and does less work for each frame.
- **2.0.3** takes usbip-win2's root-hub filter along when a removal includes usbip-win2.
- **2.0.2** gives the Steam Deck and the Steam Controllers the motion, the report timing, the serial numbers and the trigger bits that SDL and Steam read from the real ones.
- **2.0.1** removes HIDMaestro from a PC with one program or one call, and installs usbip-win2's host controller without its installer.
- **2.0.0** moves what a device does out of code and into its profile, and lets programs that use HIDMaestro run side by side.

</details>

A program built on 1.x removes every HIDMaestro device on the PC when it starts, so it has to move to 2.0 or newer. [Moving from 1.x](https://hidmaestro.org/docs/start/migration/) lists every change it meets.

## Who uses it

[PadForge](https://padforge.org/) is built on HIDMaestro from end to end and drives more of it than any other program: every family of profiles, profile changes while it runs, up to 16 controllers at once, force feedback, controller sound and haptics, Valve's controllers and the VR hands. To see the SDK work without writing code, install PadForge. These use it too:

| Project | What it does with HIDMaestro |
|:--|:--|
| [foundation-sunshine](https://github.com/AlkaidLab/foundation-sunshine) | Sunshine fork. Its DualSense support is built on HIDMaestro |
| [Vibepollo](https://github.com/Nonary/Vibepollo) | Sunshine fork. Its DualSense over USB/IP draws on HIDMaestro's composite descriptors |
| [Sunshine Control Panel](https://github.com/qiin2333/sunshine-control-panel) | Installs Foundation Sunshine's DualSense sidecar, HIDMaestro Core included |
| [Kitsune Input](https://kitsuneinput.com/app) | DualSense bridge app. Its virtual gamepad is derived from HIDMaestro |
| [HHL Gamepad WLAN](https://github.com/HandHeldLegend/hhl-gamepad-link) | HandHeld Legend's app for HOJA gamepads over WLAN, on a pinned HIDMaestro |
| [JoystickGremlinEx](https://github.com/muchimi/JoystickGremlinEx) | Flight-sim remapper. Drives the SDK from Python over pythonnet |
| [Rubylight](https://github.com/RamazanKara/Rubylight) | Moonlight streaming host. Its DualSense haptics draw on HIDMaestro's composite descriptors |
| [Nearcade](https://github.com/TheRealFame/Nearcade) | Remote-play bridge. Pins the SDK as a submodule |
| [GKME](https://github.com/4zyz4/GKME) | Android phone as a Windows gamepad. Credits HIDMaestro as its driver framework |
| [FlexInput](https://github.com/x-iso/FlexInput) | Uses HIDMaestro as its default virtual-device backend |
| [DirectXInput](https://github.com/dumbie/DirectXInput) | Its source drives Xbox pads, keyboards and mice through HIDMaestro |
| [dualsense-command](https://github.com/shiftedx/dualsense-command) | Bundles the runtime in its bridge installers |

The [full list](https://hidmaestro.org/specs.html#adopters) names 62 projects.

## How it compares

<details>
<summary><b>HIDMaestro beside libvirtualhid, VIIPER, ViGEmBus, vJoy and WinUHid</b></summary>

<br>

| | HIDMaestro | libvirtualhid | VIIPER | ViGEmBus | vJoy | WinUHid |
|:---|:---|:---|:---|:---|:---|:---|
| Devices | 344 real devices by name, 247 of them ready to create | 7 gamepads, a keyboard, a mouse | Xbox 360, DualShock 4, DualSense and Edge, Switch 2 Pro, a keyboard, a mouse | Xbox 360, DualShock 4 | Joysticks named vJoy | Xbox One, DualShock 4, DualSense, a mouse |
| Adding a device | A JSON file, or a copy of one you own | C++ and its descriptor | Go code | - | - | C and its descriptor |
| Bluetooth pads | As Bluetooth devices on x64 | A PlayStation pad as USB, whatever its profile says | As USB devices | - | - | - |
| Steam Deck and Steam Controllers | With every interface of the real device | - | - | - | - | - |
| DualSense speaker, haptics and microphone | Yes | - | Yes | - | - | - |
| Touchscreens, touchpads and pens | All three, as HID devices | Touch and pen through Windows' pointer injection | - | - | - | With a descriptor you write |
| VR controllers | Two hands in SteamVR | - | - | - | - | - |
| What your users install | Nothing. The drivers come out of your program | An MSI | usbip-win2, through its own installer | An installer | An installer | An MSI you build |
| Windows on ARM64 | Every profile | - | Yes | Yes | - | Yes |
| Price | Free | A paid license for each PC that uses its driver | Free | Free | Free | Free |
| License | MIT | MIT library, source-available driver | GPL-3.0, clients MIT | BSD-3-Clause | MIT | MIT |
| Status | Active | Active | Active | Retired in 2023 | Last release in 2023 | Last change in May 2025 |

A dash means that the project's documentation does not list the feature. Each was read on December 26, 2026, in its own documentation and source: [libvirtualhid](https://github.com/LizardByte/libvirtualhid), [VIIPER](https://github.com/Alia5/VIIPER) at 0.10.3, [ViGEmBus](https://github.com/nefarius/ViGEmBus) at 1.22.0, [vJoy](https://github.com/BrunnerInnovation/vJoy) at 2.2.2.0 and [WinUHid](https://github.com/cgutman/WinUHid).

</details>

## Good to know

- HIDMaestro runs on Windows alone. There is no Linux and no macOS build.
- Creating a device takes administrator rights.
- What a game sends back reaches your code. Passing it on to a real controller is your program's part, and PadForge does it.
- XInput stops at four controllers. The other APIs have no such limit.
- Online play on a PlayStation or a Switch asks the controller for a chip that only real hardware has. HIDMaestro does not imitate it.
- Kernel-level anti-cheat can detect a virtual device, and HIDMaestro does not hide one. What is allowed is up to the makers of each game.
- A profile answers the feature reports in its table. Any other goes unanswered.
- A keyboard's or a mouse's profile carries the interface that types or points, not the ones that a vendor's settings program talks to.

The [questions](https://hidmaestro.org/specs.html#faq) on the website go on from here, and [Troubleshooting](https://hidmaestro.org/docs/troubleshooting/) helps when something does not work.

## Build it yourself

You need Visual Studio 2022 or newer with the MSVC build tools for x64 and ARM64, the Windows SDK and WDK 10.0.26100.0, and .NET 10.

```cmd
scripts\build_all.cmd
dotnet run --project example\SdkDemo
```

The first line builds the driver and its helpers for both architectures and then the SDK. The second creates two controllers, moves them for a few seconds and prints what Windows sends back. [Build and release](https://hidmaestro.org/docs/reference/build-and-release/) has the build settings, [Testing](https://hidmaestro.org/docs/reference/testing-and-verification/) has the 116 scenarios, and [Platform support](https://hidmaestro.org/docs/start/platform-support/#validation) names the four PCs they run on.

## Community

Questions, ideas and devices you would like to see are welcome on [Discord](https://discord.gg/qawTZHVhNH). Bugs and new profiles go into the [issues](https://github.com/hifihedgehog/HIDMaestro/issues). News is on X at [@hifihedgehog](https://x.com/hifihedgehog).

## Credits

- **[DsHidMini](https://github.com/nefarius/DsHidMini)** by [Nefarius Software Solutions](https://nefarius.at/). HIDMaestro builds on the UMDF2 and xinputhid approach Nefarius pioneered in DsHidMini, which showed that a user-mode driver can replace a kernel-mode one for controller emulation on Windows. The `dualshock-3-full` persona has the report descriptor DsHidMini presents in its SXS mode and derives that mode's reports the way DsHidMini does, under its BSD 3-Clause license ([notice](sdk/HIDMaestro.Core/THIRD-PARTY-NOTICES.txt)).
- **[usbip-win2](https://github.com/vadimgrn/usbip-win2)** by Vadym Hrynchyshyn. HIDMaestro carries its host controller unchanged. Controllers with sound and every device on ARM64 run on it.
- **[HIDAPI](https://github.com/libusb/hidapi)**. How it tells a Bluetooth device from a USB one showed what a virtual Bluetooth controller has to look like.
- **[SDL3](https://github.com/libsdl-org/SDL)**. Its fallback from one backend to another showed how one device can appear once in all of them. HIDMaestro does not depend on SDL3 and is tested against it.

The [references](https://hidmaestro.org/docs/reference/references/) name every other project and document that HIDMaestro learned from.

## Donations

**There is no tip jar.** Knowing HIDMaestro is useful is reward enough. If you insist on giving something, give it to a charity instead and bless humanity. Short of one you already trust, [Humanitarian Services of The Church of Jesus Christ of Latter-day Saints](https://philanthropies.churchofjesuschrist.org/humanitarian-services) puts it to work directly, and [give.org](https://give.org) grades charities against twenty standards if you would rather choose your own. The upstream projects listed above have earned it as much as anyone. They made all of this possible.

Anonymously, preferably. Not at all is fine too, and nothing here changes either way.

The free [lessons](https://hidmaestro.org/education/) have a [support page](https://padforge.org/education/support/) of their own.

**My promise:** HIDMaestro will never become paid, freemium, or Patreon early-access paywalled. Free means free.

## License

MIT. See [LICENSE](LICENSE), and [the notices](sdk/HIDMaestro.Core/THIRD-PARTY-NOTICES.txt) for the parts of others that HIDMaestro carries.

<sub>The controllers in the pictures are 3D models by [hado](https://www.cgtrader.com/designers/hado) and [3doverstock](https://www.cgtrader.com/designers/3doverstock), bought on CGTrader under its Royalty Free License. They are not under the MIT license. Xbox, PlayStation, DualSense, DualShock, Nintendo Switch, Steam and other names belong to their owners. HIDMaestro is not affiliated with them.</sub>

# Input latency, and how it is measured

A button press takes 82 microseconds from `HMController.SubmitState` until XInput reads it. That is
the middle one of twelve runs of HIDMaestro 2.4.3 on a Lenovo Legion Pro 7, each the median of 10,000
presses.

Measure your own computer with the test program in the release ZIP, in an administrator prompt:

```
HIDMaestroTest.exe latency xbox-360-wired
```

It creates an Xbox 360 controller, prints the figures and removes the controller again.

## What one run does

- One process writes and reads, so both ends use the same clock and nothing has to be corrected.
- Each of the 10,000 steps changes one button, A. The clock starts right before `SubmitState`. A loop
  calls `XInputGetState` without a pause and stops the clock when the button has changed.
- The loop compares the button itself. XInput's packet number would only say that something changed.
- The process has high priority, and the reading thread the highest.

Two things would add time that has nothing to do with the controller, and the program rules them out.
The loop allocates no memory, so .NET never stops it to collect garbage. It is also compiled with full
optimization before it starts, because .NET would otherwise replace it with a faster version in the
middle of the measurement and lose several milliseconds in one step.

## The twelve runs

December 26, 2026. HIDMaestro 2.4.3, the released `HIDMaestro.Core.dll`. Lenovo Legion Pro 7 16AFR10H
with a Ryzen 9 9955HX3D, Windows 11 IoT Enterprise LTSC 25H2, build 26200. All figures are
microseconds.

| Run | Fastest | Median | 99% within | Slowest |
|---:|---:|---:|---:|---:|
| 1 | 29.0 | 92.6 | 184.3 | 481.8 |
| 2 | 28.8 | 80.3 | 160.4 | 373.4 |
| 3 | 29.0 | 86.0 | 171.6 | 558.9 |
| 4 | 28.8 | 81.9 | 159.8 | 478.6 |
| 5 | 31.3 | 82.9 | 164.4 | 475.0 |
| 6 | 30.0 | 80.0 | 158.2 | 367.7 |
| 7 | 25.7 | 81.1 | 160.7 | 549.1 |
| 8 | 30.0 | 93.5 | 183.6 | 617.1 |
| 9 | 30.0 | 83.4 | 171.3 | 529.6 |
| 10 | 34.0 | 99.1 | 189.4 | 507.9 |
| 11 | 26.6 | 81.2 | 167.6 | 479.6 |
| 12 | 24.3 | 80.7 | 160.2 | 460.2 |

None of the 120,000 presses took a millisecond, and none was lost. The computer did nothing else during
these runs. With other programs at work the median rose to between 100 and 145 microseconds.

`XInputGetState` asks the driver on every call, so no poll interval is part of these figures.

Each release is also timed beside the one before it, on 20 paths:
[Performance](https://hidmaestro.org/performance.html).

## The way back

Rumble, force feedback and lights go from the game to your program. The driver signals an event for
each packet, and a thread of the SDK that waits for it raises `OutputReceived`.
`test/probes/output_perf_bench` times that way with 200 packets, from the game's
`HidD_SetOutputReport` to the event in your program:

| | Median | 95% within | Slowest |
|---|---:|---:|---:|
| Waiting for the event | 0.145 to 0.158 ms | 0.214 to 0.228 ms | 1.01 ms |
| Looking every 8 ms, as before [issue #34](https://github.com/hifihedgehog/HIDMaestro/issues/34) | 9.41 ms | 18.70 ms | 23.04 ms |

All packets arrived in both forms. A controller without output uses no processor time that this
measurement could see, where it used 0.65 ms a second before.

# The Guide button in test loops

A test loop does not press `HMButton.Guide`. Windows answers a long press of the Guide button with a
short vibration on that controller's XInput slot. A loop that keeps pressing it fills every vibration
log with packets that no game sent.

`scripts/check_no_guide_in_pulse.ps1` searches `example/` and `test/` for `HMButton.Guide`. It ends
with 0 when every use has a reason beside it, and with 1 and the lines otherwise:

```
powershell -NoProfile -File scripts/check_no_guide_in_pulse.ps1
```

The build does not run it.

## When a test needs the button

Write the reason at the end of the same line, after `ALLOW-GUIDE:`.

```cs
Buttons = HMButton.A | HMButton.Guide,  // ALLOW-GUIDE: one frame of a tour, not a loop
```

The check reads one line at a time, so a comment above or below does not count. Do not put the name
into a constant or a helper: the check would no longer find it.

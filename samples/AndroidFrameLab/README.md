# Frame Lab: picking the Android frame defaults on a phone

Two switches are off on Android because the only evidence about them came from an emulator, whose
GL is rasterised on the CPU:

- **`CupriApp.RetainFrame`** keeps the frame in a render target and repaints only what changed,
  then copies it to the screen. The default repaints everything.
- **`CupriApp.FramePacingFor` → `FramePacing.Display`** wakes animation frames from the display's
  refresh (Choreographer). The default wakes them with a timer that is armed after the last frame
  finished.

This app switches both of them, and the frame cap (`MaxFrameRateFor`, 120 or 60), while it runs. It
measures each combination against three scenes:

| scene | what changes each frame |
|---|---|
| small | one 64px bar turning: a few thousand pixels |
| full | the whole stage: a fading gradient and eight sliding bars, cheap to draw |
| heavy | forty gradient tiles with soft shadows, rotating: expensive to draw |

## Install

```
dotnet publish samples/AndroidFrameLab/AndroidFrameLab.csproj -c Release -r android-arm64 -o out/framelab-arm64
adb install -r out/framelab-arm64/com.cupriface.framelab-Signed.apk
```

## Measure

1. Charge the phone and **unplug it**. Close other apps and turn battery saver off.
2. Open **CupriFace Frame Lab**. The screen stays on by itself.
3. Tap **Run all** and do not touch the phone for about four minutes. It runs 24 combinations,
   then runs them again in reverse order, so heat and throttling hit every combination once early
   and once late. Each run is 1 s of warm-up followed by 4 s of measurement.
4. When the status line says `done`, take a screenshot of the summary and the table.
5. If adb is connected, also capture the raw numbers:

   ```
   adb logcat -d -s cupri > framelab.txt
   ```

   The `cupri-lab: csv` lines contain all 48 runs. The `panel … modes` line lists the refresh
   rates the phone offers.

Run it a second time if you can, ideally after the phone has cooled down. Results are only worth
something if they repeat.

The four buttons above Run all let you watch one combination at a time. The line under the stage
shows the last second's numbers. Use them to check by eye whether a combination that measures
well also looks smooth.

## What the numbers mean

| column | meaning |
|---|---|
| fps | frames per second during the run |
| p95 | 95th-percentile interval between frames, in ms. 16.7 is every refresh at 60 Hz, 8.3 at 120 Hz |
| miss | share of intervals longer than 1.5 frames, where a refresh went by with nothing new on it |
| cpu | the whole process's CPU time over the run, as a % of one core. This includes the GL driver's thread and the copy a retained frame adds |

The CSV also has `engine_ms` (the engine's own CPU time per frame, from `doc.LastFrame`) and
`damage_kpx` (thousands of pixels repainted per frame). `damage_kpx` is filled in only while Retain
is on, because only the retained path computes damage.

## How to read it

- **Retain:** turn it on by default if it lowers cpu on small and does not raise miss on full or
  heavy. Full is its worst case: everything is repainted anyway, and then copied as well.
- **Pacing:** turn Display on by default if it lowers miss, mostly on heavy and at cap 60, and
  does not raise cpu. At cap 60 on a 60 Hz panel the timer cannot keep up with the refresh, so
  that row is where the difference should show.
- **A 120 Hz panel that reports 60** means Android is running the app at 60. That is a fact about
  the phone, not about the engine; the `modes` line in logcat lists what the panel can do.

## Measured

A Pixel 10 Pro Fold, Android 17, panel at 120 Hz throughout. Each figure is the mean of the early
and the late run of that combination. cpu is the whole process, as a % of one core.

| scene | cap | timer fps | display fps | timer cpu | display cpu | retain off → on, cpu |
|---|---|---|---|---|---|---|
| small | 120 | 97 | **120** | 35% | 32% | 32.6 → 34.0% |
| small | 60 | 54 | **61** | 25% | 31% | 28.0 → 28.0% |
| full | 120 | 95 | **120** | 37% | 36% | 36.6 → 36.9% |
| full | 60 | 53 | **61** | 28% | 31% | 28.5 → 30.0% |
| heavy | 120 | 66 | 66 | 98% | 98% | 98.0 → 98.1% |
| heavy | 60 | 50 | **60** | 82% | 90% | 86.0 → 85.9% |

- **Pacing:** the timer never reached its cap. Its period is the frame's cost plus the interval,
  so a cap of 120 gave 95–98 fps and a cap of 60 gave 50–54. The display's refresh gave 120 and
  60, at about the same CPU per frame or less. **Display became the Android default.**
- **Retain:** no difference beyond run-to-run noise in any scene, in fps, frame intervals or CPU.
  **It stays off on Android.** What this did not measure is GPU power: a retained frame fills fewer
  pixels, and the phone's GPU was not the bottleneck in any scene here.
- **The `miss` column undercounts the timer's problem.** At a cap of 120 the timer's frames came
  about 10 ms apart, below the 12.5 ms threshold for a missed refresh. They were late every time,
  but by less than half a refresh. Read fps against the cap, not miss.
- **heavy at a cap of 120 tops out at 66 fps with one core busy**, while the engine's own time per
  frame (`engine_ms`) is only 2.2 ms. The rest of the frame is spent outside what the engine times,
  probably in the GL driver flushing forty blurred shadows. That is a lead for a separate
  investigation, not a question about these two switches.

## How it measures

`RetainFrame(DeviceProfile)` is called once per frame on the GL thread, after animation and before
drawing. The app uses that call as its per-frame clock as well as the switch. Frame intervals are
measured where a frame starts. In steady state that matches the presented rate, because the swap
blocks on the display. It is not a SurfaceFlinger trace.

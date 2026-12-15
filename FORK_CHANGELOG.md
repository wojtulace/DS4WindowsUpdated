# DS4Windows Custom Fork Changelog

Personal fork of [`schmaldeo/DS4Windows`](https://github.com/schmaldeo/DS4Windows) v3.9.9 (.NET 8, Windows x64), focused on **Windows 11 reliability**, **DualSense / Raspberry Pi Pico DS5 Bridge**, **FakerInput**, and **macro/combo accuracy**.

---

## Highlights (v3.9.9-custom.2)

### Windows 11 Service Stop/Start, Sleep Resume & AutoProfiles
- **Fixed broken `Stop` / native DualSense detection on Windows 11:**
  - `HidDevice.CloseDevice()` now cancels pending overlapped I/O (`CancelIoEx`) and properly closes `SafeReadHandle`, releasing the exclusive HID handle immediately so native DualSense games detect the controller without killing `DS4Windows.exe` or reconnecting Bluetooth.
  - Added bounded timeouts to `WriteOutputReportViaInterrupt` and `DS4Device` input/output thread joins so `Stop()` never hangs.
  - Fixed `AutoProfileChecker` pause/resume state handling so DS4Windows reliably pauses and resumes regardless of `Revert to default profile`.
- **Passive Raw Input `Alt+Tab` watcher while paused by AutoProfiles:**
  - Uses passive Win32 Raw Input (`RIDEV_INPUTSINK`) without grabbing an exclusive HID handle so native DualSense games retain full access.
  - Added a per-entry **`Alt+Tab:`** button selector next to `Turn DS4Windows off temporarily` in Auto Profiles (`Mute` default, `(None)`, `PS Button`, `Touchpad Click`, `L3 + R3`) saved in `Auto Profiles.xml`.
  - Pressing the configured button switches out of the fullscreen game (`Alt+Tab` with `SW_MINIMIZE` fallback) and immediately resumes DS4Windows (removed legacy 2-second `Thread.Sleep(2000)` stall in `ControlService.Start()` for near-instant resume).
- **Fixed Windows 11 sleep / hibernate resume:**
  - Added native `WM_POWERBROADCAST` (`PBT_APMSUSPEND`, `PBT_APMRESUMESUSPEND`, `PBT_APMRESUMEAUTOMATIC`) alongside WMI `case 18` (`POWER_RESUME_AUTOMATIC`) with deduplication and a clean 5-second delayed service restart on wake.

### Controls, Macros, Shift Modifiers & FakerInput
- **Fixed FakerInput media keys** (`MediaPreviousTrack`, `MediaNextTrack`, etc.) broken by `(ushort)` truncation cast and stale `nativeKeyAlias`.
- **Automatic `LCtrl` Alt-menu mask (`#MenuMaskKey`-style):** automatically holds `LCtrl` across `Alt` release when media/volume keys or mouse actions fire while `Alt` is held, preventing browsers (Chrome/Firefox/Edge) and Win32 apps from focusing the menu bar without affecting `Alt+Tab` or `Alt+F4`.
- **Added `Run on button release` (`PressRelease`)** support to regular Main UI macros (previously only available in Special Actions).
- **Fixed 1000 Hz double-macro firing** (`macrodone` reset race) and ghost-release triggers when releasing Shift Modifiers.
- **Special Actions combo priority & cross-suppression:** multi-button Special Actions combos now evaluate before single-button actions and latch-suppress overlapping single-button Controls / Special Actions until physical release.
- **Fixed `Use Controller Readout` off-by-3 index bug** in `ProfileEditor`.
- **Fixed Touchpad Output Mode randomly switching to `Passthru`** when closing the Macro Editor (`RecordBox` / `RecordBoxWindow`) via `X` / `Alt+F4` (missing `RevertControlsSettings()` cleanup) or pressing `Ctrl+Tab` inside the Touchpad tab.

### DualSense Lightbar Reliability
- Fixed DualSense lightbar getting stuck on default blue across profile switches:
  - Sends a proper initial LED release / blue-pulse fade-out report (`0x1D` / `0x02`) on both **USB** and **BT** connections.
  - Checks `WriteReport()` return status in `DualSenseDevice` and retries transient failed HID writes cleanly every 100 ms instead of silently dropping updates.
  - Resets `DS4LightBar.defaultLight` / `forcelight` and forces a fresh output write on controller connect and profile switches.

### Audio-Reactive Haptics (DS5 Bridge / DualSense 4-ch USB Audio)
- Added a dedicated **`Audio Haptics`** tab in the Profile Editor (`Axis Config | Lightbar | Touchpad | Gyro | Other | Audio Haptics`) saved per profile in XML (`<AudioHaptics>`), disabled by default.
- Ported the WASAPI loopback DSP pipeline from [`SundayMoments/DS5_Bridge`](https://github.com/SundayMoments/DS5_Bridge) (`AudioHelper --haptics-only`):
  - Captures stereo channels 1–2 from the chosen Windows playback device (or default output) via `NAudio` (`WasapiLoopbackCapture`) and drives DualSense haptic channels **3–4** (`WasapiOut`, event-driven Shared 10 ms with 22 ms anti-drift queue cap) on a dedicated audio thread with zero impact on controller polling latency.
  - Full live tuning: **Gain (0–200%)** with `Low` / `Medium` / `High` quick presets, **Audio Source** device selector, **Rumble Mode** (`Mix` vs `Replace` classic DualSense rumble), **Bass Focus** (`80 / 160 / 240 / 400 Hz`), **Response** (`Subtle / Dynamic / Aggressive`), **Attack** (`Slow / Medium / Fast / Instant Ramp`), and **Release** (`Fast / Medium / Slow / Long Fade`).
  - Automatically releases classic DualSense rumble flags when motors are idle (`0, 0`) so both **`Mix`** mode and **`Test Haptics`** work seamlessly without blocking channels 3–4.
  - Built-in **`Test Haptics`** pulse button and 4-channel endpoint status probe.
  - Automatically stops and releases channels 3–4 whenever DS4Windows pauses (including AutoProfile `Turn DS4Windows off temporarily` for native DualSense games).
  - *Note: Requires Raspberry Pi Pico with DS5 Bridge firmware or a DualSense connected via USB with 4-channel USB Audio (does not work over standard Windows Bluetooth).*

---

## Credits & License
- Upstream project: [`schmaldeo/DS4Windows`](https://github.com/schmaldeo/DS4Windows) (originally by Jays2Kings and Ryochan7).
- Audio-reactive haptics DSP algorithm ported from [`SundayMoments/DS5_Bridge`](https://github.com/SundayMoments/DS5_Bridge).
- Licensed under **GNU General Public License v3.0 (GPLv3)**.

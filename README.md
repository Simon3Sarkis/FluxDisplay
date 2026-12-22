<p align="center">
  <img src="Resources/FluxDisplay.png" alt="FluxDisplay Icon" width="96" />
</p>

<h1 align="center">FluxDisplay</h1>

<p align="center">
  An ultra-lightweight, zero-dependency Windows 11 tray replacement for <strong>Antec iFusion / iUnity</strong> that drives the built-in CPU/GPU temperature display on the <strong>Antec Flux Pro</strong> case.
</p>

---

## Why FluxDisplay?

Antec's official **iFusion** software bundles Electron, Chromium, FFmpeg, and OpenCV (**911 MB** on disk and hundreds of MB of RAM) just to send a 12-byte temperature packet over USB HID.

| Metric | Antec iFusion | **FluxDisplay** |
| :--- | :---: | :---: |
| **Disk Footprint** | ~911 MB | **~105 KB**, a single `.exe` |
| **Idle RAM in tray** | 250–400+ MB | **~8 MB** working set (~26 MB private) |
| **CPU Usage** | Continuous Electron loop | **~0%** (~2 ms per update) |

---

## Download (Portable)

Grab the latest pre-built portable `.zip` from the **[Releases](https://github.com/Simon3Sarkis/FluxDisplay/releases/latest)** page:

1. Download the latest release and put **`FluxDisplay.exe`** in a permanent folder (e.g., `C:\Tools\FluxDisplay`). There is no installer and no .NET runtime to download.
2. Close **Antec iFusion / iUnity** if running.
3. Run **`FluxDisplay.exe`**. Left-click the tray icon to open or hide the window; right-click for **Open**, **Pause**, **Start with Windows** and **Quit**.

CPU temperature needs the free [PawnIO](https://pawnio.eu/) driver. If it is missing, FluxDisplay shows a **Get PawnIO** button.

---

## Features

- **Tenths of a degree where the hardware provides them:**

  | Sensor | Source | Resolution |
  | :--- | :--- | :--- |
  | AMD Ryzen (Zen 1–5) | PawnIO, SMN `0x00059800` | 0.125 °C |
  | NVIDIA GeForce | `nvapi64.dll` thermal sensors, `nvml.dll` as fallback | 1/256 °C (older cards: 1 °C) |
  | Intel Core / Core Ultra | PawnIO, MSR `0x1B1` / `0x19C` | 1 °C (CPU limit, always shows `.0`) |
  | AMD Radeon | `atiadlxx.dll` (ADL2) | 1 °C on RDNA, finer on some older cards |

- **Whole numbers if you prefer:** turn off **Decimals on case display** and the case shows rounded degrees with the last digit dark.
- **No false readings:** a missing sensor leaves its digits dark instead of showing `00.0`, and quitting clears the display.
- **Simple dark window:** both temperatures with a short history graph, update speed, startup switch, and a graphics card picker when there is more than one. Scales per monitor. Closing it frees the window and keeps the display running from the tray.
- **Sleep/wake recovery:** reconnects the display after Windows resumes and holds the last value through brief sensor glitches.
- **Silent Autostart (No UAC Prompt):** Uses the native Windows Task Scheduler 2.0 COM API (`Schedule.Service`) directly in-process to create an `ONLOGON` task (`RunLevel Highest`) launching `FluxDisplay.exe --minimized`.

---

## Troubleshooting

- **Only CPU shows, only GPU shows, or both are blank:**
  1. **Check the physical display button on the Antec Flux Pro I/O panel.** Pressing that button cycles the case screen through **Both On → CPU Only → GPU Only → Both Off** — it's easy to bump accidentally.
  2. **Close Antec iFusion / iUnity completely.** Running both apps at the same time causes them to fight over the same USB HID endpoint (`2022:0522`).
  3. **Verify PawnIO is installed** (from [pawnio.eu](https://pawnio.eu/)) if CPU shows `--.-`. Keep PawnIO installed if you uninstall iFusion.
  4. **Still no temperature?** Quit FluxDisplay, run `.\FluxDisplay.exe --test | Out-Host` in PowerShell as administrator, and post the output in an [issue](https://github.com/Simon3Sarkis/FluxDisplay/issues).

---

## Reverse-Engineered Antec Flux Pro USB HID Protocol

- **Vendor ID (VID):** `0x2022`
- **Product ID (PID):** `0x0522`
- **HID Interface:** `UsagePage = 0xFF00`, `Usage = 0x0001`, `OutputReportByteLength = 65`
- **65-Byte Windows Output Report:**
  - Byte `0`: `0x00` (HID Report ID)
  - Bytes `1..12`: 12-byte payload:
    ```text
    [0x55, 0xAA, 0x01, 0x01, 0x06, cpu_tens, cpu_ones, cpu_tenths, gpu_tens, gpu_ones, gpu_tenths, checksum]
    ```
  - Bytes `13..64`: `0x00` zero padding
- **Digit Encoding:** Raw decimal digits (`0..9`), up to `99.9` °C. `0xEE` leaves a digit dark (no reading).
- **Checksum:** Wrapping 8-bit sum (`mod 256`) of payload bytes `0..10`.

---

## Requirements

- Windows 10 (1903 or newer) / 11, x64. The .NET Framework 4.8 it uses is part of Windows.
- [PawnIO](https://pawnio.eu/) installed (for AMD Ryzen and Intel Core CPU temperature access)
- Standard NVIDIA or AMD Adrenalin (`atiadlxx.dll`) GPU driver

---

## Building from Source

```powershell
dotnet publish FluxDisplay.csproj -c Release -o release
```

Needs any recent [.NET SDK](https://dotnet.microsoft.com/download). Run `release\FluxDisplay.exe` (launches elevated so PawnIO can read CPU thermal registers).

### CLI Flags
- `--minimized` / `--tray` — Start directly in the taskbar system tray.
- `--test` — Print detected CPU/GPU sensors, send live test packets, and check the startup task definition.

---

## License

FluxDisplay source code is licensed under the [MIT License](LICENSE).  
`Resources/AMDFamily17.bin` and `Resources/IntelMSR.bin` are signed modules from [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) licensed under **MPL-2.0**.

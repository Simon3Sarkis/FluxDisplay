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
| **Disk Footprint** | ~911 MB | **~346 KB** (~214 KB zipped, 0 third-party DLLs) |
| **Idle Background RAM (Working Set)** | 250–400+ MB | **~1–5 MB** (trimmed in tray) |
| **CPU Usage** | Continuous Electron loop | **~0.0%** (~2 ms per tick) |

---

## Download (Portable)

Grab the latest pre-built portable `.zip` from the **[Releases](https://github.com/Simon3Sarkis/FluxDisplay/releases/latest)** page:

1. Download **`FluxDisplay-v1.1.0-win-x64-portable.zip`** and extract it to a permanent folder (e.g., `C:\Tools\FluxDisplay`).
2. Close **Antec iFusion / iUnity** if running.
3. Run **`FluxDisplay.exe`** — left-click the taskbar tray icon to open/hide, or right-click to **Open**, **Pause/Resume**, toggle **Start with Windows**, or **Close FluxDisplay**.

---

## Features

- **Direct Native Hardware Access (Zero External DLL Dependencies):**
  - **CPU Temperature (AMD Ryzen Zen 1–5 / Family 17h, 19h, 1Ah):** Calls `PawnIOLib.dll` directly with the signed `AMDFamily17.bin` module to execute a single SMN register read (`THM_TCON_CUR_TMP` at `0x00059800`).
  - **GPU Temperature (NVIDIA):** Calls `nvml.dll` (`nvmlDeviceGetTemperature`) directly in a single native call.
  - **USB HID:** Direct Win32 `hid.dll` / `setupapi.dll` P/Invoke with a pre-allocated 65-byte write buffer and automatic reconnect after sleep/wake.
- **Windows 11 Dark Mode UI & Taskbar Tray Controls:**
  - **Left-click** the tray icon to open or hide the compact Windows 11 dark-mode dashboard.
  - **Right-click** the tray icon for a dark-mode menu with live CPU/GPU temperatures, **Open FluxDisplay**, **Pause/Resume Display**, **Start with Windows**, and **Close FluxDisplay**.
  - Disposes the window and trims working-set memory whenever hidden to the tray.
- **Silent Autostart (No UAC Prompt):** Uses the native Windows Task Scheduler 2.0 COM API (`Schedule.Service`) directly in-process to create an `ONLOGON` task (`RunLevel Highest`) launching `FluxDisplay.exe --minimized`.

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
- **Digit Encoding:** Raw decimal digits (`0..9`), clamped to `00.0`–`99.9` °C.
- **Checksum:** Wrapping 8-bit sum (`mod 256`) of payload bytes `0..10`.

---

## Requirements

- Windows 10 / 11 (x64)
- [.NET 10 Windows Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (or .NET 10 SDK to build from source)
- [PawnIO](https://pawnio.eu/) installed (for AMD Ryzen CPU temperature access; if you previously had iFusion installed, PawnIO is already installed — keep it when uninstalling iFusion)
- NVIDIA GPU driver (`nvml.dll`) for GPU temperature

---

## Building from Source

```powershell
dotnet publish FluxDisplay.csproj -c Release -r win-x64 --self-contained false -o publish
```

Run `publish\FluxDisplay.exe` (launches elevated so PawnIO can read AMD SMU registers).

### CLI Flags
- `--minimized` / `--tray` — Start directly in the taskbar system tray.
- `--test` — Print detected CPU/GPU sensors, send a test HID packet, and output tick latency + RAM usage.

---

## License

FluxDisplay source code is licensed under the [MIT License](LICENSE).  
`Resources/AMDFamily17.bin` is a signed module from [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) licensed under **MPL-2.0**.

# Saravi Camera for Windows (ساروی ویندوز)

Native **.NET 8 WPF** flagship camera & UVC hardware studio engineered for maximum Windows webcam quality — paired directly with **Saravi Camera (Android / Galaxy A07)**.

## Features
- **Root `MediaCapture` + `VideoDeviceController` Engine:** Bypasses locked Windows Camera app defaults; enumerates all resolutions/FPS/subtypes (`NV12`, `YUY2`, `MJPG`) and directly exposes Exposure, Focus, White Balance, and Hardware Zoom ranges.
- **Hybrid Smooth Zoom (`1x → 10x`) + CAS Sharpening:** Combines camera optical/hardware zoom with real-time Contrast-Adaptive Sharpening.
- **Photographic Styles & Cinematic Bokeh (`f/1.4–f/16`):** YCbCr skin-tone-protected color grading + 8 presets (`Standard`, `Rich`, `Vibrant`, `Dramatic`, `Gold`, `Rose`, `Log Flat`, `Noir`) + tap-to-focus radial bokeh.
- **Galaxy A07 Phone Bridge (`Engine/SaraviPhoneBridge.cs`):** Receives live MJPEG streams from `Saravi Android` over Wi-Fi LAN or `adb forward tcp:8765 tcp:8765`.
- **High-Bitrate Capture:** Uncompressed PNG snapshots (`Pictures\Saravi`) and MP4 H.264 recording (`Videos\Saravi`, `28–45 Mbps`).

## Automated Cloud Build (GitHub Actions)
Pushing to `main` automatically publishes a portable single-file **`SaraviWindows.exe`** (`win-x64`, zero runtime installation needed) under the Actions artifact `Saravi-Windows-x64`. Pushing a `v*` tag creates a GitHub Release with `SaraviWindows.exe` attached.

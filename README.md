# NoiseCut

Warning: This app was built by Claude Opus 5.5. I personally contributed no code. I cannot guarantee it will work properly in other setups. I will try to respond to any issues if someone comes across this repo.

AI noise removal for Windows, for your **microphone** and for **incoming audio** (what other people send you on calls).
It uses DeepFilterNet3 (48 kHz, streaming) through ONNX Runtime, and routes audio through VB-Audio virtual cables.

## How the routing works

```
Microphone route
  Real mic ──► NoiseCut (AI) ──► "CABLE Input"      Apps record from "CABLE Output"

Incoming route
  Apps play to "CABLE-A Input" ──► "CABLE-A Output" ──► NoiseCut (AI) ──► Your speakers/headset
```

## Setup

1. Install **VB-Audio Virtual Cable** from https://vb-audio.com/Cable/ (for the mic route).
2. For incoming audio, also install **VB-Cable A+B** from the same page. It's donationware and adds a second and third cable.
3. Reboot if the installer asks you to.
4. Run NoiseCut and click **Refresh devices**. It picks sensible defaults:
   - Microphone: your default mic → `CABLE Input` (falling back to `CABLE-B`, then `CABLE-A`)
   - Incoming: `CABLE-A Output` (falling back to `CABLE-B`, then the plain cable, never the mic's cable) → your default speakers
5. Turn each route **ON**.
6. In Discord, Zoom or Teams, set:
   - **Microphone / input** = `CABLE Output (VB-Audio Virtual Cable)`
   - **Speaker / output** = `CABLE-A Input (VB-Audio Cable A)`

   Each card's subtitle names the exact cable to pick. To clean *all* system audio instead, make `CABLE-A Input`
   your Windows default playback device. You can also send only some apps there from *Settings → System → Sound → Volume mixer*.

Closing the window keeps NoiseCut in the system tray. Settings are saved to `%AppData%\NoiseCut\settings.json`.
Run `NoiseCut.exe --minimized` to start straight to the tray.

### Controls
- **AI noise removal**: bypasses the model. The routing and latency stay the same.
- **Strength**: 100% = unlimited suppression. Lower values cap the reduction (6–60 dB), which can sound more natural.
- **Volume**: output gain, −12 to +12 dB.

## Build

Requires the .NET 10 SDK (x64).

```bash
dotnet build src/NoiseCut -c Release
```

The model is at `src/NoiseCut/Models/denoiser_model.onnx` and is copied next to the exe on build.
It's a streaming DeepFilterNet3 export from the grazder/DeepFilterNet `torchDF` path, mirrored at
huggingface.co/kimtos-labs/denoiser-dfn3. It's MIT/Apache-2.0 licensed.
SHA-256 `fe5eb64fa2e4154c83f8e4935e82871c850c154387ee892e0ab65fe179e7d8c9`.

## Installer

Requires Inno Setup 6 (`winget install JRSoftware.InnoSetup`).

```powershell
powershell -ExecutionPolicy Bypass -File installer\build.ps1 -Version 1.0.0
```

This publishes the app and writes `artifacts\installer\NoiseCut-Setup-<version>.exe`. The setup:
- installs per-user with no admin prompt by default, and offers an all-users option;
- checks for the .NET 10 Desktop Runtime and links to the download if it's missing;
- can add a desktop shortcut and start NoiseCut in the tray at sign-in (both off by default);
- offers to open the VB-Cable download page at the end;
- asks whether to delete `%AppData%\NoiseCut` on uninstall.

## Offline bench

`tools/NoiseCut.Bench` runs the denoiser and the full resampling/buffer chain on a synthetic noisy clip. It needs no audio devices.

```bash
dotnet run --project tools/NoiseCut.Bench -c Release
```

Results on this machine: 0.18 real-time factor (≈18% of one core per stream), 42 dB noise reduction, voice level kept within 0.7 dB,
and about 50 ms chain latency at 44.1 kHz (30 ms model + 10 ms starting jitter margin + resampling/framing). The bench is too short
for the jitter margin to relax; on real devices it settles lower (see below).

## Live mic test

`tools/NoiseCut.LiveTest` runs the real mic route for 15 s: default mic → NoiseCut → `CABLE Input`. It records the raw mic and `CABLE Output` side by side. The AI is on for the first 10 s, then bypassed. Nothing plays on your speakers. Talk or type during the run to hear the difference.

```bash
dotnet run --project tools/NoiseCut.LiveTest -c Release -- C:\Temp\noisecut-test 15
```

First run here, in a quiet room with no speech: 0 underruns/overruns, about 24% of one core, noise floor −72 → −121 dBFS with the AI on, and identical levels in bypass.
The measured mic → `CABLE Output` latency was about 220 ms. Roughly 60 ms of that was NoiseCut; most of the rest is VB-Cable's own buffer, which you can lower in the VB-Cable control panel (*Max Latency*).

After the low-latency rework (70 s run, mic → `CABLE Input`): both ends got IAudioClient3 low-latency mode (capture 10 ms,
render 2 ms instead of 20 ms), 0 underruns, and the jitter margin relaxed from 10 ms to its 4 ms floor. The buffer averaged
about 10 ms instead of 20–80 ms. NoiseCut's share of the route is now roughly 30 ms model + 4–14 ms jitter buffer + 2 ms render.

## Layout

| Path | What |
|---|---|
| `src/NoiseCut/Audio/DeepFilterDenoiser.cs` | ONNX Runtime wrapper. 480-sample frames, flat recurrent state, attenuation limit |
| `src/NoiseCut/Audio/AudioPipeline.cs` | Low-latency WASAPI capture/render (IAudioClient3, MMCSS "Pro Audio") around a `MicChain` |
| `src/NoiseCut/Audio/SampleProviders.cs` | `MicChain` (capture thread: mono → 48 kHz → denoise; render thread: buffer → device rate/channels), adaptive jitter buffer, down/upmix |
| `src/NoiseCut/Audio/DeviceCatalog.cs` | Endpoint listing and VB-Cable detection |
| `src/NoiseCut/RouteCard.xaml(.cs)` | One route's UI (devices, toggle, strength, volume, meters) |
| `src/NoiseCut/MainWindow.xaml(.cs)` | Microphone and incoming routes, setup banner, tray icon |

## Known limits / next steps
- Incoming audio is downmixed to mono before denoising, since the model is mono. Stereo music loses its width.
- The model's own 30 ms delay (DeepFilterNet3 lookahead + STFT) is now most of NoiseCut's latency. Cutting it needs a different model export.
- Devices that are unplugged while a route is running stop that route. You have to turn it back on.
- A custom virtual audio driver could replace VB-Cable later. The pipeline only needs an endpoint ID.

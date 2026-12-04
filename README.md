# NoiseCut

AI noise removal for your **microphone** on Windows.
It uses DeepFilterNet3 (48 kHz, streaming) through ONNX Runtime, and routes audio through a VB-Audio virtual cable.

> The incoming-audio route (cleaning what other people send you) is disabled. It's gone from the window and the tray,
> and any saved `Incoming` settings in `settings.json` are ignored.

## How the routing works

```
Real mic ──► NoiseCut (AI) ──► "CABLE Input"      Apps record from "CABLE Output"
```

## Setup

1. Install **VB-Audio Virtual Cable** from https://vb-audio.com/Cable/.
2. Reboot if the installer asks you to.
3. Run NoiseCut and click **Refresh devices**. It picks your default mic → `CABLE Input`
   (or `CABLE-B Input` if that's the only cable).
4. Turn the microphone route **ON**.
5. In Discord, Zoom or Teams, set **Microphone / input** = `CABLE Output (VB-Audio Virtual Cable)`.

Closing the window keeps NoiseCut in the system tray. Settings are saved to `%AppData%\NoiseCut\settings.json`.
Run `NoiseCut.exe --minimized` to start straight to the tray.

### Controls
- **AI noise removal**: bypasses the model. The routing and latency stay the same.
- **Strength**: 100% = unlimited suppression. Lower values cap the reduction (6–60 dB), which can sound more natural.
- **Volume**: output gain, −12 to +12 dB.
- **Run AI on GPU (DirectML, experimental)**: runs the model on any DirectX 12 GPU instead of the CPU. If the GPU can't be used,
  NoiseCut falls back to the CPU and the status line says why. Changing it restarts a running route.

### GPU processing (experimental)

ONNX Runtime comes from the `Microsoft.ML.OnnxRuntime.DirectML` package, which contains both the CPU and DirectML providers.
DirectML's last ONNX Runtime release is 1.24.x (Microsoft has moved it to maintenance mode), so this build uses 1.24.4 rather than 1.32.

The model is small and works on one 10 ms frame at a time, so a GPU isn't guaranteed to be faster. Each frame pays the cost of
copying data to the GPU and back, and GPU scheduling can cause occasional slow frames. Run the bench to compare the two on your machine:
it reports the median, p99 and worst time per frame, and how many frames took longer than 10 ms (each of those risks a dropout).

## Build

Requires the .NET 10 SDK (x64).

```bash
dotnet build src/NoiseCut -c Release
```

The model is at `src/NoiseCut/Models/denoiser_model.onnx` and is copied next to the exe on build.
It's a streaming DeepFilterNet3 export from the grazder/DeepFilterNet `torchDF` path, mirrored at
huggingface.co/kimtos-labs/denoiser-dfn3. It's MIT/Apache-2.0 licensed.
SHA-256 `fe5eb64fa2e4154c83f8e4935e82871c850c154387ee892e0ab65fe179e7d8c9`.

## Offline bench

`tools/NoiseCut.Bench` runs the denoiser and the full resampling/buffer chain on a synthetic noisy clip. It needs no audio devices.

```bash
dotnet run --project tools/NoiseCut.Bench -c Release            # CPU vs GPU comparison, rest of the bench on CPU
dotnet run --project tools/NoiseCut.Bench -c Release -- --gpu   # rest of the bench on GPU
```

Results on this machine: 0.21 real-time factor (≈21% of one core per stream), 42 dB noise reduction, voice level kept within 0.7 dB,
and about 60 ms total route latency (30 ms model + 20 ms jitter buffer + resampling).

## Live mic test

`tools/NoiseCut.LiveTest` runs the real mic route for 15 s: default mic → NoiseCut → `CABLE Input`. It records the raw mic and `CABLE Output` side by side. The AI is on for the first 10 s, then bypassed. Nothing plays on your speakers. Talk or type during the run to hear the difference.

```bash
dotnet run --project tools/NoiseCut.LiveTest -c Release -- C:\Temp\noisecut-test 15
dotnet run --project tools/NoiseCut.LiveTest -c Release -- C:\Temp\noisecut-test 15 --gpu
```

First run here, in a quiet room with no speech: 0 underruns/overruns, about 24% of one core, noise floor −72 → −121 dBFS with the AI on, and identical levels in bypass.
The measured mic → `CABLE Output` latency was about 220 ms. Roughly 60 ms of that is NoiseCut; most of the rest is VB-Cable's own buffer, which you can lower in the VB-Cable control panel (*Max Latency*).

## Layout

| Path | What |
|---|---|
| `src/NoiseCut/Audio/DeepFilterDenoiser.cs` | ONNX Runtime wrapper. 480-sample frames, flat recurrent state, attenuation limit, optional DirectML GPU |
| `src/NoiseCut/Audio/AudioPipeline.cs` | WASAPI capture → mono → 48 kHz → denoise → device rate/channels → WASAPI render |
| `src/NoiseCut/Audio/SampleProviders.cs` | Down/upmix, jitter buffer with drift control, denoise provider with meters |
| `src/NoiseCut/Audio/DeviceCatalog.cs` | Endpoint listing and VB-Cable detection |
| `src/NoiseCut/RouteCard.xaml(.cs)` | One route's UI (devices, toggle, strength, volume, meters) |
| `src/NoiseCut/MainWindow.xaml(.cs)` | Microphone route, setup banner, tray icon |

## Known limits / next steps
- `WasapiCapture`/`WasapiOut` are NAudio's legacy classes. Moving to `WasapiRecorder`/`WasapiPlayer` could cut a few ms of latency.
- Devices that are unplugged while a route is running stop that route. You have to turn it back on.
- A custom virtual audio driver could replace VB-Cable later. The pipeline only needs an endpoint ID.

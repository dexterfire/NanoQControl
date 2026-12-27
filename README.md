# NanoQ Control — unified projector control & image-correction utility for Rombica Nano-Q (Miracast)

A single Windows utility that merges four earlier tools (brightness dimmer, sharpening, window guard,
projector identification) and adds:

- **Split-tone levels** — independent **shadows / midtones / highlights** control
  plus their boundary pivots.
- **Projector-defect correction stage** — a corrective shader that pre-compensates
  typical cheap mini-projector artifacts:
  - lens **vignetting** (corner brightness lift),
  - **lateral chromatic aberration** (per-channel radial shift),
  - **keystone / trapezoid** (digital pre-warp) with **digital zoom** to hide the wedges,
  - **noise / ringing** suppression (mild denoise),
  - **colour temperature** and **saturation**,
  - **edge-weighted sharpening** for soft corners (radial boost on top of USM/CAS).

Everything is applied **only to the projector monitor** (identified by its hardware parent path
`SWD\WiFiDirect\16:5D:34:2B:1C:AE#Miracast`), never to the primary desktop.

## Components

| File | Role |
|---|---|
| `NanoQControl.exe` | Tray + settings window, INI, autostart, window pinning, LAN HTTP API |
| `NanoQEngine.exe` | Background D3D11 desktop-duplication overlay running the pixel shader on the projector |
| `NanoQControl.cs` | UI source (.NET Framework 4 WinForms) |
| `NanoQEngine.cpp` | Engine source (D3D11 + HLSL) |
| `android/` | Android companion app (Java, no Gradle): sliders for every setting, applied live |

## Android remote control (same LAN)

`NanoQControl.exe` runs a small HTTP API on **port 8766** over the local network
(raw `TcpListener`, no elevation or URL-ACL needed). The Android app connects to
`http://<PC-ip>:8766` and moves the same sliders as the Windows UI — changes are
sent immediately (debounced) and applied to the projector in real time.

| Endpoint | Method | Body | Result |
|---|---|---|---|
| `/state` | GET | — | JSON snapshot of all settings |
| `/settings` | POST | `{"vignette":0.5,"midGain":1.02}` (partial) | Applies & returns new state |
| `/reset` | POST | `{}` | Restores defaults |

The JSON keys match the INI names (`levelPct`, `contrast`, `gamma`, `sharpenAmount`,
`shadowLift`, `midGain`, `highlightCut`, `vignette`, `ca`, `keystoneX`, `keystoneY`,
`denoise`, `colorTemp`, `saturation`, `sharpBoost`, `zoom`, `pinWindows`, …).

The phone and PC must be on the same Wi-Fi/LAN. If Windows Firewall blocks port 8766
(or UDP 8767), allow it once (or add inbound rules).

**Auto-discovery (no IP needed):** the PC answers UDP broadcasts on **port 8767**
(`NANOQ_DISCOVER` → `NANOQ_HERE 8766`). On launch — and whenever you tap
**Найти ПК в сети** — the Android app broadcasts that probe and connects to the
replying PC automatically. The IP field remains for manual entry.

**Install the APK** (`android/NanoQControl.apk`): copy it to the phone and open it
(enable "install unknown apps" for the file manager/browser if prompted). On the first
launch the app auto-discovers the PC; you can also type its IP (e.g. `192.168.1.66`)
and tap **Подключить**. The IP is remembered.

**Rebuild the APK** (needs Android SDK build-tools + JDK):

```cmd
cd android
build_apk.bat
```

The UI shares settings with the engine through named shared memory
`Local\NanoQControl_SharedV1` (a small POD struct). The engine reads it every frame
and repaints on change, even if the desktop is static.

## How the pipeline works (shader, in order)

1. **Geometry** — keystone pre-warp + zoom (`WarpUV`).
2. **Chromatic aberration** correction (`SampleCA`).
3. **Denoise** (`ApplyDenoise`).
4. **Sharpen** — Unsharp Mask or CAS (chosen by `Mode`), with radial **edge boost**.
5. **Tone curve** — white ceiling (`toneOut`), contrast, gamma.
6. **Split-tone** — shadow lift, midtone gain, highlight cut with smooth luma-band weights.
7. **Vignette** lift.
8. **Saturation**, then **colour temperature**.

Neutral defaults leave the image untouched: the overlay is hidden when
all parameters are at their neutral values (level 100 %, contrast 1.00, gamma 1.00,
sharpness 0, split-tone 0/1/0, correction 0, zoom 1.00).

## Defaults

- **White level 60 %** (validated on Rombica Nano-Q: input 255 → 153, folds 144–176 → 86–106 — no highlight clipping).
- Contrast 1.00, gamma 1.00, sharpness off.
- Correction drives at neutral (no vignette/CA/keystone/denoise/colour).
- "Pin windows" off.

## Building

Requires Visual Studio 2022/2026 (MSVC + Windows SDK) for the engine and
.NET Framework 4 `csc.exe` for the UI.

```cmd
:: Engine (D3D11 + HLSL)
cl /nologo /O2 /EHsc /utf-8 NanoQEngine.cpp /Fe:NanoQEngine.exe /link /SUBSYSTEM:WINDOWS

:: UI (WinForms, .NET Framework 4)
csc /nologo /target:winexe /out:NanoQControl.exe /codepage:65001 ^
    /r:System.Windows.Forms.dll /r:System.Drawing.dll NanoQControl.cs
```

`build.bat` wraps both.

## Settings file (`NanoQControl.ini`)

```ini
[Tone]
LevelPercent=60
Contrast=1.000
Gamma=1.000
[Sharpen]
Mode=1              ; 0 = USM, 1 = CAS
Amount=0.000
Radius=1.700
Threshold=0.0120
[SplitTone]
ShadowLift=0.000    ; -0.30..0.30
MidGain=1.000       ;  0.60..1.40
HighlightCut=0.000  ; -0.30..0.30
ShadowPivot=0.250   ;  0.05..0.50
HighlightPivot=0.650;  0.50..0.95
[Correction]
Vignette=0.000              ; 0..1
ChromaticAberration=0.0000  ; -0.02..0.02
KeystoneX=0.000             ; -0.50..0.50
KeystoneY=0.000             ; -0.50..0.50
Denoise=0.000               ; 0..1
ColorTemp=0.000             ; -0.30..0.30
Saturation=1.000            ; 0..2
SharpBoost=0.000            ; 0..2
Zoom=1.000                  ; 0.80..1.20
[Guard]
PinWindows=0
[Autostart]
Enabled=1
```

## Research context

Known defects of cheap LCD/LED mini-projectors that the correction stage targets
(see `SOURCES.md` for links):

- **Soft focus / blur**, often worse in the corners (cheap lens, small aperture) → sharpening + edge boost.
- **Lens vignetting** — brightness falls off toward corners → vignette lift.
- **Lateral chromatic aberration** — colour fringing at edges → per-channel radial shift.
- **Keystone/trapezoid** when the projector is tilted → digital pre-warp + zoom.
- **Compression noise / ringing** in the weak 720p Miracast stream → mild denoise + thresholded sharpening.
- **Washed-out colour / crushed blacks** → saturation, split-tone, contrast/gamma tuning.

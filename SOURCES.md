# Sources — projector defect research

Research used while designing the correction shader stage (provider web search was
mostly unavailable during the session, so the list is short; the techniques themselves
are standard image-processing methods).

- **Keystone correction reduces sharpness** — digital keystone warps the image and
  resamples, so pre-warp + zoom is best kept minimal and combined with sharpening.
  <https://cinest.com/blogs/cinest-core-system/keystone-correction-projector-image-quality>
- **Keystone correction / projection mapping (GLSL, reference implementations)**
  <https://github.com/omgpuppy/glsl_keystone_correction>
  <https://github.com/gluijk/keystone-correction>
- **Chromatic aberration correction (reference algorithms / shaders)**
  <https://github.com/RayXie29/Chromatic_aberration_correction>
  <https://github.com/keijiro/KinoFringe>
  <https://github.com/bllanos/chromatic-aberration>
- **Deformable projection / blur mitigation on projection surfaces (pre-warping context)**
  <https://github.com/muehlenb/DeformableProjection>

## Defect → correction mapping implemented in `NanoQEngine.cpp`

| Defect of cheap projectors | Correction in the shader |
|---|---|
| Lens vignetting (dark corners) | `ApplyVignette` — radial gain |
| Lateral chromatic aberration (colour fringing) | `SampleCA` — per-channel radial scale |
| Keystone / trapezoid | `WarpUV` — digital pre-warp + `zoom` |
| Soft focus, worse at corners | `SharpenUSM`/`SharpenCAS` + `EdgeBoost` radial boost |
| H.264/Miracast noise & ringing | `ApplyDenoise` + thresholded sharpening |
| Washed-out / crushed tones | `ApplyTone` (white ceiling, contrast, gamma) + `ApplySplitTone` |
| Colour cast / weak colour | `ApplyColorTemp`, `ApplySaturation` |

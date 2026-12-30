# 随包着色器

- `FSR.glsl`：FSR 1.0（AMD FidelityFX EASU + RCAS），取自 `navik677/mpv-upscaler`，MIT。
- `Anime4K/`：Anime4K v4.0.1（bloc97/Anime4K），MIT；当前打包 `Clamp_Highlights` → `Restore_CNN_M` → `Upscale_CNN_x2_M` → `AutoDownscalePre_x2` 链。

两者都由 mpv 的 `glsl-shaders` 在经典 `vo_gpu`/`vo=libmpv` 渲染链上编译。

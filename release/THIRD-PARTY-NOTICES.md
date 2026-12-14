# Third-party notices

## NVIDIA NGX SDK (statically linked into FwNative.dll)

`FwNative.dll` contains object code from NVIDIA's NGX SDK static library (`nvsdk_ngx_d.lib`), obtained from NVIDIA's public
Streamline repository (https://github.com/NVIDIA-RTX/Streamline, folder `external/ngx-sdk`). That part is NOT covered by this
project's MIT licence. It is provided under the "NVIDIA RTX SDKs LICENSE" and "NVIDIA RTX Supplement" (v. March 14, 2024), a copy
of which is in `licenses/NVIDIA-RTX-SDK-LICENSE.txt`. By using FwNative.dll you accept those terms for that portion, including:
you may not reverse engineer, decompile or disassemble it; it is provided as-is without warranty; NVIDIA is not liable;
it may only be used in systems with NVIDIA GPUs.

Uses NVIDIA NGX. NVIDIA, NVIDIA RTX and GeForce RTX are trademarks of NVIDIA Corporation. This project is not sponsored or endorsed by NVIDIA.

## NVIDIA Frame Warp runtime (nvngx_latewarp.dll)

NOT included. NVIDIA has not given anyone the right to redistribute it. You download it yourself from your own Steam account
(THE FINALS) with `setup/get-framewarp-runtime.cmd`, which is shipped in this package, or by hand as described in `QUICK-START.txt`.
It belongs to NVIDIA Corporation and is governed by NVIDIA's and Embark Studios' terms, not by this project.

## Credits

Warp Lab by chasmlol (MIT): https://github.com/chasmlol/reflex2-warp-lab - the research on how the Frame Warp runtime is driven
and the file-list download method used by the setup script come from there.

reflex2-framewarp-reshade by chasmlol (MIT, GitHub user chasmlol) - the look-ahead idea (draw each frame from where the
camera is about to be, so the warp has less to fix) comes from there.

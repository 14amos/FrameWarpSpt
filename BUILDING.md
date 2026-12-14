# Building FrameWarpSpt

Players do not need any of this: the release zip has the built files. This is for people who want to build from source.

## What you need

- Windows, Visual Studio 2022 with the C++ desktop tools, and the .NET SDK.
- An SPT install that starts and plays. The plugin builds against the game's and BepInEx's own files in that folder; none of them are in this repository.
- NVIDIA's NGX SDK headers and library, from NVIDIA's public Streamline repository. `native\build.bat` looks for them at `<deps>\warp-lab\deps\Streamline\external\ngx-sdk`, where `<deps>` is the folder two levels above `native\`, or `C:\framewarp-deps` if they are not there. Edit the `FWLAB` line in the script to use another folder.

## Steps

1. Native part: run `native\build.bat`. It writes `native\out\FwNative.dll`.
2. Mouse helper: run `lateinput\build.bat`. It writes `lateinput\out\lateinput_helper.exe`.
3. Plugin: `dotnet build plugin\FrameWarpSpt.csproj -c Release -p:SPTPath=<your SPT folder>`. It writes `plugin\bin\Release\FrameWarpSpt.dll`.
4. Zip: `powershell -ExecutionPolicy Bypass -File release\package.ps1 -Version <version>`. It writes the zip to `release\out\` and refuses to build it if an NVIDIA file, a game file or a private path would be included.

## Checks

- `verify-input.cmd` runs the mouse input simulation. It should end with `SIM RESULT: PASS`.
- `presenter-test\build.bat` builds a test program for the extra-frames code. It needs your own copy of `nvngx_latewarp.dll` (see the README), which is never part of this repository.

NVIDIA's `nvngx_latewarp.dll` is not included anywhere here and must not be added.

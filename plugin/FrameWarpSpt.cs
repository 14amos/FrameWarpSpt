// FrameWarpSpt: feeds the main camera's finished image, depth and camera matrices to NVIDIA Frame Warp
// (through FwNative.dll) and shows the warped result. Slice 1: the target camera is the rendered camera
// plus a fixed test angle, to prove the pipe. The late mouse sample comes after that.
using System;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace FrameWarpSpt
{
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal unsafe struct FwFrame
    {
        public IntPtr color, depth, output;
        public IntPtr noWarpMask;       // ID3D11Texture2D* of the R8 no-warp mask (red > 0 = do not warp), or null
        public uint width, height, depthWidth, depthHeight;
        public int depthInverted, warp;
        public fixed float targetWorldToView[16];
        public fixed float targetViewToClip[16];
        public fixed float renderedWorldToView[16];
        public fixed float renderedViewToClip[16];
        public LiParams late;
        // 0.5.0 (FwFrameSize 400). A 376-byte native build reads only the fields above.
        public fixed float camVelocity[3];  // world-space m/s of the camera body at the rendered frame (Unity axes, y = 0)
        public int moveEnable;              // 1 = extrapolate translation; 2 = glide to the next frame's position (FwSetNextMove)
        public float moveMaxMs;             // cap on the extrapolation time, ms
        // Was reserved2. moveEnable 0 / 1: the look-ahead flag (1 = targetWorldToView holds the base view, FwHasLookAhead).
        // moveEnable 2 (Movement without guessing): the id of this frame's position sample, always >= 2; the native side then
        // always takes targetWorldToView as the base view. Written only in WarpHook.Run.
        public int moveSerial;
    }

    // BepInEx ConfigurationManager (shipped with the game) reads this by type and field name; no reference needed.
    internal sealed class ConfigurationManagerAttributes
    {
        public bool? IsAdvanced;
        /// <summary>Place within its section. ConfigurationManager lists higher numbers first.</summary>
        public int? Order;
        /// <summary>false: not listed in the F12 menu at all (the setting still works from the config file).</summary>
        public bool? Browsable;
    }

    /// <summary>Frame Warp / Mode. Stored in the config file as ExtraFrames / SingleWarp; the menu shows the Description.</summary>
    public enum FrameWarpMode
    {
        [System.ComponentModel.Description("Extra frames")] ExtraFrames = 0,
        [System.ComponentModel.Description("Single warp")] SingleWarp = 1,
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct FwStatus
    {
        public int initTried, initOk;
        public uint initResult, requirementsResult, featureSupported, createResult, lastEvalResult;
        public uint evalCount, evalFailCount, width, height;
        public float lastEvalCpuMs;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct FwPresenterStats
    {
        public int running, swapEffect, bufferCount, swapFlags;
        public uint gameFrames, extraPresents, skippedBusy, failures;
        public float lastWarpAgeMs, presentHz, gameHz, lastLockWaitMs;
    }

    /// <summary>FwPresenterGetLayerStats: another layer's swap chain (NVIDIA Smooth Motion) presents instead of the game's.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct FwLayerStats
    {
        public int layerActive, nvPresentLoaded;
        public float layerPresentsPerSec, layerStatsPerSec, gameEventsPerSec;   // ~2 s averages; layerStatsPerSec -1 = unknown
        public uint layerPresentsTotal, layerThreads, lastSyncInterval, lastFlags, snapshotFrames, snapshotsSkipped, statsSamples;
    }

    internal static class Native
    {
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] public static extern IntPtr LoadLibraryW(string path);
        [DllImport("FwNative", CharSet = CharSet.Unicode)] public static extern int FwSetup(string runtimeDllDir, string logDir);
        [DllImport("FwNative")] public static extern IntPtr FwGetRenderEventFunc();
        [DllImport("FwNative")] public static extern void FwGetStatus(out FwStatus st);
        [DllImport("FwNative")] public static extern int FwFrameSize();
        [DllImport("FwNative")] public static extern int FwHasLookAhead();
        [DllImport("FwNative")] public static extern void FwSetWaitGpu(int on);
        [DllImport("FwNative")] public static extern void FwSetCleanEdgeFill(int on);   // 0 off, 1 on
        [DllImport("FwNative")] public static extern void FwSetWarpBackend(int want);   // 0 automatic, 1 NVIDIA, 2 built-in
        [DllImport("FwNative")] public static extern int FwGetWarpBackend();            // 0 none yet, 1 NVIDIA, 2 built-in
        [DllImport("FwNative")] public static extern float FwLastGpuWaitMs();
        [DllImport("FwNative")] public static extern void FwPresenterConfigure(int enable, int targetHz, int hudMode);
        [DllImport("FwNative")] public static extern int FwPresenterGetStats(out FwPresenterStats st);

        [DllImport("FwNative")] public static extern int FwPresenterSetTuning(int key, float value);

        // Exports newer than the oldest FwNative.dll: each is tried until it turns out to be missing, then never again.
        static bool _noPresenterConfigure, _noPresenterStats, _noSetTuning;
        static readonly System.Collections.Generic.HashSet<int> _unknownKeys = new System.Collections.Generic.HashSet<int>();
        /// <summary>Returns true when the native side accepted the key (older builds return 0 for keys they do not know).</summary>
        public static bool TrySetTuning(int key, float value)
        {
            if (_noSetTuning) return false;
            int rc;
            try { rc = FwPresenterSetTuning(key, value); }
            catch (EntryPointNotFoundException) { _noSetTuning = true; Plugin.Log.LogWarning("FwNative.dll has no FwPresenterSetTuning (older build): presenter tuning ignored"); return false; }
            if (rc == 0) { if (_unknownKeys.Add(key)) Plugin.Log.LogWarning($"FwNative.dll does not know presenter tuning key {key} (older build): ignored"); return false; }
            return true;
        }
        public static bool TryPresenterConfigure(int enable, int targetHz, int hudMode)
        {
            if (_noPresenterConfigure) return false;
            try { FwPresenterConfigure(enable, targetHz, hudMode); return true; }
            catch (EntryPointNotFoundException) { _noPresenterConfigure = true; Plugin.Log.LogWarning("FwNative.dll has no FwPresenterConfigure (older build): presenter settings ignored"); return false; }
        }
        public static bool TryPresenterStats(out FwPresenterStats st, out int rc)
        {
            st = default; rc = 0;
            if (_noPresenterStats) return false;
            try { rc = FwPresenterGetStats(out st); return true; }
            catch (EntryPointNotFoundException) { _noPresenterStats = true; Plugin.Log.LogWarning("FwNative.dll has no FwPresenterGetStats (older build): no presenter stats"); return false; }
        }
        // 0.7.0, Advanced: Movement / Movement without guessing. FwHasNextMove is probed once in Plugin.Awake.
        [DllImport("FwNative")] public static extern int FwHasNextMove();
        [DllImport("FwNative")] public static extern void FwSetNextMove(int serial, float dx, float dy, float dz, float dtMs);
        [DllImport("FwNative")] static extern int FwPresenterGetLayerStats(out FwLayerStats st, int size);
        static bool _noLayerStats;
        /// <summary>Another layer's swap chain (NVIDIA Smooth Motion). False with an older FwNative.dll.</summary>
        public static bool TryLayerStats(out FwLayerStats st)
        {
            st = default;
            if (_noLayerStats) return false;
            try { return FwPresenterGetLayerStats(out st, Marshal.SizeOf(typeof(FwLayerStats))) > 0; }
            catch (EntryPointNotFoundException) { _noLayerStats = true; Plugin.Log.LogInfo("FwNative.dll has no FwPresenterGetLayerStats (older build): driver frame generation is not detected"); return false; }
        }
        // 0.7.0, Advanced: Testing / Measure latency (tuning key 45): the last completed 5 s window. [0] with ms, [1] without ms,
        // [2] game presents/s, [3] extra presents/s, [4] mean age of extra presents, [5] mean age of game presents.
        [DllImport("FwNative")] static extern int FwPresenterGetLatency([Out] float[] values, int n);
        // Readout: [0] game frames in a row with no room for an extra frame, [1] free time per game frame (ms), [2] time one extra frame takes (ms).
        [DllImport("FwNative")] static extern int FwPresenterGetPlan([Out] float[] values, int n);
        // Readout / logs: video memory in use on the graphics card (all programs) and the card's size (MB). Slow first call: worker thread.
        [DllImport("FwNative")] static extern int FwGetVideoMemory(out float usedMb, out float budgetMb);
        static bool _noVram;
        // NVIDIA cards: the driver's own figure through NVML (nvml.dll ships with the driver), read the same way
        // PerfTracker reads it, so the two show the same number. Other cards, or NVML missing: Windows' counter above.
        [StructLayout(LayoutKind.Sequential)] struct NvmlMem { public ulong Total, Free, Used; }
        [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] static extern int NvmlInit();
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] static extern int NvmlHandle(uint index, out IntPtr device);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")] static extern int NvmlMemory(IntPtr device, out NvmlMem mem);
        static int _nvml;   // 0 not tried, 1 ready, -1 not available
        static IntPtr _nvmlGpu;
        static bool TryNvml(out float usedMb, out float totalMb)
        {
            usedMb = totalMb = 0f;
            if (_nvml < 0) return false;
            try
            {
                if (_nvml == 0) _nvml = NvmlInit() == 0 && NvmlHandle(0, out _nvmlGpu) == 0 ? 1 : -1;
                if (_nvml < 0 || NvmlMemory(_nvmlGpu, out NvmlMem m) != 0 || m.Total == 0) return false;
                usedMb = m.Used / 1048576f; totalMb = m.Total / 1048576f;
                return true;
            }
            catch { _nvml = -1; return false; }
        }
        public static bool TryGetVideoMemory(out float usedMb, out float budgetMb)
        {
            if (TryNvml(out usedMb, out budgetMb)) return true;
            usedMb = budgetMb = 0f;
            if (_noVram) return false;
            try { return FwGetVideoMemory(out usedMb, out budgetMb) != 0; }
            catch (EntryPointNotFoundException) { _noVram = true; return false; }
        }
        static bool _noPlan;
        public static int TryGetPlan(float[] values)
        {
            if (_noPlan || values == null) return 0;
            try { return FwPresenterGetPlan(values, values.Length); }
            catch (EntryPointNotFoundException) { _noPlan = true; return 0; }
        }
        static bool _noLatency;
        /// <summary>Number of values written; 0 when key 45 is off, no window is complete yet, or the DLL is older.</summary>
        public static int TryGetLatency(float[] values)
        {
            if (_noLatency || values == null) return 0;
            try { return FwPresenterGetLatency(values, values.Length); }
            catch (EntryPointNotFoundException) { _noLatency = true; Plugin.Log.LogInfo("FwNative.dll has no FwPresenterGetLatency (older build): latency is not measured"); return 0; }
        }
    }

    [BepInPlugin("local.framewarp.spt", "FrameWarpSpt", Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Version = "0.7.0";
        const int LegacyFrameSize = 376;    // FwFrame before 0.5.0 (no movement fields)
        /// <summary>The native FwFrame carries the movement fields (FwFrameSize 400).</summary>
        internal static bool NativeHasMovement;
        /// <summary>The native side builds the target view from the base view when moveSerial (was reserved2) == 1 (FwHasLookAhead).</summary>
        internal static bool NativeHasLookAhead;
        /// <summary>FwHasNextMove() == 1: moveEnable = 2 and FwSetNextMove are understood (Movement without guessing).</summary>
        internal static bool NativeHasNextMove;
        internal static ConfigEntry<bool> PresenterExactHud;
        FwPresenterStats _ps; bool _psValid; float _nextReadoutStats;
        FwLayerStats _ls; bool _lsValid;   // another layer's swap chain (NVIDIA Smooth Motion), polled with _ps

        /// <summary>Description that BepInEx ConfigurationManager shows only under "Advanced settings".</summary>
        internal static ConfigDescription Adv(string text, AcceptableValueBase range = null) => new ConfigDescription(text, range, new ConfigurationManagerAttributes { IsAdvanced = true, Order = _nextOrder-- });
        /// <summary>An experiment or measuring aid: works from the config file, not listed in the F12 menu.</summary>
        internal static ConfigDescription Dev(string text, AcceptableValueBase range = null) => new ConfigDescription(text, range, new ConfigurationManagerAttributes { IsAdvanced = true, Browsable = false, Order = _nextOrder-- });
        /// <summary>Description of a main (not advanced) setting.</summary>
        internal static ConfigDescription Main(string text, AcceptableValueBase range = null) => new ConfigDescription(text, range, new ConfigurationManagerAttributes { Order = _nextOrder-- });
        // ConfigurationManager lists a section's settings by Order, highest first, and the sections in the order their first
        // setting was bound. Every setting takes the next lower number, so the menu follows the order of the Bind calls.
        static int _nextOrder = 100000;
        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> TestYaw, TestPitch;
        internal static ConfigEntry<bool> FlipProjectionY;
        internal static ConfigEntry<float> AutoTestSeconds;
        internal static ConfigEntry<string> RuntimeDir;
        internal static ConfigEntry<KeyboardShortcut> ToggleKey;
        internal static ConfigEntry<bool> LateInputEnabled;
        internal static ConfigEntry<bool> WaitForGpu;
        internal static ConfigEntry<bool> ShowReadout, ReadoutDetails;
        volatile float _vramUsed, _vramBudget; float _vramNextPoll, _vramNextLog; volatile bool _vramValid; int _vramBusy;
        float _slowNow, _slowPrev, _slowSwap;   // slowest game frame (s) of this and the previous 3 s
        float _ageSmooth, _readoutUntil; bool _applied; GUIStyle _readoutStyle;
        /// <summary>Frame Warp / Mode (was Presenter / Enabled, a bool: true = ExtraFrames).</summary>
        internal static ConfigEntry<FrameWarpMode> PresenterMode;
        /// <summary>True when Frame Warp / Mode is Extra frames (what Presenter / Enabled = true meant).</summary>
        internal static bool ExtraFrames => PresenterMode != null && PresenterMode.Value == FrameWarpMode.ExtraFrames;
        internal static ConfigEntry<int> PresenterTargetHz, PresenterHudMode;
        public enum WarpBackendMode { Automatic = 0, Nvidia = 1, BuiltIn = 2 }
        internal static ConfigEntry<WarpBackendMode> WarpBackend;
        /// <summary>This release uses NVIDIA's Frame Warp only. The built-in warp stays in the code for a later all-cards release; set false to bring it back.</summary>
        internal const bool NvidiaOnly = false;
        internal static ConfigEntry<bool> CleanEdgeFill;
        internal static ConfigEntry<float> SlideCap;
        // Presenter key 9 = how much further than the game frame's limit an extra frame may be re-aimed (3 by default).
        // With a slide cap the extra frames keep to the same cap.
        static void ApplySlideCap() { Native.TrySetTuning(9, SlideCap != null && SlideCap.Value > 0f ? 1f : 3f); }
        static void ApplyCleanFill() { try { Native.FwSetCleanEdgeFill(CleanEdgeFill.Value ? 1 : 0); } catch (EntryPointNotFoundException) { } }
        static int WantedBackend { get { return NvidiaOnly ? 1 : (int)WarpBackend.Value; } }
        /// <summary>Why Frame Warp cannot run at all this session (shown in raid); null when it can.</summary>
        static string _blockedWhy;
        internal static ConfigEntry<bool> OwnSharp;
        internal static bool HaveBackendApi;
        static int _backendSeen = -1;
        internal static bool BuiltInWarp { get { return _backendSeen == 2; } }
        /// <summary>1 NVIDIA, 2 built-in, 0 nothing running yet.</summary>
        internal static int ActiveBackend { get { if (!HaveBackendApi) return NativeReady ? 1 : 0; try { return Native.FwGetWarpBackend(); } catch (EntryPointNotFoundException) { return 1; } } }
        internal static ConfigEntry<bool> PresenterSteadyRate;
        public enum DiagPresenterMode { Normal = 0, NoExtraFrames = 1, ProtectionOnly = 2 }
        internal static ConfigEntry<DiagPresenterMode> DiagPresenter;
        internal static ConfigEntry<bool> DiagSkipSnapshots, DiagSkipHudPass, DiagSkipMask;
        // 0.7.0 presenter tuning keys 40-45 (see ApplyNewTuning)
        internal static ConfigEntry<bool> CostLog, ShowUnfilled, ProtectOnlyTest, MeasureLatency, BackOffWhenRefused;
        internal static ConfigEntry<float> ExtraRetrySeconds;
        internal static ConfigEntry<bool> LeanNoIdleHold, LeanSkipHud, LeanSkipCopies, LeanReadInPlace;
        internal static ConfigEntry<bool> CaptureDirectionCheck, MakeBugReport;
        internal static ConfigEntry<KeyboardShortcut> DirectionCheckKey;
        internal static ConfigEntry<KeyboardShortcut> BurstKey;
        public enum ReadoutSpot { TopCentre, TopRight, BottomCentre }
        internal static ConfigEntry<ReadoutSpot> ReadoutPlace;
        internal static ConfigEntry<bool> AutoBurst;
        float _burstUntil, _nextAutoBurst; int _autoBursts;
        // --- Showcase: split screen for a 60 fps clip (left = game frames only, right = Frame Warp), game fps capped ---
        internal static ConfigEntry<KeyboardShortcut> ShowcaseKey;
        internal static ConfigEntry<int> ShowcaseGameFps;
        internal static ConfigEntry<float> ShowcaseSplitPos;
        internal static ConfigEntry<bool> ShowcaseHideHud;
        // Demo / Hide HUD: the root canvases switched off for the demo (the game's HUD and other mods' canvas HUDs), to be
        // switched on again when it ends. Other mods' boxes drawn with OnGUI are not canvases and stay.
        readonly System.Collections.Generic.List<Canvas> _scHidden = new System.Collections.Generic.List<Canvas>();
        float _scHudNext;
        // Recording aid (no setting): while the demo runs, a file demo-control.txt next to the logs with lines "fps=60" and
        // "unfilled=1" sets Side-by-side demo / Game fps and Advanced: Testing / Show unfilled areas, so a script can replay one camera path at several rates without the F12 menu. Read
        // once a second; a missing file costs one File.Exists.
        float _scCtlNext; string _scCtlSeen;
        void ReadShowcaseControl()
        {
            if (Time.unscaledTime < _scCtlNext) return;
            _scCtlNext = Time.unscaledTime + 1f;
            try
            {
                string path = Path.Combine(OutDir, "demo-control.txt");
                if (!File.Exists(path)) { _scCtlSeen = null; return; }
                string t = File.ReadAllText(path).Trim();
                if (t == _scCtlSeen) return;
                _scCtlSeen = t;
                foreach (string raw in t.Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("fps=") && int.TryParse(line.Substring(4), out int f) && f >= 15 && f <= 240 && ShowcaseGameFps.Value != f)
                    { ShowcaseGameFps.Value = f; Log.LogInfo("showcase: game fps set to " + f + " by demo-control.txt"); }
                    else if (line.StartsWith("unfilled=") && ShowUnfilled != null && ShowUnfilled.Value != (line == "unfilled=1"))
                    { ShowUnfilled.Value = line == "unfilled=1"; Log.LogInfo("showcase: Show unfilled areas set to " + ShowUnfilled.Value + " by demo-control.txt"); }
                }
            }
            catch (Exception e) { Log.LogWarning("showcase: demo-control.txt: " + e.Message); }
        }
        void HideHudForShowcase()
        {
            try
            {
                foreach (Canvas c in Resources.FindObjectsOfTypeAll<Canvas>())
                {
                    if (c == null || !c.enabled || !c.isRootCanvas || !c.gameObject.activeInHierarchy || c.renderMode == RenderMode.WorldSpace) continue;
                    c.enabled = false; _scHidden.Add(c);
                }
            }
            catch (Exception e) { Log.LogWarning("showcase: could not hide the HUD: " + e.Message); }
        }
        void RestoreHudAfterShowcase()
        {
            for (int i = 0; i < _scHidden.Count; i++) { try { if (_scHidden[i] != null) _scHidden[i].enabled = true; } catch { } }
            _scHidden.Clear();
        }
        bool _showcase, _capApplied, _laChanged;
        int _savedTargetFps, _savedVsync, _wroteTargetFps, _wroteVsync;
        // --- Test/CapGameFps: the same cap (save / restore) as the showcase; the showcase wins while it is on ---
        internal static ConfigEntry<int> CapGameFps;
        bool _testCapOn, _testCapFailed; int _testCapFps, _testCapFailedAt = -1;
        // --- LowFps (pushed into LateInput every frame) ---
        internal static ConfigEntry<bool> LowFpsAdaptiveAge, LowFpsScaleMaxDelta;
        internal static ConfigEntry<bool> MouseKeepThroughStates, MouseCutFlicks;
        internal static ConfigEntry<float> LowFpsAgeFrames, LowFpsAgeCeilingMs, LowFpsConsistentMs, LowFpsMaxTurnDeg, LowFpsRefFps;
        LookAheadMode _savedLaMode;
        float _showcaseStart, _noteUntil; string _note;
        GUIStyle _scBig, _scSmall; int _scStyleHeight;
        const string ShowcaseMarkerName = "showcase-restore.txt";
        static ConfigEntry<int> ConfigVersion;
        int _lastCode;
        float _nextPresenterStats;
        internal static LateInput Late;
        internal static readonly GameLook Look = new GameLook();
        float _nextLateStatus;
        float _remLast; int _remN; double _remSumAbs, _lateSumAbs;   // status log: late yaw minus the look-ahead turn (0.7.0)
        internal static bool NativeReady;
        internal static IntPtr RenderEvent;
        internal static string OutDir;

        Camera _attached, _refusedCam;
        float _nextScan, _nextStatus;

        // ================= 0.6.3 setting names =================
        // Old section, old key, new section, new key. Each saved old value is moved once to its new name (config version 6).
        static readonly string[][] RenamedSettings =
        {
            new[] { "General", "Enabled", "Frame Warp", "On" },
            new[] { "General", "ToggleKey", "Frame Warp", "On-off key" },
            new[] { "Presenter", "Enabled", "Frame Warp", "Mode" },     // bool -> FrameWarpMode (see MigrateRenamedSettings)
            new[] { "Presenter", "TargetHz", "Extra frames", "Target fps" },
            new[] { "Presenter", "SteadyRate", "Extra frames", "Even spacing" },
            new[] { "General", "ShowReadout", "Readout", "Show" },
            new[] { "General", "ReadoutPosition", "Readout", "Position" },
            new[] { "Mask", "Laser", "Laser", "Keep laser steady" },
            new[] { "Mask", "LaserFollowsGun", "Laser", "Laser follows gun" },
            new[] { "Mask", "LaserOnTop", "Laser", "Laser on top" },
            new[] { "Mask", "LaserOnTopExperimental", "Laser", "Laser on top (test)" },
            new[] { "Mask", "LaserGlowOff", "Laser", "Glow off" },
            new[] { "Mask", "LaserStripScale", "Laser", "Strip size" },
            new[] { "Showcase", "Hotkey", "Side-by-side demo", "Key" },
            new[] { "Showcase", "GameFps", "Side-by-side demo", "Game fps" },
            new[] { "Showcase", "SplitPosition", "Side-by-side demo", "Split position" },
            new[] { "Test", "CapGameFps", "Testing", "Limit game fps" },
            new[] { "General", "WaitForGpu", "Advanced", "Wait for graphics card (costs fps)" },
            new[] { "General", "LateMouseInput", "Advanced", "Fresh mouse reading" },
            new[] { "General", "RuntimeDir", "Advanced", "NVIDIA file folder" },
            new[] { "Warp", "Backend", "Advanced", "Warp engine" },
            new[] { "Warp", "BuiltInSharp", "Advanced", "Built-in sharpening" },
            new[] { "Presenter", "ExactHud", "Advanced: HUD", "Exact HUD" },
            new[] { "Presenter", "HudMode", "Advanced: HUD", "HUD method" },
            new[] { "LowFps", "AdaptiveAge", "Advanced: Low fps", "Age limit follows fps" },
            new[] { "LowFps", "AgeFrames", "Advanced: Low fps", "Age limit in frames" },
            new[] { "LowFps", "AgeCeilingMs", "Advanced: Low fps", "Age limit max (ms)" },
            new[] { "LowFps", "ConsistentMs", "Advanced: Low fps", "Restart wait (ms)" },
            new[] { "LowFps", "ScaleTurnLimit", "Advanced: Low fps", "Turn limit grows" },
            new[] { "LowFps", "MaxTurnDeg", "Advanced: Low fps", "Turn limit max (degrees)" },
            new[] { "LowFps", "ReferenceFps", "Advanced: Low fps", "Full speed fps" },
            new[] { "LookAhead", "Mode", "Advanced: Prediction", "Look ahead" },
            new[] { "LookAhead", "Gain", "Advanced: Prediction", "Strength" },
            new[] { "LookAhead", "MaxYawDeg", "Advanced: Prediction", "Max sideways turn (degrees)" },
            new[] { "LookAhead", "MaxPitchDeg", "Advanced: Prediction", "Max up-down turn (degrees)" },
            new[] { "LookAhead", "MaxExtrapolationMs", "Advanced: Prediction", "Max time ahead (ms)" },
            new[] { "LookAhead", "MinSpeedDegPerSec", "Advanced: Prediction", "Min turn speed (degrees per second)" },
            new[] { "LookAhead", "OffWhileOptic", "Advanced: Prediction", "Off in magnified scopes" },
            new[] { "LookAhead", "ScaleWithFrameTime", "Advanced: Prediction", "Grow at low fps" },
            new[] { "LookAhead", "ScaleMax", "Advanced: Prediction", "Max growth" },
            new[] { "LateInput", "FreeLook", "Advanced: Mouse", "Free look" },
            new[] { "LateInput", "FreeLookMaxError", "Advanced: Mouse", "Free look max error" },
            new[] { "LateInput", "RememberCalibration", "Advanced: Mouse", "Remember mouse learning" },
            new[] { "Movement", "Enabled", "Advanced: Movement", "Warp movement" },
            new[] { "Movement", "InAir", "Advanced: Movement", "In the air" },
            new[] { "Movement", "InAirVertical", "Advanced: Movement", "Up and down in the air" },
            new[] { "Movement", "Strength", "Advanced: Movement", "Strength" },
            new[] { "Movement", "MaxExtrapolationMs", "Advanced: Movement", "Max time ahead (ms)" },
            new[] { "Movement", "FilterMs", "Advanced: Movement", "Smoothing (ms)" },
            new[] { "Movement", "MaxSpeed", "Advanced: Movement", "Max speed (m/s)" },
            new[] { "Movement", "InVault", "Advanced: Movement", "While vaulting" },
            new[] { "Movement", "FadeWithFps", "Advanced: Movement", "Fade at low fps" },
            new[] { "Movement", "FadeFullFps", "Advanced: Movement", "Fade full at fps" },
            new[] { "Movement", "FadeFloorFps", "Advanced: Movement", "Fade lowest at fps" },
            new[] { "Movement", "FadeFloor", "Advanced: Movement", "Fade lowest share" },
            new[] { "Diagnose", "PresenterWork", "Advanced: Find fps cost", "Extra frame work" },
            new[] { "Diagnose", "SkipSnapshotCopies", "Advanced: Find fps cost", "Skip picture copies" },
            new[] { "Diagnose", "SkipHudPass", "Advanced: Find fps cost", "Skip HUD step" },
            new[] { "Diagnose", "SkipMaskCopy", "Advanced: Find fps cost", "Skip gun mask copy" },
            new[] { "Test", "TestYawDegrees", "Advanced: Testing", "Fixed turn right (degrees)" },
            new[] { "Test", "TestPitchDegrees", "Advanced: Testing", "Fixed tilt up (degrees)" },
            new[] { "Test", "FlipProjectionY", "Advanced: Testing", "Flip camera view" },
            new[] { "Test", "AutoTestSeconds", "Advanced: Testing", "Auto test every (s)" },
            new[] { "Test", "CaptureDirectionCheck", "Advanced: Testing", "Direction check now" },
            new[] { "Test", "DirectionCheckKey", "Advanced: Testing", "Direction check key" },
            new[] { "Test", "SaveFramesKey", "Advanced: Testing", "Save pictures key" },
            new[] { "Test", "SaveFramesAutomatically", "Advanced: Testing", "Save pictures by itself" },
            new[] { "Test", "LowFpsLog", "Advanced: Testing", "Low fps log" },
            new[] { "Test", "LowFpsLogBelowFps", "Advanced: Testing", "Low fps log below" },
            new[] { "Test", "LogPauses", "Advanced: Testing", "Log pauses" },
            new[] { "Mask", "Enabled", "Advanced: Gun mask", "On" },
            new[] { "Mask", "MaskLegs", "Advanced: Gun mask", "Legs too" },
            new[] { "Mask", "IncludeTransparent", "Advanced: Gun mask", "See-through parts too" },
            new[] { "Mask", "SightGlassSeeThrough", "Advanced: Gun mask", "See through sight glass" },
            new[] { "Mask", "DebugShow", "Advanced: Gun mask", "Show mask" },
            new[] { "Mask", "FlipY", "Advanced: Gun mask", "Flip mask" },
            new[] { "Mask", "RefreshSeconds", "Advanced: Gun mask", "Refresh every (s)" },
            new[] { "Mask", "MaskGogglesTubes", "Advanced: Gun mask", "Goggles edge" },
            new[] { "Mask", "GogglesTubesMaxPercent", "Advanced: Gun mask", "Goggles edge max (%)" },
            new[] { "Mask", "SelfCheck", "Advanced: Gun mask", "Self check" },
            new[] { "Mask", "SelfCheckMaxPercent", "Advanced: Gun mask", "Self check max (%)" },
            new[] { "Safety", "EyePoseCheck", "Advanced: Safety", "Camera at eyes check" },
            new[] { "Safety", "StateChecks", "Advanced: Safety", "Camera state check" },
            new[] { "Safety", "OffWhileScoped", "Advanced: Safety", "Off in magnified scopes" },
            new[] { "Hook", "ShowWarped", "Advanced: Picture input", "Show warped picture" },
            new[] { "Hook", "DepthSource", "Advanced: Picture input", "Depth source" },
            new[] { "Hook", "PassThroughTest", "Advanced: Picture input", "Pass-through test" },
            new[] { "Hook", "DepthAtOutputRes", "Advanced: Picture input", "Depth at screen size" },
            new[] { "Hook", "DepthUvScaleX", "Advanced: Picture input", "Depth area width" },
            new[] { "Hook", "DepthUvScaleY", "Advanced: Picture input", "Depth area height" },
            new[] { "Hook", "DepthUvOffsetX", "Advanced: Picture input", "Depth area X offset" },
            new[] { "Hook", "DepthUvOffsetY", "Advanced: Picture input", "Depth area Y offset" },
            new[] { "Hook", "FlipColorV", "Advanced: Picture input", "Flip picture" },
            new[] { "Hook", "AutoDlssDepth", "Advanced: Picture input", "DLSS depth" },
            new[] { "Hook", "FlipDepthV", "Advanced: Picture input", "Flip depth" },
            new[] { "Hook", "Diagnostics", "Advanced: Picture input", "Log sizes" },
        };

        const int CurrentConfigVersion = 7;     // the last upgrade step in Awake

        /// <summary>Runs before any Bind. BepInEx keeps every line of the file that no Bind has claimed yet as an "orphan"
        /// (old section and key -> text value). Each old orphan is moved to its new name, so the Bind of the new name picks
        /// the value up; the old name then disappears from the file. Only while Internal / ConfigVersion is below 6.
        /// On any error the remaining settings keep their defaults.</summary>
        void MigrateRenamedSettings()
        {
            try
            {
                var prop = typeof(ConfigFile).GetProperty("OrphanedEntries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                var orphans = prop != null ? prop.GetValue(Config, null) as System.Collections.Generic.Dictionary<ConfigDefinition, string> : null;
                if (orphans == null) { Log.LogWarning("config: could not read the saved values of the renamed settings (BepInEx changed); they start at their defaults"); return; }
                int version = 0;
                if (orphans.TryGetValue(new ConfigDefinition("Internal", "ConfigVersion"), out string vs) && !int.TryParse(vs.Trim(), out version)) version = 0;
                if (version >= 6) return;
                int moved = 0;
                foreach (string[] r in RenamedSettings)
                {
                    try
                    {
                        var oldDef = new ConfigDefinition(r[0], r[1]);
                        if (!orphans.TryGetValue(oldDef, out string value)) continue;
                        orphans.Remove(oldDef);
                        var newDef = new ConfigDefinition(r[2], r[3]);
                        if (r[0] == "Presenter" && r[1] == "Enabled")
                        {
                            if (!bool.TryParse((value ?? "").Trim(), out bool on)) { Log.LogWarning($"config: Presenter / Enabled had an unreadable value '{value}'; Frame Warp / Mode keeps its default"); continue; }
                            value = (on ? FrameWarpMode.ExtraFrames : FrameWarpMode.SingleWarp).ToString();
                        }
                        if (orphans.ContainsKey(newDef) || Config.ContainsKey(newDef)) continue;   // already has a value under the new name
                        orphans[newDef] = value;
                        moved++;
                    }
                    catch (Exception e) { Log.LogError($"config: could not carry over {r[0]} / {r[1]}; it starts at its default: {e.Message}"); }
                }
                Log.LogInfo($"config: settings have new names in 0.6.3; {moved} saved value{(moved == 1 ? "" : "s")} carried over to the new names");
                if (moved > 0) Config.Save();
            }
            catch (Exception e) { Log.LogError("config: carrying over the renamed settings failed; they start at their defaults: " + e); }
        }

        void Awake()
        {
            Log = Logger;
            string dir = Path.GetDirectoryName(Info.Location);
            OutDir = Path.Combine(BepInEx.Paths.BepInExRootPath, "FrameWarpSpt");
            Directory.CreateDirectory(OutDir);
            // Offline SPT only: nothing of this mod starts (no native code, no helper program, no hooks) unless SPT's own
            // client files are next to it, and never next to the online game's anti-cheat files.
            try
            {
                string plugins = BepInEx.Paths.PluginPath, game = BepInEx.Paths.GameRootPath;
                bool spt = File.Exists(Path.Combine(plugins, "spt", "spt-core.dll"));
                bool live = Directory.Exists(Path.Combine(game, "BattlEye")) || File.Exists(Path.Combine(game, "EscapeFromTarkov_BE.exe"));
                if (!spt || live)
                {
                    Logger.LogError(live ? "Frame Warp is for offline SPT only and does nothing here: this looks like the online game (BattlEye files found)."
                                         : "Frame Warp is for offline SPT only and does nothing here: SPT was not found (BepInEx\\plugins\\spt\\spt-core.dll is missing).");
                    enabled = false;
                    return;
                }
            }
            catch (Exception e) { Logger.LogError("Frame Warp could not check that this is an SPT install and does nothing: " + e.Message); enabled = false; return; }
            // The native side reads the game's pictures as Direct3D 11 textures and nothing else.
            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
            {
                Logger.LogError("Frame Warp needs Direct3D 11 and does nothing here: the game runs on " + SystemInfo.graphicsDeviceType + ".");
                enabled = false;
                return;
            }
            // Before FwSetup: keeps the last session's logs and, if that session did not close normally, writes one report file.
            BugReport.Start(OutDir, Config.ConfigFilePath, Version, Logger);
            // A fresh install (no settings file yet, or one with no value in it) takes every default as bound below. The
            // upgrade steps further down are for files saved by older versions only: the 0.5.0 step would otherwise switch
            // a fresh install to Extra frames. Must be read before the first Bind (which creates the file).
            bool freshConfig = true;
            try { freshConfig = !File.Exists(Config.ConfigFilePath) || File.ReadAllText(Config.ConfigFilePath).IndexOf('=') < 0; }
            catch (Exception e) { freshConfig = false; Logger.LogWarning("config: could not look at the settings file before reading it; treated as an existing one: " + e.Message); }
            // 0.6.3: settings got player-facing names. Old saved values are moved to the new names before anything is bound.
            MigrateRenamedSettings();
            // Bind order = menu order (see Main / Adv): the main sections first, then the advanced ones.
            Enabled = Config.Bind("Frame Warp", "On", true, Main("Turns Frame Warp on or off. When on, the picture is re-aimed to your newest mouse movement, so turning the camera feels quicker."));
            ToggleKey = Config.Bind("Frame Warp", "On-off key", new KeyboardShortcut(KeyCode.F10), Main("Press in raid to turn Frame Warp on or off at once."));
            PresenterMode = Config.Bind("Frame Warp", "Mode", FrameWarpMode.ExtraFrames, Main("Extra frames: shows extra re-aimed pictures between the game's own frames. Lowest delay and smoothest turning. Single warp: re-aims each game frame once, just before it is shown. No extra pictures and fewer visual errors. Use Single warp with NVIDIA Smooth Motion or Lossless Scaling: Extra frames cannot run alongside those."));
            PresenterTargetHz = Config.Bind("Extra frames", "Target fps", 0, Main("How many pictures are shown per second, the game's own frames included. 0 = your monitor's refresh rate. A higher number than your monitor can show makes pictures you never see and costs real fps."));
            PresenterSteadyRate = Config.Bind("Extra frames", "Even spacing", true, Main("Keeps showing extra frames while you and your mouse stand still. Off: none are shown then, because they would all look the same, which saves graphics card work. Turn on if your screen flickers in brightness when you stop moving (variable refresh on some OLED and VA screens)."));
            ExtraRetrySeconds = Config.Bind("Extra frames", "Try extra frames again every (s)", 2f, Dev("New in 0.7.0. When the mod has decided that extra frames take too long to fit between the game's frames, it shows one test extra frame this often to measure again. Without it the mod could stay at zero extra frames for minutes after one slow spell. 0: never test again, as before. Needs an updated FwNative.dll."));
            ShowReadout = Config.Bind("Readout", "Show", true, Main("Shows a small line on screen in raid: whether Frame Warp is on and how much camera delay it removes."));
            ReadoutDetails = Config.Bind("Readout", "Details", true, Main("New in 0.7.0. Adds a second line: video memory in use on your graphics card (all programs together) out of its size, and the slowest frame of the last few seconds. A game that fills its video memory stutters and can freeze."));
            ReadoutPlace = Config.Bind("Readout", "Position", ReadoutSpot.TopCentre, Main("Where the readout line sits on screen."));
            LaserMask.Enabled = Config.Bind("Laser", "Keep laser steady", true, Main("Holds your laser beam and dot still with the gun, so the beam does not trail behind it on extra frames."));
            LaserMask.AfterLookAhead = Config.Bind("Laser", "Laser follows gun", false, Main("Places your laser beam after the camera's look-ahead turn, so the beam stays on the laser on your gun while you turn. Off: the game places it earlier and it trails the gun."));
            LaserMask.Overlay = Config.Bind("Laser", "Laser on top", true, Main("Draws your own laser beam and dot on top of the finished picture, so they stay with the gun on every extra frame. Works only with Laser on top (test) on as well. Off: a thin strip along the beam is held still instead."));
            LaserMask.HideGlow = Config.Bind("Laser", "Glow off", true, Main("Switches off the lit spot your own laser casts around its dot while Frame Warp is on. That light is part of the scene, so on extra frames it trails behind the dot. The beam and dot stay."));
            LaserMask.DotScale = Config.Bind("Laser", "Dot size", 2.5f, Main("Size of the held-still square around your laser dot. Raise it if a red ring slides away from the dot while you turn (the dot's glow reaching past the square); lower it if a patch of wall around the dot visibly stands still. 1 = as before 0.7.0.", new AcceptableValueRange<float>(0.5f, 8f)));
            LaserMask.StripScale = Config.Bind("Laser", "Strip size", 1.5f, Main("Width of the held-still strip along your laser beam, in beam widths."));
            ShowcaseKey = Config.Bind("Side-by-side demo", "Key", new KeyboardShortcut(KeyCode.F7), Main("Press in raid to turn the side-by-side demo on or off: a split screen for recording a clip. Left half = the game alone, right half = with Frame Warp, same moment. While it is on, the game is held to Game fps and look-ahead is paused. Both come back when you press it again or the raid ends."));
            ShowcaseGameFps = Config.Bind("Side-by-side demo", "Game fps", 30, Main("Frame rate the game itself is held to during the demo, so a 60 fps recording can show the difference. 30, 20 or 15 divide 60 evenly and give the cleanest clip. Up to 240: pick a rate a little below what your game reaches uncapped to see extra frames at high fps.", new AcceptableValueRange<int>(15, 240)));
            ShowcaseSplitPos = Config.Bind("Side-by-side demo", "Split position", 0.5f, Main("Where the dividing line sits, as a share of the screen width from the left.", new AcceptableValueRange<float>(0.2f, 0.8f)));
            ShowcaseHideHud = Config.Bind("Side-by-side demo", "Hide HUD", true, Main("During the demo, hides the game's HUD and other mods' HUDs so only the picture and the two captions are on screen. Everything comes back when the demo ends. Boxes that other mods draw the old way (PerfTracker's, for example) stay: hide those with their own key."));
            MakeBugReport = Config.Bind("Testing", "Make bug report now", false, Main("Turn on to write one file with everything a bug report needs (logs, settings, plugin list, PC details): BepInEx/FrameWarpSpt/" + BugReport.FileName + ". Switches itself off again. After a crash or freeze you do not need this: the next game start writes FrameWarp-crash-report-<time>.txt in the same folder by itself."));
            CapGameFps = Config.Bind("Testing", "Limit game fps", 0, Main("Holds the game's own frame rate to this many fps in raid, with Frame Warp and everything else left on, to try low fps on a fast PC. 0 = off. 1 to 14 count as 15. Works at once. The game's own frame limit and vSync come back when you set 0, leave the raid or close the game. During the side-by-side demo, the demo's own limit wins.", new AcceptableValueRange<int>(0, 120)));
            // ---- advanced ----
            WaitForGpu = Config.Bind("Advanced", "Wait for graphics card (costs fps)", false, Adv("Reads the mouse after the graphics card has finished the frame, as Reflex 2 does. Costs about 20 fps. Off: the mouse is read when the frame is handed to the graphics card."));
            LateInputEnabled = Config.Bind("Advanced", "Fresh mouse reading", true, Adv("Re-aims each frame to your newest mouse position. This is what Frame Warp does. Off: only the fixed test turn under Advanced: Testing applies."));
            RuntimeDir = Config.Bind("Advanced", "NVIDIA file folder", dir, Adv("Folder that holds your own copy of nvngx_latewarp.dll."));
            WarpBackend = Config.Bind("Advanced", "Warp engine", WarpBackendMode.Automatic, Adv("Automatic: NVIDIA's Frame Warp when its file is there and the card takes it, else the built-in warp (any card). Nvidia: NVIDIA's only. BuiltIn: the built-in warp only."));
            CleanEdgeFill = Config.Bind("Advanced: Picture input", "Clean edge fill", false, Adv("Fills the strips the warp uncovers at the screen edges and beside the gun with a soft continuation of the picture, instead of stretched or flickering pixels. Costs some graphics card time on every picture. Off: as before."));
            OwnSharp = Config.Bind("Advanced", "Built-in sharpening", false, Adv("Built-in warp only: takes the nearest pixel instead of blending neighbours. Sharper while turning, slightly jagged edges."));
            PresenterSteadyRate.SettingChanged += (s2, e2) => ApplyTuning();
            OwnSharp.SettingChanged += (s3, e3) => ApplyTuning();
            PresenterExactHud = Config.Bind("Advanced: HUD", "Exact HUD", false, Adv("Takes a copy of the screen before the HUD is drawn, so extra frames keep the HUD exactly. Off: the HUD is found by comparing pictures (the older way)."));
            PresenterHudMode = Config.Bind("Advanced: HUD", "HUD method", 1, Adv("How extra frames keep the HUD in place. Leave at 1."));
            MouseKeepThroughStates = Config.Bind("Advanced: Mouse", "Keep warping through state changes", true, Adv("Keeps the warp going when you start to sprint or jump, land, or aim in or out. In those moments it turns the view only as far as the slowest possible movement allows. So it may show less turn than the game then makes, never more. Off: the warp pauses for those moments, as before."));
            MouseCutFlicks = Config.Bind("Advanced: Mouse", "Cut fast flicks to the turn limit", true, Adv("When the game limits how fast you can turn (for example while sprinting) and the mouse moves further in one frame than that, the warp shows the turn up to the limit instead of none. Very large jumps of the mouse are still ignored, as before. Always on since 0.7.0: this switch is kept for old settings files and no longer does anything (off made the warp and the extra frames drop out in fast sprint turns)."));
            SlideCap = Config.Bind("Advanced: Mouse", "Most slide per picture (degrees)", 0f, Dev("New in 0.7.0. Limits how far one picture is slid to catch up with the mouse. In a hard flick the warp has to make up a wide strip at the screen edge (a smear or a repeated piece of the scene); with a limit that strip stays narrow, and the view trails the mouse a little during the fastest part of the flick. Normal turns are not affected. Try 6. 0 = no limit, as before.", new AcceptableValueRange<float>(0f, 45f)));
            SlideCap.SettingChanged += (sc1, sc2) => ApplySlideCap();
            LowFpsAdaptiveAge = Config.Bind("Advanced: Low fps", "Age limit follows fps", true, Adv("Lets the age limit for the mouse reading follow the game's frame time: Age limit in frames x frame time, never below 50 ms and never above Age limit max. With a fixed 50 ms limit the warp switched on and off at 30 fps and was mostly off at 20 fps. Also skips a frame whose mouse reading is already too old (a hitch). Off: fixed 50 ms, as before."));
            LowFpsAgeFrames = Config.Bind("Advanced: Low fps", "Age limit in frames", 3f, Adv("Age limit in game frames, used by Age limit follows fps. Extra frames use 3 as well."));
            LowFpsAgeCeilingMs = Config.Bind("Advanced: Low fps", "Age limit max (ms)", 150f, Adv("Largest age limit. A mouse reading older than this is never used (long hitch or freeze), whatever the frame rate."));
            LowFpsConsistentMs = Config.Bind("Advanced: Low fps", "Restart wait (ms)", 135f, Adv("How long the game must be seen turning with the mouse before the warp starts again after a break, at least 3 and at most 12 frames. Only below Full speed fps: at and above it always 12 frames, just below it 9, at 30 fps 5 instead of 12. 0 = always 12 frames, as before."));
            LowFpsScaleMaxDelta = Config.Bind("Advanced: Low fps", "Turn limit grows", true, Adv("Below Full speed fps, lets the largest late turn (15 degrees) grow with the frame time, up to Turn limit max. A refused turn shows the game's older view for that frame (a snap back), and at 30 fps a fast flick covers twice the angle per game frame. The game's own turn limit still applies. Off: 15 degrees, as before."));
            LowFpsMaxTurnDeg = Config.Bind("Advanced: Low fps", "Turn limit max (degrees)", 45f, Adv("The most the grown turn limit can reach."));
            LowFpsRefFps = Config.Bind("Advanced: Low fps", "Full speed fps", 60f, Adv("At and above this frame rate nothing grows (turn limit, look-ahead). Below it they grow with the frame time (x2 at 30 fps)."));
            MoveTracker.LowFpsReach = Config.Bind("Advanced: Low fps", "Longer movement reach at low fps", false, Dev("New in 0.7.0, not yet tried in a raid. At low fps (most of all below 30 fps) the extra frames keep turning with the mouse for longer than they keep moving with you (Advanced: Movement / Max time ahead, 50 ms), so sideways movement stops before the next game frame arrives and then jumps. When on, that time grows in step with the mouse reading's age limit (Age limit follows fps): below 60 fps 3 game frames, up to 150 ms. Off: as before."));
            LookAhead.BindConfig(Config);
            MoveTracker.BindConfig(Config);
            // Find fps cost: what do the extra frames cost? Each switch removes one part of their work, live. For testing only.
            DiagPresenter = Config.Bind("Advanced: Find fps cost", "Extra frame work", DiagPresenterMode.Normal, Adv("Shows what extra frames cost in real fps. NoExtraFrames: pictures are still copied every frame, but no extra frame is made or shown (you see only game frames). ProtectionOnly: no copies either; only the graphics card lock stays on, so its cost alone is left. Normal: as usual. Goes back to Normal at every game start."));
            DiagSkipSnapshots = Config.Bind("Advanced: Find fps cost", "Skip picture copies", false, Adv("Test: stops copying the game's picture, depth and gun mask for the extra frames. Breaks the re-aim: extra frames re-aim an old picture, the HUD check sees most of the screen as changed, and turning feels as if Extra frames were off. Goes back to off at every game start."));
            DiagSkipHudPass = Config.Bind("Advanced: Find fps cost", "Skip HUD step", false, Adv("Test: skips the HUD step of the extra frames. Breaks the HUD: it is missing on extra frames, so it flickers. For about the first second of a raid the step still runs. Goes back to off at every game start."));
            DiagSkipMask = Config.Bind("Advanced: Find fps cost", "Skip gun mask copy", false, Adv("Test: stops copying the gun mask. Breaks the gun: it slides with the scene on extra frames. Goes back to off at every game start."));
            // Diagnose settings are for one session: a saved non-default value would break the next raids without notice.
            if (DiagPresenter.Value != DiagPresenterMode.Normal || DiagSkipSnapshots.Value || DiagSkipHudPass.Value || DiagSkipMask.Value)
            {
                Log.LogWarning($"diagnose: settings were saved as Extra frame work {DiagPresenter.Value}, Skip picture copies {DiagSkipSnapshots.Value}, Skip HUD step {DiagSkipHudPass.Value}, Skip gun mask copy {DiagSkipMask.Value}; reset to Normal / off (they apply to one session only)");
                DiagPresenter.Value = DiagPresenterMode.Normal; DiagSkipSnapshots.Value = false; DiagSkipHudPass.Value = false; DiagSkipMask.Value = false;
            }
            DiagPresenter.SettingChanged += (s4, e4) => ApplyDiagnose(26, (float)(int)DiagPresenter.Value);
            DiagSkipSnapshots.SettingChanged += (s5, e5) => ApplyDiagnose(27, DiagSkipSnapshots.Value ? 1f : 0f);
            DiagSkipHudPass.SettingChanged += (s6, e6) => ApplyDiagnose(28, DiagSkipHudPass.Value ? 1f : 0f);
            DiagSkipMask.SettingChanged += (s7, e7) => ApplyDiagnose(29, DiagSkipMask.Value ? 1f : 0f);
            // 0.7.0: presenter savings, presenter tuning key 43 (one bit each). Saved and kept like any setting (not reset at start).
            LeanNoIdleHold = Config.Bind("Advanced: Performance", "Do not hold up the game while idle", false, Dev("New in 0.7.0. Experimental, not yet measured. While no extra frame is being made, the extra-frame helper does not make the game wait for it. Needs an updated FwNative.dll. Off: same as before."));
            LeanSkipHud = Config.Bind("Advanced: Performance", "Skip unused HUD work", false, Dev("New in 0.7.0. Experimental, not yet measured. Skips HUD steps of the extra frames whose result would not be used. Needs an updated FwNative.dll. Off: same as before."));
            LeanSkipCopies = Config.Bind("Advanced: Performance", "Skip copies when no extra frame follows", false, Dev("New in 0.7.0. Experimental, not yet measured. Does not copy the game's picture for the extra frames when none will be made before the next game frame. Needs an updated FwNative.dll. Off: same as before."));
            LeanReadInPlace = Config.Bind("Advanced: Performance", "Read pictures in place", false, Dev("New in 0.7.0. Experimental, not yet measured. The extra frames read the game's pictures where they are instead of from a copy, where that is safe. Needs an updated FwNative.dll. Off: same as before."));
            TestYaw = Config.Bind("Advanced: Testing", "Fixed turn right (degrees)", 0f, Adv("Test: re-aims every frame to a camera turned this far right."));
            TestPitch = Config.Bind("Advanced: Testing", "Fixed tilt up (degrees)", 0f, Adv("Test: re-aims every frame to a camera tilted this far up."));
            FlipProjectionY = Config.Bind("Advanced: Testing", "Flip camera view", true, Adv("Test: hands NVIDIA's warp the camera view upside down, the way the game stores its picture. Leave on."));
            AutoTestSeconds = Config.Bind("Advanced: Testing", "Auto test every (s)", 0f, Adv("If above 0: switches between no turn, the fixed turn and the fixed tilt every this many seconds and saves a screenshot of each."));
            CaptureDirectionCheck = Config.Bind("Advanced: Testing", "Direction check now", false, Adv("Turn on (or press Direction check key) in raid: saves BepInEx/FrameWarpSpt/dircheck_*.png for no turn, 3 degrees right, no turn, 3 degrees down. Turns itself off."));
            DirectionCheckKey = Config.Bind("Advanced: Testing", "Direction check key", new KeyboardShortcut(KeyCode.F9), Adv("Starts the direction check."));
            BurstKey = Config.Bind("Advanced: Testing", "Save pictures key", new KeyboardShortcut(KeyCode.F8), Adv("Press when something looks wrong: saves the next 32 pictures shown (about a tenth of a second) in BepInEx\\FrameWarpSpt\\burst-<time>, for a bug report. Causes a short stutter."));
            AutoBurst = Config.Bind("Advanced: Testing", "Save pictures by itself", false, Adv("Saves pictures by itself while you turn, up to 4 times per session. For bug hunting."));
            LowFpsLog.Enabled = Config.Bind("Advanced: Testing", "Low fps log", true, Adv("While the game runs below Low fps log below: writes one log line every 10 s with game fps, share of frames re-aimed, why the others were not, turn size and the low fps limits in use."));
            LowFpsLog.BelowFps = Config.Bind("Advanced: Testing", "Low fps log below", 45f, Adv("Game fps below which Low fps log writes its lines."));
            MoveTracker.LogPauses = Config.Bind("Advanced: Testing", "Log pauses", true, Adv("Writes every pause and restart of the warp and of the movement warp to the BepInEx log, with the frame number, the reason and how you were moving. At most one line every 1.5 s."));
            CostLog = Config.Bind("Advanced: Testing", "Cost log", false, Dev("New in 0.7.0. Writes a line every 10 seconds to fwnative.log with how long each step of Frame Warp takes. Needs an updated FwNative.dll. Off: as before."));
            ShowUnfilled = Config.Bind("Advanced: Testing", "Show unfilled areas", false, Adv("New in 0.7.0. Paints black every spot the warp could not fill, so you can see how much is being made up. For looking, not for play. Needs an updated FwNative.dll. Off: as before."));
            ProtectOnlyTest = Config.Bind("Advanced: Testing", "Thread safety only (fps test)", false, Dev("New in 0.7.0. For measuring only. With Mode on Single warp, switches on the graphics thread safety that Extra frames needs, without making extra frames, so you can see what that alone costs in game fps. Does nothing while Extra frames is running. fwnative.log says whether it took effect. It shows the least that thread safety costs; with extra frames competing it can cost more. Needs an updated FwNative.dll. Off: as before."));
            BackOffWhenRefused = Config.Bind("Advanced: Testing", "Pause extra frames the screen refuses (fps test)", false, Dev("New in 0.7.0. For measuring only, Extra frames mode. When the graphics card is the limit, Windows can refuse an extra frame after the mod has already drawn it, which costs game fps and shows nothing. On: after three refusals in a row the mod stops making extra frames for seven game frames, then tries again. In the test program this won back most of the lost fps; not yet tried in a raid. Extra frames can take a moment longer to come back. Needs an updated FwNative.dll. Off: as before."));
            MeasureLatency = Config.Bind("Advanced: Testing", "Measure latency", false, Adv("New in 0.7.0. Measures the real camera delay: from your PC receiving a mouse movement to the picture with that movement being handed to the screen, with the mod and without it. Written to fwnative.log every 5 seconds and shown in the on-screen readout. Mouse and monitor delay are not in it. Needs an updated FwNative.dll. Off: as before."));
            WeaponMask.BindConfig(Config);
            RecoverShowcaseMarker();
            SceneGates.BindConfig(Config);
            WarpHook.BindConfig(Config);
            OverlayRedraw.BindConfig(Config);
            LightFix.BindConfig(Config);
            ConfigVersion = Config.Bind("Internal", "ConfigVersion", 0, Adv("Do not edit."));
            if (freshConfig && ConfigVersion.Value < CurrentConfigVersion) { ConfigVersion.Value = CurrentConfigVersion; Logger.LogInfo("config: new settings file, all defaults (Frame Warp / Mode: " + PresenterMode.Value + ")"); }
            // 0.4.0 changed the WaitForGpu default to false; an older config file still holds the old default (true).
            if (ConfigVersion.Value < 4)
            {
                if (WaitForGpu.Value) { WaitForGpu.Value = false; Logger.LogInfo("config upgraded to 0.4.0: Advanced / Wait for graphics card set to false (new default; set it back to true if you want it)"); }
                ConfigVersion.Value = 4;
            }
            // 0.5.0: "just works" defaults. A saved file keeps old values over new Bind defaults, so set them once.
            if (ConfigVersion.Value < 5)
            {
                if (PresenterMode.Value != FrameWarpMode.ExtraFrames) { PresenterMode.Value = FrameWarpMode.ExtraFrames; Logger.LogInfo("config upgraded to 0.5.0: Frame Warp / Mode set to Extra frames (new default)"); }
                if (!ShowReadout.Value) { ShowReadout.Value = true; Logger.LogInfo("config upgraded to 0.5.0: Readout / Show set to true (new default)"); }
                if (WaitForGpu.Value) { WaitForGpu.Value = false; Logger.LogInfo("config upgraded to 0.5.0: Advanced / Wait for graphics card set to false (new default)"); }
                if (!WeaponMask.Enabled.Value) { WeaponMask.Enabled.Value = true; Logger.LogInfo("config upgraded to 0.5.0: Advanced: Gun mask / On set to true (new default)"); }
                if (WeaponMask.DebugShow.Value) { WeaponMask.DebugShow.Value = false; Logger.LogInfo("config upgraded to 0.5.0: Advanced: Gun mask / Show mask set to false"); }
                if (PresenterExactHud.Value) PresenterExactHud.Value = false;   // flickers on the real HUD (raid 17:13)
                // Movement stays as the user set it (default on since the DLSS depth fix, raid 17:50).
                ConfigVersion.Value = 5;
            }
            // 0.6.3: renamed settings (MigrateRenamedSettings, at the top of Awake, moved the old values; this marks it done).
            if (ConfigVersion.Value < 6) ConfigVersion.Value = 6;
            // 0.6.6: the built-in warp is back. Saved files hold Nvidia from the versions that allowed nothing else.
            if (ConfigVersion.Value < 7) { if (WarpBackend.Value == WarpBackendMode.Nvidia) WarpBackend.Value = WarpBackendMode.Automatic; ConfigVersion.Value = 7; }

            if (Native.LoadLibraryW(Path.Combine(dir, "FwNative.dll")) == IntPtr.Zero)
            {
                Log.LogError("FwNative.dll failed to load, error " + Marshal.GetLastWin32Error());
                return;
            }
            int haveRuntime = Native.FwSetup(RuntimeDir.Value, OutDir);
            if (haveRuntime == 0)
            {
                if (WarpBackend.Value == WarpBackendMode.Nvidia) { _blockedWhy = "Frame Warp is off: nvngx_latewarp.dll is missing and Warp engine is set to Nvidia."; Log.LogError("nvngx_latewarp.dll not found in " + RuntimeDir.Value + " and Advanced / Warp engine is set to Nvidia. Frame Warp stays off. Set Warp engine to Automatic to use the built-in warp."); return; }
                Log.LogInfo("nvngx_latewarp.dll not found in " + RuntimeDir.Value + ": using the built-in warp, which runs on any graphics card.");
            }
            try { Native.FwSetWarpBackend(WantedBackend); WarpBackend.SettingChanged += (s0, e0) => Native.FwSetWarpBackend(WantedBackend); HaveBackendApi = true; }
            catch (EntryPointNotFoundException) { if (haveRuntime == 0) { Log.LogError("FwNative.dll is an older build without the built-in warp, and NVIDIA's file is missing. Frame Warp stays off."); return; } }
            int managed; unsafe { managed = sizeof(FwFrame); }
            int nativeSize = Native.FwFrameSize();
            try { NativeHasLookAhead = nativeSize == managed && Native.FwHasLookAhead() == 1; } catch (EntryPointNotFoundException) { NativeHasLookAhead = false; }
            try { NativeHasNextMove = nativeSize == managed && Native.FwHasNextMove() == 1; } catch (EntryPointNotFoundException) { NativeHasNextMove = false; }
            if (nativeSize == managed) NativeHasMovement = true;
            else if (nativeSize == LegacyFrameSize)
                Log.LogWarning($"FwFrame: FwNative.dll is an older build (size {nativeSize}, this plugin {managed}): rotation warp runs, movement warp is off until FwNative.dll is updated");
            else { Log.LogError($"FwFrame size mismatch: native {nativeSize} managed {managed} (expected {managed}, or {LegacyFrameSize} for a pre-0.5.0 FwNative.dll). Frame Warp stays off."); return; }
            RenderEvent = Native.FwGetRenderEventFunc();
            NativeReady = true;
            ApplyCleanFill(); CleanEdgeFill.SettingChanged += (s1, e1) => ApplyCleanFill();
            Native.FwSetWaitGpu(WaitForGpu.Value ? 1 : 0);
            WaitForGpu.SettingChanged += (s, e) => Native.FwSetWaitGpu(WaitForGpu.Value ? 1 : 0);
            Enabled.SettingChanged += (s, e) => ApplyPresenter();
            PresenterMode.SettingChanged += (s, e) => ApplyPresenter();
            PresenterTargetHz.SettingChanged += (s, e) => ApplyPresenter();
            PresenterHudMode.SettingChanged += (s, e) => ApplyPresenter();
            PresenterExactHud.SettingChanged += (s, e) => ApplyTuning();
            MoveTracker.Enabled.SettingChanged += (s, e) => ApplyTuning();
            MoveTracker.OnBuiltIn.SettingChanged += (s, e) => ApplyTuning();
            MoveTracker.FilterMs.SettingChanged += (s, e) => ApplyTuning();
            CostLog.SettingChanged += (s8, e8) => SendNewKey(40, false);
            ShowUnfilled.SettingChanged += (s9, e9) => SendNewKey(41, false);
            ProtectOnlyTest.SettingChanged += (s13, e13) => SendNewKey(44, false);
            MeasureLatency.SettingChanged += (s14, e14) => SendNewKey(45, false);
            BackOffWhenRefused.SettingChanged += (s16, e16) => SendNewKey(47, false);
            ExtraRetrySeconds.SettingChanged += (s15, e15) => SendNewKey(46, false);
            LookAhead.MoveFollowsDelay.SettingChanged += (s10, e10) => SendNewKey(42, false);
            LookAhead.InputDelayMs.SettingChanged += (s11, e11) => { if (LookAhead.MoveFollowsDelay.Value) SendNewKey(42, false); };
            foreach (var lean in new[] { LeanNoIdleHold, LeanSkipHud, LeanSkipCopies, LeanReadInPlace })
                lean.SettingChanged += (s12, e12) => SendNewKey(43, false);
            ApplyPresenter();
            ApplyTuning();
            ApplyDiagnoseAll();
            WarpHook.Install(this);
            LookAhead.Install();
            MoveTracker.NoGuessSupportLog();
            MoveTracker.NoGuess.SettingChanged += (s13, e13) => MoveTracker.NoGuessSupportLog();
            // The Laser settings are bound at the top of Awake (menu order).
            LaserMask.Install();
            try
            {
                Late = new LateInput();
                bool started = Late.Start(Path.Combine(dir, "lateinput_helper.exe"));
                Log.LogInfo("late mouse input source started: " + started);
                gameObject.AddComponent<EarlyFrame>();
            }
            catch (Exception e) { Late = null; Log.LogError("late mouse input unavailable: " + e); }
            Log.LogInfo("FrameWarpSpt " + Version + " loaded; runtime dir " + RuntimeDir.Value + "; graphics API " + SystemInfo.graphicsDeviceType + "; native movement fields " + NativeHasMovement);
        }

        // Presenter tuning keys of the 0.5.0 contract: 20 HUD method, 21 movement warp in extra frames, 22 velocity filter ms.
        static void ApplyTuning()
        {
            if (!NativeReady) return;
            bool hud = Native.TrySetTuning(20, PresenterExactHud.Value ? 1f : 0f);
            bool mv = Native.TrySetTuning(21, MoveTracker.Wanted && NativeHasMovement ? 1f : 0f);
            ApplySlideCap();
            Native.TrySetTuning(13, PresenterSteadyRate.Value ? 0f : 1f);   // key 13 = skip presents when nothing changed
            Native.TrySetTuning(25, OwnSharp.Value ? 1f : 0f);              // key 25 = built-in warp: nearest pixel
            bool fl = Native.TrySetTuning(22, 0f);   // MoveTracker already low-passes the velocity; a second filter in native would double the lag
            Log.LogInfo($"presenter tuning: exact HUD {PresenterExactHud.Value} (accepted {hud}), movement {MoveTracker.Wanted && NativeHasMovement} (accepted {mv}), filter {MoveTracker.FilterMs.Value:F0} ms (accepted {fl})");
            ApplyNewTuning();
        }

        // 0.7.0 presenter tuning keys (native side: off = 0 = as before): 40 cost log (30 when on, the value the native side expects),
        // 41 show unfilled areas, 42 movement delay in ms, 43 savings bits (Advanced: Performance). Kept from the config, not
        // reset at start. With ApplyTuning (start) only a non-zero value is sent, so with everything off nothing new reaches
        // FwNative.dll (an older build logs one warning per unknown key, and that is all: TrySetTuning never fails hard).
        // A setting change always sends.
        static float NewKeyValue(int key)
        {
            switch (key)
            {
                case 40: return CostLog.Value ? 30f : 0f;
                case 41: return ShowUnfilled.Value ? 1f : 0f;
                case 42: return LookAhead.MoveFollowsDelay.Value ? Mathf.Clamp(LookAhead.InputDelayMs.Value, 0f, 30f) : 0f;
                case 43:
                    return (LeanNoIdleHold.Value ? 1 : 0) | (LeanSkipHud.Value ? 2 : 0)
                         | (LeanSkipCopies.Value ? 8 : 0) | (LeanReadInPlace.Value ? 16 : 0);
            }
            if (key == 44) return ProtectOnlyTest.Value ? 1f : 0f;
            if (key == 45) return MeasureLatency.Value ? 1f : 0f;
            if (key == 46) return Mathf.Clamp(ExtraRetrySeconds.Value, 0f, 60f);
            if (key == 47) return BackOffWhenRefused.Value ? 1f : 0f;
            return 0f;
        }
        static void SendNewKey(int key, bool startup)
        {
            if (!NativeReady) return;
            float v = NewKeyValue(key);
            if (startup && v == 0f) return;
            bool ok = Native.TrySetTuning(key, v);
            Log.LogInfo($"presenter tuning: key {key} = {v} ({(ok ? "accepted" : "not known to this FwNative.dll, nothing happens")})");
        }
        static void ApplyNewTuning() { for (int k = 40; k <= 47; k++) SendNewKey(k, true); }

        // Diagnose keys 26-29 exist only in newer FwNative builds. They are reset to their defaults at start (see Awake) and
        // sent when a setting changes; TrySetTuning returns false on a build without them and nothing else happens.
        static void ApplyDiagnose(int key, float value)
        {
            if (!NativeReady) return;
            if (Native.TrySetTuning(key, value)) Log.LogInfo($"diagnose: tuning key {key} = {value}");
            else Log.LogWarning($"diagnose: this FwNative.dll has no tuning key {key}; the Diagnose setting does nothing");
        }
        static void ApplyDiagnoseAll()
        {
            if (DiagPresenter.Value != DiagPresenterMode.Normal) ApplyDiagnose(26, (float)(int)DiagPresenter.Value);
            if (DiagSkipSnapshots.Value) ApplyDiagnose(27, 1f);
            if (DiagSkipHudPass.Value) ApplyDiagnose(28, 1f);
            if (DiagSkipMask.Value) ApplyDiagnose(29, 1f);
        }

        static readonly float[] _plan = new float[3];
        static float _planNextPoll, _noRoomUntil, _noRoomCost, _noRoomOpen;
        static string OnLabel() { return _backendSeen == 2 ? "Frame Warp ON (built-in)" : "Frame Warp ON"; }

        // Presenter follows its own switch AND the master switch (F10 off = presenter off).
        static void ApplyPresenter()
        {
            if (!NativeReady) return;
            bool on = Enabled.Value && ExtraFrames;
            // 0 = automatic. With NVIDIA's warp (RTX cards): as many as fit. With the built-in warp, which also has to run
            // on small cards: the monitor's refresh rate (the native side's meaning of 0).
            int hz = Math.Max(0, PresenterTargetHz.Value);
            // 0 = automatic: the native presenter then uses the monitor's refresh rate (frames above it are never displayed and cost real fps).
            if (Native.TryPresenterConfigure(on ? 1 : 0, hz, PresenterHudMode.Value))
                Log.LogInfo($"presenter: {(on ? "ON" : "OFF")} target {hz} Hz (setting {PresenterTargetHz.Value}, 0 = automatic) hud mode {PresenterHudMode.Value}");
        }

        // ================= Showcase =================
        // Left part of the screen: added to the no-warp mask (WeaponMask.ShowcaseSplit), so on every shown frame it is the
        // game's own picture, which changes only GameFps times a second. Right part: warped to the newest mouse position on
        // every shown frame. Look-ahead is paused while it runs: it renders each game frame turned slightly ahead of the
        // mouse, so without the warp the left half would not be the plain game picture.

        static bool InRaid()
        {
            try
            {
                if (!Comfort.Common.Singleton<EFT.GameWorld>.Instantiated) return false;
                EFT.GameWorld gw = Comfort.Common.Singleton<EFT.GameWorld>.Instance;
                return gw != null && gw.MainPlayer != null;
            }
            catch (Exception) { return false; }
        }

        void Note(string text, float seconds = 4f)
        {
            _note = text; _noteUntil = Time.unscaledTime + seconds;
            Log.LogInfo("showcase: " + text);
        }

        string ShowcaseBlocker()
        {
            if (!NativeReady) return "Frame Warp did not start (see the BepInEx log)";
            if (!Enabled.Value) return "Frame Warp is OFF - press " + ToggleKey.Value + " first";
            if (!InRaid() || Camera.main == null) return "only works in a raid";
            if (Cursor.visible) return "close the menu / inventory first";
            if (!WarpHook.IsAttached) return "Frame Warp is not attached to the camera yet - try again in a second";
            if (!ExtraFrames) return "needs Frame Warp / Mode set to Extra frames (the extra frames are what the right half shows)";
            if (WeaponMask.Enabled == null || !WeaponMask.Enabled.Value) return "needs Advanced: Gun mask / On turned on (the left half is held through the no-warp mask)";
            if (WeaponMask.DebugShow != null && WeaponMask.DebugShow.Value) return "Advanced: Gun mask / Show mask is on";
            if (WarpHook.MaskPassedFrame < Time.frameCount - 5) return "no-warp mask not available (" + WarpHook.MaskStatus + ")";
            if (!_applied)
            {
                string idle = WarpHook.LastGateReason ?? (Late != null && Late.Reason != "ok" ? Late.Reason : null) ?? "waiting";
                return "Frame Warp is idle (" + idle + ") - move the mouse a little and try again";
            }
            return null;
        }

        void ToggleShowcase()
        {
            if (_showcase) { StopShowcase("turned off (hotkey)"); Note("off - game frame rate and look-ahead restored", 3f); return; }
            string why = ShowcaseBlocker();
            if (why != null) { Note("not started: " + why); return; }
            StartShowcase();
        }

        void StartShowcase()
        {
            try
            {
                if (LookAhead.Mode != null && LookAhead.Mode.Value != LookAheadMode.Off)
                {
                    _savedLaMode = LookAhead.Mode.Value;
                    WriteShowcaseMarker(_savedLaMode.ToString());   // a crash mid-showcase is undone at the next start
                    bool save = Config.SaveOnConfigSet;
                    Config.SaveOnConfigSet = false;                 // a temporary change: keep it out of the config file
                    try { LookAhead.Mode.Value = LookAheadMode.Off; } finally { Config.SaveOnConfigSet = save; }
                    _laChanged = true;
                }
                // The cap's saved values are taken by ApplyCap only when no cap is applied yet: with Test/CapGameFps on, the
                // game's own values were saved by it and stay the ones that get restored.
                _showcase = true; _showcaseStart = Time.unscaledTime;
                _testCapOn = false;   // the showcase owns the cap now; Test/CapGameFps is applied again after it
                ApplyShowcaseCap();
                WeaponMask.ShowcaseSplit = Mathf.Clamp(ShowcaseSplitPos.Value, 0.2f, 0.8f);
                _noteUntil = 0f;
                Log.LogInfo($"showcase: ON (game fps {Application.targetFrameRate}, was target {_savedTargetFps} vSync {_savedVsync}; look-ahead {(_laChanged ? "paused, was " + _savedLaMode : "already off")}; split {WeaponMask.ShowcaseSplit:F2}; presenter target {EffectivePresenterHz()} Hz)");
            }
            catch (Exception e) { Log.LogError("showcase: could not start: " + e); StopShowcase("error while starting"); Note("not started: error (see the BepInEx log)"); }
        }

        // Unity ignores targetFrameRate while vSyncCount > 0, so both are set. The game writes both again in
        // GraphicsSettingsController.ChangeFramerate (screen switches, e.g. menu / inventory, and settings changes), not
        // every frame: a value that differs from what was written here is the game's newer choice, kept for the restore.
        void ApplyShowcaseCap() { ApplyCap(Mathf.Clamp(ShowcaseGameFps.Value, 15, 240), "showcase"); }

        // One cap, two users (Showcase, Test/CapGameFps): the game's own values are saved once, when the first cap goes on,
        // and RestoreCap puts them back; switching between the two only writes the new fps.
        void ApplyCap(int fps, string who)
        {
            int curT = Application.targetFrameRate, curV = QualitySettings.vSyncCount;
            if (!_capApplied) { _savedTargetFps = curT; _savedVsync = curV; }
            // Per field: the game can write only one of them (ChangeVSync writes vSyncCount alone).
            if (_capApplied && curT != _wroteTargetFps) { _savedTargetFps = curT; Log.LogInfo($"{who}: the game set its frame rate target again ({curT}); that is what gets restored; capping to {fps} again"); }
            if (_capApplied && curV != _wroteVsync) { _savedVsync = curV; Log.LogInfo($"{who}: the game set vSync again ({curV}); that is what gets restored; capping to {fps} again"); }
            if (!_capApplied || curT != fps || curV != 0)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = fps;
                _wroteTargetFps = Application.targetFrameRate; _wroteVsync = QualitySettings.vSyncCount;
                _capApplied = true;
            }
        }

        /// <summary>Puts the game's own frame limit back (each value only if it is still ours). Safe to call any time.</summary>
        void RestoreCap(string why)
        {
            if (!_capApplied) return;
            _capApplied = false;
            try
            {
                // Each value only if it is still ours: otherwise the game has set its own since, which is already right.
                if (QualitySettings.vSyncCount == _wroteVsync) QualitySettings.vSyncCount = _savedVsync;
                if (Application.targetFrameRate == _wroteTargetFps) Application.targetFrameRate = _savedTargetFps;
                Log.LogInfo($"frame cap removed ({why}): game frame limit now target {Application.targetFrameRate} vSync {QualitySettings.vSyncCount}");
            }
            catch (Exception e) { Log.LogError("frame rate restore failed: " + e); }
        }

        // Test/CapGameFps, every frame. In raid only, never while the showcase holds the cap.
        void TickTestCap()
        {
            int want = CapGameFps != null ? CapGameFps.Value : 0;
            if (want <= 0 && !_testCapOn) { _testCapFailed = false; return; }
            if (want > 0) want = Mathf.Clamp(want, 15, 120);
            if (_testCapFailed && want == _testCapFailedAt) return;   // failed for this value: no retry every frame
            _testCapFailed = false;
            string off = want <= 0 ? "Testing / Limit game fps set to 0" : _showcase ? null : !NativeReady ? "Frame Warp did not start" : !InRaid() ? "raid ended" : null;
            if (_showcase) { _testCapOn = false; return; }   // the showcase owns the cap; re-applied once it is off
            if (off != null) { if (_testCapOn) { _testCapOn = false; RestoreCap("test cap: " + off); } return; }
            try
            {
                bool was = _testCapOn && _testCapFps == want;
                ApplyCap(want, "test cap");
                if (!was) Log.LogInfo($"test cap: game frame rate held to {want} fps (Testing / Limit game fps; restored at 0, raid end or quit; the game's own target was {_savedTargetFps}, vSync {_savedVsync})");
                _testCapOn = true; _testCapFps = want;
            }
            catch (Exception e)
            {
                _testCapFailed = true; _testCapFailedAt = want; _testCapOn = false;
                Log.LogError("test cap: error, game frame limit restored: " + e);
                RestoreCap("test cap error");
            }
        }

        void TickShowcase()
        {
            string stop = !NativeReady ? "Frame Warp stopped" : !Enabled.Value ? "Frame Warp turned off" : !InRaid() ? "raid ended"
                : !WarpHook.IsAttached ? "camera detached" : !ExtraFrames ? "Frame Warp / Mode set to Single warp"
                : WeaponMask.Enabled == null || !WeaponMask.Enabled.Value ? "mask turned off" : null;
            if (stop != null) { StopShowcase(stop); Note("off: " + stop + " - game frame rate and look-ahead restored"); return; }
            ReadShowcaseControl();
            ApplyShowcaseCap();
            WeaponMask.ShowcaseSplit = Mathf.Clamp(ShowcaseSplitPos.Value, 0.2f, 0.8f);
            // HUD parts that appear during the demo (a hit marker, a mod's panel) are hidden as well, twice a second.
            // With the cursor out (inventory, menus, F12) everything is shown again, or those screens could not be used.
            if (!ShowcaseHideHud.Value || Cursor.visible) RestoreHudAfterShowcase();
            else if (Time.unscaledTime >= _scHudNext) { _scHudNext = Time.unscaledTime + 0.5f; HideHudForShowcase(); }
            // Look-ahead switched back on in the F12 menu meanwhile: the user's choice; it is no longer ours to restore.
            if (_laChanged && LookAhead.Mode.Value != LookAheadMode.Off) { _laChanged = false; WriteShowcaseMarker(null); }
        }

        /// <summary>Puts everything back. Safe to call any number of times, from anywhere (also with the showcase off).</summary>
        void StopShowcase(string why)
        {
            bool was = _showcase || _laChanged || (_capApplied && !_testCapOn);   // a test cap alone is not a showcase
            _showcase = false;
            WeaponMask.ShowcaseSplit = 0f;
            RestoreHudAfterShowcase();
            // Restores the game's own limit whoever capped it (also Test/CapGameFps: from OnDisable / OnDestroy / quit). A test
            // cap still wanted is put on again by TickTestCap on the next frame.
            RestoreCap(why);
            _testCapOn = false;
            if (_laChanged)
            {
                _laChanged = false;
                try { if (LookAhead.Mode != null && LookAhead.Mode.Value == LookAheadMode.Off) LookAhead.Mode.Value = _savedLaMode; }
                catch (Exception e) { Log.LogError("showcase: look-ahead restore failed: " + e); }
                WriteShowcaseMarker(null);
            }
            if (was) Log.LogInfo($"showcase: OFF ({why}); game frame limit now target {Application.targetFrameRate} vSync {QualitySettings.vSyncCount}; look-ahead {(LookAhead.Mode != null ? LookAhead.Mode.Value.ToString() : "-")}");
        }

        void WriteShowcaseMarker(string laMode)
        {
            try { File.WriteAllText(Path.Combine(OutDir, ShowcaseMarkerName), laMode != null ? "LookAheadMode=" + laMode + "\n" : "inactive\n"); }
            catch (Exception e) { Log.LogWarning("showcase: could not write " + ShowcaseMarkerName + ": " + e.Message); }
        }

        // A session that ended (crash) while the showcase was on: put look-ahead back as it was before.
        void RecoverShowcaseMarker()
        {
            try
            {
                string path = Path.Combine(OutDir, ShowcaseMarkerName);
                if (!File.Exists(path)) return;
                string s = File.ReadAllText(path).Trim();
                if (!s.StartsWith("LookAheadMode=")) return;
                if (LookAhead.Mode != null && LookAhead.Mode.Value == LookAheadMode.Off
                    && Enum.TryParse(s.Substring("LookAheadMode=".Length), out LookAheadMode m) && m != LookAheadMode.Off)
                {
                    LookAhead.Mode.Value = m;
                    Log.LogInfo("showcase: the last session ended with the showcase on; Advanced: Prediction / Look ahead put back to " + m);
                }
                WriteShowcaseMarker(null);
            }
            catch (Exception e) { Log.LogWarning("showcase: marker check failed: " + e.Message); }
        }

        // LateInput has no BepInEx reference: its low-fps settings are copied in every frame (live in F12).
        static void PushLowFpsSettings()
        {
            LateInput li = Late;
            if (li == null || LowFpsAdaptiveAge == null) return;
            if (MouseKeepThroughStates != null) { li.KeepThroughStateChanges = MouseKeepThroughStates.Value; li.ClampToTurnLimit = true; }   // the switch no longer turns it off (13 Dec raid: off dropped the warp in fast sprint turns)
            li.AdaptiveAge = LowFpsAdaptiveAge.Value;
            li.AgeFrames = Mathf.Clamp(LowFpsAgeFrames.Value, 1f, 10f);
            li.AgeCeilingMs = Mathf.Clamp(LowFpsAgeCeilingMs.Value, 50f, 500f);
            li.ConsistentMs = Mathf.Max(0f, LowFpsConsistentMs.Value);
            li.ScaleMaxDelta = LowFpsScaleMaxDelta.Value;
            li.SlideCapDeg = SlideCap != null ? SlideCap.Value : 0f;
            li.MaxDeltaCeilDeg = Mathf.Clamp(LowFpsMaxTurnDeg.Value, 1f, 90f);
            li.LowFpsRefFps = Mathf.Clamp(LowFpsRefFps.Value, 20f, 240f);
        }

        int EffectivePresenterHz()
        {
            if (PresenterTargetHz.Value > 0) return PresenterTargetHz.Value;
#pragma warning disable CS0618
            int r = Screen.currentResolution.refreshRate;
#pragma warning restore CS0618
            return r > 0 ? r : 0;
        }

        static void Box(Rect r, Color c)
        {
            Color old = GUI.color; GUI.color = c; GUI.DrawTexture(r, Texture2D.whiteTexture); GUI.color = old;
        }

        static void Shadowed(Rect r, string text, GUIStyle st, Color c)
        {
            st.normal.textColor = Color.black; GUI.Label(new Rect(r.x + 2, r.y + 2, r.width, r.height), text, st);
            st.normal.textColor = c; GUI.Label(r, text, st);
        }

        // HUD: drawn after the warp, it stays put on every shown frame.
        void DrawShowcase()
        {
            int sw = Screen.width, sh = Screen.height;
            if (_scBig == null || _scStyleHeight != sh)
            {
                _scStyleHeight = sh;
                _scBig = new GUIStyle(GUI.skin.label) { fontSize = Mathf.Max(18, sh / 30), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = true };
                _scSmall = new GUIStyle(GUI.skin.label) { fontSize = Mathf.Max(14, sh / 48), alignment = TextAnchor.MiddleCenter, wordWrap = true };
            }
            float now = Time.unscaledTime;
            if (_showcase && !Cursor.visible && Camera.main != null)
            {
                int fps = Mathf.Clamp(ShowcaseGameFps.Value, 15, 240);
                float x = Mathf.Round(Mathf.Clamp(ShowcaseSplitPos.Value, 0.2f, 0.8f) * sw);
                // Divider: 3 px white on a 7 px dark edge, full height.
                Box(new Rect(x - 3f, 0f, 7f, sh), new Color(0.05f, 0.05f, 0.05f, 1f));
                Box(new Rect(x - 1f, 0f, 3f, sh), Color.white);

                float pad = sh * 0.012f, top = sh * 0.07f, margin = sw * 0.02f;
                string left = "Frame Warp OFF  -  " + fps + " fps";
                string right = "Frame Warp ON  -  same " + fps + " fps game";
                float lw = x - 2f * margin, rw = sw - x - 2f * margin;
                float lh = _scBig.CalcHeight(new GUIContent(left), lw - 2f * pad), rh = _scBig.CalcHeight(new GUIContent(right), rw - 2f * pad);
                float bh = Mathf.Max(lh, rh) + 2f * pad;
                Rect lb = new Rect(margin, top, lw, bh), rb = new Rect(x + margin, top, rw, bh);
                // All showcase boxes are opaque: with the presenter's difference HUD method, scene seen through a
                // semi-transparent box counts as HUD and would stay at the capped game fps on the warped half.
                Box(lb, new Color(0.05f, 0.05f, 0.05f, 1f)); Box(rb, new Color(0.05f, 0.05f, 0.05f, 1f));
                Shadowed(new Rect(lb.x + pad, lb.y + pad, lb.width - 2f * pad, bh - 2f * pad), left, _scBig, new Color(1f, 0.55f, 0.5f));
                Shadowed(new Rect(rb.x + pad, rb.y + pad, rb.width - 2f * pad, bh - 2f * pad), right, _scBig, new Color(0.6f, 1f, 0.6f));
                {
                    // How it works, under each caption: what reaches the screen on that half.
                    bool live = _psValid && _ps.running != 0 && _ps.presentHz > 1f;
                    string ls = fps + " pictures per second: each game frame shown once, as the game drew it";
                    string rs2 = (live ? _ps.presentHz.ToString("F0") : "more") + " pictures per second: each game frame shown several times, turned to where your mouse is now";
                    float lsh = _scSmall.CalcHeight(new GUIContent(ls), lb.width - 2f * pad), rsh = _scSmall.CalcHeight(new GUIContent(rs2), rb.width - 2f * pad);
                    float sh2 = Mathf.Max(lsh, rsh) + pad;
                    Rect lr = new Rect(lb.x, lb.yMax, lb.width, sh2), rr = new Rect(rb.x, rb.yMax, rb.width, sh2);
                    Box(lr, new Color(0.05f, 0.05f, 0.05f, 1f)); Box(rr, new Color(0.05f, 0.05f, 0.05f, 1f));
                    Shadowed(new Rect(lr.x + pad, lr.y, lr.width - 2f * pad, sh2), ls, _scSmall, Color.white);
                    Shadowed(new Rect(rr.x + pad, rr.y, rr.width - 2f * pad, sh2), rs2, _scSmall, Color.white);
                }

                // Problems the viewer would otherwise not notice.
                string warn = null;
                if (WarpHook.MaskPassedFrame < Time.frameCount - 10) warn = "split not active: " + WarpHook.MaskStatus;
                else if (_lastCode == -3) warn = "right half not re-aimed: game frames too old for the warp (raise Side-by-side demo / Game fps)";
                else if (!_applied) warn = "Frame Warp idle: " + (WarpHook.LastGateReason ?? (Late != null ? Late.Reason : "?"));
                else if (now - _showcaseStart > 1.5f && _psValid && _ps.gameHz > fps * 1.2f)
                    warn = "game runs at " + _ps.gameHz.ToString("F0") + " fps, not the " + fps + " fps cap: something else sets the frame limit";

                var lines = new System.Collections.Generic.List<string>(3);
                if (warn != null) lines.Add(warn);
                if (now - _showcaseStart < 5f)
                {
                    lines.Add("turn the camera left and right; press " + ShowcaseKey.Value + " to exit");
                    int hz = EffectivePresenterHz();
                    if (hz > 0 && hz % 60 != 0) lines.Add("tip for a 60 fps recording: set Extra frames / Target fps to " + Mathf.Max(60, hz / 60 * 60) + " (now " + hz + ", not a multiple of 60)");
                    if (60 % fps != 0) lines.Add("tip: Side-by-side demo / Game fps 15, 20 or 30 divides 60 evenly (now " + fps + ")");
                }
                float y = sh * 0.86f;
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    float h = _scSmall.CalcHeight(new GUIContent(lines[i]), sw * 0.7f) + pad;
                    y -= h;
                    Rect r = new Rect(sw * 0.15f, y, sw * 0.7f, h);
                    Box(r, new Color(0.05f, 0.05f, 0.05f, 1f));
                    Shadowed(r, lines[i], _scSmall, i == 0 && warn != null ? new Color(1f, 0.8f, 0.3f) : Color.white);
                }
            }
            if (_note != null && now < _noteUntil)
            {
                float h = _scSmall.CalcHeight(new GUIContent("Side-by-side demo: " + _note), sw * 0.6f) + sh * 0.012f;
                Rect r = new Rect(sw * 0.2f, sh * 0.3f, sw * 0.6f, h);
                Box(r, new Color(0f, 0f, 0f, 0.7f));
                Shadowed(r, "Side-by-side demo: " + _note, _scSmall, new Color(1f, 0.85f, 0.4f));
            }
        }

        void OnDisable() { StopShowcase("plugin disabled"); }
        void OnDestroy() { StopShowcase("plugin destroyed"); }
        void OnApplicationQuit()
        {
            StopShowcase("game closing");
            BugReport.CleanExit();
            // Stop the extra-frame thread before Unity takes its graphics device and window down (same call as switching off).
            try { if (NativeReady) Native.TryPresenterConfigure(0, 0, PresenterHudMode.Value); } catch { }
        }

        readonly float[] _lat = new float[6]; int _latN; float _latNextPoll;   // Measure latency (key 45), see OnGUI
        void OnGUI()
        {
            if ((_showcase || Time.unscaledTime < _noteUntil) && Event.current.type == EventType.Repaint)
            {
                try { DrawShowcase(); }
                catch (Exception e) { Log.LogError("showcase: drawing failed, showcase off: " + e); StopShowcase("error while drawing"); }
            }
            if (_showcase) return;   // the split's own labels replace the readout line
            if (_blockedWhy != null)
            {
                if (Event.current.type != EventType.Repaint || Camera.main == null || Cursor.visible) return;
                if (_readoutStyle == null) _readoutStyle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.Max(14, Screen.height / 70), alignment = TextAnchor.UpperRight };
                _readoutStyle.alignment = TextAnchor.UpperCenter; var rb = new Rect(Screen.width * 0.5f - 700, 6, 1400, 80);
                _readoutStyle.normal.textColor = Color.black; GUI.Label(new Rect(rb.x + 1, rb.y + 1, rb.width, rb.height), _blockedWhy, _readoutStyle);
                _readoutStyle.normal.textColor = new Color(1f, 0.85f, 0.4f); GUI.Label(rb, _blockedWhy, _readoutStyle);
                return;
            }
            if (!ShowReadout.Value || !NativeReady || Late == null || Event.current.type != EventType.Repaint) return;
            if (Camera.main == null || Cursor.visible) return;   // raid only, hidden in menus and inventory
            if (_readoutStyle == null) _readoutStyle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.Max(14, Screen.height / 70), alignment = TextAnchor.UpperRight };
            string text;
            string idle = WarpHook.PassThroughOn ? "Pass-through test is on, no warp" : WarpHook.LastGateReason ?? (Late.Reason == "ok" ? null : Late.Reason);
            if (idle == null) idle = _lastCode == -1 ? "late input off" : _lastCode == -2 ? "mouse helper not running" : _lastCode == -3 ? "frame too old, low fps or a hitch" : _lastCode == -4 ? "mouse data lost" : null;
            // Camera latency, estimated from what the plugin measures itself (mouse sample -> picture handed to the screen).
            // Without warp: age of the frame's mouse sample when it is first shown, plus half a game frame (it stays up
            // that long on average). With warp: half the time between shown frames. Mouse and monitor delay are not in it.
            float gameFps = _psValid && _ps.gameHz > 1f ? _ps.gameHz : (Time.smoothDeltaTime > 0f ? 1f / Time.smoothDeltaTime : 0f);
            float frameMs = gameFps > 1f ? 1000f / gameFps : 0f;
            float without = _ageSmooth + 0.5f * frameMs;
            bool pres = _psValid && _ps.running != 0 && _ps.gameHz > 0f && _ps.presentHz > 1f;
            float shownFps = pres ? Mathf.Max(_ps.presentHz, _ps.gameHz) : gameFps;
            float delayMs = LookAhead.DelayInUseMs;   // input delay (Advanced: Prediction): never past the frame's own age, so never above "without"
            float with = shownFps > 1f ? (delayMs > 0f ? Mathf.Min(500f / shownFps + delayMs, without) : 500f / shownFps) : 0f;
            // Measure latency (key 45): the native measurement of the last 5 s window replaces the two estimates. Polled at
            // most twice a second; off, or nothing measured yet: the estimates exactly as before.
            if (!MeasureLatency.Value) _latN = 0;
            else if (Time.unscaledTime >= _latNextPoll) { _latNextPoll = Time.unscaledTime + 0.5f; _latN = Native.TryGetLatency(_lat); }
            bool measured = _latN >= 2;
            string latPart = measured ? "camera latency " + _lat[0].ToString("F0") + " ms measured (" + _lat[1].ToString("F0") + " without)"
                                      : "camera latency ~" + with.ToString("F0") + " ms (~" + without.ToString("F0") + " without)";
            // Input delay is no longer in the menu: say so while a value from the settings file is still adding delay.
            if (delayMs > 0.05f) latPart += "  |  input delay " + delayMs.ToString("0.#") + " ms set in the settings file";
            if (Time.unscaledTime < _burstUntil) text = "Frame Warp: saving pictures...";
            else if (!Enabled.Value) text = "Frame Warp OFF  |  " + gameFps.ToString("F0") + " fps  |  camera latency ~" + without.ToString("F0") + " ms";
            else if (!_applied) text = "Frame Warp ON (idle: " + (idle ?? "waiting") + ")  |  " + gameFps.ToString("F0") + " fps";
            else if (_lsValid && _ls.layerActive != 0)
            {
                // Driver frame generation (NVIDIA Smooth Motion) owns the screen hand-off: only the game's own frames are
                // re-aimed (single warp), so the latency stays that of the game rate. Only a measured rate is shown.
                float g = _ls.gameEventsPerSec > 1f ? _ls.gameEventsPerSec : gameFps;
                // same 1.25 margin as the native verdict: a pass-through layer measures within about 10 % of the game rate
                float best = _ls.layerStatsPerSec > g * 1.25f ? _ls.layerStatsPerSec : (_ls.layerPresentsPerSec > g * 1.25f ? _ls.layerPresentsPerSec : -1f);
                float withSingle = g > 1f ? (delayMs > 0f ? Mathf.Min(500f / g + delayMs, without) : 500f / g) : 0f;
                text = OnLabel() + "  |  " + (best > 0f ? "~" + best.ToString("F0") + " fps shown by driver frame generation (" + g.ToString("F0") + " game)" : "frame generation layer active (rate not measured), " + g.ToString("F0") + " game fps")
                     + "  |  single warp  |  " + (measured ? latPart : "camera latency ~" + withSingle.ToString("F0") + " ms (~" + without.ToString("F0") + " without)");
            }
            else if (pres)
                text = OnLabel() + "  |  " + shownFps.ToString("F0") + " fps shown (" + _ps.gameHz.ToString("F0") + " game)  |  " + latPart;
            else text = OnLabel() + "  |  " + gameFps.ToString("F0") + " fps  |  " + latPart;
            // Extra frames mode, none fit: the graphics card is too busy for an extra frame to finish between two game frames.
            // Asked twice a second; shown after half a second without room and kept 3 s, so the 2 s test frame does not blink it.
            if (pres && Enabled.Value && _applied && Time.unscaledTime >= _planNextPoll)
            {
                _planNextPoll = Time.unscaledTime + 0.5f;
                if (Native.TryGetPlan(_plan) >= 3 && _plan[0] >= Mathf.Max(15f, 0.5f * _ps.gameHz)) { _noRoomUntil = Time.unscaledTime + 3f; _noRoomCost = _plan[2]; _noRoomOpen = _plan[1]; }
            }
            if (pres && Enabled.Value && _applied && Time.unscaledTime < _noRoomUntil)
                text += "\nno extra frames: your graphics card is maxed out by the game (needs " + _noRoomCost.ToString("F1") + " ms, " + _noRoomOpen.ToString("F1") + " ms free)";
            if (_testCapOn && _capApplied) text += "  |  game capped to " + _testCapFps + " fps (Testing / Limit game fps)";
            if (ReadoutDetails.Value)
            {
                string d = _vramValid ? "video memory " + (_vramUsed / 1024f).ToString("F1") + " of " + (_vramBudget / 1024f).ToString("F1") + " GB" + (_vramUsed > 0.95f * _vramBudget ? " (FULL: expect stutter, lower texture quality)" : "") : null;
                float slow = Mathf.Max(_slowNow, _slowPrev) * 1000f;
                if (slow > 0f) d = (d != null ? d + "  |  " : "") + "slowest frame " + slow.ToString("F0") + " ms";
                if (d != null) text += "\n" + d;
            }
            _readoutStyle.fontSize = Mathf.Max(14, Screen.height / 70);   // every time: the style may have been made before the game set its resolution
            Rect r;
            if (ReadoutPlace.Value == ReadoutSpot.TopRight) { _readoutStyle.alignment = TextAnchor.UpperRight; r = new Rect(Screen.width - 1020, Screen.height * 0.12f, 1000, 160); }
            else if (ReadoutPlace.Value == ReadoutSpot.BottomCentre) { _readoutStyle.alignment = TextAnchor.LowerCenter; r = new Rect(Screen.width * 0.5f - 600, Screen.height - 170, 1200, 160); }
            else { _readoutStyle.alignment = TextAnchor.UpperCenter; r = new Rect(Screen.width * 0.5f - 600, 6, 1200, 160); }
            _readoutStyle.normal.textColor = Color.black; GUI.Label(new Rect(r.x + 1, r.y + 1, r.width, r.height), text, _readoutStyle);
            _readoutStyle.normal.textColor = Enabled.Value && _applied ? new Color(0.6f, 1f, 0.6f) : Color.white; GUI.Label(r, text, _readoutStyle);
        }

        // The presenter works out the game's final colour step once, on its first extra frame. At raid start that frame can
        // be the black fade, and a black frame "matches" the wrong step: the HUD separation then shows the plain game frame
        // almost everywhere and the re-aim is lost for the whole session (seen 11 Dec, burst-122854). Until the native side
        // checks this itself: ask for a fresh check (tuning key 16) a few seconds after the warp starts applying, each time
        // Frame Warp comes on in a raid, and once more a little later.
        bool _recalSession; float _recalAt1 = -1f, _recalAt2 = -1f;
        void TickRecalibrate()
        {
            bool session = Enabled.Value && ExtraFrames && InRaid();
            if (!session) { _recalSession = false; _recalAt1 = _recalAt2 = -1f; return; }
            float now = Time.unscaledTime;
            if (!_recalSession)
            {
                if (!_applied) return;
                _recalSession = true; _recalAt1 = now + 4f; _recalAt2 = now + 12f;
            }
            if (_recalAt1 > 0f && now >= _recalAt1 && _applied) { _recalAt1 = -1f; if (Native.TrySetTuning(16, 1f)) Log.LogInfo("colour check: asked the presenter to check the game's final colour step again (4 s after the warp started)"); }
            if (_recalAt2 > 0f && now >= _recalAt2 && _applied) { _recalAt2 = -1f; if (Native.TrySetTuning(16, 1f)) Log.LogInfo("colour check: asked again (12 s after the warp started)"); }
        }

        void Update()
        {
            // Showcase first: its hotkey must answer (with a note) even when Frame Warp is not running.
            if (ShowcaseKey != null && ShowcaseKey.Value.IsDown()) ToggleShowcase();
            if (_showcase)
            {
                try { TickShowcase(); }
                catch (Exception e) { Log.LogError("showcase: error, turning it off: " + e); StopShowcase("error"); Note("off after an error (see the BepInEx log)"); }
            }
            try { TickTestCap(); }
            catch (Exception e) { _testCapOn = false; Log.LogError("test cap: error, game frame limit restored: " + e); if (!_showcase) RestoreCap("test cap error"); }
            PushLowFpsSettings();
            if (NativeReady && Late != null) LowFpsLog.Sample();     // own try/catch
            // The warp that ended up running (known after the first frame) decides what the automatic target rate means.
            if (NativeReady)
            {
                int b = ActiveBackend;
                if (b != _backendSeen)
                {
                    _backendSeen = b;
                    if (b != 0) { Log.LogInfo("warp backend: " + (b == 2 ? "built-in (any graphics card)" : "NVIDIA Frame Warp")); ApplyPresenter(); ApplyTuning(); }   // tuning: Warp movement depends on the warp in use
                }
            }
            // Readout numbers: age of the rendered camera at the moment it was warped (= delay the warp removed).
            if (Late != null)
            {
                LiNative.LiGetLast(out LiResult rr);
                _applied = Enabled.Value && rr.applied >= 0 && Late.Reason == "ok" && WarpHook.LastGateReason == null && !WarpHook.PassThroughOn; _lastCode = rr.applied;
                if (rr.ageMs > 0f && rr.ageMs < 500f) _ageSmooth = _ageSmooth <= 0f ? rr.ageMs : Mathf.Lerp(_ageSmooth, rr.ageMs, 0.05f);
                // Status log (0.7.0): the late yaw is measured from the game's own (base) view; what the warp really still had to
                // turn is that minus the look-ahead turn the frame was drawn with. Approximate: the native result lags the main
                // thread, so it is paired with the last frame's look-ahead turn.
                if (rr.applied == 1)
                {
                    float la = LookAhead.AppliedFrame == Time.frameCount - 1 ? LookAhead.YawDeg : 0f;
                    _remLast = rr.yawDeg - la; _remN++; _remSumAbs += Mathf.Abs(_remLast); _lateSumAbs += Mathf.Abs(rr.yawDeg);
                }
            }

            if (!NativeReady) return;
            TickRecalibrate();
            if (ToggleKey.Value.IsDown())
            {
                Enabled.Value = !Enabled.Value;     // SettingChanged -> ApplyPresenter
                Log.LogInfo("Frame Warp " + (Enabled.Value ? "ON" : "OFF") + " (hotkey)");
            }
            if (MakeBugReport.Value)
            {
                MakeBugReport.Value = false;
                string made = BugReport.MakeNow();
                Log.LogInfo(made != null ? "bug report written: " + made : "bug report: could not be written");
            }
            if (CaptureDirectionCheck.Value || DirectionCheckKey.Value.IsDown())
            {
                CaptureDirectionCheck.Value = false;
                WarpHook.StartDirectionCheck();
            }
            WarpHook.TickDirectionCheck();
            bool wantBurst = BurstKey.Value.IsDown();
            if (!wantBurst && AutoBurst.Value && _autoBursts < 4 && _applied && Time.unscaledTime >= _nextAutoBurst && Late != null)
            {
                LiNative.LiGetLast(out LiResult br);
                if (br.applied == 1 && Mathf.Abs(br.yawDeg) > 0.25f) { wantBurst = true; _autoBursts++; }
            }
            if (wantBurst && Native.TrySetTuning(24, 32f)) { _burstUntil = Time.unscaledTime + 2f; _nextAutoBurst = Time.unscaledTime + 15f; Log.LogInfo("saving the next 32 shown pictures (burst)"); }
            // Readout details and the log: video memory once a second (one line in the log every 30 s, sooner when full),
            // slowest frame of the last 3 to 6 s.
            float udt = Time.unscaledDeltaTime;
            if (udt > _slowNow) _slowNow = udt;
            if (Time.unscaledTime >= _slowSwap) { _slowSwap = Time.unscaledTime + 3f; _slowPrev = _slowNow; _slowNow = 0f; }
            if (Time.unscaledTime >= _vramNextPoll)
            {
                _vramNextPoll = Time.unscaledTime + 1f;
                // asked on a worker thread: the first call takes over 100 ms (Windows sets the counter up), later ones well under 1 ms
                if (System.Threading.Interlocked.CompareExchange(ref _vramBusy, 1, 0) == 0)
                    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { bool ok = Native.TryGetVideoMemory(out float u, out float t); _vramUsed = u; _vramBudget = t; _vramValid = ok; }
                        catch { _vramValid = false; }
                        finally { System.Threading.Interlocked.Exchange(ref _vramBusy, 0); }
                    });
                bool full = _vramValid && _vramUsed > 0.95f * _vramBudget;   // the whole card, every program together
                if (_vramValid && Time.unscaledTime >= _vramNextLog)
                {
                    _vramNextLog = Time.unscaledTime + (full ? 10f : 30f);
                    Log.LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture, "video memory: {0:F0} MB of the card's {1:F0} MB in use (all programs together){2}", _vramUsed, _vramBudget, full ? " (FULL)" : ""));
                }
            }
            if (ExtraFrames && Enabled.Value && (ShowReadout.Value || _showcase) && Time.unscaledTime >= _nextReadoutStats)
            {
                _nextReadoutStats = Time.unscaledTime + 0.25f;
                _psValid = Native.TryPresenterStats(out _ps, out _);
                _lsValid = Native.TryLayerStats(out _ls);
            }
            else if (!ExtraFrames || !Enabled.Value) { _psValid = false; _lsValid = false; }
            if (ExtraFrames && Enabled.Value && Time.unscaledTime >= _nextPresenterStats)
            {
                _nextPresenterStats = Time.unscaledTime + 5f;
                if (Native.TryPresenterStats(out FwPresenterStats ps, out int psRc))
                    Log.LogInfo($"presenter stats (rc {psRc}): running {ps.running} swapEffect {ps.swapEffect} buffers {ps.bufferCount} flags 0x{ps.swapFlags:X} | game frames {ps.gameFrames} extra presents {ps.extraPresents} skipped busy {ps.skippedBusy} failures {ps.failures} | present {ps.presentHz:F1} Hz game {ps.gameHz:F1} Hz | last warp age {ps.lastWarpAgeMs:F2} ms lock wait {ps.lastLockWaitMs:F2} ms");
            }
            if (Late != null && Time.unscaledTime >= _nextLateStatus)
            {
                _nextLateStatus = Time.unscaledTime + 5f;
                LiNative.LiGetLast(out LiResult lr);
                string rem = string.Format(System.Globalization.CultureInfo.InvariantCulture, " | yaw left for the warp after look-ahead ~{0:F3} deg; last 5 s mean |late yaw| {1:F2}, |left for the warp| {2:F2} over {3} frames",
                    _remLast, _remN > 0 ? _lateSumAbs / _remN : 0.0, _remN > 0 ? _remSumAbs / _remN : 0.0, _remN);
                _remN = 0; _remSumAbs = _lateSumAbs = 0.0;
                Log.LogInfo(Late.Status() + $" | last warp applied {lr.applied} counts ({lr.dx},{lr.dy}) yaw {lr.yawDeg:F3} pitch {lr.pitchDeg:F3} age {lr.ageMs:F1} ms gpu wait {Native.FwLastGpuWaitMs():F1} ms{rem} | {WarpHook.MaskStatus}"
                    + " | " + LookAhead.Status() + $" | gate {WarpHook.LastGateReason ?? "ok"} ({SceneGates.Status()}) | {MoveTracker.Status()}{(NativeHasMovement ? "" : " (native has no movement fields)")} | exact HUD events {WarpHook.HudEventsIssued} | {OverlayRedraw.Status()}"
                    + (EftLook.Error != null ? " | look error " + EftLook.Error : ""));
            }
            if (Time.unscaledTime >= _nextScan)
            {
                _nextScan = Time.unscaledTime + 1f;
                Camera cam = Camera.main;
                // WarpHook decides whether it is attached (Attach to a camera without SSAAImpl detaches the old one and
                // fails): the camera it was on is tried again when it comes back. A refused camera is asked once.
                if (cam != null && (cam != _attached || !WarpHook.IsAttached) && !ReferenceEquals(cam, _refusedCam))
                {
                    if (!WarpHook.Attach(cam)) { _refusedCam = cam; _attached = null; }
                    else
                    {
                        _attached = cam; _refusedCam = null;
                        Log.LogInfo($"attached to camera '{cam.name}' {cam.pixelWidth}x{cam.pixelHeight} path {cam.actualRenderingPath} depthMode {cam.depthTextureMode} hdr {cam.allowHDR}");
                    }
                }
            }
            if (Time.unscaledTime >= _nextStatus)
            {
                _nextStatus = Time.unscaledTime + 10f;
                Native.FwGetStatus(out FwStatus s);
                if (s.initTried != 0)
                    Log.LogInfo($"status: initOk {s.initOk} init 0x{s.initResult:X} req 0x{s.requirementsResult:X} supported 0x{s.featureSupported:X} create 0x{s.createResult:X} eval 0x{s.lastEvalResult:X} count {s.evalCount} fails {s.evalFailCount} {s.width}x{s.height} {s.lastEvalCpuMs:F3} ms");
            }
        }
    }

    // Runs before the game's scripts each frame: marks which mouse counts the game is about to consume.
    [DefaultExecutionOrder(-32000)]
    public class EarlyFrame : MonoBehaviour
    {
        void Update()
        {
            LookAhead.LastResort();     // catch-all: the render hook should already have put the player back
            if (Plugin.Late != null) Plugin.Late.BeginFrame(Input.GetAxisRaw("Mouse X"), Input.GetAxisRaw("Mouse Y"));
        }
        void LateUpdate()
        {
            if (Plugin.Late == null) return;
            EftLook.TryRead(Plugin.Look);
            Plugin.Late.ObserveGame(Plugin.Look, Application.isFocused && Cursor.lockState == CursorLockMode.Locked && !Cursor.visible);
        }
        void OnApplicationQuit() { if (Plugin.Late != null) Plugin.Late.Stop(); }
    }
}

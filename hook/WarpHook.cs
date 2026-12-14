// WarpHook: the render hook for Frame Warp in EFT, replacing WarpCamera.OnRenderImage.
//
// Why not an OnRenderImage component: EFT's FPS camera does not show its image through Unity's normal
// image-effect chain. PostProcessLayer builds the whole frame in a command buffer (BeforeImageEffects) that ends in
// SSAAPropagator's own Screen-sized render textures; every EFT effect after that ping-pongs inside those textures
// (SSAAPropagator.GetSourceDestination / ReleaseSourceDestination) and ignores Unity's src/dst. The only thing that
// reaches the screen is SSAAImpl.OnRenderImage, which must be the LAST image effect: it draws the propagator's
// current texture to `destination` (null = backbuffer) with an explicit full-Screen viewport and a mesh whose V
// direction is chosen for the backbuffer. With DLSS/FSR on, Camera.rect is (0,0,ratio,ratio), so anything that
// goes through Unity's own final blit lands in the bottom-left ratio x ratio corner.
//
// So the hook is a Harmony prefix on SSAAImpl.OnRenderImage(RenderTexture source, RenderTexture destination).
// At that point the propagator's "source" is the finished, full-resolution, HUD-less image and its "destination"
// is a free scratch texture of the same size. We warp source -> destination and flip the pair, exactly as an EFT
// effect does; SSAAImpl then shows the warped texture with its own viewport and flip handling. Nothing is added
// to the camera's component list, so the chain order is untouched. Works the same with DLSS, FSR 1/2/3, plain
// TAA (ratio 1) and SSAA above 1, because all of them end in the propagator textures.
//
// Depth does not exist at output resolution. It is copied from the camera's own depth buffer by a command buffer
// on the camera (BeforeImageEffects, the event at which EFT's DLSS/FSR passes read it).
//
// How the main plugin uses this (instead of AddComponent<WarpCamera>()):
//     WarpHook.Install(this);            // once, in Plugin.Awake (also when the native side failed: PassThroughTest still works)
//     WarpHook.Attach(Camera.main);      // whenever Camera.main changes; returns false if the camera has no SSAAImpl
//
// NOT RUN IN GAME. It compiles against the lab DLLs; every behaviour marked UNTESTED below is from reading the
// decompile only.
using System;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace FrameWarpSpt
{
    public enum WarpDepthSource
    {
        ResolvedDepth,      // BuiltinRenderTextureType.ResolvedDepth: what EFT's FSR2/FSR3 passes read in deferred
        CameraDepth,        // BuiltinRenderTextureType.Depth
        GlobalProperty,     // the global _CameraDepthTexture as bound while the camera is still rendering
        DlssCopy            // DLSSWrapper.DepthBuffer (RHalf, render size, only exists while DLSS runs; other mods postfix its copy)
    }

    public enum WarpFlip { Auto, No, Yes }

    public static unsafe class WarpHook
    {
        public const string HarmonyId = "local.framewarp.spt.hook";
        const string DepthCbName = "FrameWarp depth copy";

        /// <summary>Optional: supplies the camera to warp to (world-to-view, Unity convention). Return false to use the test yaw/pitch.</summary>
        public delegate bool TargetViewProvider(Camera cam, Matrix4x4 renderedView, out Matrix4x4 targetView);
        public static TargetViewProvider TargetView;

        // --- config (own section, bound through the plugin's config file) ---
        static ConfigEntry<bool> ShowWarped, PassThroughTest;
        static ConfigEntry<WarpDepthSource> DepthSource;
        static ConfigEntry<bool> DepthAtOutputRes;
        static ConfigEntry<float> DepthUvScaleX, DepthUvScaleY, DepthUvOffsetX, DepthUvOffsetY;
        static ConfigEntry<WarpFlip> FlipColorV;
        static ConfigEntry<bool> FlipDepthV;
        static ConfigEntry<bool> Diagnostics;
        static ConfigEntry<bool> AutoDlssDepth;
        static WarpDepthSource _effDepthSource; static bool _autoDlssLogged, _effFlipResolved, _fellBackLogged;

        // --- state ---
        const int Ring = 8;
        static Harmony _harmony;
        static bool _installed, _broken;
        static Camera _cam;
        static SSAAImpl _impl;
        static SSAAPropagator _prop;
        static SSAA _ssaa;
        static AccessTools.FieldRef<SSAAImpl, DLSSWrapper> _dlssOf;

        static RenderTexture _color, _out, _depth, _fallback;
        static int _fallbackFrame;
        static IntPtr _colorPtr, _outPtr, _depthPtr;
        static IntPtr _frames;          // Ring unmanaged FwFrame slots, so each render event sees its own frame
        static int _slot;
        static CommandBuffer _evalCb;   // issues the native event, run immediately inside the prefix
        static CommandBuffer _depthCb;  // lives on the camera, copies depth every frame
        static string _depthCbKey;      // what _depthCb was built for
        static int _depthReadyFrame;    // first frame whose depth copy is trustworthy
        static uint _seenFails; static int _holdUntilFrame;
        static int _diagFrames; static string _diagKey;
        static int _phase; static float _phaseStart; static bool _shotPending; static int _frameInPhase;

        // --- no-warp mask (mask\WeaponMask.cs) ---
        static WeaponMask _mask;
        static RenderTexture _maskPtrOf; static IntPtr _maskPtr;
        static int _maskDrawn; static bool _maskPassed;
        /// <summary>Last frame the no-warp mask was built (LaserMask needs it for its occluders).</summary>
        internal static int MaskPassedFrame { get; private set; } = -1;
        /// <summary>The final image was stored upside down on the last hooked frame (LaserMask's overlay is not supported then).</summary>
        internal static bool LastFinalFlipped { get; private set; }
        // The texture SSAAImpl will show this frame (src, or Present's target) and whether it is stored upside down.
        static RenderTexture _shown; static bool _shownFlipped;
        public static string MaskStatus => WeaponMask.Enabled == null ? "mask n/a" : !WeaponMask.Enabled.Value ? "mask off"
            : _mask != null && _mask.DisabledForRaid ? $"mask OFF for this raid (self check: {_mask.GeometryCoverage * 100f:F0} % of the screen)"
            : (_maskPassed ? $"mask on, {_maskDrawn} renderers, covers {(_mask != null && _mask.Coverage >= 0f ? (_mask.Coverage * 100f).ToString("F1") + " %" : "?")}, goggles: {(_mask != null ? _mask.TubeStatus : "-")}"
                           : "mask on, none passed (no first-person player / shader missing)");

        // --- direction check: unwarped, yaw 3 right, unwarped, pitch 3 down; one screenshot each ---
        const int DcFramesPerPhase = 5, DcShotFrame = 2;
        static readonly string[] DcLabels = { "1_unwarped", "2_yaw3right", "3_unwarped", "4_pitch3down" };
        static readonly float[] DcYaw = { 0f, 3f, 0f, 0f }, DcPitchDown = { 0f, 0f, 0f, 3f };
        static int _dcPhase = -1, _dcFrame; static float _dcDeadline; static string _dcStamp;
        public static bool DirectionCheckActive => _dcPhase >= 0;

        static readonly float[] _rv = new float[16], _tv = new float[16];
        static bool _rotateMissing;

        public static bool IsAttached => _cam != null && _impl != null;
        // --- look-ahead (hook\LookAhead.cs) ---
        internal static Camera Cam => _cam;
        /// <summary>Last frame that was shown warped through the live mouse path (look-ahead needs the one before).</summary>
        internal static int LastLateShownFrame { get; private set; } = -1;
        /// <summary>A test, capture or debug view is on: the hook may show something other than the live warp.</summary>
        /// <summary>Advanced: Picture input / Pass-through test is on: the warp is skipped, so the readout must not claim it.</summary>
        internal static bool PassThroughOn { get { return PassThroughTest != null && PassThroughTest.Value; } }
        internal static bool TestOrDebugActive
        {
            get
            {
                if (_dcPhase >= 0 || _broken) return true;
                if (PassThroughTest != null && PassThroughTest.Value) return true;
                if (ShowWarped != null && !ShowWarped.Value) return true;
                if (WeaponMask.DebugShow != null && WeaponMask.DebugShow.Value) return true;
                if (Time.frameCount < _depthReadyFrame || Time.frameCount < _holdUntilFrame) return true;
                CurrentTest(out float y, out float pt, out string label);
                return label != null || y != 0f || pt != 0f;
            }
        }

        // --- 0.5.0: scene gates, exact HUD (render event 2) ---
        /// <summary>Why the warp is held off this frame by a scene state (null = not held). Readout and status line.</summary>
        public static string LastGateReason { get; private set; }
        public static uint HudEventsIssued { get; private set; }
        const int EvRenderedFrame = 1, EvPreUiSnapshot = 2;
        static int _event1Frame = -1;
        static CommandBuffer _hudCb;
        static bool _hudBroken;

        // Harmony postfix on SSAAImpl.OnRenderImage: the back buffer now holds the final scene WITHOUT the HUD.
        // Only on frames where this hook issued event 1, and only when SSAAImpl drew to the back buffer.
        // The native callback takes (eventId, data), so it must go through IssuePluginEventAndData with data = null:
        // the one-argument IssuePluginEvent would leave `data` as whatever is in the register.
        static void AfterFinalBlit(SSAAImpl __instance, RenderTexture destination)
        {
            if (_broken || _hudBroken || !ReferenceEquals(__instance, _impl) || destination != null) return;
            if (_event1Frame != Time.frameCount || !Plugin.PresenterExactHud.Value || !Plugin.ExtraFrames || !Plugin.Enabled.Value) return;
            try
            {
                if (_hudCb == null) _hudCb = new CommandBuffer { name = "FrameWarp pre-UI snapshot" };
                _hudCb.Clear();
                _hudCb.IssuePluginEventAndData(Plugin.RenderEvent, EvPreUiSnapshot, IntPtr.Zero);
                Graphics.ExecuteCommandBuffer(_hudCb);
                GL.InvalidateState();
                HudEventsIssued++;
            }
            catch (Exception e) { _hudBroken = true; Plugin.Log.LogError("WarpHook: pre-UI snapshot disabled after exception: " + e); }
        }

        /// <summary>Starts the one-shot direction capture (F9 / Test.CaptureDirectionCheck). Call from the main thread.</summary>
        public static void StartDirectionCheck()
        {
            if (_dcPhase >= 0) { Plugin.Log.LogInfo("direction check: already running"); return; }
            string why = !Plugin.NativeReady ? "native side not ready" : !Plugin.Enabled.Value ? "Frame Warp is OFF (F10)" : !IsAttached ? "not attached to the FPS camera"
                : !ShowWarped.Value ? "Advanced: Picture input / Show warped picture is off" : PassThroughTest.Value ? "Advanced: Picture input / Pass-through test is on" : (WeaponMask.DebugShow != null && WeaponMask.DebugShow.Value) ? "Advanced: Gun mask / Show mask is on" : null;
            if (why != null) { Plugin.Log.LogWarning("direction check not started: " + why); return; }
            _dcPhase = 0; _dcFrame = 0; _dcDeadline = Time.unscaledTime + 3f; _dcStamp = DateTime.Now.ToString("HHmmss");
            Plugin.Log.LogInfo("direction check: started (late mouse input suppressed during the capture)");
        }

        /// <summary>Call every frame from Plugin.Update: aborts a capture whose frames stopped coming.</summary>
        public static void TickDirectionCheck()
        {
            if (_dcPhase >= 0 && Time.unscaledTime > _dcDeadline) AbortDirectionCheck("no warped frames for 3 s (Frame Warp off, evaluate failing, or not in raid)");
        }

        static void AbortDirectionCheck(string why)
        {
            Plugin.Log.LogWarning($"direction check aborted in phase {(_dcPhase >= 0 && _dcPhase < DcLabels.Length ? DcLabels[_dcPhase] : "?")}: {why}");
            _dcPhase = -1;
        }

        // Called after the warped frame was handed to SSAAImpl. showing = the warped image is what reaches the screen.
        static void StepDirectionCheck(bool showing)
        {
            if (!showing) { AbortDirectionCheck("the warped image is not on screen (evaluate failed or not ready)"); return; }
            _dcDeadline = Time.unscaledTime + 3f;
            if (_dcFrame == DcShotFrame)
            {
                // Shot on the middle frame of a 5-frame phase: CaptureScreenshot lands on this frame or the next, both in the same phase.
                string path = Path.Combine(Plugin.OutDir, $"dircheck_{_dcStamp}_{DcLabels[_dcPhase]}.png");
                ScreenCapture.CaptureScreenshot(path);
                Plugin.Log.LogInfo($"direction check: {DcLabels[_dcPhase]} (yaw right {DcYaw[_dcPhase]} deg, pitch down {DcPitchDown[_dcPhase]} deg) -> {path}");
            }
            if (++_dcFrame >= DcFramesPerPhase)
            {
                _dcFrame = 0;
                if (++_dcPhase >= DcLabels.Length)
                {
                    _dcPhase = -1;
                    Plugin.Log.LogInfo($"direction check: done, files dircheck_{_dcStamp}_*.png in {Plugin.OutDir}. EXPECTED for a correct warp: "
                        + "2_yaw3right shows scene content shifted LEFT versus 1_unwarped; 4_pitch3down shows scene content shifted UP versus 3_unwarped. "
                        + "The opposite shift means that axis is reversed. With the mask on, the weapon and arms should not move in any of them.");
                }
            }
        }

        // Rendered view turned yawRight degrees right (world up) and pitchDown degrees down: the same native math live input uses.
        static Matrix4x4 RotatedView(Matrix4x4 view, float yawRight, float pitchDown)
        {
            if (_rotateMissing || (yawRight == 0f && pitchDown == 0f)) return view;
            for (int i = 0; i < 16; i++) _rv[i] = view[i];
            try { LiNative.LiRotateView(_rv, yawRight, pitchDown, _tv); }
            catch (EntryPointNotFoundException) { _rotateMissing = true; Plugin.Log.LogError("WarpHook: FwNative.dll has no LiRotateView; test angles disabled"); return view; }
            Matrix4x4 m = default;
            for (int i = 0; i < 16; i++) m[i] = _tv[i];
            return m;
        }

        /// <summary>Binds the Advanced: Picture input settings. Called from Plugin.Awake (menu order) and again from Install; binds once.</summary>
        public static void BindConfig(ConfigFile cfg)
        {
            if (ShowWarped != null) return;
            ShowWarped = cfg.Bind("Advanced: Picture input", "Show warped picture", true, Plugin.Adv("Shows the re-aimed picture. Off: the warp still runs, but the game's own picture is shown (test)."));
            DepthSource = cfg.Bind("Advanced: Picture input", "Depth source", WarpDepthSource.ResolvedDepth, Plugin.Adv("Where the scene depth is copied from."));
            PassThroughTest = cfg.Bind("Advanced: Picture input", "Pass-through test", false, Plugin.Adv("Test: skips the warp and only takes the picture out and puts it back. The picture must look unchanged. Works even when NVIDIA's warp did not start."));
            DepthAtOutputRes = cfg.Bind("Advanced: Picture input", "Depth at screen size", false, Plugin.Adv("Off (default): depth is passed at the game's render size, which NVIDIA's warp accepts next to a larger picture. On: depth is scaled to the picture's size first."));
            DepthUvScaleX = cfg.Bind("Advanced: Picture input", "Depth area width", 1f, Plugin.Adv("Part of the depth picture that holds the scene, across. 1 = all of it. Only change if the log shows the depth picture is larger than the camera's size."));
            DepthUvScaleY = cfg.Bind("Advanced: Picture input", "Depth area height", 1f, Plugin.Adv("Same, up and down."));
            DepthUvOffsetX = cfg.Bind("Advanced: Picture input", "Depth area X offset", 0f, Plugin.Adv("Where that part starts, across."));
            DepthUvOffsetY = cfg.Bind("Advanced: Picture input", "Depth area Y offset", 0f, Plugin.Adv("Where that part starts, up and down."));
            FlipColorV = cfg.Bind("Advanced: Picture input", "Flip picture", WarpFlip.Auto, Plugin.Adv("Flips the picture upside down on the way in and out, so it matches depth. Auto: flips when the game says its picture is stored flipped."));
            AutoDlssDepth = cfg.Bind("Advanced: Picture input", "DLSS depth", true, Plugin.Adv("With DLSS on and Depth source on ResolvedDepth, uses the game's own DLSS depth copy instead. Needed for a clean movement warp with DLSS."));
            FlipDepthV = cfg.Bind("Advanced: Picture input", "Flip depth", false, Plugin.Adv("Flips the depth copy upside down."));
            Diagnostics = cfg.Bind("Advanced: Picture input", "Log sizes", true, Plugin.Adv("Writes picture sizes and formats to the log on frames 1, 60 and 600 after each camera or size change, and the camera list when it starts."));
        }

        /// <summary>Patch SSAAImpl.OnRenderImage. Call once. Returns false if the game's method was not found.</summary>
        public static bool Install(BaseUnityPlugin plugin)
        {
            if (_installed) return true;
            ConfigFile cfg = plugin.Config;
            BindConfig(cfg);

            var target = AccessTools.DeclaredMethod(typeof(SSAAImpl), "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) });
            if (target == null) { Plugin.Log.LogError("WarpHook: SSAAImpl.OnRenderImage(RenderTexture, RenderTexture) not found; Frame Warp stays off."); return false; }
            try { _dlssOf = AccessTools.FieldRefAccess<SSAAImpl, DLSSWrapper>("_dlssWrapper"); } catch (Exception e) { Plugin.Log.LogWarning("WarpHook: SSAAImpl._dlssWrapper not reachable (" + e.Message + "); Advanced: Picture input / Depth source DlssCopy unavailable."); }

            _frames = Marshal.AllocHGlobal(sizeof(FwFrame) * Ring);
            _evalCb = new CommandBuffer { name = "FrameWarp" };
            _harmony = new Harmony(HarmonyId);
            // Last among prefixes: SPT-VR's prefix sets SSAAImpl.FlippedV per destination and we read it.
            // The prefix never skips the original, so other patches on this method keep working.
            // Postfix: SSAAImpl has just drawn the scene to the back buffer and the UI canvases have not run yet (exact HUD, event 2).
            _harmony.Patch(target, prefix: new HarmonyMethod(typeof(WarpHook), nameof(BeforeFinalBlit)) { priority = Priority.Last },
                                   postfix: new HarmonyMethod(typeof(WarpHook), nameof(AfterFinalBlit)) { priority = Priority.Last });
            _installed = true;
            Plugin.Log.LogInfo("WarpHook: patched SSAAImpl.OnRenderImage");
            // 0.6.6: screen-fixed effects drawn after the warp (hook\OverlayRedraw.cs). Its own guards; never stops the hook.
            try { OverlayRedraw.BindConfig(cfg); OverlayRedraw.Install(_harmony); }
            catch (Exception e) { Plugin.Log.LogWarning("WarpHook: screen effects after the warp unavailable (" + e.Message + "); they are drawn as before."); }
            return true;
        }

        /// <summary>Point the hook at the main camera. Safe to call again with the same or a new camera.</summary>
        public static bool Attach(Camera cam)
        {
            if (!_installed || cam == null) return false;
            if (cam == _cam && _impl != null) return true;
            Detach();
            SSAAImpl impl = cam.GetComponent<SSAAImpl>();
            if (impl == null) { Plugin.Log.LogWarning($"WarpHook: camera '{cam.name}' has no SSAAImpl; not attached."); return false; }
            _cam = cam; _impl = impl;
            _prop = cam.GetComponent<SSAAPropagator>();
            _ssaa = cam.GetComponent<SSAA>();
            _depthCb = new CommandBuffer { name = DepthCbName };
            cam.AddCommandBuffer(CameraEvent.BeforeImageEffects, _depthCb);
            _depthCbKey = null; _diagKey = null; _diagFrames = 0; _broken = false;
            Plugin.Log.LogInfo($"WarpHook: attached to '{cam.name}' pixels {cam.pixelWidth}x{cam.pixelHeight} rect {cam.rect} screen {Screen.width}x{Screen.height} propagator {(_prop != null)} ssaa {(_ssaa != null)}");
            if (Diagnostics.Value) DumpScene(cam);
            return true;
        }

        public static void Detach()
        {
            if (_cam != null && _depthCb != null) _cam.RemoveCommandBuffer(CameraEvent.BeforeImageEffects, _depthCb);
            if (_depthCb != null) { _depthCb.Dispose(); _depthCb = null; }
            _cam = null; _impl = null; _prop = null; _ssaa = null; _depthCbKey = null; LastGateReason = null;
            if (_dcPhase >= 0) AbortDirectionCheck("camera detached");
            if (_mask != null) { _mask.Dispose(); _mask = null; }
            _maskPtrOf = null; _maskPtr = IntPtr.Zero; _maskPassed = false;
            ReleaseTextures();
            OverlayRedraw.Release();
            LaserMask.TrimDepth(true);
            LightFix.TrimTargets(true);
        }

        /// <summary>OverlayRedraw: may an effect on `go` be held back this frame? True only when this hook will run for that
        /// camera's SSAAImpl (which then draws the effect again) and the picture goes through the propagator.</summary>
        internal static bool OverlayHostReady(GameObject go)
        {
            return !_broken && _installed && _cam != null && _impl != null && _prop != null && go != null
                && ReferenceEquals(go, _cam.gameObject) && _impl.isActiveAndEnabled;
        }

        /// <summary>OverlayRedraw: the propagator this hook reads the final picture from (null when none).</summary>
        internal static SSAAPropagator OverlayProp => _prop;

        static void ReleaseTextures()
        {
            // Unity defers the actual D3D release past queued render commands, so events already issued stay valid.
            if (_color) { _color.Release(); UnityEngine.Object.Destroy(_color); }
            if (_out) { _out.Release(); UnityEngine.Object.Destroy(_out); }
            if (_depth) { _depth.Release(); UnityEngine.Object.Destroy(_depth); }
            if (_fallback) { _fallback.Release(); UnityEngine.Object.Destroy(_fallback); }
            _color = _out = _depth = _fallback = null;
        }

        static int _texRetryFrame;
        static bool EnsureTextures(int w, int h, int dw, int dh)
        {
            if (_color != null && _color.width == w && _color.height == h && _depth.width == dw && _depth.height == dh
                && _out.IsCreated() && _depth.IsCreated())
            {
                if (_color.IsCreated() && _colorPtr != IntPtr.Zero) return true;
                // F10 released only the colour input. Keep this frame's camera depth copy valid.
                if (Time.frameCount < _texRetryFrame) return false;
                if (_color.Create() && (_colorPtr = _color.GetNativeTexturePtr()) != IntPtr.Zero) return true;
                _texRetryFrame = Time.frameCount + 300;
                Plugin.Log.LogError("WarpHook: could not restore the colour input; showing the game's picture, next try in 300 frames");
                return false;
            }
            if (Time.frameCount < _texRetryFrame) return false;     // a failed creation is not retried every frame
            if (_color) { _color.Release(); UnityEngine.Object.Destroy(_color); }
            if (_out) { _out.Release(); UnityEngine.Object.Destroy(_out); }
            if (_depth) { _depth.Release(); UnityEngine.Object.Destroy(_depth); }
            _color = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "FW_Color", filterMode = FilterMode.Point };
            _out = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "FW_Out", enableRandomWrite = true, filterMode = FilterMode.Point };
            _depth = new RenderTexture(dw, dh, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear) { name = "FW_Depth", filterMode = FilterMode.Point };
            if (!_color.Create() || !_out.Create() || !_depth.Create())
            {
                // Give back what was made (a retry every frame would otherwise pile up full-size textures) and wait before
                // trying again; the depth copy must not keep writing into a texture that is gone.
                foreach (RenderTexture rt in new[] { _color, _out, _depth }) { try { rt.Release(); UnityEngine.Object.Destroy(rt); } catch { } }
                _color = _out = _depth = null; _depthCbKey = null;
                try { if (_depthCb != null) _depthCb.Clear(); } catch { }
                _texRetryFrame = Time.frameCount + 300;
                Plugin.Log.LogError($"WarpHook: could not create render textures ({w}x{h}); the game's own picture is shown, next try in 300 frames");
                return false;
            }
            _colorPtr = _color.GetNativeTexturePtr(); _outPtr = _out.GetNativeTexturePtr(); _depthPtr = _depth.GetNativeTexturePtr();
            _depthCbKey = null;     // the command buffer holds the old depth texture
            Plugin.Log.LogInfo($"WarpHook: render textures colour/out {w}x{h} ARGBHalf, depth {dw}x{dh} RFloat");
            return true;
        }

        // Rebuilds the camera's depth-copy command buffer when its inputs change. Returns true if it was rebuilt,
        // in which case this frame's depth was copied by the old buffer (or not at all) and must not be used.
        static bool EnsureDepthCopy()
        {
            // Game code re-sorts camera command buffers (remove all, add back); make sure ours is still there.
            if (Time.frameCount % 120 == 0)
            {
                bool found = false;
                foreach (CommandBuffer cb in _cam.GetCommandBuffers(CameraEvent.BeforeImageEffects)) if (cb.name == DepthCbName) { found = true; break; }   // wrappers differ, compare by name
                if (!found)
                {
                    _cam.AddCommandBuffer(CameraEvent.BeforeImageEffects, _depthCb);
                    _depthReadyFrame = Time.frameCount + 1;
                    Plugin.Log.LogWarning("WarpHook: depth copy command buffer was removed from the camera; added it back");
                }
            }
            WarpDepthSource src = _effDepthSource;
            Vector2 scale = new Vector2(DepthUvScaleX.Value, DepthUvScaleY.Value);
            Vector2 offset = new Vector2(DepthUvOffsetX.Value, DepthUvOffsetY.Value);
            // DLSS / FSR: the camera draws into the bottom-left rect (ratio x ratio) of a full-size buffer, so the scene's
            // depth only fills that corner (seen in raid: camera 1920x1080, rect 0.5, depth texture 3840x2160).
            // Copy just that part. Rotation does not need depth, movement does: without this it smears everywhere.
            Rect cr = _cam.rect;
            if (cr.width > 0.01f && cr.height > 0.01f && (cr.width < 0.999f || cr.height < 0.999f))
            {
                offset = new Vector2(cr.x + offset.x * cr.width, cr.y + offset.y * cr.height);
                scale = new Vector2(scale.x * cr.width, scale.y * cr.height);
            }
            if (_effFlipResolved) { offset.y += scale.y; scale.y = -scale.y; }
            string key = $"{src}|{scale.x}|{scale.y}|{offset.x}|{offset.y}|{_depth.GetInstanceID()}";
            if (key == _depthCbKey) return false;
            _depthCbKey = key;
            _depthCb.Clear();
            if (src != WarpDepthSource.DlssCopy)
            {
                RenderTargetIdentifier id =
                    src == WarpDepthSource.CameraDepth ? new RenderTargetIdentifier(BuiltinRenderTextureType.Depth) :
                    src == WarpDepthSource.GlobalProperty ? new RenderTargetIdentifier(Shader.PropertyToID("_CameraDepthTexture")) :
                    new RenderTargetIdentifier(BuiltinRenderTextureType.ResolvedDepth);
                // Default blit shader: samples the depth texture's red channel over the given UV rectangle.
                _depthCb.Blit(id, new RenderTargetIdentifier(_depth), scale, offset);
                _depthCb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            }
            Plugin.Log.LogInfo($"WarpHook: depth copy rebuilt: {src} uv scale {scale} offset {offset} -> {_depth.width}x{_depth.height}");
            return true;
        }

        static void Store(float* dst, Matrix4x4 m)
        {
            // Same convention as WarpCamera.Store: Unity's column-major storage read row-major is the transpose,
            // which is the row-vector matrix the runtime wants.
            for (int i = 0; i < 16; i++) dst[i] = m[i];
        }

        static void CurrentTest(out float yaw, out float pitch, out string label)
        {
            yaw = Plugin.TestYaw.Value; pitch = Plugin.TestPitch.Value; label = null;
            float period = Plugin.AutoTestSeconds.Value;
            if (period <= 0f) return;
            if (Time.unscaledTime - _phaseStart > period) { _phase = (_phase + 1) % 4; _phaseStart = Time.unscaledTime; _frameInPhase = 0; _shotPending = true; }
            switch (_phase)
            {
                case 0: yaw = 0; pitch = 0; label = "a_yaw0"; break;
                case 1: yaw = 3; pitch = 0; label = "b_yaw3right"; break;
                case 2: yaw = 0; pitch = 3; label = "c_pitch3up"; break;
                default: yaw = -6; pitch = 0; label = "d_yaw6left"; break;
            }
        }

        // Harmony prefix. `source` is by ref because, on a camera without SSAAPropagator, SSAAImpl draws `source`
        // itself and we hand it our own texture instead. Never returns false: the game's final blit always runs.
        static void BeforeFinalBlit(SSAAImpl __instance, ref RenderTexture source, RenderTexture destination)
        {
            if (!ReferenceEquals(__instance, _impl)) return;
            if (_broken)
            {   // effects held back earlier this frame (OverlayRedraw) still go on the game's own picture
                RenderTexture act = RenderTexture.active;
                CloseExtraWindow();
                OverlayRedraw.AfterFinalImage(_prop, false, false);
                RenderTexture.active = act;
                return;
            }
            // SSAAImpl sets its target with SetRenderTarget(destination) where destination is usually null, so leave
            // the active render target exactly as the previous effect left it.
            RenderTexture active = RenderTexture.active;
            try
            {
                _shown = null; _shownFlipped = false;
                LaserMask.TrimDepth(false);
                LightFix.TrimTargets(false);
                if (_fallback && Time.frameCount - _fallbackFrame > 600)
                {
                    _fallback.Release(); UnityEngine.Object.Destroy(_fallback); _fallback = null;
                }
                if (_mask != null && _mask.Texture && (!Plugin.Enabled.Value || !WeaponMask.Enabled.Value))
                {
                    _mask.ReleaseRt(); _maskPtrOf = null; _maskPtr = IntPtr.Zero;
                }
                Run(__instance, ref source, destination);
                // LaserMask took the own laser out of the scene this frame (if it did): draw it on whatever SSAAImpl will
                // show, warped or not, so that no exit of Run loses it. Before LookAhead.Restore: it uses BaseView.
                if (_shown != null && !_shownFlipped) LaserMask.DrawOverlay(_cam, _shown, _mask);
            }
            catch (Exception e)
            {
                _broken = true;     // stay out of the way; the game's own image keeps showing
                Plugin.Log.LogError("WarpHook: disabled after exception: " + e);
            }
            finally
            {
                // No event 1 this frame (pause, gate, off, an error): tell the presenter that the back buffer is the game's
                // from here on, before SSAAImpl and the HUD draw into it.
                if (_event1Frame != Time.frameCount) CloseExtraWindow();
                // Screen-fixed effects held back from the captured picture (OverlayRedraw, 0.6.6): drawn now, unmoved, on
                // whatever SSAAImpl shows (warped or not, any exit of Run), after the laser. Their overlay goes to the
                // presenter after this frame's event 1. Never throws; does nothing when no effect was held back.
                OverlayRedraw.AfterFinalImage(_prop, _event1Frame == Time.frameCount, LastFinalFlipped);
                RenderTexture.active = active; LookAhead.Restore();   // mask and matrices are taken: put the player and camera back
            }
        }

        /// <summary>Velocity (m/s, Strength x fade x screen-effect pause applied) and time cap (ms) handed to the native side on
        /// the last hooked frame; 0 when no movement was sent. For the status log only.</summary>
        public static float MoveSentSpeed, MoveSentMaxMs;
        /// <summary>moveEnable of the last hooked frame (0 none, 1 guessing, 2 next position). For the status log only.</summary>
        public static int MoveModeSent;
        static bool _wasOn;
        const int EvRelease = 3;
        const int EvCloseWindow = 5;
        static CommandBuffer _closeCb;
        static int _closedFrame = -1;

        /// <summary>Extra frames only. On a hooked frame that sends no render event 1, the presenter would not learn that the
        /// game has started drawing its final picture and HUD into the back buffer, and one more extra frame of the last
        /// picture could be drawn over it. Render event 5 (FwNative 0.7.0+; an older DLL ignores it) closes that window
        /// until the next frame with event 1. Once per frame, never throws.</summary>
        static void CloseExtraWindow()
        {
            try
            {
                if (_closedFrame == Time.frameCount || !Plugin.ExtraFrames || !Plugin.NativeReady || Plugin.RenderEvent == IntPtr.Zero) return;
                _closedFrame = Time.frameCount;
                if (_closeCb == null) { _closeCb = new CommandBuffer { name = "FrameWarp close" }; _closeCb.IssuePluginEventAndData(Plugin.RenderEvent, EvCloseWindow, IntPtr.Zero); }
                Graphics.ExecuteCommandBuffer(_closeCb);
            }
            catch { }
        }
        static CommandBuffer _relCb;

        /// <summary>Runs once on the switch from Frame Warp on to off (F10 or the menu), from the first hooked frame that sees it
        /// off. With Frame Warp off, Run returns before its normal render event, so send the release here.
        /// Limits: it runs inside the render hook (main thread, inside SSAAImpl.OnRenderImage), so a switch-off in a menu or
        /// outside a raid is handled on the next hooked frame, and never while the hook is broken (_broken: Run is not called).
        /// Never throws.</summary>
        static void OnDisabledOnce()
        {
            try
            {
                MoveSentSpeed = 0f; MoveSentMaxMs = 0f; MoveModeSent = 0;
                // Render event 3 (FwNative 0.7.0+): the presenter was stopped by FwPresenterConfigure(0); this lets it give
                // back its pictures and its hold on the graphics device now. An older FwNative.dll ignores the event.
                if (Plugin.NativeReady && Plugin.RenderEvent != IntPtr.Zero)
                {
                    if (_relCb == null) _relCb = new CommandBuffer { name = "FrameWarp release" };
                    _relCb.Clear();
                    _relCb.IssuePluginEventAndData(Plugin.RenderEvent, EvRelease, IntPtr.Zero);
                    Graphics.ExecuteCommandBuffer(_relCb);
                    GL.InvalidateState();
                }
                // Colour is overwritten in full before use. Depth is still a camera command buffer
                // target and the output can be shown again if the first evaluation fails.
                // The colour input stays too: NVIDIA's runtime keeps memory for every texture it has been handed, so a fresh one
                // at each switch-on made the card's use grow (measured). The same one is handed over again.
                Plugin.Log.LogInfo("WarpHook: Frame Warp switched off (native release asked for)");
            }
            catch (Exception e) { try { Plugin.Log.LogWarning("WarpHook: switch-off step failed: " + e.Message); } catch { } }
        }

        static void Run(SSAAImpl impl, ref RenderTexture source, RenderTexture destination)
        {
            if (!Plugin.Enabled.Value) { if (_wasOn) { _wasOn = false; OnDisabledOnce(); } return; }
            _wasOn = true;
            MoveSentSpeed = 0f; MoveSentMaxMs = 0f; MoveModeSent = 0;     // set below when this frame sends movement (status log only)
            if (_cam == null) { Detach(); return; }
            bool passThrough = PassThroughTest.Value;
            FwStatus st = default;
            bool nativeOk = Plugin.NativeReady;
            if (nativeOk) { Native.FwGetStatus(out st); if (st.initTried != 0 && st.initOk == 0) nativeOk = false; }

            // The finished image: the propagator's current texture if there is one, else Unity's source.
            RenderTexture src = null, dst = null;
            bool viaPropagator = _prop != null && _prop.GetSourceDestination(out src, out dst) && src != null && dst != null;
            if (!viaPropagator) { src = source; dst = null; }
            if (src == null) return;

            bool flip = FlipColorV.Value == WarpFlip.Yes || (FlipColorV.Value == WarpFlip.Auto && impl.FlippedV);
            _shown = src; _shownFlipped = flip; LastFinalFlipped = flip;
            if (Diagnostics.Value) Diag(impl, source, destination, src, dst, viaPropagator, flip, st);
            if (!passThrough && !nativeOk) return;

            // Night vision / thermal / flash burn (Advanced: Safety): show the game's own picture. Return before the mask, the
            // colour copy, the render event and Present: SSAAImpl draws src untouched (an ordinary gate would still show the
            // runtime's identity warp), and without this frame's event the presenter makes no extra frames. Look-ahead saw the
            // same answer through SceneGates.Check and did not turn this frame (laApplied is checked anyway). Tests
            // (pass-through, Show mask) keep running as before. _shown = src stays set, so LaserMask still draws a laser it
            // took out of the scene on the frame or two before the pause began.
            string pause = WarpPause.Check(_cam);
            if (pause != null && !passThrough && !(WeaponMask.DebugShow != null && WeaponMask.DebugShow.Value) && LookAhead.AppliedFrame != Time.frameCount)
            {
                MoveTracker.Update();                                       // keeps its frame counter and PauseLog current
                string g = LookAhead.CheckedFrame == Time.frameCount ? LookAhead.Gate : SceneGates.Check(_cam);
                LastGateReason = g ?? pause;
                LowFpsLog.Frame(false, "gate: " + LastGateReason);
                if (_dcPhase >= 0) StepDirectionCheck(false);
                return;
            }

            int w = src.width, h = src.height;
            int dw = DepthAtOutputRes.Value ? w : _cam.pixelWidth, dh = DepthAtOutputRes.Value ? h : _cam.pixelHeight;
            WarpDepthSource depthSource = DepthSource.Value;
            // DLSS on: use the game's own DLSS depth copy (exact size and alignment), flipped when the game says its DLSS
            // inputs are upside down. Seen in raid: the plain copy shimmered under DLSS, this one was clean.
            bool autoDlss = false;
            if (!passThrough && depthSource == WarpDepthSource.ResolvedDepth && AutoDlssDepth.Value && _dlssOf != null && impl.UsesDLSSUpscaler())
            {
                DLSSWrapper w0 = _dlssOf(impl);
                if (w0 != null && w0.DepthBuffer != null) { depthSource = WarpDepthSource.DlssCopy; autoDlss = true; }
            }
            if (autoDlss != _autoDlssLogged) { _autoDlssLogged = autoDlss; Plugin.Log.LogInfo("WarpHook: depth source " + (autoDlss ? "DLSS copy (automatic), flip " + impl.SwapDLSSUpDown : DepthSource.Value.ToString())); }
            _effDepthSource = depthSource;
            bool flipDepth = autoDlss ? impl.SwapDLSSUpDown : FlipDepthV.Value;
            RenderTexture dlssDepth = null; bool fellBack = false;
            if (!passThrough && depthSource == WarpDepthSource.DlssCopy)
            {
                DLSSWrapper wrapper = _dlssOf != null ? _dlssOf(impl) : null;
                dlssDepth = wrapper != null && impl.UsesDLSSUpscaler() ? wrapper.DepthBuffer : null;
                // DLSS is off (or its copy is missing) while DepthSource says DlssCopy: use the ordinary depth, unflipped,
                // instead of stopping. Seen in raid 18:37: the warp sat at "idle: waiting" after DLSS was switched off.
                if (dlssDepth == null) { depthSource = WarpDepthSource.ResolvedDepth; _effDepthSource = depthSource; fellBack = true; }
            }
            _effFlipResolved = !fellBack && FlipDepthV.Value;
            if (fellBack != _fellBackLogged) { _fellBackLogged = fellBack; Plugin.Log.LogInfo("WarpHook: DlssCopy depth " + (fellBack ? "not available (DLSS off): using ResolvedDepth" : "available again")); }
            if (!EnsureTextures(w, h, dw, dh)) return;
            if (EnsureDepthCopy()) _depthReadyFrame = Time.frameCount + 1;

            // No-warp mask (weapon, arms, lens, legs): drawn BEFORE the colour blit so it is no longer the bound target
            // when the native event reads it. Same size as _color. Orientation: drawn through the camera's own view and
            // un-jittered projection into a render texture, i.e. render-texture orientation, which is what _color holds
            // after the optional `flip` above (that flip exists to make colour match the camera's depth). So no flip here.
            RenderTexture mask = null;
            if (!passThrough && WeaponMask.Enabled != null && WeaponMask.Enabled.Value)
            {
                if (_mask == null) _mask = new WeaponMask { Log = s => Plugin.Log.LogInfo(s) };
                mask = _mask.Render(_cam, w, h, flip);
                _maskDrawn = _mask.LastDrawn;
            }
            _maskPassed = mask != null;
            if (mask != null) MaskPassedFrame = Time.frameCount;
            if (mask != null && WeaponMask.DebugShow.Value)
            {
                Present(mask, src, dst, viaPropagator, flip, ref source);   // red silhouette on black, shown upright
                return;
            }
            if (mask != null && !ReferenceEquals(mask, _maskPtrOf)) { _maskPtrOf = mask; _maskPtr = mask.GetNativeTexturePtr(); }

            if (flip) Graphics.Blit(src, _color, new Vector2(1f, -1f), new Vector2(0f, 1f)); else Graphics.Blit(src, _color);

            if (passThrough)
            {
                // No runtime involved: proves that taking the image out and writing it back leaves the picture intact.
                Present(_color, src, dst, viaPropagator, flip, ref source);
                return;
            }
            bool lightRemoved = _dcPhase < 0 && LightFix.Remove(_cam, _color, _out, flip);
            if (Time.frameCount < _depthReadyFrame) return;

            // A failed evaluate leaves FW_Out stale: fall back to the game's image for 120 frames.
            if (st.evalFailCount != _seenFails)
            {
                if (Time.frameCount >= _holdUntilFrame)
                    Plugin.Log.LogWarning($"WarpHook: evaluate failed (0x{st.lastEvalResult:X}, {st.evalFailCount} so far); showing the unwarped image while it keeps failing");
                _seenFails = st.evalFailCount; _holdUntilFrame = Time.frameCount + 120;
            }

            if (dlssDepth != null)
            {
                if (flipDepth) Graphics.Blit(dlssDepth, _depth, new Vector2(1f, -1f), new Vector2(0f, 1f)); else Graphics.Blit(dlssDepth, _depth);
            }

            // Test angles: yaw right +, pitch UP + (config / auto test); the direction check overrides them.
            bool capturing = _dcPhase >= 0;
            float yaw, pitch; string label;
            if (capturing) { yaw = DcYaw[_dcPhase]; pitch = -DcPitchDown[_dcPhase]; label = null; }
            else CurrentTest(out yaw, out pitch, out label);
            Matrix4x4 view = _cam.worldToCameraMatrix;
            // nonJitteredProjectionMatrix: the upscaled / TAA-resolved colour has no jitter. Depth was rendered with the
            // jittered matrix (at most half a render-resolution pixel off), which the runtime has no input for.
            Matrix4x4 proj = GL.GetGPUProjectionMatrix(_cam.nonJitteredProjectionMatrix, Plugin.FlipProjectionY.Value);
            Matrix4x4 targetView;
            if (capturing || TargetView == null || !TargetView(_cam, view, out targetView))
            {
                // Same native rotation as the live mouse path (LiBuildTargetView -> rotateView): yaw about world up,
                // pitch about the camera's horizontal right axis. It takes pitch DOWN, the test angle is UP.
                targetView = RotatedView(view, yaw, -pitch);
            }

            FwFrame* f = (FwFrame*)_frames + _slot;
            _slot = (_slot + 1) % Ring;
            f->color = _colorPtr; f->depth = _depthPtr; f->output = _outPtr;
            f->noWarpMask = mask != null ? _maskPtr : IntPtr.Zero;
            f->width = (uint)w; f->height = (uint)h;
            f->depthWidth = (uint)_depth.width; f->depthHeight = (uint)_depth.height;
            f->depthInverted = SystemInfo.usesReversedZBuffer ? 1 : 0;
            f->warp = 1;
            f->late = default(LiParams);
            f->camVelocity[0] = f->camVelocity[1] = f->camVelocity[2] = 0f;
            f->moveEnable = 0; f->moveMaxMs = 0f; f->moveSerial = 0;
            // Scene states where the camera is not the player's eye or the colour is stale: no late warp at all this
            // frame (late.enable = 0 also means no presenter extra frames for it).
            // Look-ahead already asked this frame (before it turned anything): reuse its answers, one FillParams per frame.
            bool laChecked = LookAhead.CheckedFrame == Time.frameCount;
            bool laApplied = LookAhead.AppliedFrame == Time.frameCount;
            MoveTracker.Update();
            string gate = laChecked ? LookAhead.Gate : SceneGates.Check(_cam);
            LastGateReason = gate;
            // The real thing: let the native side build the target view from the newest mouse counts at the
            // moment the render thread runs the warp. Test angles (label != null or non-zero) take priority.
            bool lateOn = false;
            if (!capturing && label == null && yaw == 0f && pitch == 0f && gate == null && Plugin.Late != null && Plugin.LateInputEnabled.Value)
            {
                if (laChecked) { lateOn = LookAhead.LateOk; if (lateOn) f->late = LookAhead.Late; }
                else lateOn = Plugin.Late.FillParams(ref f->late, _cam.transform.eulerAngles.y);
            }
            if (laApplied)
            {
                // `view` is the predicted pose that was rendered. The native side builds the target from the game's
                // own (base) view; with the late warp refused or off, the frame is warped back to the base view.
                targetView = LookAhead.BaseView;
                f->moveSerial = 1;     // the look-ahead flag (was reserved2 = 1)
            }
            // Movement: only together with the live late warp (never with test angles / direction check / pass-through).
            if (lateOn && Plugin.NativeHasMovement && MoveTracker.Allowed)
            {
                Vector3 v = MoveTracker.Velocity * MoveTracker.EffectiveStrength;   // Strength x the low-fps fade
                f->camVelocity[0] = v.x; f->camVelocity[1] = v.y; f->camVelocity[2] = v.z;
                f->moveEnable = 1;
                // Max time ahead (ms); grown at low fps only with Advanced: Low fps / Longer movement reach at low fps (0.7.0).
                f->moveMaxMs = MoveTracker.MoveMaxMsInUse();
                MoveSentSpeed = v.magnitude; MoveSentMaxMs = f->moveMaxMs; MoveModeSent = 1;
                // Advanced: Movement / Movement without guessing: glide to the next frame's position instead (velocity and
                // time cap stay filled as above). With moveEnable 2 the native side takes targetWorldToView as the base view
                // in every frame (fwshared.h baseViewOf; the field below is a serial, not the look-ahead flag): it already holds
                // LookAhead.BaseView on a look-ahead frame, and is set to the rendered view otherwise (the same matrix
                // RotatedView returns for 0 test angles, which lateOn requires).
                if (MoveTracker.NoGuessActive)
                {
                    int serial = MoveTracker.TakeSerial(laApplied);
                    if (serial >= 2)
                    {
                        f->moveEnable = 2; f->moveSerial = serial; MoveModeSent = 2;
                        if (!laApplied) targetView = view;
                    }
                }
            }
            Store(f->targetWorldToView, targetView); Store(f->targetViewToClip, proj);
            Store(f->renderedWorldToView, view); Store(f->renderedViewToClip, proj);

            _evalCb.Clear();
            // Steady flashlight in Extra frames: the brightening map goes right before this frame's event 1 (paired by order).
            IntPtr lightGain = LightFix.TakeNativeGain();
            if (lightGain != IntPtr.Zero) _evalCb.IssuePluginEventAndData(Plugin.RenderEvent, LightFix.EvLightGain, lightGain);
            _evalCb.IssuePluginEventAndData(Plugin.RenderEvent, EvRenderedFrame, (IntPtr)f);
            Graphics.ExecuteCommandBuffer(_evalCb);
            _event1Frame = Time.frameCount;
            // The runtime binds its own shaders and targets on Unity's device context; make Unity re-apply its state.
            GL.InvalidateState();

            // FW_Out only holds a picture once the runtime has evaluated at least once (status lags by a frame or two).
            bool showing = ShowWarped.Value && st.initOk != 0 && st.evalCount > 0 && Time.frameCount >= _holdUntilFrame;
            if (showing) Present(lightRemoved ? LightFix.Reapply(_out) : _out, src, dst, viaPropagator, flip, ref source);
            if (showing && lateOn) LastLateShownFrame = Time.frameCount;
            LowFpsLog.Frame(showing && lateOn, lateOn ? (showing ? null : "warped picture not ready / evaluate failed")
                : capturing ? "direction check" : (label != null || yaw != 0f || pitch != 0f) ? "test angles"
                : gate != null ? "gate: " + gate : Plugin.Late == null || !Plugin.LateInputEnabled.Value ? "late input off" : Plugin.Late.Reason);
            if (capturing) StepDirectionCheck(showing);

            if (label != null && _shotPending && ++_frameInPhase > 20)
            {
                _shotPending = false;
                string path = Path.Combine(Plugin.OutDir, $"shot_{DateTime.Now:HHmmss}_{label}.png");
                ScreenCapture.CaptureScreenshot(path);
                Plugin.Log.LogInfo("screenshot " + path);
            }
        }

        // Hands `image` to SSAAImpl's final blit in place of the game's own picture.
        static void Present(RenderTexture image, RenderTexture src, RenderTexture dst, bool viaPropagator, bool flip, ref RenderTexture source)
        {
            RenderTexture target = dst;
            if (!viaPropagator)
            {
                if (_fallback == null || _fallback.width != src.width || _fallback.height != src.height || _fallback.format != src.format)
                {
                    if (_fallback) { _fallback.Release(); UnityEngine.Object.Destroy(_fallback); }
                    _fallback = new RenderTexture(src.width, src.height, 0, src.format) { name = "FW_Present" };
                }
                target = _fallback;
                _fallbackFrame = Time.frameCount;
            }
            if (flip) Graphics.Blit(image, target, new Vector2(1f, -1f), new Vector2(0f, 1f)); else Graphics.Blit(image, target);
            _shown = target;    // same orientation as src (the flip above undoes the one on the way in); LaserMask draws here after Run
            // Same contract as every EFT effect: write the propagator's destination, then flip the pair, so that
            // SSAAImpl.OnRenderImage (the original, running next) reads our texture. Without a propagator SSAAImpl
            // draws its `source` argument, so that is replaced instead.
            if (viaPropagator) _prop.ReleaseSourceDestination(src, dst); else source = _fallback;
        }

        static void Diag(SSAAImpl impl, RenderTexture unitySrc, RenderTexture unityDst, RenderTexture src, RenderTexture dst, bool viaPropagator, bool flip, FwStatus st)
        {
            string key = $"{src.width}x{src.height}|{_cam.pixelWidth}x{_cam.pixelHeight}|{impl.UsesDLSSUpscaler()}";
            if (key != _diagKey) { _diagKey = key; _diagFrames = 0; }
            int n = ++_diagFrames;
            if (n != 1 && n != 60 && n != 600) return;
            if (n == 600) DumpScene(_cam);      // again once the raid HUD exists
            Texture gd = Shader.GetGlobalTexture("_CameraDepthTexture");
            string D(RenderTexture t) => t == null ? "null" : $"{t.name} {t.width}x{t.height} {t.format}";
            Plugin.Log.LogInfo($"WarpHook diag #{n}: final image {D(src)} (via propagator {viaPropagator}) scratch {D(dst)} | unity src {D(unitySrc)} dst {(unityDst == null ? "backbuffer" : D(unityDst))}"
                + $" | camera pixels {_cam.pixelWidth}x{_cam.pixelHeight} rect {_cam.rect} target {(_cam.targetTexture == null ? "screen" : D(_cam.targetTexture))} screen {Screen.width}x{Screen.height}"
                + $" | global _CameraDepthTexture at this point {(gd == null ? "null" : $"{gd.width}x{gd.height} {gd.graphicsFormat}")}"
                + $" | ratio {(_ssaa != null ? _ssaa.GetCurrentSSRatio() : -1f):F3} dlss {impl.UsesDLSSUpscaler()} fsr {impl.UsesFSRUpscaler()} fsr2 {impl.UsesFSR2Upscaler()} fsr3 {impl.UsesFSR3Upscaler()}"
                + $" | SSAAImpl.FlippedV {impl.FlippedV} SwapDLSSUpDown {impl.SwapDLSSUpDown} -> colour flip {flip} | path {_cam.actualRenderingPath} hdr {_cam.allowHDR} reversedZ {SystemInfo.usesReversedZBuffer}"
                + $" | jitter px {UnityEngine.Rendering.PostProcessing.TemporalAntialiasing.jitterPixelSpace} | evals {st.evalCount} fails {st.evalFailCount}");
        }

        // Answers "is the HUD drawn after this camera": lists every camera and canvas once.
        static void DumpScene(Camera main)
        {
            try
            {
                foreach (Camera c in Camera.allCameras)
                    Plugin.Log.LogInfo($"WarpHook scene: camera '{c.name}' depth {c.depth} {(c == main ? "(hooked) " : "")}enabled {c.enabled} target {(c.targetTexture == null ? "screen" : c.targetTexture.name)} clear {c.clearFlags} mask 0x{c.cullingMask:X} rect {c.rect}");
                foreach (Canvas cv in UnityEngine.Object.FindObjectsOfType<Canvas>())
                    if (cv.isRootCanvas && cv.isActiveAndEnabled)
                        Plugin.Log.LogInfo($"WarpHook scene: canvas '{cv.name}' {cv.renderMode} camera {(cv.worldCamera == null ? "none" : cv.worldCamera.name)} order {cv.sortingOrder}");
                int i = 0;
                foreach (Component comp in main.GetComponents<Component>())
                {
                    if (comp == null) { i++; continue; }
                    bool fx = comp.GetType().GetMethod("OnRenderImage", System.Reflection.BindingFlags.DeclaredOnly | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic) != null;
                    Behaviour b = comp as Behaviour;
                    if (fx) Plugin.Log.LogInfo($"WarpHook scene: image effect #{i} {comp.GetType().Name} {(b != null && b.enabled ? "on" : "off")}");
                    i++;
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("WarpHook: scene dump failed: " + e.Message); }
        }
    }

    /// <summary>Test/LowFpsLog: one line every 10 s while the game runs below Test/LowFpsLogBelowFps (45): game fps, share of
    /// hooked frames shown warped, why the others were not, the native result seen once per game frame (LiGetLast: the newest
    /// warp of the single warp or the presenter's extra frames), late-turn size, and the low-fps limits in use. Never throws:
    /// a failure turns the log off (logged once), the warp is not affected.</summary>
    internal static class LowFpsLog
    {
        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<float> BelowFps;
        const float WindowSec = 10f;
        static float _start = -1f; static int _startFrame;
        static int _frames, _warped, _nOk, _nIdle, _nOld, _nBig, _nOther, _samples, _angN;
        static double _angSum, _angMax, _laCapSum, _moveSum, _ageLimSum, _turnLimSum;
        static readonly System.Collections.Generic.Dictionary<string, int> _why = new System.Collections.Generic.Dictionary<string, int>();
        static bool _broken;
        static bool On => !_broken && Enabled != null && Enabled.Value;

        static void Fail(Exception e)
        {
            _broken = true;
            try { Plugin.Log.LogWarning("LowFpsLog: off after exception (warp not affected): " + e.Message); } catch { }
        }

        // Counters in reasons ("(5 frames)") would split one reason into many keys.
        static string Norm(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            bool inDigits = false;
            foreach (char c in s)
            {
                if (char.IsDigit(c)) { if (!inDigits) sb.Append('#'); inDigits = true; }
                else { sb.Append(c); inDigits = false; }
            }
            return sb.ToString();
        }

        /// <summary>Once per hooked frame, from WarpHook.Run. why = null when warped.</summary>
        public static void Frame(bool warped, string why)
        {
            if (!On) return;
            try
            {
                _frames++;
                if (warped) _warped++;
                else
                {
                    string k = Norm(why ?? "?");
                    int n; _why.TryGetValue(k, out n); _why[k] = n + 1;
                }
            }
            catch (Exception e) { Fail(e); }
        }

        static void Reset(float now)
        {
            _start = now; _startFrame = Time.frameCount;
            _frames = _warped = _nOk = _nIdle = _nOld = _nBig = _nOther = _samples = _angN = 0;
            _angSum = _angMax = _laCapSum = _moveSum = _ageLimSum = _turnLimSum = 0;
            _why.Clear();
        }

        /// <summary>Once per Update, from Plugin.Update.</summary>
        public static void Sample()
        {
            if (!On) { _start = -1f; return; }
            try
            {
                float now = Time.unscaledTime;
                if (_start < 0f) { Reset(now); return; }
                LiNative.LiGetLast(out LiResult r);
                if (r.applied == 1)
                {
                    _nOk++;
                    double a = Math.Sqrt((double)r.yawDeg * r.yawDeg + (double)r.pitchDeg * r.pitchDeg);
                    _angN++; _angSum += a; if (a > _angMax) _angMax = a;
                }
                else if (r.applied == 0) _nIdle++;
                else if (r.applied == -3) _nOld++;
                else if (r.applied == -5) _nBig++;
                else _nOther++;
                _samples++;
                _laCapSum += LookAhead.YawCapInUse; _moveSum += MoveTracker.EffectiveStrength;
                LateInput li = Plugin.Late;
                if (li != null) { _ageLimSum += li.AgeLimitMs; _turnLimSum += li.EffectiveMaxDeltaDeg; }
                if (now - _start < WindowSec) return;
                float secs = now - _start;
                float fps = secs > 0f ? (Time.frameCount - _startFrame) / secs : 0f;
                if (fps > 0f && fps < BelowFps.Value && _frames > 0) Write(fps, secs);
                Reset(now);
            }
            catch (Exception e) { Fail(e); }
        }

        static void Write(float fps, float secs)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var list = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, int>>(_why);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new System.Text.StringBuilder(512);
            for (int i = 0; i < list.Count && i < 8; i++) sb.Append(i == 0 ? "" : "; ").Append(list[i].Key).Append(" x").Append(list[i].Value.ToString(ci));
            if (list.Count > 8) sb.Append("; (+").Append((list.Count - 8).ToString(ci)).Append(" other reasons)");
            double n = Math.Max(1, _samples);
            Plugin.Log.LogInfo(string.Format(ci,
                "low fps: game {0:F1} fps over {1:F0} s | warped {2} of {3} hooked frames ({4:F0} %) | not warped: {5} | native result once per frame: applied {6}, mouse still {7}, too old (-3) {8}, turn too large (-5) {9}, other {10} | late turn per applied warp: max {11:F1} deg, mean {12:F2} deg | age limit {13:F0} ms, general turn limit {14:F1} deg | look-ahead yaw cap {15:F1} deg (horizon cap {16:F0} ms) | movement strength in use {17:F2}",
                fps, secs, _warped, _frames, 100.0 * _warped / Math.Max(1, _frames), sb.Length > 0 ? sb.ToString() : "-",
                _nOk, _nIdle, _nOld, _nBig, _nOther, _angMax, _angN > 0 ? _angSum / _angN : 0.0,
                _ageLimSum / n, _turnLimSum / n, _laCapSum / n, LookAhead.HorizonCapInUse, _moveSum / n));
        }
    }
}

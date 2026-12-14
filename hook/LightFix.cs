// LightFix: "Steady flashlight". Single warp: all here. Extra frames: C# draws the
// brightening as a small map (see "Extra frames: brightening map" below) and FwNative.dll does the rest (render event 4).
//
// The problem: a weapon light (TacticalComboVisualController -> child "mode_00X" objects with ordinary Unity spot Lights,
// drawn by the deferred lighting pass; the laser's glow is another spot Light that LaserBeam adds to itself) is baked into
// the finished picture. The gun is held still by the no-warp mask, but the lit pool on the wall is scene colour, so the
// warp re-aims it with the world: it slides on a re-aimed picture and jumps back on the next game frame.
//
// The fix (approximate, picture space): model the light's brightening of the captured picture as a gain
//     C(x) = C0(x) * G(x),   G starts at 1 + k * I(x), with a smooth shoulder if the peak exceeds Gmax
// where I(x) is the light's shape on screen and k is "how bright the light is compared with the rest of the scene".
// The game renders in GAMMA colour space (PlayerSettings m_ActiveColorSpace = 0, read from the lab copy's
// globalgamemanagers): lights are summed directly in display-encoded values, so a light ratio shows 1:1 in the picture and
// there is no 1/2.2 power. (An earlier draft had one; for an 8x pool it gave +30 % where the light is at half strength and
// +57 % at a quarter. The game's tonemapping is not modelled either way.)
//   Remove  (before the warp, on WarpHook's own half-float copy _color):  _color *= 1 / G      -> unlit estimate C0
//   warp    (native, unchanged)
//   Reapply (after the warp): _lit = _out * G (same screen place = gun-fixed). Written to a texture of its own, never into
//   _out in place: when the native evaluate fails, _out keeps the last frame (already re-lit) and WarpHook can still show it
//   once (its status lags a frame); multiplying _out in place would square the light on that frame and compound on every
//   later stale showing.
// The game's own picture (the propagator's 8-bit textures) is never touched: every early exit or error leaves today's picture.
//
// I(x): sample a spot with a 5x5 grid, denser in the centre. Filter self hits, repair isolated near outliers,
// and skip patches across depth breaks. Within a patch interpolate reciprocal axial depth (exact on a plane)
// and attenuation * incidence. The cookie and triangle layout are cached. Positions are light-local for one
// spot, so a steady surface can reuse the uploaded mesh even as the player turns. A multiplicative slope
// limit fades cut edges and bounds the error of interpolating G and its reciprocal in Single warp.
// No shader of our own (none can be built for Unity 2022.3 here): Hidden/Internal-Colored with blend modes, as WeaponMask.
//   Remove : Blend DstColor Zero,  colour = 1/G              (one pass, values <= 1)
//   Reapply: Blend DstColor One,   colour = f_i - 1, alpha 0  (n passes, f_i = clamp(G / 2^i, 1, 2), product = G; values in [0,1])
// k: measured from the picture (default) every 4th frame: a small mip of _color is read back without waiting, the brightness of
// ray hits inside the pool is compared with hits just outside the cone at a similar distance:
//   k = (median L_in / median L_out - 1) / median I_in, smoothed. Or fixed by the setting.
//
// The divide and re-multiply here are for Single warp only. Extra frames re-warp _color and compare against the shown frame
// inside the native presenter: a darkened _color would remove the pool on every extra frame. There the native side divides
// and re-multiplies with the map this file draws.
//
// WarpHook calls Remove before the render event, consumes TakeNativeGain once, then calls Reapply only
// if Remove modified the picture and the warped result will be shown.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using UnityEngine;
using UnityEngine.Rendering;

namespace FrameWarpSpt
{
    public static unsafe class LightFix
    {
        public const string Section = "Advanced: Screen effects";
        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<float> Strength, MaxGain;

        /// <summary>Binds the settings. Call once from Plugin.Awake (menu order: after WarpHook.BindConfig). Binds once.</summary>
        public static void BindConfig(ConfigFile cfg)
        {
            if (Enabled != null) return;
            Enabled = cfg.Bind(Section, "Steady flashlight (experimental)", false, Plugin.Adv(
                "Keeps the light of a gun flashlight or laser in place on re-aimed pictures, so the lit spot no longer slides and jumps back. Works in Single warp and in Extra frames. Costs a little fps. Off: as before."));
            Strength = cfg.Bind(Section, "Steady flashlight strength", 0f, Plugin.Adv(
                "How much the flashlight brightens what it hits, compared with the scene around it. 0 = measured from the picture (recommended).",
                new AcceptableValueRange<float>(0f, 500f)));
            MaxGain = cfg.Bind(Section, "Steady flashlight limit", 16f, Plugin.Adv(
                "The most the light may brighten a spot. Lower it if the lit spot shows a dark or bright edge while you turn.",
                new AcceptableValueRange<float>(2f, 128f)));
        }

        /// <summary>One line for the readout / logs.</summary>
        public static string Status { get; private set; } = "off";

        // ---------------------------------------------------------------- state
        const int MaxLights = 4, RayN = 9, PatchN = RayN - 1, RayCount = RayN * RayN, CookieRes = 64;
        // Rays at -1.12, -0.28, 0, 0.28, 1.12. Outer samples measure the background beyond the cookie.
        const float Extent = 1.12f;
        // 13 Dec raid: with 5 x 5 rays (16 big patches) 10 of 16 patches were cut on a pillar and the rest showed as slabs.
        static readonly int[] RaySteps = { 0, 4, 8, 12, 16, 20, 24, 28, 32 };
        const int MapSide = 33, SingleSide = 65;   // finer for Single's interpolated reciprocal
        const int MaxVertices = MaxLights * SingleSide * SingleSide;
        static bool _broken, _shaderMissing, _loggedExtra, _loggedFirst;
        static Material _matMul, _matMulAdd;
        static Mesh[] _meshes = new Mesh[8];
        static CommandBuffer _cbRemove, _cbReapply;
        static int _removedFrame = -1, _passes, _statusFrame = -1000;
        static float _lastLog;
        static string _activeStatus;
        static Matrix4x4 _view, _proj;      // pose of this frame's Remove, reused by Reapply
        static RenderTexture _lit;          // Reapply's output: _out * G (never _out itself, see the top)

        [StructLayout(LayoutKind.Sequential)]
        struct Vtx { public Vector3 P; public Vector4 C; }
        static Vtx[][] _vtx = new Vtx[8][];
        static readonly VertexAttributeDescriptor[] _layout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.Float32, 4),
        };

        // lights
        static readonly List<Light> _lights = new List<Light>(), _tmpLights = new List<Light>(), _active = new List<Light>();
        static int _lightsFrame = -1000;
        static readonly Transform[] _roots = new Transform[3];
        static readonly List<TacticalComboVisualController> _combos = new List<TacticalComboVisualController>();
        static int _rayMask;

        // cookies: 64x64 alpha + grids (null key = no cookie: Unity's soft default, analytic)
        sealed class Cookie { public float[] A, Map, Single; }
        static readonly Dictionary<Texture, Cookie> _cookies = new Dictionary<Texture, Cookie>();
        static Cookie _defaultCookie;

        // Scratch for all lights. Only the cuts (one bit per coarse patch), side and count affect topology.
        static readonly float[] _depth = new float[RayCount], _falloff = new float[RayCount];
        static readonly float[] _fixedDepth = new float[RayCount], _fixedFalloff = new float[RayCount];
        static readonly RaycastHit[] _otherHits = new RaycastHit[12];
        static Collider _lastCollider;
        static bool _lastOwned;
        static readonly Vector3[] _pos = new Vector3[MaxVertices];
        static readonly float[] _gain = new float[MaxVertices];
        static readonly ushort[] _idx = new ushort[MaxLights * (SingleSide - 1) * (SingleSide - 1) * 6];
        static int _vertices, _indices, _side, _topologyVersion;
        static readonly ulong[] _patches = new ulong[MaxLights], _lastPatches = new ulong[MaxLights];   // 64 patches per light
        static bool AnyPatch() { for (int i = 0; i < MaxLights; i++) if (_patches[i] != 0) return true; return false; }
        static bool SamePatches() { for (int i = 0; i < MaxLights; i++) if (_patches[i] != _lastPatches[i]) return false; return true; }
        static int _lastVertices;
        static readonly int[] _meshVersion = new int[8];
        static Matrix4x4 _model;

        // Compare fresh samples with the last uploaded single-light mesh, never with the preceding frame.
        static readonly float[] _lastDepth = new float[RayCount], _lastFalloff = new float[RayCount];
        static Light _lastLight;
        static Cookie _lastCookie;
        static float _lastTan, _lastPower, _lastLimit, _lastPeak;
        static bool _reuse;
        static readonly Light[] _probeLights = new Light[MaxLights];
        static Action<AsyncGPUReadbackRequest> _onReadback;

        // Cost log counters, collected only while enabled.
        static bool _cost;
        static int _frames, _casts, _self, _near, _filled, _centreRepairs, _cuts, _cached;
        static long _ticks;
        static float _nearest = float.MaxValue;

        // strength k (auto)
        static float _k; static bool _kValid; static float _kObs, _ratio, _ratioOtherRows; static int _kIn, _kOut;
        static RenderTexture _probe; static bool _probePending; static int _probeAskFrame = -1000, _probeSeq;
        struct ProbeSample { public Vector2 Uv; public float I, Cookie, D; }
        static readonly List<ProbeSample> _samples = new List<ProbeSample>(MaxLights * RayCount), _pendingSamples = new List<ProbeSample>(MaxLights * RayCount);
        static readonly List<float> _lin = new List<float>(MaxLights * RayCount), _lout = new List<float>(MaxLights * RayCount), _iin = new List<float>(MaxLights * RayCount), _din = new List<float>(MaxLights * RayCount);

        static void Fail(string where, Exception e)
        {
            _broken = true; Status = "off after an error";
            try { Plugin.Log.LogWarning("LightFix: Steady flashlight is off for this session after an error in " + where + " (the picture is shown as before): " + e.Message); } catch { }
        }

        // ---------------------------------------------------------------- WarpHook entry points
        /// <summary>Called by WarpHook.Run after _color holds this frame's picture and before the render event. Divides the
        /// weapon lights' brightening out of `color`. Returns true when it did; then the frame's output must be shown
        /// through Reapply(_out) (and only if it is shown at all). Returns false (and leaves `color` alone) when off, in Extra frames (the native side does it then), on any error.</summary>
        public static bool Remove(Camera cam, RenderTexture color, RenderTexture output, bool flipped)
        {
            _removedFrame = _nativeGainFrame = -1;
            if (_broken || Enabled == null || !Enabled.Value)
            {
                if (Enabled != null && !Enabled.Value) Status = "off";
                if (_lit != null || _probe != null || _gainTex != null) ReleaseTextures();   // switched off (or broken): give the memory back, once
                return false;
            }
            try
            {
                // Extra frames: the native side takes the light out and puts it back (in the game frame's own warp and in
                // every extra frame). C# only draws the brightening as a small map and hands it over (render event 4).
                // Remove then returns false: _color is NOT changed here and Reapply never runs (one owner per frame).
                bool native = Plugin.ExtraFrames;
                if (native && !NativeGainAvailable())
                {
                    Status = "waits: only in Single warp";
                    if (!_loggedExtra) { _loggedExtra = true; Plugin.Log.LogInfo("LightFix: Steady flashlight only works in Single warp with this FwNative.dll (Frame Warp / Mode); it does nothing in Extra frames"); }
                    return false;
                }
                _loggedExtra = false;
                if (cam == null || color == null || output == null || !color.IsCreated() || !output.IsCreated()) return false;
                if (flipped) { Status = "waits: picture stored upside down"; return false; }
                if (!EnsureResources()) return false;

                GatherLights();
                bool auto = Strength.Value <= 0f;
                bool changed = false;
                for (int i = 0; i < MaxLights; i++)
                {
                    Light current = auto && i < _active.Count ? _active[i] : null;
                    if (!ReferenceEquals(current, _probeLights[i])) changed = true;
                    _probeLights[i] = current;
                }
                if (changed) ResetProbe();
                if (_active.Count == 0) { Status = "on, no weapon light"; return false; }

                bool sample = auto && ProbeDue();
                if (auto && !_kValid && !sample) { Status = "on, measuring the light"; return false; }
                _lastCollider = null;
                _cost = Plugin.CostLog != null && Plugin.CostLog.Value;
                long start = _cost ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                float k = auto ? (_kValid ? _k : 0f) : Strength.Value;
                float gmax = Mathf.Clamp(MaxGain.Value, 2f, native ? NativeGainMax : 128f);
                _passes = native ? 0 : Mathf.Clamp(Mathf.CeilToInt(Mathf.Log(gmax, 2f) - 1e-4f), 1, 7);

                Matrix4x4 view = cam.worldToCameraMatrix;
                Matrix4x4 proj = cam.nonJitteredProjectionMatrix;
                bool flipY = WeaponMask.FlipY != null && WeaponMask.FlipY.Value;
                if (flipY) proj.SetRow(1, -proj.GetRow(1));
                Matrix4x4 vp = proj * view;

                _side = native ? MapSide : SingleSide;
                _vertices = _active.Count * _side * _side;
                Array.Clear(_patches, 0, MaxLights); _reuse = false; _model = Matrix4x4.identity;
                _samples.Clear();
                float maxGain = 1f;
                for (int li = 0; li < _active.Count; li++)
                    maxGain = Mathf.Max(maxGain, BuildLight(li, k, gmax, vp, sample));

                // Capture the original lit picture. No feedback from the divide or the re-lit output.
                if (sample) AskProbe(color);
                if (!_reuse)
                {
                    _lastLight = null; // publish the cache only after a successful upload
                    if (maxGain >= 1.02f && AnyPatch())
                    {
                        UploadMeshes(gmax, native);
                        if (_active.Count == 1) _lastLight = _active[0];
                    }
                }
                if (_cost) LogCost(start, gmax);
                if (auto && !_kValid) { Status = "on, measuring the light"; return false; }
                if (maxGain < 1.02f || !AnyPatch()) { Status = "on, light too weak to matter"; return false; }

                if (native)
                {
                    if (!EnsureGain(color)) { Status = "off: could not make a texture"; return false; }
                    _gainUsed = Time.frameCount;
                    _cbRemove.Clear();
                    _cbRemove.SetRenderTarget(_gainTex);
                    _cbRemove.SetViewport(new Rect(0, 0, _gainTex.width, _gainTex.height));
                    _cbRemove.ClearRenderTarget(false, true, Color.clear);
                    _cbRemove.SetViewProjectionMatrices(view, proj);
                    _cbRemove.DrawMesh(_meshes[0], _model, _matAdd, 0, 0);
                    _cbRemove.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(0f, 1f, 0f, 1f, -1f, 1f));
                    SetActiveStatus(k, auto, maxGain, " (extra frames)");
                    if (!_loggedFirst)
                    {
                        _loggedFirst = true;
                        Plugin.Log.LogInfo("LightFix: Steady flashlight active in Extra frames: " + Status + $", brightening map {_gainTex.width}x{_gainTex.height}, most x{gmax:0.#}, upside-down drawing {(flipY ? "on" : "off")}, {_vertices / _active.Count} points per light");
                    }
                    FwLightGain* g = (FwLightGain*)_gainRing + _gainSlot;
                    _gainSlot = (_gainSlot + 1) % GainRing;
                    g->gain = _gainPtr; g->width = (uint)_gainTex.width; g->height = (uint)_gainTex.height;
                    g->gainMax = gmax; g->frameId = (uint)Time.frameCount; g->enable = 1; g->reserved = 0;
                    Graphics.ExecuteCommandBuffer(_cbRemove);
                    _nativeGain = (IntPtr)g; _nativeGainFrame = Time.frameCount;
                    return false;
                }

                // The output texture for Reapply is made BEFORE anything is changed, so a failure here leaves today's picture.
                if (!EnsureLit(output)) { Status = "off: could not make a texture"; return false; }
                _litUsed = Time.frameCount;

                int w = color.width, h = color.height;
                _cbRemove.Clear();
                _cbRemove.SetRenderTarget(color);
                _cbRemove.SetViewport(new Rect(0, 0, w, h));
                _cbRemove.SetViewProjectionMatrices(view, proj);
                _cbRemove.DrawMesh(_meshes[0], _model, _matMul, 0, 0);
                _cbRemove.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(0f, 1f, 0f, 1f, -1f, 1f));
                _view = view; _proj = proj;

                SetActiveStatus(k, auto, maxGain, "");
                if (!_loggedFirst) { _loggedFirst = true; Plugin.Log.LogInfo("LightFix: Steady flashlight active: " + Status + $", {_vertices / _active.Count} points per light, {_passes} re-apply passes"); }
                // Last: nothing after this can throw, so `true` is returned exactly when _color was changed.
                Graphics.ExecuteCommandBuffer(_cbRemove);
                _removedFrame = Time.frameCount;
                return true;
            }
            catch (Exception e) { _removedFrame = -1; Fail("Remove", e); return false; }
        }

        // Status text is built at most twice a second (no string garbage every frame).
        // Rebuilt at once when coming from another state (Status is then a different string object).
        static void SetActiveStatus(float k, bool auto, float maxGain, string tail)
        {
            if (!ReferenceEquals(Status, _activeStatus) || Time.frameCount - _statusFrame >= 30 || Time.frameCount < _statusFrame)
            {
                _statusFrame = Time.frameCount;
                _activeStatus = $"on, {_active.Count} light(s), strength {k:0.0}{(auto ? " (measured)" : "")}, brightest x{maxGain:0.0}{tail}";
                Status = _activeStatus;
            }
        }

        // ---------------------------------------------------------------- Extra frames: brightening map for the native side
        // Contract: native/fwshared.h FwLightGain (32 bytes) + render event 4, issued right before event 1 of the same frame
        // on the same command buffer (pairing is by order only). A frame without event 4 has no light fix.
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        struct FwLightGain
        {
            public IntPtr gain;             // ID3D11Texture2D*, R16_FLOAT, quarter size, same way up as FwFrame.color
            public uint width, height;
            public float gainMax;           // G = 1 + saturate(sample) * (gainMax - 1)
            public uint frameId;            // for logs only
            public int enable, reserved;
        }
        [DllImport("FwNative")] static extern int FwLightGainSize();
        public const int EvLightGain = 4;
        const float NativeGainMax = 64f;    // the native side clamps gainMax to 1..64
        const int GainRing = 8;
        static int _nativeState;            // 0 not asked yet, 1 available, -1 not available
        static IntPtr _gainRing, _gainPtr, _nativeGain;
        static int _gainSlot, _nativeGainFrame = -1;
        static RenderTexture _gainTex;
        static Material _matAdd;

        static bool NativeGainAvailable()
        {
            if (_nativeState != 0) return _nativeState > 0;
            _nativeState = -1;
            try
            {
                int n = FwLightGainSize(), mine = Marshal.SizeOf(typeof(FwLightGain));
                if (n == mine)
                {
                    _gainRing = Marshal.AllocHGlobal(mine * GainRing);
                    _nativeState = 1;
                }
                else Plugin.Log.LogWarning($"LightFix: FwNative.dll's light map is {n} bytes, this plugin's {mine}; Steady flashlight stays off in Extra frames");
            }
            catch (EntryPointNotFoundException) { Plugin.Log.LogInfo("LightFix: this FwNative.dll has no flashlight support for Extra frames"); }
            catch (Exception e) { Plugin.Log.LogWarning("LightFix: could not ask FwNative.dll about flashlight support: " + e.Message); }
            return _nativeState > 0;
        }

        /// <summary>Called by WarpHook.Run while it fills the command buffer of render event 1. Returns the FwLightGain to
        /// send with render event EvLightGain right BEFORE event 1 in that same buffer, or IntPtr.Zero when this frame
        /// has none (then no event is sent). The answer is given once: a frame that never reaches event 1 sends nothing,
        /// and its map is not used for a later frame.</summary>
        public static IntPtr TakeNativeGain()
        {
            IntPtr p = _nativeGainFrame == Time.frameCount ? _nativeGain : IntPtr.Zero;
            _nativeGainFrame = -1;
            return p;
        }

        static bool EnsureGain(RenderTexture color)
        {
            int w = Mathf.Max(1, color.width / 4), h = Mathf.Max(1, color.height / 4);
            if (_gainTex != null && _gainTex.IsCreated() && _gainTex.width == w && _gainTex.height == h && _gainPtr != IntPtr.Zero) return true;
            if (_gainTex != null) { _gainTex.Release(); UnityEngine.Object.Destroy(_gainTex); _gainTex = null; }
            _gainPtr = IntPtr.Zero;
            var rt = new RenderTexture(w, h, 0, RenderTextureFormat.RHalf, RenderTextureReadWrite.Linear)
            { name = "FW_LightGain", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, useMipMap = false, hideFlags = HideFlags.HideAndDontSave };
            if (!rt.Create()) { UnityEngine.Object.Destroy(rt); Plugin.Log.LogWarning("LightFix: could not create the brightening map; Steady flashlight stays off"); _broken = true; return false; }
            _gainTex = rt;
            _gainPtr = rt.GetNativeTexturePtr();
            return _gainPtr != IntPtr.Zero;
        }

        /// <summary>Called by WarpHook.Run in place of `_out` when it shows its output, only when Remove returned true this frame:
        /// `Present(lightRemoved ? LightFix.Reapply(_out) : _out, ...)`. Returns a texture of LightFix's own holding
        /// `warped * G` at the same screen place (gun-fixed); `warped` itself is never changed. Returns `warped` unchanged when
        /// Remove did not run this frame or on an error (then the pool is missing on this one frame only; off afterwards).</summary>
        public static RenderTexture Reapply(RenderTexture warped)
        {
            if (_removedFrame != Time.frameCount || warped == null) return warped;
            _removedFrame = -1;
            try
            {
                if (_lit == null || !_lit.IsCreated() || _lit.width != warped.width || _lit.height != warped.height) return warped;
                _cbReapply.Clear();
                _cbReapply.Blit(warped, _lit);
                _cbReapply.SetRenderTarget(_lit);
                _cbReapply.SetViewport(new Rect(0, 0, _lit.width, _lit.height));
                _cbReapply.SetViewProjectionMatrices(_view, _proj);
                for (int i = 1; i <= _passes; i++) _cbReapply.DrawMesh(_meshes[i], _model, _matMulAdd, 0, 0);
                _cbReapply.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(0f, 1f, 0f, 1f, -1f, 1f));
                Graphics.ExecuteCommandBuffer(_cbReapply);
                return _lit;
            }
            catch (Exception e) { Fail("Reapply", e); return warped; }
        }

        // The two modes use different targets. Keep the automatic strength measurement across
        // switches and brief gaps, including any outstanding readback of the small probe.
        static int _litUsed, _gainUsed;
        internal static void TrimTargets(bool detach)
        {
            if (_lit != null && (detach || Time.frameCount - _litUsed > 600))
            {
                _cbReapply?.Clear();
                _lit.Release(); UnityEngine.Object.Destroy(_lit); _lit = null;
            }
            if (_gainTex != null && (detach || Time.frameCount - _gainUsed > 600))
            {
                _cbRemove?.Clear();
                _gainTex.Release(); UnityEngine.Object.Destroy(_gainTex); _gainTex = null;
                _gainPtr = IntPtr.Zero; _nativeGainFrame = -1;
            }
        }

        static void ReleaseTextures()
        {
            try
            {
                if (_lit != null) { _lit.Release(); UnityEngine.Object.Destroy(_lit); }
                if (_probe != null) { _probe.Release(); UnityEngine.Object.Destroy(_probe); }
                if (_gainTex != null) { _gainTex.Release(); UnityEngine.Object.Destroy(_gainTex); }
            }
            catch { }
            _lit = null; _probe = null; _gainTex = null; _gainPtr = IntPtr.Zero; _nativeGainFrame = -1;
            ResetProbe(); _lastLight = null;
        }

        static bool EnsureLit(RenderTexture like)
        {
            if (_lit != null && _lit.IsCreated() && _lit.width == like.width && _lit.height == like.height) return true;
            if (_lit != null) { _lit.Release(); UnityEngine.Object.Destroy(_lit); _lit = null; }
            var rt = new RenderTexture(like.width, like.height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            { name = "FW_LightLit", filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
            if (!rt.Create()) { UnityEngine.Object.Destroy(rt); Plugin.Log.LogWarning("LightFix: could not create its output texture; Steady flashlight stays off"); _broken = true; return false; }
            _lit = rt;
            return true;
        }

        // ---------------------------------------------------------------- resources
        static bool EnsureResources()
        {
            if (_shaderMissing) return false;
            if (_matMul != null) return true;
            Shader sh = Shader.Find("Hidden/Internal-Colored");
            if (sh == null) { _shaderMissing = true; Status = "off: shader missing"; Plugin.Log.LogWarning("LightFix: shader Hidden/Internal-Colored not found; Steady flashlight stays off"); return false; }
            _matMul = NewMat(sh, BlendMode.DstColor, BlendMode.Zero);       // dst * src
            _matMulAdd = NewMat(sh, BlendMode.DstColor, BlendMode.One);     // dst * src + dst = dst * (1 + src)
            _matAdd = NewMat(sh, BlendMode.One, BlendMode.One);             // dst + src (the brightening map for Extra frames)
            for (int i = 0; i < _meshes.Length; i++)
            {
                _meshes[i] = new Mesh { name = "FW_LightFix" + i, hideFlags = HideFlags.HideAndDontSave };
                _meshes[i].MarkDynamic();
            }
            _cbRemove = new CommandBuffer { name = "FrameWarp LightFix remove" };
            _cbReapply = new CommandBuffer { name = "FrameWarp LightFix reapply" };
            try { _rayMask = LayersMaskController.HighPolyWithTerrainMask; } catch { _rayMask = 0; }
            if (_rayMask == 0) _rayMask = LayerMask.GetMask("HighPolyCollider", "Terrain");
            if (_rayMask == 0) _rayMask = Physics.DefaultRaycastLayers;
            return true;
        }

        static Material NewMat(Shader sh, BlendMode src, BlendMode dst)
        {
            var m = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            m.SetColor("_Color", Color.white);
            m.SetInt("_SrcBlend", (int)src);
            m.SetInt("_DstBlend", (int)dst);
            m.SetInt("_Cull", (int)CullMode.Off);
            m.SetInt("_ZWrite", 0);
            m.SetInt("_ZTest", (int)CompareFunction.Always);
            return m;
        }

        // ---------------------------------------------------------------- lights of the local player's weapon
        static void GatherLights()
        {
            int f = Time.frameCount;
            if (f - _lightsFrame >= 30 || f < _lightsFrame)
            {
                _lightsFrame = f; _lights.Clear();
                Transform player = null, hands = null, root = null;
                if (Singleton<GameWorld>.Instantiated)
                {
                    GameWorld gw = Singleton<GameWorld>.Instance;
                    Player p = gw != null ? gw.MainPlayer : null;
                    if (p != null)
                    {
                        player = ((Component)p).transform;
                        try { GameObject go = p.HandsController != null ? p.HandsController.ControllerGameObject : null; hands = go != null ? go.transform : null; } catch { }
                        try { root = p.Transform != null ? p.Transform.Original : null; } catch { }
                    }
                }
                // Only under the local player's own roots (the same ownership test as LaserMask.IsOwn), never a scene-wide search.
                _roots[0] = hands; _roots[1] = root; _roots[2] = player;
                for (int ri = 0; ri < _roots.Length; ri++)
                {
                    Transform rt = _roots[ri];
                    if (rt == null) continue;
                    bool dup = false;
                    for (int rj = 0; rj < ri; rj++) if (_roots[rj] != null && rt.IsChildOf(_roots[rj])) dup = true;   // already searched
                    if (dup) continue;
                    rt.GetComponentsInChildren(true, _combos);
                    foreach (TacticalComboVisualController c in _combos)
                    {
                        if (c == null) continue;
                        c.GetComponentsInChildren(true, _tmpLights);
                        foreach (Light l in _tmpLights) if (l != null && !_lights.Contains(l)) _lights.Add(l);
                    }
                }
                _combos.Clear(); // keep the roots for rejecting colliders on this player
            }
            _active.Clear();
            for (int i = 0; i < _lights.Count && _active.Count < MaxLights; i++)
            {
                Light l = _lights[i];
                if (l == null || !l.isActiveAndEnabled || l.type != LightType.Spot) continue;
                if (l.intensity < 0.001f || l.range < 0.05f || l.spotAngle < 0.5f || l.spotAngle > 170f) continue;
                _active.Add(l);
            }
        }

        // ---------------------------------------------------------------- cookie
        static Cookie GetCookie(Texture tex)
        {
            if (tex == null || tex.dimension != TextureDimension.Tex2D)
            {
                if (_defaultCookie == null)
                {
                    // Unity's built-in soft spot cookie is not reachable from script: a smooth disc of the same kind.
                    var a = new float[CookieRes * CookieRes];
                    for (int y = 0; y < CookieRes; y++)
                        for (int x = 0; x < CookieRes; x++)
                        {
                            float sx = (x + 0.5f) / CookieRes * 2f - 1f, sy = (y + 0.5f) / CookieRes * 2f - 1f;
                            float r = Mathf.Sqrt(sx * sx + sy * sy);
                            float c = Mathf.Clamp01((1f - r) / 0.45f);
                            a[y * CookieRes + x] = c * c * (3f - 2f * c);
                        }
                    _defaultCookie = new Cookie { A = a };
                }
                return _defaultCookie;
            }
            if (_cookies.TryGetValue(tex, out Cookie ck)) return ck;
            // Once per cookie texture: a small copy read back with a wait (a short stall once, not every frame).
            RenderTexture prev = RenderTexture.active;
            RenderTexture tmp = RenderTexture.GetTemporary(CookieRes, CookieRes, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            var t2 = new Texture2D(CookieRes, CookieRes, TextureFormat.RGBAHalf, false, true);
            float[] arr = new float[CookieRes * CookieRes];
            try
            {
                Graphics.Blit(tex, tmp);
                RenderTexture.active = tmp;
                t2.ReadPixels(new Rect(0, 0, CookieRes, CookieRes), 0, 0, false);
                Color[] px = t2.GetPixels();
                double sa = 0, srgb = 0;
                for (int i = 0; i < arr.Length && i < px.Length; i++) { arr[i] = Mathf.Clamp01(px[i].a); sa += arr[i]; srgb += px[i].maxColorComponent; }
                // Unity's spot lights use the cookie's alpha. A picture without alpha reads as all 1: then use its brightness.
                if (sa / arr.Length > 0.98 && srgb / arr.Length < 0.9)
                    for (int i = 0; i < arr.Length && i < px.Length; i++) arr[i] = Mathf.Clamp01(px[i].maxColorComponent);
                Plugin.Log.LogInfo($"LightFix: light cookie '{tex.name}' {tex.width}x{tex.height}: mean alpha {sa / arr.Length:0.00}, mean colour {srgb / arr.Length:0.00}");
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(tmp);
                UnityEngine.Object.Destroy(t2);
            }
            ck = new Cookie { A = arr };
            _cookies[tex] = ck;
            return ck;
        }

        // Keep the cookie in a fixed grid, independent of k. The outer border stays neutral.
        static float[] CookieGrid(Cookie cookie, int side)
        {
            float[] grid = side == MapSide ? cookie.Map : cookie.Single;
            if (grid != null) return grid;
            grid = new float[side * side];
            float step = 2f * Extent / (side - 1);
            for (int y = 1; y < side - 1; y++)
                for (int x = 1; x < side - 1; x++)
                    grid[y * side + x] = Sample(cookie.A, x * step - Extent, y * step - Extent);
            if (side == MapSide) cookie.Map = grid; else cookie.Single = grid;
            return grid;
        }

        // Cookie value at cone coordinates (sx, sy), -1..1 across the cookie; 0 outside.
        static float Sample(float[] a, float sx, float sy)
        {
            if (sx <= -1f || sx >= 1f || sy <= -1f || sy >= 1f) return 0f;
            float fx = (sx * 0.5f + 0.5f) * CookieRes - 0.5f, fy = (sy * 0.5f + 0.5f) * CookieRes - 0.5f;
            int x0 = Mathf.Clamp((int)Mathf.Floor(fx), 0, CookieRes - 1), y0 = Mathf.Clamp((int)Mathf.Floor(fy), 0, CookieRes - 1);
            int x1 = Mathf.Min(x0 + 1, CookieRes - 1), y1 = Mathf.Min(y0 + 1, CookieRes - 1);
            float tx = Mathf.Clamp01(fx - x0), ty = Mathf.Clamp01(fy - y0);
            float a0 = Mathf.Lerp(a[y0 * CookieRes + x0], a[y0 * CookieRes + x1], tx);
            float a1 = Mathf.Lerp(a[y1 * CookieRes + x0], a[y1 * CookieRes + x1], tx);
            return Mathf.Lerp(a0, a1, ty);
        }

        // Unity built-in light falloff: 1 / (1 + 25 (d/r)^2), faded to 0 over the last part of the range.
        static float Atten(float d, float range)
        {
            float q = d / range; q *= q;
            if (q >= 1f) return 0f;
            return Mathf.Clamp01((1f - q) / 0.2f) / (1f + 25f * q);
        }

        static bool OwnHit(RaycastHit hit)
        {
            Collider col = hit.collider;
            if (col == null) return false;
            // Flat surfaces often return the same collider for the whole grid. Reset each Remove.
            if (ReferenceEquals(col, _lastCollider)) return _lastOwned;
            _lastCollider = col;
            Transform t = col.transform;
            for (int i = 0; i < _roots.Length; i++)
                if (_roots[i] != null && t.IsChildOf(_roots[i])) return _lastOwned = true;
            return _lastOwned = false;
        }

        static bool WorldHit(Vector3 origin, Vector3 dir, float range, out RaycastHit hit, out bool blocked)
        {
            blocked = false;
            if (_cost) _casts++;
            if (!Physics.Raycast(origin, dir, out hit, range, _rayMask, QueryTriggerInteraction.Ignore)) return false;
            if (_cost) _nearest = Mathf.Min(_nearest, hit.distance);
            if (!OwnHit(hit)) return true;

            // Look through the player without moving the origin through a close wall. NonAlloc is unordered.
            if (_cost) { _self++; _casts++; }
            blocked = true;
            int n = Physics.RaycastNonAlloc(origin, dir, _otherHits, range, _rayMask, QueryTriggerInteraction.Ignore);
            if (n == _otherHits.Length) return false; // truncated, nearest world hit unknown
            float best = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                RaycastHit h = _otherHits[i];
                if (h.distance >= best || OwnHit(h)) continue;
                best = h.distance; hit = h;
            }
            return best < float.MaxValue;
        }

        // Positive axial depth is a hit, zero is an ordinary miss, negative is an unresolved self hit.
        // Use only the original grid for repairs. A close cluster (even a wall a few cm away) is real.
        static void RepairNearHits()
        {
            for (int r = 0; r < RayCount; r++)
            {
                float z = _depth[r];
                _fixedDepth[r] = z; _fixedFalloff[r] = _falloff[r];
                if (z >= 0.25f) continue;
                int row = r / RayN, col = r % RayN;
                if (z == 0f && (row == 0 || col == 0 || row == RayN - 1 || col == RayN - 1)) continue;
                int count = 0, close = 0;
                float nearest = float.MaxValue, farthest = 0f, inverse = 0f, sum = 0f;
                for (int y = Math.Max(0, row - 1); y <= Math.Min(RayN - 1, row + 1); y++)
                    for (int x = Math.Max(0, col - 1); x <= Math.Min(RayN - 1, col + 1); x++)
                    {
                        int j = y * RayN + x;
                        float d = _depth[j];
                        if (j == r || d <= 0f) continue;
                        if (z > 0f && d <= 3f * z) { close++; continue; }
                        nearest = Mathf.Min(nearest, d); farthest = Mathf.Max(farthest, d);
                        inverse += 1f / d; sum += _falloff[j]; count++;
                    }
                // A pair of bad samples can otherwise validate each other. Only replace a pair when
                // five or more farther hits agree. Keep coherent close surfaces at any distance.
                if (z > 0f && (count == 0 || close >= 2 || (close == 1 && (count < 5 || farthest > nearest * 1.8f)))) continue;
                // A missing interior sample can also be a pinhole in a collider. Never extrapolate a
                // miss at a silhouette or across a step. Require support on every side.
                if (z == 0f && (count != 8 || farthest > nearest * 1.3f)) continue;
                if (_cost && z > 0f) _near++;
                _fixedDepth[r] = _fixedFalloff[r] = 0f;
                if (count < 3 || farthest > nearest * 1.8f) continue;
                _fixedDepth[r] = count / inverse; _fixedFalloff[r] = sum / count;
                if (_cost)
                {
                    _filled++;
                    if (r == RayCount / 2) _centreRepairs++;
                }
            }
        }

        static ulong ValidPatches()
        {
            ulong bits = 0;
            for (int y = 0; y < RayN - 1; y++)
                for (int x = 0; x < RayN - 1; x++)
                {
                    int i = y * RayN + x;
                    float a = _fixedDepth[i], b = _fixedDepth[i + 1], c = _fixedDepth[i + RayN], d = _fixedDepth[i + RayN + 1];
                    float lo = Mathf.Min(Mathf.Min(a, b), Mathf.Min(c, d));
                    float hi = Mathf.Max(Mathf.Max(a, b), Mathf.Max(c, d));
                    if (lo > 0f && hi <= 1.8f * lo) bits |= 1UL << (y * PatchN + x);
                    else if (_cost) _cuts++;
                }
            return bits;
        }

        static bool SameSurface()
        {
            for (int i = 0; i < RayCount; i++)
                if (Mathf.Abs(_fixedDepth[i] - _lastDepth[i]) > 0.002f * _lastDepth[i] ||
                    Mathf.Abs(_fixedFalloff[i] - _lastFalloff[i]) > 0.003f * _lastFalloff[i]) return false;
            return true;
        }

        static float BuildLight(int li, float k, float gmax, Matrix4x4 vp, bool sample)
        {
            Light l = _active[li];
            Transform lt = l.transform;
            Vector3 origin = lt.position; Quaternion rotation = lt.rotation;
            float range = l.range, tan = Mathf.Tan(l.spotAngle * 0.5f * Mathf.Deg2Rad);
            Color lc = l.color;
            float scale = l.intensity * Mathf.Max(lc.r, Mathf.Max(lc.g, lc.b));
            Cookie cookie = GetCookie(l.cookie);
            float[] grid = CookieGrid(cookie, _side);
            int stride = (_side - 1) / (MapSide - 1);
            float step = 2f * Extent / (_side - 1);
            bool single = _active.Count == 1;
            if (single) _model = Matrix4x4.TRS(origin, rotation, Vector3.one);

            for (int y = 0; y < RayN; y++)
                for (int x = 0; x < RayN; x++)
                {
                    int r = y * RayN + x;
                    float sx = RaySteps[x] * stride * step - Extent, sy = RaySteps[y] * stride * step - Extent;
                    Vector3 local = new Vector3(sx * tan, sy * tan, 1f).normalized;
                    Vector3 dir = rotation * local;
                    bool found = WorldHit(origin, dir, range, out RaycastHit hit, out bool blocked);
                    if (!found || !(hit.distance > 0.001f))
                    {
                        if (_cost && found) _near++;
                        _depth[r] = blocked || found ? -1f : 0f;
                        _falloff[r] = 0f;
                        continue;
                    }
                    _depth[r] = hit.distance * local.z;
                    _falloff[r] = Atten(hit.distance, range) * Mathf.Max(0f, Vector3.Dot(hit.normal, -dir));
                }
            RepairNearHits();
            ulong patches = ValidPatches();
            if (patches == 0) return 1f;

            if (sample)
            {
                for (int y = 0; y < RayN; y++)
                    for (int x = 0; x < RayN; x++)
                    {
                        int r = y * RayN + x;
                        if (_depth[r] <= 0f || _fixedDepth[r] != _depth[r]) continue; // no synthetic probe points
                        int u = RaySteps[x] * stride, v = RaySteps[y] * stride;
                        Vector3 ray = new Vector3((u * step - Extent) * tan, (v * step - Extent) * tan, 1f);
                        Vector3 p = origin + rotation * (ray * _depth[r]);
                        Vector4 c = vp * new Vector4(p.x, p.y, p.z, 1f);
                        if (c.w <= 1e-4f) continue;
                        Vector2 uv = new Vector2(c.x / c.w * 0.5f + 0.5f, c.y / c.w * 0.5f + 0.5f);
                        if (uv.x <= 0.01f || uv.x >= 0.99f || uv.y <= 0.01f || uv.y >= 0.99f) continue;
                        float cv = grid[v * _side + u];
                        _samples.Add(new ProbeSample { Uv = uv, I = cv * _falloff[r] * scale, Cookie = cv, D = ray.magnitude * _depth[r] });
                    }
            }
            float power = k * scale;
            if (!(power > 0f) || float.IsInfinity(power)) return 1f;
            _patches[li] = patches;
            if (single && ReferenceEquals(l, _lastLight) && cookie == _lastCookie && tan == _lastTan &&
                _lastLimit == gmax && _lastVertices == _vertices && SamePatches() &&
                Mathf.Abs(power - _lastPower) <= _lastPower * 0.003f && SameSurface())
            {
                _reuse = true;
                if (_cost) _cached++;
                return _lastPeak;
            }

            int first = li * _side * _side;
            float peak = FillGrid(first, grid, patches, stride, tan, power, gmax, single, origin, rotation);
            if (single)
            {
                Array.Copy(_fixedDepth, _lastDepth, RayCount);
                Array.Copy(_fixedFalloff, _lastFalloff, RayCount);
                _lastCookie = cookie; _lastTan = tan; _lastPower = power; _lastLimit = gmax; _lastPeak = peak;
            }
            return peak;
        }

        // Each valid patch is planar in inverse depth for a flat receiver. No triangle can connect a miss or
        // a rejected patch to the next surface. Leave invalid vertices neutral for the neighbour limiter.
        static float FillGrid(int first, float[] cookie, ulong patches, int stride, float tan, float power,
                              float limit, bool local, Vector3 origin, Quaternion rotation)
        {
            int side = _side, end = first + side * side;
            float step = tan * (2f * Extent / (side - 1)), edge = tan * Extent;
            float peak = 0f;
            for (int py = 0; py < PatchN; py++)
                for (int px = 0; px < PatchN; px++)
                {
                    ulong bit = 1UL << (py * PatchN + px);
                    if ((patches & bit) == 0) continue;
                    int r = py * RayN + px;
                    int x0 = RaySteps[px] * stride, x1 = RaySteps[px + 1] * stride;
                    int y0 = RaySteps[py] * stride, y1 = RaySteps[py + 1] * stride;
                    float dx = 1f / (x1 - x0), dy = 1f / (y1 - y0);
                    float za = 1f / _fixedDepth[r], zb = 1f / _fixedDepth[r + 1];
                    float zc = 1f / _fixedDepth[r + RayN], zd = 1f / _fixedDepth[r + RayN + 1];
                    float ga = _fixedFalloff[r], gb = _fixedFalloff[r + 1];
                    float gc = _fixedFalloff[r + RayN], gd = _fixedFalloff[r + RayN + 1];
                    for (int y = y0; y <= y1; y++)
                    {
                        float v = (y - y0) * dy;
                        float z = za + (zc - za) * v, dz = (zb + (zd - zb) * v - z) * dx;
                        float g = ga + (gc - ga) * v, dg = (gb + (gd - gb) * v - g) * dx;
                        float sy = y * step - edge;
                        for (int x = x0; x <= x1; x++)
                        {
                            int j = y * side + x;
                            float d = 1f / (z + dz * (x - x0));
                            Vector3 p = new Vector3((x * step - edge) * d, sy * d, d);
                            _pos[first + j] = local ? p : origin + rotation * p;
                            float e = cookie[j] * Mathf.Max(0f, g + dg * (x - x0)) * power;
                            _gain[first + j] = e;
                            if (e > peak) peak = e;
                        }
                    }
                }
            // Set every boundary against a cut to neutral, including corners shared only diagonally.
            if (patches != ulong.MaxValue)
                for (int y = 0; y < PatchN; y++)
                    for (int x = 0; x < PatchN; x++)
                        if ((patches & (1UL << (y * PatchN + x))) == 0)
                            for (int row = RaySteps[y] * stride; row <= RaySteps[y + 1] * stride; row++)
                                Array.Clear(_gain, first + row * side + RaySteps[x] * stride, (RaySteps[x + 1] - RaySteps[x]) * stride + 1);

            // Toward a cut the brightening fades out over about one patch (smooth step), so the border between the part
            // held with the gun and the part that slides with the world is a soft ramp and not a hard edge (13 Dec raid:
            // slabs with straight edges). Distance to the nearest cut vertex by two sweeps.
            if (patches != ulong.MaxValue)
            {
                int n = side * side;
                for (int i = 0; i < n; i++) _ramp[i] = 1f;
                for (int y = 0; y < PatchN; y++)
                    for (int x = 0; x < PatchN; x++)
                        if ((patches & (1UL << (y * PatchN + x))) == 0)
                            for (int row = RaySteps[y] * stride; row <= RaySteps[y + 1] * stride; row++)
                                Array.Clear(_ramp, row * side + RaySteps[x] * stride, (RaySteps[x + 1] - RaySteps[x]) * stride + 1);
                float inc = 1f / (4 * stride);
                for (int i = 0; i < n; i++)
                {
                    float r = _ramp[i];
                    if (i % side != 0) r = Math.Min(r, _ramp[i - 1] + inc);
                    if (i >= side) r = Math.Min(r, _ramp[i - side] + inc);
                    _ramp[i] = r;
                }
                for (int i = n - 1; i >= 0; i--)
                {
                    float r = _ramp[i];
                    if (i % side != side - 1) r = Math.Min(r, _ramp[i + 1] + inc);
                    if (i + side < n) r = Math.Min(r, _ramp[i + side] + inc);
                    _ramp[i] = r;
                    _gain[first + i] *= r * r * (3f - 2f * r);
                }
            }

            // When capped, compress the shoulder continuously instead of clipping the pool to a flat plate.
            // e / (1 + a e) has unit slope at zero and maps peak to limit - 1.
            float a = peak > limit - 1f ? 1f / (limit - 1f) - 1f / peak : 0f;
            float slope = side == MapSide ? 1.35f : 1.1275f;
            for (int i = first; i < end; i++)
            {
                float e = _gain[i];
                float g = 1f + e / (1f + a * e);
                // Both ends of each row are neutral, so wrapping there cannot affect the result.
                if (i > first) g = Math.Min(g, _gain[i - 1] * slope);
                if (i >= first + side) g = Math.Min(g, _gain[i - side] * slope);
                _gain[i] = g;
            }
            float max = 1f;
            for (int i = end - 1; i >= first; i--)
            {
                float g = _gain[i];
                if (i + 1 < end) g = Math.Min(g, _gain[i + 1] * slope);
                if (i + side < end) g = Math.Min(g, _gain[i + side] * slope);
                _gain[i] = g;
                if (g > max) max = g;
            }
            return max;
        }

        static void BuildIndices()
        {
            int stride = (_side - 1) / (MapSide - 1);
            _indices = 0;
            for (int li = 0; li < _active.Count; li++)
                for (int y = 0; y < PatchN; y++)
                    for (int x = 0; x < PatchN; x++)
                    {
                        if ((_patches[li] & (1UL << (y * PatchN + x))) == 0) continue;
                        for (int v = RaySteps[y] * stride; v < RaySteps[y + 1] * stride; v++)
                            for (int u = RaySteps[x] * stride; u < RaySteps[x + 1] * stride; u++)
                            {
                                int i = (li * _side + v) * _side + u;
                                _idx[_indices++] = (ushort)i;
                                _idx[_indices++] = (ushort)(i + 1);
                                _idx[_indices++] = (ushort)(i + _side + 1);
                                _idx[_indices++] = (ushort)i;
                                _idx[_indices++] = (ushort)(i + _side + 1);
                                _idx[_indices++] = (ushort)(i + _side);
                            }
                    }
            Array.Copy(_patches, _lastPatches, MaxLights); _lastVertices = _vertices;
            _topologyVersion++;
        }

        // Native: normalized excess. Single: reciprocal, followed by multiplicative passes of at most 2x.
        static void UploadMeshes(float gmax, bool native)
        {
            if (!SamePatches() || _lastVertices != _vertices) BuildIndices();
            const MeshUpdateFlags flags = MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontNotifyMeshUsers;
            for (int p = 0; p <= _passes; p++)
            {
                if (_vtx[p] == null || _vtx[p].Length < _vertices) _vtx[p] = new Vtx[_vertices];
                Vtx[] v = _vtx[p];
                float factor = native ? 1f / (gmax - 1f) : p == 0 ? 1f : 1f / (1 << (p - 1));
                for (int i = 0; i < _vertices; i++)
                {
                    float g = Mathf.Max(1f, _gain[i]); // unused slots for a completely cut light can be zero
                    float c = native ? (g - 1f) * factor : p == 0 ? 1f / g : Mathf.Clamp01(g * factor - 1f);
                    v[i].P = _pos[i]; v[i].C = new Vector4(c, c, c, p == 0 ? 1f : 0f);
                }
                Mesh m = _meshes[p];
                if (_meshVersion[p] != _topologyVersion)
                {
                    m.Clear(false);
                    m.SetVertexBufferParams(_vertices, _layout);
                    m.SetIndexBufferParams(_indices, IndexFormat.UInt16);
                    m.SetIndexBufferData(_idx, 0, 0, _indices, flags);
                    m.subMeshCount = 1;
                    m.SetSubMesh(0, new SubMeshDescriptor(0, _indices, MeshTopology.Triangles), flags);
                    m.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);
                    _meshVersion[p] = _topologyVersion;
                }
                m.SetVertexBufferData(v, 0, 0, _vertices, 0, flags);
            }
        }

        static void LogCost(long start, float limit)
        {
            _ticks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
            _frames++;
            if (Time.unscaledTime - _lastLog < 10f) return;
            _lastLog = Time.unscaledTime;
            double ms = _ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _frames;
            float nearest = _nearest == float.MaxValue ? -1f : _nearest;
            Plugin.Log.LogInfo($"LightFix: {_frames} frames, build + probe submission {ms:0.000} ms avg, {_cached} reused, " +
                $"{_casts} casts, nearest raw {nearest:0.000} m, {_self} self, {_near} isolated near, {_filled} repaired " +
                $"({_centreRepairs} centre), {_cuts} cut patches, limit x{limit:0.##}, measured k {_k:0.0} " +
                $"(last {_kObs:0.0}, ratio {_ratio:0.00}, inverted {_ratioOtherRows:0.00}, {_kIn} in / {_kOut} out)");
            _ticks = _frames = _cached = _casts = _self = _near = _filled = _centreRepairs = _cuts = 0;
            _nearest = float.MaxValue;
        }

        // ---------------------------------------------------------------- strength from the picture
        static readonly float[] _ramp = new float[SingleSide * SingleSide];
        // The last five strength readings; their median goes to the smoother (one reading rests on 2 or 3 points and
        // jumped between 13 and 23 in the 13 Dec raid).
        static readonly float[] _kHist = new float[5], _kSort = new float[5]; static int _kHistN, _kHistAt;
        static void ResetProbe()
        {
            _kHistN = _kHistAt = 0;
            _probeSeq++; _probePending = false; _onReadback = null;
            _kValid = false; _k = 0f; _probeAskFrame = -1000;
            _kObs = _ratio = _ratioOtherRows = 0f; _kIn = _kOut = 0;
        }

        static bool ProbeDue()
        {
            int age = Time.frameCount - _probeAskFrame;
            if (_probePending && (age > 240 || age < 0))
            {
                _probePending = false; _probeSeq++; _onReadback = null;
            }
            return !_probePending && (age < 0 || age >= 4);
        }

        static Action<AsyncGPUReadbackRequest> ProbeCallback(int seq) => r => OnProbe(r, seq);

        static void AskProbe(RenderTexture color)
        {
            if (_samples.Count < 4) return;
            if (!SystemInfo.supportsAsyncGPUReadback) { if (!_kValid) { _k = 8f; _kValid = true; Plugin.Log.LogWarning("LightFix: no async read-back on this system; using a fixed strength of 8"); } return; }
            if (_probe == null || !_probe.IsCreated())
            {
                _probe = new RenderTexture(512, 288, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                { name = "FW_LightProbe", useMipMap = true, autoGenerateMips = false, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave };
                if (!_probe.Create()) { _probe = null; return; }
            }
            Graphics.Blit(color, _probe);
            _probe.GenerateMips();      // explicit, so mip 2 is this frame's picture before the read-back is queued
            _pendingSamples.Clear(); _pendingSamples.AddRange(_samples);
            _probePending = true; _probeAskFrame = Time.frameCount;
            if (_onReadback == null) _onReadback = ProbeCallback(_probeSeq);
            AsyncGPUReadback.Request(_probe, 2, TextureFormat.RGBAHalf, _onReadback);
        }

        static void OnProbe(AsyncGPUReadbackRequest r, int seq)
        {
            if (seq != _probeSeq) return;     // a late answer to a request that timed out: its samples are gone
            _probePending = false;
            if (_broken) return;
            try
            {
                if (r.hasError || r.width <= 0 || r.height <= 0) return;
                var data = r.GetData<ushort>();
                int W = r.width, H = r.height;
                if (data.Length < W * H * 4) return;
                float maxI = 0f;
                foreach (ProbeSample s in _pendingSamples) maxI = Mathf.Max(maxI, s.I);
                if (maxI <= 0f) return;
                _lin.Clear(); _lout.Clear(); _iin.Clear(); _din.Clear();
                foreach (ProbeSample s in _pendingSamples)
                    if (s.I >= 0.5f * maxI) { _lin.Add(Lum(data, W, H, s.Uv)); _iin.Add(s.I); _din.Add(s.D); }
                if (_lin.Count < 2) return;
                float dMed = Median(_din);
                foreach (ProbeSample s in _pendingSamples)
                    if (s.Cookie <= 0.01f && s.D > 0.5f * dMed && s.D < 2f * dMed) _lout.Add(Lum(data, W, H, s.Uv));
                if (_lout.Count < 3) return;
                float lin = Median(_lin), lout = Mathf.Max(Median(_lout), 1e-4f), iin = Mathf.Max(Median(_iin), 1e-6f);
                int outCount = _lout.Count;
                // Diagnostic only: the same with the rows read the other way up (row order of the read-back is unverified).
                _lin.Clear(); _lout.Clear();
                foreach (ProbeSample s in _pendingSamples)
                {
                    Vector2 f = new Vector2(s.Uv.x, 1f - s.Uv.y);
                    if (s.I >= 0.5f * maxI) _lin.Add(Lum(data, W, H, f));
                    else if (s.Cookie <= 0.01f && s.D > 0.5f * dMed && s.D < 2f * dMed) _lout.Add(Lum(data, W, H, f));
                }
                _ratioOtherRows = _lout.Count > 0 ? Median(_lin) / Mathf.Max(Median(_lout), 1e-4f) : 0f;
                float ratio = lin / lout;
                // Gamma colour space: a picture ratio R is a light ratio R.
                float kObs = (Mathf.Max(ratio, 1f) - 1f) / iin;
                if (float.IsNaN(kObs) || float.IsInfinity(kObs)) return;     // never let a bad value latch into k
                _ratio = ratio; _kIn = _iin.Count; _kOut = outCount;
                _kObs = Mathf.Clamp(kObs, 0f, 1e6f);
                // Bound a single bad reading (dark pixels, moving scenery). The small floor lets a
                // previously unlit estimate recover, in units of excess gain at the sampled intensity.
                _kHist[_kHistAt] = _kObs; _kHistAt = (_kHistAt + 1) % _kHist.Length; if (_kHistN < _kHist.Length) _kHistN++;
                Array.Copy(_kHist, _kSort, _kHistN); Array.Sort(_kSort, 0, _kHistN);
                float kMed = _kSort[_kHistN / 2];
                float delta = Mathf.Max(_k, 1f / iin) * 0.2f;
                _k = _kValid ? _k + Mathf.Clamp((kMed - _k) * 0.3f, -delta, delta) : kMed;
                if (float.IsNaN(_k) || float.IsInfinity(_k)) { _k = 0f; _kValid = false; return; }
                _kValid = true;
            }
            catch (Exception e) { Fail("the strength measurement", e); }
        }

        static float Lum(Unity.Collections.NativeArray<ushort> d, int W, int H, Vector2 uv)
        {
            int x = Mathf.Clamp((int)(uv.x * W), 0, W - 1), y = Mathf.Clamp((int)(uv.y * H), 0, H - 1);
            int o = (y * W + x) * 4;
            return 0.2126f * Mathf.HalfToFloat(d[o]) + 0.7152f * Mathf.HalfToFloat(d[o + 1]) + 0.0722f * Mathf.HalfToFloat(d[o + 2]);
        }

        static float Median(List<float> l)
        {
            l.Sort();
            int n = l.Count;
            return n == 0 ? 0f : (n % 2 == 1 ? l[n / 2] : 0.5f * (l[n / 2 - 1] + l[n / 2]));
        }
    }
}

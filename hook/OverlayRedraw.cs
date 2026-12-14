// OverlayRedraw (0.6.6): screen-fixed image effects are drawn AFTER the warp instead of before it.
//
// Why: on the FPS camera EFT draws its screen effects as image effects that ping-pong through SSAAPropagator's textures,
// all BEFORE SSAAImpl.OnRenderImage, where WarpHook captures the picture. So the warp moves them with the world: the
// low-health veins (CC_Blend, EffectsController.cc_Blend_0), the tunnel-vision / exhaustion edges (CC_FastVignette), the
// flash-burn spots (EyeBurn) and the night-vision / thermal goggle rim (BSG.CameraEffects.TextureMask) slide while turning
// and snap back on every game frame. 0.6.5 only paused (WarpPause, OverlayGate in MoveTracker.cs).
//
// What this does, per effect group (own setting each, section "Advanced: Screen effects"):
//  1. A Harmony prefix on the effect's OnRenderImage skips the game's draw for this frame (so the captured picture has no
//     effect in it) and records the effect, in chain order. Only on the hooked FPS camera, only with a propagator, only
//     while Frame Warp is on and WarpHook is healthy.
//  2. WarpHook.BeforeFinalBlit calls AfterFinalImage on EVERY exit (warped, paused, gated, failed, exception): the game's
//     own OnRenderImage runs again for each recorded effect, on whatever SSAAImpl is about to show. Same shader, same
//     material, same values as the game: on the game's frame the effect looks exactly as before, only unmoved.
//  3. Extra frames (presenter): every effect handled here is per-channel affine in the picture (shaders read from the lab
//     copy's bundle, see below), out = a(x,y) * in + b(x,y). The recorded effects are run once on a black and once on a
//     white picture with their own materials; K (black result) and W (white result) go to FwNative after render event 1
//     through its own render-event callback (FwOverlayGetRenderEventFunc). The presenter then draws out = K + (W - K) * in
//     onto every re-aimed extra frame, before the HUD.
//
// Shaders (Hidden/*, disassembled from StreamingAssets\Windows\shaders of the lab copy; t1 = _MainTex = the picture):
//  - Hidden/CC_Blend: pass p = CC_Blend.mode; out = lerp(in, blend(in, overlay), _Amount). Affine AND inside 0..1 (the
//    propagator is ARGB32 and clamps) only for: 1 multiply, 7 screen, 14 hard light (branch on the overlay, not the
//    picture), 21 exclusion. Every other mode (min/max, overlay, soft light, dodge/burn, difference, subtract, divide, the
//    luma-compare ones) is left to the game: drawn as before, logged once.
//  - Hidden/CC_FastVignette pass 0: out = in * f(uv) * const. Pass 1 (desaturate) mixes the channels: left to the game.
//  - Hidden/EyeBurnScreenEffect: out = 1 - (1 - in)(1 - burn).
//  - Hidden/MaskTexture (TextureMask): out = lerp(in, mask * _Color, mask.a * _Color.a). The _STRETCH variant is not in the
//    bundle: Stretch = true is left to the game.
//  A material whose shader is not the one named above (another mod) is left to the game.
// NOT handled (reported): night-vision grain and tint (SSAAPropagator.FillCommandBuffer, before every image effect; the
// grain is sqrt(L^2 + noise) of the scene, not separable from it), thermal colour. They stay inside the warped picture.
//
// Order side effect: the deferred effects are drawn after CC_Wiggle and MotionBlur (which come after them in the chain), so
// the veins no longer wobble or blur. Low health also starts those two, which still pause the movement warp (OverlayGate).
//
// Safety: every step is guarded. A failure turns the feature off for the session with one log line, and every frame that
// already held an effect back still gets it drawn (or, for extra frames, the presenter is told to make none from it).
// While Extra frames is on and FwNative cannot take the overlay, nothing is held back (the old behaviour), since the
// effects would otherwise blink at the game's frame rate. Review fixes (0.6.6): an effect is held back only when its own
// _ssaaPropagator field is WarpHook's propagator and that propagator has its picture pair (else skipping it would leave
// Unity's destination unwritten and the redraw would blit null to null); never after this camera's final image of the
// frame was handed over (an effect after SSAAImpl, or a second render in one frame); the list is consumed by the redraw,
// so nothing is drawn twice. A null material or a rim material with _STRETCH on counts as refused (the 0.6.5 pause stays).
// Veins blend mode, read from resources.assets of the lab copy: EffectsPrefab holds two CC_Blend, in component order
// mode 0 (darken, becomes cc_Blend_1, never enabled by EffectsController) and mode 1 (multiply, becomes cc_Blend_0 = the
// veins). So the veins are handled (multiply); the darken one is refused if anything ever enables it.
//
// NOT RUN IN GAME. Compiles against the lab DLLs; the native side passes presenter-test phase 14.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace FrameWarpSpt
{
    public static class OverlayRedraw
    {
        public const int Veins = 0, TunnelVision = 1, FlashBurn = 2, NightVisionRim = 3, GroupCount = 4;
        const string Section = "Advanced: Screen effects";
        static readonly string[] GroupNames = { "low-health veins", "tunnel vision edges", "flash burn spots", "night vision rim" };
        static readonly string[] ShaderNames = { "Hidden/CC_Blend", "Hidden/CC_FastVignette", "Hidden/EyeBurnScreenEffect", "Hidden/MaskTexture" };
        static readonly ConfigEntry<bool>[] _on = new ConfigEntry<bool>[GroupCount];

        // --- what the main session reads (the 0.6.5 pauses must not trigger for a group that is redrawn) ---
        /// <summary>The low-health veins are drawn after the warp (this frame or the last one). OverlayGate index 0 can skip them.</summary>
        public static bool VeinsRedrawn => Active(Veins);
        /// <summary>The tunnel-vision edges are drawn after the warp (no 0.6.5 pause exists for them).</summary>
        public static bool TunnelVisionRedrawn => Active(TunnelVision);
        /// <summary>The flash-burn spots are drawn after the warp: WarpPause's flash-burn pause is not needed.</summary>
        public static bool FlashBurnRedrawn => Active(FlashBurn);
        /// <summary>The night-vision / thermal rim is drawn after the warp. The grain still slides; see the setting.</summary>
        public static bool NightVisionRimRedrawn => Active(NightVisionRim);
        /// <summary>0.7.0: the rim really was held back for the redraw in this or the last frame (and still can be). WarpPause
        /// uses this, not NightVisionRimRedrawn: a rim that is refused or not drawn at all (thermal without one) must keep the
        /// night vision / thermal pause. Called before this frame's effects run, hence "or the last frame".</summary>
        public static bool NightVisionRimHeldBack => _deferredFrame[NightVisionRim] >= Time.frameCount - 1 && Active(NightVisionRim);
        /// <summary>0.7.0: the rim was held back in THIS frame (valid from the effect chain on, e.g. in WarpHook.Run): the
        /// picture being warped has no rim in it and the rim is drawn after the warp. WeaponMask then skips Goggles edge.</summary>
        public static bool NightVisionRimHeldThisFrame => _deferredFrame[NightVisionRim] == Time.frameCount;

        // --- state ---
        struct Item { public Behaviour Fx; public int Group; public Material Mat; public int Pass; }
        static readonly List<Item> _list = new List<Item>(4);
        static int _listFrame = -1, _replayedFrame = -1, _finalFrame = -1;
        // Each effect's own propagator field: an effect that does not draw through WarpHook's propagator is in Unity's own
        // source -> destination chain, where skipping it would leave the destination unwritten. Such an effect is never held back.
        static AccessTools.FieldRef<CC_Base, SSAAPropagator> _blendProp;
        static AccessTools.FieldRef<EyeBurn, SSAAPropagator> _burnProp;
        static AccessTools.FieldRef<BSG.CameraEffects.TextureMask, SSAAPropagator> _maskProp;
        static readonly int[] _deferredFrame = { -10, -10, -10, -10 }, _refusedFrame = { -10, -10, -10, -10 };
        static readonly bool[] _groupBroken = new bool[GroupCount], _groupLogged = new bool[GroupCount];
        static readonly Shader[] _okShader = new Shader[GroupCount], _badShader = new Shader[GroupCount];
        static readonly HashSet<int> _badModesLogged = new HashSet<int>();
        static bool _installed, _broken, _replaying, _desatLogged, _stretchLogged, _noNativeLogged, _overlayBroken;

        // --- extra frames: probe textures (black / white through the effects) and the native hand-over ---
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        struct FwOverlayNative { public IntPtr k, w; public int flipV, size; }   // native\fwshared.h FwOverlay, 24 bytes
        [DllImport("FwNative")] static extern IntPtr FwOverlayGetRenderEventFunc();
        [DllImport("FwNative")] static extern int FwOverlaySize();
        static int _nativeState;            // 0 not asked, 1 available, -1 not available
        static IntPtr _ovFunc, _ovRing;
        const int Ring = 8;
        static int _ovSlot;
        static CommandBuffer _ovCb;
        static readonly RenderTexture[] _probes = new RenderTexture[3];
        static readonly IntPtr[] _probePtr = new IntPtr[3];
        static int _probeUsedFrame = -1, _scratchUsedFrame = -1;
        static int _sentFrames;

        /// <summary>Binds the settings. Called from Plugin.Awake (menu order) and again from WarpHook.Install; binds once.</summary>
        public static void BindConfig(ConfigFile cfg)
        {
            if (_on[0] != null) return;
            _on[Veins] = cfg.Bind(Section, "Redraw veins after warp", true, Plugin.Adv("Draws the red low-health veins after the re-aim, so they stay still on screen instead of sliding. Off: as before."));
            _on[TunnelVision] = cfg.Bind(Section, "Redraw dark edges after warp", true, Plugin.Adv("Draws the dark screen edges (tired or tunnel vision) after the re-aim, so they stay still. Off: as before."));
            _on[FlashBurn] = cfg.Bind(Section, "Redraw flash burn after warp", true, Plugin.Adv("Draws the bright spots left by a flash or the sun after the re-aim, so they stay still. Off: as before."));
            _on[NightVisionRim] = cfg.Bind(Section, "Redraw goggle rim after warp", true, Plugin.Adv("Draws the dark rim of night vision and thermal goggles after the re-aim, so it stays still. The grain still moves with the picture. While the rim is drawn this way, the warp keeps running with night vision on. Off: the rim is part of the warped picture, and the warp pauses with goggles on unless Advanced: Safety says otherwise."));
        }

        /// <summary>Patches the four effects' OnRenderImage. Called once from WarpHook.Install with its Harmony instance.</summary>
        public static void Install(Harmony h)
        {
            if (_installed || h == null) return;
            _installed = true;
            // The propagator fields (CC_Base._ssaaPropagator, EyeBurn._ssaaPropagator, TextureMask._ssaaPropagator). Missing: that
            // group is drawn as before.
            try { _blendProp = AccessTools.FieldRefAccess<CC_Base, SSAAPropagator>("_ssaaPropagator"); } catch (Exception e) { NoField(Veins, e); NoField(TunnelVision, e); }
            try { _burnProp = AccessTools.FieldRefAccess<EyeBurn, SSAAPropagator>("_ssaaPropagator"); } catch (Exception e) { NoField(FlashBurn, e); }
            try { _maskProp = AccessTools.FieldRefAccess<BSG.CameraEffects.TextureMask, SSAAPropagator>("_ssaaPropagator"); } catch (Exception e) { NoField(NightVisionRim, e); }
            Patch(h, Veins, "CC_Blend", nameof(BlendPrefix));
            Patch(h, TunnelVision, "CC_FastVignette", nameof(VignettePrefix));
            Patch(h, FlashBurn, "EyeBurn", nameof(BurnPrefix));
            Patch(h, NightVisionRim, "BSG.CameraEffects.TextureMask", nameof(MaskPrefix));
        }

        static void NoField(int g, Exception e)
        {
            _groupBroken[g] = true;
            try { Plugin.Log.LogWarning($"Screen effects: propagator field not found ({e.Message}); the {GroupNames[g]} are drawn as before."); } catch { }
        }

        static void Patch(Harmony h, int g, string typeName, string prefix)
        {
            if (_groupBroken[g]) return;   // no propagator field: never patched, drawn exactly as before
            try
            {
                Type t = AccessTools.TypeByName(typeName);
                var m = t != null ? AccessTools.DeclaredMethod(t, "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) }) : null;
                if (m == null) { _groupBroken[g] = true; Plugin.Log.LogWarning($"Screen effects: {typeName}.OnRenderImage not found; the {GroupNames[g]} are drawn as before."); return; }
                h.Patch(m, prefix: new HarmonyMethod(typeof(OverlayRedraw), prefix) { priority = Priority.First });
            }
            catch (Exception e) { _groupBroken[g] = true; Plugin.Log.LogWarning($"Screen effects: could not patch {typeName} ({e.Message}); the {GroupNames[g]} are drawn as before."); }
        }

        // Predictive, so a 0.6.5 pause never starts on the first frames of an effect: the group is on and usable now and its
        // effect was not refused (unsupported blend mode, grey edges, stretched rim, other shader) in the last two frames.
        static bool Active(int g)
        {
            try
            {
                if (_broken || _groupBroken[g] || _on[g] == null || !_on[g].Value) return false;
                if (Plugin.Enabled == null || !Plugin.Enabled.Value) return false;
                Camera cam = WarpHook.Cam;
                if (cam == null || !WarpHook.OverlayHostReady(cam.gameObject)) return false;
                if (Plugin.ExtraFrames && (_overlayBroken || !NativeOverlayOk())) return false;
                return _refusedFrame[g] < Time.frameCount - 2;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------ prefixes (true = the game draws as before)
        static bool BlendPrefix(CC_Blend __instance) => Defer(__instance, Veins);
        static bool VignettePrefix(CC_FastVignette __instance) => Defer(__instance, TunnelVision);
        static bool BurnPrefix(EyeBurn __instance) => Defer(__instance, FlashBurn);
        static bool MaskPrefix(BSG.CameraEffects.TextureMask __instance) => Defer(__instance, NightVisionRim);

        static bool Defer(Behaviour fx, int g)
        {
            if (_replaying) return true;                    // our own replay: the game's code runs
            try
            {
                if (_listFrame != Time.frameCount)
                {
                    // An effect held back last frame was never drawn again (the final blit did not reach WarpHook): stop.
                    if (_list.Count > 0 && _replayedFrame != _listFrame)
                        Break("held-back screen effects were not drawn again in frame " + _listFrame + " (final blit not reached)");
                    _list.Clear(); _listFrame = Time.frameCount;
                }
                if (_broken || _groupBroken[g] || _on[g] == null || !_on[g].Value) return true;
                if (fx == null || Plugin.Enabled == null || !Plugin.Enabled.Value) return true;
                // This camera's final image was already handed over this frame (the effect sits after SSAAImpl, or a second
                // render of the camera): nothing would draw it again. As before.
                if (_finalFrame == Time.frameCount) return true;
                if (!WarpHook.OverlayHostReady(fx.gameObject)) return true;
                if (Plugin.ExtraFrames && (_overlayBroken || !NativeOverlayOk())) return true;   // would blink on every extra frame: as before
                // The effect must draw through the same propagator WarpHook reads, and that propagator must have its picture pair
                // (else the warp takes Unity's own source and the redraw would land on a picture nobody shows).
                SSAAPropagator hp = WarpHook.OverlayProp;
                if (hp == null || !ReferenceEquals(OwnProp(fx, g), hp) || !hp.GetSourceDestination(out RenderTexture ps, out RenderTexture pd) || ps == null || pd == null)
                { _refusedFrame[g] = Time.frameCount; return true; }
                if (!Probeable(fx, g, out Material mat, out int pass, out bool refused)) { if (refused) _refusedFrame[g] = Time.frameCount; return true; }
                _list.Add(new Item { Fx = fx, Group = g, Mat = mat, Pass = pass });
                _deferredFrame[g] = Time.frameCount;
                if (!_groupLogged[g]) { _groupLogged[g] = true; Plugin.Log.LogInfo($"Screen effects: the {GroupNames[g]} are drawn after the warp from now on."); }
                return false;
            }
            catch (Exception e) { Break("error while holding back the " + GroupNames[g] + ": " + e.Message); return true; }
        }

        static SSAAPropagator OwnProp(Behaviour fx, int g)
        {
            switch (g)
            {
                case Veins: case TunnelVision: return _blendProp != null ? _blendProp((CC_Base)fx) : null;
                case FlashBurn: return _burnProp != null ? _burnProp((EyeBurn)fx) : null;
                case NightVisionRim: return _maskProp != null ? _maskProp((BSG.CameraEffects.TextureMask)fx) : null;
            }
            return null;
        }

        // The effect would draw this frame, with a shader and settings whose math is per-channel affine (see the header).
        static bool Probeable(Behaviour fx, int g, out Material mat, out int pass, out bool refused)
        {
            mat = null; pass = -1; refused = true;   // refused = the effect draws, but its math is not one handled here
            switch (g)
            {
                case Veins:
                {
                    var b = (CC_Blend)fx;
                    if (b.texture == null || b.amount == 0f) { refused = false; return false; }   // the game only copies the picture then
                    int m = b.mode;
                    if (m != 1 && m != 7 && m != 14 && m != 21)
                    {
                        if (_badModesLogged.Add(m)) Plugin.Log.LogInfo($"Screen effects: veins use blend mode {m}, which cannot be redrawn on extra frames; drawn as before.");
                        return false;
                    }
                    mat = b.material; pass = m; break;
                }
                case TunnelVision:
                {
                    var v = (CC_FastVignette)fx;
                    if (v.desaturate) { if (!_desatLogged) { _desatLogged = true; Plugin.Log.LogInfo("Screen effects: dark edges with grey colours cannot be redrawn on extra frames; drawn as before."); } return false; }
                    mat = v.material; pass = 0; break;
                }
                case FlashBurn:
                    mat = ((EyeBurn)fx).EyeBurnScreenEffect; pass = -1; break;
                case NightVisionRim:
                {
                    var t = (BSG.CameraEffects.TextureMask)fx;
                    Material tm = t.GetMaterial();
                    if (t.Stretch || (tm != null && tm.IsKeywordEnabled("_STRETCH"))) { if (!_stretchLogged) { _stretchLogged = true; Plugin.Log.LogInfo("Screen effects: stretched goggle rim cannot be redrawn; drawn as before."); } return false; }
                    mat = tm; pass = -1; break;
                }
            }
            if (mat == null) return false;   // refused: the game draws it (or fails) as before, and the 0.6.5 pause stays
            Shader sh = mat.shader;
            if (sh == null || ReferenceEquals(sh, _badShader[g])) return false;
            if (!ReferenceEquals(sh, _okShader[g]))
            {
                if (sh.name != ShaderNames[g])
                {
                    _badShader[g] = sh;
                    Plugin.Log.LogInfo($"Screen effects: the {GroupNames[g]} use shader '{sh.name}' (expected {ShaderNames[g]}, maybe another mod); drawn as before.");
                    return false;
                }
                _okShader[g] = sh;
            }
            refused = false;
            return true;
        }

        // ------------------------------------------------------------------ after the final image is known
        /// <summary>From WarpHook.BeforeFinalBlit on every exit, before RenderTexture.active is restored. Draws the effects held
        /// back this frame on the picture SSAAImpl will show, and hands their overlay to the presenter when event 1 was issued
        /// this frame (event1) and Extra frames is on. flip: the warp's colour copy is stored upside down relative to the
        /// propagator's picture. Never throws.</summary>
        internal static void AfterFinalImage(SSAAPropagator prop, bool event1, bool flip)
        {
            _finalFrame = Time.frameCount;   // from here on this frame, nothing is held back any more (see Defer)
            try
            {
                if (_probeUsedFrame >= 0 && Time.frameCount - _probeUsedFrame > 600) ReleaseProbes();
                else if (_scratchUsedFrame >= 0 && Time.frameCount - _scratchUsedFrame > 600) ReleaseProbe(2);
                if (_listFrame != Time.frameCount || _list.Count == 0) return;
                _replayedFrame = Time.frameCount;
                bool drawn = Replay();
                if (!event1 || !Plugin.ExtraFrames) return;
                if (!drawn || prop == null || !NativeOverlayOk() || _overlayBroken) { Send(IntPtr.Zero, IntPtr.Zero, -1); return; }   // no extra frames from this one
                if (!Probe(prop, out IntPtr k, out IntPtr w)) { Send(IntPtr.Zero, IntPtr.Zero, -1); return; }
                Send(k, w, flip ? 1 : 0);
            }
            catch (Exception e)
            {
                Break("error while drawing the screen effects after the warp: " + e.Message);
                try { if (event1 && Plugin.ExtraFrames && _nativeState == 1) Send(IntPtr.Zero, IntPtr.Zero, -1); } catch { }
            }
            finally
            {
                // Consumed: each held-back effect is drawn again exactly once, even if SSAAImpl runs twice in one frame.
                if (_listFrame == Time.frameCount) _list.Clear();
            }
        }

        // The game's own OnRenderImage for every held-back effect, in chain order, on the propagator's current picture.
        static bool Replay()
        {
            bool all = true;
            _replaying = true;
            try
            {
                for (int i = 0; i < _list.Count; i++)
                {
                    Item it = _list[i];
                    if (it.Fx == null) continue;
                    try
                    {
                        switch (it.Group)
                        {
                            case Veins: ((CC_Blend)it.Fx).OnRenderImage(null, null); break;
                            case TunnelVision: ((CC_FastVignette)it.Fx).OnRenderImage(null, null); break;
                            case FlashBurn: ((EyeBurn)it.Fx).OnRenderImage(null, null); break;
                            case NightVisionRim: ((BSG.CameraEffects.TextureMask)it.Fx).OnRenderImage(null, null); break;
                        }
                    }
                    catch (Exception e) { all = false; Break("the " + GroupNames[it.Group] + " could not be drawn after the warp: " + e.Message); }
                }
            }
            finally { _replaying = false; }
            return all;
        }

        // K = the held-back effects applied to black, W = to white, in chain order, with the materials the replay just set up.
        static bool Probe(SSAAPropagator prop, out IntPtr k, out IntPtr w)
        {
            k = w = IntPtr.Zero;
            if (!prop.GetSourceDestination(out RenderTexture src, out RenderTexture dst) || src == null) return false;   // reads only
            // First effect needs only K and W. For each further effect, draw K into the spare,
            // then W into the old K (already consumed). Old W is now the spare. Same blit order.
            int black = 0, white = 1, spare = 2, used = 0;
            for (int i = 0; i < _list.Count; i++)
            {
                Item it = _list[i];
                if (it.Fx == null || it.Mat == null) continue;
                if (used++ == 0)
                {
                    if (!EnsureProbe(black, src) || !EnsureProbe(white, src)) return false;
                    _probeUsedFrame = Time.frameCount;
                    Graphics.Blit(Texture2D.blackTexture, _probes[black], it.Mat, it.Pass);
                    Graphics.Blit(Texture2D.whiteTexture, _probes[white], it.Mat, it.Pass);
                }
                else
                {
                    if (used == 2 && !EnsureProbe(spare, src)) return false;
                    _scratchUsedFrame = Time.frameCount;
                    Graphics.Blit(_probes[black], _probes[spare], it.Mat, it.Pass);
                    Graphics.Blit(_probes[white], _probes[black], it.Mat, it.Pass);
                    int oldWhite = white;
                    white = black; black = spare; spare = oldWhite;
                }
            }
            if (used == 0) return false;
            k = _probePtr[black]; w = _probePtr[white];
            return true;
        }

        static bool EnsureProbe(int i, RenderTexture src)
        {
            var rt = _probes[i];
            if (rt != null && rt.width == src.width && rt.height == src.height && rt.IsCreated()) return true;
            ReleaseProbe(i);
            rt = _probes[i] = new RenderTexture(src.width, src.height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                { name = "FW_Overlay" + i, filterMode = FilterMode.Point };
            if (rt.Create() && (_probePtr[i] = rt.GetNativeTexturePtr()) != IntPtr.Zero) return true;
            ReleaseProbes(); _overlayBroken = true;
            Plugin.Log.LogError("Screen effects: could not create the overlay textures; with Extra frames on they are drawn as before.");
            return false;
        }

        static void ReleaseProbe(int i)
        {
            if (_probes[i]) { _probes[i].Release(); UnityEngine.Object.Destroy(_probes[i]); }
            _probes[i] = null; _probePtr[i] = IntPtr.Zero;
            if (i == 2) _scratchUsedFrame = -1;
        }

        static void ReleaseProbes()
        {
            for (int i = 0; i < _probes.Length; i++) ReleaseProbe(i);
            _probeUsedFrame = -1;
        }

        /// <summary>From WarpHook.Detach: the camera is gone, so are the textures.</summary>
        internal static void Release()
        {
            try { ReleaseProbes(); _list.Clear(); _listFrame = -1; } catch { }
        }

        // Render-thread ordered: after event 1 (issued earlier in this prefix), before event 2 and the game's Present.
        static unsafe void Send(IntPtr k, IntPtr w, int flipV)
        {
            if (_nativeState != 1) return;
            FwOverlayNative* o = (FwOverlayNative*)_ovRing + _ovSlot;
            _ovSlot = (_ovSlot + 1) % Ring;
            o->k = k; o->w = w; o->flipV = flipV; o->size = sizeof(FwOverlayNative);
            if (_ovCb == null) _ovCb = new CommandBuffer { name = "FrameWarp screen-effect overlay" };
            _ovCb.Clear();
            _ovCb.IssuePluginEventAndData(_ovFunc, 1, (IntPtr)o);
            Graphics.ExecuteCommandBuffer(_ovCb);
            if (flipV >= 0 && _sentFrames++ == 0) Plugin.Log.LogInfo("Screen effects: first overlay handed to the extra frames");
        }

        static unsafe bool NativeOverlayOk()
        {
            if (_nativeState == 0)
            {
                if (!Plugin.NativeReady) return false;   // not set up (yet): ask again later
                _nativeState = -1;
                try
                {
                    if (FwOverlaySize() == sizeof(FwOverlayNative))
                    {
                        _ovFunc = FwOverlayGetRenderEventFunc();
                        if (_ovFunc != IntPtr.Zero) { _ovRing = Marshal.AllocHGlobal(sizeof(FwOverlayNative) * Ring); _nativeState = 1; }
                    }
                }
                catch (EntryPointNotFoundException) { }
                catch (DllNotFoundException) { }
                catch (Exception e) { Plugin.Log.LogWarning("Screen effects: overlay entry point check failed: " + e.Message); }
                if (_nativeState != 1 && !_noNativeLogged)
                {
                    _noNativeLogged = true;
                    Plugin.Log.LogInfo("Screen effects: this FwNative.dll cannot draw them on extra frames; with Extra frames on they are drawn as before.");
                }
            }
            return _nativeState == 1;
        }

        static void Break(string why)
        {
            if (_broken) return;
            _broken = true;
            try { Plugin.Log.LogWarning("Screen effects: " + why + ". They are drawn as before for the rest of this session."); } catch { }
        }

        /// <summary>One line for the status readout, empty when nothing is redrawn.</summary>
        public static string Status()
        {
            if (_broken) return " | screen effects: as before (error, see log)";
            var sb = new System.Text.StringBuilder();
            for (int g = 0; g < GroupCount; g++) if (_deferredFrame[g] >= Time.frameCount - 1) { sb.Append(sb.Length == 0 ? " | after warp: " : ", ").Append(GroupNames[g]); }
            return sb.ToString();
        }
    }
}

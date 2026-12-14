// LaserMask: keeps the local player's laser beam and dot with the gun. The game draws both with Graphics.DrawMesh
// from LaserBeam.LateUpdate (no renderer to put in the mask), so a postfix records where they were drawn and
// WeaponMask.Render adds a thin strip (beam) and a small disc-sized square (dot) to the no-warp mask.
// The lit pool around the dot is a spot light on the scene and cannot be masked.  NOT RUN IN GAME.
using System;
using System.Collections.Generic;
using BSG.CameraEffects;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using System.Reflection.Emit;

namespace FrameWarpSpt
{
    public static class LaserMask
    {
        struct Shot { public Vector3 A, B; public bool Hit; public float Half; }
        static AccessTools.FieldRef<LaserBeam, Light> _light;
        /// <summary>Test switch: no lit pool around the own laser's dot (the pool is scene lighting, so it trails on extra frames).</summary>
        public static BepInEx.Configuration.ConfigEntry<bool> HideGlow;
        public static BepInEx.Configuration.ConfigEntry<float> StripScale;
        /// <summary>Size of the held-still square around the dot, in dot sizes (1 = about 0.6 degrees across, as before 0.7.0).</summary>
        public static BepInEx.Configuration.ConfigEntry<float> DotScale;
        static readonly List<Shot> _shots = new List<Shot>();
        static int _frame = -1;
        static bool _broken;
        public static int LastDrawn;
        /// <summary>The held-still strip and dot square ("Keep laser steady", on by default). Used whenever the overlay is not drawing.</summary>
        public static BepInEx.Configuration.ConfigEntry<bool> Enabled;

        // ---- overlay: the own laser is taken out of the scene and drawn on top of the warped picture -------------
        // The game draws beam and dot with Graphics.DrawMesh in LaserBeam.LateUpdate. While the warp is showing, those two
        // calls are recorded instead (transpiler below) and drawn after the warp into the final image, hidden behind the
        // weapon by a depth pass of the mask's renderers. The presenter then sees them as HUD (they are in the final frame
        // but not in the warp output), so on extra frames they stay where the gun is, with no patch of background held.
        // Known limits that cannot be fixed in this hook (review 2026-12): the laser has no scene depth test (it draws over
        // foliage, smoke and edges the ray does not hit) and it skips the whole post chain (bloom, tonemapping, flashbang, blur).
        // "Laser follows screen effects" (FollowEffects, below) puts back the uniform ones as scalars: hit blur (FastBlur),
        // flash, death fade and grayscale. On extra frames (difference HUD method) faint laser pixels are kept as the F-R
        // leftover: the laser is in F, not in R (presenter o = F + (W'-R)(1-hud)), so they are not lost.
        // It needs a second, default-off switch (LaserOnTopExperimental) besides LaserOnTop. NOT RUN IN GAME.
        public static BepInEx.Configuration.ConfigEntry<bool> Overlay;
        public static BepInEx.Configuration.ConfigEntry<bool> OverlayExperimental;
        // AfterTurn: recorded during RunDeferred, i.e. placed from the pose after the look-ahead turn.
        // Dist/Inten/Size/MaxD: copies of the game's block floats at record time (FollowEffects only); B is the game's live
        // block and is never written to.
        struct OvDraw { public Mesh M; public Matrix4x4 X; public Material Mat; public MaterialPropertyBlock B; public bool AfterTurn; public bool Cp; public float Dist, Inten, Size, MaxD; }
        static readonly List<OvDraw> _draws = new List<OvDraw>();
        static int _drawFrame = -1, _swapped, _overlayLogged;
        static bool _capturing, _overlayBroken, _captureLogged, _gateBroken, _ownLogged;
        static CommandBuffer _ocb; static RenderTexture _odepth;
        static int _depthFrame;

        internal static void TrimDepth(bool detach)
        {
            if (_odepth == null || (!detach && Time.frameCount - _depthFrame <= 600)) return;
            if (_ocb != null) _ocb.Clear();
            _odepth.Release(); UnityEngine.Object.Destroy(_odepth); _odepth = null;
        }
        public static int OverlayDrawn;
        public static bool OverlayReady => _swapped > 0 && !_overlayBroken && Overlay != null && Overlay.Value
                                           && OverlayExperimental != null && OverlayExperimental.Value;
        /// <summary>The warp put a late-warped picture on screen within the last two frames.</summary>
        static bool WarpShowing => Plugin.Enabled.Value && Time.frameCount - WarpHook.LastLateShownFrame <= 2;

        // ---- ownership: the game does set LaserBeam._isYourPlayer (Firearms.UpdateBeams passes Player.IsYourPlayer to
        // TacticalComboVisualController.UpdateBeams; ObjectsFactory does the same). The hierarchy test below is still the
        // test here, re-resolved every frame and independent of when the game refreshes that flag:
        // "own" = the beam sits under the local player's root or under the hands controller's object. ----
        static int _ownFrame = -1; static Transform _ownPlayer, _ownRoot, _ownHands;
        static bool IsOwn(LaserBeam b)
        {
            int f = Time.frameCount;
            if (f != _ownFrame)
            {
                // Resolved once per frame, never cached longer: a dropped weapon leaves the hierarchy at once.
                _ownFrame = f; _ownPlayer = _ownRoot = _ownHands = null;
                try
                {
                    if (Singleton<GameWorld>.Instantiated)
                    {
                        GameWorld gw = Singleton<GameWorld>.Instance;
                        Player p = gw != null ? gw.MainPlayer : null;
                        if (p != null)
                        {
                            _ownPlayer = ((Component)p).transform;
                            GameObject go = p.HandsController != null ? p.HandsController.ControllerGameObject : null;
                            _ownHands = go != null ? go.transform : null;
                            _ownRoot = p.Transform != null ? p.Transform.Original : null;   // the root LookAhead turns (PlayerBones.BodyTransform)
                        }
                    }
                }
                catch { }   // whatever was resolved before the failure is still used
            }
            Transform t = b.transform;
            return (_ownHands != null && t.IsChildOf(_ownHands)) || (_ownRoot != null && t.IsChildOf(_ownRoot)) || (_ownPlayer != null && t.IsChildOf(_ownPlayer));
        }

        // ---- capture gates, decided once per frame (all non-latching): states where the overlay would be wrong or
        // would not be drawn. Any of them: the game draws the laser into the scene as before. ----
        static int _gateFrame = -1; static bool _gateOk;
        // Night vision (overlay only). _nvNow: this frame's laser is drawn in the goggles' colour, through the screen-effects
        // blocks (FillFx). Measured on a game-drawn laser under night vision (burst of 14 Dec, 1920x1080): the core is clipped
        // white (253-254 on all channels), the fringe is greenish white (about 150,211,136) on a green picture. The game's
        // night vision shader is not readable, so the look is rebuilt, not copied: brightness of the laser's own colour x
        // the goggles' colour pulled halfway to white, at the game's intensity (which clips the core to white on screen).
        public static BepInEx.Configuration.ConfigEntry<bool> NvOverlay;
        public static BepInEx.Configuration.ConfigEntry<float> NvBright, NvWhite;
        static bool _nvNow, _nvBroken, _nvNoColor, _nvLogged;
        static Color _nvTint, _nvRaw; static float _nvGain;
        static bool _hitBlurLogged;
        static bool CaptureAllowed()
        {
            int f = Time.frameCount;
            if (f == _gateFrame) return _gateOk;
            _gateFrame = f; _gateOk = false; _nvNow = false;
            if (_gateBroken || !WarpShowing) return false;
            if (WarpHook.TestOrDebugActive) return false;                 // DebugShow, PassThroughTest, ShowWarped off, depth not ready, hold
            if (WarpHook.LastFinalFlipped) return false;                  // the final image is stored upside down: overlay not supported
            if (WeaponMask.Enabled == null || !WeaponMask.Enabled.Value || f - WarpHook.MaskPassedFrame > 2) return false;   // no occluders
            // Exact HUD snapshot (event 2) is taken after the overlay: the presenter would drop the laser on extra frames.
            if (Plugin.PresenterExactHud != null && Plugin.PresenterExactHud.Value && Plugin.ExtraFrames) return false;
            try
            {
                CameraManager cm = CameraManager.instance;     // the field: the Instance property would create one
                if (cm != null)
                {
                    // Magnified optic: capture would remove the laser from the optic camera's picture too (DrawMesh camera = null).
                    if (cm.OpticCameraManager != null && cm.OpticCameraManager.CurrentOpticSight != null) return false;
                    // Night vision is part of the post chain the overlay skips: the laser's own colour would sit raw on the
                    // green picture. With "Laser on top with night vision" the overlay stays on and draws the laser in the
                    // goggles' colour (see NvTint); in every state where that cannot be done the game draws it, as before.
                    NightVision nv = cm.NightVision;
                    if (nv != null && nv.On)
                    {
                        if (NvOverlay == null || !NvOverlay.Value || _nvBroken || _fxBroken || FollowEffects == null || !FollowEffects.Value) return false;
                        if (nv.InProcessSwitching) return false;       // flipping down / up: the goggles' colour passes through black
                        // The goggle rim must be drawn after the laser. It is when OverlayRedraw holds it back (previous
                        // frame's state: this runs in LateUpdate, before this frame's rim is deferred) or when there is no rim.
                        if (!OverlayRedraw.NightVisionRimHeldBack) { TextureMask tm = nv.TextureMask; if (tm != null && tm.enabled) return false; }
                        Color nc = nv.Color; float nm = Mathf.Max(nc.r, Mathf.Max(nc.g, nc.b));
                        if (!(nm > 0.001f)) return false;
                        _nvRaw = nc; _nvGain = nv.Intensity;
                        float white = NvWhite != null ? Mathf.Clamp01(NvWhite.Value) : 0.5f;
                        _nvTint = Color.Lerp(new Color(nc.r / nm, nc.g / nm, nc.b / nm, 1f), Color.white, white);
                        _nvNow = true;
                    }
                    ThermalVision tv = cm.ThermalVision; if (tv != null && tv.On) return false;
                }
            }
            catch (Exception e) { _gateBroken = true; Plugin.Log.LogWarning("LaserMask: state check failed, laser-on-top off (the game draws the laser itself): " + e.Message); return false; }
            // Hit blur (FastBlur): the game blurs its whole picture. Our stand-in for that (many faint copies of the beam) came
            // out as a bundle of saturated lines in two raids (12 and 13 Dec), so while the blur shows the laser is left to the
            // game: it is drawn into the scene and blurred with it. It trails the gun slightly for that moment, under the blur.
            try
            {
                if (_fx[0].On && _fx[0].Read(0) > 0.002f)
                {
                    if (!_hitBlurLogged) { _hitBlurLogged = true; Plugin.Log.LogInfo("LaserMask: hit blur showing, the game draws the laser itself until it clears (laser on top resumes then)"); }
                    return false;
                }
            }
            catch { }
            _gateOk = true;
            return true;
        }

        // ---- after the look-ahead turn ---------------------------------------------------------------------------
        // LaserBeam.LateUpdate places beam, dot and light from the weapon's pose. Look-ahead turns the player (weapon
        // included) AFTER every LateUpdate, so a beam placed in LateUpdate is one look-ahead step behind the weapon that
        // gets rendered: it visibly comes off the laser module while turning. For the local player's own laser the
        // LateUpdate is therefore held back and run by LookAhead right after it has (or has not) turned the player.
        public static BepInEx.Configuration.ConfigEntry<bool> AfterLookAhead;
        static readonly List<LaserBeam> _deferred = new List<LaserBeam>();
        static System.Reflection.MethodInfo _lateUpdate;
        static bool _runningDeferred, _deferLogged;
        static int _deferFrame = -1;

        /// <summary>Called by LookAhead at the end of its apply step, every frame, turned or not.</summary>
        public static void RunDeferred()
        {
            if (_deferred.Count == 0) return;
            _runningDeferred = true;
            try
            {
                for (int i = 0; i < _deferred.Count; i++)
                {
                    LaserBeam b = _deferred[i];
                    if (b == null || !b.isActiveAndEnabled) continue;
                    _lateUpdate.Invoke(b, null);
                }
                if (!_deferLogged) { _deferLogged = true; Plugin.Log.LogInfo("LaserMask: own laser is now placed after the look-ahead turn (" + _deferred.Count + " beam(s))"); }
            }
            catch (Exception e) { _broken = true; Plugin.Log.LogWarning("LaserMask: disabled after exception in the deferred laser update: " + (e.InnerException ?? e).Message); }
            finally { _runningDeferred = false; _deferred.Clear(); }
        }

        static bool Before(LaserBeam __instance, out bool __state)
        {
            __state = false;
            _capturing = false;
            if (!_broken) LazyGate();
            if (!_broken && !_foreignSkip && !_runningDeferred && _lateUpdate != null && AfterLookAhead != null && AfterLookAhead.Value && Plugin.Enabled.Value && LookAhead.WillRunThisFrame)
            {
                bool own = false;
                try { own = IsOwn(__instance); } catch { own = false; }
                if (own)
                {
                    int f = Time.frameCount;
                    if (f != _deferFrame) { _deferFrame = f; _deferred.Clear(); }   // a frame whose apply step never came
                    if (_deferred.Count < 8) { _deferred.Add(__instance); __state = true; return false; }
                }
            }
            if (_broken || _foreignSkip || !OverlayReady) return true;
            try { _capturing = CaptureAllowed() && IsOwn(__instance); } catch { _capturing = false; }
            if (_capturing && !_captureLogged) { _captureLogged = true; Plugin.Log.LogInfo("LaserMask: own laser seen, drawing it on top of the warp (first capture)"); }
            return true;
        }

        public static void OverlayUnsupported(string why)
        {
            if (_overlayBroken) return;
            _overlayBroken = true; Plugin.Log.LogWarning("LaserMask: laser-on-top is off (" + why + "); the game draws the laser itself");
        }

        public static void DrawMeshHook(Mesh mesh, Vector3 pos, Quaternion rot, Material mat, int layer, Camera cam, int sub, MaterialPropertyBlock block)
        {
            if (!_capturing) { Graphics.DrawMesh(mesh, pos, rot, mat, layer, cam, sub, block); return; }
            int f = Time.frameCount;
            if (f != _drawFrame) { _drawFrame = f; _draws.Clear(); }
            if (_draws.Count < 8)
            {
                OvDraw d = new OvDraw { M = mesh, X = Matrix4x4.TRS(pos, rot, Vector3.one), Mat = mat, B = block, AfterTurn = _runningDeferred };
                if (block != null && !_fxBroken && FollowEffects != null && FollowEffects.Value)
                {
                    // Unset floats read as 0 and are not copied back (LaserBeam sets _Distance/_Intensity on the beam,
                    // _Intensity/_Size/_MaxDist on the dot). Runs inside the game's LateUpdate: never let it throw.
                    try
                    {
                        d.Dist = block.GetFloat(ID_Distance); d.Inten = block.GetFloat(ID_Intensity);
                        d.Size = block.GetFloat(ID_Size); d.MaxD = block.GetFloat(ID_MaxDist); d.Cp = true;
                    }
                    catch (Exception e)
                    {
                        d.Cp = false; _fxBroken = true;
                        Plugin.Log.LogWarning("LaserMask: laser on top stops following screen effects (" + e.GetType().Name + ": " + e.Message + "); it is drawn as before");
                    }
                }
                _draws.Add(d);
            }
        }

        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> ins)
        {
            var target = AccessTools.Method(typeof(Graphics), "DrawMesh", new[] { typeof(Mesh), typeof(Vector3), typeof(Quaternion), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock) });
            var repl = AccessTools.Method(typeof(LaserMask), nameof(DrawMeshHook));
            foreach (var i in ins)
            {
                if (target != null && repl != null && i.Calls(target)) { i.opcode = OpCodes.Call; i.operand = repl; _swapped++; }
                yield return i;
            }
        }

        /// <summary>Draws this frame's recorded laser meshes into `target`: the texture SSAAImpl is about to show (the warped
        /// picture, or the game's own one when the warp was not shown this frame). Called once per frame by WarpHook after
        /// Run, before LookAhead.Restore. Must not be called for a target stored upside down.</summary>
        public static void DrawOverlay(Camera cam, RenderTexture target, WeaponMask mask)
        {
            OverlayDrawn = 0;
            if (_overlayBroken || _drawFrame != Time.frameCount || _draws.Count == 0 || cam == null || target == null) return;
            try
            {
                int w = target.width, h = target.height, aa = Mathf.Max(1, target.antiAliasing);
                _depthFrame = Time.frameCount;
                // The depth surface bound next to target.colorBuffer must match it in size and sample count.
                if (_odepth == null || _odepth.width != w || _odepth.height != h || _odepth.antiAliasing != aa || !_odepth.IsCreated())
                {
                    if (_odepth != null) { _odepth.Release(); UnityEngine.Object.Destroy(_odepth); }
                    _odepth = new RenderTexture(w, h, 24, RenderTextureFormat.Depth) { name = "FW_LaserDepth", hideFlags = HideFlags.HideAndDontSave, antiAliasing = aa };
                    if (!_odepth.Create())
                    {
                        TrimDepth(true);
                        Plugin.Log.LogWarning("LaserMask: could not create laser depth; disabling the overlay");
                        _overlayBroken = true;
                        return;
                    }
                }
                if (_ocb == null) _ocb = new CommandBuffer { name = "FrameWarp LaserOverlay" };
                _ocb.Clear();
                Matrix4x4 proj = cam.nonJitteredProjectionMatrix;
                if (WeaponMask.FlipY.Value) proj.SetRow(1, -proj.GetRow(1));
                _ocb.SetRenderTarget(_odepth);
                _ocb.SetViewport(new Rect(0, 0, w, h));
                _ocb.ClearRenderTarget(true, false, Color.black);
                // Occluders: drawn by DrawRenderer at their current pose, i.e. turned by look-ahead if it applied: camera's view.
                _ocb.SetViewProjectionMatrices(cam.worldToCameraMatrix, proj);
                int occ = mask != null ? mask.DrawOccluders(_ocb, cam) : 0;
                _ocb.SetRenderTarget(target.colorBuffer, _odepth.depthBuffer);
                _ocb.SetViewport(new Rect(0, 0, w, h));
                // Laser matrices recorded in LaserBeam.LateUpdate were placed before LookAhead turned player, hands and camera
                // rigidly about the camera: seen through the un-turned view they land where the turned gun is on screen.
                // Matrices recorded during RunDeferred (LaserFollowsGun) were placed from the turned pose, like the occluders:
                // they use the camera's current view, which is still set from the occluder pass above.
                bool turned = LookAhead.Active && LookAhead.AppliedFrame == Time.frameCount;
                // Screen effects: false (and the loop below exactly as before) when the setting is off, a lookup failed,
                // or every effect is neutral this frame.
                bool fx = ReadScreenFx(cam, out float fxBlur, out float fxScale, out float fxGrey);
                bool nvNow = _nvNow;
                if (fx)
                {
                    try { PrepareFx(fxBlur, fxScale, fxGrey, w, h); }
                    catch (Exception e)
                    {
                        fx = false; _fxBroken = true;
                        Plugin.Log.LogWarning("LaserMask: laser on top stops following screen effects (" + e.GetType().Name + ": " + e.Message + "); it is drawn as before");
                    }
                }
                // Night vision: only the tinted blocks may be drawn. Anything else would put the laser's raw colour on the
                // green picture, so this frame draws no laser and the gate stays shut from the next frame (game-drawn laser).
                if (nvNow && (!fx || _nvNoColor))
                {
                    if (_nvNoColor && !_nvBroken)
                    {
                        _nvBroken = true;
                        Plugin.Log.LogWarning("LaserMask: the laser's material has no colour setting, so it cannot be drawn in the goggles' colour; with night vision on the game draws the laser itself");
                    }
                    _draws.Clear(); _drawFrame = -1;
                    return;
                }
                for (int pass = 0; pass < 2; pass++)
                {
                    bool afterTurn = pass == 1;
                    if (fx)
                    {
                        try
                        {
                            OverlayDrawn += DrawWithFx(afterTurn ? cam.worldToCameraMatrix : (turned ? LookAhead.BaseView : cam.worldToCameraMatrix),
                                                       proj, afterTurn, fxBlur, fxScale, fxGrey);
                            continue;
                        }
                        catch (Exception e)
                        {
                            // Only this feature goes off; this pass (and the next) are drawn the old way below.
                            fx = false; _fxBroken = true;
                            Plugin.Log.LogWarning("LaserMask: laser on top stops following screen effects (" + e.GetType().Name + ": " + e.Message + "); it is drawn as before");
                            _ocb.SetViewProjectionMatrices(turned && !afterTurn ? LookAhead.BaseView : cam.worldToCameraMatrix, proj);
                        }
                    }
                    if (nvNow) continue;      // never the raw colour under night vision (see above)
                    if (afterTurn) _ocb.SetViewProjectionMatrices(cam.worldToCameraMatrix, proj);
                    else if (turned) _ocb.SetViewProjectionMatrices(LookAhead.BaseView, proj);
                    for (int i = 0; i < _draws.Count; i++)
                    {
                        OvDraw d = _draws[i];
                        if (d.AfterTurn != afterTurn || d.M == null || d.Mat == null) continue;
                        _ocb.DrawMesh(d.M, d.X, d.Mat, 0, -1, d.B);
                        OverlayDrawn++;
                    }
                }
                // Leave neutral matrices behind, as WeaponMask.Render does, for whatever draws next (SSAAImpl's final blit).
                _ocb.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(0f, 1f, 0f, 1f, -1f, 1f));
                Graphics.ExecuteCommandBuffer(_ocb);
                _draws.Clear(); _drawFrame = -1;     // drawn once; a second call in the same frame draws nothing
                if (_overlayLogged < 2) { _overlayLogged++; Plugin.Log.LogInfo($"LaserMask: overlay drew {OverlayDrawn} laser meshes on the final picture ({w}x{h}, msaa {aa}), hidden behind {occ} opaque weapon renderers"); }
            }
            catch (Exception e) { _overlayBroken = true; Plugin.Log.LogWarning("LaserMask: overlay disabled after exception (the game draws the laser itself again): " + e.Message); }
        }

        // ---- Laser follows screen effects (overlay only) -------------------------------------------------------------
        // The overlay is drawn after the game's whole effect chain, so it would stay sharp and bright through a hit blur,
        // a flash or a death fade. The uniform ones are read from their components on the FPS camera and applied here:
        //  - FastBlur (hit / death blur, public _value 0..1, a uniform blur in square 512/256 buffers): the laser is drawn
        //    sharp at (1-v) and as N copies, the projection shifted in a disc (Vogel spiral) of radius "Blur size" in
        //    screen UV (the same on both axes, as FastBlur's square buffers are). See BlurCopyCount / SoftIntensity for
        //    the copy count and the per-copy intensity (both chosen so the copies merge into one soft beam);
        //  - GrenadeFlashScreenEffect.EffectStrength, DeathFade _fadeValue/_closeEyesValue: a scale on _Intensity
        //    (/1.5 and /2 as in DeathFade.OnRenderImageInternal);
        //  - PostprocessGrayscale EffectAmount: _Color pulled towards its grey.
        // All in our own MaterialPropertyBlocks (copies of the game's floats); the game's live block is never written.
        // Types and members are found by name (AccessTools), each failure turns that one effect off with one log line;
        // any exception turns the whole feature off (the overlay keeps drawing as before). NOT RUN IN GAME.
        public static BepInEx.Configuration.ConfigEntry<bool> FollowEffects;
        public static BepInEx.Configuration.ConfigEntry<float> BlurSize, BlurStrength;
        const int BlurCopiesMin = 16, BlurCopiesMax = 64;
        static int _fxCopies = BlurCopiesMin;      // copies used this frame (set by PrepareFx, read by DrawWithFx)
        static readonly int ID_Distance = Shader.PropertyToID("_Distance"), ID_Intensity = Shader.PropertyToID("_Intensity"),
                            ID_Size = Shader.PropertyToID("_Size"), ID_MaxDist = Shader.PropertyToID("_MaxDist"), ID_Color = Shader.PropertyToID("_Color");

        sealed class FxSource
        {
            public string TypeName; public string[] Members;      // each "field|property": the field is tried first
            public Type T; public bool Bad; public Behaviour C;
            public AccessTools.FieldRef<object, float>[] F; public System.Reflection.MethodInfo[] G;
            public float Read(int i)
            {
                float x = F[i] != null ? F[i](C) : (G[i] != null ? (float)G[i].Invoke(C, null) : 0f);
                return float.IsNaN(x) || float.IsInfinity(x) ? 0f : x;
            }
            public bool On => !Bad && C != null && C.isActiveAndEnabled;
        }
        static readonly FxSource[] _fx =
        {
            new FxSource { TypeName = "FastBlur", Members = new[] { "_value|" } },
            new FxSource { TypeName = "GrenadeFlashScreenEffect", Members = new[] { "_effectStrength|EffectStrength" } },
            new FxSource { TypeName = "DeathFade", Members = new[] { "_fadeValue|", "_closeEyesValue|" } },
            new FxSource { TypeName = "PostprocessGrayscale", Members = new[] { "_effectAmount|EffectAmount" } },
        };
        static bool _fxSetup, _fxBroken, _fxLogged, _fxBlurLogged;
        static string _fxLogMsg;
        static readonly HashSet<string> _fxWarned = new HashSet<string>();
        static Camera _fxCam; static int _fxLookFrame = -1000;
        static readonly MaterialPropertyBlock[] _fxSharp = new MaterialPropertyBlock[8], _fxSoft = new MaterialPropertyBlock[8];

        static void FxWarn(string why)
        {
            if (_fxWarned.Add(why)) Plugin.Log.LogWarning("LaserMask: laser on top does not follow " + why);
        }

        static void SetupFx()
        {
            foreach (FxSource s in _fx)
            {
                try
                {
                    // The game's own assembly first (no scan of every loaded type); by name anywhere only as a fallback.
                    s.T = typeof(LaserBeam).Assembly.GetType(s.TypeName, false) ?? AccessTools.TypeByName(s.TypeName);
                    if (s.T == null || !typeof(Behaviour).IsAssignableFrom(s.T)) { s.Bad = true; FxWarn(s.TypeName + " (type not found in this game version)"); continue; }
                    s.F = new AccessTools.FieldRef<object, float>[s.Members.Length];
                    s.G = new System.Reflection.MethodInfo[s.Members.Length];
                    for (int i = 0; i < s.Members.Length && !s.Bad; i++)
                    {
                        string[] fp = s.Members[i].Split('|');
                        System.Reflection.FieldInfo fi = fp[0].Length > 0 ? AccessTools.Field(s.T, fp[0]) : null;
                        if (fi != null && fi.FieldType == typeof(float)) { s.F[i] = AccessTools.FieldRefAccess<float>(s.T, fp[0]); continue; }
                        System.Reflection.MethodInfo g = fp.Length > 1 && fp[1].Length > 0 ? AccessTools.PropertyGetter(s.T, fp[1]) : null;
                        if (g != null && g.ReturnType == typeof(float) && !g.IsStatic) { s.G[i] = g; continue; }
                        s.Bad = true; FxWarn(s.TypeName + " (" + s.Members[i].Replace("|", " / ").TrimEnd(' ', '/') + " not found in this game version)");
                    }
                }
                catch (Exception e) { s.Bad = true; FxWarn(s.TypeName + " (" + e.GetType().Name + ": " + e.Message + ")"); }
            }
        }

        /// <summary>This frame's effect strengths. False when the feature is off or failed, or when every effect is neutral:
        /// then the overlay draws exactly as without the feature.</summary>
        static bool ReadScreenFx(Camera cam, out float blur, out float scale, out float grey)
        {
            blur = 0f; scale = 1f; grey = 0f;
            if (FollowEffects == null || !FollowEffects.Value || _fxBroken || cam == null) return false;
            try
            {
                if (!_fxSetup) { _fxSetup = true; SetupFx(); }     // normally done in Install already
                int f = Time.frameCount;
                bool missing = false;
                foreach (FxSource s in _fx) if (!s.Bad && s.C == null) missing = true;
                if (!ReferenceEquals(cam, _fxCam) || (missing && f - _fxLookFrame > 300))
                {
                    _fxCam = cam; _fxLookFrame = f;
                    string found = "";
                    foreach (FxSource s in _fx)
                    {
                        s.C = s.Bad ? null : cam.GetComponent(s.T) as Behaviour;
                        if (s.C != null) found += (found.Length > 0 ? ", " : "") + s.TypeName;
                        else if (!s.Bad) FxWarn(s.TypeName + " (not on the camera '" + cam.name + "')");
                    }
                    if (_fxWarned.Add("found:" + found))
                        Plugin.Log.LogInfo("LaserMask: laser on top is ready to follow screen effects: " + (found.Length > 0 ? found : "none found"));
                }
                float flash = 0f, fade = 0f, eyes = 0f;
                if (_fx[0].On) blur = Mathf.Clamp01(_fx[0].Read(0));
                if (_fx[1].On) flash = Mathf.Clamp01(_fx[1].Read(0));
                if (_fx[2].On) { fade = _fx[2].Read(0); eyes = _fx[2].Read(1); }
                if (_fx[3].On) grey = Mathf.Clamp01(_fx[3].Read(0));
                scale = (1f - flash) * (1f - Mathf.Clamp01(fade / 1.5f)) * (1f - Mathf.Clamp01(eyes / 2f));
                if (blur <= 0.002f && scale >= 0.998f && grey <= 0.002f)
                {
                    blur = 0f; scale = 1f; grey = 0f;
                    return _nvNow;       // night vision: neutral effects, but the tinted blocks are still needed
                }
                // Logged once by PrepareFx (it knows the copy count and per-copy intensity), and once more on the first blur.
                if (!_fxLogged || (blur > 0.002f && !_fxBlurLogged))
                    _fxLogMsg = $"blur {blur:0.00}, flash {flash:0.00}, fade {fade:0.00}/{eyes:0.00}, grey {grey:0.00}";
                return true;
            }
            catch (Exception e)
            {
                _fxBroken = true; blur = 0f; scale = 1f; grey = 0f;
                Plugin.Log.LogWarning("LaserMask: laser on top stops following screen effects (" + e.GetType().Name + ": " + e.Message + "); it is drawn as before");
                return false;
            }
        }

        static void FillFx(MaterialPropertyBlock dst, OvDraw d, float intensity, float grey)
        {
            dst.Clear();
            if (d.Dist != 0f) dst.SetFloat(ID_Distance, d.Dist);
            if (d.Size != 0f) dst.SetFloat(ID_Size, d.Size);
            if (d.MaxD != 0f) dst.SetFloat(ID_MaxDist, d.MaxD);
            if (_nvNow)
            {
                if (!d.Mat.HasProperty(ID_Color)) { _nvNoColor = true; dst.SetFloat(ID_Intensity, 0f); return; }
                Color c = d.Mat.GetColor(ID_Color);
                float l = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
                dst.SetFloat(ID_Intensity, intensity * (NvBright != null ? Mathf.Clamp(NvBright.Value, 0.2f, 4f) : 1f));
                dst.SetColor(ID_Color, new Color(_nvTint.r * l, _nvTint.g * l, _nvTint.b * l, c.a));
                return;
            }
            dst.SetFloat(ID_Intensity, intensity);
            if (grey > 0.002f && d.Mat.HasProperty(ID_Color))
            {
                Color c = d.Mat.GetColor(ID_Color);
                float l = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
                dst.SetColor(ID_Color, Color.Lerp(c, new Color(l, l, l, c.a), grey));
            }
        }

        // Blurred laser, the math (reasoned, not measured in game):
        //  - The overlay is drawn onto the finished (tone-mapped) picture, so whatever the beam shader writes above 1 is
        //    clipped on screen. The game's _Intensity is an HDR value: at the old Inten*v/16 per copy each copy still
        //    went past 1 and every copy showed as a full-bright sharp line (16 parallel lines in the 12 Dec burst).
        //    So each copy is scaled from the on-screen (clipped) beam, not from the HDR value: the intensity at which the
        //    beam's brightest channel just reaches 1 is Isat = 1 / max(_Color.rgb). This ASSUMES the (unread) game shader
        //    writes about _Color * _Intensity additively; a shader gain above 1 would leave copies too bright again. The
        //    log prints intensity and limit: if intensity is not well above limit, this cap changes nothing. Per copy:
        //        I_copy = min(Inten, Isat) * scale * v * strength / N
        //    so N overlapping copies add up to at most v of the display range: with the sharp one at (1-v), never brighter
        //    than the sharp laser at strength 1, and spread over the disc (a 2 px line over a 46 px disc is faint).
        //  - Copy count: for a thin line only the copies' offsets across the line matter. N Vogel points over a disc of
        //    radius R px project onto about 2R px across the line, so N = 2R / 0.75 copies are ~0.75 px apart on average
        //    and merge for a 1-2 px beam. R = "Blur size" x the larger screen side; N clamped to 16..64.
        //    3840x2160 at 0.006: R = 23 px, N = 62. 1920x1080: N = 31. (The dot is a small disc: its copies are ~5 px apart
        //    in 2D at 4K and may still read as a speckled ring.)
        static int BlurCopyCount(int w, int h)
        {
            float radius = Mathf.Clamp(BlurSize != null ? BlurSize.Value : 0.006f, 0.0001f, 0.1f);
            float rPx = radius * Mathf.Max(w, h);
            return Mathf.Clamp(Mathf.CeilToInt(2f * rPx / 0.75f), BlurCopiesMin, BlurCopiesMax);
        }

        /// <summary>Intensity at which the beam's brightest channel reaches 1 on screen (1 when the material has no _Color).</summary>
        static float SatIntensity(OvDraw d, float grey)
        {
            if (!d.Mat.HasProperty(ID_Color)) return 1f;
            Color c = d.Mat.GetColor(ID_Color);
            if (grey > 0.002f) { float l = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b; c = Color.Lerp(c, new Color(l, l, l, c.a), grey); }
            float m = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
            return m > 0.001f && !float.IsNaN(m) && !float.IsInfinity(m) ? 1f / m : 1f;
        }

        static float SoftK(float blur, float scale, int copies) => blur > 0.002f ? scale * blur * (BlurStrength != null ? BlurStrength.Value : 1f) / copies : 0f;

        /// <summary>Fills our own blocks for every recorded draw (the only part that touches game objects). Called by
        /// DrawOverlay inside its own try/catch: a failure here turns the feature off, never the overlay.</summary>
        static void PrepareFx(float blur, float scale, float grey, int w, int h)
        {
            _fxCopies = blur > 0.002f ? BlurCopyCount(w, h) : BlurCopiesMin;
            float sharpK = scale * (1f - blur), softK = SoftK(blur, scale, _fxCopies);
            string per = "";
            for (int i = 0; i < _draws.Count && i < _fxSharp.Length; i++)
            {
                OvDraw d = _draws[i];
                if (d.M == null || d.Mat == null) continue;
                if (_fxSharp[i] == null) _fxSharp[i] = new MaterialPropertyBlock();
                if (_fxSoft[i] == null) _fxSoft[i] = new MaterialPropertyBlock();
                FillFx(_fxSharp[i], d, d.Inten * sharpK, grey);
                float sat = softK > 0f ? SatIntensity(d, grey) : 1f, soft = Mathf.Min(d.Inten, sat) * softK;
                FillFx(_fxSoft[i], d, soft, grey);
                if (_fxLogMsg != null && softK > 0f && per.Length < 300)
                    per += $"{(per.Length > 0 ? "; " : "")}mesh {i}: intensity {d.Inten:0.###}, on-screen limit {sat:0.###}, per copy {soft:0.#####}"
                         + $" (at blur 1: {Mathf.Min(d.Inten, sat) * (BlurStrength != null ? BlurStrength.Value : 1f) / _fxCopies:0.#####})";
            }
            if (_nvNow && !_nvLogged)
            {
                _nvLogged = true;
                string m = "";
                for (int i = 0; i < _draws.Count; i++)
                {
                    OvDraw d = _draws[i];
                    if (d.Mat == null) continue;
                    m += $"{(m.Length > 0 ? "; " : "")}mesh {i}: shader '{(d.Mat.shader != null ? d.Mat.shader.name : "?")}', colour {(d.Mat.HasProperty(ID_Color) ? d.Mat.GetColor(ID_Color).ToString("F2") : "none")}, intensity {d.Inten:0.###}, copied {d.Cp}";
                }
                Plugin.Log.LogInfo($"LaserMask: night vision on, own laser on top is drawn in the goggles' colour (goggles colour {_nvRaw.ToString("F2")}, intensity {_nvGain:0.##}; laser tint {_nvTint.ToString("F2")}, "
                    + $"brightness x{(NvBright != null ? NvBright.Value : 1f):0.##}; {m})");
            }
            if (_fxLogMsg != null)
            {
                bool blurNow = softK > 0f;
                _fxLogged = true; if (blurNow) _fxBlurLogged = true;
                Plugin.Log.LogInfo($"LaserMask: own laser on top now follows screen effects ({_fxLogMsg}; "
                    + (blurNow ? $"{_fxCopies} copies at {w}x{h}, size {(BlurSize != null ? BlurSize.Value : 0.006f):0.000}, strength {(BlurStrength != null ? BlurStrength.Value : 1f):0.00}, "
                                 + $"copy scale {softK:0.#####} x min(intensity, limit): {(per.Length > 0 ? per : "no copied meshes")})"
                               : "no blur, no copies)"));
                _fxLogMsg = null;
            }
        }

        /// <summary>One view pass of DrawOverlay with the effects applied, from the blocks PrepareFx filled. Only records
        /// command-buffer calls. Sets its own view/projection; leaves (view, proj).</summary>
        static int DrawWithFx(Matrix4x4 view, Matrix4x4 proj, bool afterTurn, float blur, float scale, float grey)
        {
            int copies = Mathf.Clamp(_fxCopies, BlurCopiesMin, BlurCopiesMax);
            float sharpK = scale * (1f - blur), softK = SoftK(blur, scale, copies);
            int n = 0;
            for (int i = 0; i < _draws.Count && i < _fxSharp.Length; i++)
            {
                OvDraw d = _draws[i];
                if (d.AfterTurn != afterTurn || d.M == null || d.Mat == null || _fxSharp[i] == null || _fxSoft[i] == null) continue;
                n++;
            }
            if (n == 0) return 0;
            _ocb.SetViewProjectionMatrices(view, proj);
            if (sharpK > 0.001f)
                for (int i = 0; i < _draws.Count && i < _fxSharp.Length; i++)
                {
                    OvDraw d = _draws[i];
                    if (d.AfterTurn != afterTurn || d.M == null || d.Mat == null) continue;
                    if (_nvNow && !d.Cp) continue;     // night vision: no tinted block for this one, so not drawn
                    _ocb.DrawMesh(d.M, d.X, d.Mat, 0, -1, d.Cp ? _fxSharp[i] : d.B);   // not copied (setting just turned on): as before
                }
            if (softK > 0f)
            {
                float radius = Mathf.Clamp(BlurSize != null ? BlurSize.Value : 0.006f, 0.0001f, 0.1f);
                Vector4 r0 = proj.GetRow(0), r1 = proj.GetRow(1), r3 = proj.GetRow(3);
                for (int k = 0; k < copies; k++)
                {
                    // Shift in NDC = 2 x shift in screen UV: clip.xy += 2 * offset * clip.w.
                    float r = radius * Mathf.Sqrt((k + 0.5f) / copies), a = k * 2.39996323f;
                    Matrix4x4 pk = proj;
                    pk.SetRow(0, r0 + (2f * r * Mathf.Cos(a)) * r3);
                    pk.SetRow(1, r1 + (2f * r * Mathf.Sin(a)) * r3);
                    _ocb.SetViewProjectionMatrices(view, pk);
                    for (int i = 0; i < _draws.Count && i < _fxSoft.Length; i++)
                    {
                        OvDraw d = _draws[i];
                        if (d.AfterTurn != afterTurn || d.M == null || d.Mat == null || !d.Cp) continue;
                        _ocb.DrawMesh(d.M, d.X, d.Mat, 0, -1, _fxSoft[i]);
                    }
                }
                _ocb.SetViewProjectionMatrices(view, proj);
            }
            return n;
        }

        public static void Install()
        {
            try
            {
                if (Overlay != null && OverlayExperimental == null)
                    OverlayExperimental = Overlay.ConfigFile.Bind("Laser", "Laser on top (test)", false,
                        Plugin.Main("Must be on together with Laser on top for it to work. Off by default. Draws your own laser on top of the finished picture. "
                        + "Known limits: the laser shows over bushes, smoke and edges, and gets no glow. With Laser follows screen effects on, it blurs when you are hit and fades in a flash and when you die, "
                        + "but it does not follow blood on the screen, double vision or wobble. Works with night vision (the laser is drawn in the goggles' colour). Not used with thermal or magnified scopes."));
                if (Overlay != null && FollowEffects == null)
                {
                    FollowEffects = Overlay.ConfigFile.Bind("Laser", "Laser follows screen effects", true,
                        Plugin.Main("Works with Laser on top. Your laser blurs when you are hit, fades in a flashbang's flash and when you die, and loses its colour when the picture turns grey. "
                        + "It does not follow blood on the screen, double vision or wobble. Off: the laser stays sharp and bright through every screen effect."));
                    BlurSize = Overlay.ConfigFile.Bind("Advanced: Laser", "Blur size", 0.006f,
                        Plugin.Adv("How far your laser spreads when you are hit, as a share of the screen. Raise it if the laser stays sharper than the blurred picture around it.",
                        new BepInEx.Configuration.AcceptableValueRange<float>(0.001f, 0.03f)));
                    NvOverlay = Overlay.ConfigFile.Bind("Laser", "Laser on top with night vision", true,
                        Plugin.Main("New in 0.7.0. Works with Laser on top and Laser follows screen effects. Keeps your laser on top while night vision goggles are on, drawn in the goggles' colour, so it stays with the gun there too. "
                        + "The goggles' grain does not show on it. Off: with goggles on the game draws the laser itself, and it trails the gun while you turn."));
                    NvBright = Overlay.ConfigFile.Bind("Advanced: Laser", "Night vision laser brightness", 1f,
                        Plugin.Adv("How bright your laser on top is with night vision goggles on. Raise it if it looks thinner or dimmer than the game's own laser under goggles.",
                        new BepInEx.Configuration.AcceptableValueRange<float>(0.2f, 4f)));
                    NvWhite = Overlay.ConfigFile.Bind("Advanced: Laser", "Night vision laser white", 0.5f,
                        Plugin.Adv("How white your laser on top is with night vision goggles on. 0 = the goggles' own green, 1 = pure white.",
                        new BepInEx.Configuration.AcceptableValueRange<float>(0f, 1f)));
                    BlurStrength = Overlay.ConfigFile.Bind("Advanced: Laser", "Blur strength", 1f,
                        Plugin.Adv("How bright your blurred laser is when you are hit. Raise it if the blurred laser looks too faint, lower it if it glows too much.",
                        new BepInEx.Configuration.AcceptableValueRange<float>(0.2f, 4f)));
                }
                if (!_fxSetup && FollowEffects != null && FollowEffects.Value) { _fxSetup = true; try { SetupFx(); } catch (Exception e) { _fxBroken = true; FxWarn("screen effects (" + e.Message + ")"); } }
                try { _light = AccessTools.FieldRefAccess<LaserBeam, Light>("_light"); } catch { _light = null; }
                _lateUpdate = AccessTools.Method(typeof(LaserBeam), "LateUpdate");
                new Harmony(HarmonyId).Patch(AccessTools.Method(typeof(LaserBeam), "LateUpdate"),
                    prefix: new HarmonyMethod(typeof(LaserMask), nameof(Before)),
                    postfix: new HarmonyMethod(typeof(LaserMask), nameof(After)),
                    transpiler: new HarmonyMethod(typeof(LaserMask), nameof(Swap)));
                Plugin.Log.LogInfo("LaserMask: installed, " + _swapped + " laser draw calls can be moved on top of the warp");
            }
            catch (Exception e) { _broken = true; Plugin.Log.LogWarning("LaserMask: not installed (laser will not follow the gun): " + e.Message); }
            if (!_broken) GateForeignPrefixes();
        }

        // ---- other mods' prefixes that draw the laser themselves -------------------------------------------------
        // HarmonyX runs every prefix and skips the original if any of them returns false. A mod whose prefix on
        // LaserBeam.LateUpdate redoes the raycast, calls Graphics.DrawMesh itself and returns false (ODT-EngineFixes'
        // laser optimisation does this for every laser) takes our transpiled body away: nothing is captured for the
        // overlay, and with LaserFollowsGun the beam is drawn twice (before the turn and again in RunDeferred).
        // Such prefixes are found generically (bool prefix, not ours, its IL calls Graphics.DrawMesh) and get a prefix of
        // their own that, for the local player's laser only, skips their body and leaves the game's body to run. Every
        // other laser keeps the other mod's behaviour. NOT RUN IN GAME.
        const string HarmonyId = "local.framewarp.spt.laser";
        const string GateHarmonyId = "local.framewarp.spt.laser.gate";
        static Harmony _gateHarmony;
        static readonly HashSet<System.Reflection.MethodInfo> _gated = new HashSet<System.Reflection.MethodInfo>();
        static readonly HashSet<System.Reflection.MethodInfo> _scanned = new HashSet<System.Reflection.MethodInfo>();
        static int _lastPrefixCount = -1, _gateCountFrame = -1, _gateWorldFrame = -1, _gateWorldId, _gatedFrame = -1, _openByChoiceFrame = -1;
        static bool _gateErrLogged, _foreignSkip, _foreignLogged;

        /// <summary>Cheap re-check from Before: at most once per frame for a new raid (GameWorld), and every 120 frames for
        /// a change in the number of prefixes (load order varies, other mods may patch late).</summary>
        static void LazyGate()
        {
            int f = Time.frameCount;
            if (f == _gateWorldFrame) return;
            _gateWorldFrame = f;
            try
            {
                int id = Singleton<GameWorld>.Instantiated && Singleton<GameWorld>.Instance != null ? Singleton<GameWorld>.Instance.GetInstanceID() : 0;
                if (id != _gateWorldId)
                {
                    _gateWorldId = id;
                    _foreignSkip = false;                // new raid: give the gated path another chance
                    GateForeignPrefixes();
                    _gateCountFrame = f;
                    return;
                }
                if (f - _gateCountFrame < 120 && _gateCountFrame >= 0) return;
                _gateCountFrame = f;
                Patches info = Harmony.GetPatchInfo(_lateUpdate);
                int n = info != null && info.Prefixes != null ? info.Prefixes.Count : 0;
                if (n != _lastPrefixCount) GateForeignPrefixes();
            }
            catch (Exception e) { if (!_gateErrLogged) { _gateErrLogged = true; Plugin.Log.LogWarning("LaserMask: re-check of other mods' laser prefixes failed: " + e.Message); } }
        }

        static void GateForeignPrefixes()
        {
            try
            {
                System.Reflection.MethodInfo target = _lateUpdate ?? AccessTools.Method(typeof(LaserBeam), "LateUpdate");
                if (target == null) return;
                Patches info = Harmony.GetPatchInfo(target);
                _lastPrefixCount = info != null && info.Prefixes != null ? info.Prefixes.Count : 0;
                if (info == null || info.Prefixes == null) return;
                bool gatedNew = false;
                foreach (Patch p in info.Prefixes)
                {
                    System.Reflection.MethodInfo m = p.PatchMethod;
                    if (m == null || p.owner == HarmonyId || p.owner == GateHarmonyId || m.DeclaringType == typeof(LaserMask)) continue;
                    if (!_scanned.Add(m)) continue;      // each foreign prefix is looked at (and logged) once
                    try
                    {
                        if (m.ReturnType != typeof(bool) || !CallsDrawMesh(m)) continue;
                        System.Reflection.ParameterInfo[] ps = m.GetParameters();
                        if (!m.IsStatic || ps.Length == 0 || ps[0].ParameterType != typeof(LaserBeam))
                        {
                            Plugin.Log.LogWarning("LaserMask: " + Describe(p) + " draws lasers itself, but its signature is not the expected (LaserBeam, ...): not gated. "
                                + "Laser on top / Laser follows gun fall back to the strip mask if it skips the game's laser code.");
                            continue;
                        }
                        if (_gateHarmony == null) _gateHarmony = new Harmony(GateHarmonyId);
                        _gateHarmony.Patch(m, prefix: new HarmonyMethod(typeof(LaserMask), nameof(ForeignGate)));
                        _gated.Add(m); gatedNew = true;
                        Plugin.Log.LogInfo("LaserMask: " + Describe(p) + " draws lasers itself; it now leaves your own laser to the game "
                            + "(Laser on top / Laser follows gun keep working), all other lasers unchanged");
                    }
                    catch (Exception e) { Plugin.Log.LogWarning("LaserMask: could not gate " + Describe(p) + ": " + e.Message); }
                }
                if (gatedNew) { _foreignSkip = false; _gatedFrame = Time.frameCount; }
            }
            catch (Exception e) { if (!_gateErrLogged) { _gateErrLogged = true; Plugin.Log.LogWarning("LaserMask: could not inspect other mods' laser prefixes: " + e.Message); } }
        }

        static string Describe(Patch p)
        {
            System.Reflection.MethodInfo m = p.PatchMethod;
            return (m != null ? (m.DeclaringType != null ? m.DeclaringType.FullName + "." : "") + m.Name : "?") + " (owner " + p.owner + ")";
        }

        static System.Reflection.MethodInfo _getOriginal;
        static bool CallsDrawMesh(System.Reflection.MethodInfo m)
        {
            // PatchProcessor.GetOriginalInstructions(MethodBase, ILGenerator = null), called by reflection: the plugin targets
            // netstandard2.1, whose reference set cannot see the ILGenerator type in Harmony's signature at compile time.
            if (_getOriginal == null)
                foreach (System.Reflection.MethodInfo c in typeof(PatchProcessor).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                {
                    if (c.Name != "GetOriginalInstructions") continue;
                    System.Reflection.ParameterInfo[] cp = c.GetParameters();
                    if (cp.Length == 2 && cp[0].ParameterType == typeof(System.Reflection.MethodBase) && !cp[1].ParameterType.IsByRef) { _getOriginal = c; break; }
                }
            if (_getOriginal == null) throw new MissingMethodException("PatchProcessor.GetOriginalInstructions");
            var list = _getOriginal.Invoke(null, new object[] { m, null }) as IEnumerable<CodeInstruction>;
            if (list == null) return false;
            foreach (CodeInstruction ci in list)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is System.Reflection.MethodInfo mi
                    && mi.DeclaringType == typeof(Graphics) && mi.Name == "DrawMesh") return true;
            }
            return false;
        }

        /// <summary>Prefix on another mod's (static) LaserBeam.LateUpdate prefix; __0 is that prefix's LaserBeam argument.
        /// Own laser while Frame Warp is on: skip the other prefix's body and report "run the original" to the chain.</summary>
        static bool ForeignGate(LaserBeam __0, ref bool __result)
        {
            try
            {
                if (_broken || __0 == null || Plugin.Enabled == null || !Plugin.Enabled.Value || !IsOwn(__0)) return true;
                // Only while one of the two features that need the game's own laser code for your laser is switched on
                // (Laser on top with its test switch, Laser follows gun). Otherwise the other mod draws all lasers as it
                // always did; the default strip mask works with either.
                bool onTop = Overlay != null && Overlay.Value && OverlayExperimental != null && OverlayExperimental.Value;
                bool followsGun = AfterLookAhead != null && AfterLookAhead.Value;
                // Left to the other mod by our own choice: its skipping the game's code on this frame is expected and must
                // not pause the two features for the raid (12 Dec raid: both switched off and on again stayed paused).
                if (!onTop && !followsGun) { _openByChoiceFrame = Time.frameCount; return true; }
            }
            catch { return true; }
            __result = true;
            return false;
        }

        static void After(LaserBeam __instance, bool __state, bool __runOriginal)
        {
            if (__state) return;      // held back: nothing was placed in this call, RunDeferred runs it again
            bool captured = _capturing; _capturing = false;
            if (_broken) return;
            try
            {
                if (!IsOwn(__instance)) return;
                if (!__runOriginal)
                {
                    // Another prefix skipped the game's laser code for the own laser: it drew the beam into the scene itself,
                    // so nothing was captured. Record the strip below; while latched, no deferral and no capture.
                    captured = false;
                    if (Plugin.Enabled.Value && Time.frameCount != _gatedFrame && Time.frameCount != _openByChoiceFrame && !_foreignSkip)
                    {
                        _foreignSkip = true;
                        if (!_foreignLogged)
                        {
                            _foreignLogged = true;
                            string owners = "";
                            try
                            {
                                Patches info = Harmony.GetPatchInfo(_lateUpdate);
                                if (info != null && info.Prefixes != null)
                                    foreach (Patch p in info.Prefixes) if (p.owner != HarmonyId) owners += (owners.Length > 0 ? ", " : "") + Describe(p) + (_gated.Contains(p.PatchMethod) ? " [gated]" : "");
                            }
                            catch { }
                            Plugin.Log.LogWarning("LaserMask: another mod's prefix skips the game's code for your own laser (prefixes: " + (owners.Length > 0 ? owners : "?")
                                + "). Laser on top and Laser follows gun are paused for this raid; the strip mask holds the laser instead.");
                        }
                    }
                }
                if (!_ownLogged) { _ownLogged = true; Plugin.Log.LogInfo("LaserMask: own laser found (beam under the local player / hands): strip mask and Glow off now apply to it"); }
                if (HideGlow != null && HideGlow.Value && _light != null && Plugin.Enabled.Value) { Light l = _light(__instance); if (l != null) l.intensity = 0f; }
                int f = Time.frameCount;
                if (f != _frame) { _frame = f; _shots.Clear(); }
                if (captured) return;     // drawn on top after the warp: nothing to hold still
                if (_shots.Count >= 4) return;
                Transform t = __instance.transform; Vector3 fwd = t.forward, a = t.position;
                Shot s; s.A = a; s.Half = Mathf.Clamp(__instance.BeamSize, 0.0005f, 0.02f);
                // Same ray as the game's own (LaserBeam.LateUpdate).
                s.Hit = Physics.Raycast(a + fwd * __instance.RayStart, fwd, out RaycastHit hit, __instance.MaxDistance, __instance.Mask);
                s.B = s.Hit ? hit.point : a + fwd * __instance.MaxDistance;
                _shots.Add(s);
            }
            catch (Exception e) { _broken = true; Plugin.Log.LogWarning("LaserMask: disabled after exception: " + e.Message); }
        }

        /// <summary>Adds this frame's beams and dots to the mask being built. `quad` has corners (0,0)..(1,1) in xy.</summary>
        public static int Draw(CommandBuffer cb, Mesh quad, Material mat, Camera cam)
        {
            LastDrawn = 0;
            if (Enabled == null || !Enabled.Value) return 0;
            if (_broken || _frame != Time.frameCount || _shots.Count == 0 || quad == null || mat == null) return 0;
            Vector3 cp = cam.transform.position, right = cam.transform.right, up = cam.transform.up;
            for (int i = 0; i < _shots.Count; i++)
            {
                Shot s = _shots[i];
                Vector3 ab = s.B - s.A;
                Vector3 side = Vector3.Cross(ab, cp - s.A);
                if (side.sqrMagnitude > 1e-10f)
                {
                    // As wide as the beam itself (the game's BeamSize is its half width) times a margin: whatever the strip
                    // covers besides the beam is background that stands still while the world slides, so keep it thin.
                    float wdt = Mathf.Clamp(2f * s.Half * (StripScale != null ? StripScale.Value : 1.5f), 0.001f, 0.04f);
                    side = side.normalized * wdt;
                    cb.DrawMesh(quad, Basis(s.A - side * 0.5f, ab, side), mat, 0, 0);
                }
                if (s.Hit)
                {
                    // 12 Dec raid: at 1 the dot's glow (bloom, part of the scene picture) reached past the square and slid away
                    // from the dot as a red ring while turning. 2.5 takes the glow along.
                    float r = Mathf.Max(0.005f, (s.B - cp).magnitude * 0.005f) * Mathf.Clamp(DotScale != null ? DotScale.Value : 2.5f, 0.5f, 8f);   // 1 = about 0.3 degrees
                    cb.DrawMesh(quad, Basis(s.B - right * r - up * r, right * (2f * r), up * (2f * r)), mat, 0, 0);
                }
                LastDrawn++;
            }
            return LastDrawn;
        }

        static Matrix4x4 Basis(Vector3 o, Vector3 x, Vector3 y)
        {
            Matrix4x4 m = Matrix4x4.identity;
            m.SetColumn(0, new Vector4(x.x, x.y, x.z, 0f));
            m.SetColumn(1, new Vector4(y.x, y.y, y.z, 0f));
            Vector3 z = Vector3.Cross(x, y).normalized;
            m.SetColumn(2, new Vector4(z.x, z.y, z.z, 0f));
            m.SetColumn(3, new Vector4(o.x, o.y, o.z, 1f));
            return m;
        }
    }
}

// WeaponMask: builds the Frame Warp "Latewarp.NoWarpMask" texture for Escape from Tarkov (SPT 4.1.x, EFT 0.16.9.5).
// Red > 0 = this pixel belongs to something glued to the camera (weapon, arms, scope lens, own legs) and must not be warped.
//
// How:
//  * EFT draws the first-person weapon and arms with the MAIN camera ("FPS Camera"), same projection; the "weapon FOV"
//    is done by scaling the ribcage / hands hierarchy on Z (FirstPersonStrategy), i.e. real geometry. So re-drawing the
//    same Renderers with the camera's own view + un-jittered projection lands on exactly the same pixels.
//  * No shader ships with this file. The mask shader is Unity's built-in "Hidden/Internal-Colored" (plus, for red-dot /
//    holo reticles with Mask/SightGlassSeeThrough, a copy of the game's own collimator material, see TryQueueReticle).
//    Its output is vertexColour * _Color, and meshes may carry any vertex colour, so the mask never depends on it:
//      1. clear the mask to white,
//      2. draw the renderers with Blend Zero Zero  -> covered pixels become exactly 0,
//      3. draw one full-screen quad (own mesh, white vertex colours) with Blend OneMinusDstColor Zero -> invert.
//    Result: covered = 1, everything else = 0.
//  * Drawn at COLOUR resolution (the size of OnRenderImage's src), not at the DLSS render resolution, without jitter.
//  * No scene-depth test: depth is at render resolution and jittered, colour is not, and nothing opaque sits in front
//    of the first-person weapon. Over-masking only leaves a pixel un-warped (same as with Frame Warp off).
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using BSG.CameraEffects;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using UnityEngine;
using UnityEngine.Rendering;
using Unity.Collections;

namespace FrameWarpSpt
{
    public sealed class WeaponMask : IDisposable
    {
        public static ConfigEntry<bool> Enabled, MaskLegs, IncludeTransparent, DebugShow, FlipY, MaskTubes, SelfCheck, SightGlassSeeThrough;
        public static ConfigEntry<float> RefreshSeconds, SelfCheckMaxPercent, TubeMaxPercent;
        /// <summary>0.7.0, Advanced: Gun mask / Gun outline margin (pixels): 0 = no extra draws, exactly as before.</summary>
        public static ConfigEntry<int> OutlineMargin;

        /// <summary>Showcase split screen (set by Plugin): share of the screen width, from the left edge, that is held
        /// unwarped on every frame. 0 = off (the normal mask, unchanged).</summary>
        public static float ShowcaseSplit;

        /// <summary>Call once from Plugin.Awake.</summary>
        public static void BindConfig(ConfigFile cfg)
        {
            Enabled = cfg.Bind("Advanced: Gun mask", "On", true, Plugin.Adv("Keeps your gun, arms and scope lens out of the warp, so they stay fixed on screen."));
            MaskLegs = cfg.Bind("Advanced: Gun mask", "Legs too", true, Plugin.Adv("Also keeps your own legs and feet out of the warp (they turn with the camera)."));
            IncludeTransparent = cfg.Bind("Advanced: Gun mask", "See-through parts too", false, Plugin.Adv("Also keeps see-through parts on the gun out of the warp (glass covers, light cones). Magnified scope lenses are always kept out; red-dot and holo glass follows See through sight glass."));
            SightGlassSeeThrough = cfg.Bind("Advanced: Gun mask", "See through sight glass", true,
                Plugin.Adv("Red-dot and holo sights: the room you see through the glass moves with the rest of the room on extra frames, and only the dot or reticle stays fixed on the gun. " +
                "Off: the whole sight window is held still with the gun (the older way; the view inside the glass then lags behind the room when you turn). Magnified scopes are not affected."));
            DebugShow = cfg.Bind("Advanced: Gun mask", "Show mask", false, Plugin.Adv("Shows the mask on screen instead of the game picture, to check that it lines up."));
            FlipY = cfg.Bind("Advanced: Gun mask", "Flip mask", false, Plugin.Adv("Turns the mask upside down. Use only if Show mask shows the gun mirrored top to bottom."));
            RefreshSeconds = cfg.Bind("Advanced: Gun mask", "Refresh every (s)", 0.5f, Plugin.Adv("How often the list of gun and arm parts is rebuilt."));
            MaskTubes = cfg.Bind("Advanced: Gun mask", "Goggles edge", true, Plugin.Adv("Night vision and thermal goggles: keeps the black area around the eyepieces out of the warp, so its edge does not slide."));
            TubeMaxPercent = cfg.Bind("Advanced: Gun mask", "Goggles edge max (%)", 70f, Plugin.Adv("The goggles area is not kept out if it would cover more than this share of the screen."));
            SelfCheck = cfg.Bind("Advanced: Gun mask", "Self check", true, Plugin.Adv("Measures the mask twice a second. If gun, arms and legs cover more than Self check max for 2 s, the mask turns off for the rest of the raid and a warning is logged."));
            SelfCheckMaxPercent = cfg.Bind("Advanced: Gun mask", "Self check max (%)", 45f, Plugin.Adv("Limit for the self check, in percent of the screen."));
            OutlineMargin = cfg.Bind("Advanced: Gun mask", "Gun outline margin (pixels)", 0, Plugin.Dev("New in 0.7.0, not yet tried in a raid. Grows the held-still area around your gun, arms and scope lens by this many pixels, so the thin gun-coloured line at their edge no longer slides with the world on extra frames. A little of the scene right next to the gun is then held still too. Each pixel draws the gun 4 more times into the mask, which costs some processor and graphics card time. 0 = as before.", new AcceptableValueRange<int>(0, 4)));
        }

        // GlassSubs: bit s = sub-mesh s is transparent glass on a red-dot / holo sight (left out with SightGlassSeeThrough).
        struct Entry { public Renderer R; public int SubMeshes; public bool Forced, Collimator; public ulong GlassSubs; }

        const string ShaderName = "Hidden/Internal-Colored";
        readonly List<Entry> _entries = new List<Entry>(128);
        readonly HashSet<Renderer> _seen = new HashSet<Renderer>();
        readonly HashSet<Renderer> _legs = new HashSet<Renderer>();
        readonly List<Renderer> _scratch = new List<Renderer>(256);
        readonly List<Material> _mats = new List<Material>(8);
        readonly List<OpticSight> _optics = new List<OpticSight>(4);
        readonly List<CollimatorSight> _collimators = new List<CollimatorSight>(4);
        CommandBuffer _cb;
        Material _eraseMat, _invertMat;
        Mesh _quad;
        RenderTexture _rt;
        Player _player;
        object _hands;
        float _nextRefresh;
        bool _shaderMissing, _loggedFirst;

        public RenderTexture Texture => _rt;
        int _maskFrame = -1;
        Material _depthMat;

        /// <summary>Draws this frame's masked renderers (weapon, arms, ...) depth-only into the bound target, so that something
        /// drawn afterwards with a depth test is hidden behind them. Same list as the mask of the same frame, but OPAQUE parts
        /// only: the mask may over-cover, an occluder may not. Collimator glass and transparent sub-meshes (glass covers,
        /// light cones) are skipped, so the laser stays visible through a sight's glass.</summary>
        public int DrawOccluders(CommandBuffer cb, Camera cam)
        {
            if (_maskFrame != Time.frameCount || _eraseMat == null) return 0;
            if (_depthMat == null)
            {
                _depthMat = NewMat(_eraseMat.shader, BlendMode.Zero, BlendMode.One);
                _depthMat.SetInt("_ZWrite", 1);
                _depthMat.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            }
            int camLayers = cam.cullingMask, drawn = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                Renderer r = e.R;
                if (e.Collimator) continue;     // collimator glass: the laser must stay visible through it
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (!e.Forced && r.forceRenderingOff) continue;
                if (r.shadowCastingMode == ShadowCastingMode.ShadowsOnly) continue;
                if ((camLayers & (1 << r.gameObject.layer)) == 0) continue;
                // Scope lenses (forced) stay as occluders when their material is opaque: LaserMask does not capture while
                // aiming through a magnified optic, so any lens here is an un-aimed one the laser passes behind.
                r.GetSharedMaterials(_mats);
                int subs = 0;
                // Sub-mesh i is drawn with material i; sub-meshes without a material are not drawn by Unity either.
                for (int sm = 0; sm < e.SubMeshes && sm < _mats.Count; sm++)
                {
                    Material m = _mats[sm];
                    if (m == null || m.renderQueue > 2500) continue;
                    cb.DrawRenderer(r, _depthMat, sm, 0);
                    subs++;
                }
                _mats.Clear();
                if (subs > 0) drawn++;
            }
            return drawn;
        }
        /// <summary>Renderers drawn into the mask on the last Render call.</summary>
        public int LastDrawn { get; private set; }
        public Action<string> Log;

        bool EnsureResources(int w, int h)
        {
            if (_shaderMissing) return false;
            if (_eraseMat == null)
            {
                Shader sh = Shader.Find(ShaderName);
                if (sh == null) { _shaderMissing = true; Log?.Invoke("WeaponMask: shader " + ShaderName + " not found, no mask"); return false; }
                _eraseMat = NewMat(sh, BlendMode.Zero, BlendMode.Zero);
                _invertMat = NewMat(sh, BlendMode.OneMinusDstColor, BlendMode.Zero);
                _quad = new Mesh { name = "FW_MaskQuad", hideFlags = HideFlags.HideAndDontSave };
                _quad.vertices = new[] { new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 0, 0) };
                _quad.colors = new[] { Color.white, Color.white, Color.white, Color.white };
                _quad.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                _quad.UploadMeshData(true);
                _cb = new CommandBuffer { name = "FrameWarp NoWarpMask" };
            }
            if (_rt == null || _rt.width != w || _rt.height != h || !_rt.IsCreated())
            {
                ReleaseRt();
                // R8_UNORM is the only format the native side takes for this input (it drops any other mask without a word,
                // while everything here would go on saying that a mask exists). No R8: no mask, said once.
                if (!SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.R8))
                {
                    if (!_noR8Logged) { _noR8Logged = true; Log?.Invoke("WeaponMask: this graphics card has no single-channel (R8) render texture; the gun mask stays off"); }
                    return false;
                }
                RenderTextureFormat fmt = RenderTextureFormat.R8;
                _rt = new RenderTexture(w, h, 0, fmt, RenderTextureReadWrite.Linear)
                {
                    name = "FW_NoWarpMask", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                    useMipMap = false, autoGenerateMips = false, antiAliasing = 1
                };
                if (!_rt.Create()) { ReleaseRt(); Log?.Invoke("WeaponMask: could not create the mask render texture"); return false; }
                Log?.Invoke($"WeaponMask: mask {w}x{h} {fmt}");
            }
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

        static Player LocalPlayer()
        {
            if (!Singleton<GameWorld>.Instantiated) return null;
            GameWorld gw = Singleton<GameWorld>.Instance;
            return gw != null ? gw.MainPlayer : null;
        }

        static int SubMeshCount(Renderer r)
        {
            Mesh m = null;
            if (r is SkinnedMeshRenderer smr) m = smr.sharedMesh;
            else if (r is MeshRenderer) { var mf = r.GetComponent<MeshFilter>(); if (mf != null) m = mf.sharedMesh; }
            return m != null ? m.subMeshCount : 0;
        }

        void Add(Renderer r, bool force, bool collimator = false)
        {
            if (r == null || !_seen.Add(r)) return;
            // Particles, trails and lines (muzzle flash, smoke, laser beams) are world effects: never mask them.
            if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) return;
            if (!force)
            {
                if (!MaskLegs.Value && _legs.Contains(r)) return;
                if (!IncludeTransparent.Value)
                {
                    // Keep the renderer if ANY of its materials is opaque: a weapon part whose first slot is glass
                    // would otherwise drop out whole. Its transparent sub-meshes are then masked too (over-masking is safe).
                    r.GetSharedMaterials(_mats);
                    bool anyOpaque = false;
                    foreach (Material mat in _mats) if (mat != null && mat.renderQueue <= 2500) { anyOpaque = true; break; }
                    _mats.Clear();
                    if (!anyOpaque) return;
                }
            }
            int n = SubMeshCount(r);
            if (n <= 0) return;
            ulong glass = 0;
            if (!force && _sightRoots.Count > 0 && UnderSight(r.transform))
            {
                // Part of a red-dot / holo sight (housing, glass pane): its transparent sub-meshes are the see-through glass.
                r.GetSharedMaterials(_mats);
                for (int s = 0; s < n && s < _mats.Count && s < 64; s++)
                    if (_mats[s] != null && _mats[s].renderQueue > 2500) glass |= 1UL << s;
                _mats.Clear();
            }
            _entries.Add(new Entry { R = r, SubMeshes = n, Forced = force, Collimator = collimator, GlassSubs = glass });
        }

        // Roots of the sights that carry a CollimatorSight: the sight mod's own object, which holds ScopePrefabCache
        // (ProceduralWeaponAnimation puts it on the mod slot bone's first child; CameraManager finds it with
        // GetComponentInParent<ScopePrefabCache>() from the sight). Rebuilt in Refresh.
        readonly List<Transform> _sightRoots = new List<Transform>(4);
        bool _loggedNoSightRoot;

        bool UnderSight(Transform t)
        {
            for (int i = 0; i < _sightRoots.Count; i++) if (_sightRoots[i] != null && t.IsChildOf(_sightRoots[i])) return true;
            return false;
        }

        void AddCollimators(GameObject root)
        {
            root.GetComponentsInChildren(false, _collimators);
            foreach (CollimatorSight c in _collimators)
            {
                Add(c.CollimatorMeshRenderer, true, true);
                // Before the weapon renderers are added: Add marks the glass sub-meshes of everything under these roots.
                ScopePrefabCache spc = c.GetComponentInParent<ScopePrefabCache>();
                if (spc != null) { if (!_sightRoots.Contains(spc.transform)) _sightRoots.Add(spc.transform); }
                else if (!_loggedNoSightRoot)
                {
                    // No sight root known: that sight's housing glass (if any) stays masked as before.
                    _loggedNoSightRoot = true;
                    Log?.Invoke("WeaponMask: collimator " + c.name + " has no ScopePrefabCache above it: its housing glass stays masked");
                }
            }
            _collimators.Clear();
        }

        void Refresh(Player p)
        {
            _entries.Clear(); _seen.Clear(); _legs.Clear(); _sightRoots.Clear();
            PlayerBody body = p.PlayerBody;
            if (body != null && body.BodySkins != null && body.BodySkins.TryGetValue(EBodyModelPart.Feet, out var feet) && feet != null)
                foreach (Renderer r in feet.GetRenderers()) if (r != null) _legs.Add(r);

            // Scope lenses (their picture comes from the optic camera): always masked. Collimator glass: reticle only with
            // Mask/SightGlassSeeThrough (see TryQueueReticle), else the whole glass.
            p.GetComponentsInChildren(false, _optics);
            foreach (OpticSight o in _optics) Add(o.LensRenderer, true);
            Player.AbstractHandsController hc = p.HandsController;
            GameObject go = hc != null ? hc.ControllerGameObject : null;
            AddCollimators(p.gameObject);
            // The weapon object is not always parented to the player: its sights too (Add and the roots de-duplicate).
            if (go != null && !go.transform.IsChildOf(((Component)p).transform)) AddCollimators(go);

            // Allow-list only. Scanning everything under the player also picked up head gear (helmet, visor, straps):
            // EFT does not mark all of it ShadowsOnly, and drawn from inside it covered half the screen (seen in game).
            // 1. arms and hands, 2. own legs/feet, 3. the weapon with its attachments (the hands controller's object).
            if (body != null && body.BodySkins != null)
            {
                if (body.BodySkins.TryGetValue(EBodyModelPart.Hands, out var arms) && arms != null)
                    foreach (Renderer r in arms.GetRenderers()) Add(r, false);
                if (MaskLegs.Value) foreach (Renderer r in _legs) Add(r, false);
            }
            if (go != null)
            {
                go.GetComponentsInChildren(false, _scratch);
                foreach (Renderer r in _scratch) Add(r, false);
            }
            _scratch.Clear(); _optics.Clear(); _collimators.Clear();
        }

        // ---- extras drawn every frame: the aimed optic's lens and the active collimator
        // glass, which the game sets forceRenderingOff on and draws itself after the upscale ----
        readonly List<Renderer> _extras = new List<Renderer>(2);
        Renderer _activeDot;    // this frame's active collimator (SSAA.GetCollimatorRenderer), kept apart from the lens

        void CollectExtras()
        {
            _extras.Clear();
            _activeDot = null;
            try
            {
                CameraManager cm = CameraManager.instance;     // the field: the Instance property would create one
                if (cm == null) return;
                OpticSight os = cm.OpticCameraManager != null ? cm.OpticCameraManager.CurrentOpticSight : null;
                if (os != null && os.LensRenderer != null) _extras.Add(os.LensRenderer);
                // May also be in _entries: drawing twice with Blend Zero Zero is harmless; the reticle path de-duplicates.
                _activeDot = cm.SSAA != null ? cm.SSAA.GetCollimatorRenderer() : null;
            }
            catch (Exception e) { if (!_extrasFailed) { _extrasFailed = true; Log?.Invoke("WeaponMask: optic/collimator lookup failed: " + e.Message); } }
        }
        bool _extrasFailed;

        // ---- see-through collimator glass: mask the reticle pixels only (Mask/SightGlassSeeThrough) ----
        // The collimator mesh (CollimatorSight.CollimatorMeshRenderer) covers the whole sight window, but its shader
        // ("CW FX/Collimator") only puts the reticle on screen: the game draws it with its own material straight over the
        // upscaled colour (SSAAPropagator.FillCommandBuffer: DrawRenderer(_collimatorRenderer, _collimatorMaterial), all
        // passes), so everything else on the quad must leave the picture unchanged. Drawing the mesh with the plain mask
        // material therefore freezes the whole window. The game builds its own reticle-only mask the same way as here
        // (ScopeMaskRenderer.DrawActiveCollimator): a second material on the collimator's own shader, properties copied
        // from the sight's material, _Color overridden (it uses green for the G channel of _ScopeMask; we use white).
        // It is drawn FIRST, onto a 0 background (before any erase), then inverted twice around the erase: whether the shader
        // blends additively or by alpha, red ends up > 0 only where it outputs the reticle, and its blend can never lower
        // a weapon / lens / housing pixel, because those are erased after it. Any failure falls back to the full-glass erase.
        // Transparent sub-meshes of the sight's own renderers (housing glass pane, Entry.GlassSubs) are left out too.
        static readonly int ColorId = Shader.PropertyToID("_Color");
        readonly Dictionary<Material, Material> _reticleMats = new Dictionary<Material, Material>();   // source -> our copy
        readonly List<Renderer> _reticles = new List<Renderer>(4);
        readonly HashSet<Shader> _reticleLogged = new HashSet<Shader>();
        bool _reticleBroken;

        /// <summary>Queues r for the reticle-only pass. False = cannot (caller erases the whole glass as before).</summary>
        bool TryQueueReticle(Renderer r)
        {
            if (_reticleBroken) return false;
            if (_reticles.Contains(r)) return true;
            try
            {
                // sharedMaterial, never .material: the propagator has already given the active sight its own instance
                // (SSAAPropagator.SetLensCollimator), and .material on another sight would leak a new instance.
                Material src = r.sharedMaterial;
                if (src == null || src.shader == null) { ReticleFail("collimator " + r.name + " has no material/shader"); return false; }
                if (!src.HasProperty(ColorId)) { ReticleFail("shader " + src.shader.name + " has no _Color"); return false; }
                if (!_reticleMats.TryGetValue(src, out Material m) || m == null || m.shader != src.shader)
                {
                    if (m != null) UnityEngine.Object.Destroy(m);
                    m = new Material(src.shader) { name = "FW_ReticleMask", hideFlags = HideFlags.HideAndDontSave };
                    _reticleMats[src] = m;
                    if (_reticleMats.Count > 32) PruneReticleMats();
                }
                // Every frame: the game may change the sight material's values (brightness, mode) at any time.
                m.CopyPropertiesFromMaterial(src);
                m.SetColor(ColorId, Color.white);
                if (_reticleLogged.Add(src.shader))
                {
                    string[] tex = src.GetTexturePropertyNames();
                    Log?.Invoke($"WeaponMask: sight glass see-through: reticle-only mask with shader '{src.shader.name}' (queue {src.renderQueue}, passes {src.passCount}, textures [{string.Join(", ", tex)}])");
                }
                _reticles.Add(r);
                return true;
            }
            catch (Exception e) { ReticleFail("exception: " + e.Message); return false; }
        }

        void ReticleFail(string why)
        {
            _reticleBroken = true;
            Log?.Invoke("WeaponMask: sight glass see-through not possible (" + why + "): red-dot / holo glass is fully masked again (old behaviour)");
        }

        void PruneReticleMats()
        {
            // Sight materials die with their weapon (raid end, weapon swap): drop our copies of those.
            var dead = new List<KeyValuePair<Material, Material>>();
            foreach (var kv in _reticleMats) if (kv.Key == null) dead.Add(kv);
            foreach (var kv in dead) { if (kv.Value != null) UnityEngine.Object.Destroy(kv.Value); _reticleMats.Remove(kv.Key); }
        }

        /// <summary>Same visibility tests for every mask draw of an entry. Forced entries (lenses, collimator glass) skip the
        /// forceRenderingOff test: the game sets it on the active collimator and draws it itself after the upscale.</summary>
        static bool Visible(Entry e, int camLayers)
        {
            Renderer r = e.R;
            if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) return false;
            if (!e.Forced && r.forceRenderingOff) return false;
            // In first person EFT keeps torso, head and worn gear as shadow casters only (PlayerBody.UpdatePlayerRenders,
            // Dress.AdjustShadowMode). CommandBuffer.DrawRenderer would draw them anyway, so skip them here.
            if (r.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return false;
            // DrawRenderer also ignores the camera's culling mask (player, arms and weapon are on layer "Player").
            return (camLayers & (1 << r.gameObject.layer)) != 0;
        }

        // ---- goggles tube mask (BSG.CameraEffects.TextureMask on the FPS camera) ----
        // The game blits the scene through TextureMask's material; blitting WHITE through the same material gives the
        // tube picture itself (white where the scene shows, the mask colour around it) whatever the shader formula is.
        // It only changes when the goggles, the texture or the screen change, so it is built rarely: a small render,
        // read back asynchronously, thresholded on the CPU into "keep" (white) / "opaque" (black). That texture then
        // replaces the white clear of the mask, so after the final invert the opaque area reads 1 (no warp).
        TextureMask _tm; Camera _tmCam;
        string _tubeKey, _tubePendingKey;
        static bool _noR8Logged;
        float _builtCoverage; string _builtStatus = "no goggles";   // result of the last build, valid for _tubeKey
        Texture2D _tubeTex; bool _tubeReady;
        RenderTexture _tubeRt;
        public float TubeCoverage { get; private set; }   // share of the screen the tube mask adds (0 when not used)
        public string TubeStatus { get; private set; } = "no goggles";
        const int TubeW = 320;

        Texture2D TubeTexture(Camera cam, int w, int h)
        {
            if (!MaskTubes.Value) { TubeStatus = "off"; return null; }
            // 0.7.0 fix: the goggle rim is held back this frame and drawn after the warp (Advanced: Screen effects / Redraw
            // goggle rim after warp), so the picture being warped has no rim in it. Keeping its area out of the warp would only
            // leave a no-warp hole inside the eyepieces. The built tube picture is kept for when the redraw stops.
            if (OverlayRedraw.NightVisionRimHeldThisFrame) { TubeStatus = "goggle rim drawn after the warp: edge not kept out"; TubeCoverage = 0f; return null; }
            if (cam != _tmCam) { _tmCam = cam; _tm = cam.GetComponent<TextureMask>(); _tubeKey = null; _tubeReady = false; }
            if (_tm == null || !_tm.enabled || _tm.Mask == null) { TubeStatus = _tm == null ? "no TextureMask on camera" : "no goggles"; TubeCoverage = 0f; return null; }
            Color c = _tm.Color;
            string key = $"{_tm.Mask.GetInstanceID()}|{_tm.Size:F3}|{_tm.Stretch}|{c.r:F2},{c.g:F2},{c.b:F2}|{w}x{h}";
            if (key != _tubeKey && key != _tubePendingKey) RequestTube(key, w, h);
            if (key == _tubeKey)
            {
                TubeStatus = _builtStatus; TubeCoverage = _tubeReady ? _builtCoverage : 0f;
                return _tubeReady ? _tubeTex : null;
            }
            TubeStatus = "goggles: building"; TubeCoverage = 0f;
            return null;   // building: no tube mask for a few frames
        }

        void RequestTube(string key, int w, int h)
        {
            _tubePendingKey = key;
            int tw = TubeW, th = Mathf.Max(1, Mathf.RoundToInt(TubeW * (float)h / w));
            if (_tubeRt == null || _tubeRt.width != tw || _tubeRt.height != th)
            {
                if (_tubeRt != null) { _tubeRt.Release(); UnityEngine.Object.Destroy(_tubeRt); }
                _tubeRt = new RenderTexture(tw, th, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "FW_TubeProbe" };
                _tubeRt.Create();
            }
            Material m = _tm.GetMaterial();
            _tm.ApplySettings();    // same uniforms the game uses (it calls this from OnEnable / OnValidate)
            RenderTexture active = RenderTexture.active;
            Graphics.Blit(Texture2D.whiteTexture, _tubeRt, m);
            RenderTexture.active = active;
            AsyncGPUReadback.Request(_tubeRt, 0, TextureFormat.RGBA32, req => OnTubeReadback(req, key, tw, th));
        }

        void OnTubeReadback(AsyncGPUReadbackRequest req, string key, int tw, int th)
        {
            if (_disposed || key != _tubePendingKey) return;
            _tubePendingKey = null;
            if (req.hasError) { _builtStatus = "goggles: readback failed"; _tubeKey = key; _tubeReady = false; return; }
            NativeArray<Color32> px = req.GetData<Color32>();
            if (_tubeTex == null || _tubeTex.width != tw || _tubeTex.height != th)
            {
                if (_tubeTex != null) UnityEngine.Object.Destroy(_tubeTex);
                _tubeTex = new Texture2D(tw, th, TextureFormat.RGBA32, false, true) { name = "FW_TubeMask", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            }
            var outPx = new Color32[tw * th];
            int opaque = 0;
            for (int i = 0; i < outPx.Length; i++)
            {
                Color32 q = px[i];
                // Opaque = what was white came out dark: the tube's surround. Thin scratches / soft gradients stay warped.
                bool dark = q.r * 0.299f + q.g * 0.587f + q.b * 0.114f < 64f;
                if (dark) opaque++;
                byte v = dark ? (byte)0 : (byte)255;
                outPx[i] = new Color32(v, v, v, 255);
            }
            _tubeTex.SetPixels32(outPx);
            _tubeTex.Apply(false, false);
            float cov = (float)opaque / outPx.Length;
            _tubeKey = key;
            _builtCoverage = cov;
            if (cov * 100f > TubeMaxPercent.Value) { _tubeReady = false; _builtStatus = $"goggles area {cov * 100f:F0} % > limit, not masked"; }
            else if (opaque == 0) { _tubeReady = false; _builtStatus = "goggles: nothing opaque"; }
            else { _tubeReady = true; _builtStatus = $"goggles area {cov * 100f:F0} % masked"; }
            Log?.Invoke("WeaponMask: " + _builtStatus + " (" + key + ")");
        }

        // ---- self check: coverage of the finished mask, read back twice a second ----
        RenderTexture _probe; float _nextProbe, _overSince = -1f; bool _probePending, _loggedCoverage, _disposed;
        public bool DisabledForRaid { get; private set; }
        public float Coverage { get; private set; } = -1f;       // whole mask, 0..1 (-1 = not measured yet)
        public float GeometryCoverage { get; private set; } = -1f; // without the goggles area
        Player _raidPlayer;

        void ScheduleProbe()
        {
            if (!SelfCheck.Value || _probePending || Time.unscaledTime < _nextProbe) return;
            _nextProbe = Time.unscaledTime + 0.5f;
            if (_probe == null) { _probe = new RenderTexture(192, 108, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "FW_MaskProbe", filterMode = FilterMode.Point }; _probe.Create(); }
            RenderTexture active = RenderTexture.active;
            Graphics.Blit(_rt, _probe);     // point-sampled grid of the mask
            RenderTexture.active = active;
            float tube = _tubeUsedThisFrame ? TubeCoverage : 0f;
            float split = ShowcaseSplit;    // captured: the readback arrives frames later
            _probePending = true;
            AsyncGPUReadback.Request(_probe, 0, TextureFormat.RGBA32, req => OnProbe(req, tube, split));
        }

        float _probeSplitSeen;

        void OnProbe(AsyncGPUReadbackRequest req, float tube, float split)
        {
            _probePending = false;
            if (_disposed || req.hasError) return;
            NativeArray<Color32> px = req.GetData<Color32>();
            int on = 0;
            for (int i = 0; i < px.Length; i++) if (px[i].r > 0) on++;
            Coverage = px.Length > 0 ? (float)on / px.Length : 0f;
            if (split != _probeSplitSeen) { _probeSplitSeen = split; _overSince = -1f; }
            if (split > 0f)
            {
                // Showcase: the held left part is not weapon. Count only the masked pixels right of the split, but as a share
                // of the WHOLE screen (as without the split): a share of the right part alone would roughly double for a
                // weapon that sits right of centre and could trip the self check, switching the mask off for the raid.
                int pw = _probe != null ? _probe.width : 192, x0 = Mathf.Clamp(Mathf.CeilToInt(split * pw), 0, pw - 1);
                int onR = 0;
                for (int i = 0; i < px.Length; i++) { if (i % pw < x0) continue; if (px[i].r > 0) onR++; }
                GeometryCoverage = Mathf.Max(0f, (px.Length > 0 ? (float)onR / px.Length : 0f) - tube);
            }
            else GeometryCoverage = Mathf.Max(0f, Coverage - tube);
            if (!_loggedCoverage)
            {
                _loggedCoverage = true;
                Log?.Invoke($"WeaponMask: self check: mask covers {Coverage * 100f:F1} % of the screen (weapon/arms/legs {GeometryCoverage * 100f:F1} %, goggles {tube * 100f:F1} %)");
            }
            if (GeometryCoverage * 100f > SelfCheckMaxPercent.Value)
            {
                if (_overSince < 0f) _overSince = Time.unscaledTime;
                else if (Time.unscaledTime - _overSince >= 2f && !DisabledForRaid)
                {
                    DisabledForRaid = true;
                    Plugin.Log.LogWarning($"WeaponMask: the mask covered {GeometryCoverage * 100f:F0} % of the screen for 2 s (limit {SelfCheckMaxPercent.Value:F0} %): mask OFF for the rest of this raid. Something other than weapon/arms/legs is being drawn into it; please report with Advanced: Gun mask / Show mask screenshots.");
                }
            }
            else _overSince = -1f;
        }
        bool _tubeUsedThisFrame, _tubesBroken, _probeBroken;

        /// <summary>
        /// Draws the mask for this frame. Call from OnRenderImage of the main camera, before the colour/depth blits.
        /// Returns the mask texture (w x h, red 1 = do not warp), or null when there is nothing to mask
        /// (no local player, third person, feature off, shader missing, self check tripped): then pass a null mask.
        /// flipV: the colour handed to the runtime is flipped vertically (WarpHook's `flip`); screen-space layers follow it.
        /// </summary>
        public RenderTexture Render(Camera cam, int w, int h, bool flipV = false)
        {
            LastDrawn = 0;
            if (Enabled == null || !Enabled.Value || cam == null || w <= 0 || h <= 0) return null;
            Player p = LocalPlayer();
            if (p == null || p.PointOfView != EPointOfView.FirstPerson) return null;
            if (!ReferenceEquals(p, _raidPlayer))
            {
                // New raid (or new player object): the self check starts over.
                _raidPlayer = p; DisabledForRaid = false; _loggedCoverage = false; _overSince = -1f; Coverage = GeometryCoverage = -1f;
            }
            if (DisabledForRaid) return null;
            if (!EnsureResources(w, h)) return null;

            object hands = p.HandsController;
            if (p != _player || !ReferenceEquals(hands, _hands) || Time.unscaledTime >= _nextRefresh)
            {
                _player = p; _hands = hands;
                _nextRefresh = Time.unscaledTime + Mathf.Max(0.05f, RefreshSeconds.Value);
                Refresh(p);
            }
            CollectExtras();
            Texture2D tube = null;
            if (!_tubesBroken)
            {
                try { tube = TubeTexture(cam, w, h); }
                catch (Exception e) { _tubesBroken = true; TubeStatus = "error"; Log?.Invoke("WeaponMask: goggles mask disabled after exception: " + e); }
            }
            _tubeUsedThisFrame = tube != null;

            // Raw (non-GPU) projection: Unity converts it for the bound target, as it does for the camera itself.
            Matrix4x4 proj = cam.nonJitteredProjectionMatrix;
            if (FlipY.Value) proj.SetRow(1, -proj.GetRow(1));   // culling is off, so the reversed winding does not matter
            Matrix4x4 screenProj = Matrix4x4.Ortho(0f, 1f, 0f, 1f, -1f, 1f);
            int camLayers = cam.cullingMask;
            int drawn = 0;

            // Red-dot / holo reticles (Mask/SightGlassSeeThrough, read live every frame so it can be flipped in the F12 menu
            // mid-raid). Queued before anything is recorded: a failure on any sight puts every glass back to the full
            // erase (old behaviour) from this same frame on.
            bool seeThrough = SightGlassSeeThrough != null && SightGlassSeeThrough.Value && !_reticleBroken;
            _reticles.Clear();
            if (seeThrough)
            {
                for (int i = 0; i < _entries.Count; i++)
                    if (_entries[i].Collimator && Visible(_entries[i], camLayers)) TryQueueReticle(_entries[i].R);
                // Active red dot / holo (forceRenderingOff, drawn by the game after the upscale); may also be in _entries.
                Renderer ad = _activeDot;
                if (ad != null && ad.enabled && ad.gameObject.activeInHierarchy) TryQueueReticle(ad);
                if (_reticleBroken) { _reticles.Clear(); seeThrough = false; }
            }
            drawn += _reticles.Count;

            _cb.Clear();
            _cb.SetRenderTarget(_rt);
            // Explicit full viewport: this runs inside the camera's render, whose rect is (0,0,ratio,ratio) under DLSS/FSR.
            _cb.SetViewport(new Rect(0, 0, w, h));
            _cb.ClearRenderTarget(false, true, Color.white);
            if (tube != null)
            {
                // Tube picture (white = scene visible) instead of the white clear; in the colour's orientation.
                if (flipV) _cb.Blit(tube, _rt, new Vector2(1f, -1f), new Vector2(0f, 1f)); else _cb.Blit(tube, _rt);
                _cb.SetRenderTarget(_rt);
                _cb.SetViewport(new Rect(0, 0, w, h));
            }
            if (_reticles.Count > 0)
            {
                // Reticles first, onto 0, so their unknown blend (alpha or additive) can never lower a pixel that the erase
                // below covers (weapon, housing, magnifier lens): those are set after this and end at exactly 1.
                //   invert: scene 1 -> 0 (goggles surround 0 -> 1)
                //   reticle: 0 -> v > 0 only where the collimator shader shows the mark (sub-mesh 0, all passes, its own
                //            blend, as SSAAPropagator draws it)
                //   invert: v -> 1 - v, everything else back to 1 (goggles surround 0), i.e. the usual starting point;
                //   erase + final invert below: covered -> 1, reticle -> v, rest -> 0.
                // Only the goggles surround can be lowered where a reticle overlaps it (the mark is then hidden anyway).
                _cb.SetViewProjectionMatrices(Matrix4x4.identity, screenProj);
                _cb.DrawMesh(_quad, Matrix4x4.identity, _invertMat, 0, 0);
                _cb.SetViewProjectionMatrices(cam.worldToCameraMatrix, proj);
                for (int i = 0; i < _reticles.Count; i++)
                {
                    Renderer r = _reticles[i];
                    Material src = r != null ? r.sharedMaterial : null;
                    if (src != null && _reticleMats.TryGetValue(src, out Material m) && m != null) _cb.DrawRenderer(r, m, 0, -1);
                }
                _cb.SetViewProjectionMatrices(Matrix4x4.identity, screenProj);
                _cb.DrawMesh(_quad, Matrix4x4.identity, _invertMat, 0, 0);
            }
            _cb.SetViewProjectionMatrices(cam.worldToCameraMatrix, proj);
            // Gun outline margin (0.7.0): the erase draws below run again with the picture shifted by 1..N pixels left, right,
            // up and down (clip-space shift, as LaserMask's blur copies do). The union of the shifted erases grows the masked
            // area by N pixels (a plus-shaped max filter) without a texture pass: no shader beyond Internal-Colored is needed.
            // Reticles, the laser strip, the goggles area and the showcase split are not grown. 0: one pass, as before.
            int margin = OutlineMargin != null ? Mathf.Clamp(OutlineMargin.Value, 0, 4) : 0;
            int passes = 1 + 4 * margin;
            Vector4 pr0 = proj.GetRow(0), pr1 = proj.GetRow(1), pr3 = proj.GetRow(3);
            for (int pass = 0; pass < passes; pass++)
            {
                if (pass > 0)
                {
                    int k = (pass - 1) / 4 + 1, dir = (pass - 1) % 4;
                    float sx = dir == 0 ? k : dir == 1 ? -k : 0f, sy = dir == 2 ? k : dir == 3 ? -k : 0f;
                    Matrix4x4 pk = proj;
                    pk.SetRow(0, pr0 + (2f * sx / w) * pr3);     // NDC shift of sx pixels: clip.x += 2 sx / w * clip.w
                    pk.SetRow(1, pr1 + (2f * sy / h) * pr3);
                    _cb.SetViewProjectionMatrices(cam.worldToCameraMatrix, pk);
                }
                bool count = pass == 0;
                for (int i = 0; i < _entries.Count; i++)
                {
                    Entry e = _entries[i];
                    Renderer r = e.R;
                    // The aimed lens / active dot are also drawn below without any test (_extras, dot); the tests stay here so
                    // that e.g. a slung weapon's sight is not masked.
                    if (!Visible(e, camLayers)) continue;
                    if (e.Collimator && _reticles.Contains(r)) continue;   // reticle only, drawn above
                    // Red-dot / holo sight part: its transparent sub-meshes (glass pane) stay out of the mask with the setting on.
                    ulong skip = seeThrough ? e.GlassSubs : 0UL;
                    bool any = false;
                    for (int s = 0; s < e.SubMeshes; s++)
                    {
                        if (s < 64 && (skip & (1UL << s)) != 0) continue;
                        _cb.DrawRenderer(r, _eraseMat, s, 0);
                        any = true;
                    }
                    if (any && count) drawn++;
                }
                for (int i = 0; i < _extras.Count; i++)
                {
                    Renderer r = _extras[i];
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    int n = SubMeshCount(r);
                    for (int s = 0; s < n; s++) _cb.DrawRenderer(r, _eraseMat, s, 0);
                    if (n > 0 && count) drawn++;
                }
                // Active red dot / holo not handled as a reticle (setting off, or a fallback): the whole glass, as before.
                Renderer dot = _activeDot;
                if (dot != null && dot.enabled && dot.gameObject.activeInHierarchy && !_reticles.Contains(dot))
                {
                    int n = SubMeshCount(dot);
                    for (int s = 0; s < n; s++) _cb.DrawRenderer(dot, _eraseMat, s, 0);
                    if (n > 0 && count) drawn++;
                }
            }
            if (passes > 1) _cb.SetViewProjectionMatrices(cam.worldToCameraMatrix, proj);   // the laser strip uses the unshifted view
            drawn += LaserMask.Draw(_cb, _quad, _eraseMat, cam);
            // Final invert; also leaves neutral matrices behind, as before, for whatever draws next (SSAAImpl's final blit).
            _cb.SetViewProjectionMatrices(Matrix4x4.identity, screenProj);
            float split = ShowcaseSplit;
            if (split > 0f)
            {
                // Showcase: the left part of the screen, full height, erased like the weapon (0 here -> 1 after the invert
                // below = copied unwarped on every frame). Snapped to a whole pixel column; vertical flip does not matter.
                split = Mathf.Clamp01(Mathf.Round(split * w) / w);
                _cb.DrawMesh(_quad, Matrix4x4.Scale(new Vector3(split, 1f, 1f)), _eraseMat, 0, 0);
            }
            _cb.DrawMesh(_quad, Matrix4x4.identity, _invertMat, 0, 0);
            Graphics.ExecuteCommandBuffer(_cb);
            _maskFrame = Time.frameCount;
            LastDrawn = drawn;
            if (!_loggedFirst) { _loggedFirst = true; Log?.Invoke($"WeaponMask: first mask, {drawn} of {_entries.Count} renderers drawn"); }
            if (!_probeBroken)
            {
                try { ScheduleProbe(); } catch (Exception e) { _probeBroken = true; Log?.Invoke("WeaponMask: self check disabled after exception: " + e); }
            }
            return _rt;
        }

        // Keep tracking and self-check state across a settings toggle.
        internal void ReleaseRt()
        {
            if (_rt != null && _cb != null) _cb.Clear();
            if (_rt != null) { _rt.Release(); UnityEngine.Object.Destroy(_rt); _rt = null; }
        }

        public void Dispose()
        {
            _disposed = true;
            ReleaseRt();
            if (_tubeRt != null) { _tubeRt.Release(); UnityEngine.Object.Destroy(_tubeRt); _tubeRt = null; }
            if (_probe != null) { _probe.Release(); UnityEngine.Object.Destroy(_probe); _probe = null; }
            if (_tubeTex != null) { UnityEngine.Object.Destroy(_tubeTex); _tubeTex = null; }
            if (_cb != null) { _cb.Release(); _cb = null; }
            if (_eraseMat != null) UnityEngine.Object.Destroy(_eraseMat);
            if (_invertMat != null) UnityEngine.Object.Destroy(_invertMat);
            if (_quad != null) UnityEngine.Object.Destroy(_quad);
            foreach (Material m in _reticleMats.Values) if (m != null) UnityEngine.Object.Destroy(m);
            _reticleMats.Clear(); _reticles.Clear(); _activeDot = null;
            _eraseMat = _invertMat = null; _quad = null;
            _entries.Clear(); _seen.Clear(); _legs.Clear(); _sightRoots.Clear(); _player = null; _hands = null;
        }
    }
}

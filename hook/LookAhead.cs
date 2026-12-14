// LookAhead: render each game frame from a camera pose turned AHEAD by the mouse movement that is expected to
// have happened by the time the frame is on screen, so the late warp only has to correct the prediction error.
// Design and evidence: recon\lookahead-eft.md, recon\lookahead-online.md.
//
// How: after every LateUpdate (the game's StartOfPostLateUpdate player-loop event, which runs before skinning and
// rendering) the local player's root and the FPS camera are turned rigidly about the camera position. They are put
// back from their saved local values as soon as the render hook is done (and again, as a catch-all, at EndOfFrame
// and at the top of the next Update). MovementContext.Rotation is never touched, so aim and bullets do not change.
//
// Two parts: "latch" = mouse counts that already arrived since the game sampled input for this frame (exact), and
// "predict" = mouse speed times the remaining time to the middle of the warps (a guess; overshoots for one frame
// on a dead stop).
//
// Self checks (each one switches look-ahead off for the session and logs one line):
//   convention: after the turn, the camera's view matrix must equal LiRotateView(base, yaw, pitchDown);
//   restore:    after putting things back, the saved local poses and the weapon's world pose must be what they were.
//
// NOT RUN IN GAME.
using System;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using UnityEngine;

namespace FrameWarpSpt
{
    public enum LookAheadMode { Off, Latch, LatchAndPredict }

    public static class LookAhead
    {
        public static ConfigEntry<LookAheadMode> Mode;
        public static ConfigEntry<float> Gain, MaxYawDeg, MaxPitchDeg, MaxExtrapolationMs, MinSpeedDegPerSec;
        public static ConfigEntry<bool> OffWhileOptic, ScaleWithFrameTime;
        public static ConfigEntry<float> ScaleMax;
        /// <summary>Limits in use on the last Compute (for the low-fps log and Status).</summary>
        public static float YawCapInUse = 6f, HorizonCapInUse = 25f, ScaleInUse = 1f;
        // Free-look late warp lives in LateInput.cs; its settings are bound here (LateInput.cs has no BepInEx reference).
        public static ConfigEntry<bool> FreeLook;
        public static ConfigEntry<float> FreeLookMaxError;
        public static ConfigEntry<bool> RememberCalibration;
        public static ConfigEntry<float> InputDelayMs;
        public static ConfigEntry<bool> ForgiveOneOddFrame;
        /// <summary>0.7.0, Advanced: Prediction / Self-tuning look-ahead (off = the fixed Strength, as before).</summary>
        public static ConfigEntry<bool> SelfTune;
        /// <summary>0.7.0, Advanced: Prediction / Movement follows input delay (sent by Plugin as presenter tuning key 42).</summary>
        public static ConfigEntry<bool> MoveFollowsDelay;
        // Look-ahead error measurement (always on, logging only): see LookAheadErrorStats in LateInput.cs.
        static readonly LookAheadErrorStats _err = new LookAheadErrorStats();
        static LiTotalsAtFn _totalsAt;     // made once on first use (after FwNative.dll is loaded): no delegate per frame
        static double _tuneYaw = 1.0, _tunePitch = 1.0;                  // Self-tuning factors on Strength (1 = off / not learned)
        static float _lastGuessYaw;                                       // guessed part of YawDeg on the last applied frame
        static bool _errBroken;
        /// <summary>Input delay in force (LateInput.InputDelayInUse), for the readout's latency estimate.</summary>
        public static float DelayInUseMs { get { LateInput li = Plugin.Late; return li != null ? li.InputDelayInUse : 0f; } }
        static LiCalibrationStore _calStore;
        static bool _calLoadTried, _calBroken;
        static float _calNextCheck;
        static string _calLoadedKey;
        static int _calDropsSeen;

        struct Saved { public Transform T; public Vector3 LocalPos; public Quaternion LocalRot; }
        static readonly Saved[] _saved = new Saved[3];
        static int _n;

        /// <summary>Transforms are turned right now.</summary>
        public static bool Active { get; private set; }
        /// <summary>Frame in which the turn was applied (the hook then passes BaseView to the native side).</summary>
        public static int AppliedFrame { get; private set; } = -1;
        /// <summary>Frame for which Gate / Late / LateOk below are valid (the hook reuses them instead of asking twice).</summary>
        public static int CheckedFrame { get; private set; } = -1;
        public static string Gate;
        public static LiParams Late;
        public static bool LateOk;
        /// <summary>The game's own (unpredicted) view of this frame.</summary>
        public static Matrix4x4 BaseView;
        public static float YawDeg, PitchDownDeg;

        static bool _subscribed, _broken;
        /// <summary>The apply step (start of PostLateUpdate) is hooked, so it will run later this frame, whatever it decides.</summary>
        public static bool WillRunThisFrame => _subscribed;
        static string _why = "not started";
        static readonly float[] _a = new float[16], _b = new float[16];
        static float _ageEma = -1f, _lastTauMs, _lastLatchAgeMs, _lastSpeed, _lastDelayMs;
        static double _sumAbsYaw, _sumAbsLatch; static int _applies, _lastResorts, _restoreChecks;
        static Transform _probe; static Vector3 _probePos; static Quaternion _probeRot; static bool _probeOn;

        public static void BindConfig(ConfigFile cfg)
        {
            Mode = cfg.Bind("Advanced: Prediction", "Look ahead", LookAheadMode.LatchAndPredict,
                Plugin.Adv("Draws each frame from where the camera is about to be, so the warp has less to fix and leaves fewer visual errors. Off: no look-ahead. Latch: only mouse movement that already happened. LatchAndPredict: also a short guess from the mouse speed."));
            Gain = cfg.Bind("Advanced: Prediction", "Strength", 0.85f, Plugin.Adv("Share of the guessed turn that is used (0 to 1). Higher: fewer visual errors in a steady turn, but a bigger one for one frame when the mouse stops."));
            MaxYawDeg = cfg.Bind("Advanced: Prediction", "Max sideways turn (degrees)", 6f, Plugin.Adv("Limit on the guessed part, left and right."));
            MaxPitchDeg = cfg.Bind("Advanced: Prediction", "Max up-down turn (degrees)", 4f, Plugin.Adv("Limit on the guessed part, up and down."));
            MaxExtrapolationMs = cfg.Bind("Advanced: Prediction", "Max time ahead (ms)", 25f, Plugin.Adv("Longest time the mouse speed is carried forward."));
            MinSpeedDegPerSec = cfg.Bind("Advanced: Prediction", "Min turn speed (degrees per second)", 20f, Plugin.Adv("No guessing below this turn speed (fine aim)."));
            OffWhileOptic = cfg.Bind("Advanced: Prediction", "Off in magnified scopes", true, Plugin.Adv("No look-ahead while a magnified scope is up (its lens picture has its own camera)."));
            ScaleWithFrameTime = cfg.Bind("Advanced: Prediction", "Grow at low fps", true, Plugin.Adv("Below Full speed fps (Advanced: Low fps, 60) the time ahead and its limits grow with the game's frame time, up to Max growth times. At 30 fps each game picture stays on screen twice as long, so more of the scene is drawn where you are turning. The shown view is always re-aimed to the real mouse position, so a wrong guess never points you the wrong way. On a sudden stop, the edge you turned away from can show a filled band for one game frame. Off: fixed limits, as before."));
            ScaleMax = cfg.Bind("Advanced: Prediction", "Max growth", 3f, Plugin.Adv("Largest growth for Grow at low fps (1 = none). 3 = from 20 fps down: 75 ms ahead, 18 degrees sideways, 12 degrees up-down."));
            InputDelayMs = cfg.Bind("Advanced: Prediction", "Input delay (ms)", 0f, Plugin.Dev("Hidden from the menu since 0.7.0 (it only added delay in play); still read from the settings file. Aims the re-aim where your mouse pointed this long ago. Re-aims get smaller and the smeared edge gets narrower, but turns show this much later. Look-ahead guesses this much less far. 0 = newest mouse position, as before. Past the age of the game's picture it changes nothing. At low fps the same value does less.", new AcceptableValueRange<float>(0f, 30f)));
            FreeLook = cfg.Bind("Advanced: Mouse", "Free look", true,
                Plugin.Adv("Also re-aims to the newest mouse position during free look (head turn). On by default since 0.7.0 (tried in a raid on 13 Dec). At the very end of the head turn nothing is re-aimed, the extra frames keep running. The gun is still held to the screen although in free look it should move with the world. Look-ahead stays off during free look either way. Follows the game's free look rules, works with Fontaine FOVFix's free look and then uses its Free Look Angle as the limit, and only starts after the camera has been seen turning as expected. The head-turn limit is exact only with the default extra frame settings."));
            FreeLookMaxError = cfg.Bind("Advanced: Mouse", "Free look max error", 0.7f, Plugin.Adv("Free look: no warp when more than this share of the head turn cannot be shown correctly (more when looking up or down while turned, or with a large head angle). 0 to 1."));
            RememberCalibration = cfg.Bind("Advanced: Mouse", "Remember mouse learning", true,
                Plugin.Adv("Remembers what was learned about how your mouse turns the camera (in BepInEx\\FrameWarpSpt\\lateinput-calibration.txt), so the warp can start in the first moments of the next raid instead of after you move the mouse for a while. The saved numbers are checked against the game from the first frames and dropped at once if they do not match. They are also not used after you change mouse sensitivity, aiming sensitivity or invert. Off: learn again every session; the file is not read or written."));
            ForgiveOneOddFrame = cfg.Bind("Advanced: Mouse", "Forgive one odd frame", true,
                Plugin.Adv("Keeps the warp on when the game's turn does not match the mouse for one frame (a stutter or a hitch). Several odd frames close together still stop it, and the warp starts again only after the game turns with the mouse for a while. Off: one odd frame stops the warp until the game has turned with the mouse for a while again, as before."));
            SelfTune = cfg.Bind("Advanced: Prediction", "Self-tuning look-ahead", false,
                Plugin.Adv("New in 0.7.0, not yet tried in a raid. The mod checks every guess afterwards against where your mouse really went (the log line shows how close it came). When on, it slowly lowers the guess for sideways and for up-down turns on their own when they keep going too far, down to 0.3 x Strength, never above Strength. It only learns while the warp runs and from turns large enough to judge. Off: Strength as set, as before."));
            MoveFollowsDelay = cfg.Bind("Advanced: Prediction", "Movement follows input delay", false,
                Plugin.Dev("New in 0.7.0, not yet tried in a raid. With Input delay (ms) above 0, the extra frames also hold back the walking and running part of the warp by that much, so turning and moving stay in step. Needs an updated FwNative.dll; an older one ignores it. Off: movement is not delayed, as before."));
        }

        // Called every frame (also when look-ahead itself is off), before anything can return early.
        static void PushLateSettings()
        {
            LateInput li = Plugin.Late;
            if (li == null || FreeLook == null) return;
            li.FreeLook = FreeLook.Value;
            li.FreeLookMaxError = Mathf.Clamp01(FreeLookMaxError.Value);
            if (InputDelayMs != null) li.InputDelayMs = Mathf.Clamp(InputDelayMs.Value, 0f, 30f);
            if (ForgiveOneOddFrame != null) li.ForgiveOneOddFrame = ForgiveOneOddFrame.Value;
            // Its own try: an exception escaping here would reach Apply's catch and switch look-ahead off for the session.
            try { RememberStep(li); }
            catch (Exception e) { if (!_calBroken) { _calBroken = true; Plugin.Log.LogError("LateInput: remembered calibration switched off for this session: " + e); } }
        }

        // Saved calibration: loaded once (as soon as the game's settings can be read, i.e. in the menu), then a save check every
        // 2 s that writes only when LateInput has newly confirmed values (LiCalibrationStore.MaybeSave). Never per frame.
        static void RememberStep(LateInput li)
        {
            if (_calBroken || RememberCalibration == null) return;
            if (!RememberCalibration.Value) { if (li.UsingSaved) li.DropSaved("Advanced: Mouse / Remember mouse learning was switched off"); return; }
            if (li.SavedDrops != _calDropsSeen) { _calDropsSeen = li.SavedDrops; Plugin.Log.LogInfo("LateInput: saved calibration " + li.SavedState); }
            float now = Time.unscaledTime;
            if (now < _calNextCheck) return;
            _calNextCheck = now + 2f;
            if (!li.Running || Plugin.OutDir == null) return;
            string key = CalibrationKey();
            if (key == null) return;   // settings not readable yet
            if (_calStore == null) _calStore = new LiCalibrationStore(System.IO.Path.Combine(Plugin.OutDir, "lateinput-calibration.txt"));
            if (!_calLoadTried)
            {
                _calLoadTried = true; _calLoadedKey = key;
                _calStore.Load(li, key);
                Plugin.Log.LogInfo("LateInput: " + _calStore.LastMessage);
                return;
            }
            // The saved numbers do not depend on these settings (they are per GetRotationMultiplier(), read live), but the key
            // is kept conservative: a change while they are still unconfirmed drops them.
            if (li.UsingSaved && key != _calLoadedKey) li.DropSaved("the game's sensitivity / invert settings changed");
            if (_calStore.MaybeSave(li, key)) Plugin.Log.LogInfo("LateInput: " + _calStore.LastMessage);
            else if (_calStore.WriteFailed) { Plugin.Log.LogWarning("LateInput: " + _calStore.LastMessage); _calBroken = true; }
        }

        /// <summary>The conditions the saved numbers belong to: game version, mouse / aiming sensitivity, invert X / Y
        /// (EFT.Settings.SettingsManager, the same values the game hands to Player.Create). Null when not readable.</summary>
        static string CalibrationKey()
        {
            try
            {
                if (!Singleton<EFT.Settings.SettingsManager>.Instantiated) return null;
                EFT.Settings.SettingsManager sm = Singleton<EFT.Settings.SettingsManager>.Instance;
                if (sm == null || sm.Control == null || sm.Control.Settings == null) return null;
                var c = sm.Control.Settings;
                float sens = c.MouseSensitivity.Value, aim = c.MouseAimingSensitivity.Value;
                bool ix = c.InvertedXAxis.Value, iy = c.InvertedYAxis.Value;
                return string.Format(System.Globalization.CultureInfo.InvariantCulture, "game {0}; mouse sensitivity {1:R}; aiming sensitivity {2:R}; invert x {3} y {4}",
                    Application.version, sens, aim, ix ? 1 : 0, iy ? 1 : 0);
            }
            catch (Exception) { return null; }
        }

        public static void Install()
        {
            if (_subscribed) return;
            try
            {
                CustomPlayerLoopSystem.StartOfPostLateUpdate.OnUpdate += Apply;
                CustomPlayerLoopSystem.EndOfFrame.OnUpdate += EndOfFrameRestore;
                _subscribed = true; _why = "waiting";
            }
            catch (Exception e) { _broken = true; _why = "error (see log)"; Plugin.Log.LogError("LookAhead: could not subscribe to the game's loop events, look-ahead off: " + e); }
        }

        public static void Uninstall()
        {
            Restore();
            if (!_subscribed) return;
            try { CustomPlayerLoopSystem.StartOfPostLateUpdate.OnUpdate -= Apply; CustomPlayerLoopSystem.EndOfFrame.OnUpdate -= EndOfFrameRestore; } catch { }
            _subscribed = false;
        }

        static void Fail(string what)
        {
            _broken = true; _why = "OFF for this session: " + what;
            Plugin.Log.LogError("LookAhead: switched off for this session: " + what);
        }

        // ---- apply: first thing in PostLateUpdate, on the main thread ----
        static void Apply()
        {
            try
            {
                if (Active) { _lastResorts++; Restore(); }
                // Movement without guessing: the body position sample of this frame, before the root is turned below (the turn is
                // about the camera, so it moves the root). Own try inside; nothing at all while that setting is off.
                MoveTracker.EarlySample();
                PushLateSettings();
                ApplyImpl();
            }
            catch (Exception e) { try { Restore(); } catch { } Fail("exception in Apply: " + e); }
            // The player's own laser was held back in LateUpdate so that it is placed from the pose that gets rendered.
            LaserMask.RunDeferred();
        }

        static void ApplyImpl()
        {
            int frame = Time.frameCount;
            if (_broken) return;
            if (Mode == null || Mode.Value == LookAheadMode.Off) { _why = "off (config)"; return; }
            if (!Plugin.Enabled.Value || !Plugin.NativeReady || !Plugin.NativeHasLookAhead) { _why = !Plugin.NativeHasLookAhead ? "native build has no look-ahead" : "frame warp off"; return; }
            Camera cam = WarpHook.Cam;
            if (cam == null || !WarpHook.IsAttached) { _why = "no camera"; return; }
            if (!Singleton<GameWorld>.Instantiated) { _why = "no raid"; return; }
            Player p = Singleton<GameWorld>.Instance.MainPlayer;
            if (p == null || Plugin.Late == null || !Plugin.LateInputEnabled.Value) { _why = "no player / late input off"; return; }

            // From here on the hook reuses these results (one FillParams per frame: it has counters).
            BaseView = cam.worldToCameraMatrix;
            MoveTracker.Update();                       // body position must be read before anything is turned
            Gate = SceneGates.Check(cam);
            Late = default(LiParams);
            LateOk = Gate == null && Plugin.Late.FillParams(ref Late, cam.transform.eulerAngles.y);
            CheckedFrame = frame;

            // Render-thread age of the warps that were actually shown, for the prediction horizon.
            LiNative.LiGetLast(out LiResult last);
            if (last.applied >= 0 && last.ageMs > 0f && last.ageMs < 200f) _ageEma = _ageEma < 0f ? last.ageMs : _ageEma + 0.05f * (last.ageMs - _ageEma);

            if (!LateOk) { _why = Gate ?? Plugin.Late.Reason; return; }
            // Free look: the head turns, the body and weapon do not. Turning the player root (below) would turn the weapon with
            // the camera, so no look-ahead; the hook still uses Late / LateOk for the plain late warp.
            if (Plugin.Late.LastFillWasHead) { _why = "free look (late warp only, no look-ahead)"; return; }
            // A predicted frame must never reach the screen unwarped: only when the previous frame was shown warped
            // with the live mouse path, and nothing that makes the hook skip or test is on.
            if (WarpHook.LastLateShownFrame != frame - 1) { _why = "previous frame was not shown warped"; return; }
            if (WarpHook.TestOrDebugActive) { _why = "test / debug view"; return; }
            if (OffWhileOptic.Value)
            {
                CameraManager cm = CameraManager.instance;
                if (cm != null && cm.OpticCameraManager != null && cm.OpticCameraManager.CurrentOpticSight != null) { _why = "magnified optic"; return; }
            }

            if (!Compute(ref Late, out float yaw, out float pitchDown)) return;
            if (Mathf.Abs(yaw) < 1e-4f && Mathf.Abs(pitchDown) < 1e-4f) { _why = "ok (mouse still)"; return; }

            Transform ct = cam.transform; Vector3 c = ct.position;
            Vector3 h = ct.right; h.y = 0f;
            if (h.sqrMagnitude < 1e-8f) { _why = "camera rolled 90 degrees"; return; }
            h.Normalize();
            // Same rule as the native rotateView: yaw about world up, pitch about the camera's horizontal right axis.
            Quaternion q = Quaternion.AngleAxis(yaw, Vector3.up) * Quaternion.AngleAxis(pitchDown, h);

            _n = 0;
            Transform root = p.Transform != null ? p.Transform.Original : null;
            if (root == null) { _why = "no player root"; return; }
            Push(root);
            if (!ct.IsChildOf(root)) Push(ct);
            GameObject hands = p.HandsController != null ? p.HandsController.ControllerGameObject : null;
            Transform ht = hands != null ? hands.transform : null;
            if (ht != null && !ht.IsChildOf(root)) Push(ht);
            _probe = ht != null ? ht : root; _probePos = _probe.position; _probeRot = _probe.rotation;
            _probeOn = _applies < 600 || (_applies & 63) == 0;

            // Armed before the first object is moved: if a move throws half way, Restore still puts back what was moved.
            Active = true;
            for (int i = 0; i < _n; i++)
            {
                Transform t = _saved[i].T;
                t.SetPositionAndRotation(c + q * (t.position - c), q * t.rotation);
            }
            AppliedFrame = frame; YawDeg = yaw; PitchDownDeg = pitchDown;

            // Convention check: a sign error would double the warp instead of shrinking it.
            for (int i = 0; i < 16; i++) _a[i] = BaseView[i];
            LiNative.LiRotateView(_a, yaw, pitchDown, _b);
            Matrix4x4 now = cam.worldToCameraMatrix;
            float worstRot = 0f, worstPos = 0f;
            for (int i = 0; i < 16; i++)
            {
                float d = Mathf.Abs(now[i] - _b[i]);
                if (i >= 12 && i < 15) worstPos = Mathf.Max(worstPos, d); else worstRot = Mathf.Max(worstRot, d);
            }
            if (worstRot > 2e-3f || worstPos > 0.05f)
            {
                Restore(); AppliedFrame = -1;
                Fail(string.Format(System.Globalization.CultureInfo.InvariantCulture, "the turned camera does not match the native rotation (rotation error {0:F5}, position error {1:F4}, yaw {2:F3} pitch {3:F3})", worstRot, worstPos, yaw, pitchDown));
                return;
            }
            _applies++; _sumAbsYaw += Math.Abs(yaw); _why = "ok";
        }

        static void Push(Transform t) { _saved[_n++] = new Saved { T = t, LocalPos = t.localPosition, LocalRot = t.localRotation }; }

        // Latch (+ prediction), with the same refusals as the native late warp. Angles: yaw right +, pitch DOWN +.
        static bool Compute(ref LiParams p, out float yaw, out float pitchDown)
        {
            yaw = pitchDown = 0f;
            long now = LiNative.LiNowQpc(); double freq = LiNative.LiQpcFreq();
            ResolveGuesses(now, freq);      // own try: never stops look-ahead
            float ageMs = (float)((now - p.sinceQpc) * 1000.0 / freq);
            _lastLatchAgeMs = ageMs;
            if (p.maxAgeMs > 0f && (ageMs > p.maxAgeMs || ageMs < 0f)) { _why = "hitch (input sample too old)"; return false; }
            long dx, dy;
            if (LiNative.LiTotals(out long cx, out long cy, out _, out _) != 1) { _why = "mouse source not ready"; return false; }
            // Input delay D (the value the native warp uses): latch only the counts up to max(now - D, sinceQpc), as the warp
            // does. D = 0: exactly as before.
            LateInput lid = Plugin.Late;
            double delayMs = lid != null ? lid.InputDelayInUse : 0.0;
            _lastDelayMs = (float)delayMs;
            long bx = 0, by = 0;
            if (delayMs > 0.0)
            {
                if (p.mode == 1) { bx = p.baseCumX; by = p.baseCumY; }
                else if (LiNative.LiTotalsAt(p.sinceQpc, out bx, out by) != 1) { _why = "mouse history lost"; return false; }
                if (!DelayedLatch(p, bx, by, now - (long)(delayMs * freq / 1000.0), out dx, out dy)) { _why = "mouse history lost"; return false; }
            }
            else if (p.mode == 1) { dx = cx - p.baseCumX; dy = cy - p.baseCumY; }
            else
            {
                if (LiNative.LiSumSince(p.sinceQpc, out int sx, out int sy) != 1) { _why = "mouse history lost"; return false; }
                dx = sx; dy = sy;
            }
            double y = dx * (double)p.degPerCountX, pt = dy * (double)p.degPerCountY;
            if (p.maxDeltaDeg > 0f && Math.Sqrt(y * y + pt * pt) > p.maxDeltaDeg) { _why = "implausible jump"; return false; }
            _sumAbsLatch += Math.Abs(y);

            _lastTauMs = 0f; _lastSpeed = 0f; _lastGuessYaw = 0f;
            // Low fps: horizon and limits grow with the frame time (1 at >= LowFps/ReferenceFps, at most ScaleMax).
            LateInput li = Plugin.Late;
            // From the plain average frame time (no hold after a short dip); at or above the reference fps scale = 1 and
            // everything below is exactly as before (half frame from Time.smoothDeltaTime).
            double scale = ScaleWithFrameTime != null && ScaleWithFrameTime.Value && li != null && li.FrameMsAvg > 0f
                ? li.FrameScaleAvg(li.LowFpsRefFps, ScaleMax.Value) : 1.0;
            bool scaled = scale > 1.0;
            double yawCap = MaxYawDeg.Value * scale, pitchCap = MaxPitchDeg.Value * scale, horizonCap = MaxExtrapolationMs.Value * scale;
            ScaleInUse = (float)scale; YawCapInUse = (float)yawCap; HorizonCapInUse = (float)horizonCap;
            if (Mode.Value == LookAheadMode.LatchAndPredict && _ageEma > 0f)
            {
                // Mouse speed from the last two 8 ms windows of the count history.
                const double W = 0.008;
                long wq = (long)(W * freq);
                if (LiNative.LiTotalsAt(now - wq, out long x1, out long y1) == 1 && LiNative.LiTotalsAt(now - 2 * wq, out long x0, out long y0) == 1)
                {
                    double wx1 = (cx - x1) * (double)p.degPerCountX / W, wx0 = (x1 - x0) * (double)p.degPerCountX / W;
                    double wy1 = (cy - y1) * (double)p.degPerCountY / W, wy0 = (y1 - y0) * (double)p.degPerCountY / W;
                    double wx = Shape(wx1, wx0), wy = Shape(wy1, wy0);
                    // Aim at the MIDDLE of the time this frame is on screen: first warp's age plus half a game frame
                    // (the extra frames keep re-warping it until the next one arrives).
                    // Scaled: the measured game frame time (LateInput, wall clock), up to 50 ms x scale; else as before.
                    double half = scaled ? 0.5 * Math.Min(li.FrameMsAvg, 50.0 * scale) :0.5 * Mathf.Clamp(Time.smoothDeltaTime, 0f, 0.05f) * 1000.0;
                    double tau = Math.Max(0.0, Math.Min(horizonCap, _ageEma + half - ageMs)) * 0.001;
                    if (delayMs > 0.0)
                    {
                        // Input delay: the horizon is D shorter (after the cap, so D always removes exactly D ms). Below 0 no
                        // guess: the latch is taken at now + tauD (earlier than now - D only when the horizon was negative).
                        double tauDMs = Math.Min(horizonCap, _ageEma + half - ageMs) - delayMs;
                        tau = Math.Max(0.0, tauDMs) * 0.001;
                        // tauD >= 0: the full latch (counts up to now, as with D = 0) plus the shortened guess, so the frame is drawn
                        // toward now + raw - D, where the warp will aim. Latching at now - D as well would take D off twice.
                        if (tauDMs < 0.0)
                        {
                            if (!DelayedLatch(p, bx, by, now + (long)(tauDMs * freq / 1000.0), out dx, out dy)) { _why = "mouse history lost"; return false; }
                        }
                        else { dx = cx - bx; dy = cy - by; }
                        y = dx * (double)p.degPerCountX; pt = dy * (double)p.degPerCountY;
                        if (p.maxDeltaDeg > 0f && Math.Sqrt(y * y + pt * pt) > p.maxDeltaDeg) { _why = "implausible jump"; return false; }
                    }
                    double g = Mathf.Clamp01(Gain.Value);
                    double gx = g, gy = g;
                    if (SelfTune != null && SelfTune.Value) { gx = g * _tuneYaw; gy = g * _tunePitch; }   // 0.7.0, off: g as before
                    double ex = Math.Max(-yawCap, Math.Min(yawCap, gx * wx * tau));
                    double ey = Math.Max(-pitchCap, Math.Min(pitchCap, gy * wy * tau));
                    bool used = false;
                    if (p.maxDeltaDeg <= 0f || Math.Sqrt((y + ex) * (y + ex) + (pt + ey) * (pt + ey)) <= p.maxDeltaDeg) { y += ex; pt += ey; used = true; }
                    _lastTauMs = (float)(tau * 1000.0); _lastSpeed = (float)wx;
                    _lastGuessYaw = used ? (float)ex : 0f;
                    // Error measurement (0.7.0, logging; feeds Self-tuning look-ahead): the guess covers [now, now + tau].
                    if (tau > 0.0 && (wx != 0.0 || wy != 0.0) && !_errBroken)
                    {
                        try { _err.Add(now, now + (long)(tau * freq), p.degPerCountX, p.degPerCountY, wx * tau, wy * tau, used ? ex : 0.0, used ? ey : 0.0); }
                        catch (Exception e) { ErrFail(e); }
                    }
                }
            }
            if (p.pitchMinDeg < p.pitchMaxDeg)
            {
                double np = Math.Max(p.pitchMinDeg, Math.Min(p.pitchMaxDeg, p.pitchDeg + pt));
                pt = np - p.pitchDeg;
            }
            if (double.IsNaN(y) || double.IsInfinity(y) || double.IsNaN(pt) || double.IsInfinity(pt)) { _why = "bad number"; return false; }
            yaw = (float)y; pitchDown = (float)pt;
            return true;
        }

        // Look-ahead error measurement (0.7.0): reads the guesses whose time has passed. Only from Compute, i.e. while the
        // late warp's trust gate is open, so Self-tuning look-ahead is frozen while it is closed (marks that wait too long are
        // dropped unread). Self-tuning: each Strength factor creeps toward clamp(ratio, 0.3, 1) once enough large guesses
        // were judged; switched off it goes back to 1.
        static void ResolveGuesses(long now, double freq)
        {
            if (_errBroken) return;
            try
            {
                if (_totalsAt == null) _totalsAt = LiNative.LiTotalsAt;
                int n = _err.Resolve(now, freq, _totalsAt);
                if (SelfTune == null || !SelfTune.Value) { _tuneYaw = _tunePitch = 1.0; return; }
                if (n == 0) return;
                // The ratio is measured against the raw guess (speed x time), so the best Strength IS the ratio. The factor
                // multiplies the user's Strength g, so it aims at ratio / g: Strength in use = clamp(ratio, 0.3 g, g). It only
                // ever lowers the guess, never above the user's own Strength.
                double g = Mathf.Clamp01(Gain.Value);
                if (g <= 0.0) { _tuneYaw = _tunePitch = 1.0; return; }
                _tuneYaw = LookAheadErrorStats.Tune(_tuneYaw, _err.ReadyYaw, _err.LastCountedYaw, _err.RatioYaw / g);
                _tunePitch = LookAheadErrorStats.Tune(_tunePitch, _err.ReadyPitch, _err.LastCountedPitch, _err.RatioPitch / g);
            }
            catch (Exception e) { ErrFail(e); }
        }

        static void ErrFail(Exception e)
        {
            _errBroken = true; _tuneYaw = _tunePitch = 1.0;
            try { Plugin.Log.LogWarning("LookAhead: guess check off for this session (look-ahead keeps running, Self-tuning stays at Strength): " + e.Message); } catch { }
        }

        // Input delay: counts from the base (consumed totals in mode 1, totals at sinceQpc in mode 0) up to tAim, never before
        // the frame's own input sample (same rule as lateinput.cpp buildTargetView).
        static bool DelayedLatch(LiParams p, long bx, long by, long tAim, out long dx, out long dy)
        {
            dx = dy = 0;
            long tCut = Math.Max(tAim, p.sinceQpc);
            if (LiNative.LiTotalsAt(tCut, out long ax, out long ay) != 1) return false;
            dx = ax - bx; dy = ay - by;
            return true;
        }

        // Slowing down: scale back. Reversing: nothing. Below the floor: nothing.
        static double Shape(double w1, double w0)
        {
            if (Math.Abs(w1) < MinSpeedDegPerSec.Value) return 0.0;
            if (w0 != 0.0 && Math.Sign(w1) != Math.Sign(w0)) return 0.0;
            if (Math.Abs(w1) < Math.Abs(w0)) return w1 * (Math.Abs(w1) / Math.Abs(w0));
            return w1;
        }

        // ---- restore ----
        /// <summary>Put the player and camera back. Called by the render hook when it is done, and as a catch-all.</summary>
        public static void Restore()
        {
            if (!Active) return;
            Active = false;
            bool bad = false;
            for (int i = _n - 1; i >= 0; i--)
            {
                Transform t = _saved[i].T;
                if (t == null) continue;
                // Each object on its own: one that cannot be put back must not keep the others (the player root last) turned.
                try
                {
                    t.localPosition = _saved[i].LocalPos; t.localRotation = _saved[i].LocalRot;
                    if (_probeOn && (t.localPosition != _saved[i].LocalPos || !SameRot(t.localRotation, _saved[i].LocalRot, 1e-6f))) bad = true;
                }
                catch { bad = true; }
            }
            _n = 0;
            if (_probeOn && _probe != null)
            {
                _restoreChecks++;
                float dp = (_probe.position - _probePos).magnitude;
                if (bad || dp > 2e-4f || !SameRot(_probe.rotation, _probeRot, 1e-5f))
                    Fail(string.Format(System.Globalization.CultureInfo.InvariantCulture, "restore was not exact (weapon moved {0:E2} m, local values differ: {1})", dp, bad));
            }
        }

        static bool SameRot(Quaternion a, Quaternion b, float tol)
        {
            return Mathf.Abs(a.x - b.x) <= tol && Mathf.Abs(a.y - b.y) <= tol && Mathf.Abs(a.z - b.z) <= tol && Mathf.Abs(a.w - b.w) <= tol;
        }

        static void EndOfFrameRestore() { LastResort(); }

        /// <summary>Catch-all: the hook should already have restored. Also called at the top of the next Update.</summary>
        public static void LastResort()
        {
            if (!Active) return;
            _lastResorts++;
            try { Restore(); } catch (Exception e) { Fail("exception in Restore: " + e); }
        }

        public static string Status()
        {
            if (Mode == null) return "look-ahead n/a";
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "look-ahead {0}: {1} | applied {2} frames, mean |yaw| {3:F2} deg (latch {4:F2}), last yaw {5:F2} pitch {6:F2} | horizon {7:F1} ms (warp age {8:F1}, latch age {9:F1}), speed {10:F0} deg/s | restore checks {11}, late restores {12} | low-fps scale {13:F2}: horizon cap {14:F0} ms, yaw cap {15:F1} deg | input delay {16:F1} ms",
                Mode.Value, _why, _applies, _applies > 0 ? _sumAbsYaw / _applies : 0.0, _applies > 0 ? _sumAbsLatch / Math.Max(1, _applies) : 0.0,
                YawDeg, PitchDownDeg, _lastTauMs, _ageEma, _lastLatchAgeMs, _lastSpeed, _restoreChecks, _lastResorts, ScaleInUse, HorizonCapInUse, YawCapInUse, _lastDelayMs)
                + ErrorStatus();
        }

        /// <summary>0.7.0 additions to the status line: the turn applied on the last frame and how good the guesses were.</summary>
        static string ErrorStatus()
        {
            bool last = AppliedFrame >= Time.frameCount - 1 && AppliedFrame >= 0;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string s = string.Format(ci, " | last frame turned ahead {0:F2} deg (guess {1:F2})", last ? YawDeg : 0f, last ? _lastGuessYaw : 0f);
            if (_errBroken) return s + " | guess check off (error)";
            return s + string.Format(ci, " | guess check: {0} judged, yaw miss {1:F2} deg, bias {2:+0.00;-0.00;0.00} deg (overshoot +), came true yaw {3} pitch {4} ({5}/{6} large), dropped {7}{8}",
                _err.Samples, _err.MeanAbsYaw, _err.BiasYaw,
                double.IsNaN(_err.RatioYaw) ? "-" : _err.RatioYaw.ToString("F2", ci), double.IsNaN(_err.RatioPitch) ? "-" : _err.RatioPitch.ToString("F2", ci),
                _err.RatioSamplesYaw, _err.RatioSamplesPitch, _err.Dropped,
                SelfTune != null && SelfTune.Value ? string.Format(ci, " | self-tuning x{0:F2} yaw, x{1:F2} pitch", _tuneYaw, _tunePitch) : "");
        }
    }
}

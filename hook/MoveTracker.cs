// MoveTracker: body velocity for the movement warp, and the per-frame "warp must be off" scene gates.
// Called from WarpHook.Run (the render hook, after every LateUpdate: Player.LateUpdate has already moved the body).
// Covers velocity, filter and gate, and the scene states. Every read is
// typed against Assembly-CSharp and wrapped in try/catch: a failure turns the feature off and is logged once.
// Jump/fall/landing (Movement/InAir, Movement/InAirVertical): see the comment block in UpdateImpl.
// Vault/climb (Movement/InVault, off by default): see the comment above Gate.
// Test/LogPauses: PauseLog (end of this file) writes every change of Reason, of the SceneGates result and of the late-input
// ok/not-ok state to the BepInEx log, grouped (at most one line per 1.5 s).
//
// NOT RUN IN GAME. NOT COMPILED.
using System;
using System.Text;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using HarmonyLib;
using UnityEngine;

namespace FrameWarpSpt
{
    public static class MoveTracker
    {
        public static ConfigEntry<bool> Enabled, InAir, InAirVertical, InVault, LogPauses;
        public static ConfigEntry<bool> OnBuiltIn;
        /// <summary>Warp movement is on and applies to the warp in use (13 Dec raid: the built-in warp is best without it).</summary>
        public static bool Wanted { get { return Enabled != null && Enabled.Value && (!Plugin.BuiltInWarp || (OnBuiltIn != null && OnBuiltIn.Value)); } }
        public static ConfigEntry<float> MaxExtrapolationMs, FilterMs, MaxSpeed, Strength;
        public static ConfigEntry<bool> FadeWithFps;
        public static ConfigEntry<float> FadeFullFps, FadeFloorFps, FadeFloor;
        /// <summary>0.7.0, Advanced: Movement / Quick stop (off = the symmetric filter, as before).</summary>
        public static ConfigEntry<bool> QuickStop;
        /// <summary>0.7.0, Advanced: Low fps / Longer movement reach at low fps (bound by Plugin.Awake, menu order).</summary>
        public static ConfigEntry<bool> LowFpsReach;
        const float LowFpsReachCapMs = 150f;   // the mouse reading's age limit max (Advanced: Low fps / Age limit max default)

        /// <summary>What the render hook hands the native side as moveMaxMs: Max time ahead (ms), and with Longer movement
        /// reach at low fps on, grown like the mouse reading's age limit (LateInput.AgeLimitMs / MaxAgeMs), up to 150 ms.</summary>
        public static float MoveMaxMsInUse()
        {
            float ms = Mathf.Max(0f, MaxExtrapolationMs.Value);
            if (LowFpsReach == null || !LowFpsReach.Value) return ms;
            LateInput li = Plugin.Late;
            return li != null ? WarpMath.LongerReachMs(ms, li.AgeLimitMs, li.MaxAgeMs, LowFpsReachCapMs) : ms;
        }

        /// <summary>Strength x the low-fps fade (0..1), what the render hook multiplies the velocity by this frame.</summary>
        public static float EffectiveStrength
        {
            get
            {
                float s = Strength != null ? Mathf.Clamp01(Strength.Value) : 0f;
                return s * FpsFade() * OverlayGate.Multiplier * NearFade();   // Multiplier is exactly 1 with "Pause during screen effects" off
            }
        }

        // Fade near walls (0.7.0). 12 Dec raid, strafing 0.5 m from a wall: the wall slid about 50 px (of 1080) per warp while
        // the gun stood still, and the strip uncovered beside the gun was filled with a stretched copy of the wall that followed
        // the gun's outline. The slide is speed x time / distance, so the movement warp is faded out by the distance to the
        // nearest world surface in front of the camera: five rays (ahead, 25 degrees left and right, 20 down, and toward the
        // gun), world geometry layers only, once per frame. Shorter distances count at once; longer ones ease in over 0.25 s.
        // 13 Dec (Factory): a plain fade by distance (full from 3 m, none below 0.8 m) left no movement warp at all next to a
        // wall, so the extra frames had nothing new to show whenever the mouse was still. Now the slide itself is capped:
        // slide on screen = focal length x speed x time ahead / distance, held to NearMaxSlide % of the screen height, so
        // the movement warp is only turned down as far as the fringe needs and never to nothing.
        public static ConfigEntry<bool> FadeNearWalls;
        public static ConfigEntry<float> NearMaxSlide;
        static int _nearFrame = -1, _nearMask = -1; static float _nearFade = 1f, _nearDist = 10f; static bool _nearBroken, _nearLogged;
        public static float NearDistance { get { return _nearDist; } }
        public static float NearFade()
        {
            if (FadeNearWalls == null || !FadeNearWalls.Value || _nearBroken) return 1f;
            if (_nearFrame == Time.frameCount) return _nearFade;
            _nearFrame = Time.frameCount;
            try
            {
                if (_nearMask == -1)
                {
                    _nearMask = LayerMask.GetMask("HighPolyCollider", "LowPolyCollider", "Terrain", "Default");
                    Plugin.Log.LogInfo("MoveTracker: fade near walls uses layer mask 0x" + _nearMask.ToString("X"));
                    if (_nearMask == 0) { _nearBroken = true; return _nearFade = 1f; }
                }
                Camera c = Camera.main;
                if (c == null) return _nearFade = 1f;
                Transform t = c.transform; Vector3 o = t.position, f = t.forward, r = t.right, u = t.up;
                float far = 12f, d = far;
                for (int i = 0; i < 5; i++)
                {
                    Vector3 dir = i == 0 ? f : i == 1 ? f + r * 0.47f : i == 2 ? f - r * 0.47f : i == 3 ? f - u * 0.36f : f + r * 0.27f - u * 0.18f;
                    if (Physics.Raycast(o, dir.normalized, out RaycastHit hit, far, _nearMask, QueryTriggerInteraction.Ignore) && hit.distance < d) d = hit.distance;
                }
                _nearDist = d < _nearDist ? d : Mathf.Lerp(_nearDist, d, Mathf.Clamp01(Time.unscaledDeltaTime / 0.25f));
                // Worst case this frame: full Strength (with the low-fps fade), the filtered speed, and the time the single
                // warp and the extra frames reach ahead (1.5 game frames, at most Max time ahead).
                LateInput li = Plugin.Late;
                float frameMs = li != null && li.FrameMsAvg > 0f ? li.FrameMsAvg : 16f;
                float ahead = Mathf.Min(MaxExtrapolationMs != null ? MaxExtrapolationMs.Value : 50f, 1.5f * frameMs) * 0.001f;
                float speed = Velocity.magnitude * (Strength != null ? Mathf.Clamp01(Strength.Value) : 0f) * FpsFade();
                float focal = 0.5f / Mathf.Tan(Mathf.Clamp(c.fieldOfView, 10f, 150f) * 0.5f * Mathf.Deg2Rad);   // in screen heights
                float slide = focal * speed * ahead / Mathf.Max(0.05f, _nearDist);                               // share of the screen height
                float cap = Mathf.Clamp(NearMaxSlide.Value, 0.1f, 10f) * 0.01f;
                _nearFade = slide > cap ? cap / slide : 1f;
                if (!_nearLogged && _nearFade < 1f) { _nearLogged = true; Plugin.Log.LogInfo($"MoveTracker: fade near walls first active: nearest surface {_nearDist:F2} m, movement warp x {_nearFade:F2}"); }
            }
            catch (Exception e) { _nearBroken = true; _nearFade = 1f; Plugin.Log.LogWarning("MoveTracker: fade near walls off after an error (movement warp as before): " + e.Message); }
            return _nearFade;
        }

        /// <summary>1 at or above FadeFullFps, FadeFloor at or below FadeFloorFps, linear in fps between. Game fps from LateInput's
        /// average frame time (EMA 0.1 per frame, hitches left out), so it does not flutter with single frames or hold after a short dip.</summary>
        public static float FpsFade()
        {
            if (FadeWithFps == null || !FadeWithFps.Value) return 1f;
            if (WeaponMask.ShowcaseSplit > 0f) return 1f;   // Showcase: its capped fps is the point; its right half stays as before
            LateInput li = Plugin.Late;
            float ms = li != null ? li.FrameMsAvg : 0f;   // plain average: a 2-frame stutter at high fps does not fade it
            if (!(ms > 0f)) return 1f;
            float fps = 1000f / ms, hi = FadeFullFps.Value, lo = FadeFloorFps.Value, floor = Mathf.Clamp01(FadeFloor.Value);
            if (fps >= hi) return 1f;
            if (fps <= lo || hi <= lo) return floor;
            return Mathf.Lerp(floor, 1f, (fps - lo) / (hi - lo));
        }

        /// <summary>World-space m/s of the body, filtered. y = 0 except in the air with Movement/InAirVertical on. Zero when the gate is closed.</summary>
        public static Vector3 Velocity { get; private set; }
        public static bool Allowed { get; private set; }
        public static string Reason { get; private set; } = "not started";
        static Vector3 _prev, _filt, _raw;
        static float _prevEyeY, _rawVy, _prevRawVy;
        static bool _havePrev, _broken, _wasAir, _vertActive;
        static int _lastFrame = int.MinValue, _hold, _airFrames, _landHold, _vertHold;
        static Player _prevPlayer;
        static EPlayerState _prevStateName;
        static bool _havePrevState;

        // Snapshot of this frame for PauseLog (filled by UpdateImpl, value types only: nothing is formatted unless a line is written).
        internal static bool SnapHave, SnapHasState, SnapGrounded;
        internal static EPlayerState SnapState;
        internal static float SnapFreefall;
        internal static float RawSpeed => new Vector2(_raw.x, _raw.z).magnitude;
        internal static float RawVy => _rawVy;

        // In-air tuning (recon in the comments of UpdateImpl). Not exposed: untuned guesses, conservative on purpose.
        const float VerticalClamp = 10f;        // m/s, vertical part clamped on its own (MaxSpeed clamps the horizontal part)
        const float VerticalStep = 6f;          // m/s change of the body's vertical speed in one frame = lift-off, head bump, landing, snap
        const float LandingStep = 4f;           // m/s horizontal jump between raw and filtered on the landing frame = position jump
        const float VerticalTeleport = 40f;     // m/s vertical body speed treated like a teleport
        const int AirFramesBeforeVertical = 2, VerticalHoldFrames = 3, LandingHoldFrames = 2, LandingJumpHoldFrames = 3;

        public static void BindConfig(ConfigFile cfg)
        {
            Enabled = cfg.Bind("Advanced: Movement", "Warp movement", true, Plugin.Adv("Also re-aims for walking and running: the camera is moved ahead by your speed (sideways and forward only by default). Paused while vaulting, going prone, mounted, in the BTR and similar. For jumps and falls see In the air."));
            InAir = cfg.Bind("Advanced: Movement", "In the air", true, Plugin.Adv("Keeps the movement warp on while jumping, falling and landing (sideways and forward only, unless Up and down in the air is on). Off: it pauses in the air, as before. Turning is always warped."));
            InAirVertical = cfg.Bind("Advanced: Movement", "Up and down in the air", false, Plugin.Adv("Also carries the up and down motion of a jump or fall into the extra frames (after 2 frames off the ground; cut on landing and head bumps). Off by default: the game smooths the camera height, so this can overshoot by a few cm at the top of a jump and when landing."));
            OnBuiltIn = cfg.Bind("Advanced: Movement", "Also on the built-in warp", false, Plugin.Dev("New in 0.7.0. The built-in warp (any graphics card) looks best without the movement warp, so Warp movement only applies to the NVIDIA warp. On: the built-in warp re-aims for walking and running too."));
            Strength = cfg.Bind("Advanced: Movement", "Strength", 0.5f, Plugin.Adv("How much of your walking and running is carried into the extra frames. 1 = all of it: smoothest strafing, most fringes around objects you run past. Lower: fewer fringes, strafing steps a little at the game's own frame rate. 0 = turning only.", new BepInEx.Configuration.AcceptableValueRange<float>(0f, 1f)));
            MaxExtrapolationMs = cfg.Bind("Advanced: Movement", "Max time ahead (ms)", 50f, Plugin.Adv("Longest time your position is carried forward."));
            FilterMs = cfg.Bind("Advanced: Movement", "Smoothing (ms)", 50f, Plugin.Adv("How much your speed is smoothed before it is used."));
            MaxSpeed = cfg.Bind("Advanced: Movement", "Max speed (m/s)", 7.5f, Plugin.Adv("Highest speed that is used, in metres per second."));
            InVault = cfg.Bind("Advanced: Movement", "While vaulting", false, Plugin.Adv("Test feature: keeps the movement warp on while vaulting over and climbing onto low obstacles (sideways and forward only). High vaults and climbs, where the game turns the camera itself, stay paused. Off: paused during every vault and climb, as before."));
            FadeWithFps = cfg.Bind("Advanced: Movement", "Fade at low fps", true, Plugin.Adv("Lowers Strength smoothly as the game's frame rate drops: full at Fade full at fps and above, Fade lowest share x Strength at Fade lowest at fps and below. The movement warp is what leaves fringes around objects you pass, and at low fps each game picture is stretched much further. Not used during the side-by-side demo. Off: Strength at every frame rate, as before."));
            FadeFullFps = cfg.Bind("Advanced: Movement", "Fade full at fps", 60f, Plugin.Adv("Game fps at and above which the full Strength is used."));
            FadeFloorFps = cfg.Bind("Advanced: Movement", "Fade lowest at fps", 30f, Plugin.Adv("Game fps at and below which only Fade lowest share x Strength is used."));
            FadeFloor = cfg.Bind("Advanced: Movement", "Fade lowest share", 0.25f, Plugin.Adv("Share of Strength kept at and below Fade lowest at fps (0 = no movement warp there, 1 = no fade)."));
            FadeNearWalls = cfg.Bind("Advanced: Movement", "Fade near walls", false, Plugin.Adv("New in 0.7.0. Turns the movement warp down as you get close to a wall or other surface in front of you. Close up, the wall slides so far per frame that a stretched copy of it shows beside your gun. Turning is not affected. Off: as before."));
            NearMaxSlide = cfg.Bind("Advanced: Movement", "Near walls: most slide (% of screen)", 0.8f, Plugin.Adv("With Fade near walls on: the furthest the movement warp may slide the nearest surface in front of you, as a share of the screen height. Lower: thinner fringe beside the gun close to walls, less smooth strafing there. Higher: the other way round.", new AcceptableValueRange<float>(0.1f, 10f)));
            OverlayGate.Enabled = cfg.Bind("Advanced: Movement", "Pause during screen effects", true, Plugin.Adv("Fades the movement warp out over half a second while the game shows the red low-health veins, the wobble, the motion blur or the double vision, and back in when they end. These effects are part of the picture that gets warped, so while running they would be dragged along and flicker. Turning stays smooth. Off: the movement warp keeps running, as before."));
            QuickStop = cfg.Bind("Advanced: Movement", "Quick stop", false, Plugin.Dev("New in 0.7.0, not yet tried in a raid. When you slow down, stop or switch between A and D, the extra frames stop pushing the camera the old way at once, instead of easing out over the Smoothing time. That easing is what makes the picture buzz back and forth on short A/D taps. Speeding up is still smoothed as before. May make the movement warp a little weaker while running on uneven ground. Off: as before."));
            NoGuess = cfg.Bind("Advanced: Movement", "Movement without guessing", false, Plugin.Dev("New in 0.7.0, experimental, not yet tried in a raid. Instead of guessing where you will be, the extra frames glide to where the game already knows you will be on its next frame, and never past it. Walking and strafing should stop showing double edges, and the picture should not overshoot when you stop. It adds no quickness to movement, only smoothness. Turning is not affected. While it is on, Strength, Max time ahead, Quick stop, Longer movement reach at low fps and Movement follows input delay do not apply to movement (Fade at low fps and Pause during screen effects still do). Needs the new FwNative.dll; with an older one the guessing movement is used and the log says so. Off: same as before."));
            // Advanced: Testing / Log pauses is bound by Plugin.Awake (menu order).
        }

        // ---- Advanced: Movement / Movement without guessing (0.7.0) ----
        // One body-position sample per frame, taken by Update (as early as StartOfPostLateUpdate via EarlySample, before
        // look-ahead turns the player root about the camera, which moves the root's position). The render hook sends frame F
        // with moveEnable = 2 and a new serial S tied to F's sample (TakeSerial); at the next frame's sample the step
        // P(F+1) - P(F) goes to the native side as FwSetNextMove(S, ...) (NextMoveStep), so the steps chain without gaps.
        public static ConfigEntry<bool> NoGuess;
        /// <summary>Movement without guessing is switched on and FwNative.dll supports it.</summary>
        public static bool NoGuessActive => NoGuess != null && NoGuess.Value && Plugin.NativeHasNextMove && Plugin.NativeHasMovement && !_nmBroken;
        static int _sampleFrame = int.MinValue;
        static Vector3 _samplePos;
        static Player _samplePlayer;
        static bool _pend, _nmBroken, _nmUnsupportedLogged;
        static int _nmSerial = 1, _pendSerial, _pendFrame = int.MinValue;
        static Vector3 _pendPos;
        static Player _pendPlayer;
        static int _nmSent, _nmSkipped, _nmLookAheadFrames;
        static string _nmLastSkip = "-";
        static float _nmLastDx, _nmLastDz, _nmLastDtMs, _nmDriftLast, _nmDriftMax;

        /// <summary>From LookAhead.Apply at StartOfPostLateUpdate (whatever the look-ahead setting), before anything is turned.
        /// Takes this frame's position sample and sends the step for the previous frame's serial. Does nothing with Movement
        /// without guessing off or unsupported. Never throws.</summary>
        public static void EarlySample()
        {
            try
            {
                if (!NoGuessActive || Plugin.Enabled == null || !Plugin.Enabled.Value) return;
                Update();
            }
            catch (Exception e) { NoGuessFail("EarlySample", e); }
        }

        static void NoGuessFail(string where, Exception e)
        {
            _nmBroken = true; _pend = false;
            try { Plugin.Log.LogError("Movement without guessing: off for this session after an error in " + where + " (the guessing movement is used): " + e); } catch { }
        }

        /// <summary>Plugin.Awake after the FwHasNextMove probe, and on every switch of the setting: one log line when the
        /// setting is on but FwNative.dll cannot do it.</summary>
        public static void NoGuessSupportLog()
        {
            if (NoGuess == null || !NoGuess.Value || _nmUnsupportedLogged || (Plugin.NativeHasNextMove && Plugin.NativeHasMovement)) return;
            _nmUnsupportedLogged = true;
            Plugin.Log.LogWarning("Movement without guessing: this FwNative.dll does not support it (older build); the guessing movement warp is used, as before");
        }

        /// <summary>In Update, after UpdateImpl (so this frame's holds are known): the step for the serial sent last frame.</summary>
        static void NextMoveStep(int frame)
        {
            if (!_pend) return;
            _pend = false;
            float dtMs = Time.unscaledDeltaTime * 1000f;
            int code = WarpMath.NextMoveHeld;
            float dx = 0f, dz = 0f;
            if (_sampleFrame == frame)
                code = WarpMath.NextMove(_pendFrame, frame, ReferenceEquals(_samplePlayer, _pendPlayer), Allowed, _pendPos.x, _pendPos.z,
                                         _samplePos.x, _samplePos.z, dtMs, FpsFade() * OverlayGate.Multiplier, out dx, out dz);
            if (code != WarpMath.NextMoveOk) { _nmSkipped++; _nmLastSkip = WarpMath.NextMoveReason(code); return; }
            try { Native.FwSetNextMove(_pendSerial, dx, 0f, dz, dtMs); }
            catch (EntryPointNotFoundException) { _nmBroken = true; Plugin.Log.LogWarning("Movement without guessing: FwNative.dll has no FwSetNextMove; the guessing movement warp is used, as before"); return; }
            _nmSent++; _nmLastDx = dx; _nmLastDz = dz; _nmLastDtMs = dtMs;
        }

        /// <summary>Render hook, a frame that sends movement: a new serial tied to this frame's position sample (always >= 2, so it
        /// never reads as the look-ahead flag 1 of the same field). 0 = no sample this frame (the frame keeps moveEnable 1).</summary>
        internal static int TakeSerial(bool lookAheadTurned)
        {
            int frame = Time.frameCount;
            if (_sampleFrame != frame || _nmBroken) return 0;
            if (++_nmSerial < 2) _nmSerial = 2;
            _pend = true; _pendSerial = _nmSerial; _pendFrame = frame; _pendPos = _samplePos; _pendPlayer = _samplePlayer;
            if (lookAheadTurned) _nmLookAheadFrames++;
            // Check that the early sample still is where the body is now, at the render hook (nothing should move it in between).
            // Not on a look-ahead frame: the root is turned about the camera right now, which moves its position on purpose.
            if (!lookAheadTurned) try
            {
                Player p = LocalPlayer();
                if (p != null && ReferenceEquals(p, _samplePlayer) && p.MovementContext != null)
                {
                    Vector3 now = p.MovementContext.TransformPosition;
                    float ex = now.x - _samplePos.x, ez = now.z - _samplePos.z;
                    _nmDriftLast = Mathf.Sqrt(ex * ex + ez * ez);
                    if (_nmDriftLast > _nmDriftMax) _nmDriftMax = _nmDriftLast;
                }
            }
            catch (Exception) { }
            return _nmSerial;
        }

        static string NoGuessStatus()
        {
            if (NoGuess == null || !NoGuess.Value) return "";
            if (!Plugin.NativeHasNextMove || !Plugin.NativeHasMovement) return " | movement without guessing: not supported by this FwNative.dll, guessing in use";
            if (_nmBroken) return " | movement without guessing: off after an error, guessing in use";
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                " | movement without guessing: last frame {9} | next positions sent {0}, skipped {1} (last: {2}), of the frames sent {3} turned by look-ahead | last step ({4:F1},{5:F1}) cm in {6:F1} ms | sample drift {7:F1} mm (max {8:F1})",
                _nmSent, _nmSkipped, _nmLastSkip, _nmLookAheadFrames, _nmLastDx * 100f, _nmLastDz * 100f, _nmLastDtMs, _nmDriftLast * 1000f, _nmDriftMax * 1000f,
                WarpHook.MoveModeSent == 2 ? "gliding to the next position" : WarpHook.MoveModeSent == 1 ? "guessing (no position sample)" : "no movement sent");
        }

        static Player LocalPlayer()
        {
            if (!Singleton<GameWorld>.Instantiated) return null;
            GameWorld gw = Singleton<GameWorld>.Instance;
            return gw != null ? gw.MainPlayer : null;
        }

        static void Close(string why) { Allowed = false; Reason = why; Velocity = Vector3.zero; _filt = Vector3.zero; }

        /// <summary>Once per rendered frame from the render hook. Safe to call more than once per frame (only the first counts).</summary>
        public static void Update()
        {
            int frame = Time.frameCount;
            if (frame == _lastFrame) return;
            bool consecutive = frame == _lastFrame + 1;
            _lastFrame = frame;
            OverlayGate.Frame();        // own try/catch: a failure leaves the multiplier at 1, the tracker is not affected
            if (_broken) { Close("error (see log)"); }
            else
            {
                try { UpdateImpl(consecutive); }
                catch (Exception e) { _broken = true; Close("error"); Plugin.Log.LogError("MoveTracker: disabled after exception: " + e); }
            }
            if (NoGuessActive)
            {
                try { NextMoveStep(frame); }
                catch (Exception e) { NoGuessFail("NextMoveStep", e); }
            }
            PauseLog.AfterMove();       // own try/catch: logging can never break the frame or the tracker
        }

        static void UpdateImpl(bool consecutive)
        {
            SnapHave = false;
            if (!Wanted) { _havePrev = false; Close(Enabled != null && Enabled.Value ? "off on the built-in warp" : "off in config"); return; }
            Player p = LocalPlayer();
            if (p == null) { _havePrev = false; Close("no player"); return; }
            MovementContext mc = p.MovementContext;
            if (mc == null) { _havePrev = false; Close("no movement context"); return; }
            BaseMovementState snapSt = mc.CurrentState;
            SnapHave = true; SnapHasState = snapSt != null; SnapState = snapSt != null ? snapSt.Name : EPlayerState.None;
            SnapGrounded = mc.IsGrounded; SnapFreefall = mc.FreefallTime;
            bool inVaultOn = InVault != null && InVault.Value;
            // Vault/climb edges (entering or leaving ClimbOver, ClimbUp, VaultingFallDown, VaultingLanding): compared below.
            bool vaultEdge = SnapHasState && _havePrevState && SnapState != _prevStateName && (IsVaultState(SnapState) || IsVaultState(_prevStateName));
            bool vaultNow = SnapHasState && IsVaultState(SnapState);
            _prevStateName = SnapState; _havePrevState = SnapHasState;
            float dt = Time.deltaTime;
            Vector3 pos = mc.TransformPosition;
            _sampleFrame = Time.frameCount; _samplePos = pos; _samplePlayer = p;   // Movement without guessing: this frame's sample
            float eyeY = EyeHeight(p, pos.y);
            bool inAirOn = InAir != null && InAir.Value;
            bool wantVert = inAirOn && InAirVertical != null && InAirVertical.Value;
            bool air = !mc.IsGrounded;
            // A frame we did not see (hook skipped, warp off) or a new player: start over, no velocity this frame.
            if (!_havePrev || !consecutive || !ReferenceEquals(p, _prevPlayer) || dt <= 1e-5f)
            {
                _prev = pos; _prevEyeY = eyeY; _havePrev = true; _prevPlayer = p; _raw = Vector3.zero;
                _rawVy = _prevRawVy = 0f; _wasAir = air; _airFrames = 0; _vertActive = false; _landHold = 0; _vertHold = 0;
                Close("starting"); return;
            }
            float prevRawX = _raw.x, prevRawZ = _raw.z;    // last frame's horizontal body speed (Close() does not reset it)
            _raw = (pos - _prev) / dt;
            _prev = pos;
            _prevRawVy = _rawVy; _rawVy = _raw.y;
            float eyeVy = (eyeY - _prevEyeY) / dt;
            _prevEyeY = eyeY;
            _raw.y = 0f;                                    // stairs: the camera height is SmoothDamped (Player.cs:25913)
            if (_raw.sqrMagnitude > 12f * 12f) _hold = 10;  // teleport / snap (horizontal only: a long fall passes 12 m/s)
            // Vertical teleport: only where vertical is used (in the air) and only the vertical part is paused. On the ground a
            // stair step-up or ground snap moves the body y in one frame (> 40 m/s above ~235 fps); _raw.y = 0 already covers it.
            if (wantVert && air && Mathf.Abs(_rawVy) > VerticalTeleport) _vertHold = Math.Max(_vertHold, VerticalHoldFrames);

            // In the air (recon: JumpPlayerState / FallDown / JumpLandingState, MovementContext.ApplyGravity, Player.HeightInterpolation):
            // * Horizontal: JumpPlayerState.ProcessJumpMovement moves the body by _initialNormalizedDirection * _currentMagnitude, the
            //   magnitude Lerped by AIR_LERP: close to constant, the best case for extrapolation. Same body-delta signal as on foot.
            // * Vertical: lift + gravity on the body, but the camera does not follow the body y directly: HeightInterpolation
            //   SmoothDamps PlayerBones.AnimatedTransform.localPosition.y (0.066 s, clamped to +-0.2 m) against every body y change,
            //   in the air too. So the camera's own vertical speed is d/dt(body y + that offset) (EyeHeight). On landing the body
            //   stops dead while that offset (camera up to 0.2 m above the body) damps out over ~0.1 s; on lift-off the camera lags.
            //   Vertical is therefore opt-in, only in Jump/FallDown while off the ground, cut to 0 at once (no filter tail) on the
            //   ground, and paused after an abrupt change of the body's vertical speed (lift-off, head bump, landing).
            // * JumpLandingState is plain grounded root motion (ProcessAnimatorMovement), like Run.
            _airFrames = air ? _airFrames + 1 : 0;
            bool landed = _wasAir && !air;
            _wasAir = air;
            if (wantVert && air && Mathf.Abs(_rawVy - _prevRawVy) > VerticalStep) _vertHold = VerticalHoldFrames;
            if (landed && inAirOn)
            {
                // The native presenter may low-pass the velocity (tuning 22): only a frame with moveEnable = 0 drops its tail,
                // so a landing after vertical was sent closes the gate for a few frames (the horizontal filter keeps running).
                if (_vertActive) _landHold = LandingHoldFrames;
                // Position jump on touchdown (depenetration, ground snap): compare with what was sent last frame.
                float hx = _raw.x - _filt.x, hz = _raw.z - _filt.z;
                if (Allowed && hx * hx + hz * hz > LandingStep * LandingStep) _hold = Math.Max(_hold, LandingJumpHoldFrames);
            }

            // Vault (Movement/InVault): same position-jump protection as on landing, on every vault frame and on the frames the
            // state enters or leaves a vault/climb state (capsule resize, vertical depenetration switched off/on, root motion of
            // a new animation). Teleports (> 12 m/s) are already covered above. Compared with last frame's raw speed, not with
            // _filt: Close() zeroes _filt, so after a hold that test would trip again on every reopen at running speed.
            if (inVaultOn && (vaultNow || vaultEdge) && Allowed)
            {
                float vx = _raw.x - prevRawX, vz = _raw.z - prevRawZ;
                if (vx * vx + vz * vz > LandingStep * LandingStep) _hold = Math.Max(_hold, LandingJumpHoldFrames);
            }

            string why = Gate(p, mc, inAirOn, inVaultOn);
            if (why == null && _hold > 0) why = "position jump (" + _hold + " frames)";
            if (_hold > 0) _hold--;
            if (why != null) { _vertActive = false; _landHold = 0; if (_vertHold > 0) _vertHold--; Close(why); return; }

            BaseMovementState st = mc.CurrentState;    // not null: Gate checked it
            bool airState = st.Name == EPlayerState.Jump || st.Name == EPlayerState.FallDown;
            bool vert = wantVert && air && airState && _airFrames >= AirFramesBeforeVertical && _vertHold == 0 && _landHold == 0;
            if (_vertHold > 0) _vertHold--;

            float tau = Mathf.Max(1f, FilterMs.Value) * 0.001f;
            float a = 1f - Mathf.Exp(-dt / tau);
            Vector3 target = new Vector3(_raw.x, vert ? Mathf.Clamp(eyeVy, -VerticalClamp, VerticalClamp) : 0f, _raw.z);
            if (!vert) _filt.y = 0f;                       // never a vertical tail on the ground or outside a jump/fall
            if (QuickStop != null && QuickStop.Value)
            {
                // Quick stop (0.7.0): drops and reversals of the horizontal speed are followed at once, rises as before.
                WarpMath.QuickStopStep(ref _filt.x, ref _filt.z, target.x, target.z, a);
                _filt.y += (target.y - _filt.y) * a;
            }
            else _filt += (target - _filt) * a;
            float max = Mathf.Max(0.1f, MaxSpeed.Value);
            float h2 = _filt.x * _filt.x + _filt.z * _filt.z;
            if (h2 > max * max) { float k = max / Mathf.Sqrt(h2); _filt.x *= k; _filt.z *= k; }   // horizontal clamp (= the old full clamp while y = 0)
            _filt.y = Mathf.Clamp(_filt.y, -VerticalClamp, VerticalClamp);
            _vertActive = vert;

            if (_landHold > 0) { _landHold--; Allowed = false; Velocity = Vector3.zero; Reason = "landing (vertical cut)"; return; }
            Velocity = _filt; Allowed = true; Reason = "ok";
        }

        /// <summary>World y of the camera's parent height as the game smooths it: body y plus the HeightInterpolation offset
        /// on PlayerBones.AnimatedTransform (Player.cs:25913-25923). Falls back to the body y.</summary>
        static float EyeHeight(Player p, float bodyY)
        {
            try
            {
                PlayerBones b = p.PlayerBones;
                if (b == null || b.AnimatedTransform == null || b.AnimatedTransform.Original == null) return bodyY;
                return bodyY + b.AnimatedTransform.localPosition.y;
            }
            catch (Exception) { return bodyY; }
        }

        static bool IsVaultState(EPlayerState s)
        {
            return s == EPlayerState.ClimbOver || s == EPlayerState.ClimbUp || s == EPlayerState.VaultingFallDown || s == EPlayerState.VaultingLanding;
        }

        // MovementWarpAllowed. null = allowed. inAir (Movement/InAir): jump, fall and landing pass.
        // inVault (Movement/InVault), from the game code (Assembly-CSharp, EFT.VaultState / ClimbState / VaultingMovementState):
        // * ClimbOver (VaultState) and ClimbUp (ClimbState) move the body by the animator's root motion
        //   (MovementState.ProcessAnimatorMovement -> PlayerAnimatorDeltaPosition -> VaultingMovementState.ApplyMotion ->
        //   CharacterController.Move), i.e. the same kind of signal as Run, just less steady; no scripted position curve.
        //   VaultingFallDown is a plain MovementState (root motion + gravity), VaultingLanding a JumpLandingState.
        // * Mouse: VaultState.Rotate / ClimbState.Rotate drop the mouse when the obstacle is at least MaxWithoutHandHeight
        //   (0.65 m in the SPT globals), and Enter then sets MovementContext.RotationAction = RotateAction, which turns the
        //   camera container to a cached rotation blended by the animator's MOUSE_LOOK_CURVE. Below that height the mouse
        //   turns the camera as usual (RotationAction stays MovementContext.DefaultRotationFunction).
        // So: low vaults/climbs may pass with InVault on; whenever RotationAction is not the default one the camera is scripted
        // and the movement warp stays paused.
        static string Gate(Player p, MovementContext mc, bool inAir, bool inVault)
        {
            if (p.HealthController == null || !p.HealthController.IsAlive) return "dead";
            if (p.PointOfView != EPointOfView.FirstPerson) return "not first person";
            if (p.BtrState != EPlayerBtrState.Outside) return "BTR";
            if (mc.CharacterController is SimpleCharacterController scc && scc.IsMoveIgnored) return "move ignored";
            BaseMovementState st = mc.CurrentState;
            if (st == null) return "no state";
            bool vaultPass = inVault && IsVaultState(st.Name);
            // JumpPlayerState sets FreefallTime = deltaTime even while grounded, so with InAir the whole test is skipped
            // (the state switch below still decides which states may move the camera). Same for vault states with InVault.
            if (!inAir && !vaultPass && (!mc.IsGrounded || mc.FreefallTime > 0f)) return "not grounded";
            if (mc.IsInMountedState) return "mounted";
            if (mc.StationaryWeapon != null) return "stationary weapon";
            switch (st.Name)
            {
                case EPlayerState.Idle: case EPlayerState.Run: case EPlayerState.Sprint:
                case EPlayerState.ProneMove: case EPlayerState.ProneIdle:
                case EPlayerState.Transition: case EPlayerState.Loot: case EPlayerState.Pickup:
                case EPlayerState.Open: case EPlayerState.Close: case EPlayerState.Unlock:
                case EPlayerState.DoorInteraction: case EPlayerState.Plant: case EPlayerState.BlindFire:
                    return null;
                case EPlayerState.Jump: case EPlayerState.FallDown: case EPlayerState.JumpLanding:
                    return inAir ? null : "state " + st.Name;
                case EPlayerState.ClimbOver: case EPlayerState.ClimbUp:
                case EPlayerState.VaultingFallDown: case EPlayerState.VaultingLanding:
                    if (!inVault) return "state " + st.Name;
                    if (!ReferenceEquals(mc.RotationAction, MovementContext.DefaultRotationFunction)) return "state " + st.Name + " (high: camera turned by the game)";
                    return null;
                default:
                    return "state " + st.Name;     // prone transitions, roll, sidestep, stationary, mounting, approach, breach
            }
        }

        public static string Status()
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "move: {0}{5} | v ({1:F2},{2:F2}) {3:F2} m/s raw {4:F2} m/s{6} | strength in use {7:F2} (fade {8:F2})",
                Reason, Velocity.x, Velocity.z, Velocity.magnitude, _raw.magnitude, _airFrames > 0 ? " (air)" : "",
                _vertActive ? string.Format(System.Globalization.CultureInfo.InvariantCulture, " vy {0:F2} (body {1:F2})", Velocity.y, _rawVy) : "",
                EffectiveStrength, FpsFade()) + OverlayGate.Status()
                + string.Format(System.Globalization.CultureInfo.InvariantCulture, " | movement sent {0:F2} m/s for up to {1:F0} ms{2}{3}",
                    WarpHook.MoveSentSpeed, WarpHook.MoveSentMaxMs, QuickStop != null && QuickStop.Value ? " (quick stop)" : "",
                    LowFpsReach != null && LowFpsReach.Value ? " (longer reach at low fps)" : "") + NoGuessStatus();
        }
    }

    /// <summary>Advanced: Movement / Pause during screen effects. The low-health veins (EffectsController.cc_Blend_0), CC_Wiggle,
    /// the colour-accumulation MotionBlur and CC_DoubleVision are drawn on the FPS camera BEFORE SSAAImpl, i.e. inside the
    /// picture the hook captures, so the movement warp drags them with the world (they flicker while running). While any of
    /// them is active on the hooked camera, Multiplier ramps to 0 over RampSeconds (and back to 1 when they end); MoveTracker
    /// folds it into EffectiveStrength. With velocity x 0 the native side (fwnative.cpp filterVelocity, 2 cm/s rule) sends no
    /// translation to the single warp nor to the presenter's extra frames, so tuning key 21 needs no change.
    /// All game access is by reflection on EffectsController's private fields, looked up once per attached camera. Any
    /// failure logs one line and leaves Multiplier at 1 (= the old behaviour). Setting off: nothing is looked up, Multiplier = 1.</summary>
    public static class OverlayGate
    {
        public static ConfigEntry<bool> Enabled;
        /// <summary>0..1, multiplied into MoveTracker.EffectiveStrength. Exactly 1 when the setting is off or nothing is active.</summary>
        public static float Multiplier { get; private set; } = 1f;
        /// <summary>True while at least one of the screen effects is active (the multiplier is then ramping toward 0 or at 0).</summary>
        public static bool Closed { get; private set; }
        const float RampSeconds = 0.5f, MinAmount = 0.001f, WiggleMinStr = 0.01f;   // 0.01: the game's own switch-off point for CC_Wiggle.str
        const int RetryFrames = 300, MaxLogLines = 100;

        static readonly string[] Names = { "low-health veins", "wobble", "motion blur", "double vision" };
        static readonly string[] FieldNames = { "cc_Blend_0", "cc_Wiggle_0", "_motionBluer", "cc_DoubleVision_0" };
        static readonly string[] AmountNames = { "amount", "str", "blurAmount", "amount" };
        static System.Reflection.FieldInfo[] _compF, _amountF;   // per index; null = not available (that effect is skipped)
        static AccessTools.FieldRef<object, float>[] _amountRef;  // typed getters for _amountF (null: fall back to GetValue)
        static Type _ctrlType;
        static bool _broken, _typesDone;
        static Camera _cam;
        static Component _ctrl;
        static int _retryAt = int.MinValue, _activeMask, _logLines;
        static bool _missingLogged;

        static void Log(string text)
        {
            if (_logLines >= MaxLogLines) return;
            if (++_logLines == MaxLogLines) text += " (no more screen-effect lines this session)";
            Plugin.Log.LogInfo("Pause during screen effects: " + text);
        }

        static void Reset()
        {
            Multiplier = 1f;
            if (Closed) { Closed = false; _activeMask = 0; }
        }

        /// <summary>Once per frame from MoveTracker.Update. Never throws.</summary>
        public static void Frame()
        {
            if (Enabled == null || !Enabled.Value || _broken || !MoveTracker.Wanted)
            {   // also idle (no lookups) while Warp movement is off: there is nothing to pause then
                if (Closed) Log("off, movement warp back to full");
                Reset(); return;
            }
            try { FrameImpl(); }
            catch (Exception e)
            {
                _broken = true; Reset();
                try { Plugin.Log.LogWarning("Pause during screen effects: off after an error (movement warp not affected): " + e.Message); } catch { }
            }
        }

        static void FrameImpl()
        {
            Camera cam = WarpHook.Cam;
            if (cam == null) { _cam = null; _ctrl = null; if (Closed) Log("no camera, movement warp back to full"); Reset(); return; }
            if (!ReferenceEquals(cam, _cam) || (_ctrl == null && Time.frameCount >= _retryAt) || (!ReferenceEquals(_ctrl, null) && _ctrl == null))
            {
                if (!ReferenceEquals(cam, _cam) && Closed) Log("camera changed, movement warp back to full");
                if (!ReferenceEquals(cam, _cam)) Reset();
                _cam = cam;
                Lookup(cam);
            }
            int mask = 0;
            if (_ctrl != null)
            {
                for (int i = 0; i < 4; i++)
                {
                    // Re-read the controller's field each frame (reference type, no boxing): a re-run EffectsController.Init
                    // on the same camera adds new components and only the field knows which one is live.
                    Behaviour b = _compF[i] != null ? _compF[i].GetValue(_ctrl) as Behaviour : null;
                    if (b == null || !b.isActiveAndEnabled) continue;           // Unity null: destroyed components count as off
                    if (i == 0 && OverlayRedraw.VeinsRedrawn) continue;         // veins drawn after the warp (OverlayRedraw)
                    if (_amountF[i] == null) { mask |= 1 << i; continue; }      // no amount field: enabled is enough
                    float a;
                    if (_amountRef[i] != null)
                    {
                        try { a = _amountRef[i](b); }                            // typed accessor: no boxing while an effect shows
                        catch { _amountRef[i] = null; object v0 = _amountF[i].GetValue(b); a = v0 is float f0 ? f0 : 1f; }
                    }
                    else { object v = _amountF[i].GetValue(b); a = v is float f ? f : 1f; }
                    if (a > (i == 1 ? WiggleMinStr : MinAmount)) mask |= 1 << i;
                }
            }
            bool closed = mask != 0;
            if (mask != _activeMask)
            {
                if (closed) Log((Closed ? "now " : "fading out the movement warp: ") + Describe(mask) + " active");
                else Log("screen effects ended, fading the movement warp back in");
                _activeMask = mask;
            }
            Closed = closed;
            float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0f, 0.1f);
            Multiplier = Mathf.MoveTowards(Multiplier, closed ? 0f : 1f, dt / RampSeconds);
        }

        static string Describe(int mask)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < 4; i++) if ((mask & (1 << i)) != 0) { if (sb.Length > 0) sb.Append(", "); sb.Append(Names[i]); }
            return sb.ToString();
        }

        static void Lookup(Camera cam)
        {
            _ctrl = null;
            if (!_typesDone)
            {
                _typesDone = true;
                _ctrlType = AccessTools.TypeByName("EffectsController");
                if (_ctrlType == null) { _broken = true; Plugin.Log.LogWarning("Pause during screen effects: EffectsController not found in this game version; feature off (movement warp not affected)"); return; }
                _compF = new System.Reflection.FieldInfo[4]; _amountF = new System.Reflection.FieldInfo[4];
                _amountRef = new AccessTools.FieldRef<object, float>[4];
                var missing = new StringBuilder();
                for (int i = 0; i < 4; i++)
                {
                    System.Reflection.FieldInfo fi = AccessTools.Field(_ctrlType, FieldNames[i]);
                    if (fi == null || !typeof(Behaviour).IsAssignableFrom(fi.FieldType)) { if (missing.Length > 0) missing.Append(", "); missing.Append(Names[i]); continue; }
                    _compF[i] = fi;
                    System.Reflection.FieldInfo af = AccessTools.Field(fi.FieldType, AmountNames[i]);
                    _amountF[i] = af != null && af.FieldType == typeof(float) ? af : null;
                    if (_amountF[i] != null) { try { _amountRef[i] = AccessTools.FieldRefAccess<object, float>(_amountF[i]); } catch { _amountRef[i] = null; } }
                }
                if (missing.Length > 0) Plugin.Log.LogWarning("Pause during screen effects: not found in this game version, not watched: " + missing);
            }
            Component c = cam.GetComponent(_ctrlType);
            if (c == null)
            {
                _retryAt = Time.frameCount + RetryFrames;
                if (!_missingLogged) { _missingLogged = true; Log("no EffectsController on the camera yet, will look again"); }
                return;
            }
            _ctrl = c;
        }

        public static string Status()
        {
            if (Multiplier >= 1f && !Closed) return "";
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, " | screen effects: {0} (movement x{1:F2})",
                Closed ? Describe(_activeMask) : "ended", Multiplier);
        }
    }

    /// <summary>Per-frame states in which the warp (and so the presenter's extra frames) must be off.</summary>
    public static class SceneGates
    {
        public static ConfigEntry<bool> EyePoseCheck, OffWhileScoped, StateChecks;
        public static string LastReason { get; private set; }
        public static string Status() => string.Format(System.Globalization.CultureInfo.InvariantCulture, "eye pose {0:F3} m {1:F2} deg", LastPoseDist, LastPoseAngle);
        static AccessTools.FieldRef<PlayerCameraController, CameraState> _stateOf;
        static bool _stateRefFailed, _broken;
        static Player _pccOwner; static PlayerCameraController _pcc;
        static int _poseFails;
        public static float LastPoseDist, LastPoseAngle;

        public static void BindConfig(ConfigFile cfg)
        {
            EyePoseCheck = cfg.Bind("Advanced: Safety", "Camera at eyes check", true, Plugin.Adv("Warps only while the game camera sits at your eyes (skips the hideout overview, debug cameras and cutscenes). Loose: 1 m or 25 degrees for 3 frames in a row."));
            StateChecks = cfg.Bind("Advanced: Safety", "Camera state check", true, Plugin.Adv("No warp while the camera is not in first-person view (free camera), while the game turns you toward a door or object, and while thermal goggles hold a frozen frame."));
            OffWhileScoped = cfg.Bind("Advanced: Safety", "Off in magnified scopes", false, Plugin.Adv("No warp while you look through a magnified scope (the lens itself is always kept out of the warp)."));
            WarpPause.NightVision = cfg.Bind("Advanced: Safety", "Night vision and thermal", NightVisionWarp.PauseWarp, Plugin.Adv("Pause warp: while night vision or thermal goggles are on, Frame Warp steps aside and you see the game's own picture (no re-aim, no extra frames). It starts again by itself about a quarter second after you flip them up. The goggles' grain and dark surround are part of the picture, so the warp would drag them. Warp (experimental): keeps warping, as before, with those artefacts."));
            WarpPause.FlashBurn = cfg.Bind("Advanced: Safety", "Pause during flash burn", true, Plugin.Adv("Pauses Frame Warp, turning included, while the bright spots a flashbang burns into your eyes are clearly on screen, and starts it again about a quarter second after they have mostly faded. The game fades the spots slowly, so after a strong flash this can last a while. The spots sit at a fixed place on the screen, so the warp would drag them and they would flicker. The white flash itself is not affected by the warp. Off: the warp keeps running, as before."));
            EffectWatch.PauseFor = cfg.Bind("Advanced: Safety", "Pause warp for these effects", "", Plugin.Adv("Names of screen effects, separated by commas (for example CC_Frost, PainScreen). While one of them is on, Frame Warp steps aside and you see the game's own picture, as with night vision. Take the names from the log line 'screen effect not known to Frame Warp'. An effect that is always on stops the warp for good. Empty: nothing is paused, as before."));
            EffectWatch.LogUnknown = cfg.Bind("Advanced: Safety", "Log unknown screen effects", true, Plugin.Adv("Writes one log line per raid for each screen effect on the game camera that Frame Warp does not know, for example one added by another mod. Such effects can flicker or slide on the extra frames. Off: no check, as before."));
        }

        /// <summary>null = warp allowed. Call from the render hook with the hooked camera.</summary>
        public static string Check(Camera cam)
        {
            // Night vision / thermal / flash burn pause first, outside _broken: look-ahead must see it even when the other
            // checks are off, or it could render a turned frame that the hook then shows without its warp. Never throws.
            LastReason = WarpPause.Check(cam);
            if (LastReason == null && !_broken)      // a broken check must not take the proven warp down with it
            {
                try { LastReason = CheckImpl(cam); }
                catch (Exception e) { _broken = true; Plugin.Log.LogError("SceneGates: disabled after exception (warp stays on): " + e); }
            }
            PauseLog.AfterGate(LastReason);     // own try/catch
            return LastReason;
        }

        static string CheckImpl(Camera cam)
        {
            if (!Singleton<GameWorld>.Instantiated) return "no raid";
            Player p = Singleton<GameWorld>.Instance?.MainPlayer;
            if (p == null) return "no player";
            if (!StateChecks.Value) return EyeCheck(cam, p);
            CameraManager cm = CameraManager.instance;      // the field: CameraManager.Instance would create one
            if (cm != null)
            {
                ThermalVision tv = cm.ThermalVision;
                if (tv != null && tv.On && tv.IsFpsStuck) return "thermal stuck-fps (held frame)";
                if (OffWhileScoped.Value && cm.OpticCameraManager != null && cm.OpticCameraManager.CurrentOpticSight != null) return "scoped (Advanced: Safety / Off in magnified scopes)";
            }
            if (p.CurrentManagedState != null && p.CurrentManagedState.Name == EPlayerState.Approach) return "approach (forced rotation)";

            // Deterministic: the camera controller must be in its first-person state (PlayerCameraController._currentCameraState).
            if (!ReferenceEquals(p, _pccOwner)) { _pccOwner = p; _pcc = p.GetComponent<PlayerCameraController>(); }
            if (_pcc != null && !_stateRefFailed)
            {
                if (_stateOf == null)
                {
                    try { _stateOf = AccessTools.FieldRefAccess<PlayerCameraController, CameraState>("_currentCameraState"); }
                    catch (Exception e) { _stateRefFailed = true; Plugin.Log.LogWarning("SceneGates: PlayerCameraController._currentCameraState not reachable (" + e.Message + "); camera-state check skipped"); }
                }
                if (_stateOf != null)
                {
                    CameraState s = _stateOf(_pcc);
                    if (s != null && !(s is FirstPersonCameraState)) return "camera state " + s.GetType().Name;
                }
            }

            return EyeCheck(cam, p);
        }

        static string EyeCheck(Camera cam, Player p)
        {
            // Loose eye-pose check with hysteresis: the recon could not prove the update order of the Cam bone.
            Transform eye = p.CameraPosition;
            if (EyePoseCheck.Value && eye != null && cam != null)
            {
                LastPoseDist = Vector3.Distance(cam.transform.position, eye.position);
                LastPoseAngle = Quaternion.Angle(cam.transform.rotation, eye.rotation);
                if (LastPoseDist > 1f || LastPoseAngle > 25f) { if (++_poseFails >= 3) return "camera is not at the player's eye"; }
                else _poseFails = 0;
            }
            return null;
        }
    }

    public enum NightVisionWarp
    {
        [System.ComponentModel.Description("Pause warp")] PauseWarp = 0,
        [System.ComponentModel.Description("Warp (experimental)")] WarpExperimental = 1
    }

    /// <summary>Advanced: Safety / Night vision and thermal, and / Pause during flash burn. While one of them applies, the
    /// render hook shows the game's own picture: no single warp, no render event, so the presenter makes no extra frames
    /// (presenter.cpp: a game Present without this frame's event clears snapValid/finValid). SceneGates.Check returns the
    /// same reason, so look-ahead does not turn the frame either.
    /// * Night vision: the NV tint and its per-frame random grain (SSAAPropagator, before every image effect), the goggles
    ///   surround (TextureMask, effect #34) and the thermal passes are all baked into the picture before the capture point
    ///   (SSAAImpl, #61), so the warp drags the surround and slides the grain.
    /// * Flash burn: EyeBurn (#44) screen-blends spots that EyeBurn.Update draws at fixed screen positions
    ///   (Hidden/EyeBurnScreenEffect: out = 1 - (1-src)(1-burn)), so the warp drags them with the world and they snap back
    ///   on every game frame (from the shader and code; not yet seen in a burst). The white flash (GrenadeFlashScreenEffect, Hidden/WhiteFlash:
    ///   out = src + coef(1-src)) is uniform over the screen, so the warp cannot drag it and it is not watched.
    /// Each part has its own failure flag: an error turns only that part off with one log line. Settings at their "as
    /// before" values: nothing is read and Check returns null.</summary>
    public static class WarpPause
    {
        public static ConfigEntry<NightVisionWarp> NightVision;
        public static ConfigEntry<bool> FlashBurn;
        public const string NightVisionReason = "paused: night vision", ThermalReason = "paused: thermal", FlashReason = "paused: flashbang";
        const float ResumeDelay = 0.25f;        // s after the cause ends: the goggles' switch-off and a last faint spot are not warped
        const float BurnVisible = 0.3f;         // strongest spot's fade factor (1 new .. 0 gone) above which the warp pauses
        static int _frame = -1;
        static string _reason, _held, _logged;
        static float _holdUntil;
        static bool _nvBroken, _burnBroken;
        static int _rimStreak;

        /// <summary>Why the warp is paused this frame (null = not paused). Same answer for every call in one frame. Never throws.</summary>
        public static string Check(Camera cam)
        {
            int f = Time.frameCount;
            if (f == _frame) return _reason;
            _frame = f;
            string now = null;
            // 0.7.0 fix: step aside for the goggle rim redraw only when the rim really was held back for it (this or the last
            // frame; this check runs before the effects of this frame are drawn), not merely because the setting is on: a
            // refused or missing rim (thermal without one, stretched rim, other shader) keeps the user's Pause warp choice.
            bool rimHeld = OverlayRedraw.NightVisionRimHeldBack;
            // Only after three frames in a row: a rim that is refused now and then must not switch the pause on and off.
            if (rimHeld) { if (_rimStreak < 1000) _rimStreak++; } else _rimStreak = 0;
            rimHeld = _rimStreak >= 3;
            // Separate try per part: a member missing in this game version only shows up when the method is compiled, here.
            try { if (NightVision != null && NightVision.Value == NightVisionWarp.PauseWarp && !_nvBroken && !rimHeld) now = NightVisionNow(); }
            catch (Exception e) { now = null; _nvBroken = true; try { Plugin.Log.LogWarning("WarpPause: night vision / thermal check off after an error (warp keeps running there, as before): " + e.Message); } catch { } }
            try { if (now == null && FlashBurn != null && FlashBurn.Value && !_burnBroken && !OverlayRedraw.FlashBurnRedrawn) now = BurnNow(cam); }
            catch (Exception e) { now = null; _burnBroken = true; try { Plugin.Log.LogWarning("WarpPause: flash burn check off after an error (warp keeps running there, as before): " + e.Message); } catch { } }
            EffectWatch.Frame(cam);     // never throws; with both of its settings at their defaults-as-before it does nothing
            if (now == null) now = EffectWatch.PauseReason;
            float t = Time.unscaledTime;
            if (now != null) { _held = now; _holdUntil = t + ResumeDelay; }
            else if (_held != null && (t >= _holdUntil || !AnyOn())) _held = null;   // setting switched off: resume at once
            // The rim is now drawn after the warp (it is held back while paused too): a night vision / thermal pause from the
            // frame or two before that ends at once instead of after the quarter-second hold.
            else if (rimHeld && (ReferenceEquals(_held, NightVisionReason) || ReferenceEquals(_held, ThermalReason))) _held = null;
            _reason = now ?? _held;
            if (!ReferenceEquals(_reason, _logged))
            {
                try
                {
                    if (_reason != null) Plugin.Log.LogInfo("WarpPause: " + _reason + " - the game's own picture is shown, no warp and no extra frames");
                    else Plugin.Log.LogInfo("WarpPause: " + (_logged ?? "pause") + " ended - warp resumes");
                }
                catch { }
                _logged = _reason;
            }
            return _reason;
        }

        static bool AnyOn()
        {
            return (NightVision != null && NightVision.Value == NightVisionWarp.PauseWarp && !_nvBroken) || (FlashBurn != null && FlashBurn.Value && !_burnBroken)
                || EffectWatch.PauseOn;
        }

        static string NightVisionNow()
        {
            try
            {
                CameraManager cm = CameraManager.instance;      // the field: CameraManager.Instance would create one
                if (cm == null) return null;
                var nv = cm.NightVision;                    // BSG.CameraEffects.NightVision ("NightVision" here is the setting)
                if (nv != null && nv.On) return NightVisionReason;
                var tv = cm.ThermalVision;
                if (tv != null && tv.On) return ThermalReason;
                return null;
            }
            catch (Exception e)
            {
                _nvBroken = true;
                try { Plugin.Log.LogWarning("WarpPause: night vision / thermal check off after an error (warp keeps running there, as before): " + e.Message); } catch { }
                return null;
            }
        }

        // EyeBurn (Assembly-CSharp, global namespace): private List<EyeBurnSpot> _flashes; public bool IsPaused;
        // EyeBurnSpot: public float StartTime, MaxTime (Time.timeSinceLevelLoad based). A spot's fade factor is
        // 1 - (timeSinceLevelLoad - StartTime) / MaxTime, as in EyeBurn.Update. All by reflection, looked up once.
        static Type _burnType;
        static System.Reflection.FieldInfo _flashesF, _pausedF, _startF, _maxF;
        static bool _burnTypesDone;
        static Camera _burnCam;
        static Behaviour _burn;
        static int _lastSpots;

        static string BurnNow(Camera cam)
        {
            try
            {
                if (!_burnTypesDone)
                {
                    _burnTypesDone = true;
                    _burnType = AccessTools.TypeByName("EyeBurn");
                    Type spot = _burnType != null ? AccessTools.Inner(_burnType, "EyeBurnSpot") : null;
                    _flashesF = _burnType != null ? AccessTools.Field(_burnType, "_flashes") : null;
                    _pausedF = _burnType != null ? AccessTools.Field(_burnType, "IsPaused") : null;
                    _startF = spot != null ? AccessTools.Field(spot, "StartTime") : null;
                    _maxF = spot != null ? AccessTools.Field(spot, "MaxTime") : null;
                    if (_burnType == null || _flashesF == null || _startF == null || _maxF == null || _startF.FieldType != typeof(float) || _maxF.FieldType != typeof(float)
                        || !typeof(Behaviour).IsAssignableFrom(_burnType) || !typeof(System.Collections.IList).IsAssignableFrom(_flashesF.FieldType))
                    {
                        _burnBroken = true;
                        Plugin.Log.LogWarning("WarpPause: EyeBurn not found as expected in this game version; Pause during flash burn is off (warp keeps running, as before)");
                        return null;
                    }
                }
                if (cam == null) return null;
                if (!ReferenceEquals(cam, _burnCam) || _burn == null && (!ReferenceEquals(_burn, null) || Time.frameCount % 300 == 0)) { _burnCam = cam; _burn = cam.GetComponent(_burnType) as Behaviour; _lastSpots = 0; }
                if (_burn == null || !_burn.isActiveAndEnabled) { _lastSpots = 0; return null; }
                if (_pausedF != null && _pausedF.GetValue(_burn) is bool p && p) return null;      // game paused: the game clears the spots
                var list = _flashesF.GetValue(_burn) as System.Collections.IList;
                int n = list != null ? list.Count : 0;
                if (n == 0) { _lastSpots = 0; return null; }
                float tl = Time.timeSinceLevelLoad, best = 0f, bestMax = 0f;
                for (int i = 0; i < n; i++)
                {
                    object s = list[i];
                    if (s == null) continue;
                    float max = (float)_maxF.GetValue(s);
                    if (!(max > 0f)) continue;
                    float k = Mathf.Clamp01(1f - (tl - (float)_startF.GetValue(s)) / max);
                    if (k > best) { best = k; bestMax = max; }
                }
                if (n > _lastSpots)
                {
                    float left = Mathf.Max(0f, (best - BurnVisible) * bestMax);
                    Plugin.Log.LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "WarpPause: flash burn, {0} spot(s), the strongest fades out over {1:F0} s (now {2:F2}); {3}", n, bestMax, best,
                        best > BurnVisible ? "warp paused for about " + left.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " s more" : "too faint, warp not paused"));
                }
                _lastSpots = n;
                return best > BurnVisible ? FlashReason : null;
            }
            catch (Exception e)
            {
                _burnBroken = true;
                try { Plugin.Log.LogWarning("WarpPause: flash burn check off after an error (warp keeps running there, as before): " + e.Message); } catch { }
                return null;
            }
        }
    }

    /// <summary>Advanced: Safety / Log unknown screen effects, and / Pause warp for these effects. Watches the hooked camera:
    /// * Log: once per raid (GameWorld instance) per type, an enabled full-screen effect that Frame Warp does not know: a
    ///   Behaviour whose class (or a base class) has OnRenderImage, or a command buffer at BeforeImageEffects /
    ///   AfterImageEffects. "Known" = a name in KnownNames from one of GameAssemblies (a same-named class from another mod is
    ///   still reported), a name in KnownBuffers, or anything from this mod's own assembly.
    /// * Pause: while a Behaviour on the camera whose type Name or FullName is in the list is enabled, or a command buffer of
    ///   that name sits at one of the two events, WarpPause.Check returns "paused: screen effect NAME" (same path as night
    ///   vision: no single warp, no extra frames, look-ahead does not turn the frame; 0.25 s hold after it ends).
    /// Cost: components and command buffers are listed on a camera change, every RescanFrames frames, and (buffers only)
    /// when Camera.commandBufferCount changes; per frame only isActiveAndEnabled of the few cached hits is read.
    /// Both settings at their "as before" values (list empty, log off): nothing is looked up. Never throws: an error turns
    /// this off with one log line (warp not affected).</summary>
    public static class EffectWatch
    {
        public static ConfigEntry<string> PauseFor;
        public static ConfigEntry<bool> LogUnknown;
        /// <summary>This frame's pause reason (stable string per name), null = no named effect on. Set by Frame.</summary>
        public static string PauseReason { get; private set; }
        public static bool PauseOn => !_broken && _pauseNames.Count > 0;
        const int RescanFrames = 120, MaxLogLines = 40;

        // From the "WarpHook scene: image effect #N" lines of the real install's and the lab copy's LogOutput.log (0.6.4,
        // 0.6.5), checked against the decompiled game (EffectsController / CameraManager look these up on the FPS camera;
        // none of them is added by anything else). Handled: SSAA*, PostProcessLayer (capture point and DLSS), TextureMask (NV
        // surround: night vision pause), EyeBurn (flash burn pause), CC_Blend / CC_Wiggle / MotionBlur / CC_DoubleVision
        // (Pause during screen effects), DeathFade (death gate). The rest are game effects that were on or off in the logged
        // raids and are part of the known picture (known limits: low-health effects shimmer). Effects the game has but that
        // were never seen on the FPS camera (CC_Frost, PainScreen, SunOnGlass, Pixelation, ...) are left out on purpose:
        // if one shows up it is reported. AmplifyMotionEffect (Assembly-CSharp, the game's motion blur, matching the known
        // "AmplifyMotion.Render" buffer) gets OnRenderImage from its base class, so the 0.6.5 scene dump (declared methods
        // only) could not list it; this check walks base classes, so it is listed here to avoid a false report every raid.
        static readonly string[] KnownNames =
        {
            "SSAAPropagatorOpaque", "SSAAPropagator", "SSAAImpl", "PostProcessLayer", "HBAO", "TOD_Scattering", "Undithering",
            "Bloom", "UltimateBloom", "AmbientOcclusion", "PrismEffects", "BloomAndFlares", "Antialiasing", "Tonemapping",
            "DepthOfField", "MotionBlur", "ChromaticAberration", "DesaturateEffect", "FastBlur", "DeathFade", "BloodOnScreen",
            "PostprocessGrayscale", "DistortCameraFX", "TextureMask", "RainScreenDrops", "ScreenWater", "VisorEffect",
            "InfectionEffect", "GrenadeFlashScreenEffect", "EyeBurn", "FrostbiteEffect", "InventoryBlur", "GradingPostFX",
            "CC_Vintage", "CC_BleachBypass", "CC_ContrastVignette", "CC_DoubleVision", "CC_HueFocus", "CC_RadialBlur",
            "CC_Sharpen", "CC_Technicolor", "CC_BrightnessContrastGamma", "CC_FastVignette", "CC_Blend", "CC_Wiggle",
            "AmplifyMotionEffect",
        };
        static readonly string[] GameAssemblies = { "Assembly-CSharp", "Assembly-CSharp-firstpass", "Unity.Postprocessing.Runtime", "AmplifyMotion" };
        // Decompile only (no log lists buffers): PostProcessLayer "Post-processing", VolumetricLightRenderer, AmplifyMotionCamera,
        // NightVision (non-FPS cameras), and this mod's own depth copy (WarpHook.DepthCbName).
        static readonly string[] KnownBuffers = { "FrameWarp depth copy", "Post-processing", "PostRender Volumetric Lights", "AmplifyMotion.Render", "NightVisionCB+1" };
        static readonly UnityEngine.Rendering.CameraEvent[] BufferEvents = { UnityEngine.Rendering.CameraEvent.BeforeImageEffects, UnityEngine.Rendering.CameraEvent.AfterImageEffects };

        sealed class TypeNote { public bool Fx, Known; public string Label; }
        static readonly System.Collections.Generic.Dictionary<Type, TypeNote> _types = new System.Collections.Generic.Dictionary<Type, TypeNote>();
        static readonly System.Collections.Generic.List<Behaviour> _all = new System.Collections.Generic.List<Behaviour>(96);
        static readonly System.Collections.Generic.List<Behaviour> _unknown = new System.Collections.Generic.List<Behaviour>();
        static readonly System.Collections.Generic.List<Behaviour> _pauseHits = new System.Collections.Generic.List<Behaviour>();
        static readonly System.Collections.Generic.List<string> _pauseHitReasons = new System.Collections.Generic.List<string>();
        static readonly System.Collections.Generic.HashSet<string> _pauseNames = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly System.Collections.Generic.HashSet<string> _logged = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        static readonly System.Collections.Generic.Dictionary<string, string> _reasons = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static string _pauseText, _pauseCbHit;
        static Camera _cam;
        static object _world;
        static int _nextScan, _cbCount = -1, _logLines;
        static bool _broken, _listChanged;

        /// <summary>Once per frame from WarpPause.Check (cam = the hooked camera, may be null). Never throws.</summary>
        public static void Frame(Camera cam)
        {
            PauseReason = null;
            if (_broken) return;
            try { FrameImpl(cam); }
            catch (Exception e)
            {
                _broken = true; PauseReason = null; Clear();
                try { Plugin.Log.LogWarning("EffectWatch: unknown screen effect check and Pause warp for these effects are off after an error (warp keeps running, as before): " + e.Message); } catch { }
            }
        }

        static void Clear()
        {
            _cam = null; _all.Clear(); _unknown.Clear(); _pauseHits.Clear(); _pauseHitReasons.Clear(); _pauseCbHit = null; _cbCount = -1;
        }

        static void FrameImpl(Camera cam)
        {
            ParsePauseList();
            bool log = LogUnknown != null && LogUnknown.Value, pause = _pauseNames.Count > 0;
            if (!log && !pause) { if (!ReferenceEquals(_cam, null)) Clear(); return; }
            object world = Singleton<GameWorld>.Instantiated ? (object)Singleton<GameWorld>.Instance : null;
            if (!ReferenceEquals(world, _world)) { _world = world; _logged.Clear(); _logLines = 0; }   // new raid: report again
            if (cam == null) { if (!ReferenceEquals(_cam, null)) Clear(); return; }
            int f = Time.frameCount, cbCount = cam.commandBufferCount;
            if (!ReferenceEquals(cam, _cam) || f >= _nextScan || _listChanged)
            {
                _cam = cam; _listChanged = false; _nextScan = f + RescanFrames;
                ScanComponents(cam, log, pause);
                ScanBuffers(cam, log, pause); _cbCount = cbCount;
            }
            else if (cbCount != _cbCount) { ScanBuffers(cam, log, pause); _cbCount = cbCount; }

            if (log)
            {
                for (int i = _unknown.Count - 1; i >= 0; i--)
                {
                    Behaviour b = _unknown[i];
                    if (b == null) { _unknown.RemoveAt(i); continue; }      // destroyed
                    if (!b.isActiveAndEnabled) continue;
                    _unknown.RemoveAt(i);
                    TypeNote n = Note(b.GetType());
                    if (_logged.Add(n.Label)) Report(n.Label);
                }
            }
            if (pause)
            {
                string r = null;
                for (int i = 0; i < _pauseHits.Count; i++)
                {
                    Behaviour b = _pauseHits[i];
                    if (b != null && b.isActiveAndEnabled) { r = _pauseHitReasons[i]; break; }
                }
                PauseReason = r ?? _pauseCbHit;
            }
        }

        static void ParsePauseList()
        {
            string s = PauseFor != null ? PauseFor.Value : null;
            if (ReferenceEquals(s, _pauseText)) return;
            _pauseText = s; _pauseNames.Clear(); _listChanged = true;
            if (string.IsNullOrEmpty(s)) return;
            foreach (string part in s.Split(','))
            {
                string t = part.Trim();
                if (t.Length > 0) _pauseNames.Add(t);
            }
            if (_pauseNames.Count > 0) { try { Plugin.Log.LogInfo("Pause warp for these effects: watching " + string.Join(", ", _pauseNames)); } catch { } }
        }

        static string ReasonFor(string name)
        {
            if (!_reasons.TryGetValue(name, out string r)) { r = "paused: screen effect " + name; _reasons[name] = r; }
            return r;     // same string object every frame: WarpPause logs only when the reason object changes
        }

        static TypeNote Note(Type t)
        {
            if (_types.TryGetValue(t, out TypeNote n)) return n;
            string asm = t.Assembly.GetName().Name;
            n = new TypeNote
            {
                Fx = HasOnRenderImage(t),
                Known = t.Assembly == typeof(EffectWatch).Assembly || (Array.IndexOf(KnownNames, t.Name) >= 0 && Array.IndexOf(GameAssemblies, asm) >= 0),
                Label = (t.FullName ?? t.Name) + " (from " + asm + ")",
            };
            _types[t] = n;
            return n;
        }

        static bool HasOnRenderImage(Type t)
        {
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.DeclaredOnly | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            for (Type x = t; x != null && x != typeof(MonoBehaviour) && x != typeof(Behaviour); x = x.BaseType)
            {
                try { if (x.GetMethod("OnRenderImage", F) != null) return true; }
                catch (System.Reflection.AmbiguousMatchException) { return true; }
            }
            return false;
        }

        static void ScanComponents(Camera cam, bool log, bool pause)
        {
            _unknown.Clear(); _pauseHits.Clear(); _pauseHitReasons.Clear();
            cam.GetComponents(_all);
            foreach (Behaviour b in _all)
            {
                if (b == null) continue;
                Type t = b.GetType();
                if (pause)
                {
                    if (_pauseNames.Contains(t.Name)) { _pauseHits.Add(b); _pauseHitReasons.Add(ReasonFor(t.Name)); }
                    else if (t.FullName != null && _pauseNames.Contains(t.FullName)) { _pauseHits.Add(b); _pauseHitReasons.Add(ReasonFor(t.FullName)); }
                }
                if (log)
                {
                    TypeNote n = Note(t);
                    if (n.Fx && !n.Known && !_logged.Contains(n.Label)) _unknown.Add(b);
                }
            }
            _all.Clear();       // no references to old components kept between scans
        }

        static void ScanBuffers(Camera cam, bool log, bool pause)
        {
            _pauseCbHit = null;
            foreach (UnityEngine.Rendering.CameraEvent ev in BufferEvents)
            {
                UnityEngine.Rendering.CommandBuffer[] bufs = cam.GetCommandBuffers(ev);
                if (bufs == null) continue;
                foreach (UnityEngine.Rendering.CommandBuffer cb in bufs)
                {
                    if (cb == null) continue;
                    string n = cb.name ?? "";
                    if (pause && _pauseCbHit == null && n.Length > 0 && _pauseNames.Contains(n)) _pauseCbHit = ReasonFor(n);
                    if (log && Array.IndexOf(KnownBuffers, n) < 0 && !n.StartsWith("FrameWarp", StringComparison.Ordinal))   // this mod's own
                    {
                        string label = "command buffer '" + (n.Length > 0 ? n : "(no name)") + "' (at " + (ev == UnityEngine.Rendering.CameraEvent.BeforeImageEffects ? "BeforeImageEffects" : "AfterImageEffects") + ")";
                        if (_logged.Add(label)) Report(label);
                    }
                }
            }
        }

        static void Report(string what)
        {
            if (_logLines >= MaxLogLines) return;
            string text = "screen effect not known to Frame Warp: " + what + " - if it flickers or slides, report this line";
            if (++_logLines == MaxLogLines) text += " (no more of these lines this raid)";
            try { Plugin.Log.LogWarning(text); } catch { }
        }
    }

    /// <summary>Test/LogPauses: a grouped log of every change of MoveTracker.Reason, of the SceneGates result ("aim gate"), of
    /// LateInput ok / not ok, and of jump/fall/landing/vault state and ground changes. Nothing is formatted on a frame without a
    /// change. Lines: at most one per MinFlushInterval (1.5 s = 40 per minute), each with up to MaxEntries changes, the rest
    /// counted. Never throws: a failure turns the log off (and is logged once), the warp is not affected.</summary>
    internal static class PauseLog
    {
        const float MinFlushInterval = 1.5f;    // s between two lines: at most 40 lines per minute
        const float GroupDelay = 0.5f;          // s after the first change of a group, so a jump or vault ends up on one line
        const int MaxEntries = 16;
        static readonly StringBuilder _sb = new StringBuilder(2048);
        static int _entries, _dropped;
        static float _firstEvent = -1f, _lastFlush = -1000f;
        static bool _broken, _haveMove, _haveGate, _haveLate, _lateOk, _haveState, _hasState, _grounded;
        static string _move, _gate;
        static EPlayerState _state;

        static bool On => !_broken && MoveTracker.LogPauses != null && MoveTracker.LogPauses.Value;

        static void Fail(Exception e)
        {
            _broken = true;
            try { Plugin.Log.LogWarning("PauseLog: off after exception (warp not affected): " + e.Message); } catch { }
        }

        /// <summary>Jump, fall, landing, vault and climb states: their changes and ground changes inside them are logged.</summary>
        static bool Watched(EPlayerState s)
        {
            switch (s)
            {
                case EPlayerState.Jump: case EPlayerState.FallDown: case EPlayerState.JumpLanding:
                case EPlayerState.ClimbOver: case EPlayerState.ClimbUp: case EPlayerState.VaultingFallDown: case EPlayerState.VaultingLanding:
                    return true;
                default: return false;
            }
        }

        /// <summary>Equal when only digits differ ("position jump (3 frames)" vs "(2 frames)", "... (5 frames)" counters). null = "ok".</summary>
        static bool Same(string a, string b)
        {
            if (a == null) a = "ok";
            if (b == null) b = "ok";
            int i = 0, j = 0;
            while (true)
            {
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
                if (i >= a.Length || j >= b.Length) return i >= a.Length && j >= b.Length;
                if (a[i] != b[j]) return false;
                i++; j++;
            }
        }

        /// <summary>After MoveTracker.Update (once per frame, before SceneGates.Check).</summary>
        public static void AfterMove()
        {
            if (!On) return;
            try
            {
                string r = MoveTracker.Reason;
                if (!_haveMove || !Same(r, _move)) { Add("move", _haveMove ? _move : "-", r); _move = r; _haveMove = true; }

                LateInput late = Plugin.Late;
                string lr = late != null ? late.Reason : "no late input";
                bool lok = lr == "ok";
                // Late.Reason is the answer of the last FillParams (usually last frame's: this runs before this frame's call).
                if (!_haveLate || lok != _lateOk) { Add("late", _haveLate ? (_lateOk ? "ok" : "not ok") : "-", lr); _lateOk = lok; _haveLate = true; }

                if (MoveTracker.SnapHave)
                {
                    bool hs = MoveTracker.SnapHasState; EPlayerState s = MoveTracker.SnapState; bool g = MoveTracker.SnapGrounded;
                    if (_haveState)
                    {
                        if (hs != _hasState || s != _state)
                        {
                            if ((hs && Watched(s)) || (_hasState && Watched(_state)))
                                Add("state", _hasState ? _state.ToString() : "none", hs ? s.ToString() : "none");
                        }
                        else if (g != _grounded && hs && Watched(s)) Add("ground", _grounded ? "grounded" : "air", g ? "grounded" : "air");
                    }
                    _haveState = true; _hasState = hs; _state = s; _grounded = g;
                }
                else _haveState = false;
                Tick();
            }
            catch (Exception e) { Fail(e); }
        }

        /// <summary>After SceneGates.Check (reason null = warp allowed).</summary>
        public static void AfterGate(string reason)
        {
            if (!On) return;
            try
            {
                if (!_haveGate || !Same(reason, _gate)) { Add("aim gate", _haveGate ? (_gate ?? "ok") : "-", reason ?? "ok"); _gate = reason; _haveGate = true; }
                Tick();
            }
            catch (Exception e) { Fail(e); }
        }

        static void Add(string kind, string from, string to)
        {
            if (_entries >= MaxEntries) { _dropped++; return; }
            if (_entries == 0) _firstEvent = Time.realtimeSinceStartup;
            else _sb.Append(" ; ");
            _entries++;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            _sb.Append('f').Append(Time.frameCount.ToString(ci)).Append(' ').Append(kind).Append(" '").Append(from).Append("' -> '").Append(to).Append("' [");
            if (MoveTracker.SnapHave)
                _sb.AppendFormat(ci, "{0} {1} ff {2:F3}", MoveTracker.SnapHasState ? MoveTracker.SnapState.ToString() : "no state",
                    MoveTracker.SnapGrounded ? "grounded" : "air", MoveTracker.SnapFreefall);
            else _sb.Append("no player");
            Vector3 v = MoveTracker.Velocity;
            _sb.AppendFormat(ci, " raw {0:F2} vy {1:F2} sent {2:F2} vy {3:F2}]", MoveTracker.RawSpeed, MoveTracker.RawVy, new Vector2(v.x, v.z).magnitude, v.y);
        }

        static void Tick()
        {
            if (_entries == 0 && _dropped == 0) return;
            float now = Time.realtimeSinceStartup;
            if (now - _firstEvent < GroupDelay || now - _lastFlush < MinFlushInterval) return;
            if (_dropped > 0) _sb.Append(" ; (+").Append(_dropped.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(" more changes not shown)");
            Plugin.Log.LogInfo("pauses: " + _sb.ToString());
            _sb.Length = 0; _entries = 0; _dropped = 0; _lastFlush = now;
        }
    }
}

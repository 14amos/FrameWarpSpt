// LateInput (managed side). No UnityEngine reference on purpose: the caller hands in the few Unity
// values it needs (mouse axes, cursor/focus state, camera yaw), and EFT is read through reflection.
// Flow per frame, all on the main thread:
//   1. LateInput.BeginFrame(Input.GetAxisRaw("Mouse X"), Input.GetAxisRaw("Mouse Y"))   as early as possible
//   2. LateInput.ObserveGame(look, inputActive)        after the game applied input (LateUpdate)
//   3. LateInput.FillParams(ref frame.late, camYaw)    in OnRenderImage, into the frame's unmanaged slot
// The render thread then calls LiBuildTargetView(&late, renderedView, targetView) in native code.
using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace FrameWarpSpt
{
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct LiParams          // must match lateinput.h (64 bytes)
    {
        public int enable, mode;
        public long sinceQpc, baseCumX, baseCumY;
        public float degPerCountX, degPerCountY, pitchDeg, pitchMinDeg, pitchMaxDeg, maxDeltaDeg, maxAgeMs, reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct LiResult
    {
        public int applied, dx, dy;
        public float yawDeg, pitchDeg, ageMs;
    }

    public static class LiNative
    {
#if LATEINPUT_DLL
        const string Dll = "LateInput";     // standalone LateInput.dll
#else
        const string Dll = "FwNative";      // lateinput.cpp compiled into FwNative.dll
#endif
        public const int BackendDInput = 1, BackendHelper = 2, BackendSynthetic = 3;
        [DllImport(Dll, CharSet = CharSet.Unicode)] public static extern int LiStart(int backend, string helperExe);
        [DllImport(Dll)] public static extern void LiStop();
        [DllImport(Dll)] public static extern int LiBackend();
        [DllImport(Dll)] public static extern long LiNowQpc();
        [DllImport(Dll)] public static extern long LiQpcFreq();
        [DllImport(Dll)] public static extern int LiTotals(out long cumX, out long cumY, out long lastEventQpc, out ulong events);
        [DllImport(Dll)] public static extern int LiSumSince(long sinceQpc, out int dx, out int dy);
        [DllImport(Dll)] public static extern int LiTotalsAt(long qpc, out long cumX, out long cumY);
        [DllImport(Dll)] public static extern int LiBuildTargetView(ref LiParams p, float[] renderedView, float[] outView, out LiResult result);
        [DllImport(Dll)] public static extern void LiRotateView(float[] renderedView, float yawDeg, float pitchDownDeg, float[] outView);
        [DllImport(Dll)] public static extern void LiGetLast(out LiResult result);
        [DllImport(Dll)] public static extern int LiParamsSize();
        [DllImport(Dll)] public static extern void LiDebugPush(int dx, int dy);
        // Input delay (newer native builds only: EntryPointNotFoundException on older ones). Returns the value stored.
        [DllImport(Dll)] public static extern float LiSetInputDelayMs(float ms);
        [DllImport(Dll)] public static extern float LiGetInputDelayMs();
    }

    /// <summary>What the calibrator needs to know about the local player this frame.</summary>
    public sealed class GameLook
    {
        public bool valid;              // local player exists, alive, first person, values readable
        public float yaw, pitch;        // MovementContext.Rotation: x = yaw (right +), y = pitch (down +)
        public float pitchMin = -90f, pitchMax = 90f;   // PitchLimit +- SurfacePitch
        public bool yawFree = true;     // YawLimit is the full range
        public float rotMult = 1f;      // Player.GetRotationMultiplier(): hipfire / ADS / scope / armour
        public float stateSens = 1f;    // CurrentManagedState.StateSensitivity (sprint, mounted)
        public float speedClamp = 99f;  // CurrentManagedState.RotationSpeedClamp, degrees per input delivery
        // How speedClamp limits the turn of this frame (MovementState.ClampRotation: the vector ApplyExternalSense(delta) x
        // StateSensitivity is scaled down to length RotationSpeedClamp; the excess is discarded, nothing carries over):
        //   0 = vanilla: speedClamp degrees per Rotate call (MoveInputTranslator.TranslateAxes, once per Update);
        //   1 = FrameSweep 1.0.0 (Turning.ClampMouseInput, sprint states and/or aiming): speedClamp x capRefFps x deltaTime
        //       per frame, shared by the frame's mouse Rotate calls;
        //  -1 = FrameSweep applies here but its settings could not be read: the limit is unknown.
        public int capMode;
        public float capRefFps = 60f;   // FrameSweep "Reference FPS" (capMode 1)
        public float deltaTime;         // UnityEngine.Time.deltaTime of this frame (0 = not read)
        public string stateName = "";   // type of CurrentManagedState (diagnostics only)
        // A state the next turn may use although LateUpdate does not show it yet. The animator enters states inside
        // GameWorld.Update (Player.BodyUpdate -> BodyAnimatorCommon.Update, manual mode), and its order against InputManager.Update
        // (which turns) is not fixed by the code: the state values read now can be one frame early or one frame late. Sprint and
        // jump are commanded before the animator enters them, so their command flags show a coming entry. false in stateFlagsRead
        // = not readable: no guard (as before this field existed).
        public bool stateFlagsRead;
        public bool stateFlagsUnknown;  // the flags exist but reading them failed this frame: a coming entry cannot be ruled out
        public bool sprintOn;          // MovementContext.IsSprintEnabled (Physical.Sprinting, set at once by the sprint command)
        public bool jumpSet;            // MovementContext.PlayerAnimatorIsJumpSetted() (TryJump sets it, the landing clears it)
        public bool sprintState;        // CurrentManagedState is SprintPlayerState / SprintToIdleTransitionState
        public bool jumpState;          // CurrentManagedState is JumpPlayerState
        public bool axesIgnored;        // MovementContext.IsAxesIgnored
        public bool freeLook;           // Player.MouseLookControl / IsLooking (head look, body does not turn)

        // ---- the values a coming state will turn with (LateInput.KeepThroughStateChanges). Each animator state container
        // (MovementContext._movementStates: PlayerStateContainer / FastAnimationPlayerStateContainerBehaviour) holds the
        // RotationSpeedClamp / StateSensitivity it writes into its state object on every entry (OnStateEnter); Sprint and
        // Transition (SprintToIdle) then multiply both by Physical.SprintSensitivity in Enter, a re-entry of the same state
        // object does not. Lowest values per group, so a warp made with them never shows more than the game turns.
        // tableRead false (the default) = unknown: a coming sprint / jump pauses the warp as before.
        public bool tableRead;
        public float sprintClampMin = float.NaN, sprintSensMin = float.NaN;   // Sprint / Transition x min(SprintSensitivity, 1)
        public float airClampMin = float.NaN, airSensMin = float.NaN;         // Jump / FallDown / JumpLanding and every state a jump can end
                                                                              // in or the player can command around a landing (EftLook.JumpReach)
        public int tableId;             // changes when the table is read again (a new player): a mismatch found earlier is forgotten
        public float groundClampMin = float.NaN, groundSensMin = float.NaN;   // Idle / Run (where a landing can go besides sprint)
        // The jump group without the prone family (EftLook.JumpNext): used instead of airClampMin / airSensMin only while jumping
        // in a standing state with MovementContext.IsInPronePose read false (LateInput.ComingValues). Basis: the prone command
        // sets that flag at once (setter -> PlayerAnimatorEnableProne, the animator's prone bool), and it is read here in
        // LateUpdate: the same ordering assumption as the sprint / jump flags. Code (not the animator graph) points the same way:
        // only Transit2ProneState.Enter switches the character controller to prone, PronePlayerState.Enter does not. Not seen:
        // the animator graph itself. Live log: ProneIdle's containers hold limit 0, so the wide group paused every jump.
        public float jumpClampMin = float.NaN, jumpSensMin = float.NaN;
        public int pronePose = -1;      // MovementContext.IsInPronePose: 1 / 0, -1 = not read (then the wide group, as before)
        // Range the CURRENT state's live values must lie in if the table is right (NaN = state not in the table, no check).
        // Only the low end is checked (LateInput.ObserveGame): a live value above the table (Universal Sensitivity sets
        // StateSensitivity 1 and the jump / landing limit 99 at every turn) only makes the table's minimum more conservative.
        public float curClampLo = float.NaN, curClampHi = float.NaN, curSensLo = float.NaN, curSensHi = float.NaN;
        public int stateId = -1;        // current state's EPlayerState value (-1 = unknown)
        // FrameSweep for the coming state: 0 not in play, 1 settings read (fsRefFps), -1 present but unreadable (its Reference
        // FPS is at least 30). Its limit may apply in a coming state (sprint, or aiming), so the lower of both limits is used.
        public int fsState;
        public float fsRefFps = 60f;

        // ---- free look (Player.Look): the mouse turns the head, i.e. the camera's local euler, not MovementContext ----
        public bool headValid;          // the fields below were read this frame (false: old behaviour, free look simply refused)
        public bool mouseLook;          // Player.MouseLookControl: the mouse drives the head 1:1 (set once both look axes moved)
        public bool resettingLook;      // Player.IsResettingLook: key released, the head is lerping back to centre (no mouse)
        public float headYaw, headPitch;    // Player.HeadRotation: y = _horizontal (right +), x = displayed vertical (down +)
        public float headYawMin = -40f, headYawMax = 40f;  // EFTHardSettings.MOUSE_LOOK_HORIZONTAL_LIMIT (x MOUSE_LOOK_LIMIT_IN_AIMING_COEF when aiming)
        public float headVMin = -50f, headVMax = 20f;      // EFTHardSettings.MOUSE_LOOK_VERTICAL_LIMIT (limit on _vertical)
        public bool sprint;             // MovementContext.IsSprintEnabled (the game can drop the downward head limit to 0)
        public bool lookPatched;        // Fontaine-FOVFix's FreeLookPatch replaces Player.Look this frame (firearm in hands): its
                                        // "Free Look Angle" is the yaw limit, and HeadRotation shows the head one frame late
    }

    /// <summary>Reads GameLook from EFT by reflection (names from the SPT-deobfuscated Assembly-CSharp, EFT 0.16.9.5).</summary>
    public static class EftLook
    {
        static bool _init, _ok;
        static PropertyInfo _myPlayer, _movementContext, _managedState, _health, _isAlive, _mouseLook, _isLooking, _pov;
        static PropertyInfo _rotation, _pitchLimit, _yawLimit, _surfacePitch, _axesIgnored;
        static MethodInfo _rotMult, _unityAlive;
        static FieldInfo _stateSens, _speedClamp, _vx, _vy;
        public static string Error;
        // free look (optional: if any is missing, head fields stay invalid and free look is refused as before)
        static bool _headOk;
        static FieldInfo _headRot, _v3x, _v3y, _limH, _limV, _aimCoef;
        static PropertyInfo _resetting, _sprint, _hands, _isAiming, _hardSettings;
        // Fontaine-FOVFix (optional): FOVFix.Plugin.FreeLookAngle (ConfigEntry<float>), applied to the local player holding a
        // Player.FirearmController (FOVFix FreeLookPatch, a prefix that replaces Player.Look; enabled unconditionally in 5.0.1).
        static PropertyInfo _fovAngle, _cfgValue; static Type _firearm; static bool _fovPresent;
        public static string HeadError;
        // Turn limit (see GameLook.capMode). Unity's Time.deltaTime, and FrameSweep (optional, plugin GUID net.liquidwarp.framesweep).
        static PropertyInfo _deltaTime, _hands2, _isAiming2;
        static Type _sprintState, _sprintToIdle, _firearm2, _vector2, _jumpStateType;
        static PropertyInfo _sprintOn; static MethodInfo _jumpSet;
        /// <summary>Sprint / jump flags for the state-entry guard (for logs): "read", or why not (then no guard).</summary>
        public static string StateFlags = "not checked";
        static bool _fsPresent, _fsReadable;
        static FieldInfo _fsRef, _fsSprint, _fsAds;
        static PropertyInfo _fsRefVal, _fsSprintVal, _fsAdsVal;
        static readonly System.Collections.Generic.Dictionary<Type, int> _rotateKind = new System.Collections.Generic.Dictionary<Type, int>();
        static Type _lastStateType; static string _lastStateName = "";
        // State value table (GameLook.tableRead). Optional: any member missing = no table (a coming sprint / jump pauses as before).
        static FieldInfo _movementStates, _physicalF, _stateNameF; static PropertyInfo _sprintSensP;
        static readonly System.Collections.Generic.Dictionary<Type, FieldInfo[]> _contFields = new System.Collections.Generic.Dictionary<Type, FieldInfo[]>();
        static object _tableMc, _tableFailMc; static bool _tableOk;
        // per EPlayerState (byte): lowest / highest container values; NaN = no container
        static readonly float[] _tClampLo = new float[256], _tClampHi = new float[256], _tSensLo = new float[256], _tSensHi = new float[256];
        public static string Table = "not read";
        static int _tableId; static float _sprintSensMinSeen = float.NaN; static WeakReference _tableBuiltFor;
        static bool _usActive; public static string UniversalSens = "not checked";
        const int StIdle = 1, StRun = 4, StSprint = 5, StJump = 6, StFallDown = 7, StTransition = 8, StJumpLanding = 23;
        // EPlayerState values a jump can lead to, or the player can command around the landing (sprint is its own group):
        // Idle, ProneIdle, ProneMove, Run, Jump, FallDown, Sidestep, Prone2Stand, Transit2Prone, Roll, JumpLanding, ClimbOver,
        // ClimbUp, VaultingFallDown, VaultingLanding, BlindFire. Not: interactions, stationary / mounted weapon (yaw-limited or
        // no turn), zombie states.
        static readonly int[] JumpReach = { 1, 2, 3, 4, 6, 7, 15, 18, 19, 22, 23, 24, 25, 26, 27, 28 };
        // JumpReach without the prone family (ProneIdle 2, ProneMove 3, Prone2Stand 18, Roll 22): what a jump can bring on the
        // next frame while the prone flag is off. Transit2Prone (19) stays: it is how a prone command leaves a standing state.
        static readonly int[] JumpNext = { 1, 4, 6, 7, 15, 19, 23, 24, 25, 26, 27, 28 };
        static PropertyInfo _pronePoseP;   // MovementContext.IsInPronePose (optional: missing = the wide jump group, as before)
        /// <summary>What was found about FrameSweep (for logs): "not loaded", "1.0.0, ...", or why its settings are unknown.</summary>
        public static string FrameSweep = "not checked";

        static void Init()
        {
            _init = true;
            try
            {
                Type owner = null, uobj = null, utime = null; Assembly acs = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string n = a.GetName().Name;
                    if (n == "Assembly-CSharp") { acs = a; owner = a.GetType("EFT.GamePlayerOwner"); }
                    else if (n == "UnityEngine.CoreModule") { uobj = a.GetType("UnityEngine.Object"); utime = a.GetType("UnityEngine.Time"); }
                }
                if (owner == null) { Error = "EFT.GamePlayerOwner not found"; return; }
                const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                const BindingFlags I = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _myPlayer = owner.GetProperty("MyPlayer", S);
                Type player = _myPlayer.PropertyType;
                _movementContext = player.GetProperty("MovementContext", I);
                _managedState = player.GetProperty("CurrentManagedState", I);
                _health = player.GetProperty("HealthController", I);
                _isAlive = _health.PropertyType.GetProperty("IsAlive");
                _mouseLook = player.GetProperty("MouseLookControl", I);
                _isLooking = player.GetProperty("IsLooking", I);
                _pov = player.GetProperty("PointOfView", I);
                _rotMult = player.GetMethod("GetRotationMultiplier", I, null, Type.EmptyTypes, null);
                Type mc = _movementContext.PropertyType;
                _rotation = mc.GetProperty("Rotation", I);
                _pitchLimit = mc.GetProperty("PitchLimit", I);
                _yawLimit = mc.GetProperty("YawLimit", I);
                _surfacePitch = mc.GetProperty("SurfacePitch", I);
                _axesIgnored = mc.GetProperty("IsAxesIgnored", I);
                Type st = _managedState.PropertyType;
                _stateSens = st.GetField("StateSensitivity", I);
                _speedClamp = st.GetField("RotationSpeedClamp", I);
                Type v2 = _rotation.PropertyType;
                _vx = v2.GetField("x"); _vy = v2.GetField("y");
                if (uobj != null) _unityAlive = uobj.GetMethod("op_Implicit", BindingFlags.Public | BindingFlags.Static, null, new[] { uobj }, null);
                _ok = _movementContext != null && _managedState != null && _rotMult != null && _rotation != null && _pitchLimit != null && _yawLimit != null &&
                      _surfacePitch != null && _axesIgnored != null && _stateSens != null && _speedClamp != null && _vx != null && _vy != null && _isAlive != null;
                if (!_ok) Error = "an EFT member was not found (game version changed?)";
                if (_ok) InitHead(acs, player, mc, I, S);
                if (_ok) InitTurnLimit(acs, player, utime, I, S);
            }
            catch (Exception e) { Error = e.GetType().Name + ": " + e.Message; _ok = false; }
        }

        // The game's turn limit per frame (EFT 0.16.9.5 / SPT 4.1.6, Assembly-CSharp):
        //   MoveInputTranslator.TranslateAxes -> Player.Rotate(delta) -> CurrentManagedState.Rotate -> MovementState.ClampRotation:
        //   d = MovementContext.ApplyExternalSense(delta) (= delta x Player.GetRotationMultiplier()) x StateSensitivity, and if
        //   |d| > RotationSpeedClamp it is scaled to that length (RotationSpeedClamp <= 0: no turn at all). The excess is dropped.
        //   InputManager delivers input once per Update for the local player (EUpdateQueue.Update), so this is per frame, in
        //   degrees, with no deltaTime. RotationSpeedClamp / StateSensitivity come from the animator state container
        //   (PlayerStateContainer.OnStateEnter, re-entries included); Sprint / SprintToIdle multiply both by
        //   Physical.SprintSensitivity in Enter (MovementContext.UpdateStateValues, weight based). Read live each frame.
        //   The animator runs in GameWorld.Update (Player.BodyUpdate -> BodyAnimatorCommon.Update); whether that is before or after
        //   InputManager.Update is not fixed by the code, so a state entry can show in LateUpdate one frame before the game turns
        //   with it, or only in the frame it does (see GameLook.stateFlagsRead and LateInput.PendingStateEntry).
        // FrameSweep 1.0.0 (Turning.ClampMouseInput, a transpiler on the ClampRotation call in MovementState / Prone /
        //   ProneMove / Roll / IdleWeaponMounting Rotate): for the local player's mouse Rotate, in SprintPlayerState /
        //   SprintToIdleTransitionState ("Sprint turn limit") or while a FirearmController is aiming ("ADS turn limit"), the
        //   clamp becomes RotationSpeedClamp x remaining, remaining = ReferenceFps x Time.deltaTime at the frame's first call,
        //   minus accepted degrees / RotationSpeedClamp per call (so per frame: RotationSpeedClamp x ReferenceFps x deltaTime).
        //   It restores RotationSpeedClamp afterwards, so the value read here is the unscaled one.
        static void InitTurnLimit(Assembly acs, Type player, Type utime, BindingFlags I, BindingFlags S)
        {
            try
            {
                if (_deltaTime == null && utime != null) _deltaTime = utime.GetProperty("deltaTime", BindingFlags.Public | BindingFlags.Static);
                _vector2 = _rotation.PropertyType;
                if (acs != null) { _sprintState = acs.GetType("EFT.SprintPlayerState"); _sprintToIdle = acs.GetType("EFT.SprintToIdleTransitionState"); _jumpStateType = acs.GetType("EFT.JumpPlayerState"); }
                Type mct = _movementContext.PropertyType;
                _sprintOn = mct.GetProperty("IsSprintEnabled", I);
                _jumpSet = mct.GetMethod("PlayerAnimatorIsJumpSetted", I, null, Type.EmptyTypes, null);
                bool flagsOk = _sprintOn != null && _sprintOn.PropertyType == typeof(bool) && _jumpSet != null && _jumpSet.ReturnType == typeof(bool) &&
                               _sprintState != null && _sprintToIdle != null && _jumpStateType != null;
                if (!flagsOk) { _sprintOn = null; _jumpSet = null; }
                StateFlags = flagsOk ? "read" : "not found: no sprint / jump entry guard";
                try { _pronePoseP = mct.GetProperty("IsInPronePose", I); if (_pronePoseP != null && (_pronePoseP.PropertyType != typeof(bool) || !_pronePoseP.CanRead)) _pronePoseP = null; }
                catch (Exception) { _pronePoseP = null; }
                try
                {
                    _movementStates = mct.GetField("_movementStates", I);
                    _physicalF = player.GetField("Physical", I);
                    _sprintSensP = _physicalF != null ? _physicalF.FieldType.GetProperty("SprintSensitivity", I) : null;
                    _stateNameF = _managedState.PropertyType.GetField("Name", I);
                    _tableOk = flagsOk && _movementStates != null && _movementStates.FieldType.IsArray && _sprintSensP != null && _sprintSensP.PropertyType == typeof(float) &&
                               _stateNameF != null && _stateNameF.FieldType.IsEnum;
                    Table = _tableOk ? "not read yet" : "not found: a coming sprint / jump pauses the warp";
                }
                catch (Exception e) { _tableOk = false; Table = "check failed: " + e.GetType().Name; }
                // Universal Sensitivity 1.1.0 (MovementState.ClampRotation prefix, your player only): StateSensitivity 1 and, in
                // JumpPlayerState / JumpLandingState, limit 99 at every turn. Followed only when its patch is seen in Harmony's
                // records; otherwise (or any other version) the table's own values are used (lower, so safe).
                _usActive = false; UniversalSens = "not loaded";
                try
                {
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (a.GetType("UniversalSensitivity.Plugin", false) == null) continue;
                        string uv = a.GetName().Version != null ? a.GetName().Version.ToString() : "?";
                        _usActive = uv.StartsWith("1.1.0") && PatchedBy("EFT.MovementState", "ClampRotation", "com.sipto.universalsensitivity");
                        UniversalSens = _usActive ? "1.1.0: coming states turn with sensitivity 1, jump / landing limit 99" : "loaded (" + uv + ") but not followed: table values used";
                        break;
                    }
                }
                catch (Exception) { _usActive = false; UniversalSens = "check failed: table values used"; }
                _firearm2 =player.GetNestedType("FirearmController", BindingFlags.Public | BindingFlags.NonPublic);
                _hands2 = player.GetProperty("HandsController", I);
                _isAiming2 = _hands2 != null ? _hands2.PropertyType.GetProperty("IsAiming", I) : null;
                Type fs = null; Assembly fsa = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    fs = a.GetType("Liquidwarp.FrameSweep.Plugin", false);
                    if (fs != null) { fsa = a; break; }
                }
                if (fs == null) { FrameSweep = "not loaded"; return; }
                _fsPresent = true;
                string ver = fsa.GetName().Version != null ? fsa.GetName().Version.ToString() : "?";
                if (!FrameSweepPatched()) { _fsPresent = false; FrameSweep = "loaded (" + ver + ") but its turning patch is not applied: vanilla limit"; return; }
                _fsRef = fs.GetField("ReferenceFps", S); _fsSprint = fs.GetField("SprintTurning", S); _fsAds = fs.GetField("AdsTurning", S);
                _fsRefVal = _fsRef != null ? _fsRef.FieldType.GetProperty("Value") : null;
                _fsSprintVal = _fsSprint != null ? _fsSprint.FieldType.GetProperty("Value") : null;
                _fsAdsVal = _fsAds != null ? _fsAds.FieldType.GetProperty("Value") : null;
                // Only the version whose computation is modelled above is followed; any other: limit unknown (no warp where it applies).
                _fsReadable = ver.StartsWith("1.0.0") && _fsRefVal != null && _fsRefVal.PropertyType == typeof(int) && _fsSprintVal != null && _fsSprintVal.PropertyType == typeof(bool) &&
                              _fsAdsVal != null && _fsAdsVal.PropertyType == typeof(bool) && _sprintState != null && _sprintToIdle != null && _firearm2 != null && _isAiming2 != null && _deltaTime != null;
                FrameSweep = _fsReadable ? "1.0.0: turn limit followed (reference FPS read live)" : "loaded (" + ver + ") but not readable: no late turn where its limit applies";
            }
            catch (Exception e) { FrameSweep = "check failed: " + e.GetType().Name + ": " + e.Message; _fsReadable = false; }
        }

        // True only if Harmony's records show `owner` patching a method of that name declared on the type (any doubt: false).
        static bool PatchedBy(string typeName, string method, string owner)
        {
            try
            {
                Type harmony = null, t = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (harmony == null && a.GetName().Name == "0Harmony") harmony = a.GetType("HarmonyLib.Harmony", false);
                    if (t == null) t = a.GetType(typeName, false);
                }
                if (harmony == null || t == null) return false;
                MethodInfo info = harmony.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static);
                if (info == null) return false;
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != method) continue;
                    object patches = info.Invoke(null, new object[] { m });
                    PropertyInfo owners = patches != null ? patches.GetType().GetProperty("Owners") : null;
                    var list = owners != null ? owners.GetValue(patches, null) as System.Collections.IEnumerable : null;
                    if (list == null) continue;
                    foreach (object o in list) if (o as string == owner) return true;
                }
                return false;
            }
            catch (Exception) { return false; }
        }

        // FrameSweep's patch on MovementState.Rotate, through Harmony's own bookkeeping (by reflection: no Harmony reference here).
        // Not answerable = assume it is applied (the unknown case then refuses rather than over-warps).
        static bool FrameSweepPatched()
        {
            try
            {
                // BepInEx loads several assemblies that define HarmonyLib.Harmony (0Harmony, 0Harmony20 shim, ...): only
                // 0Harmony's bookkeeping is the one plugins patch through. Anything else = cannot tell = assume applied.
                Type harmony = null, ms = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (harmony == null && a.GetName().Name == "0Harmony") harmony = a.GetType("HarmonyLib.Harmony", false);
                    if (ms == null) ms = a.GetType("EFT.MovementState", false);
                }
                if (harmony == null || ms == null) return true;
                MethodInfo rot = ms.GetMethod("Rotate", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, new[] { _vector2, typeof(bool) }, null);
                MethodInfo info = harmony.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static);
                if (rot == null || info == null) return true;
                object patches = info.Invoke(null, new object[] { rot });
                if (patches == null) return false;
                PropertyInfo owners = patches.GetType().GetProperty("Owners");
                var list = owners != null ? owners.GetValue(patches, null) as System.Collections.IEnumerable : null;
                if (list == null) return true;
                foreach (object o in list) if (o as string == "net.liquidwarp.framesweep") return true;
                return false;
            }
            catch (Exception) { return true; }
        }

        // 1: Rotate goes through a ClampRotation call FrameSweep patches (MovementState.Rotate or the four overrides it patches, or an
        // override that calls base: Climb / Vault / Stationary); 0: no turn there (PickUp); -1: some other override (unknown).
        static int RotateKind(Type t)
        {
            int k;
            if (_rotateKind.TryGetValue(t, out k)) return k;
            k = -1;
            try
            {
                MethodInfo m = t.GetMethod("Rotate", BindingFlags.Public | BindingFlags.Instance, null, new[] { _vector2, typeof(bool) }, null);
                string d = m != null && m.DeclaringType != null ? m.DeclaringType.FullName : "";
                switch (d)
                {
                    case "EFT.MovementState": case "EFT.PronePlayerState": case "EFT.ProneMovePlayerState": case "EFT.RollPlayerState":
                    case "EFT.WeaponMountingStates.IdleWeaponMountingState": case "EFT.ClimbState": case "EFT.VaultState": case "EFT.StationaryPlayerState":
                        k = 1; break;
                    case "EFT.PickUpState": k = 0; break;
                }
            }
            catch (Exception) { k = -1; }
            _rotateKind[t] = k;
            return k;
        }

        static bool _dtTried;
        static float ReadDeltaTime()
        {
            try
            {
                if (!_dtTried)
                {
                    _dtTried = true;
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                        if (a.GetName().Name == "UnityEngine.CoreModule") { Type t = a.GetType("UnityEngine.Time"); if (t != null) _deltaTime = t.GetProperty("deltaTime", BindingFlags.Public | BindingFlags.Static); break; }
                }
                return _deltaTime != null ? (float)_deltaTime.GetValue(null, null) : 0f;
            }
            catch (Exception) { return 0f; }
        }

        static void ReadTurnLimit(GameLook g, object p, object mc, object st)
        {
            g.capMode = 0; g.capRefFps = 60f;
            Type t = st.GetType();
            if (t != _lastStateType) { _lastStateType = t; _lastStateName = t.Name; }
            g.stateName = _lastStateName;
            g.stateFlagsRead = g.stateFlagsUnknown = false; g.sprintOn = g.jumpSet = g.sprintState = g.jumpState = false;
            if (_sprintOn != null && _jumpSet != null)
            {
                try
                {
                    g.sprintState = _sprintState.IsInstanceOfType(st) || _sprintToIdle.IsInstanceOfType(st);
                    g.jumpState = _jumpStateType.IsInstanceOfType(st);
                    g.sprintOn = (bool)_sprintOn.GetValue(mc, null);
                    g.jumpSet = (bool)_jumpSet.Invoke(mc, null);
                    g.stateFlagsRead = true;
                }
                catch (Exception) { g.stateFlagsRead = false; g.stateFlagsUnknown = true; }   // and on: the turn limit below is still read
            }
            // apart from the flags above: a failure here only keeps the wide jump group (no effect on anything else)
            g.pronePose = -1;
            if (_pronePoseP != null)
            {
                try { g.pronePose = (bool)_pronePoseP.GetValue(mc, null) ? 1 : 0; }
                catch (Exception) { g.pronePose = -1; }
            }
            g.fsState = !_fsPresent ? 0 : _fsReadable ? 1 : -1; g.fsRefFps = 30f;
            if (g.fsState == 1)
            {
                try { g.fsRefFps = (int)_fsRefVal.GetValue(_fsRef.GetValue(null), null); }
                catch (Exception) { g.fsState = -1; g.fsRefFps = 30f; }
            }
            ReadTable(g, p, mc, st);
            if (!_fsPresent || !(g.speedClamp > 0f)) return;
            int kind = RotateKind(t);
            if (kind == 0) return;
            try { ReadFrameSweep(g, p, st, kind); }
            catch (Exception) { g.capMode = -1; }   // FrameSweep is loaded but did not answer: its limit may apply, unknown
        }

        static float MinOf(float a, float b) { return float.IsNaN(a) ? b : float.IsNaN(b) ? a : Math.Min(a, b); }

        /// <summary>Fills the GameLook table fields (see GameLook.tableRead). Never throws; on any failure tableRead stays false.</summary>
        static void ReadTable(GameLook g, object p, object mc, object st)
        {
            g.tableRead = false;
            g.sprintClampMin = g.sprintSensMin = g.airClampMin = g.airSensMin = g.groundClampMin = g.groundSensMin = float.NaN;
            g.jumpClampMin = g.jumpSensMin = float.NaN;
            g.curClampLo = g.curClampHi = g.curSensLo = g.curSensHi = float.NaN; g.stateId = -1;
            if (!_tableOk || !g.stateFlagsRead) return;
            try
            {
                if (!ReferenceEquals(mc, _tableMc) && !BuildTable(mc)) return;
                float s = (float)_sprintSensP.GetValue(_physicalF.GetValue(p), null);
                if (!(s > 0f) || float.IsInfinity(s)) return;
                // Enter multiplies by s, a re-entry leaves the container's value (x 1). s x s: Enter can also run on values it
                // already scaled (MovementContext.ExitOverridenState enters the previous state again without OnStateEnter).
                float s1 = Math.Min(s, 1f), sLo = s1 * s1, sHi = Math.Max(s, 1f);
                FillGroups(g, _tClampLo, _tSensLo, s, _usActive);
                g.tableId = _tableId;
                int n = Convert.ToInt32(_stateNameF.GetValue(st));
                g.stateId = n >= 0 && n < 256 ? n : -1;
                // checked only for the states the table is used for (sprint group and the jump group)
                bool sp = n == StSprint || n == StTransition;
                if (n >= 0 && n < 256 && !float.IsNaN(_tClampLo[n]) && (sp || Array.IndexOf(JumpReach, n) >= 0))
                {
                    // the live sprint values carry the factor of their entry, which may have been lower than now (weight dropped since)
                    _sprintSensMinSeen = MinOf(_sprintSensMinSeen, s1);
                    float lo = sp ? Math.Min(sLo, _sprintSensMinSeen * _sprintSensMinSeen) : 1f, hi = sp ? sHi : 1f;
                    g.curClampLo = _tClampLo[n] * lo; g.curClampHi = _tClampHi[n] * hi;
                    g.curSensLo = _tSensLo[n] * lo; g.curSensHi = _tSensHi[n] * hi;
                }
                g.tableRead = true;
            }
            catch (Exception e) { Table = "read failed: " + e.GetType().Name; _tableMc = null; }
        }

        /// <summary>The group minima of GameLook from the per-EPlayerState lowest container values (clampLo / sensLo, NaN = no
        /// container), SprintSensitivity s (> 0) and whether Universal Sensitivity 1.1.0 is followed. Pure (SimTest feeds it the
        /// table of a live log).</summary>
        static float GroupClamp(float[] clampLo, int k, bool us) { return us && (k == StJump || k == StJumpLanding) && !float.IsNaN(clampLo[k]) ? 99f : clampLo[k]; }
        internal static void FillGroups(GameLook g, float[] clampLo, float[] sensLo, float s, bool us)
        {
            float s1 = Math.Min(s, 1f), sLo = s1 * s1;
            g.sprintClampMin = MinOf(clampLo[StSprint], clampLo[StTransition]) * sLo;
            g.sprintSensMin = MinOf(sensLo[StSprint], sensLo[StTransition]) * sLo;
            // Universal Sensitivity: Jump / JumpLanding turn with limit 99 whatever their container holds
            float ac = float.NaN, asn = float.NaN;
            foreach (int k in JumpReach) { ac = MinOf(ac, GroupClamp(clampLo, k, us)); asn = MinOf(asn, sensLo[k]); }
            g.airClampMin = ac; g.airSensMin = asn;
            float jc = float.NaN, jsn = float.NaN;
            foreach (int k in JumpNext) { jc = MinOf(jc, GroupClamp(clampLo, k, us)); jsn = MinOf(jsn, sensLo[k]); }
            g.jumpClampMin = jc; g.jumpSensMin = jsn;
            g.groundClampMin = MinOf(clampLo[StIdle], clampLo[StRun]);
            g.groundSensMin = MinOf(sensLo[StIdle], sensLo[StRun]);
            if (us) g.sprintSensMin = g.airSensMin = g.jumpSensMin = g.groundSensMin = 1f;   // StateSensitivity 1 at every turn of your player
        }

        /// <summary>Lowest / highest RotationSpeedClamp and StateSensitivity per state name over the player's state containers.
        /// A container of a type without those fields makes the whole table unknown (it could hold a lower value).</summary>
        static bool BuildTable(object mc)
        {
            _tableMc = null;
            if (ReferenceEquals(mc, _tableFailMc)) return false;   // not retried every frame for the same player
            _tableFailMc = mc;
            for (int k = 0; k < 256; k++) _tClampLo[k] = _tClampHi[k] = _tSensLo[k] = _tSensHi[k] = float.NaN;
            var arr = _movementStates.GetValue(mc) as Array;
            // not set up yet (player still spawning): tried again next frame, not given up for this player
            if (arr == null || arr.Length == 0) { Table = "no state containers yet"; _tableFailMc = null; return false; }
            int used = 0;
            foreach (object c in arr)
            {
                if (c == null) continue;
                FieldInfo[] f;
                Type t = c.GetType();
                if (!_contFields.TryGetValue(t, out f))
                {
                    const BindingFlags I = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    FieldInfo fn = t.GetField("Name", I), fc = t.GetField("RotationSpeedClamp", I), fs = t.GetField("StateSensitivity", I);
                    f = fn != null && fn.FieldType.IsEnum && fc != null && fc.FieldType == typeof(float) && fs != null && fs.FieldType == typeof(float) ? new[] { fn, fc, fs } : null;
                    _contFields[t] = f;
                }
                if (f == null) { Table = "unknown state container " + t.Name; return false; }
                int n = Convert.ToInt32(f[0].GetValue(c));
                float cl = (float)f[1].GetValue(c), se = (float)f[2].GetValue(c);
                if (n < 0 || n > 255 || float.IsNaN(cl) || float.IsNaN(se)) continue;
                _tClampLo[n] = MinOf(_tClampLo[n], cl); _tClampHi[n] = float.IsNaN(_tClampHi[n]) ? cl : Math.Max(_tClampHi[n], cl);
                _tSensLo[n] = MinOf(_tSensLo[n], se); _tSensHi[n] = float.IsNaN(_tSensHi[n]) ? se : Math.Max(_tSensHi[n], se);
                used++;
            }
            if (used == 0) { Table = "no readable state containers"; return false; }
            // The states a sprint / jump always goes through must be there, else the table is incomplete: not used.
            foreach (int k in new[] { StIdle, StRun, StSprint, StJump, StJumpLanding })
                if (float.IsNaN(_tClampLo[k])) { Table = "incomplete: no " + Enum.GetName(_stateNameF.FieldType, Enum.ToObject(_stateNameF.FieldType, k)) + " state"; return false; }
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            Func<int, string> one = k => string.Format(ci, "limit {0:G4}{1} sens {2:G4}{3}", _tClampLo[k],
                _tClampHi[k] != _tClampLo[k] ? string.Format(ci, "..{0:G4}", _tClampHi[k]) : "", _tSensLo[k], _tSensHi[k] != _tSensLo[k] ? string.Format(ci, "..{0:G4}", _tSensHi[k]) : "");
            // every state whose values are not the plain 99 / 1, by name (the next test log shows the real data)
            var sb = new System.Text.StringBuilder();
            int plain = 0;
            for (int k = 0; k < 256; k++)
            {
                if (float.IsNaN(_tClampLo[k])) continue;
                if (_tClampLo[k] == 99f && _tClampHi[k] == 99f && _tSensLo[k] == 1f && _tSensHi[k] == 1f) { plain++; continue; }
                string nm = Enum.GetName(_stateNameF.FieldType, Enum.ToObject(_stateNameF.FieldType, k)) ?? k.ToString(ci);
                sb.Append(sb.Length > 0 ? "; " : "").Append(nm).Append(' ').Append(one(k));
            }
            // a new id (which clears a mismatch found earlier) only for another player, not for a re-read of the same one
            if (_tableBuiltFor == null || !ReferenceEquals(_tableBuiltFor.Target, mc)) { _tableId++; _sprintSensMinSeen = float.NaN; _tableBuiltFor = new WeakReference(mc); }
            Table = "read from " + used + " containers: " + (sb.Length > 0 ? sb.ToString() : "no special states") + "; " + plain + " other states limit 99 sens 1" +
                    " (Sprint / Transition x SprintSensitivity on entry)";
            _tableMc = mc; _tableFailMc = null;
            return true;
        }

        static void ReadFrameSweep(GameLook g, object p, object st, int kind)
        {
            bool sprintState = (_sprintState != null && _sprintState.IsInstanceOfType(st)) || (_sprintToIdle != null && _sprintToIdle.IsInstanceOfType(st));
            object hands = _hands2 != null ? _hands2.GetValue(p, null) : null;
            bool aiming = hands != null && _firearm2 != null && _firearm2.IsInstanceOfType(hands) && _isAiming2 != null && (bool)_isAiming2.GetValue(hands, null);
            if (!_fsReadable || kind < 0) { if (sprintState || aiming) g.capMode = -1; return; }
            bool sprintOn = (bool)_fsSprintVal.GetValue(_fsSprint.GetValue(null), null), adsOn = (bool)_fsAdsVal.GetValue(_fsAds.GetValue(null), null);
            if ((sprintOn && sprintState) || (adsOn && aiming))
            {
                g.capMode = 1;
                g.capRefFps = (int)_fsRefVal.GetValue(_fsRef.GetValue(null), null);
            }
        }

        // Player.Look (EFT 0.16.9.5): _horizontal / _vertical are clamped to EFTHardSettings.MOUSE_LOOK_*_LIMIT (horizontal x 0.7
        // while aiming), HeadRotation = (vertical shown, _horizontal, 0) goes to ProceduralWeaponAnimation, which adds it to the
        // FPS camera's LOCAL euler angles (under HandsRotation = Euler(body pitch, body yaw, 0)).
        static void InitHead(Assembly acs, Type player, Type mc, BindingFlags I, BindingFlags S)
        {
            try
            {
                _headRot = player.GetField("HeadRotation", I);
                _resetting = player.GetProperty("IsResettingLook", I);
                _sprint = mc.GetProperty("IsSprintEnabled", I);
                _hands = player.GetProperty("HandsController", I);
                _isAiming = _hands != null ? _hands.PropertyType.GetProperty("IsAiming", I) : null;
                Type hs = acs != null ? acs.GetType("EFTHardSettings") : null;
                if (hs != null)
                {
                    _hardSettings = hs.GetProperty("Instance", S);
                    _limH = hs.GetField("MOUSE_LOOK_HORIZONTAL_LIMIT", I);
                    _limV = hs.GetField("MOUSE_LOOK_VERTICAL_LIMIT", I);
                    _aimCoef = hs.GetField("MOUSE_LOOK_LIMIT_IN_AIMING_COEF", I);
                }
                if (_headRot != null) { _v3x = _headRot.FieldType.GetField("x"); _v3y = _headRot.FieldType.GetField("y"); }
                _headOk = _mouseLook != null && _headRot != null && _resetting != null && _sprint != null && _hands != null && _isAiming != null &&
                          _hardSettings != null && _limH != null && _limV != null && _aimCoef != null && _v3x != null && _v3y != null &&
                          _limH.FieldType == _rotation.PropertyType && _limV.FieldType == _rotation.PropertyType;
                if (!_headOk) { HeadError = "a free-look member was not found"; return; }
                // FOVFix replaces the yaw limit. If it is loaded but cannot be read, the real limit is unknown: no free-look warp.
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type fp = a.GetType("FOVFix.Plugin", false);
                    if (fp == null) continue;
                    _fovPresent = true;
                    _fovAngle = fp.GetProperty("FreeLookAngle", S);
                    _cfgValue = _fovAngle != null ? _fovAngle.PropertyType.GetProperty("Value") : null;
                    _firearm = player.GetNestedType("FirearmController", BindingFlags.Public | BindingFlags.NonPublic);
                    break;
                }
                if (_fovPresent && (_fovAngle == null || _cfgValue == null || _cfgValue.PropertyType != typeof(float) || _firearm == null))
                {
                    _headOk = false; HeadError = "FOVFix is loaded but its free-look angle could not be read";
                }
            }
            catch (Exception e) { HeadError = e.GetType().Name + ": " + e.Message; _headOk = false; }
        }

        static readonly object[] _one = new object[1];

        /// <summary>Fills g. g.valid is false outside a raid / hideout, when dead, or in third person.</summary>
        public static bool TryRead(GameLook g)
        {
            g.valid = false;
            g.deltaTime = ReadDeltaTime();   // every frame, also when there is no player (the hitch rule needs it at raid start)
            if (!_init) Init();
            if (!_ok) return false;
            try
            {
                object p = _myPlayer.GetValue(null, null);
                if (p == null) return false;
                if (_unityAlive != null) { _one[0] = p; if (!(bool)_unityAlive.Invoke(null, _one)) return false; }   // destroyed Unity object
                object hc = _health.GetValue(p, null);
                if (hc == null || !(bool)_isAlive.GetValue(hc, null)) return false;
                if (_pov != null && Convert.ToInt32(_pov.GetValue(p, null)) != 0) return false;   // EPointOfView.FirstPerson == 0
                object mc = _movementContext.GetValue(p, null);
                object st = _managedState.GetValue(p, null);
                if (mc == null || st == null) return false;
                object rot = _rotation.GetValue(mc, null), pl = _pitchLimit.GetValue(mc, null), yl = _yawLimit.GetValue(mc, null);
                float sp = (float)_surfacePitch.GetValue(mc, null);
                g.yaw = (float)_vx.GetValue(rot); g.pitch = LateInput.DeltaAngle(0f, (float)_vy.GetValue(rot));
                g.pitchMin = (float)_vx.GetValue(pl) + sp; g.pitchMax = (float)_vy.GetValue(pl) + sp;
                g.yawFree = (float)_vx.GetValue(yl) <= -359f && (float)_vy.GetValue(yl) >= 359f;
                g.rotMult = (float)_rotMult.Invoke(p, null);
                g.stateSens = (float)_stateSens.GetValue(st);
                g.speedClamp = (float)_speedClamp.GetValue(st);
                ReadTurnLimit(g, p, mc, st);
                g.axesIgnored = (bool)_axesIgnored.GetValue(mc, null);
                g.freeLook = (_mouseLook != null && (bool)_mouseLook.GetValue(p, null)) || (_isLooking != null && (bool)_isLooking.GetValue(p, null));
                g.headValid = false;
                if (_headOk) ReadHead(g, p, mc);
                g.valid = true;
                return true;
            }
            catch (Exception e) { Error = e.GetType().Name + ": " + e.Message; return false; }
        }

        static void ReadHead(GameLook g, object p, object mc)
        {
            try
            {
                object hs = _hardSettings.GetValue(null, null);
                if (hs == null) return;
                object hr = _headRot.GetValue(p);
                g.headYaw = (float)_v3y.GetValue(hr); g.headPitch = (float)_v3x.GetValue(hr);
                g.mouseLook = (bool)_mouseLook.GetValue(p, null);
                g.resettingLook = (bool)_resetting.GetValue(p, null);
                g.sprint = (bool)_sprint.GetValue(mc, null);
                object lh = _limH.GetValue(hs), lv = _limV.GetValue(hs);
                g.headYawMin = (float)_vx.GetValue(lh); g.headYawMax = (float)_vy.GetValue(lh);
                g.headVMin = (float)_vx.GetValue(lv); g.headVMax = (float)_vy.GetValue(lv);
                object hands = _hands.GetValue(p, null);
                g.lookPatched = false;
                if (_fovPresent && hands != null && _firearm.IsInstanceOfType(hands))
                {   // FOVFix FreeLookPatch: horizontal limit (-FreeLookAngle, FreeLookAngle), same aiming coefficient, same vertical limit
                    object entry = _fovAngle.GetValue(null, null);
                    if (entry == null) return;   // headValid stays false
                    float a = (float)_cfgValue.GetValue(entry, null);
                    g.headYawMin = -a; g.headYawMax = a; g.lookPatched = true;
                }
                if (hands != null && (bool)_isAiming.GetValue(hands, null))   // Player.Look: the local player is never IsAI
                {
                    float c = (float)_aimCoef.GetValue(hs);
                    g.headYawMin *= c; g.headYawMax *= c;
                }
                g.headValid = true;
            }
            catch (Exception e) { HeadError = e.GetType().Name + ": " + e.Message; g.headValid = false; }
        }
    }

    /// <summary>Rolling robust estimate of a constant: median of the last N samples plus an agreement test.</summary>
    internal sealed class Estimator
    {
        readonly double[] _s; readonly double[] _tmp; int _n, _i, _rejects;
        readonly int _minSamples, _maxRejects; readonly double _tol;
        public double Value; public bool Stable;
        public Estimator(int size, int minSamples, double tol, int maxRejects) { _s = new double[size]; _tmp = new double[size]; _minSamples = minSamples; _tol = tol; _maxRejects = maxRejects; }
        public void Reset() { _n = _i = _rejects = 0; Stable = false; Value = 0; }
        public bool Agrees(double v) { return Math.Abs(v - Value) <= _tol * Math.Abs(Value) + 1e-9; }
        public void Add(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return;
            // Once settled, a sample that disagrees is held back; only a long run of them (a real change) gets in.
            if (Stable && !Agrees(v)) { if (++_rejects < _maxRejects) return; Reset(); }
            else _rejects = 0;
            _s[_i] = v; _i = (_i + 1) % _s.Length; if (_n < _s.Length) _n++;
            Array.Copy(_s, _tmp, _n); Array.Sort(_tmp, 0, _n);
            Value = _tmp[_n / 2];
            int agree = 0; for (int k = 0; k < _n; k++) if (Agrees(_s[k])) agree++;
            Stable = _n >= _minSamples && agree * 4 >= _n * 3;
        }
    }

    /// <summary>The body model's learned numbers, as saved between sessions (no free-look head model: that recalibrates).</summary>
    public sealed class LiCalibration
    {
        public double DegPerAxisX, DegPerAxisY;     // degrees per axis unit per (rotMult x stateSens): binding sensitivity and invert
        public double AxisPerCountX, AxisPerCountY; // Unity axis units per source count
        public int Lag;                             // sticky camera lag (0 / 1)
        public string Key = "";                     // conditions they were learned under (set by the caller, e.g. game settings)
    }

    /// <summary>
    /// Calibration file: a version line, then key=value lines (invariant culture, round-trip numbers). Written atomically
    /// (temp file + replace) and only when the live, game-confirmed numbers first exist or change beyond the estimators' own
    /// tolerance, or the key changes. Any parse problem, absurd value, version or key mismatch = the file is ignored.
    /// Plain System.IO only (no Unity / BepInEx): the caller passes the path and the key.
    /// </summary>
    public sealed class LiCalibrationStore
    {
        public const string Header = "FrameWarpSpt LateInput calibration v1";
        public const double TolAxis = 0.02, TolUnit = 0.01;   // = the Estimator tolerances of _kAxis / _kU
        /// <summary>Axis units per count are saved exact (LateInput's per-frame quantum, not a burst ratio): a file that differs
        /// from the live value by more than this is rewritten, so a slightly wrong value cannot stay on disk session after session.</summary>
        public const double TolUnitWrite = 1e-4;
        public readonly string FilePath;
        LiCalibration _onDisk;           // what the file holds (loaded and valid for this key, or last written); null = nothing usable
        int _dropsSeen;                  // li.SavedDrops when the file was loaded / last written: a drop since = the game rejected it
        bool _writeFailed;
        public string LastMessage { get; private set; } = "";
        public int Writes { get; private set; }
        /// <summary>A write failed; MaybeSave does not try again this session.</summary>
        public bool WriteFailed { get { return _writeFailed; } }
        public LiCalibrationStore(string path) { FilePath = path; }

        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        static string CleanKey(string k) { return (k ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim(); }

        public static bool Plausible(LiCalibration c, out string why)
        {
            why = null;
            if (c == null) { why = "no values"; return false; }
            double[] ax = { c.DegPerAxisX, c.DegPerAxisY }, u = { c.AxisPerCountX, c.AxisPerCountY };
            for (int k = 0; k < 2; k++)
            {
                double a = Math.Abs(ax[k]), b = Math.Abs(u[k]);
                if (double.IsNaN(ax[k]) || double.IsInfinity(ax[k]) || !(a >= 1e-4 && a <= 1e4)) { why = "degrees per axis unit out of range"; return false; }
                if (double.IsNaN(u[k]) || double.IsInfinity(u[k]) || !(b >= 1e-6 && b <= 1e2)) { why = "axis units per count out of range"; return false; }
                if (!(a * b >= 1e-7 && a * b <= 1e2)) { why = "degrees per count out of range"; return false; }
            }
            if (c.Lag != 0 && c.Lag != 1) { why = "lag not 0 or 1"; return false; }
            return true;
        }

        public static string Format(LiCalibration c)
        {
            return Header + "\n" +
                "key=" + CleanKey(c.Key) + "\n" +
                "degPerAxisX=" + c.DegPerAxisX.ToString("R", Inv) + "\n" +
                "degPerAxisY=" + c.DegPerAxisY.ToString("R", Inv) + "\n" +
                "axisPerCountX=" + c.AxisPerCountX.ToString("R", Inv) + "\n" +
                "axisPerCountY=" + c.AxisPerCountY.ToString("R", Inv) + "\n" +
                "lag=" + c.Lag.ToString(Inv) + "\n";
        }

        /// <summary>Strict: header line exactly, every field exactly once, nothing else, numbers plausible, key equal.</summary>
        public static bool TryParse(string text, string key, out LiCalibration c, out string why)
        {
            c = null; why = null;
            if (text == null) { why = "empty"; return false; }
            string[] lines = text.Replace("\r", "").Split('\n');
            int n = lines.Length; while (n > 0 && lines[n - 1].Trim().Length == 0) n--;
            if (n == 0) { why = "empty"; return false; }
            if (lines[0].Trim() != Header) { why = "not a version 1 calibration file"; return false; }
            var r = new LiCalibration(); bool hk = false, hax = false, hay = false, hux = false, huy = false, hl = false;
            for (int l = 1; l < n; l++)
            {
                string s = lines[l]; int eq = s.IndexOf('=');
                if (eq <= 0) { why = "line " + (l + 1) + " is not key=value"; return false; }
                string name = s.Substring(0, eq).Trim(), val = s.Substring(eq + 1).Trim();
                double d; bool dup;
                const System.Globalization.NumberStyles F = System.Globalization.NumberStyles.Float;
                switch (name)
                {
                    case "key": dup = hk; hk = true; r.Key = val; break;
                    case "degPerAxisX": dup = hax; hax = true; if (!double.TryParse(val, F, Inv, out d)) { why = name + " unreadable"; return false; } r.DegPerAxisX = d; break;
                    case "degPerAxisY": dup = hay; hay = true; if (!double.TryParse(val, F, Inv, out d)) { why = name + " unreadable"; return false; } r.DegPerAxisY = d; break;
                    case "axisPerCountX": dup = hux; hux = true; if (!double.TryParse(val, F, Inv, out d)) { why = name + " unreadable"; return false; } r.AxisPerCountX = d; break;
                    case "axisPerCountY": dup = huy; huy = true; if (!double.TryParse(val, F, Inv, out d)) { why = name + " unreadable"; return false; } r.AxisPerCountY = d; break;
                    case "lag": dup = hl; hl = true; int li; if (!int.TryParse(val, System.Globalization.NumberStyles.Integer, Inv, out li)) { why = "lag unreadable"; return false; } r.Lag = li; break;
                    default: why = "unknown field " + name; return false;
                }
                if (dup) { why = "field " + name + " twice"; return false; }
            }
            if (!(hk && hax && hay && hux && huy && hl)) { why = "a field is missing"; return false; }
            if (!Plausible(r, out why)) return false;
            if (r.Key != CleanKey(key)) { why = "saved under other settings (" + r.Key + ", now " + CleanKey(key) + ")"; return false; }
            c = r; return true;
        }

        /// <summary>Once per session: read the file and hand valid values to li as provisional. Returns true if they are in use.</summary>
        public bool Load(LateInput li, string key)
        {
            _onDisk = null; _dropsSeen = li.SavedDrops;
            try
            {
                if (!System.IO.File.Exists(FilePath)) { LastMessage = "no saved calibration yet (" + FilePath + ")"; return false; }
                string text = System.IO.File.ReadAllText(FilePath);
                LiCalibration c; string why;
                if (!TryParse(text, key, out c, out why)) { LastMessage = "saved calibration ignored: " + why; return false; }
                _onDisk = c;
                if (!li.UseSaved(c)) { LastMessage = "saved calibration not used: " + li.SavedState; return false; }
                LastMessage = string.Format(Inv, "saved calibration loaded (deg/axis {0:G5} {1:G5}, axis/count {2:G5} {3:G5}, lag {4}); provisional until the game confirms it",
                    c.DegPerAxisX, c.DegPerAxisY, c.AxisPerCountX, c.AxisPerCountY, c.Lag);
                return true;
            }
            catch (Exception e) { LastMessage = "saved calibration ignored: " + e.GetType().Name + ": " + e.Message; return false; }
        }

        static bool Near(double a, double b, double tol) { return Math.Abs(a - b) <= tol * Math.Abs(b) + 1e-12; }
        public static bool Differs(LiCalibration a, LiCalibration b)
        {
            return !Near(a.DegPerAxisX, b.DegPerAxisX, TolAxis) || !Near(a.DegPerAxisY, b.DegPerAxisY, TolAxis) ||
                   !Near(a.AxisPerCountX, b.AxisPerCountX, TolUnitWrite) || !Near(a.AxisPerCountY, b.AxisPerCountY, TolUnitWrite) || a.Lag != b.Lag;
        }

        /// <summary>Call rarely (not per frame). Writes only when li holds live, game-confirmed values that the file does not
        /// already hold (beyond tolerance), the key changed, or the game rejected the file this session (then the confirmed
        /// values replace it even if they are close: a file that was dropped once would be dropped again next time).
        /// Returns true if it wrote.</summary>
        public bool MaybeSave(LateInput li, string key)
        {
            if (_writeFailed) return false;
            LiCalibration now;
            if (!li.TryGetLearned(out now)) return false;
            now.Key = CleanKey(key);
            bool rejected = li.SavedDrops != _dropsSeen;
            if (_onDisk != null && _onDisk.Key == now.Key && !Differs(now, _onDisk) && !rejected) return false;
            try
            {
                WriteAtomic(FilePath, Format(now));
                _onDisk = now; Writes++; _dropsSeen = li.SavedDrops;
                LastMessage = string.Format(Inv, "calibration saved (deg/axis {0:G5} {1:G5}, axis/count {2:G5} {3:G5}, lag {4}) to {5}",
                    now.DegPerAxisX, now.DegPerAxisY, now.AxisPerCountX, now.AxisPerCountY, now.Lag, FilePath);
                return true;
            }
            catch (Exception e) { _writeFailed = true; LastMessage = "calibration could not be saved (no more tries this session): " + e.GetType().Name + ": " + e.Message; return false; }
        }

        /// <summary>Temp file in the same folder, then replace (or move when there is no file yet): a reader sees the old file or the new one.</summary>
        public static void WriteAtomic(string path, string text)
        {
            string dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            System.IO.File.WriteAllText(tmp, text, new System.Text.UTF8Encoding(false));
            if (System.IO.File.Exists(path))
            {
                try { System.IO.File.Replace(tmp, path, null); }
                catch (Exception e) when (e is PlatformNotSupportedException || e is NotImplementedException) { System.IO.File.Copy(tmp, path, true); System.IO.File.Delete(tmp); }
            }
            else System.IO.File.Move(tmp, path);
        }
    }

    public sealed class LateInput
    {
        // ---- settings ----
        public float MaxDeltaDeg = 15f;      // hard limit on one late correction
        public float MaxAgeMs = 50f;         // older than this = hitch, do not warp
        public int ConsistentFramesNeeded = 12;
        int _stickyLag, _lagVotes, _stickyMode, _acctGood;
        public bool UseAccounting = true;    // prefer mode 1 (exact, no dependence on when the mark is taken) when it validates
        public int AccountingSlack = 2;      // counts of disagreement tolerated between the source and Unity before mode 1 is dropped
        public int ForceLag = -1;            // -1 = measure; 0 / 1 = fixed
        public bool FreeLook;                // warp during free look too (head model); set from LookAhead.FreeLook (config LateInput/FreeLook)
        /// <summary>The native presenter multiplies LiParams.maxDeltaDeg for its extra frames (presenter tuning key 9, default 3,
        /// capped by key 10, default 45; the plugin does not set either). Every hard limit handed over in maxDeltaDeg (free look:
        /// the head-yaw room; body: the game's turn limit for the next frame) is divided by this, so the extra frames stay inside
        /// it too. Must be >= the presenter's key 9 value; keep in step with it.</summary>
        public float PresenterDeltaScale = 3f;
        /// <summary>Slide cap: the most one picture is re-aimed (degrees, 0 = off, as before). A longer late turn is shown cut
        /// to this, same direction (LiParams.reserved, as ClampToTurnLimit), so the strip the warp has to make up at the screen
        /// edge stays narrow in a hard flick; the view trails the mouse by the rest until the game's next picture.</summary>
        public float SlideCapDeg;
        /// <summary>The presenter's upper bound on that scaled limit (presenter tuning key 10, default 45; the plugin does not
        /// set it). Used only when the general limit has grown at low fps (BodyLimit). Must be &gt;= the presenter's key 10 value; keep in step with it.</summary>
        public float PresenterDeltaCapDeg = 45f;
        /// <summary>Frame time above which a frame counts as a hitch: Unity may lose mouse input the source saw during it (the raw
        /// input queue overflows), so the saved-axis-scale bookkeeping and the burst ratio restart there instead of failing.
        /// Measured on the wall clock between two BeginFrame marks (and Unity's deltaTime, whichever is larger).</summary>
        public float HitchSeconds = 0.1f;
        /// <summary>Share of the shortest recent frame time assumed for the NEXT frame when the turn limit scales with the frame
        /// time (FrameSweep): its deltaTime is not known when the late turn is limited. Smaller = safer, fewer warps.</summary>
        public float NextFrameTimeShare = 0.75f;
        public float FreeLookMaxError = 0.7f;    // refuse free-look warp where the native model (yaw about world up, pitch about
                                                 // horizontal right, no cross terms) leaves more than this share of the turn unexplained
        /// <summary>Body warp through a state change instead of a pause (config "Advanced: Mouse" / "Keep warping through state
        /// changes"). Where the next turn's values are not known for sure (a sprint / jump command the animator has not shown yet,
        /// or values that changed this frame), the warp uses the LOWEST of every candidate: degrees per count from the lowest
        /// multiplier, the late-turn limit from the lowest next-frame limit. So it can only show less turn than the game then
        /// makes, never more. Candidates: the values read now and (changed values) last frame's, plus the per-state table
        /// (GameLook.tableRead): sprint for a coming sprint from Run / Idle; for a jump (or a sprint from any other state) the
        /// jump group (EftLook.JumpReach), idle, run and sprint. No table, or live values below the table: the old pause.
        /// Off: exactly the old behaviour.</summary>
        public bool KeepThroughStateChanges = true;
        /// <summary>Where the game's turn limit for the next frame holds the late turn below the general limit (sprint, FrameSweep,
        /// a coming state), a late turn longer than that limit but within the general limit (EffectiveMaxDeltaDeg) is shown cut
        /// to the limit (same direction, as the game's ClampRotation does) instead of not at all. Longer than the general limit
        /// stays refused (a count slip). Camera lag 0 only. Needs the cut in lateinput.cpp (LiParams.reserved); the lateinput.cpp
        /// from before it ignores reserved and refuses as before. Off: old behaviour.</summary>
        public bool ClampToTurnLimit = true;
        /// <summary>With ClampToTurnLimit and no general limit (MaxDeltaDeg 0): the longest late turn shown cut to the turn limit;
        /// longer ones are refused.</summary>
        public float FlickCeilingDeg = 45f;
        /// <summary>Input delay D in ms (config "Advanced: Prediction" / "Input delay (ms)"), 0..30. Each warp (single warp and
        /// every extra frame) aims at the mouse counts up to D ms before the warp, never before the frame's own input sample;
        /// look-ahead shortens its horizon by D (LookAhead.Compute uses InputDelayInUse). Handed to the native side
        /// (LiSetInputDelayMs) by FillParams when it changes. 0 = newest counts, exactly as before.</summary>
        public float InputDelayMs = 0f;
        /// <summary>The input delay the native side has in force (0 when the native build has no LiSetInputDelayMs).</summary>
        public float InputDelayInUse { get; private set; }
        float _delaySent = float.NaN; bool _delayMissing;
        /// <summary>Graded trust (config "Advanced: Mouse" / "Forgive one odd frame"): a frame on which the game's turn does not
        /// follow the mouse takes NeedFrames/2 (at least 1) off a score that good frames raise by 1 up to 2 x NeedFrames,
        /// instead of starting the count again from 0. Body warps need score >= NeedFrames, as before. Frames that cannot be
        /// judged (free look, axes ignored, ...), a miss while saved calibration values are in use and a saved-value drop
        /// still reset it to 0. Off: the old reset to 0 on every miss.</summary>
        public bool ForgiveOneOddFrame = true;
        /// <summary>Misses that did not stop body warps (ForgiveOneOddFrame), for the log.</summary>
        public int ForgivenMisses { get; private set; }

        // ---- low frame rate. All of it follows the game's measured frame time (FrameMs: wall clock between two
        // BeginFrame marks, hitches above HitchSeconds left out, a rise needs 2 of the last 3 frames, a fall eases out over
        // FrameTimeReleaseMs). At high fps every value below falls back to the fixed one above (MaxAgeMs, MaxDeltaDeg,
        // ConsistentFramesNeeded), so nothing changes there. ----
        /// <summary>Age limit = AgeFrames x FrameMs, at least MaxAgeMs, at most AgeCeilingMs. Off = MaxAgeMs as before.
        /// The single warp of a game frame runs about 1 to 1.6 frame times after the frame's mouse mark (main thread to the
        /// render thread), so a fixed 50 ms sits right on that range at 30 fps (on / off flicker) and below it at 20 fps.</summary>
        public bool AdaptiveAge = true;
        public float AgeFrames = 3f;
        public float AgeCeilingMs = 150f;        // genuinely stale input (long hitch) is refused beyond this whatever the fps
        public float FrameTimeReleaseMs = 1000f; // how slowly the frame-time estimate falls after the fps rises again
        /// <summary>The rotation test must pass for this long (ms of game frames) before a body warp, at least
        /// ConsistentMinFrames and at most ConsistentFramesNeeded frames. 0 = always ConsistentFramesNeeded (as before).
        /// Applies only below LowFpsRefFps (average frame time): at 60 fps and up always ConsistentFramesNeeded. Just below
        /// 60 fps 9 frames (a step from 12), at 30 fps 5, at 20 fps 3, instead of 400 / 600 ms.</summary>
        public float ConsistentMs = 135f;
        public int ConsistentMinFrames = 3;
        /// <summary>The general late-turn limit (MaxDeltaDeg) grows with FrameScale (frame time / reference frame time, 1 ..
        /// LowFpsMaxScale), up to MaxDeltaCeilDeg: at 30 fps a game frame covers three times the mouse movement it does at 87
        /// fps, and a refused late turn shows the game's own (older) view, i.e. a snap back. The game's own turn limit
        /// (BodyLimit) still caps it as before.</summary>
        public bool ScaleMaxDelta = true;
        public float MaxDeltaCeilDeg = 45f;
        public float LowFpsRefFps = 60f, LowFpsMaxScale = 3f;

        // ---- state for logs ----
        public bool Running { get; private set; }
        public string Reason { get; private set; } = "not started";   // why the last FillParams said no
        public int Lag { get; private set; }
        public float DegPerCountX { get; private set; }
        public float DegPerCountY { get; private set; }
        public bool AccountingValid { get { return _acctValid; } }
        public long PendingX { get; private set; }   // source counts the game had not consumed at the last mark (mode 1 view)
        public long PendingY { get; private set; }
        /// <summary>This frame the mouse drives the head (free look) and FreeLook is on. The weapon and arms are then NOT glued to
        /// the camera: a no-warp mask should not be used for such a frame.</summary>
        public bool HeadMode { get; private set; }
        /// <summary>The last FillParams that returned true used the free-look (head) model.</summary>
        public bool LastFillWasHead { get; private set; }
        public double HeadDegPerAxisX { get { return _kHeadX.Value; } }
        public double HeadDegPerAxisY { get { return _kHeadY.Value; } }
        /// <summary>Live degrees per axis unit (body), and whether both are settled.</summary>
        public double DegPerAxisX { get { return _kAxisX.Value; } }
        public double DegPerAxisY { get { return _kAxisY.Value; } }
        public bool DegPerAxisStable { get { return _kAxisX.Stable && _kAxisY.Stable; } }
        /// <summary>Frames on which the game's turn limit cut the turn and the rotation test still passed (it predicts the limit).</summary>
        public int LimitedFrames { get; private set; }
        /// <summary>Warps made through a state change (KeepThroughStateChanges) that the old rule would have refused: values
        /// changed this frame, and a coming sprint / jump.</summary>
        public int ThroughChangedFrames { get; private set; }
        public int ThroughPendingFrames { get; private set; }
        /// <summary>Warps whose late-turn limit asks the native side to cut a longer turn to it (ClampToTurnLimit).</summary>
        public int ClampOfferedFrames { get; private set; }
        /// <summary>The game's live values fell below the state table (then not used again until the next player's table).</summary>
        public int TableMismatches { get; private set; }
        public string TableMismatch { get; private set; } = "";
        bool _tableBad; int _tableBadId;
        double _chgM1 = double.NaN; float _chgC1, _chgR1; int _chgMode1;   // last frame's values when they changed this frame
        float _refuseDeg;   // LiParams.reserved for this fill (0 = refuse above maxDeltaDeg, as before)
        /// <summary>Frames the rotation test passed only with the previous frame's state values (the state's sensitivity / limit
        /// changed after the game turned: animator state entry, Universal Sensitivity's ClampRotation prefix, ADS).</summary>
        public int PrevValueFrames { get; private set; }
        /// <summary>Body warps refused because a sprint / jump state may take over before the next turn (PendingStateEntry).</summary>
        public int PendingStateFrames { get; private set; }
        /// <summary>Frames counted as hitches (wall-clock or Unity frame time above HitchSeconds).</summary>
        public int HitchFrames { get; private set; }
        /// <summary>The last frame the rotation test failed, with what it compared (empty = none yet).</summary>
        public string LastMiss { get; private set; } = "";
        /// <summary>The limit handed to the native side for the last body warp (degrees), and the game's next-frame allowance it came from.</summary>
        public float LastBudgetDeg { get; private set; }
        /// <summary>Axis units per count come from Unity's per-frame quantum (exact), not only from burst ratios.</summary>
        public bool AxisPerCountExact { get { return _fOkX && _kFX.Stable && _fOkY && _kFY.Stable; } }

        // ---- frame time (low frame rate) ----
        double _frameMsHeld, _frameMsAvg;
        readonly double[] _wallRing = new double[3]; int _wallN;
        /// <summary>Game frame time in ms as the limits use it (rises after 2 of 3 slower frames, falls slowly). 0 = not known yet.</summary>
        public float FrameMs { get { return (float)_frameMsHeld; } }
        /// <summary>Plain average game frame time in ms (EMA, hitches left out). 0 = not known yet.</summary>
        public float FrameMsAvg { get { return (float)_frameMsAvg; } }
        /// <summary>Body warps refused because the frame's mouse sample was already older than AgeLimitMs (hitch).</summary>
        public int StaleRefusals { get; private set; }
        /// <summary>frame time / reference frame time, clamped to 1 .. maxScale (1 while the frame time is not known).</summary>
        public double FrameScale(double refFps, double maxScale) { return ScaleOf(_frameMsHeld, refFps, maxScale); }
        /// <summary>The same from the plain average (FrameMsAvg): no hold after a short dip, so a 2-frame stutter at 144 fps
        /// leaves it at 1. For what should only follow a sustained frame rate (look-ahead, movement fade, re-arm count).</summary>
        public double FrameScaleAvg(double refFps, double maxScale) { return ScaleOf(_frameMsAvg, refFps, maxScale); }
        static double ScaleOf(double ms, double refFps, double maxScale)
        {
            if (!(ms > 0) || !(refFps > 0)) return 1.0;
            double s = ms * refFps / 1000.0;
            return Math.Max(1.0, Math.Min(Math.Max(1.0, maxScale), s));
        }
        /// <summary>Age limit handed to the native side (LiParams.maxAgeMs) by the last FillParams (before the first one: from
        /// the frame-time history alone); 0 = no limit (MaxAgeMs 0).</summary>
        public float AgeLimitMs { get { return _lastAgeLimit >= 0f ? _lastAgeLimit : AgeLimitFor(AgeFrameMs(0.0)); } }
        float _lastAgeLimit = -1f;
        double _lastWallMs;
        /// <summary>Frame time the age limit of this frame is based on: the history (FrameMs, needs two slow frames to rise) or
        /// the last frame's own length, whichever is longer (so the second frame of a sudden dip is covered). The time spent
        /// in the CURRENT frame does not raise it: at FillParams a long current frame cannot be told apart from a hitch inside
        /// the frame after its mouse mark (where Unity can lose input), so it must meet the limit of the frames before it.
        /// Cost: the very first slow frame of a sudden dip may be refused (one frame). elapsedMs is unused (kept for the call).</summary>
        double AgeFrameMs(double elapsedMs)
        {
            return Math.Max(_frameMsHeld, _lastWallMs);
        }
        float AgeLimitFor(double frameMs)
        {
            if (!(MaxAgeMs > 0f)) return 0f;
            if (!AdaptiveAge || !(frameMs > 0)) return MaxAgeMs;
            double lim = Math.Max(1.0, AgeFrames) * frameMs;
            return (float)Math.Max(MaxAgeMs, Math.Min(Math.Max(MaxAgeMs, AgeCeilingMs), lim));
        }
        /// <summary>The general late-turn limit in use (see ScaleMaxDelta); 0 = none (MaxDeltaDeg 0).</summary>
        public float EffectiveMaxDeltaDeg
        {
            get
            {
                if (!(MaxDeltaDeg > 0f)) return 0f;
                if (!ScaleMaxDelta) return MaxDeltaDeg;
                double s = FrameScale(LowFpsRefFps, LowFpsMaxScale);
                return (float)Math.Min(Math.Max(MaxDeltaDeg, MaxDeltaCeilDeg), MaxDeltaDeg * s);
            }
        }
        /// <summary>Consistent frames needed before a body warp this frame (see ConsistentMs).</summary>
        public int NeedFrames
        {
            get
            {
                int full = Math.Max(1, ConsistentFramesNeeded);
                // Only below the reference fps (LowFpsRefFps), and from the plain average (no hold after a short dip):
                // at and above it the old fixed count stays.
                if (!(ConsistentMs > 0f) || !(_frameMsAvg > 0) || !(FrameScaleAvg(LowFpsRefFps, LowFpsMaxScale) > 1.0)) return full;
                double n = Math.Ceiling(ConsistentMs / _frameMsAvg);
                int min = Math.Max(1, Math.Min(ConsistentMinFrames, full));
                return n >= full ? full : Math.Max(min, (int)n);
            }
        }
        void TrackFrameTime(double wallMs)
        {
            if (!(wallMs > 0) || wallMs > HitchSeconds * 1000.0) { _lastWallMs = 0; return; }   // a hitch is not a frame rate
            _lastWallMs = wallMs;
            _frameMsAvg = _frameMsAvg > 0 ? _frameMsAvg + 0.1 * (wallMs - _frameMsAvg) : wallMs;
            _wallRing[_wallN % 3] = wallMs; _wallN++;
            // Median of the last three: one slow (or fast) frame alone moves nothing; a real change of fps shows after two.
            double m = wallMs;
            if (_wallN >= 3) { double a = _wallRing[0], b = _wallRing[1], c = _wallRing[2]; m = Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c)); }
            if (!(_frameMsHeld > 0) || m >= _frameMsHeld) _frameMsHeld = m;
            else _frameMsHeld += (m - _frameMsHeld) * (FrameTimeReleaseMs > 1f ? 1.0 - Math.Exp(-m / FrameTimeReleaseMs) : 1.0);
        }

        const int Hist = 16;
        const byte KindNone = 0, KindBody = 1, KindHead = 2;
        // Mouse has the head, but it sits at its sideways limit where the up / down value cannot be read back (HeadVertical NaN):
        // no late turn is shown there, the warp and the extra frames keep running (FillParams, HoldHead). Not a model frame.
        const byte KindHeadEnd = 3;
        readonly long[] _mark = new long[Hist], _natX = new long[Hist], _natY = new long[Hist], _uX = new long[Hist], _uY = new long[Hist];
        readonly float[] _yaw = new float[Hist], _pitch = new float[Hist];
        readonly bool[] _lookOk = new bool[Hist];
        // per frame: which model applies (KindBody: mouse turns MovementContext; KindHead: mouse turns the head; KindNone: neither)
        readonly byte[] _kind = new byte[Hist];
        readonly float[] _hYaw = new float[Hist], _hPitch = new float[Hist], _hV = new float[Hist];   // HeadRotation.y, .x, and _vertical
        // per frame: Unity mouse axes (the free-look gate below needs the previous frame's), and the camera's world yaw at FillParams
        readonly float[] _axX = new float[Hist], _axY = new float[Hist], _camYaw = new float[Hist];
        readonly long[] _camAt = new long[Hist];
        long _frame;
        float _axisX, _axisY;
        long _cntX, _cntY;               // source counts between the previous mark and this one
        bool _haveSource;

        // degrees per axis unit per (rotMult * stateSens): EFT's InputAxis sensitivity and the invert flags
        readonly Estimator _kAxisX = new Estimator(16, 6, 0.02, 30), _kAxisY = new Estimator(16, 6, 0.02, 30);
        // Unity axis units per source count: the "Mouse X"/"Mouse Y" axis sensitivity and sign
        readonly Estimator _kUX = new Estimator(9, 3, 0.01, 6), _kUY = new Estimator(9, 3, 0.01, 6);
        // The same, exact: Unity's axis is a whole number n of counts times the scale, so axis / n (n from the burst ratio, small n
        // only) is the scale itself, independent of whether the source and Unity saw the same counts. Burst ratios are not: a
        // burst in which Unity lost counts the source saw (hitch, raw input queue overflow) gives a ratio a little low, and the
        // median of such bursts was saved (game log: x 0.024987 vs y -0.025, then "does not add up" on the next start).
        // Used once it agrees with the burst ratio (_fOk); from then on it is the live scale.
        readonly Estimator _kFX = new Estimator(16, 6, 2e-4, 30), _kFY = new Estimator(16, 6, 2e-4, 30);
        bool _fOkX, _fOkY;
        bool LiveUXKnown { get { return (_fOkX && _kFX.Stable) || _kUX.Stable; } }
        bool LiveUYKnown { get { return (_fOkY && _kFY.Stable) || _kUY.Stable; } }
        double LiveUX { get { return _fOkX && _kFX.Stable ? _kFX.Value : _kUX.Value; } }
        double LiveUY { get { return _fOkY && _kFY.Stable ? _kFY.Value : _kUY.Value; } }
        // ---- the game's turn limit (see GameLook.capMode and EftLook.InitTurnLimit) ----
        // The state values (sensitivity, limit) LateUpdate reads can differ from the ones the game turned with this frame: the
        // animator enters a state (PlayerStateContainer.OnStateEnter, re-entries too) in GameWorld.Update, possibly after the
        // turn (the order against InputManager.Update is not fixed; the other order is PendingStateEntry's case), and Universal Sensitivity sets
        // StateSensitivity = 1 (and Jump's limit to 99) only inside ClampRotation, i.e. at the next turn. So the test also accepts
        // the previous frame's values (_p*), learns only where both agree, and the warp is refused for a frame whose next-frame
        // values are ambiguous (_valAmbiguous).
        bool _pv; double _pm; float _pC, _pR; int _pMode;
        long _qpcFreq; bool _hitch;
        bool _valAmbiguous;
        readonly bool[] _limited = new bool[Hist];      // the game's turn limit cut this frame's turn (or may have)
        readonly float[] _dt = new float[Hist];
        // head (free look): degrees of _horizontal / _vertical per axis unit (sign included; Player.Look uses no rotation multiplier).
        // Two hypotheses, tracked side by side, index = head lag: 0 = HeadRotation shows this frame's input (vanilla Player.Look),
        // 1 = it shows the previous frame's (Fontaine-FOVFix FreeLookPatch builds HeadRotation from the values it read BEFORE
        // applying the input). The data decide (HeadLag); each hypothesis has its own estimators and consistency count.
        readonly Estimator[] _kHX = { new Estimator(16, 6, 0.02, 30), new Estimator(16, 6, 0.02, 30) };
        readonly Estimator[] _kHY = { new Estimator(16, 6, 0.02, 30), new Estimator(16, 6, 0.02, 30) };
        readonly int[] _hCons = new int[2];
        /// <summary>Head lag the data support (0 or 1), -1 = neither yet (or both equally: ambiguous).</summary>
        public int HeadLag { get; private set; } = -1;
        int _hConsistent { get { return HeadLag >= 0 ? _hCons[HeadLag] : Math.Max(_hCons[0], _hCons[1]); } }
        Estimator _kHeadX { get { return _kHX[HeadLag >= 0 ? HeadLag : (_hCons[1] > _hCons[0] ? 1 : 0)]; } }
        Estimator _kHeadY { get { return _kHY[HeadLag >= 0 ? HeadLag : (_hCons[1] > _hCons[0] ? 1 : 0)]; } }
        // Camera check for free look: does the camera's world yaw turn by +alpha or by -alpha x (change of HeadRotation.y)?
        // The head angles are applied under animated camera bones (ProceduralWeaponAnimation: CameraAnimatedFP x TP x
        // Euler(CameraRotation + head) x _rotationOffset; the offset and the bone axes are prefab data), so the code alone does
        // not pin the direction down. Player.Look turns _horizontal AGAINST the mouse (_horizontal - axes[LookX]; game log:
        // head deg/axis x -5 vs body +5) while free look turns the view WITH it, so -1 is the expected value in game.
        // The sign is learned from the camera, not assumed; the warp uses it (FillHead). Votes decay; see CameraVote.
        double _camPlus, _camMinus, _camOther;
        public int CameraSign { get; private set; }     // camera world yaw per alpha x head yaw: +1 or -1 once confirmed, 0 not known / unclear
        public int HeadGatedFrames { get; private set; } // free-look frames on which the game dropped an axis (see ObserveHead)
        int _consistent, _idleRun;
        int _trust;   // graded score (ForgiveOneOddFrame); _consistent stays the plain run of good frames (TryGetLearned, off state)
        bool _burstClean;
        double _aCumX, _aCumY, _aCpX, _aCpY; long _nCpX, _nCpY; bool _haveCp;
        long _uCumX, _uCumY, _offX, _offY; bool _acctValid;
        GameLook _g = new GameLook(); bool _inputActive;
        float _prevCamYaw = float.NaN; double _lagE0, _lagE1, _lagN;

        // ---- saved calibration (UseSaved): provisional values, kept apart from the live estimators ----
        // The estimators above keep learning from the game exactly as without a file. Per quantity, while its live estimator is
        // not Stable, the saved value stands in (body model only; accounting and free look use live values only). Every check
        // below reuses an existing test; a failure drops all saved values at once (DropSaved) and the live path takes over.
        /// <summary>Moving frames the game must turn as the saved values predict (and, for saved axis units per count, show
        /// whole counts) before a saved value is used for a warp. The usual ConsistentFramesNeeded applies as well.</summary>
        public int SavedConfirmFrames = 2;
        /// <summary>Failures that drop the saved values (frames where the game turned against them, or axis-scale failures).</summary>
        public int SavedMismatchFrames = 3;
        /// <summary>A saved axis scale made doubtful only by "does not add up" failures is trusted again after this many counts on
        /// each doubtful axis (and SavedRecoverFrames checked frames) pass every check since the last failure; the strike count
        /// starts again then. A one-off loss of input on Unity's side (the 11 Dec raid: three such failures on y spread over a
        /// minute; the relearned scale was the saved one exactly) fails that check once; a wrong scale keeps failing it within a
        /// few counts (the half-scale alias within 4 or so). Whole-count and burst failures are not forgiven this way.</summary>
        public int SavedRecoverCounts = 60, SavedRecoverFrames = 20;
        double _svCleanX, _svCleanY; int _svCleanFrames; bool _svHardFail;
        /// <summary>Times a doubtful saved axis scale was trusted again after a clean stretch (see SavedRecoverCounts).</summary>
        public int SavedRecoveries { get; private set; }
        /// <summary>Why the saved values last failed a check (frame number first), for logs and Status. Empty = never.</summary>
        public string SavedLastFailure { get; private set; } = "";
        bool _svActive, _svAxX, _svAxY, _svUX, _svUY, _svUSuspect, _lagFromFile, _svRefOk;
        double _svAxisX, _svAxisY, _svUnitX, _svUnitY;
        int _svOkFrames, _svUOkFrames, _svBadRun, _svUFails, _svLagAgree, _svLagBadRun;
        double _svRefAX, _svRefAY, _svRefSX, _svRefSY; long _svRefNX, _svRefNY;
        /// <summary>Saved values stand in for at least one quantity the game has not confirmed yet.</summary>
        public bool UsingSaved { get { return _svActive; } }
        /// <summary>none / in use / confirmed / dropped: why / ignored: why (for logs and Status).</summary>
        public string SavedState { get; private set; } = "none";
        public int SavedDrops { get; private set; }
        /// <summary>Frames / bursts on which the game disagreed with a saved value (each blocks saved-value warps at once).</summary>
        public int SavedFailures { get; private set; }
        static bool Near(double a, double b, double tol) { return Math.Abs(a - b) <= tol * Math.Abs(b) + 1e-12; }
        // effective body values: live once Stable, else the saved stand-in
        bool AxisKnown { get { return (_kAxisX.Stable || _svAxX) && (_kAxisY.Stable || _svAxY); } }
        double AxX { get { return _kAxisX.Stable ? _kAxisX.Value : _svAxisX; } }
        double AxY { get { return _kAxisY.Stable ? _kAxisY.Value : _svAxisY; } }
        bool UnitKnown { get { return (LiveUXKnown || (_svUX && !_svUSuspect)) && (LiveUYKnown || (_svUY && !_svUSuspect)); } }
        double UX { get { return LiveUXKnown ? LiveUX : _svUnitX; } }
        double UY { get { return LiveUYKnown ? LiveUY : _svUnitY; } }
        bool SavedAxisInUse { get { return (_svAxX && !_kAxisX.Stable) || (_svAxY && !_kAxisY.Stable); } }
        bool SavedUnitInUse { get { return (_svUX && !LiveUXKnown) || (_svUY && !LiveUYKnown); } }

        public static float DeltaAngle(float from, float to)
        {
            float d = (to - from) % 360f;
            if (d > 180f) d -= 360f; else if (d < -180f) d += 360f;
            return d;
        }
        static int Ix(long f) { return (int)(((f % Hist) + Hist) % Hist); }

        /// <summary>Starts the mouse source. helperExe = full path of lateinput_helper.exe (backend 2).</summary>
        public bool Start(string helperExe, int backend = LiNative.BackendHelper)
        {
            if (LiNative.LiParamsSize() != Marshal.SizeOf(typeof(LiParams))) { Reason = "LiParams size mismatch"; return false; }
            Running = LiNative.LiStart(backend, helperExe) != 0;
            _qpcFreq = LiNative.LiQpcFreq();
            _delaySent = float.NaN;   // FillParams hands the delay over again
            Reason = Running ? "calibrating" : "mouse source failed to start";
            ResetCalibration();
            return Running;
        }
        /// <summary>Unity axis units per mouse count, once learned (constant for a game build: may be saved and given back to Seed).</summary>
        public bool AxisPerCountKnown { get { return LiveUXKnown && LiveUYKnown; } }
        public double AxisPerCountX { get { return LiveUX; } }
        public double AxisPerCountY { get { return LiveUY; } }
        /// <summary>Optional: start from a saved axis-per-count so the first raid does not wait for it. Wrong values get replaced.</summary>
        public void Seed(double axisPerCountX, double axisPerCountY)
        {
            if (axisPerCountX == 0 || axisPerCountY == 0) return;
            for (int k = 0; k < 3; k++) { _kUX.Add(axisPerCountX); _kUY.Add(axisPerCountY); }
        }
        public void Stop() { if (Running) LiNative.LiStop(); Running = false; Reason = "stopped"; }

        // Hands InputDelayMs to the native side when it changed (and once after Start: the native value is process-wide). An older
        // native build without LiSetInputDelayMs: delay 0 everywhere (InputDelayInUse 0), so look-ahead and warp never disagree.
        void PushInputDelay()
        {
            float want = float.IsNaN(InputDelayMs) || InputDelayMs < 0f ? 0f : InputDelayMs > 30f ? 30f : InputDelayMs;
            if (_delayMissing || want == _delaySent) return;
            try { InputDelayInUse = LiNative.LiSetInputDelayMs(want); _delaySent = want; }
            catch (EntryPointNotFoundException) { _delayMissing = true; InputDelayInUse = 0f; }
        }

        /// <summary>
        /// Saved body calibration (LiCalibrationStore.Load). Provisional: each value stands in only until its live estimator is
        /// Stable (then it must agree, or all are dropped), is used for a warp only after SavedConfirmFrames moving frames on
        /// which the game turned as it predicts, and is dropped at once when the game disagrees (see ObserveGame / FillParams).
        /// Call after Start. Returns false (and uses nothing) for implausible values or when nothing is left to learn.
        /// </summary>
        public bool UseSaved(LiCalibration c)
        {
            string why;
            if (!Running) { SavedState = "ignored: late input not running"; return false; }
            if (!LiCalibrationStore.Plausible(c, out why)) { SavedState = "ignored: " + why; return false; }
            ClearSaved();
            _svAxX = !_kAxisX.Stable; _svAxY = !_kAxisY.Stable; _svUX = !LiveUXKnown; _svUY = !LiveUYKnown;
            _svAxisX = c.DegPerAxisX; _svAxisY = c.DegPerAxisY; _svUnitX = c.AxisPerCountX; _svUnitY = c.AxisPerCountY;
            // The camera lag: only while there is no evidence yet (the vote below starts at 0 otherwise, as without a file).
            if (ForceLag < 0 && _lagN <= 15) { _stickyLag = c.Lag; _lagVotes = 0; _lagFromFile = true; }
            _svActive = _svAxX || _svAxY || _svUX || _svUY;
            SavedState = _svActive ? "in use, not yet confirmed by the game" : "not needed (already calibrated)";
            return _svActive;
        }

        /// <summary>Stop using the saved values at once and relearn (live estimators carry on; the full ConsistentFramesNeeded applies).</summary>
        public void DropSaved(string why)
        {
            if (!_svActive && !_lagFromFile) return;
            bool lagOnly = !_svActive;
            if (_lagFromFile && _lagN <= 15) { _stickyLag = 0; _lagVotes = 0; }   // no evidence yet: back to the fresh default
            ClearSaved();
            if (!lagOnly) { _consistent = 0; _trust = 0; }
            SavedDrops++;
            SavedState = "dropped: " + why;
        }

        void ClearSaved()
        {
            _svActive = _svAxX = _svAxY = _svUX = _svUY = _svUSuspect = _lagFromFile = _svRefOk = false;
            _svOkFrames = _svUOkFrames = _svBadRun = _svUFails = _svLagAgree = _svLagBadRun = 0;
            _svCleanX = _svCleanY = 0; _svCleanFrames = 0; _svHardFail = false;
        }

        /// <summary>The live (not saved) body calibration, once all of it is Stable, the game follows it (ConsistentFramesNeeded)
        /// and no saved value is still unconfirmed. For LiCalibrationStore.MaybeSave.</summary>
        public bool TryGetLearned(out LiCalibration c)
        {
            c = null;
            // Axis units per count only once exact (AxisPerCountExact): a burst ratio can be a little off, and a saved value
            // that is a little off fails the next session's whole-count checks on fast turns.
            if (!Running || _svActive || !(_kAxisX.Stable && _kAxisY.Stable && AxisPerCountExact) || _consistent < ConsistentFramesNeeded) return false;
            var r = new LiCalibration { DegPerAxisX = _kAxisX.Value, DegPerAxisY = _kAxisY.Value, AxisPerCountX = LiveUX, AxisPerCountY = LiveUY, Lag = _stickyLag };
            string why;
            if (!LiCalibrationStore.Plausible(r, out why)) return false;
            c = r; return true;
        }

        // Each live estimator that has become Stable must agree with the saved value it replaces (same tolerance as the
        // estimator itself); then that value is retired. All retired = confirmed.
        void RetireSaved()
        {
            if (_svAxX && _kAxisX.Stable) { if (Near(_kAxisX.Value, _svAxisX, LiCalibrationStore.TolAxis)) _svAxX = false; else { DropSaved("the learned degrees per axis unit (x) differ from the saved ones"); return; } }
            if (_svAxY && _kAxisY.Stable) { if (Near(_kAxisY.Value, _svAxisY, LiCalibrationStore.TolAxis)) _svAxY = false; else { DropSaved("the learned degrees per axis unit (y) differ from the saved ones"); return; } }
            if (_svUX && LiveUXKnown) { if (Near(LiveUX, _svUnitX, LiCalibrationStore.TolUnit)) _svUX = false; else { DropSaved("the learned axis units per count (x) differ from the saved ones"); return; } }
            if (_svUY && LiveUYKnown) { if (Near(LiveUY, _svUnitY, LiCalibrationStore.TolUnit)) _svUY = false; else { DropSaved("the learned axis units per count (y) differ from the saved ones"); return; } }
            if (!(_svAxX || _svAxY || _svUX || _svUY)) { _svActive = false; _svUSuspect = false; SavedState = "confirmed by the game (live values in use)"; }
        }

        // Saved camera lag, per frame, from the same comparison the lag vote uses (camera yaw change against this frame's and
        // the previous frame's body turn). A saved lag, 0 or 1, must be confirmed before it is used (FillParams): a fresh start
        // would warp with lag 0 only ~146 frames in, with evidence by then; a saved one would warp at once. A lag that the
        // frames contradict SavedMismatchFrames times in a row goes.
        void SavedLagVote(double e0, double e1)
        {
            double eSaved = _stickyLag == 1 ? e1 : e0, eOther = _stickyLag == 1 ? e0 : e1;
            if (eSaved < 0.5 * eOther) { _svLagAgree++; _svLagBadRun = 0; }
            else if (eOther < 0.5 * eSaved && ++_svLagBadRun >= SavedMismatchFrames)
            {
                _lagFromFile = false; _stickyLag = 0; _lagVotes = 0;   // the fresh default; the usual vote goes on from there
                SavedFailures++;
                if (_svActive) DropSaved("the camera lag differs from the saved one");
                else { SavedDrops++; SavedState = "dropped: the camera lag differs from the saved one"; }
            }
        }

        void SavedUnitFail(string why, bool addUp = false)
        {
            SavedFailures++; _svUSuspect = true;   // no warp with a saved axis scale (UnitKnown) until a clean stretch or the live value
            SavedLastFailure = "frame " + _frame + ": " + why;
            if (!addUp) _svHardFail = true;        // whole-count / burst: never forgiven by a clean stretch
            _svCleanX = _svCleanY = 0; _svCleanFrames = 0;
            if (++_svUFails >= SavedMismatchFrames) DropSaved(why);
        }

        // Saved axis units per count, per frame. The rotation test cannot see this factor (it works on the axis), so two of the
        // existing accounting tests are used: the axis must be a whole number of counts (BeginFrame, 0.15), and what Unity
        // consumed (cumulative axis / scale) may differ from what the source delivered only by what arrived between Unity's
        // pump and the mark, bounded as in BeginFrame by the counts since the previous mark + AccountingSlack. The reference
        // is taken at the first frame (bounded by its own counts) and re-taken exactly at every idle checkpoint.
        //
        // A hitch frame (_hitch: wall-clock interval or deltaTime > HitchSeconds) re-takes the reference without a verdict: Unity can lose mouse input the source
        // saw while the game stands still (game log: "freeze 1499 ms" at raid start, then this check failed on three frames in a
        // row and dropped a file the game had confirmed one session earlier). After an "add up" failure the reference is re-taken
        // too, so one misalignment counts once: a wrong scale keeps failing as the counts grow again (three times = dropped), a
        // single loss does not. The whole-count test (per frame) is unchanged.
        void CheckSavedUnit(int i)
        {
            if (!_inputActive || !_haveSource || _frame < 3 || _hitch) { _svRefOk = false; return; }
            if (!_svRefOk)
            {
                _svRefAX = _aCumX; _svRefAY = _aCumY; _svRefNX = _natX[i]; _svRefNY = _natY[i];
                _svRefSX = Math.Abs(_cntX); _svRefSY = Math.Abs(_cntY); _svRefOk = true;
                return;
            }
            bool fail = false, addUp = false, wholeFail = false; int tested = 0; string why = null;
            if (_svUX && !LiveUXKnown)
            {
                if (_axisX != 0f) { tested++; double nx = _axisX / _svUnitX; if (Math.Abs(nx - Math.Round(nx)) > 0.15) { fail = true; wholeFail = true; why = "the axis (x) is not a whole number of counts at the saved scale"; } }
                double d = (_aCumX - _svRefAX) / _svUnitX - (_natX[i] - _svRefNX);
                if (Math.Abs(d) > _svRefSX + Math.Abs(_cntX) + 2 * AccountingSlack) { fail = true; addUp = true; why = "the axis (x) does not add up to the mouse counts at the saved scale"; }
            }
            if (_svUY && !LiveUYKnown)
            {
                if (_axisY != 0f) { tested++; double ny = _axisY / _svUnitY; if (Math.Abs(ny - Math.Round(ny)) > 0.15) { fail = true; wholeFail = true; why = "the axis (y) is not a whole number of counts at the saved scale"; } }
                double d = (_aCumY - _svRefAY) / _svUnitY - (_natY[i] - _svRefNY);
                if (Math.Abs(d) > _svRefSY + Math.Abs(_cntY) + 2 * AccountingSlack) { fail = true; addUp = true; why = "the axis (y) does not add up to the mouse counts at the saved scale"; }
            }
            if (fail) { SavedUnitFail(why, addUp && !wholeFail); if (addUp) _svRefOk = false; }
            else if (tested > 0)
            {
                _svUOkFrames++;
                if (_svUSuspect && !_svHardFail)
                {   // clean stretch after "does not add up" failures only: counts moved on each doubtful axis, every check passed
                    if (_svUX && !LiveUXKnown) _svCleanX += Math.Abs(Math.Round(_axisX / _svUnitX));
                    if (_svUY && !LiveUYKnown) _svCleanY += Math.Abs(Math.Round(_axisY / _svUnitY));
                    _svCleanFrames++;
                    bool needX = _svUX && !LiveUXKnown, needY = _svUY && !LiveUYKnown;
                    if (_svCleanFrames >= SavedRecoverFrames && (!needX || _svCleanX >= SavedRecoverCounts) && (!needY || _svCleanY >= SavedRecoverCounts))
                    { _svUSuspect = false; _svUFails = 0; _svCleanX = _svCleanY = 0; _svCleanFrames = 0; SavedRecoveries++; }
                }
            }
        }

        public void ResetCalibration()
        {
            ClearSaved(); if (SavedState != "none") SavedState = "reset";
            _kAxisX.Reset(); _kAxisY.Reset(); _kUX.Reset(); _kUY.Reset(); _kFX.Reset(); _kFY.Reset(); _fOkX = _fOkY = false;
            _pv = false; _valAmbiguous = false; LimitedFrames = 0; PrevValueFrames = 0; LastMiss = ""; PendingStateFrames = 0; HitchFrames = 0; _hitch = false;
            _chgM1 = double.NaN;   // a table found wrong stays unused until the next player's table (GameLook.tableId)
            for (int L = 0; L < 2; L++) { _kHX[L].Reset(); _kHY[L].Reset(); _hCons[L] = 0; }
            HeadLag = -1;
            _consistent = 0; _trust = 0; ForgivenMisses = 0; _idleRun = 0; _haveCp = false; _acctValid = false; _burstClean = false; _lagE0 = _lagE1 = _lagN = 0;
            _camPlus = _camMinus = _camOther = 0; CameraSign = 0; HeadGatedFrames = 0;
            for (int i = 0; i < Hist; i++) { _lookOk[i] = false; _kind[i] = KindNone; _camAt[i] = -1; _limited[i] = false; _dt[i] = 0f; }
        }

        /// <summary>Call first thing in the frame, after Unity has pumped input. Axes = Input.GetAxisRaw("Mouse X"/"Mouse Y").</summary>
        public void BeginFrame(float axisX, float axisY)
        {
            if (!Running) return;
            _frame++;
            int i = Ix(_frame), prev = Ix(_frame - 1);
            _mark[i] = LiNative.LiNowQpc();
            if (_qpcFreq > 0 && _mark[prev] != 0 && _mark[i] > _mark[prev]) TrackFrameTime((_mark[i] - _mark[prev]) * 1000.0 / _qpcFreq);
            long cx, cy, q; ulong n;
            _haveSource = LiNative.LiTotals(out cx, out cy, out q, out n) == 1;
            _natX[i] = cx; _natY[i] = cy;
            _cntX = cx - _natX[prev]; _cntY = cy - _natY[prev];
            _axisX = axisX; _axisY = axisY;
            _axX[i] = axisX; _axY[i] = axisY;
            _lookOk[i] = false; _kind[i] = KindNone; HeadMode = false;

            // Running count of what Unity has consumed, in source counts (needs the axis scale to be known).
            if (LiveUXKnown && LiveUYKnown)
            {
                double nx = axisX / LiveUX, ny = axisY / LiveUY;
                long rx = (long)Math.Round(nx), ry = (long)Math.Round(ny);
                if (Math.Abs(nx - rx) > 0.15 || Math.Abs(ny - ry) > 0.15) _acctValid = false;   // axis is not a whole number of counts: do not trust accounting
                _uCumX += rx; _uCumY += ry;
            }
            else _acctValid = false;
            _uX[i] = _uCumX; _uY[i] = _uCumY;
            PendingX = cx - (_uCumX + _offX); PendingY = cy - (_uCumY + _offY);
            // What the game has not consumed at the mark can only be counts that arrived between Unity's pump and the mark,
            // so it is bounded by what arrived since the previous mark. Anything else means the two totals no longer line up
            // (source stalled or died, focus loss, missed frame): use the time-stamp mode until the next idle checkpoint.
            if (_acctValid && (!_haveSource || Math.Abs(PendingX) > Math.Abs(_cntX) + AccountingSlack || Math.Abs(PendingY) > Math.Abs(_cntY) + AccountingSlack)) _acctValid = false;
        }

        /// <summary>Call after the game has applied this frame's input (LateUpdate). inputActive = the app has focus and the cursor is locked/hidden.</summary>
        public void ObserveGame(GameLook g, bool inputActive)
        {
            if (!Running) return;
            _g = g; _inputActive = inputActive;
            int i = Ix(_frame), prev = Ix(_frame - 1);
            if (_svActive) RetireSaved();
            _yaw[i] = g.yaw; _pitch[i] = g.pitch;
            bool usable = g.valid && inputActive && _haveSource;
            _lookOk[i] = usable;

            // Which model this frame. While the head is off centre for any other reason (key held before the game hands the
            // head to the mouse, or the return to centre after release) the camera moves without the mouse: neither.
            float hv = float.NaN;
            if (g.headValid)
            {
                _hYaw[i] = g.headYaw; _hPitch[i] = g.headPitch;
                hv = HeadVertical(g.headYaw, g.headPitch, g.headYawMax);
            }
            else { _hYaw[i] = 0f; _hPitch[i] = 0f; }
            _hV[i] = hv;
            bool headOff = g.headValid && (g.mouseLook || g.resettingLook || g.headYaw != 0f || g.headPitch != 0f);
            if (!usable) _kind[i] = KindNone;
            else if (g.headValid && g.mouseLook && !g.resettingLook && !float.IsNaN(hv)) _kind[i] = KindHead;
            else if (FreeLook && g.headValid && g.mouseLook && !g.resettingLook) _kind[i] = KindHeadEnd;
            else if (g.freeLook || headOff) _kind[i] = KindNone;
            else _kind[i] = KindBody;
            HeadMode = FreeLook && _kind[i] == KindHead;
            ObserveHead(g, i, prev);

            // ---- Unity axis units per count, from whole bursts between two idle moments ----
            bool idle = _axisX == 0f && _axisY == 0f && _cntX == 0 && _cntY == 0;
            _aCumX += _axisX; _aCumY += _axisY;
            _dt[i] = g.deltaTime;
            if (inputActive && _haveSource) { FeedFine(_kFX, ref _fOkX, _kUX, _axisX); FeedFine(_kFY, ref _fOkY, _kUY, _axisY); }
            // Hitch: the wall-clock time between the two marks (Time.deltaTime is capped by Unity's Maximum Allowed Timestep, a
            // project setting not checked here, so a 1.5 s freeze can show as 0.1 s or less), or Unity's frame time.
            double wall = _qpcFreq > 0 && _mark[prev] != 0 ? (_mark[i] - _mark[prev]) / (double)_qpcFreq : 0.0;
            _hitch = wall > HitchSeconds || g.deltaTime > HitchSeconds;
            if (_hitch) HitchFrames++;
            if (_svActive && SavedUnitInUse) CheckSavedUnit(i);
            if (!inputActive || !_haveSource || _hitch) _burstClean = false;   // a hitch can lose input on one side
            _idleRun = idle ? _idleRun + 1 : 0;
            if (_idleRun == 2)
            {
                // Two idle frames: every count up to this mark has been through Unity, so the two totals line up exactly.
                if (_haveCp && _burstClean)
                {
                    long dcx = _natX[i] - _nCpX, dcy = _natY[i] - _nCpY;
                    // The ratio is exact for any burst size (both sides are whole counts) as long as Unity and the source saw the
                    // same counts. They do not always (the game log's burst ratios ranged 0.02491 .. 0.02500 for 0.025), which
                    // is why the exact per-frame quantum (_kF) is the live scale once it agrees.
                    double bx = Math.Abs(dcx) >= 8 ? (_aCumX - _aCpX) / dcx : double.NaN, by = Math.Abs(dcy) >= 8 ? (_aCumY - _aCpY) / dcy : double.NaN;
                    // A saved scale must match the burst ratio (the estimator's own tolerance), judged on bursts of 200 counts or
                    // more only: there one or two lost counts stay under 1 %; a wrong scale is just as wrong in a big burst, and
                    // the whole-count test in CheckSavedUnit catches small errors on every frame.
                    if (_svActive && _svUX && !LiveUXKnown && Math.Abs(dcx) >= 200 && !Near(bx, _svUnitX, LiCalibrationStore.TolUnit)) SavedUnitFail("a mouse burst (x) does not match the saved axis units per count");
                    if (_svActive && _svUY && !LiveUYKnown && Math.Abs(dcy) >= 200 && !Near(by, _svUnitY, LiCalibrationStore.TolUnit)) SavedUnitFail("a mouse burst (y) does not match the saved axis units per count");
                    if (!double.IsNaN(bx)) _kUX.Add(bx);
                    if (!double.IsNaN(by)) _kUY.Add(by);
                }
                if (_svActive && inputActive && _haveSource)
                {   // exact alignment here: new reference for CheckSavedUnit, no slack
                    _svRefAX = _aCumX; _svRefAY = _aCumY; _svRefNX = _natX[i]; _svRefNY = _natY[i]; _svRefSX = _svRefSY = 0; _svRefOk = true;
                }
                _haveCp = true; _burstClean = inputActive && _haveSource;
                _nCpX = _natX[i]; _nCpY = _natY[i]; _aCpX = _aCumX; _aCpY = _aCumY;
                _offX = _natX[i] - _uCumX; _offY = _natY[i] - _uCumY;
                _acctValid = LiveUXKnown && LiveUYKnown && inputActive;
            }

            // ---- degrees per axis unit, and the per-frame "does the game follow the mouse" test ----
            // Two sets of state values: h0 = read now, h1 = read last frame (see _p*). The limit of this frame uses this frame's
            // deltaTime under both (FrameSweep scales by the deltaTime of the frame that turns).
            double m0 = (double)g.rotMult * g.stateSens, a0 = Allowance(g.speedClamp, g.capMode, g.capRefFps, g.deltaTime);
            bool h1 = _pv && _pm > 1e-5;
            double m1 = _pm, a1 = h1 ? Allowance(_pC, _pMode, _pR, g.deltaTime) : double.NaN;
            bool unknownCap = g.capMode < 0 || (h1 && _pMode < 0);
            _chgM1 = h1 ? m1 : double.NaN; _chgC1 = _pC; _chgMode1 = _pMode; _chgR1 = _pR;   // kept for FillParams (values changed)
            // The table is used as a floor: the current state's live values must not lie below its low end (else something lowers
            // them on entry: not used again for this player; a new table, i.e. the next raid, is checked afresh). Values above it
            // are fine (Universal Sensitivity sets StateSensitivity 1 and the jump / landing limit 99 at every turn).
            if (_tableBad && g.tableRead && g.tableId != _tableBadId) _tableBad = false;
            if (g.valid && g.tableRead && !_tableBad && !float.IsNaN(g.curClampLo) && !float.IsNaN(g.curSensLo))
            {
                const float tol = 1e-4f;
                bool inC = g.speedClamp >= g.curClampLo * (1f - tol) - 1e-6f;
                bool inS = g.stateSens >= g.curSensLo * (1f - tol) - 1e-6f;
                if (!(inC && inS))
                {
                    _tableBad = true; _tableBadId = g.tableId; TableMismatches++;
                    TableMismatch = string.Format(System.Globalization.CultureInfo.InvariantCulture, "frame {0} {1}: limit {2:G5} sens {3:G5}, table {4:G5}..{5:G5} / {6:G5}..{7:G5}",
                        _frame, g.stateName, g.speedClamp, g.stateSens, g.curClampLo, g.curClampHi, g.curSensLo, g.curSensHi);
                }
            }
            _pv = g.valid; _pm = m0; _pC = g.speedClamp; _pMode = g.capMode; _pR = g.capRefFps;
            _limited[i] = false; _valAmbiguous = false;
            if (!usable || !_lookOk[prev] || _kind[i] != KindBody || _kind[prev] != KindBody || g.axesIgnored || g.freeLook || !g.yawFree) { _consistent = 0; _trust = 0; return; }
            if (!(m0 > 1e-5)) { _consistent = 0; _trust = 0; return; }
            double m = m0;
            double dYaw = DeltaAngle(_yaw[prev], _yaw[i]), dPitch = _pitch[i] - _pitch[prev];
            double mag = Math.Sqrt(dYaw * dYaw + dPitch * dPitch);
            bool pitchAtLimit = g.pitch <= g.pitchMin + 0.5f || g.pitch >= g.pitchMax - 0.5f;
            bool changed = h1 && !(Near(m1, m0, 1e-6) && SameAllowance(a0, a1));

            bool ok = true, ok0 = true, ok1 = false, lim0 = false, lim1 = false, near0 = false, near1 = false, seen0 = false, seen1 = false;
            double px = 0, py = 0;
            if (AxisKnown)   // = _kAxisX.Stable && _kAxisY.Stable when no saved values are in use
            {
                ok0 = Follows(m0, a0, dYaw, dPitch, mag, pitchAtLimit, out px, out py, out lim0, out near0, out seen0);
                if (h1) { double qx, qy; ok1 = Follows(m1, a1, dYaw, dPitch, mag, pitchAtLimit, out qx, out qy, out lim1, out near1, out seen1); if (!ok0 && ok1) { px = qx; py = qy; } }
                ok = ok0 || ok1;
                if (ok && !ok0) PrevValueFrames++;
                if (ok && (ok0 ? lim0 : lim1)) LimitedFrames++;
                if (!ok) LastMiss = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "frame {0} {1}: turn ({2:F3}, {3:F3}) deg, axis ({4:G4}, {5:G4}); now m {6:G5} limit {7:G4} (mode {8}, dt {9:F4}){10}; before m {11:G5} limit {12:G4}",
                    _frame, g.stateName, dYaw, dPitch, _axisX, _axisY, m0, a0, g.capMode, g.deltaTime, seen0 ? " limit seen in the data" : "", m1, a1);
            }
            // Which values the next frame turns with is unknown when they changed and this frame does not say which held
            // (vanilla: the new ones; Universal Sensitivity: StateSensitivity goes back to 1 at the next turn): no warp then.
            // Only for a change beyond the test's own tolerance (3 %): an adjustable optic's zoom changes the multiplier a
            // little on every frame (FirearmController.SmoothSensitivityChanged -> UpdateSensitivity), and the current read is
            // what the next turn uses there.
            bool bigChange = h1 && (Math.Abs(m1 - m0) > 0.03 * m0 || !(SameAllowance(a0, a1) || (!double.IsNaN(a0) && !double.IsNaN(a1) && Math.Abs(a1 - a0) <= 0.03 * Math.Max(a0, 1e-6))));
            _valAmbiguous = bigChange && !(ok0 && !ok1 && AxisKnown);
            // This frame's turn was (or may have been) cut by the limit: not a sample of degrees per axis unit, and (lag 1) the
            // counts it consumed did not all turn the camera.
            double aMin = h1 ? Math.Min(a0, a1) : a0;
            _limited[i] = unknownCap || seen0 || seen1 || (AxisKnown ? ((ok0 || !ok1) ? near0 : near1) : false) || !(mag <= 0.9 * aMin);
            _consistent = ok ? _consistent + 1 : 0;
            {
                // Graded trust: +1 per good frame up to 2 x need, a miss takes need/2 off (12 -> cap 24, miss 6).
                int need = NeedFrames;
                _trust = Math.Min(_trust, 2 * need);   // NeedFrames follows the fps: a score kept from a higher need must not forgive more
                if (ok) _trust = Math.Min(2 * need, _trust + 1);
                else
                {
                    bool wasOn = _trust >= need;
                    _trust = Math.Max(0, _trust - Math.Max(1, need / 2));
                    // Hard resets, as before: a miss against saved values blocks warps at once; a miss on which the game did not
                    // turn at all is the game ignoring the mouse (free look starting, a dialog, a scripted camera), not an odd
                    // frame, and the next frame will very likely not turn either.
                    if (_svActive || _valAmbiguous) _trust = 0;   // ambiguous state values: which applied is not known
                    if (!(Math.Abs(dYaw) > 0.01 || (!pitchAtLimit && Math.Abs(dPitch) > 0.01))) _trust = 0;
                    if (wasOn && _trust >= need && ForgiveOneOddFrame) ForgivenMisses++;
                }
            }
            if (_svActive && SavedAxisInUse)
            {
                // Saved degrees per axis unit, judged by the test above (same tolerance). A miss blocks warps at once (_consistent
                // = 0); it counts towards dropping the saved values only if the game did turn (a turn of zero against a moving
                // mouse is the game ignoring it, as below, not a sensitivity). Only a moving frame confirms.
                bool turned = Math.Abs(dYaw) > 0.01 || (!pitchAtLimit && Math.Abs(dPitch) > 0.01);
                bool moving = Math.Abs(px) + Math.Abs(py) >= 0.05;
                if (!ok)
                {
                    SavedFailures++;
                    if (turned && ++_svBadRun >= SavedMismatchFrames) DropSaved("the game's turn does not match the saved degrees per axis unit");
                }
                else if (moving) { _svBadRun = 0; _svOkFrames++; }
            }
            if (!_limited[i] && !changed)
            {
                // A ratio of zero means "the game did not turn although the mouse moved" (free look, dialog, scripted
                // camera): that is never a sensitivity, so it is not learned; the frame already counted as inconsistent.
                // Not learned either: a turn the limit cut or may have cut (it would read as a lower sensitivity), and a frame
                // whose state values changed (which m applied is not known).
                double rx = Math.Abs(_axisX) > 1e-6f ? dYaw / (_axisX * m) : 0, ry = Math.Abs(_axisY) > 1e-6f && !pitchAtLimit ? dPitch / (_axisY * m) : 0;
                if (Math.Abs(rx) > 1e-6) _kAxisX.Add(rx);
                if (Math.Abs(ry) > 1e-6) _kAxisY.Add(ry);
            }
        }

        // ---- the game's turn limit ----
        /// <summary>Degrees the game lets this frame turn (vector length): see GameLook.capMode. NaN = not known. Same float
        /// arithmetic as FrameSweep (remaining = (float)ReferenceFps x deltaTime; clamp = RotationSpeedClamp x remaining).</summary>
        static double Allowance(float clamp, int mode, float refFps, float dt)
        {
            if (!(clamp > 0f)) return 0.0;   // ClampRotation: RotationSpeedClamp <= 0 = no turn (FrameSweep: x remaining 0 = same)
            if (mode == 0) return clamp;
            if (mode == 1 && dt > 0f && refFps > 0f) { float remaining = refFps * dt; return (double)(clamp * remaining); }
            return double.NaN;
        }
        static bool SameAllowance(double a, double b) { return (double.IsNaN(a) && double.IsNaN(b)) || (!double.IsNaN(a) && !double.IsNaN(b) && Math.Abs(a - b) <= 1e-6 * Math.Max(1.0, Math.Abs(a))); }

        /// <summary>The rotation test for one set of values: the game turns axis x degrees per axis unit x m, cut to length a.
        /// limited: the cut applied; near: the uncut turn is within 10 % of the limit or over it (not a clean sensitivity sample);
        /// seen: the limit is unknown (a NaN) and the data show one (shorter turn, same direction): refused, as before this model.</summary>
        bool Follows(double m, double a, double dYaw, double dPitch, double mag, bool pitchAtLimit, out double px, out double py, out bool limited, out bool near, out bool seen)
        {
            px = _axisX * AxX * m; py = _axisY * AxY * m;
            double pm = Math.Sqrt(px * px + py * py);
            limited = near = seen = false;
            if (double.IsNaN(a))
            {
                near = true;
                bool okU = Matches(dYaw, dPitch, px, py, pitchAtLimit);
                if (!okU && pm > 0 && mag > 0 && mag < pm && (dYaw * px + dPitch * py) >= 0.99 * mag * pm) seen = true;
                return okU;
            }
            near = pm > 0.9 * a;
            if (pm > a) { limited = true; if (a > 0 && pm > 0) { px *= a / pm; py *= a / pm; } else { px = py = 0; } }
            return Matches(dYaw, dPitch, px, py, pitchAtLimit);
        }
        // Exact axis scale from one frame: n = round(axis / reference) whole counts, n <= 8 so a reference up to ~1 % off (the
        // burst ratio's tolerance) still gives the right n; axis / n is then the scale to float precision. The reference is the
        // burst ratio until the exact value is confirmed against it (agrees within TolUnit), then the exact value itself.
        static void FeedFine(Estimator fine, ref bool ok, Estimator coarse, float axis)
        {
            if (axis == 0f) return;
            double r = ok && fine.Stable ? fine.Value : coarse.Stable ? coarse.Value : 0.0;
            if (r == 0.0) return;
            double q = axis / r; double n = Math.Round(q);
            if (n < 1 || n > 8 || Math.Abs(q - n) > 0.1) return;
            fine.Add(axis / n);
            if (!ok && fine.Stable && coarse.Stable && Near(fine.Value, coarse.Value, LiCalibrationStore.TolUnit)) ok = true;
        }

        static bool Matches(double dYaw, double dPitch, double px, double py, bool pitchAtLimit)
        {
            bool ok = Math.Abs(dYaw - px) <= 0.01 + 0.03 * Math.Abs(px);
            if (ok && !pitchAtLimit) ok = Math.Abs(dPitch - py) <= 0.01 + 0.03 * Math.Abs(py);
            return ok;
        }

        /// <summary>Lowest limit the game can apply to the NEXT frame's turn, which the pending counts land in. Vanilla: the limit
        /// itself. FrameSweep: limit x ReferenceFps x that frame's deltaTime, not known yet: NextFrameTimeShare x the shortest
        /// frame time of the last 8 frames is used (conservative, not a bound). FrameSweep unreadable: its Reference FPS is at
        /// least 30 (its setting's range), so limit x 30 x that frame time. NaN = no frame times.</summary>
        double NextAllowance(GameLook g) { return NextAllowanceFor(g.speedClamp, g.capMode, g.capRefFps); }
        double NextAllowanceFor(float clamp, int mode, float refFps)
        {
            if (!(clamp > 0f)) return 0.0;
            if (mode == 0) return clamp;
            float dtMin = float.MaxValue;
            for (int k = 0; k < 8; k++) { float d = _dt[Ix(_frame - k)]; if (d > 0f && d < dtMin) dtMin = d; }
            if (dtMin == float.MaxValue) return double.NaN;
            double dtNext = Math.Max(0.0, Math.Min(1.0, NextFrameTimeShare)) * dtMin;
            double fps = mode == 1 ? refFps : 30.0;
            return clamp * fps * dtNext;
        }
        /// <summary>Next-frame limit of a coming state's lowest RotationSpeedClamp: the vanilla limit, and the lower FrameSweep one
        /// too whenever FrameSweep is in play (whether it applies there depends on its settings and on aiming). NaN = unknown.</summary>
        double ComingAllowance(float clamp, GameLook g)
        {
            if (float.IsNaN(clamp)) return double.NaN;
            double a = NextAllowanceFor(clamp, 0, 0f);
            if (g.fsState != 0) a = Math.Min(a, NextAllowanceFor(clamp, g.fsState == 1 ? 1 : -1, g.fsRefFps));   // NaN propagates
            return a;
        }
        /// <summary>Lowest multiplier and next-frame limit over the states a pending sprint / jump can bring (KeepThroughStateChanges).
        /// false = not known (no table, or the table disagreed with the game): pause as before.</summary>
        bool ComingValues(GameLook g, out double m, out double allowance)
        {
            m = allowance = double.NaN;
            if (!g.tableRead || _tableBad || g.stateFlagsUnknown || !g.stateFlagsRead) return false;
            float sens = g.sprintSensMin, clamp = g.sprintClampMin;   // a jump can land straight into sprint (log: Jump -> Sprint)
            // A sprint is commanded from Run (MovePlayerState.EnableSprint; the log: every run-up starts in Run): there the next
            // state is Sprint or Run. From any other (or an unknown) state the wide jump group is taken too.
            bool fromRunIdle = g.stateId == StRunId || g.stateId == StIdleId;
            if (g.jumpSet || g.jumpState || !fromRunIdle)
            {
                // Jumping in a standing state (where a jump starts, is, or lands) with the prone flag read off: the prone family
                // cannot come next (GameLook.jumpClampMin), so the jump group without it. Prone flag on or unread, any other
                // state, or a sprint pending outside Run / Idle: the wide group, as before.
                bool standing = g.stateId == StIdleId || g.stateId == StRunId || g.stateId == StSprintId || g.stateId == StJumpId ||
                                g.stateId == StTransitionId || g.stateId == StJumpLandingId;
                bool narrow = (g.jumpSet || g.jumpState) && g.pronePose == 0 && standing && !float.IsNaN(g.jumpSensMin) && !float.IsNaN(g.jumpClampMin);
                float aSens = narrow ? g.jumpSensMin : g.airSensMin, aClamp = narrow ? g.jumpClampMin : g.airClampMin;
                sens = MinOf(MinOf(sens, aSens), g.groundSensMin);
                clamp = MinOf(MinOf(clamp, aClamp), g.groundClampMin);
                if (float.IsNaN(aSens) || float.IsNaN(aClamp)) return false;   // no jump states in the table
            }
            if (float.IsNaN(g.sprintSensMin) || float.IsNaN(g.sprintClampMin) || float.IsNaN(sens) || float.IsNaN(clamp) || !(sens >= 0f)) return false;
            m = (double)g.rotMult * sens;
            allowance = ComingAllowance(clamp, g);
            return !double.IsNaN(allowance);
        }
        static float MinOf(float a, float b) { return float.IsNaN(a) ? b : float.IsNaN(b) ? a : Math.Min(a, b); }
        const int StIdleId = 1, StRunId = 4;   // EPlayerState Idle / Run (as EftLook's)
        const int StSprintId = 5, StJumpId = 6, StTransitionId = 8, StJumpLandingId = 23;

        // ---- free look ----
        // Player.Look shows vertical x2 = v * (1 - (h / hMax)^2) for v > 0, else v (v = _vertical, h = _horizontal).
        // Gives v back from what HeadRotation shows; NaN where that cannot be done reliably (h at its limit).
        // x2 < 0 can only come from v = x2 < 0. x2 == 0 is v == 0 only while k > 0: at the yaw limit (k == 0, a common pose,
        // Player.Look clamps to exactly the limit) any v > 0 also shows 0, so there it is unknown, not 0.
        internal static float HeadVertical(float h, float x2, float hMax)
        {
            if (x2 < 0f) return x2;
            if (!(hMax > 0f)) return float.NaN;
            float k = 1f - (h / hMax) * (h / hMax);
            return k > 0.05f ? x2 / k : float.NaN;
        }

        // Degrees of _horizontal / _vertical per axis unit, and "does the head follow the mouse" (same test as the body).
        //
        // The game's gate (EFT 0.16.9.5, Assembly-CSharp): Player.Look gets axes[LookX] / axes[LookY] from MoveInputTranslator.
        // Those two are InputAxisCombination(LookX / LookY, EGameKey.Nidnod), i.e. "mouse axis while the free-look key is held",
        // and run a small state machine per axis: KeysPressedState drops back to IdlingState on any frame the axis is 0, and
        // IdlingState, on the next frame the axis moves, only switches back to KeysPressed and returns 0 for that frame. (The
        // Turn axes are blocked on that frame as well: LookX updates first, input count 2 > 1, and marks "Mouse X" InUseBy.)
        // So on each axis the head moves by k x axis only if the previous frame's axis on that axis was not 0 either; the first
        // moving frame after an idle one is dropped, by the head and the body alike. A real mouse often leaves one axis at 0
        // for a frame, so without this gate the per-frame test failed all the time (game log: "consistent 0").
        //
        // Head lag. Vanilla Player.Look sets HeadRotation from the values it has just updated (lag 0). Fontaine-FOVFix's
        // FreeLookPatch (a prefix that replaces Player.Look for the local player holding a firearm) updates _horizontal /
        // _vertical the same way but builds HeadRotation, and its lerp, from the values it read BEFORE the update, so the head
        // the camera shows is one frame behind the input (lag 1). Judged against lag 0, the change of HeadRotation over this
        // frame's axis is k x axis(prev) / axis(now): the wild, sign-flipping ratios of the game log (y 59.8, 8.17, x -5.96).
        // Under lag L the change seen now is the input of frame now-L, gated by frame now-L-1.
        void ObserveHead(GameLook g, int i, int prev)
        {
            if (_kind[i] != KindHead || _kind[prev] != KindHead || !_lookOk[prev] || g.axesIgnored || !g.yawFree) { _hCons[0] = _hCons[1] = 0; HeadLag = -1; return; }
            // The Turn axes must be silent while the look key is held: any body turn in free look = not the model.
            if (Math.Abs(DeltaAngle(_yaw[prev], _yaw[i])) > 0.01 || Math.Abs(_pitch[i] - _pitch[prev]) > 0.01) { _hCons[0] = _hCons[1] = 0; HeadLag = -1; return; }
            double dH = _hYaw[i] - _hYaw[prev], dV = _hV[i] - _hV[prev];
            if ((_axX[prev] == 0f && _axisX != 0f) || (_axY[prev] == 0f && _axisY != 0f)) HeadGatedFrames++;
            const float edge = 0.25f;
            bool hLim = NearLimit(_hYaw[i], g.headYawMin, g.headYawMax, edge) || NearLimit(_hYaw[prev], g.headYawMin, g.headYawMax, edge);
            bool vLim = NearLimit(_hV[i], g.headVMin, g.headVMax, edge) || NearLimit(_hV[prev], g.headVMin, g.headVMax, edge)
                        || (g.sprint && (_hV[i] >= -edge || _hV[prev] >= -edge));   // sprint can move the downward limit to 0
            for (int L = 0; L < 2; L++)
            {
                int a = Ix(_frame - L), b = Ix(_frame - L - 1);   // a: the frame whose input shows now; b: the frame before it (gate)
                // Lag 1: frame b (= now-2) must be a head frame too: before the mouse has the head, FOVFix lerps it to centre.
                if (L == 1 && (_kind[b] != KindHead || !_lookOk[b])) { _hCons[1] = 0; continue; }
                float ax = _axX[a], ay = _axY[a];
                bool openX = _axX[b] != 0f, openY = _axY[b] != 0f;   // the game's gate for frame a, per axis
                Estimator kx = _kHX[L], ky = _kHY[L];
                bool ok = true;
                // Gate closed: the head must not move at all on that axis (also checked before the sensitivity is known).
                if (!openX && !hLim) ok = Math.Abs(dH) <= 0.01;
                if (ok && !openY && !vLim) ok = Math.Abs(dV) <= 0.01;
                if (ok && openX && kx.Stable && !hLim) { double px = ax * kx.Value; ok = Math.Abs(dH - px) <= 0.01 + 0.03 * Math.Abs(px); }
                if (ok && openY && ky.Stable && !vLim) { double py = ay * ky.Value; ok = Math.Abs(dV - py) <= 0.01 + 0.03 * Math.Abs(py); }
                _hCons[L] = ok && kx.Stable && ky.Stable ? _hCons[L] + 1 : 0;   // only a calibrated hypothesis can pass
                // As for the body: a ratio of zero (head did not move although the mouse did) is never learned; nor is a frame
                // the game drops (gate closed).
                if (openX && !hLim && Math.Abs(ax) > 1e-6f) { double rx = dH / ax; if (Math.Abs(rx) > 1e-6) kx.Add(rx); }
                if (openY && !vLim && Math.Abs(ay) > 1e-6f) { double ry = dV / ay; if (Math.Abs(ry) > 1e-6) ky.Add(ry); }
            }
            // Under steady mouse speed both hypotheses fit; the true one never resets, so it is ahead. Equal = ambiguous = none.
            int need = ConsistentFramesNeeded;
            if (_hCons[0] >= need && _hCons[0] > _hCons[1]) HeadLag = 0;
            else if (_hCons[1] >= need && _hCons[1] > _hCons[0]) HeadLag = 1;
            else HeadLag = -1;
        }

        // Camera vote (called from FillParams with the camera's world yaw of this frame). Only clean free-look frames: body still,
        // head yaw moved by a clear amount. q = camera yaw change / (alpha x head yaw change) is +1 or -1 if the camera follows
        // the head model (HeadModel is even in h, so a mirrored head yaw changes only the sign). Anything else (animation,
        // lag, smoothing, a mod moving the camera) is "other", and enough "other" keeps CameraSign at 0: no free-look warp.
        void CameraVote(int i, int prev)
        {
            if (_camAt[i] != _frame || _camAt[prev] != _frame - 1) return;
            if (_kind[i] != KindHead || _kind[prev] != KindHead || !_lookOk[i] || !_lookOk[prev]) return;
            if (Math.Abs(DeltaAngle(_yaw[prev], _yaw[i])) > 0.01 || Math.Abs(_pitch[i] - _pitch[prev]) > 0.01) return;
            double dH = _hYaw[i] - _hYaw[prev];
            if (Math.Abs(dH) < 0.3) return;
            double alpha, s, kv, kpos, err;
            if (!HeadModel(_pitch[prev], 0.5f * (_hYaw[i] + _hYaw[prev]), _hV[prev], _g.headYawMax, out alpha, out s, out kv, out kpos, out err)) return;
            double q = DeltaAngle(_camYaw[prev], _camYaw[i]) / (alpha * dH);
            if (Math.Abs(q - 1.0) <= 0.2) _camPlus++; else if (Math.Abs(q + 1.0) <= 0.2) _camMinus++; else _camOther++;
            if (_camPlus + _camMinus + _camOther > 64) { _camPlus *= 0.5; _camMinus *= 0.5; _camOther *= 0.5; }
            if (_camPlus >= 6 && _camPlus >= 4 * _camMinus && _camPlus >= _camOther) CameraSign = 1;
            else if (_camMinus >= 6 && _camMinus >= 4 * _camPlus && _camMinus >= _camOther) CameraSign = -1;
            else CameraSign = 0;
        }

        static bool NearLimit(float v, float min, float max, float edge) { return float.IsNaN(v) || v <= min + edge || v >= max - edge; }

        /// <summary>
        /// How a small head turn shows up in the native model. The head angles are the camera's LOCAL euler angles under
        /// HandsRotation = Euler(bodyPitch, bodyYaw, 0), so head yaw turns about the body-pitched up axis, while the native
        /// warp turns about world up (yaw) and the camera's horizontal right axis (pitch), with no cross terms (yaw from X
        /// counts only, pitch from Y counts only). Works in the body-yaw frame, Unity axes (x right, y up, z forward).
        /// alpha = native yaw per degree of head yaw (least-squares projection on world up); s = native pitch per degree of
        /// shown head pitch; kv = shown head pitch per degree of _vertical; kpos = 1 - (h/hMax)^2;
        /// err = largest share of a head turn (either axis) the native model cannot express (roll, cross terms).
        /// </summary>
        public static bool HeadModel(float bodyPitchDownDeg, float h, float v, float hMax, out double alpha, out double s, out double kv, out double kpos, out double err)
        {
            alpha = s = kv = kpos = 0; err = 1;
            if (!(hMax > 0f) || float.IsNaN(v)) return false;
            const double D = Math.PI / 180.0;
            double sp = Math.Sin(bodyPitchDownDeg * D), cp = Math.Cos(bodyPitchDownDeg * D), sh = Math.Sin(h * D), ch = Math.Cos(h * D);
            kpos = 1.0 - (h / (double)hMax) * (h / (double)hMax);
            kv = v > 0f ? kpos : 1.0;
            double cxh = v > 0f ? -2.0 * v * h / ((double)hMax * hMax) : 0.0;   // d(shown pitch) / d(head yaw), both degrees
            // head yaw axis a = Rx(P) * up; head pitch axis r = Rx(P) * Ry(h) * right
            double ax = 0, ay = cp, az = sp;
            double rx = ch, ry = sh * sp, rz = -sh * cp;
            double wx = ax + cxh * rx, wy = ay + cxh * ry, wz = az + cxh * rz;      // rotation per degree of head yaw
            double wn = Math.Sqrt(wx * wx + wy * wy + wz * wz);
            alpha = wy;
            double ex = wn > 1e-9 ? Math.Sqrt(wx * wx + wz * wz) / wn : 1.0;
            s = Math.Sqrt(rx * rx + rz * rz);                                         // r . (r flattened, normalised)
            double ey = Math.Sqrt(Math.Max(0.0, 1.0 - s * s));
            err = Math.Max(ex, ey);
            return alpha > 0.05 && s > 0.05 && kpos > 0.05;
        }

        /// <summary>
        /// Call in OnRenderImage for the frame being rendered. camYawDeg = camera.transform.eulerAngles.y (NaN if unknown):
        /// used only to find out whether the rendered camera already holds this frame's rotation (lag 0) or last frame's (lag 1).
        /// Returns true and fills p when warping is allowed; otherwise p.enable = 0 and Reason says why.
        /// </summary>
        public bool FillParams(ref LiParams p, float camYawDeg = float.NaN)
        {
            p = default(LiParams);
            if (!Running) { Reason = "not started"; return false; }
            PushInputDelay();
            int i = Ix(_frame);
            if (!float.IsNaN(camYawDeg) && _camAt[i] != _frame)
            {
                _camYaw[i] = camYawDeg; _camAt[i] = _frame;
                CameraVote(i, Ix(_frame - 1));
            }
            if (!float.IsNaN(camYawDeg))
            {
                // Body frames only: in free look or during the head's return the camera turns without the body.
                if (!float.IsNaN(_prevCamYaw) && _lookOk[i] && _lookOk[Ix(_frame - 1)] && _lookOk[Ix(_frame - 2)]
                    && _kind[i] == KindBody && _kind[Ix(_frame - 1)] == KindBody && _kind[Ix(_frame - 2)] == KindBody)
                {
                    double dCam = DeltaAngle(_prevCamYaw, camYawDeg);
                    double d0 = DeltaAngle(_yaw[Ix(_frame - 1)], _yaw[i]), d1 = DeltaAngle(_yaw[Ix(_frame - 2)], _yaw[Ix(_frame - 1)]);
                    if (Math.Abs(d0 - d1) > 0.05)
                    {
                        _lagE0 = _lagE0 * 0.98 + Math.Abs(dCam - d0); _lagE1 = _lagE1 * 0.98 + Math.Abs(dCam - d1); _lagN = _lagN * 0.98 + 1;
                        if (_lagFromFile) SavedLagVote(Math.Abs(dCam - d0), Math.Abs(dCam - d1));
                    }
                }
                _prevCamYaw = camYawDeg;
            }
            // Hysteresis: a lag or mode flip shifts the late delta by a whole step, which shows as jitter.
            // A saved lag is held until there is evidence (_lagN > 15); then the usual vote decides, and a flip away from it
            // drops the saved values (the camera timeline changed since they were saved).
            int wantLag = ForceLag >= 0 ? ForceLag : _lagFromFile && _lagN <= 15 ? _stickyLag : (_lagN > 15 && _lagE1 < 0.5 * _lagE0 ? 1 : 0);
            if (ForceLag >= 0) { _stickyLag = wantLag; _lagVotes = 0; }
            else if (wantLag == _stickyLag) _lagVotes = 0;
            else if (++_lagVotes >= 120) { _stickyLag = wantLag; _lagVotes = 0; if (_lagFromFile) { _lagFromFile = false; DropSaved("the camera lag differs from the saved one"); } }
            Lag = _stickyLag;
            int r = Ix(_frame - Lag);

            GameLook g = _g;
            LastFillWasHead = false;
            if (!_haveSource) { Reason = "no mouse source"; return false; }
            if (!_inputActive) { Reason = "cursor visible or no focus"; return false; }
            if (!g.valid) { Reason = "no live first-person player"; return false; }
            if (g.axesIgnored) { Reason = "axes ignored"; return false; }
            if (!g.yawFree) { Reason = "yaw limited (mounted / stationary / prone limit)"; return false; }
            float pitchDeg, pitchMin, pitchMax, maxDelta;
            int throughKind = 0; _refuseDeg = 0f; _holdFill = false;
            long baseX = _frame - Lag, baseY = _frame - Lag;   // frame whose consumed-count total the late counts are taken from
            if (g.headValid && _kind[i] == KindHead)
            {
                if (!FillHead(g, r, out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY)) return false;
            }
            else if (FreeLook && g.headValid && _kind[i] == KindHeadEnd && Lag == 0 && _lookOk[r])
            {
                HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY);
            }
            else if (FreeLook && g.headValid && _kind[i] == KindNone && (g.resettingLook || g.mouseLook || g.headYaw != 0f || g.headPitch != 0f) && Lag == 0 && _lookOk[r])
            {
                // The head is off centre and not ours to re-aim (returning to centre after release, or moved by the game):
                // no late turn, but the warp and the extra frames keep running (14 Dec raid: the readout went idle here).
                HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY);
            }
            else
            {
                if (g.freeLook || (g.headValid && _kind[i] != KindBody))
                {
                    Reason = !g.headValid ? "free look" : g.resettingLook ? "free look: head returning to centre" : g.mouseLook ? "free look" : "free look: head off centre, not driven by the mouse";
                    return false;
                }
                // Without saved values in use these are exactly the live estimators (AxisKnown / UnitKnown / AxX .. UY).
                if (!AxisKnown) { Reason = "calibrating degrees per axis unit"; return false; }
                if (!UnitKnown) { Reason = _svUSuspect && SavedUnitInUse ? "calibrating axis units per count (saved value doubtful)" : "calibrating axis units per count"; return false; }
                if (ForgiveOneOddFrame ? _trust < NeedFrames : _consistent < NeedFrames)
                {
                    // Around a free look (the pull before the head starts to move: the game takes the mouse but turns nothing
                    // yet, longer at low DPI; and the first frames after it ends) the body's turn is being re-checked: no late
                    // turn meanwhile, but the warp and the extra frames keep running. At most 300 frames in a row, so a body
                    // that really stopped following the mouse still shows as idle with this reason.
                    if (FreeLook && g.headValid && AxisKnown && UnitKnown && Lag == 0 && _lookOk[r] && _trustHold < 300)
                    {
                        _trustHold++;
                        HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY);
                        goto filled;
                    }
                    Reason = "game rotation does not follow the mouse (" + (ForgiveOneOddFrame ? "trust " + _trust : _consistent + " frames") + ")";
                    return false;
                }
                if (_svActive && ((SavedAxisInUse && _svOkFrames < SavedConfirmFrames) || (SavedUnitInUse && _svUOkFrames < SavedConfirmFrames)))
                {
                    Reason = "saved calibration: checking it against the game (turn " + _svOkFrames + ", axis scale " + _svUOkFrames + " of " + SavedConfirmFrames + " moving frames)";
                    return false;
                }
                // A saved lag (0 or 1) is not used until the frames confirm it: SavedConfirmFrames agreeing votes, or enough
                // evidence for the usual vote (_lagN > 15) and that vote clearly picks the same lag. Steady movement gives no
                // votes at all (|d0 - d1| <= 0.05): then no warp, rather than one a whole frame off.
                bool lagVoteAgrees = _lagN > 15 && (_stickyLag == 1 ? _lagE1 < 0.5 * _lagE0 : _lagE0 < 0.5 * _lagE1);
                if (_lagFromFile && _svLagAgree < SavedConfirmFrames && !lagVoteAgrees)
                {
                    Reason = "saved calibration: checking the saved camera lag (" + _svLagAgree + " of " + SavedConfirmFrames + " frames)";
                    return false;
                }
                if (!_lookOk[r] || _kind[r] != KindBody) { Reason = "no history for the rendered frame"; return false; }
                double m = (double)g.rotMult * g.stateSens;
                double capOther = double.PositiveInfinity;   // lowest next-frame limit of the other candidates (KeepThroughStateChanges)
                bool changedThrough = false, pendingThrough = false;
                if (_valAmbiguous)
                {
                    // Which values the next turn uses is not known: this frame's read, last frame's, or (Universal Sensitivity)
                    // StateSensitivity 1. Lowest of each.
                    if (!KeepThroughStateChanges || double.IsNaN(_chgM1)) { Reason = "turn values changed this frame (state entered)"; return false; }
                    m = Math.Min(m, Math.Min(_chgM1, (double)g.rotMult));
                    capOther = NextAllowanceFor(_chgC1, _chgMode1, _chgR1);
                    if (double.IsNaN(capOther)) { Reason = "turn values changed this frame (state entered)"; return false; }
                    changedThrough = true;
                }
                string pending = PendingStateEntry(g);
                if (pending != null)
                {
                    double mc, ac;
                    if (!KeepThroughStateChanges || !ComingValues(g, out mc, out ac)) { PendingStateFrames++; Reason = pending; return false; }
                    m = Math.Min(m, mc); capOther = Math.Min(capOther, ac);
                    pendingThrough = true;
                }
                DegPerCountX = (float)(UX * AxX * m);
                DegPerCountY = (float)(UY * AxY * m);
                pitchDeg = _pitch[r]; pitchMin = g.pitchMin; pitchMax = g.pitchMax;
                if (!BodyLimit(g, i, r, out maxDelta, capOther)) return false;
                throughKind = pendingThrough ? 2 : changedThrough ? 1 : 0;
            }

            filled:
            p.enable = 1;
            bool acct = UseAccounting && _acctValid;
            // Free look while the count accounting is briefly not valid (seen right after the head touches its sideways limit):
            // dropping to the time-stamp mode would keep it there for 240 frames, and with a head one frame late (FOVFix) that
            // mode refuses every frame whose axes start in different frames. Show no late turn for these few frames instead.
            if (LastFillWasHead && !_holdFill && !acct && _stickyMode == 1) HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY);
            if (_holdFill) { }                                       // no counts shown: the mode is left as it is for the frames after
            else if (!acct) { _acctGood = 0; _stickyMode = 0; }      // leave mode 1 at once when it stops validating
            else if (_stickyMode == 0 && ++_acctGood >= 240) _stickyMode = 1;   // enter it only after it has held for a while
            p.mode = _stickyMode;
            // Body: both bases are the rendered frame. Free look with head lag 1: per axis, see FillHead. The time-stamp mode has
            // one start time for both axes, so it cannot follow two different bases: no warp then.
            if (baseX != baseY && p.mode == 0) HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY);   // no late turn for this frame instead of no warp
            p.sinceQpc = _mark[Ix(Math.Min(baseX, baseY))];
            p.baseCumX = _uX[Ix(baseX)] + _offX; p.baseCumY = _uY[Ix(baseY)] + _offY;
            p.degPerCountX = DegPerCountX; p.degPerCountY = DegPerCountY;
            p.pitchDeg = pitchDeg; p.pitchMinDeg = pitchMin; p.pitchMaxDeg = pitchMax;
            p.maxDeltaDeg = maxDelta;
            p.reserved = _refuseDeg;   // 0 unless ClampToTurnLimit: then a turn up to this is cut to maxDeltaDeg natively (BodyLimit)
            double elapsed = _qpcFreq > 0 ? (LiNative.LiNowQpc() - _mark[Ix(_frame)]) * 1000.0 / _qpcFreq : 0.0;
            float ageLim = AgeLimitFor(AgeFrameMs(elapsed));
            _lastAgeLimit = ageLim;
            p.maxAgeMs = ageLim;
            // Genuinely stale input (a hitch inside this frame, after its mouse mark): refused here already, with a reason, and
            // with no presenter extra frames for this frame (the native side would refuse every one of them anyway). Only with
            // AdaptiveAge: off = exactly the old behaviour (native refusal, code -3).
            if (AdaptiveAge && ageLim > 0f && _qpcFreq > 0)
            {
                double ageNow = (LiNative.LiNowQpc() - p.sinceQpc) * 1000.0 / _qpcFreq;
                if (ageNow > ageLim)
                {
                    p = default(LiParams); LastFillWasHead = false; StaleRefusals++;
                    Reason = "input sample too old (hitch)";
                    return false;
                }
            }
            // Input delay with two start frames (free look with head lag 1, mode 1 only): the native side never aims before
            // sinceQpc, and the older mark would put the axis that starts at the newer frame behind its own camera. So the floor is
            // the newer mark (that axis shows its unused counts, the other just gets less delay), and the age limit drops by the
            // gap so the age refusal stays where it was. Delay 0: unchanged.
            if (InputDelayInUse > 0f && baseX != baseY && _qpcFreq > 0)
            {
                long newer = _mark[Ix(Math.Max(baseX, baseY))];
                if (newer > p.sinceQpc)
                {
                    float gapMs = (float)((newer - p.sinceQpc) * 1000.0 / _qpcFreq);
                    p.sinceQpc = newer;
                    if (p.maxAgeMs > 0f) p.maxAgeMs = Math.Max(0.001f, p.maxAgeMs - gapMs);
                }
            }
            if (throughKind == 2) ThroughPendingFrames++; else if (throughKind == 1) ThroughChangedFrames++;
            if (p.reserved > 0f) ClampOfferedFrames++;
            if (!_holdFill) _trustHold = 0;
            Reason = "ok";   // exactly "ok": the plugin compares against it. Free look shows through LastFillWasHead / Status().
            return true;
        }

        /// <summary>
        /// Body: the limit handed to the native side (LiParams.maxDeltaDeg, a vector-length REFUSAL in lateinput.cpp, scaled by
        /// the presenter for its extra frames). The late turn must never show more than the game will turn: the pending counts
        /// land in the next frame's single Rotate, which turns at most the next frame's allowance, and the part above it is
        /// discarded by the game (ClampRotation scales the vector down; nothing carries over). With lag 1 the late turn also holds
        /// the counts the game consumed this frame: they turned the camera by exactly this frame's (known) turn unless the limit
        /// cut it, which the native side cannot express (it multiplies counts): no warp then. Budget = next allowance (+ this
        /// frame's turn with lag 1), divided by PresenterDeltaScale whenever the presenter's scaled limit could pass it. In the
        /// usual states (limit 99 deg) this is MaxDeltaDeg as before.
        /// </summary>
        /// <summary>
        /// Body: a state with a tighter turn limit may take over before the next turn without LateUpdate showing it yet (the
        /// animator's order against the input delivery is not fixed: GameLook.stateFlagsRead). The late turn is then refused, not
        /// limited: the coming limit is not known (sprint's carries the weight-based SprintSensitivity, re-entries drop it; the
        /// jump states' are animator data). Covered: sprint commanded but not entered (IsSprintEnabled outside the sprint states:
        /// also the whole run-up before the animator enters Sprint), and jumping (jump flag set, or in JumpPlayerState: the
        /// landing state can take over in the frame the flag clears). Other entries into tighter-limit states are not guarded.
        /// Does not touch the consistency count. null = nothing pending.
        /// </summary>
        static string PendingStateEntry(GameLook g)
        {
            if (g.stateFlagsUnknown) return "turn limit: sprint / jump flags unreadable this frame";
            if (!g.stateFlagsRead) return null;
            if (g.sprintOn && !g.sprintState) return "turn limit: sprint starting (its limit is not shown yet)";
            if (g.jumpSet || g.jumpState) return "turn limit: jumping (the next state's limit is not shown yet)";
            return null;
        }

        bool BodyLimit(GameLook g, int i, int r, out float maxDelta, double capOther = double.PositiveInfinity)
        {
            maxDelta = 0f; LastBudgetDeg = 0f;
            double aNext = NextAllowance(g);
            if (double.IsNaN(aNext)) { Reason = "turn limit: frame time unknown"; return false; }
            if (!(aNext > 0)) { Reason = "the game does not turn in this state"; return false; }
            if (capOther < aNext) aNext = capOther;   // a coming state's lower limit (KeepThroughStateChanges)
            if (!(aNext > 0)) { Reason = "turn limit: the coming state does not turn"; return false; }
            double budget = aNext;
            if (Lag != 0)
            {
                if (_limited[i]) { Reason = "turn limit cut this frame's turn (camera one frame behind)"; return false; }
                double ty = DeltaAngle(_yaw[r], _yaw[i]), tp = _pitch[i] - _pitch[r];
                budget += Math.Sqrt(ty * ty + tp * tp);
            }
            double s = PresenterDeltaScale >= 1f ? PresenterDeltaScale : 1.0;
            float genDeg = EffectiveMaxDeltaDeg;   // MaxDeltaDeg, grown with the frame time (ScaleMaxDelta)
            double gen = genDeg > 0f ? genDeg : double.PositiveInfinity;
            double md;
            if (gen * s <= budget) md = gen;
            // The presenter's extra frames use max(md, min(md x s, PresenterDeltaCapDeg)). When that cap itself fits the budget,
            // the extra frames stay inside it for any md <= budget, so dividing by s is not needed: md = min(gen, budget).
            // Only reached with a grown general limit (low fps: gen x s above the budget, e.g. 45 x 3 > 99); at high fps
            // (gen 15, budget 99) and in tight states (budget below the cap) this is the line above, as before.
            else if (!double.IsInfinity(gen) && PresenterDeltaCapDeg > 0f && PresenterDeltaCapDeg <= budget * 0.999) md = Math.Min(gen, budget * 0.999);
            else md = Math.Min(gen, budget * 0.999 / s);
            if (!(md >= 0.02)) { Reason = "turn limit leaves no room for a late turn"; return false; }   // and never <= 0 (0 = no limit natively)
            LastBudgetDeg = (float)budget;
            maxDelta = (float)md;
            // Large flick: where the game's turn limit holds md below the general limit, a late turn longer than md but within the
            // general limit is a real turn the game will cut, and is shown cut to md natively (LiParams.reserved). Longer than the
            // general limit stays refused as before (a count slip or a hitch: cutting it would show a turn that never happens).
            // No general limit (MaxDeltaDeg 0): FlickCeilingDeg plays its part. md stays the most the native side shows (game
            // frame) and what the presenter scales, as before, so the cut warp never passes the game's next turn.
            // Lag 0 only: with lag 1 the late turn also holds this frame's (already made) turn, and the cut of the sum need not lie
            // along the game's own two turns.
            double ceil = double.IsInfinity(gen) ? FlickCeilingDeg : gen;
            if (ClampToTurnLimit && Lag == 0 && ceil > md * 1.001) _refuseDeg = (float)ceil;
            // Slide cap: only ever lowers md (so every limit above still holds). What was shown or refused above the cap is
            // now shown cut to it; the ceiling also covers the presenter's own scaled limit, which would otherwise refuse.
            if (SlideCapDeg > 0f && md > SlideCapDeg)
            {
                double keep = Math.Max(Math.Max(_refuseDeg, md), Math.Max(PresenterDeltaCapDeg, SlideCapDeg * s));
                maxDelta = SlideCapDeg; _refuseDeg = (float)(keep * 1.001);
            }
            return true;
        }

        /// <summary>
        /// Free look. Native constraints (lateinput.h, not changed here): yaw = X counts x degPerCountX about world up, pitch =
        /// Y counts x degPerCountY about the horizontal right axis, a pitch clamp, a vector-length REFUSAL (maxDeltaDeg), and
        /// no yaw clamp. So: the head-yaw limit is enforced by maxDeltaDeg = room to the NEARER yaw limit (conservative: no
        /// warp at all for a late turn longer than that); the vertical limit by the pitch clamp.
        /// The presenter's extra frames multiply maxDeltaDeg (native presenter.cpp, tuning key 9, default 3), so the room is
        /// divided by PresenterDeltaScale first. That holds the limit only while key 9 stays at or below PresenterDeltaScale:
        /// a real fix is a yaw clamp in lateinput.cpp that the presenter does not scale (not in this file's reach).
        /// </summary>
        /// <summary>
        /// Free look where no late turn can be shown safely (head at its sideways limit, or a pose the model does not cover):
        /// the warp stays on with a late turn of zero (both scales 0), so the movement warp and the extra frames carry on
        /// instead of dropping to the game's own frame rate. The head is shown where the game drew it. 13 Dec raid: the warp
        /// stopped at the end of the free look.
        /// </summary>
        void HoldHead(out float pitchDeg, out float pitchMin, out float pitchMax, out float maxDelta, ref long baseX, ref long baseY)
        {
            DegPerCountX = 0f; DegPerCountY = 0f;
            baseX = baseY = _frame;
            pitchDeg = 0f; pitchMin = -90f; pitchMax = 90f;      // scale 0: no pitch is ever added, the range only has to hold 0
            float gen = EffectiveMaxDeltaDeg;
            maxDelta = gen > 0f ? gen : 15f;
            HeadHoldFrames++; _holdFill = true;
            LastFillWasHead = true;
        }
        /// <summary>Free-look frames warped with a late turn of zero (HoldHead).</summary>
        public long HeadHoldFrames;
        int _trustHold;   // frames in a row held because the body's turn is being re-checked
        bool _holdFill;   // this fill is a HoldHead one: it shows no counts, so it must not touch the accounting mode

        bool FillHead(GameLook g, int r, out float pitchDeg, out float pitchMin, out float pitchMax, out float maxDelta, ref long baseX, ref long baseY)
        {
            pitchDeg = pitchMin = pitchMax = maxDelta = 0f;
            if (!FreeLook) { Reason = "free look (LateInput.FreeLook is off)"; return false; }
            if (!(_kHeadX.Stable && _kHeadY.Stable)) { HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY); return true; }
            if (!(LiveUXKnown && LiveUYKnown)) { Reason = "calibrating axis units per count"; return false; }
            if (HeadLag < 0 || _hConsistent < ConsistentFramesNeeded) { HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY); return true; }
            if (!_lookOk[r] || _kind[r] != KindHead) { Reason = "free look: no head history for the rendered frame"; return false; }
            // Body/camera lag (the camera vs MovementContext): the bases below assume the camera is rendered from this frame's
            // update. With lag 1 there the timeline is not modelled: refuse. (The head's own lag is HeadLag, handled below.)
            if (Lag != 0) { Reason = "free look: rendered frame lags the input (lag 1)"; return false; }
            int prevR = Ix(_frame - 1);
            if (HeadLag == 1 && (!_lookOk[prevR] || _kind[prevR] != KindHead)) { Reason = "free look: no head history for the rendered frame"; return false; }
            // The camera must follow the head model, in either direction (CameraVote); the yaw term below takes the sign.
            if (CameraSign == 0) { Reason = "free look: checking the camera follows the head"; return false; }
            float h = _hYaw[r], x2 = _hPitch[r], v = _hV[r];
            double alpha, s, kv, kpos, err;
            if (!HeadModel(_pitch[r], h, v, g.headYawMax, out alpha, out s, out kv, out kpos, out err)) { HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY); return true; }
            if (err > FreeLookMaxError)
            {
                Reason = string.Format(System.Globalization.CultureInfo.InvariantCulture, "free look: warp model error {0:F2} above {1:F2} (body pitch / head angle too large)", err, FreeLookMaxError);
                return false;
            }
            // Yaw: refuse anything that could pass the nearer head-yaw limit (alpha converts head degrees to native yaw degrees).
            double room = Math.Min(h - g.headYawMin, g.headYawMax - h) * alpha;
            if (!(room >= 0.05)) { HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY); return true; }
            // Vertical: the game clamps _vertical to [headVMin, headVMax]; shown = v * kpos above 0. Sprint may drop the
            // downward limit to 0 (Player.Look, camera pitched 50..90 down): never warp further down than now while sprinting.
            double vMax = g.headVMax;
            if (g.sprint) vMax = Math.Min(vMax, Math.Max(0.0, v));
            double pd = x2 * s, pMin = Math.Min(g.headVMin * s, pd), pMax = Math.Max(vMax * kpos * s, pd);   // the range must hold the current value
            if (!(pMin < pMax)) { Reason = "free look: no vertical room"; return false; }
            // The game's gate (see ObserveHead): counts that arrive after frame r land in the next frame's axis, and the game
            // drops that frame's movement on an axis that was 0 in frame r. The right late turn on such an axis is none.
            // Head lag 1 (FOVFix): the camera shows the head before frame r's input, so the counts consumed in frame r belong in
            // the late turn too, unless the game dropped them (axis 0 in frame r-1): then start after them (base = frame r).
            // On an axis that is 0 in frame r nothing was consumed and the late counts are dropped: no turn either way.
            bool openX = _axX[r] != 0f, openY = _axY[r] != 0f;
            // HeadModel and the yaw room are even in h, so only the yaw direction depends on CameraSign.
            DegPerCountX = openX ? (float)(LiveUX * _kHeadX.Value * alpha * CameraSign) : 0f;
            DegPerCountY = openY ? (float)(LiveUY * _kHeadY.Value * kv * s) : 0f;
            long fr = _frame;
            baseX = baseY = fr;
            if (HeadLag == 1)
            {
                if (openX && _axX[prevR] != 0f) baseX = fr - 1;
                if (openY && _axY[prevR] != 0f) baseY = fr - 1;
                // An axis with no turn can take the other's base (so the time-stamp mode is not refused for nothing).
                if (!openX) baseX = baseY; else if (!openY) baseY = baseX;
            }
            pitchDeg = (float)pd; pitchMin = (float)pMin; pitchMax = (float)pMax;
            // Presenter extra frames allow maxDeltaDeg x its scale: divide first (a hair under, against float rounding there).
            double scale = PresenterDeltaScale >= 1f ? PresenterDeltaScale : 1.0;
            double lim = room * 0.999 / scale;
            if (!(lim >= 0.02)) { HoldHead(out pitchDeg, out pitchMin, out pitchMax, out maxDelta, ref baseX, ref baseY); return true; }   // and never <= 0 (0 = no limit natively)
            maxDelta = (float)(MaxDeltaDeg > 0f ? Math.Min(MaxDeltaDeg, lim) : lim);   // the room limit stays even if the general one is off
            LastFillWasHead = true;
            return true;
        }

        public string Status()
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "late input: {0} | deg/count x {1:F5} y {2:F5} | deg/axis x {3:F4}{4} y {5:F4}{6} | axis/count x {7:F5}{8} y {9:F5}{10} | mode {11} pending ({12},{13}) | lag {14} | consistent {15}",
                Reason, DegPerCountX, DegPerCountY, _kAxisX.Value, _kAxisX.Stable ? "" : "?", _kAxisY.Value, _kAxisY.Stable ? "" : "?",
                LiveUX, LiveUXKnown ? "" : "?", LiveUY, LiveUYKnown ? (AxisPerCountExact ? " exact" : "") : "?", UseAccounting && _acctValid ? 1 : 0, PendingX, PendingY, Lag, _consistent)
                + string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    " | frame time {0:F1} ms (avg {1:F1}), age limit {2:F0} ms{3}, general turn limit {4:F1} deg, consistency needs {5} frames, stale refusals {6}",
                    _frameMsHeld, _frameMsAvg, AgeLimitMs, AdaptiveAge ? "" : " (fixed)", EffectiveMaxDeltaDeg, NeedFrames, StaleRefusals)
                + string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    " | forgive one odd frame {0}: trust {1}, misses forgiven {2} | input delay {3:F1} ms{4}",
                    ForgiveOneOddFrame ? "on" : "off", _trust, ForgivenMisses, InputDelayInUse, _delayMissing ? " (native build has none)" : "")
                + string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    " | turn limit: {0} {1:G4} deg{2}, late budget {3:F2} deg, limited frames {4}, frames on previous values {5}, refused for a coming sprint / jump {8} (flags {9}), hitches {10}, FrameSweep {6}{7}",
                    _g.stateName, _g.speedClamp, _g.capMode == 1 ? string.Format(System.Globalization.CultureInfo.InvariantCulture, " x {0:F0} fps x dt", _g.capRefFps) : _g.capMode < 0 ? " (FrameSweep, unknown)" : "",
                    LastBudgetDeg, LimitedFrames, PrevValueFrames, EftLook.FrameSweep, LastMiss.Length > 0 ? " | last miss: " + LastMiss : "",
                    PendingStateFrames, _g.stateFlagsRead ? "read" : _g.stateFlagsUnknown ? "failed" : EftLook.StateFlags, HitchFrames)
                + string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    " | through state changes {0}: warped {1} (values changed) + {2} (coming sprint / jump), state table {3}{4}; cut to the turn limit {5}: offered {6}",
                    KeepThroughStateChanges ? "on" : "off", ThroughChangedFrames, ThroughPendingFrames,
                    _tableBad ? "NOT USED (disagrees with the game: " + TableMismatch + ")" : _g.tableRead ? "in use" : "unknown",
                    (_g.tableRead || _tableBad ? " [" + EftLook.Table + "]" : " (" + EftLook.Table + ")") + "; Universal Sensitivity " + EftLook.UniversalSens, ClampToTurnLimit ? "on" : "off", ClampOfferedFrames)
                + (SavedState == "none" ? "" : string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    " | saved calibration: {0}{1}", SavedState,
                    _svActive ? string.Format(System.Globalization.CultureInfo.InvariantCulture, " (standing in for{0}{1}{2}{3}; checked frames {4}/{5}, failures {6}{7})",
                        _svAxX ? " deg/axis x" : "", _svAxY ? " deg/axis y" : "", _svUX ? " axis/count x" : "", _svUY ? " axis/count y" : "",
                        _svOkFrames, _svUOkFrames, SavedFailures, _svUSuspect ? ", axis scale doubtful" : "") : "")
                    + (SavedLastFailure.Length > 0 ? " (last failure " + SavedLastFailure + (SavedRecoveries > 0 ? "; trusted again after a clean stretch " + SavedRecoveries + "x" : "") + ")" : ""))
                + string.Format(System.Globalization.CultureInfo.InvariantCulture, " | free look {0}{7}: head deg/axis x {1:F4}{2} y {3:F4}{4} head lag {13} consistent {5} (lag 0: {14}, lag 1: {15}) gated {8} camera {9} (votes +{10:F0} -{11:F0} ?{12:F0}) look {16} limit {17:F0}{6}",
                    FreeLook ? "on" : "off", _kHeadX.Value, _kHeadX.Stable ? "" : "?", _kHeadY.Value, _kHeadY.Stable ? "" : "?", _hConsistent,
                    EftLook.HeadError != null ? " (head read error: " + EftLook.HeadError + ")" : "",
                    LastFillWasHead && Reason == "ok" ? " (last warp: head)" : "",
                    HeadGatedFrames, CameraSign > 0 ? "+1" : CameraSign < 0 ? "-1 (mirrored)" : "?", _camPlus, _camMinus, _camOther,
                    HeadLag < 0 ? "?" : HeadLag.ToString(System.Globalization.CultureInfo.InvariantCulture), _hCons[0], _hCons[1],
                    _g.lookPatched ? "FOVFix" : "vanilla", _g.headYawMax);
        }
    }

    /// <summary>0.7.0: the Unity-free arithmetic of some new settings. It lives in this file because the SimTest harness
    /// (lateinput\cstest) compiles only this file, so it can test these pieces on their own.</summary>
    public static class WarpMath
    {
        /// <summary>Advanced: Movement / Quick stop: one step of the horizontal speed filter (f = filtered, r = raw, a = the
        /// usual smoothing share of this frame, 1 - exp(-dt / Smoothing)). Measured along the filtered direction: a rise is
        /// smoothed exactly as before (f += (r - f) a); a drop is followed at once; raw speed pointing against the filtered
        /// direction (an A/D reversal or a stop) drops the filtered speed to 0 and the new direction rises from there with the
        /// usual smoothing. Raw speed sideways to the filtered direction always rises with the usual smoothing.</summary>
        public static void QuickStopStep(ref float fx, ref float fz, float rx, float rz, float a)
        {
            float m2 = fx * fx + fz * fz;
            if (!(m2 > 1e-8f)) { fx += (rx - fx) * a; fz += (rz - fz) * a; return; }     // standing still: plain rise
            float m = (float)Math.Sqrt(m2), ux = fx / m, uz = fz / m;
            float par = rx * ux + rz * uz;                    // raw speed along the filtered direction
            if (par < 0f) { fx = rx * a; fz = rz * a; return; }   // reversal: from 0, rising as usual
            float px = rx - par * ux, pz = rz - par * uz;     // raw speed sideways to it
            // Rise: smoothed as before. Drop: four times quicker than a rise, but not at once (following every small dip at once
            // made the sent speed track the bottom of the frame-to-frame noise: lower and more jittery than the old filter).
            // A near stop (raw speed under 0.3 m/s) is followed at once.
            float rr = (float)Math.Sqrt(rx * rx + rz * rz);
            float aDn = 1f - (1f - a) * (1f - a) * (1f - a) * (1f - a);
            float np = par >= m ? m + (par - m) * a : (rr < 0.3f ? par : m + (par - m) * aDn);
            fx = np * ux + px * a; fz = np * uz + pz * a;
        }

        /// <summary>Advanced: Low fps / Longer movement reach at low fps: the movement "Max time ahead" grown by the same factor
        /// as the mouse reading's age limit (ageLimitMs / baseAgeMs, i.e. Age limit follows fps), never above capMs and never
        /// below the user's own value.</summary>
        public static float LongerReachMs(float baseMs, float ageLimitMs, float baseAgeMs, float capMs)
        {
            if (!(baseMs > 0f) || !(baseAgeMs > 0f) || !(ageLimitMs > baseAgeMs)) return baseMs;
            float grown = baseMs * (ageLimitMs / baseAgeMs);
            return Math.Max(baseMs, Math.Min(grown, Math.Max(baseMs, capMs)));
        }

        // Advanced: Movement / Movement without guessing (FwSetNextMove). The native side rejects the same limits.
        public const float NextMoveMaxM = 1f, NextMoveMinDtMs = 1f, NextMoveMaxDtMs = 250f;
        public const int NextMoveOk = 0, NextMoveNotConsecutive = 1, NextMoveOtherPlayer = 2, NextMoveHeld = 3, NextMoveTooFar = 4, NextMoveBadDt = 5;

        /// <summary>Movement without guessing: whether the step from the position sent with a serial (frame pendingFrame,
        /// horizontal position x0, z0) to this frame's sample (x1, z1) may go to the native side, and the displacement to
        /// send. Only a pair of consecutive frames of the same player, with the movement warp allowed now (no hold: landing,
        /// position jump, teleport, vault, scene state), a step of at most 1 m (unscaled, so a teleport is never shrunk into
        /// range) and a frame time of 1..250 ms passes. The displacement is the plain body step times fade (the low-fps fade x
        /// the screen-effect pause, 0..1; Strength is not used). Horizontal only: the caller sends y = 0.</summary>
        public static int NextMove(int pendingFrame, int frame, bool samePlayer, bool allowedNow, float x0, float z0, float x1, float z1,
                                   float dtMs, float fade, out float dx, out float dz)
        {
            dx = dz = 0f;
            if (frame != pendingFrame + 1) return NextMoveNotConsecutive;
            if (!samePlayer) return NextMoveOtherPlayer;
            if (!allowedNow) return NextMoveHeld;
            float rx = x1 - x0, rz = z1 - z0;
            if (!(rx * rx + rz * rz <= NextMoveMaxM * NextMoveMaxM)) return NextMoveTooFar;     // NaN lands here too
            if (!(dtMs > NextMoveMinDtMs && dtMs < NextMoveMaxDtMs)) return NextMoveBadDt;    // open interval, as the native check
            float k = fade > 0f ? (fade < 1f ? fade : 1f) : 0f;
            dx = rx * k; dz = rz * k;
            return NextMoveOk;
        }

        public static string NextMoveReason(int code)
        {
            switch (code)
            {
                case NextMoveOk: return "ok";
                case NextMoveNotConsecutive: return "frames not in a row";
                case NextMoveOtherPlayer: return "other player";
                case NextMoveHeld: return "movement warp paused";
                case NextMoveTooFar: return "step over 1 m";
                case NextMoveBadDt: return "frame time outside 1..250 ms";
                default: return "?";
            }
        }
    }

    /// <summary>LiTotalsAt-style lookup: cumulative mouse counts at a QPC time. Returns 1 when the history covers it.</summary>
    public delegate int LiTotalsAtFn(long qpc, out long cumX, out long cumY);

    /// <summary>0.7.0, logging (and Advanced: Prediction / Self-tuning look-ahead): how good the look-ahead guess was. Each
    /// guess is kept in a small fixed ring (no allocation) with its mark time t, its reach tau, the raw guess (mouse speed x tau,
    /// before Strength and the limits) and the guess actually used. Once the time t + tau has passed, the real turn over
    /// [t, t + tau] is read from the mouse history and folded into exponentially weighted sums:
    /// mean |used - real| (degrees), signed bias (overshoot positive), and the least-squares ratio real.raw / raw.raw per axis
    /// (the share of the raw guess that came true; 1 = perfect, 0.5 = the turn went half as far as guessed).</summary>
    public sealed class LookAheadErrorStats
    {
        public const int Ring = 32;
        /// <summary>Raw guesses smaller than this (degrees) do not count for the ratio (fine aim, rounding).</summary>
        public const double MinGuessDeg = 0.05;
        /// <summary>Ratio guesses needed before the ratio is used (Ready).</summary>
        public const int MinRatioSamples = 64;
        /// <summary>Weight kept per new sample (0.995: about the last 200 guesses count, i.e. one to two seconds of turning at
        /// 100 to 144 fps; guesses are only kept while the mouse turns).</summary>
        public double Decay = 0.995;
        /// <summary>Marks older than this past their end (gate closed meanwhile) are dropped unread.</summary>
        public double MaxLateSec = 0.5;

        struct Mark { public bool Used; public long T0, T1; public double DegX, DegY, RawYaw, RawPitch, UsedYaw, UsedPitch; }
        readonly Mark[] _m = new Mark[Ring];
        int _next;
        double _w, _abs, _bias, _sxyY, _sxxY, _sxyP, _sxxP;

        public int Samples { get; private set; }
        public int RatioSamplesYaw { get; private set; }
        public int RatioSamplesPitch { get; private set; }
        /// <summary>Marks overwritten before they could be read, or dropped as too late / history lost.</summary>
        public int Dropped { get; private set; }
        /// <summary>Set by Resolve: the last resolved sample counted for the yaw / pitch ratio.</summary>
        public bool LastCountedYaw { get; private set; }
        public bool LastCountedPitch { get; private set; }
        public double MeanAbsYaw => _w > 0 ? _abs / _w : 0.0;
        public double BiasYaw => _w > 0 ? _bias / _w : 0.0;
        public double RatioYaw => _sxxY > 1e-12 ? _sxyY / _sxxY : double.NaN;
        public double RatioPitch => _sxxP > 1e-12 ? _sxyP / _sxxP : double.NaN;
        public bool ReadyYaw => RatioSamplesYaw >= MinRatioSamples && !double.IsNaN(RatioYaw);
        public bool ReadyPitch => RatioSamplesPitch >= MinRatioSamples && !double.IsNaN(RatioPitch);

        public void Reset()
        {
            for (int i = 0; i < Ring; i++) _m[i].Used = false;
            _w = _abs = _bias = _sxyY = _sxxY = _sxyP = _sxxP = 0; Samples = RatioSamplesYaw = RatioSamplesPitch = 0;
        }

        /// <summary>Keeps a guess made at t0 (QPC) that reaches to t1. degX / degY: degrees per count at that time.</summary>
        public void Add(long t0, long t1, double degX, double degY, double rawYaw, double rawPitch, double usedYaw, double usedPitch)
        {
            if (!(t1 > t0)) return;
            int slot = -1;
            for (int i = 0; i < Ring; i++) if (!_m[i].Used) { slot = i; break; }
            if (slot < 0) { slot = _next; Dropped++; }          // full: the oldest written goes
            _next = (slot + 1) % Ring;
            _m[slot] = new Mark { Used = true, T0 = t0, T1 = t1, DegX = degX, DegY = degY, RawYaw = rawYaw, RawPitch = rawPitch, UsedYaw = usedYaw, UsedPitch = usedPitch };
        }

        /// <summary>Reads every mark whose end lies before now. Returns how many samples were added.</summary>
        public int Resolve(long now, double qpcFreq, LiTotalsAtFn totalsAt)
        {
            int n = 0;
            LastCountedYaw = LastCountedPitch = false;
            long late = (long)(MaxLateSec * qpcFreq);
            for (int i = 0; i < Ring; i++)
            {
                if (!_m[i].Used || _m[i].T1 >= now) continue;
                Mark k = _m[i];
                _m[i].Used = false;
                if (now - k.T1 > late || totalsAt(k.T0, out long x0, out long y0) != 1 || totalsAt(k.T1, out long x1, out long y1) != 1) { Dropped++; continue; }
                AddSample(k.RawYaw, k.RawPitch, k.UsedYaw, k.UsedPitch, (x1 - x0) * k.DegX, (y1 - y0) * k.DegY);
                n++;
            }
            return n;
        }

        /// <summary>Folds in one finished guess (degrees; yaw right +, pitch down +).</summary>
        public void AddSample(double rawYaw, double rawPitch, double usedYaw, double usedPitch, double realYaw, double realPitch)
        {
            if (double.IsNaN(realYaw) || double.IsNaN(realPitch) || double.IsInfinity(realYaw) || double.IsInfinity(realPitch)) return;
            double d = Decay;
            double res = usedYaw - realYaw;
            double s = rawYaw != 0.0 ? Math.Sign(rawYaw) : Math.Sign(realYaw);   // along the guess: overshoot positive
            _w = _w * d + 1.0; _abs = _abs * d + Math.Abs(res); _bias = _bias * d + res * s;
            Samples++;
            if (Math.Abs(rawYaw) >= MinGuessDeg) { _sxyY = _sxyY * d + realYaw * rawYaw; _sxxY = _sxxY * d + rawYaw * rawYaw; RatioSamplesYaw++; LastCountedYaw = true; }
            if (Math.Abs(rawPitch) >= MinGuessDeg) { _sxyP = _sxyP * d + realPitch * rawPitch; _sxxP = _sxxP * d + rawPitch * rawPitch; RatioSamplesPitch++; LastCountedPitch = true; }
        }

        /// <summary>Advanced: Prediction / Self-tuning look-ahead: moves a gain factor a small step (rate) toward
        /// clamp(ratio, lo, hi). Unchanged while the ratio is not Ready or this sample did not count for it. rate 0.005: about
        /// 200 judged guesses (seconds of turning) to get most of the way, so it does not chase the two halves of one flick.</summary>
        public static double Tune(double factor, bool ready, bool counted, double ratio, double rate = 0.005, double lo = 0.3, double hi = 1.0)
        {
            if (!ready || !counted || double.IsNaN(ratio)) return factor;
            double target = Math.Max(lo, Math.Min(hi, ratio));
            return factor + (target - factor) * rate;
        }
    }
}

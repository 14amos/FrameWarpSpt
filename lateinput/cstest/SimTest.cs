// Simulated game loop for LateInput.cs against the real native module (synthetic mouse source).
// "Unity" consumes mouse counts at a pump point, turns them into axis values (x 0.05, Y negated),
// the "game" turns axes into degrees (sensitivity x multiplier, pitch negated), and each frame some
// counts arrive after the pump. The test checks that the late delta the native side computes equals
// the counts the game has not seen, times the true degrees per count.
//
// Free look, modelled on the decompiled code, not on LateInput's own idea of it:
//   - Input (EFT 0.16.9.5 Assembly-CSharp): MoveInputTranslator.TranslateAxes calls Look(LookX, LookY). LookX / LookY are
//     InputAxisCombination(.., EGameKey.Nidnod): per axis, a frame with the axis at 0 drops the state to Idling, and the next
//     moving frame only switches back and yields 0. So the head moves on an axis only when that axis was non-zero in the
//     previous frame too. The Turn axes are blocked meanwhile (body does not turn while the key is held).
//     Bindings as in the lab's Control.ini: LookX = +sens x Mouse X, LookY = -sens x Mouse Y, so d_horizontal / axis < 0.
//   - Segment A, firearm in hands, Fontaine-FOVFix 5.0.1 FreeLookPatch (a prefix that replaces Player.Look; in the lab):
//     yaw limit = its "Free Look Angle" (lab config 50); it updates _horizontal / _vertical but builds HeadRotation, x2 and
//     the lerp from the values read BEFORE the update, so HeadRotation (and the camera) show the head one frame late.
//   - Segment B, vanilla Player.Look (no firearm, or no FOVFix): limit 40, HeadRotation from the updated values; the
//     segment looks DOWN (v > 0, the nonlinear shown pitch x2 = v (1 - (h/hMax)^2)).
//   - Both: _mouseLookControl latches true on the first frame both look values are non-zero; before that, and after the key
//     is released (ResetLookDirection -> _isResettingLook), Lerp(.., 0, dt * 15) back to centre.
//   - The camera's world yaw handed to FillParams is computed from Unity's Euler convention from what HeadRotation shows:
//     Euler(bodyPitch, bodyYaw, 0) * Euler(x2, h, 0). A second run turns the camera the other way: LateInput must refuse.
// Two truths for a free-look warp: "exact" uses LateInput.HeadModel's own alpha / s (checks counts, gate, lag, bases);
// "geometric" compares the warp with the camera forward vector the game will show once the counts are applied, within the
// share of the turn HeadModel says it cannot express (err) plus 5 %: independent of HeadModel, but loose.
using System;
using FrameWarpSpt;

static class SimTest
{
    const double AxisPerCount = 0.05;   // Unity "Mouse X" sensitivity (unknown to LateInput)
    const double LookSensX = 0.8, LookSensY = 0.6;   // InputAxis sensitivity of LookX / LookY (game value 5; distinct here)
    const double HeadX = -LookSensX, HeadY = -LookSensY;   // resulting d_horizontal / axis X and d_vertical / axis Y
    const float VMin = -50f, VMax = 20f, LimFovFix = 50f, LimVanilla = 40f;
    const double Dt = 1.0 / 120.0;
    static int fails;
        static long _holdSeen;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "  OK   " : "  FAIL ") + what); if (!ok) fails++; }

    static float Shown(float h, float v, float lim) { return v > 0f ? v * (1f - (h / lim) * (h / lim)) : v; }

    // World yaw / pitch (down +) of the camera's forward axis (Unity: Euler = Ry Rx Rz).
    // mirror = false: Euler(bodyPitch, bodyYaw, 0) * Euler(x2, h, 0).
    // mirror = true (the game, as far as the evidence goes): Euler(bodyPitch, bodyYaw, 0) * Rx(180) * Euler(x2, h, 0) * Rx(-180),
    // i.e. the head angles applied in a frame turned 180 deg about X relative to the camera: head yaw shows mirrored, head pitch
    // keeps its sign. Player.Look lowers _horizontal for mouse right (game log: head deg/axis x -5 vs body +5) and lowers
    // _vertical for mouse up like the body pitch (y -5 both), and free look turns the view with the mouse on both axes.
    static void CamDir(float bodyYaw, float bodyPitch, float x2, float h, bool mirror, out double yaw, out double pitchDown)
    {
        const double D = Math.PI / 180.0;
        double fx = 0, fy = 0, fz = 1;
        if (mirror) RotX(ref fx, ref fy, ref fz, -Math.PI);
        RotX(ref fx, ref fy, ref fz, x2 * D); RotY(ref fx, ref fy, ref fz, h * D);
        if (mirror) RotX(ref fx, ref fy, ref fz, Math.PI);
        RotX(ref fx, ref fy, ref fz, bodyPitch * D); RotY(ref fx, ref fy, ref fz, bodyYaw * D);
        yaw = ((Math.Atan2(fx, fz) / D) % 360.0 + 360.0) % 360.0;
        pitchDown = Math.Asin(Math.Max(-1.0, Math.Min(1.0, -fy))) / D;
    }
    static float CamYaw(float bodyYaw, float bodyPitch, float x2, float h, bool mirror) { double y, p; CamDir(bodyYaw, bodyPitch, x2, h, mirror, out y, out p); return (float)y; }
    static void RotX(ref double x, ref double y, ref double z, double a) { double c = Math.Cos(a), s = Math.Sin(a); double ny = y * c - z * s, nz = y * s + z * c; y = ny; z = nz; }
    static void RotY(ref double x, ref double y, ref double z, double a) { double c = Math.Cos(a), s = Math.Sin(a); double nx = x * c + z * s, nz = -x * s + z * c; x = nx; z = nz; }

    // Player.Look state, and the two Look axis combinations
    sealed class Head { public float h, v, shownH, shownX2; public bool mlc, resetting, resetLook, setNext, isLooking, pressX, pressY; }
    static float Clamp(float x, float a, float b) { return Math.Max(a, Math.Min(b, x)); }
    static float Lerp0(float x) { return Math.Abs(x) > 0.01f ? x + (0f - x) * (float)(Dt * 15.0) : 0f; }

    static void Look(Head s, float dLookY, float dLookX, bool fovfix, float lim)
    {
        if (!fovfix)
        {   // Player.Look (vanilla)
            s.h = Clamp(s.h - dLookY, -lim, lim); s.v = Clamp(s.v + dLookX, VMin, VMax);
            float x2 = Shown(s.h, s.v, lim);
            if (s.setNext) { s.resetting = false; s.setNext = false; }
            if (s.resetLook) { s.mlc = false; s.resetLook = false; s.resetting = true; dLookY = dLookX = 0f; }
            if (Math.Abs(dLookY) >= float.Epsilon && Math.Abs(dLookX) >= float.Epsilon) s.mlc = true;
            if (!s.mlc) { s.h = Lerp0(s.h); s.v = Lerp0(s.v); }
            s.isLooking = !s.resetting && s.h != 0f && s.v != 0f;
            if (s.h == 0f && s.v == 0f) s.setNext = true;
            s.shownX2 = x2; s.shownH = s.h;
        }
        else
        {   // FOVFix FreeLookPatch.Prefix: every decision and HeadRotation from the values read first (num, num2, flag2..flag4)
            float oh = s.h, ov = s.v; bool omlc = s.mlc, ores = s.resetting, onext = s.setNext;
            s.h = Clamp(oh - dLookY, -lim, lim); s.v = Clamp(ov + dLookX, VMin, VMax);
            float x2 = Shown(oh, ov, lim);
            if (onext) { s.resetting = false; s.setNext = false; }
            if (s.resetLook) { s.mlc = false; s.resetLook = false; s.resetting = true; dLookY = dLookX = 0f; }
            if (Math.Abs(dLookY) >= float.Epsilon && Math.Abs(dLookX) >= float.Epsilon) s.mlc = true;
            if (!omlc) { s.h = Lerp0(oh); s.v = Lerp0(ov); }
            s.isLooking = !ores && oh != 0f && ov != 0f;
            if (oh == 0f && ov == 0f) s.setNext = true;
            s.shownX2 = x2; s.shownH = oh;
        }
    }

    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "orphan")
        {   // start the real helper, then sit until killed: lets the caller check the helper exits with its parent
            var o = new LateInput();
            Console.WriteLine("helper started: " + o.Start(args[1], LiNative.BackendHelper));
            System.Threading.Thread.Sleep(60000);
            return 0;
        }

        // Head model sanity (pure math): level body, centred head = exact; body pitch 30 deg = refused at the default 0.3.
        double al, s, kv, kp, err;
        bool hm = LateInput.HeadModel(0f, 0f, -5f, LimVanilla, out al, out s, out kv, out kp, out err);
        Check(hm && Math.Abs(al - 1) < 1e-9 && Math.Abs(s - 1) < 1e-9 && err < 1e-9, "head model: level body, centred head = plain yaw/pitch (alpha " + al + ", s " + s + ", err " + err + ")");
        LateInput.HeadModel(30f, 0f, -5f, LimVanilla, out al, out s, out kv, out kp, out err);
        Check(Math.Abs(err - 0.5) < 1e-6 && Math.Abs(al - Math.Cos(Math.PI / 6)) < 1e-6, "head model: body pitch 30 deg leaves sin(30) = 0.5 unexplained (err " + err.ToString("F4") + ")");

        // Vertical head angle back from the shown one: at the yaw limit any v > 0 shows as 0, so 0 there is unknown (NaN), not 0.
        float L = LimVanilla;
        float hvLim = LateInput.HeadVertical(L, 0f, L), hvLimNeg = LateInput.HeadVertical(-L, -7f, L), hvMid = LateInput.HeadVertical(20f, Shown(20f, 10f, L), L), hvZero = LateInput.HeadVertical(0f, 0f, L);
        Check(float.IsNaN(hvLim) && hvLimNeg == -7f && Math.Abs(hvMid - 10f) < 1e-4f && hvZero == 0f, "head vertical: unknown at the yaw limit with shown 0 (" + hvLim + "), exact below 0 (" + hvLimNeg + "), inverted above 0 (" + hvMid + "), 0 when centred (" + hvZero + ")");

        // Camera geometry sanity: a centred head leaves the body yaw; a small head yaw on a level body is the same yaw.
        Check(Math.Abs(LateInput.DeltaAngle(CamYaw(100f, 8f, 0f, 0f, false), 100f)) < 1e-3 && Math.Abs(LateInput.DeltaAngle(CamYaw(100f, 0f, -5f, 3f, false), 103f)) < 1e-3,
              "sim camera: Euler(body) * Euler(head) yaw = body yaw (+ head yaw on a level body)");
        double my, mp; CamDir(100f, 0f, -5f, 3f, true, out my, out mp);
        Check(Math.Abs(LateInput.DeltaAngle(CamYaw(100f, 8f, 0f, 0f, true), 100f)) < 1e-3 && Math.Abs(LateInput.DeltaAngle((float)my, 97f)) < 1e-3 && Math.Abs(mp + 5.0) < 1e-3,
              "sim camera, game chain: head yaw mirrored (yaw " + my.ToString("F3") + " = 100 - 3), head pitch kept (pitch " + mp.ToString("F3") + ")");

        bool freeLook = Environment.GetEnvironmentVariable("SIM_FREELOOK") != "0";
        Run(freeLook, CamGame);
        if (freeLook) { Console.WriteLine("-- input delay probe: the first run again with the delay at 30 ms (free look, two start frames)"); Run(true, CamGame, true); }
        if (freeLook)
        {
            Console.WriteLine("-- second run: camera NOT mirrored (head yaw shows as +h): the learned sign must follow it");
            Run(true, CamPlain);
            Console.WriteLine("-- third run: camera does not follow the head model (turns half as far): no free-look warp");
            Run(true, CamOther);
        }
        SprintRuns();
        RememberRuns();
        if (Environment.GetEnvironmentVariable("SIM_LOWFPS") != "0") LowFpsRuns();
        DelayRuns();
        TrustRuns();
        WarpMathRuns();
        Console.WriteLine(fails == 0 ? "SIM RESULT: PASS" : "SIM RESULT: FAIL");
        return fails;
    }

    // ---- 0.7.0: pure pieces of the new settings (WarpMath, LookAheadErrorStats in LateInput.cs) ----
    static double _fakeRateX, _fakeRateY;     // counts per second of the synthetic mouse history
    static int FakeTotalsAt(long q, out long x, out long y) { x = (long)Math.Round(_fakeRateX * q / 1e7); y = (long)Math.Round(_fakeRateY * q / 1e7); return 1; }

    static void WarpMathRuns()
    {
        Console.WriteLine("-- 0.7.0: Quick stop filter, longer movement reach, look-ahead guess check");
        const float dt = 1f / 144f, tauS = 0.05f;
        float a = 1f - (float)Math.Exp(-dt / tauS);
        // Rise in the filtered direction: exactly the old filter.
        { float fx = 1f, fz = 0.5f, sx = fx, sz = fz; WarpMath.QuickStopStep(ref fx, ref fz, 4f, 2f, a); sx += (4f - sx) * a; sz += (2f - sz) * a;
          Check(Math.Abs(fx - sx) < 1e-5f && Math.Abs(fz - sz) < 1e-5f, "quick stop: a rise along the filtered direction is the old filter (" + fx.ToString("F4") + ", " + fz.ToString("F4") + ")"); }
        // From standing still: the old filter.
        { float fx = 0f, fz = 0f; WarpMath.QuickStopStep(ref fx, ref fz, 3f, -1f, a); Check(Math.Abs(fx - 3f * a) < 1e-6f && Math.Abs(fz + a) < 1e-6f, "quick stop: from standing still it rises as before"); }
        // A/D tap: 4 m/s for 12 frames, then 0. Quick: 0 at once. Old: still carries speed.
        { float qx = 0f, qz = 0f, ox = 0f; for (int i = 0; i < 12; i++) { WarpMath.QuickStopStep(ref qx, ref qz, 4f, 0f, a); ox += (4f - ox) * a; }
          float peak = qx; WarpMath.QuickStopStep(ref qx, ref qz, 0f, 0f, a); float oAfter = ox + (0f - ox) * a;
          Check(peak > 2f && Math.Abs(qx) < 1e-6f && oAfter > 1.5f, "quick stop: A/D tap, the frame the key is let go the extra frames stop (quick " + qx.ToString("F3") + " m/s, old " + oAfter.ToString("F2") + " m/s after a peak of " + peak.ToString("F2") + ")"); }
        // Reversal: filtered +3, raw -4. Quick: -4a (new direction rising from 0). Old: still pushes the old way.
        { float qx = 3f, qz = 0f; WarpMath.QuickStopStep(ref qx, ref qz, -4f, 0f, a); float ox = 3f + (-4f - 3f) * a;
          Check(Math.Abs(qx + 4f * a) < 1e-5f && ox > 0f, "quick stop: A to D reversal drops to 0 and rises the new way (quick " + qx.ToString("F3") + ", old " + ox.ToString("F3") + " m/s)"); }
        // Partial drop 4 -> 2: followed four times quicker than a rise, not at once. Sideways raw part rises smoothed.
        { float qx = 4f, qz = 0f; WarpMath.QuickStopStep(ref qx, ref qz, 2f, 1f, a); float aDn = 1f - (1f - a) * (1f - a) * (1f - a) * (1f - a); float want = 4f + (2f - 4f) * aDn, old = 4f + (2f - 4f) * a;
          Check(Math.Abs(qx - want) < 1e-5f && qx < old && qx > 2f && Math.Abs(qz - a) < 1e-5f, "quick stop: slowing 4 -> 2 m/s is followed four times quicker than before but not at once, the new sideways part rises smoothed"); }
        // Noisy steady strafe at 4 m/s, +-0.6 m/s per frame (deterministic): the cost of following every drop.
        {
            var rng = new Random(12345);
            float qx = 4f, qz = 0f, ox = 4f; double qs = 0, os = 0, qMin = 99, n = 0;
            for (int i = 0; i < 3000; i++)
            {
                float r = 4f + (float)(rng.NextDouble() * 1.2 - 0.6);
                WarpMath.QuickStopStep(ref qx, ref qz, r, 0f, a); ox += (r - ox) * a;
                if (i >= 200) { qs += qx; os += ox; n++; qMin = Math.Min(qMin, qx); }
            }
            double qm = qs / n, om = os / n;
            Console.WriteLine("  noisy steady strafe 4 m/s +-0.6: mean sent quick {0:F3} m/s, old {1:F3} m/s (quick lowest {2:F2})", qm, om, qMin);
            Check(Math.Abs(om - 4.0) < 0.05 && qm > 3.4 && qm < 4.0, "quick stop: noisy steady strafe stays within the noise (quick mean " + qm.ToString("F2") + " m/s, " + ((qm - 4.0) / 4.0).ToString("P0") + " against the true 4 m/s; old " + om.ToString("F2") + ")");
        }
        // Longer movement reach: grows with the age limit, never past 150 ms, never below the user's value.
        {
            float r60 = WarpMath.LongerReachMs(50f, 50f, 50f, 150f), r30 = WarpMath.LongerReachMs(50f, 100f, 50f, 150f), r20 = WarpMath.LongerReachMs(50f, 150f, 50f, 150f);
            float rCap = WarpMath.LongerReachMs(80f, 150f, 50f, 150f), rBig = WarpMath.LongerReachMs(200f, 150f, 50f, 150f), rZero = WarpMath.LongerReachMs(0f, 150f, 50f, 150f);
            Check(r60 == 50f && r30 == 100f && r20 == 150f && rCap == 150f && rBig == 200f && rZero == 0f,
                  "longer reach: 60 fps " + r60 + ", 30 fps " + r30 + ", 20 fps " + r20 + " ms; 80 ms at 20 fps capped to " + rCap + "; 200 ms kept " + rBig + "; 0 stays " + rZero);
        }
        // Guess check: a steady 300 deg/s turn guessed exactly -> ratio 1, miss 0; the turn going half as far -> ratio 0.5, overshoot.
        {
            const double freq = 1e7, deg = 0.01;          // 0.01 deg per count; 300 deg/s = 30000 counts/s
            var st = new LookAheadErrorStats();
            _fakeRateX = 30000; _fakeRateY = -10000;      // yaw right 300 deg/s, pitch up 100 deg/s
            long t = 10_000_000; double tau = 0.02;
            for (int i = 0; i < 80; i++, t += 69444)
            {
                st.Add(t, t + (long)(tau * freq), deg, deg, 300 * tau, -100 * tau, 0.85 * 300 * tau, 0.85 * -100 * tau);
                st.Resolve(t + (long)(tau * freq) + 1, freq, FakeTotalsAt);
            }
            Check(st.ReadyYaw && st.ReadyPitch && Math.Abs(st.RatioYaw - 1) < 0.01 && Math.Abs(st.RatioPitch - 1) < 0.01 && st.Samples == 80,
                  "guess check: exact guesses come true 1.00 (yaw " + st.RatioYaw.ToString("F3") + ", pitch " + st.RatioPitch.ToString("F3") + ", " + st.Samples + " judged)");
            Check(Math.Abs(st.MeanAbsYaw - 0.15 * 6) < 0.02 && st.BiasYaw < -0.8, "guess check: Strength 0.85 shows as an undershoot (miss " + st.MeanAbsYaw.ToString("F3") + " deg, bias " + st.BiasYaw.ToString("F3") + ")");
            var st2 = new LookAheadErrorStats();
            _fakeRateX = 15000; _fakeRateY = 0;           // the real turn is half the guessed speed
            double tune = 1.0; int frozenUntil = -1;
            for (int i = 0; i < 1500; i++, t += 69444)
            {
                st2.Add(t, t + (long)(tau * freq), deg, deg, 300 * tau, 0, 300 * tau, 0);
                st2.Resolve(t + (long)(tau * freq) + 1, freq, FakeTotalsAt);
                double before = tune;
                tune = LookAheadErrorStats.Tune(tune, st2.ReadyYaw, st2.LastCountedYaw, st2.RatioYaw);
                if (tune == before && frozenUntil == i - 1) frozenUntil = i;
            }
            Check(Math.Abs(st2.RatioYaw - 0.5) < 0.01 && st2.BiasYaw > 2.9 && double.IsNaN(st2.RatioPitch) && !st2.ReadyPitch,
                  "guess check: a turn going half as far -> came true " + st2.RatioYaw.ToString("F3") + ", overshoot bias +" + st2.BiasYaw.ToString("F2") + " deg; no pitch guesses, no pitch ratio");
            Check(frozenUntil == LookAheadErrorStats.MinRatioSamples - 2 && tune < 0.52 && tune >= 0.5,
                  "self-tuning: frozen for the first " + (frozenUntil + 1) + " samples, then creeps to the ratio 0.5 (x" + tune.ToString("F3") + " after 1500)");
            double low = 1.0; for (int i = 0; i < 6000; i++) low = LookAheadErrorStats.Tune(low, true, true, 0.1);
            double hi = 0.5; for (int i = 0; i < 6000; i++) hi = LookAheadErrorStats.Tune(hi, true, true, 1.7);
            double fz = LookAheadErrorStats.Tune(0.7, true, false, 0.1);
            Check(Math.Abs(low - 0.3) < 1e-6 && Math.Abs(hi - 1.0) < 1e-6 && fz == 0.7, "self-tuning: kept within 0.3 .. 1 x Strength (" + low.ToString("F3") + ", " + hi.ToString("F3") + "), unchanged on a sample too small to count");
            // Ring: 32 waiting guesses; a 33rd overwrites the oldest (counted as dropped). Late marks are dropped unread.
            var st3 = new LookAheadErrorStats();
            for (int i = 0; i < LookAheadErrorStats.Ring + 1; i++) st3.Add(t + i, t + i + 1000000, deg, deg, 1, 0, 1, 0);
            int got = st3.Resolve(t + 2000000, freq, FakeTotalsAt);
            st3.Add(t, t + 100, deg, deg, 1, 0, 1, 0); int late = st3.Resolve(t + 100 + (long)(0.6 * freq), freq, FakeTotalsAt);
            Check(got == LookAheadErrorStats.Ring && late == 0 && st3.Dropped == 2, "guess check ring: 32 kept, the 33rd replaces the oldest, a guess read more than 0.5 s late is dropped (read " + got + ", late " + late + ", dropped " + st3.Dropped + ")");
        }
        // Movement without guessing: the next-position step (WarpMath.NextMove).
        {
            float dx, dz;
            // Strafing 4 m/s at 100 fps: 4 cm per frame, sent as the plain step (no Strength, no extrapolation).
            int ok = WarpMath.NextMove(100, 101, true, true, 10f, 5f, 10.04f, 5f, 10f, 1f, out dx, out dz);
            Check(ok == WarpMath.NextMoveOk && Math.Abs(dx - 0.04f) < 1e-5f && dz == 0f, "next position: a 4 cm strafe step between consecutive frames is sent as it is (" + dx.ToString("F4") + " m)");
            // Fade (low fps x screen effects) scales the step; outside 0..1 it is clamped.
            int f1 = WarpMath.NextMove(100, 101, true, true, 0f, 0f, 0.1f, -0.2f, 33f, 0.25f, out dx, out dz);
            bool fadeOk = f1 == WarpMath.NextMoveOk && Math.Abs(dx - 0.025f) < 1e-6f && Math.Abs(dz + 0.05f) < 1e-6f;
            WarpMath.NextMove(100, 101, true, true, 0f, 0f, 0.1f, 0f, 33f, 3f, out float hx, out _);
            WarpMath.NextMove(100, 101, true, true, 0f, 0f, 0.1f, 0f, 33f, -1f, out float lx, out _);
            Check(fadeOk && Math.Abs(hx - 0.1f) < 1e-6f && lx == 0f, "next position: the fade multiplies the step (x0.25), clamped to 0..1");
            // Stopping: the step is what the game moved, never more (a stop sends 0, not an overshoot).
            int st0 = WarpMath.NextMove(100, 101, true, true, 3f, 3f, 3f, 3f, 7f, 1f, out dx, out dz);
            Check(st0 == WarpMath.NextMoveOk && dx == 0f && dz == 0f, "next position: standing still after a stop sends no movement");
            // Gating: a skipped frame, a new player, a held frame, a teleport (also when the fade would have shrunk it) and a bad frame time.
            int gap = WarpMath.NextMove(100, 102, true, true, 0f, 0f, 0.01f, 0f, 10f, 1f, out _, out _);
            int other = WarpMath.NextMove(100, 101, false, true, 0f, 0f, 0.01f, 0f, 10f, 1f, out _, out _);
            int held = WarpMath.NextMove(100, 101, true, false, 0f, 0f, 0.01f, 0f, 10f, 1f, out _, out _);
            int tele = WarpMath.NextMove(100, 101, true, true, 0f, 0f, 0.8f, 0.8f, 10f, 0.1f, out dx, out dz);
            int nan = WarpMath.NextMove(100, 101, true, true, 0f, 0f, float.NaN, 0f, 10f, 1f, out _, out _);
            int dtLo = WarpMath.NextMove(100, 101, true, true, 0f, 0f, 0.01f, 0f, 0.5f, 1f, out _, out _);
            int dtHi = WarpMath.NextMove(100, 101, true, true, 0f, 0f, 0.01f, 0f, 250f, 1f, out _, out _);
            int edge = WarpMath.NextMove(100, 101, true, true, 0f, 0f, 1f, 0f, 249.9f, 1f, out _, out _);
            Check(gap == WarpMath.NextMoveNotConsecutive && other == WarpMath.NextMoveOtherPlayer && held == WarpMath.NextMoveHeld
                  && tele == WarpMath.NextMoveTooFar && dx == 0f && dz == 0f && nan == WarpMath.NextMoveTooFar
                  && dtLo == WarpMath.NextMoveBadDt && dtHi == WarpMath.NextMoveBadDt && edge == WarpMath.NextMoveOk,
                  "next position: not sent for frames not in a row, another player, a paused frame, a 1.13 m jump (even faded), NaN, or a frame time of 0.5 or 250 ms (native: open interval 1..250); 1 m in 249.9 ms passes");
            // Chaining: per-frame steps add up to the whole path (no gap, no double count).
            float[] xs = { 0f, 0.03f, 0.07f, 0.12f, 0.12f, 0.10f };
            float sum = 0f;
            for (int i = 1; i < xs.Length; i++) { WarpMath.NextMove(i - 1, i, true, true, xs[i - 1], 0f, xs[i], 0f, 8f, 1f, out dx, out _); sum += dx; }
            Check(Math.Abs(sum - 0.10f) < 1e-5f, "next position: steps chain to the full path (" + sum.ToString("F3") + " m of 0.100), including the stop and the step back");
        }
    }

    sealed class Seg
    {
        public string Name; public int Start, End; public bool FovFix; public float Lim; public int By;
        public int ReturnEnd = -1, BodyBack = -1, EnabledDuringReturn, Enabled, Checked, Gated, Bad, GeoChecked, GeoBad, GeoVPos, LimitViolations, ExtraViolations, ExtraChecked, AtLimit, RefusedAtLimit, Mode0;
        public int LagSeen = -2;
        public bool In(int f) { return f >= Start && f < End; }
    }

    const int CamGame = -1, CamPlain = 1, CamOther = 0;   // the camera's head-yaw sign; CamOther = follows the head only half way

    static void Run(bool freeLook, int cam, bool delayProbe = false)
    {
        float camSign = cam == CamOther ? 1f : cam;
        double al, s, kv, kp, err;
        var li = new LateInput();
        if (!li.Start(null, LiNative.BackendSynthetic)) { Console.WriteLine("LiStart failed: " + li.Reason); fails++; return; }
        li.FreeLook = freeLook;
        // delayProbe: the managed input delay is 30 ms (FillParams' floor for two start frames is on), the native one is 0
        // except for one extra probe build per frame (no other result of the run changes; only the probe is checked).
        if (delayProbe) li.InputDelayMs = 30f;
        long npX = 0, npY = 0, nmX = 0, nmY = 0, npPrevX = 0, npPrevY = 0, nmPrevX = 0, nmPrevY = 0, lqp; ulong evp;
        int probeAxes = 0, probeMixed = 0, probeBehind = 0;
        var rng = new Random(cam == CamGame ? 7 : cam == CamPlain ? 11 : 13);   _holdSeen = 0;   // a new LateInput per run: its hold counter starts at 0
        var g = new GameLook { valid = true, yaw = 100f, pitch = 5f, headValid = true, headYawMin = -LimFovFix, headYawMax = LimFovFix, headVMin = VMin, headVMax = VMax };
        float[] view = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 }, outView = new float[16];
        long srcX = 0, srcY = 0, pumpedX = 0, pumpedY = 0;
        double mult = 0.5; bool moving = true;
        int enabledFrames = 0, checkedFrames = 0, badFrames = 0, firstEnabled = -1, mode1Frames = 0;
        int adsFrame = 600, adsRecovered = -1, tsUnder = 0, pauseEvery = 37;
        double maxErr = 0;
        const int Frames = 2000;
        int ignoreStart = 900, ignoreEnd = 960;
        var segs = new[]
        {
            new Seg { Name = "A (firearm, FOVFix Look: head 1 frame late, limit 50)", Start = 960, End = 1160, FovFix = true, Lim = LimFovFix, By = -1 },
            new Seg { Name = "B (vanilla Look, limit 40, looking down)", Start = 1290, End = 1460, FovFix = false, Lim = LimVanilla, By = 1 },
        };
        int enabledDuringIgnore = 0, reasonNotOk = 0, headFillsAll = 0, gameDropped = 0, heldInLook = 0;
        int acctValidEnabled = 0, acctRun = 0, eligible = 0, eligibleMode1 = 0, firstMode1 = -1, firstAcct = -1, mode1AfterStall = -1, acctAfterStall = -1;
        var hd = new Head();
        bool wasResetting = false;

        int stallStart = 1560, stallEnd = 1620, wrongWay = 0;
        Func<int, Seg> segOf = ff => { foreach (var q in segs) if (q.In(ff)) return q; return null; };
        // free look: frames on which one mouse axis does not move at all (real mice do this all the time)
        Func<int, bool> dropX = ff => { var q = segOf(ff); return q != null && (ff - q.Start) % 5 == 2; };
        Func<int, bool> dropY = ff => { var q = segOf(ff); return q != null && (ff - q.Start) % 4 == 1; };
        Seg last = null;   // the segment whose key was released last (for the return checks)
        for (int f = 0; f < Frames; f++)
        {
            npPrevX = npX; npPrevY = npY; nmPrevX = nmX; nmPrevY = nmY;
            bool stalled = f >= stallStart && f < stallEnd;   // the source stops delivering while Unity still sees the mouse
            if (f == adsFrame) mult = 0.2;                 // aim down sights: multiplier changes at once
            if (f == ignoreStart) g.pitch = 8f;            // scripted: body pitch for the free-look segments
            bool ignore = f >= ignoreStart && f < ignoreEnd;   // the game ignores the mouse, no flag says so (dialog, scripted camera)
            Seg seg = segOf(f);
            bool key = seg != null;                            // free look key held
            foreach (var q in segs) if (f == q.End) { hd.resetLook = true; last = q; }   // key released: ResetLookDirection
            Seg lookSeg = seg ?? last;                         // whose Look implementation / limit is in force
            bool fov = lookSeg != null && lookSeg.FovFix; float lim = lookSeg != null ? lookSeg.Lim : LimFovFix;
            g.headYawMin = -lim; g.headYawMax = lim; g.lookPatched = fov;
            moving = (f % pauseEvery) < pauseEvery - 4;   // short pauses, as in real play
            int sx = 1, by = 0;
            if (key)
            {
                int fh = f - seg.Start;
                if (seg.FovFix) { sx = fh < 90 || (fh / 25) % 2 == 0 ? 1 : -1; by = -1; }   // run into the yaw limit, then back and forth; look up
                else if (fh < 60) { sx = (fh / 8) % 2 == 0 ? 1 : -1; by = 1; }              // near centre, looking down (v > 0)
                else if (fh < 100) { sx = (fh / 8) % 2 == 0 ? 1 : -1; by = -2; }            // back up (v < 0)
                else { sx = 1; by = 0; }                                                     // then into the yaw limit
            }
            bool zx = dropX(f), zy = dropY(f), zxNext = dropX(f + 1), zyNext = dropY(f + 1);

            // events that arrive before Unity's pump
            if (moving) for (int k = 0; k < 6; k++) { int dx = zx ? 0 : sx * rng.Next(-3, 9), dy = zy ? 0 : rng.Next(-4, 5) + by; if (!stalled) LiNative.LiDebugPush(dx, dy); srcX += dx; srcY += dy; }
            // Unity pumps: axis = everything not yet consumed
            float axisX = (float)((srcX - pumpedX) * AxisPerCount), axisY = (float)(-(srcY - pumpedY) * AxisPerCount);
            pumpedX = srcX; pumpedY = srcY;
            if (delayProbe) LiNative.LiTotals(out npX, out npY, out lqp, out evp);   // native totals at Unity's pump
            // events between the pump and the plugin's mark (FixedUpdate etc. run in between in the real game)
            int gapX = 0, gapY = 0;
            if (moving && f % 3 == 0 && !stalled) { gapX = zxNext ? 0 : sx * rng.Next(0, 4); gapY = zyNext ? 0 : rng.Next(-1, 2) + by; LiNative.LiDebugPush(gapX, gapY); srcX += gapX; srcY += gapY; }
            li.BeginFrame(axisX, axisY);
            if (delayProbe) LiNative.LiTotals(out nmX, out nmY, out lqp, out evp);   // native totals at this frame's mark

            // game Update: input combinations first (LookX / LookY before TurnX / TurnY), then Look, then Rotate
            float lookX = 0f, lookY = 0f;
            if (key)
            {
                if (axisX != 0f) { if (hd.pressX) lookX = (float)(LookSensX * axisX); else gameDropped++; hd.pressX = true; } else hd.pressX = false;
                if (axisY != 0f) { if (hd.pressY) lookY = (float)(-LookSensY * axisY); else gameDropped++; hd.pressY = true; } else hd.pressY = false;
            }
            else { hd.pressX = hd.pressY = false; }
                Look(hd, lookX, lookY, fov, lim);
            g.rotMult = (float)mult;
            if (!key && !ignore) { g.yaw = (g.yaw + (float)(axisX * mult)) % 360f; g.pitch = Math.Max(-90f, Math.Min(90f, g.pitch + (float)(-axisY * mult))); }
            g.mouseLook = hd.mlc; g.resettingLook = hd.resetting; g.freeLook = hd.mlc || hd.isLooking;
            g.headYaw = hd.shownH; g.headPitch = hd.shownX2;
            if (last != null && last.ReturnEnd < 0 && wasResetting && !hd.resetting) last.ReturnEnd = f;
            wasResetting = hd.resetting;
            li.ObserveGame(g, true);
            // render: main thread fills params, with the camera's world yaw (from what HeadRotation shows)
            var p = new LiParams();
            bool en = li.FillParams(ref p, cam == CamOther ? CamYaw(g.yaw, g.pitch, hd.shownX2, 0.5f * hd.shownH, false) : CamYaw(g.yaw, g.pitch, hd.shownX2, hd.shownH, cam == CamGame));
            if (en && li.Reason != "ok") reasonNotOk++;   // the plugin tests Reason == "ok" to show the warp as applied
            // Held (LateInput.HoldHead): warp on with a late turn of zero, the same picture as a refusal on the game's frame.
            bool held = en && li.HeadHoldFrames != _holdSeen; _holdSeen = li.HeadHoldFrames;
            if (en && li.LastFillWasHead && !held) headFillsAll++;
            if (f == 300 || f == 1050 || f == 1150 || f == 1330 || f == 1450 || f == 1999) Console.WriteLine("  [{0}] {1}", f, li.Status());
            // ... more mouse movement before the render thread gets to the warp ...
            int lateX = 0, lateY = 0;
            if (moving && !stalled) for (int k = 0; k < 3; k++) { int dx = zxNext ? 0 : sx * rng.Next(-2, 7), dy = zyNext ? 0 : rng.Next(-3, 4) + by; LiNative.LiDebugPush(dx, dy); srcX += dx; srcY += dy; lateX += dx; lateY += dy; }
            if (delayProbe)
            {
                LiNative.LiSetInputDelayMs(0f);   // FillParams handed 30 over once: every other build of the run stays at 0
                if (en && p.mode == 1 && li.LastFillWasHead && !stalled)
                {
                    // Delay 30 >= the age: the warp aims at the floor. An axis whose start is THIS frame (base = consumed at this
                    // frame's pump) must show exactly the counts from its pump to this frame's mark; an older floor would turn
                    // it back past the camera by the counts the game consumed (or dropped) in this frame.
                    var pd = p; LiResult rd; float[] od = new float[16];
                    LiNative.LiSetInputDelayMs(30f); LiBuildTargetViewExtra(ref pd, view, od, out rd); LiNative.LiSetInputDelayMs(0f);
                    if (rd.applied >= 0 && rd.ageMs < 25f)
                    {
                        bool nowX = p.baseCumX == npX && npX != npPrevX, nowY = p.baseCumY == npY && npY != npPrevY;
                        bool prevX = p.baseCumX == npPrevX && npX != npPrevX, prevY = p.baseCumY == npPrevY && npY != npPrevY;
                        if ((nowX && prevY) || (nowY && prevX)) probeMixed++;
                        if (nowX) { probeAxes++; if (rd.dx != nmX - p.baseCumX) probeBehind++; }
                        if (nowY) { probeAxes++; if (rd.dy != nmY - p.baseCumY) probeBehind++; }
                    }
                }
            }
            LiResult res;
            LiNative.LiBuildTargetView(ref p, view, outView, out res);

            // accounting bookkeeping (mirrors the designed hysteresis only to find the frames where mode 1 is expected)
            if (!li.AccountingValid) acctRun = 0;
            else if (en) { acctRun++; if (firstAcct < 0) firstAcct = f; if (f >= stallEnd && acctAfterStall < 0) acctAfterStall = f; }
            if (en && p.mode == 1) { if (firstMode1 < 0) firstMode1 = f; if (f >= stallEnd && mode1AfterStall < 0) mode1AfterStall = f; }

            if (stalled) { if ((res.yawDeg != 0 || res.pitchDeg != 0) && (f > stallStart || Math.Abs(res.yawDeg) > 0.1 || Math.Abs(res.pitchDeg) > 0.1)) { wrongWay++; Console.WriteLine("  stalled frame {0}: mode {1} warp ({2:F4},{3:F4}) counts ({4},{5})", f, p.mode, res.yawDeg, res.pitchDeg, res.dx, res.dy); } continue; }
            if (f >= stallEnd && f < stallEnd + 40) continue;   // resynchronising after the stall: not checked against truth
            if (en)
            {
                if (li.AccountingValid) acctValidEnabled++;
                if (acctRun > 240) { eligible++; if (p.mode == 1) eligibleMode1++; }
            }
            if (ignore && en && f > ignoreStart + 1 && (!held || res.yawDeg != 0f || res.pitchDeg != 0f)) enabledDuringIgnore++;   // held (no late turn shown) is as good as no warp here
            if (!key && last != null && f >= last.End && (last.ReturnEnd < 0 || f <= last.ReturnEnd) && en && !held) last.EnabledDuringReturn++;
            if (!key && last != null && last.ReturnEnd >= 0 && last.BodyBack < 0 && en && !li.LastFillWasHead) last.BodyBack = f;
            if (key)
            {
                float h = hd.shownH, x2 = hd.shownX2, v = LateInput.HeadVertical(h, x2, lim);
                bool nearLimit = Math.Abs(h) > lim - 1f;
                if (nearLimit) seg.AtLimit++;
                if (nearLimit && (!en || res.applied == -5 || held)) seg.RefusedAtLimit++;
                if (!en) continue;
                seg.Enabled++; enabledFrames++; if (held) heldInLook++;
                if (p.mode == 1) mode1Frames++; else seg.Mode0++;
                if (held) { } else if (seg.LagSeen == -2) seg.LagSeen = li.HeadLag; else if (seg.LagSeen != li.HeadLag) seg.LagSeen = -3;
                if (!li.LastFillWasHead && !held) { seg.Bad++; Console.WriteLine("  frame {0}: free look frame warped with the body model", f); continue; }
                if (!LateInput.HeadModel(g.pitch, h, float.IsNaN(v) ? 0f : v, lim, out al, out s, out kv, out kp, out err)) al = 1;
                if (res.applied == 1 && Math.Abs(h + camSign * res.yawDeg / al) > lim + 1e-3) { seg.LimitViolations++; Console.WriteLine("  frame {0}: warp shows head yaw {1:F3}, past the limit", f, h + camSign * res.yawDeg / al); }
                long unseenX = srcX - pumpedX, unseenY = srcY - pumpedY;   // what the single warp above saw (mode 1 truth)
                if (moving)
                {   // a presenter extra frame: more counts arrive, and maxDeltaDeg is scaled as presenter.cpp does (key 9 = 3, key 10 = 45)
                    for (int k = 0; k < 4; k++) { int dx = zxNext ? 0 : sx * rng.Next(0, 9), dy = zyNext ? 0 : by; LiNative.LiDebugPush(dx, dy); srcX += dx; srcY += dy; }
                    var pe = p;
                    if (pe.maxDeltaDeg > 0f) { float lm = Math.Min(pe.maxDeltaDeg * 3f, 45f); if (lm > pe.maxDeltaDeg) pe.maxDeltaDeg = lm; }
                    LiResult re; float[] outExtra = new float[16];
                    LiNative.LiBuildTargetView(ref pe, view, outExtra, out re);
                    if (re.applied == 1) { seg.ExtraChecked++; if (Math.Abs(h + camSign * re.yawDeg / al) > lim + 1e-3) { seg.ExtraViolations++; Console.WriteLine("  frame {0}: extra frame shows head yaw {1:F3}, past the limit", f, h + camSign * re.yawDeg / al); } }
                }
                if (held) { if (res.yawDeg != 0f || res.pitchDeg != 0f) { seg.Bad++; Console.WriteLine("  frame {0}: held free look frame turned ({1:F4},{2:F4})", f, res.yawDeg, res.pitchDeg); } continue; }
                if (res.applied != 1 || p.mode != 1) continue;   // the time-stamp mode is approximate by design; not compared
                // truth: where the GAME will put the head once these counts are in the next frame's axis. The Look combinations
                // are in KeysPressed after this frame only on an axis that moved this frame; otherwise the game drops the next
                // frame's movement on that axis. The internal values (hd.h, hd.v) already hold this frame's input; what the
                // camera shows (h, x2) is them (vanilla) or the values before this frame (FOVFix).
                float hT = hd.pressX ? (float)(hd.h - LookSensX * unseenX * AxisPerCount) : hd.h;
                float vT = hd.pressY ? (float)(hd.v + LookSensY * unseenY * AxisPerCount) : hd.v;
                bool clampedNow = Math.Abs(hd.h) >= lim || hd.v <= VMin || hd.v >= VMax;
                if (Math.Abs(hT) > lim || vT < VMin || vT > VMax || clampedNow || float.IsNaN(v)) continue;   // limit cases: covered by the limit checks
                double wantYaw = camSign * (hT - h) * al, wantPitch = (Shown(hT, vT, lim) - x2) * s;
                // Longer than maxDeltaDeg (the head-yaw room): lateinput.cpp refuses (-5); the older out\LateInput.dll this sim
                // loads (built 13:46, before the 15:58 source) clamps the vector instead. Either way not an exact case.
                if (Math.Sqrt(wantYaw * wantYaw + wantPitch * wantPitch) > p.maxDeltaDeg) continue;
                // geometric truth (independent of HeadModel): camera forward now vs once the head is at (hT, vT), through the
                // same camera chain the run feeds to FillParams
                double cy0, cp0, cy1, cp1;
                CamDir(g.yaw, g.pitch, x2, h, cam == CamGame, out cy0, out cp0); CamDir(g.yaw, g.pitch, Shown(hT, vT, lim), hT, cam == CamGame, out cy1, out cp1);
                double gy = LateInput.DeltaAngle((float)cy0, (float)cy1), gp = cp1 - cp0;
                double ge = Math.Max(Math.Abs(res.yawDeg - gy), Math.Abs(res.pitchDeg - gp)), gm = Math.Max(Math.Abs(gy), Math.Abs(gp));
                seg.GeoChecked++; if (v > 0f) seg.GeoVPos++;
                if (ge > 0.003 + (err + 0.05) * gm) { seg.GeoBad++; if (seg.GeoBad <= 3) Console.WriteLine("  geo frame {0}: v {1:F2} h {2:F2} err {3:F3} want ({4:F4},{5:F4}) got ({6:F4},{7:F4})", f, v, h, err, gy, gp, res.yawDeg, res.pitchDeg); }
                if (v > 0f || vT > 0f) continue;   // exact compare only where the shown pitch is linear in _vertical
                wantPitch = (vT - v) * s;
                double e = Math.Max(Math.Abs(res.yawDeg - wantYaw), Math.Abs(res.pitchDeg - wantPitch));
                seg.Checked++; maxErr = Math.Max(maxErr, e);
                if ((!hd.pressX && unseenX != 0) || (!hd.pressY && unseenY != 0)) seg.Gated++;
                if (e > 0.002 + 0.01 * Math.Max(Math.Abs(wantYaw), Math.Abs(wantPitch))) { seg.Bad++; if (seg.Bad <= 5) Console.WriteLine("  head frame {0}: mode {1} counts ({2},{3}) gate ({4},{5}) want ({6:F4},{7:F4}) got ({8:F4},{9:F4})", f, p.mode, res.dx, res.dy, hd.pressX, hd.pressY, wantYaw, wantPitch, res.yawDeg, res.pitchDeg); }
                continue;
            }
            if (en)
            {
                enabledFrames++; if (firstEnabled < 0) firstEnabled = f;
                if (f >= adsFrame && adsRecovered < 0) adsRecovered = f;
                if (p.mode == 1) mode1Frames++;
                if (held) { if (res.yawDeg != 0f || res.pitchDeg != 0f) { badFrames++; Console.WriteLine("  frame {0}: held frame outside free look turned ({1:F4},{2:F4})", f, res.yawDeg, res.pitchDeg); } continue; }
                if (li.LastFillWasHead) { badFrames++; Console.WriteLine("  frame {0}: body frame warped with the head model", f); continue; }
                // truth: everything the game has not consumed (gap + late), at the multiplier in force
                long wantX = srcX - pumpedX, wantY = srcY - pumpedY;
                double wantYaw = wantX * AxisPerCount * mult, wantPitch = wantY * AxisPerCount * mult;
                if (p.mode == 0) { wantYaw = lateX * AxisPerCount * mult; wantPitch = lateY * AxisPerCount * mult; if (gapX != 0 || gapY != 0) tsUnder++; }
                if (g.pitch + wantPitch > 90 || g.pitch + wantPitch < -90) continue;   // clamp case, covered by litest
                double e = Math.Max(Math.Abs(res.yawDeg - wantYaw), Math.Abs(res.pitchDeg - wantPitch));
                checkedFrames++; maxErr = Math.Max(maxErr, e);
                if (e > 0.002 + 0.01 * Math.Abs(wantYaw)) { badFrames++; if (badFrames <= 5) Console.WriteLine("  frame {0}: mode {1} counts ({2},{3}) want ({4:F4},{5:F4}) got ({6:F4},{7:F4})", f, p.mode, res.dx, res.dy, wantYaw, wantPitch, res.yawDeg, res.pitchDeg); }
            }
        }
        if (delayProbe)
        {
            li.Stop(); LiNative.LiSetInputDelayMs(0f);
            Console.WriteLine("  delay probe: {0} free-look axes starting at this frame checked, {1} frames with two start frames, {2} behind the camera", probeAxes, probeMixed, probeBehind);
            Check(probeAxes > 50 && probeMixed > 10 && probeBehind == 0,
                  "input delay 30 ms, free look with head lag 1 (two start frames): the delayed warp never starts before an axis's own start (" + probeBehind + " of " + probeAxes + " axes behind the camera, " + probeMixed + " frames with two start frames)");
            return;
        }
        Console.WriteLine("frames enabled {0}/{1}, first at {2}, mode-1 frames {3}, checked {4} body, max error {5:E2} deg; game dropped {6} axis movements in free look, LateInput saw {7} gated frames",
            enabledFrames, Frames, firstEnabled, mode1Frames, checkedFrames, maxErr, gameDropped, li.HeadGatedFrames);
        foreach (var q in segs)
            Console.WriteLine("segment {0}: warped {1} (time-stamp mode {2}), head lag used {3}, exact checks {4} (closed gate {5}, bad {6}), geometric checks {7} (v > 0: {8}, bad {9}), near the limit {10} (refused {11}), limit violations {12} + extra {13} of {14}, return ended {15}, warped during return {16}, body back {17}",
                q.Name, q.Enabled, q.Mode0, q.LagSeen == -3 ? "mixed" : q.LagSeen.ToString(), q.Checked, q.Gated, q.Bad, q.GeoChecked, q.GeoVPos, q.GeoBad, q.AtLimit, q.RefusedAtLimit, q.LimitViolations, q.ExtraViolations, q.ExtraChecked, q.ReturnEnd, q.EnabledDuringReturn, q.BodyBack);
        Console.WriteLine("accounting: valid on {0} of the checked warped frames; first valid {1}, first mode 1 {2}; after the stall valid again {3}, mode 1 again {4}; {5} of {6} frames past the 240-frame warm-up in mode 1; time-stamp frames that missed pump-to-mark counts: {7}",
            acctValidEnabled, firstAcct, firstMode1, acctAfterStall, mode1AfterStall, eligibleMode1, eligible, tsUnder);

        int headEnabledAll = 0; foreach (var q in segs) headEnabledAll += q.Enabled;
        if (cam == CamOther)
        {   // only what this run is for
            Check(headFillsAll == 0 && headEnabledAll - heldInLook == 0, "camera does not follow the head model: no free-look warp at all (" + headFillsAll + " head warps)");
            Check(li.CameraSign == 0, "camera does not follow the head model: no camera sign (camera sign " + li.CameraSign + ")");
            Check(badFrames == 0 && reasonNotOk == 0 && checkedFrames > 800, "camera does not follow the head model: body warps unaffected (bad " + badFrames + ", checked " + checkedFrames + ")");
            li.Stop();
            return;
        }
        if (cam == CamPlain)
        {
            Check(li.CameraSign == 1, "camera not mirrored: camera sign learned as +1 (" + li.CameraSign + ")");
            foreach (var q in segs)
            {
                Check(q.Enabled > 40 && q.Bad == 0 && q.GeoBad == 0 && q.GeoChecked > 20, "camera not mirrored, free look " + q.Name + ": warps match the camera (warped " + q.Enabled + ", exact " + q.Checked + ", geometric " + q.GeoChecked + ", bad " + q.Bad + " + " + q.GeoBad + ")");
                Check(q.LimitViolations == 0 && q.ExtraViolations == 0 && q.ExtraChecked > 20 && q.EnabledDuringReturn == 0, "camera not mirrored, free look " + q.Name + ": never past the head-yaw limit, no warp during the return");
            }
            Check(badFrames == 0 && reasonNotOk == 0, "camera not mirrored: body warps unaffected, Reason \"ok\" on warped frames (bad " + badFrames + ", not ok " + reasonNotOk + ")");
            li.Stop();
            return;
        }
        Check(firstEnabled > 0 && firstEnabled < 250, "calibration converges (first warp frame " + firstEnabled + ")");
        Check(badFrames == 0 && checkedFrames > 800, "late delta = unseen counts x true degrees per count on every checked frame");
        Check(Math.Abs(li.DegPerCountX - 0.05 * 0.2) < 1e-4 && Math.Abs(li.DegPerCountY - 0.05 * 0.2) < 1e-4, "degrees per count after ADS = 0.0100 (got " + li.DegPerCountX.ToString("F5") + ", " + li.DegPerCountY.ToString("F5") + ")");
        Check(adsRecovered >= 0 && adsRecovered - adsFrame <= 1, "ADS multiplier change costs no warp frames (enabled again at frame " + adsRecovered + ")");
        Check(enabledDuringIgnore == 0, "no late turn while the game ignores the mouse without saying so (" + enabledDuringIgnore + " frames)");
        Check(gameDropped > 60 && li.HeadGatedFrames > 60, "free look: the game's per-axis gate is exercised (game dropped " + gameDropped + " axis movements, LateInput saw " + li.HeadGatedFrames + " gated frames)");
        Check(Math.Abs(li.HeadDegPerAxisX - HeadX) < 1e-3 && Math.Abs(li.HeadDegPerAxisY - HeadY) < 1e-3, "free look: head degrees per axis unit learned (" + li.HeadDegPerAxisX.ToString("F4") + ", " + li.HeadDegPerAxisY.ToString("F4") + "; game " + HeadX + ", " + HeadY + ")");
        Check(li.CameraSign == -1, "free look: camera found to show the head yaw mirrored, as the game does (camera sign " + li.CameraSign + ")");
        Check(segs[0].LagSeen == 1 && segs[1].LagSeen == 0, "free look: head lag found from the data, 1 with FOVFix's Look and 0 with the vanilla one (" + segs[0].LagSeen + ", " + segs[1].LagSeen + ")");
        foreach (var q in segs)
        {
            Check(q.Enabled > 40 && q.Bad == 0 && q.GeoBad == 0 && q.GeoChecked > 20, "free look " + q.Name + ": warps match what the game will show (warped " + q.Enabled + ", exact " + q.Checked + " with closed gate " + q.Gated + ", geometric " + q.GeoChecked + " with v > 0 " + q.GeoVPos + ", bad " + q.Bad + " + " + q.GeoBad + ")");
            Check(q.LimitViolations == 0 && q.ExtraViolations == 0 && q.ExtraChecked > 20 && q.AtLimit > 5 && q.RefusedAtLimit > 0, "free look " + q.Name + ": never past the head-yaw limit, extra frames included (near the limit " + q.AtLimit + ", refused there " + q.RefusedAtLimit + ", extra frames " + q.ExtraChecked + ")");
            Check(q.ReturnEnd > q.End && q.EnabledDuringReturn == 0, "free look " + q.Name + ": no warp while the head returns to centre (return ended at frame " + q.ReturnEnd + ", warped frames " + q.EnabledDuringReturn + ")");
            Check(q.BodyBack > 0 && q.BodyBack - q.ReturnEnd <= 40, "free look " + q.Name + ": body warp resumes after the return (frame " + q.BodyBack + ")");
        }
        Check(segs[0].Checked > 30 && segs[0].Gated > 10 && segs[1].GeoVPos > 10, "free look: exact checks cover closed gates, geometric checks cover looking down (" + segs[0].Checked + ", " + segs[0].Gated + ", " + segs[1].GeoVPos + ")");
        Check(reasonNotOk == 0, "Reason is exactly \"ok\" on every warped frame, free look included (" + reasonNotOk + " frames otherwise)");
        // Accounting (mode 1). By design it is entered only after 240 warped frames with accounting valid (hysteresis against a
        // mode flip showing as a step), and left at once when accounting fails (the stall). So: accounting itself must hold
        // almost everywhere, mode 1 must be used on every frame past the warm-up, and the warm-up must take 240 warped frames.
        Check(acctValidEnabled > (checkedFrames + headEnabledAll) * 0.95, "accounting valid on most warped frames, free look included (" + acctValidEnabled + " of about " + (checkedFrames + headEnabledAll) + ")");
        Check(eligible > 700 && eligibleMode1 == eligible, "accounting mode used on every frame past its 240-frame warm-up (" + eligibleMode1 + " of " + eligible + ")");
        Check(firstMode1 > firstAcct && firstMode1 - firstAcct < 300 && mode1AfterStall > acctAfterStall && mode1AfterStall - acctAfterStall < 300,
              "accounting mode entered after its warm-up, and again after the stall (valid " + firstAcct + " -> mode 1 " + firstMode1 + "; after the stall " + acctAfterStall + " -> " + mode1AfterStall + ")");
        Check(wrongWay == 0, "source stalls for 60 frames while the game keeps turning: no warp after the first stalled frame, and that one under 0.1 deg (violations: " + wrongWay + ")");
        li.Stop();
    }

    // ---- remembered calibration (LiCalibrationStore + LateInput.UseSaved) ----
    // Body only, its own random stream, so the runs above are untouched. The game: yaw += axisX x mult x kTrue, pitch -= axisY x
    // mult x kTrue, Unity axis = counts x uTrue (Y negated). kTrue stands for what the saved "degrees per axis unit" holds
    // (EFT: the TurnX / TurnY binding sensitivity and the invert flags); mult for GetRotationMultiplier() (mouse / aiming /
    // optic sensitivity), read live by LateInput every frame, so a change of mult never needs a new calibration.
    sealed class BodyStats
    {
        public int FirstEnabled = -1, Enabled, Checked, Bad, BadBeforeDetect, Detect = -1, Drop = -1, FirstAfterDrop = -1, FirstMoving = -1, NotOk, Writes, WarpedWithSaved, WrongLagBeforeDrop, WrongLagAfterDrop;
        public double MaxErr; public string DropWhy = "";
    }

    static BodyStats RunBody(string name, LateInput li, int seed, int frames, double kTrue, double uTrue, int idleFirst, Func<int, double> multAt, LiCalibrationStore store, string key, int camLag = 0, bool steady = false,
                             Func<int, int> unityLossX = null, Func<int, float> dtAt = null, Func<int, int> fastAt = null, Func<int, int> stallMsAt = null,
                             Func<int, int> unityLossY = null, bool rareY = false)
    {
        // unityLossY: as unityLossX, for Y (counts Unity never reports, in the direction the mouse moved). rareY: the mouse hardly
        // moves vertically (a count or two on one frame in five), as in play: Y bursts between still moments stay too small for
        // the live axis-scale estimator, so a saved Y scale stands in for a long time.
        // camLag 1: the camera hands FillParams last frame's yaw (the rendered frame lags the input). steady: constant counts
        // per moving frame and no gaps, so the turn per frame never changes inside a burst (no lag evidence there).
        // unityLossX: X counts the source delivered before the pump that Unity never reports (raw input lost: hitch, queue
        // overflow); the game never turns for them. dtAt: Time.deltaTime handed in (null = not read, 0). fastAt: multiplier on
        // the pre-pump X counts (fast sweeps: hundreds of counts in one frame). stallMsAt: a real wall-clock stall before the
        // frame's mark (milliseconds), whatever dtAt says (Unity caps deltaTime at its Maximum Allowed Timestep).
        var st = new BodyStats();
        float prevYaw = 30f;
        var rng = new Random(seed);
        var g = new GameLook { valid = true, yaw = 30f, pitch = 3f, headValid = false };
        float[] view = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 }, outView = new float[16];
        long srcX = 0, srcY = 0, pumpedX = 0, pumpedY = 0;
        int writes0 = store != null ? store.Writes : 0;
        for (int f = 0; f < frames; f++)
        {
            double mult = multAt(f);
            bool moving = f >= idleFirst && (f % 37) < 33;
            if (moving && st.FirstMoving < 0) st.FirstMoving = f;
            int fast = fastAt != null ? fastAt(f) : 1;
            if (moving) for (int k = 0; k < 6; k++) { int dx = steady ? 2 : rng.Next(-3, 9) * fast, dy = steady ? 1 : rng.Next(-4, 5); if (rareY) dy = k == 0 && f % 5 == 0 ? (rng.Next(2) == 0 ? -2 : 2) : 0; if (k == 0 && unityLossY != null && unityLossY(f) > 0) dy = unityLossY(f) + 2; LiNative.LiDebugPush(dx, dy); srcX += dx; srcY += dy; }
            long lost = moving && unityLossX != null ? Math.Max(0, Math.Min(unityLossX(f), srcX - pumpedX)) : 0;
            long lostY = moving && unityLossY != null ? Math.Max(0, Math.Min(unityLossY(f), srcY - pumpedY)) : 0;   // (a loss frame moves up by loss + 2)
            float axisX = (float)((srcX - pumpedX - lost) * uTrue), axisY = (float)(-(srcY - pumpedY - lostY) * uTrue);
            pumpedX = srcX; pumpedY = srcY;
            int gapX = 0, gapY = 0;
            if (moving && !steady && f % 3 == 0) { gapX = rng.Next(0, 4); gapY = rng.Next(-1, 2); if (rareY) gapY = 0; LiNative.LiDebugPush(gapX, gapY); srcX += gapX; srcY += gapY; }
            if (stallMsAt != null && stallMsAt(f) > 0) System.Threading.Thread.Sleep(stallMsAt(f));
            li.BeginFrame(axisX, axisY);
            g.deltaTime = dtAt != null ? dtAt(f) : 0f;
            g.rotMult = (float)mult;
            g.yaw = (g.yaw + (float)(axisX * mult * kTrue)) % 360f;
            g.pitch = Math.Max(-90f, Math.Min(90f, g.pitch + (float)(-axisY * mult * kTrue)));
            li.ObserveGame(g, true);
            var p = new LiParams();
            bool en = li.FillParams(ref p, camLag == 1 ? prevYaw : g.yaw);
            prevYaw = g.yaw;
            bool saved = li.UsingSaved;
            if (st.Detect < 0 && li.SavedFailures > 0) st.Detect = f;
            if (st.Drop < 0 && li.SavedDrops > 0) { st.Drop = f; st.DropWhy = li.SavedState; }
            if (store != null) store.MaybeSave(li, key);
            if (en && li.Reason != "ok") st.NotOk++;
            if (f == idleFirst + 1 || f == idleFirst + 6 || f == frames - 1) Console.WriteLine("  [{0} {1}] {2}", name, f, li.Status().Split(new[] { " | free look" }, StringSplitOptions.None)[0]);
            int lateX = 0, lateY = 0;
            if (moving) for (int k = 0; k < 3; k++) { int dx = steady ? 2 : rng.Next(-2, 7), dy = steady ? 1 : rng.Next(-3, 4); if (rareY) dy = 0; LiNative.LiDebugPush(dx, dy); srcX += dx; srcY += dy; lateX += dx; lateY += dy; }
            LiResult res;
            LiNative.LiBuildTargetView(ref p, view, outView, out res);
            if (!en) continue;
            st.Enabled++; if (st.FirstEnabled < 0) st.FirstEnabled = f;
            if (st.Drop >= 0 && st.FirstAfterDrop < 0 && f > st.Drop) st.FirstAfterDrop = f;
            if (saved) st.WarpedWithSaved++;
            // A warp from a frame other than the one the camera shows is off by a whole frame's turn: with camLag 1 the truth
            // below (lag 0) does not apply, so count those instead. Before any drop they can only come from the saved lag.
            if (li.Lag != camLag) { if (st.Drop < 0) st.WrongLagBeforeDrop++; else st.WrongLagAfterDrop++; }
            if (camLag != 0) continue;
            // truth, as in Run: everything the game has not consumed (mode 1), or the late counts (mode 0), at the true scale
            double dpc = uTrue * mult * kTrue;
            double wantYaw = (srcX - pumpedX) * dpc, wantPitch = (srcY - pumpedY) * dpc;
            if (p.mode == 0) { wantYaw = lateX * dpc; wantPitch = lateY * dpc; }
            if (g.pitch + wantPitch > 90 || g.pitch + wantPitch < -90) continue;
            double e = Math.Max(Math.Abs(res.yawDeg - wantYaw), Math.Abs(res.pitchDeg - wantPitch));
            st.Checked++; st.MaxErr = Math.Max(st.MaxErr, e);
            if (e > 0.002 + 0.01 * Math.Abs(wantYaw))
            {
                st.Bad++; if (st.Detect < 0) st.BadBeforeDetect++;
                if (st.Bad <= 3) Console.WriteLine("  [{0}] frame {1}: mode {2} counts ({3},{4}) want ({5:F4},{6:F4}) got ({7:F4},{8:F4}) saved {9}", name, f, p.mode, res.dx, res.dy, wantYaw, wantPitch, res.yawDeg, res.pitchDeg, saved);
            }
        }
        st.Writes = store != null ? store.Writes - writes0 : 0;
        Console.WriteLine("{0}: warped {1}/{2}, first at {3} (mouse first moves at {4}), warped with saved values {5}, checked {6}, bad {7} ({8} before the first disagreement), max error {9:E2} deg; first disagreement {10}, dropped {11} ({12}), first warp after the drop {13}; file writes {14}; warps with the wrong lag before a drop {16} (after it, calibrating as without a file: {17}); saved state now: {15}",
            name, st.Enabled, frames, st.FirstEnabled, st.FirstMoving, st.WarpedWithSaved, st.Checked, st.Bad, st.BadBeforeDetect, st.MaxErr, st.Detect, st.Drop, st.DropWhy, st.FirstAfterDrop, st.Writes, li.SavedState, st.WrongLagBeforeDrop, st.WrongLagAfterDrop);
        return st;
    }

    // ---- low frame rate, in real time (the native age check reads the wall clock) ----
    // Pipeline per game frame n of length T: the mouse mark (BeginFrame, Unity has just pumped every count so far), the
    // game's turn and ObserveGame, FillParams at 0.7 T (OnRenderImage on the main thread), the frame's own warp on the
    // "render thread" 0.3 .. 0.9 T later (seeded jitter: warp age 1.0 .. 1.6 T), then presenter extra frames every 1/144 s
    // until the next frame's warp, with the presenter's own rules copied from native\presenter.cpp extraBody (age limit
    // max(maxAgeMs, min(3 x P, 250)), turn limit max(maxDeltaDeg, min(3 x maxDeltaDeg, 45)), P = EMA 0.2 of the game frame
    // period, no extra frames after a frame whose FillParams said no). Mouse counts arrive every 2 ms at the scripted speed.
    // Script (scheduled time): 0-1 s steady turn 180 deg/s, 1-1.25 s flick 600 deg/s, 1.25-2 s stop, 2-3 s 180 deg/s with a
    // 150 ms hitch inside the frame at 2.5 s (after its mark), 3-3.3 s still, 3.3-3.6 s focus lost, 3.6-4.5 s 180 deg/s.
    sealed class LowStats
    {
        public string Name; public double Fps; public int Frames, SteadyFrames, SteadyOff, Transitions, Warmup = 12, WarmupOff;
        public int SingleOld, SingleBig, ExtraOld, ExtraBig, ExtraApplied, Checked, Bad, FlickFrames, FlickSingleBig, FlickExtraBig, FlickOff;
        public int DipFrames, HitchFrame = -1, FirstAfterHitch = -1, FocusFirst = -1, FocusLast = -1, FocusWarped, FirstAfterFocus = -1, HitchFillRefused;
        public double MaxErr, MaxExtraAge, MaxAppliedDeg, MaxLimitDeg, FrameMs, AgeLimit, TurnLimit, MaxAvgMs, MaxScaleAvg = 1.0; public int Need, MinNeed = int.MaxValue; public string HitchReason = "";
    }

    static void WaitUntil(System.Diagnostics.Stopwatch sw, double ms)
    {
        while (sw.Elapsed.TotalMilliseconds < ms) System.Threading.Thread.SpinWait(20);
    }

    // dips: no script events; 90 fps with drops to 30 fps for 5 frames every 600 ms, steady 180 deg/s turn throughout.
    // hitchMs: the in-frame hitch at 2.5 s; dipFps / dipLen: the dips' slow frames (fps is then the base rate).
    static LowStats LowFpsRun(string name, double fps, bool adaptive, int seed, bool dips = false, double hitchMs = 150.0, double dipFps = 30.0, int dipLen = 5)
    {
        var st = new LowStats { Name = name, Fps = fps };
        var li = NewLi(); if (li == null) return st;
        // Calibrate fast (not real time), ending on an idle frame so no counts are left after the last mark.
        RunBody(name + "-calibrate", li, seed, 37 * 8 + 35, 1.0, AxisPerCount, 0, f => 0.5, null, null);
        if (!adaptive) { li.AdaptiveAge = false; li.ConsistentMs = 0f; li.ScaleMaxDelta = false; }
        const double mult = 0.5, kTrue = 1.0, dpc = AxisPerCount * mult * kTrue;   // 0.025 deg per count
        double T = 1000.0 / fps, endMs = dips ? 3000.0 : 4500.0;
        var rng = new Random(seed);
        var lenT = new System.Collections.Generic.List<double>();
        int dipLeft = 0; double nextDip = 400.0;
        var markT = new System.Collections.Generic.List<double>(); var fillT = new System.Collections.Generic.List<double>(); var warpT = new System.Collections.Generic.List<double>();
        for (double t = 0; t < endMs;)
        {
            int n = markT.Count; bool hitch = !dips && st.HitchFrame < 0 && t >= 2500.0;
            if (hitch) st.HitchFrame = n;
            double Tn = T;
            if (dips) { if (dipLeft == 0 && t >= nextDip) { dipLeft = dipLen; nextDip += 600.0; } Tn = dipLeft > 0 ? 1000.0 / dipFps : 1000.0 / fps; if (dipLeft > 0) { dipLeft--; st.DipFrames++; } }
            markT.Add(t); lenT.Add(Tn);
            double fill = t + 0.7 * Tn + (hitch ? hitchMs : 0.0);
            fillT.Add(fill); warpT.Add(fill + Tn * (0.3 + 0.6 * rng.NextDouble()));
            t += Tn + (hitch ? hitchMs : 0.0);
        }
        int frames = markT.Count; st.Frames = frames;
        Func<double, double> speed = t => dips ? 180 : t < 1000 ? 180 : t < 1250 ? 600 : t < 2000 ? 0 : t < 3000 ? 180 : t < 3600 ? 0 : 180;
        Func<double, bool> focus = t => dips || !(t >= 3300 && t < 3600);
        // events: 0 mouse (2 ms), 1 mark, 2 fill, 3 warp, 4 extra (1/144 s); sorted by time, then kind
        var ev = new System.Collections.Generic.List<(double t, int k, int n)>();
        for (double t = 0; t < markT[frames - 1] + 2 * T; t += 2.0) ev.Add((t, 0, 0));
        for (int n = 0; n < frames; n++) { ev.Add((markT[n], 1, n)); ev.Add((fillT[n], 2, n)); ev.Add((warpT[n], 3, n)); }
        for (double t = 0; t < markT[frames - 1] + 2 * T; t += 1000.0 / 144.0) ev.Add((t, 4, 0));
        ev.Sort((a, b) => a.t != b.t ? a.t.CompareTo(b.t) : a.k.CompareTo(b.k));

        var g = new GameLook { valid = true, yaw = 30f, pitch = 3f, headValid = false, rotMult = (float)mult, deltaTime = (float)(T / 1000.0) };
        float[] view = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 }, outView = new float[16];
        var pp = new LiParams[frames]; var ok = new bool[frames]; var warped = new bool[frames]; var reason = new string[frames]; var pumpedAt = new long[frames];
        long srcX = 0, pumped = 0; double carry = 0, P = 0, lastWarp = -1; int cur = -1;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var e in ev)
        {
            if (e.t > markT[frames - 1] + 1.7 * T) break;
            WaitUntil(sw, e.t);
            switch (e.k)
            {
                case 0:
                    {
                        // still while the focus is away (the game would not see the counts)
                        double c = (focus(e.t) ? speed(e.t) : 0.0) * 0.002 / dpc + carry;
                        int dx = (int)Math.Floor(c); carry = c - dx;
                        if (dx != 0) { LiNative.LiDebugPush(dx, 0); srcX += dx; }
                        break;
                    }
                case 1:
                    {
                        int n = e.n;
                        float axisX = (float)((srcX - pumped) * AxisPerCount);
                        pumped = srcX; pumpedAt[n] = srcX;
                        li.BeginFrame(axisX, 0f);
                        g.deltaTime = (float)(lenT[n] / 1000.0);
                        g.yaw = (g.yaw + (float)(axisX * mult * kTrue)) % 360f;
                        li.ObserveGame(g, focus(markT[n]));
                        break;
                    }
                case 2:
                    {
                        int n = e.n;
                        ok[n] = li.FillParams(ref pp[n], g.yaw);
                        reason[n] = li.Reason;
                        if (n == st.HitchFrame) { st.HitchReason = li.Reason; if (!ok[n]) st.HitchFillRefused = 1; }
                        if (ok[n] && li.Reason != "ok") st.Bad++;
                        if (n >= st.Warmup) { st.MaxAvgMs = Math.Max(st.MaxAvgMs, li.FrameMsAvg); st.MaxScaleAvg = Math.Max(st.MaxScaleAvg, li.FrameScaleAvg(li.LowFpsRefFps, li.LowFpsMaxScale)); st.MinNeed = Math.Min(st.MinNeed, li.NeedFrames); }
                        if (n == frames / 4) { st.FrameMs = li.FrameMs; st.AgeLimit = li.AgeLimitMs; st.TurnLimit = pp[n].maxDeltaDeg; st.Need = li.NeedFrames; }
                        break;
                    }
                case 3:
                    {
                        int n = e.n;
                        if (lastWarp >= 0) { double dt = e.t - lastWarp; if (dt < 1000) P = P > 0 ? P * 0.8 + dt * 0.2 : dt; }
                        lastWarp = e.t;
                        if (!ok[n]) { cur = -1; warped[n] = false; break; }   // shown unwarped (look-ahead: at the game's own view)
                        LiResult res; int code = SourceRule(LiNative.LiBuildTargetView(ref pp[n], view, outView, out res), res, pp[n]);
                        warped[n] = code >= 0;
                        bool flick = markT[n] >= 1000 && markT[n] < 1250;
                        if (code == -3) st.SingleOld++;
                        if (code == -5) { st.SingleBig++; if (flick) st.FlickSingleBig++; }
                        if (code == 1) LowTruth(st, res, (srcX - pumpedAt[n]) * dpc, pp[n].maxDeltaDeg);
                        cur = n;
                        break;
                    }
                case 4:
                    {
                        if (cur < 0) break;
                        LiParams lp = pp[cur];
                        if (lp.maxAgeMs > 0) { float lim = (float)Math.Min(3.0 * P, 250.0); if (lim > lp.maxAgeMs) lp.maxAgeMs = lim; }
                        if (lp.maxDeltaDeg > 0) { float lim = Math.Min(lp.maxDeltaDeg * 3f, 45f); if (lim > lp.maxDeltaDeg) lp.maxDeltaDeg = lim; }
                        LiResult res; int code = SourceRule(LiNative.LiBuildTargetView(ref lp, view, outView, out res), res, lp);
                        bool flick = markT[cur] >= 1000 && markT[cur] < 1250 + T;
                        if (code == -3) st.ExtraOld++;
                        if (code == -5) { st.ExtraBig++; if (flick) st.FlickExtraBig++; }
                        if (code >= 0) { st.ExtraApplied++; st.MaxExtraAge = Math.Max(st.MaxExtraAge, res.ageMs); }
                        if (code == 1) LowTruth(st, res, (srcX - pumpedAt[cur]) * dpc, lp.maxDeltaDeg);
                        break;
                    }
            }
        }
        // per-frame states
        int hf = st.HitchFrame;
        for (int n = 0; n < frames; n++)
        {
            bool foc = focus(markT[n]);
            if (!foc) { if (st.FocusFirst < 0) st.FocusFirst = n; st.FocusLast = n; if (ok[n]) st.FocusWarped++; }
            if (markT[n] >= 1000 && markT[n] < 1250) { st.FlickFrames++; if (!warped[n]) st.FlickOff++; }
            if (n > hf && st.FirstAfterHitch < 0 && warped[n]) st.FirstAfterHitch = n;
            if (st.FocusLast >= 0 && n > st.FocusLast && st.FirstAfterFocus < 0 && warped[n]) st.FirstAfterFocus = n;
        }
        // steady: past the warm-up, not the hitch frame and the 12 after it, not the focus loss and the 14 frames after it
        for (int n = 0; n < st.Warmup && n < frames; n++) if (!warped[n]) st.WarmupOff++;
        bool prevSteady = false, prevW = false;
        for (int n = st.Warmup; n < frames - 1; n++)
        {
            bool skip = (n >= hf && n <= hf + 12) || (st.FocusFirst >= 0 && n >= st.FocusFirst && n <= st.FocusLast + 14)
                        || (!dips && markT[n] >= 1000 - T && markT[n] < 1250 + 2 * T);   // the flick is judged on its own
            if (skip) { prevSteady = false; continue; }
            st.SteadyFrames++;
            if (!warped[n]) st.SteadyOff++;
            if (prevSteady && warped[n] != prevW) st.Transitions++;
            prevSteady = true; prevW = warped[n];
        }
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{0}: {1:F0} fps" + (st.DipFrames > 0 ? " with dips to " + dipFps.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " fps (" + st.DipFrames + " slow frames)" : "") + ", {2} frames (first " + st.Warmup + " not judged: from the calibration's microsecond frames to real time; not warped there " + st.WarmupOff + ") | frame time {3:F1} ms, age limit {4:F0} ms, turn limit {5:F1} deg, consistency needs {6} | steady frames {7}: not warped {8}, on/off changes {9} | " +
            "single warp refused: too old {10}, too large {11} (in the flick {12} of {13} frames) | extra frames applied {14}, refused too old {15}, too large {16} (flick {17}), oldest applied {18:F0} ms | " +
            "hitch frame {19}: {20}, first warped after it {21} | focus lost frames {22}..{23} (warped {24}), first warped after it {25} | checked {26}, bad {27}, max error {28:E2} deg, largest applied late turn {29:F1} deg (its limit {30:F1})",
            name, fps, frames, st.FrameMs, st.AgeLimit, st.TurnLimit, st.Need, st.SteadyFrames, st.SteadyOff, st.Transitions,
            st.SingleOld, st.SingleBig, st.FlickSingleBig, st.FlickFrames, st.ExtraApplied, st.ExtraOld, st.ExtraBig, st.FlickExtraBig, st.MaxExtraAge,
            hf, st.HitchFillRefused == 1 ? "refused (" + st.HitchReason + ")" : "warp allowed", st.FirstAfterHitch, st.FocusFirst, st.FocusLast, st.FocusWarped, st.FirstAfterFocus,
            st.Checked, st.Bad, st.MaxErr, st.MaxAppliedDeg, st.MaxLimitDeg));
        li.Stop();
        return st;
    }

    // lateinput.cpp as it stands REFUSES a late turn longer than maxDeltaDeg (code -5, "never a lurch"); the LateInput.dll
    // this test loads (lateinput\out, built before that change) still clamps it to the limit. The in-game FwNative.dll was
    // built after the change. So the source's rule is applied here on top of the DLL's answer (counts x degrees per count).
    static int SourceRule(int code, LiResult res, LiParams p)
    {
        if (code != 1 || !(p.maxDeltaDeg > 0f)) return code;
        double y = res.dx * (double)p.degPerCountX, q = res.dy * (double)p.degPerCountY;
        return Math.Sqrt(y * y + q * q) > p.maxDeltaDeg ? -5 : code;
    }

    static void LowTruth(LowStats st, LiResult res, double want, float limit)
    {
        double e = Math.Abs(res.yawDeg - want) + Math.Abs(res.pitchDeg);
        st.Checked++; st.MaxErr = Math.Max(st.MaxErr, e);
        if (e > 0.002 + 0.01 * Math.Abs(want)) { st.Bad++; if (st.Bad <= 3) Console.WriteLine("  [{0}] late turn {1:F3} deg, truth {2:F3}", st.Name, res.yawDeg, want); }
        double a = Math.Abs(res.yawDeg);
        if (a > st.MaxAppliedDeg) { st.MaxAppliedDeg = a; st.MaxLimitDeg = limit; }
        if (limit > 0 && a > limit + 1e-3) st.Bad++;   // never past the limit handed over
    }

    static void LowFpsRuns()
    {
        Console.WriteLine("-- low frame rate, real time (about 20 s): steady turn 180 deg/s, flick 600 deg/s, stop, 150 ms hitch, focus loss; old settings for comparison");
        foreach (double fps in new[] { 30.0, 20.0 })
        {
            string f = fps.ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
            LowStats o = LowFpsRun("lowfps-" + f + "-old", fps, false, 2100 + (int)fps);
            LowStats a = LowFpsRun("lowfps-" + f, fps, true, 2100 + (int)fps);
            Check(o.SteadyOff > 0, "low fps " + f + ", old fixed 50 ms limit: the problem is reproduced (steady frames not warped " + o.SteadyOff + " of " + o.SteadyFrames + ", on/off changes " + o.Transitions + ", single warp too old " + o.SingleOld + ")");
            Check(a.SteadyFrames > 30 && a.SteadyOff == 0 && a.Transitions == 0, "low fps " + f + ": no flicker, every steady frame warped (" + a.SteadyFrames + " steady frames, not warped " + a.SteadyOff + ", on/off changes " + a.Transitions + ", age limit " + a.AgeLimit.ToString("F0") + " ms)");
            Check(a.Checked > 200 && a.Bad == 0, "low fps " + f + ": every applied warp (game frame and extra frames) equals the unseen counts x degrees per count and stays inside its limit (checked " + a.Checked + ", bad " + a.Bad + ", max error " + a.MaxErr.ToString("E2") + ")");
            Check(a.HitchFillRefused == 1 && a.MaxExtraAge <= 150.0 + 1.0, "low fps " + f + ": 150 ms hitch: the stale frame is refused at once (" + a.HitchReason + "), no extra frame applied older than 150 ms (oldest " + a.MaxExtraAge.ToString("F0") + " ms)");
            Check(a.FirstAfterHitch >= 0 && a.FirstAfterHitch - a.HitchFrame <= 2, "low fps " + f + ": warp back on the frame after the hitch (hitch frame " + a.HitchFrame + ", first warped " + a.FirstAfterHitch + ")");
            Check(a.FocusWarped == 0 && a.FirstAfterFocus >= 0 && a.FirstAfterFocus - a.FocusLast <= Math.Max(1, a.Need) + 1,
                  "low fps " + f + ": focus loss stops the warp on its first frame; re-armed " + (a.FirstAfterFocus - a.FocusLast) + " frames after (needs " + a.Need + "; old settings: " + (o.FirstAfterFocus - o.FocusLast) + ")");
            // 600 deg/s: the game frame's own warp is 1.0 .. 1.6 frame times old = 20 .. 32 deg at 30 fps (limit 30 deg), 30 .. 48 deg
            // at 20 fps (limit 45 deg). A refused game frame shows the game's own view (a snap back for one frame).
            string flick = "game frames not warped " + a.FlickOff + " of " + a.FlickFrames + " (old settings " + o.FlickOff + "), extra frames held because the turn passed 45 deg " + a.FlickExtraBig + " (old " + o.FlickExtraBig + "), limit " + a.TurnLimit.ToString("F1") + " deg";
            if (fps >= 30.0) Check(a.FlickOff * 4 <= a.FlickFrames && a.FlickOff < o.FlickOff, "low fps " + f + ": 600 deg/s flick: at most a quarter of the game frames refused (" + flick + ")");
            else Check(a.FlickOff * 2 <= a.FlickFrames && a.FlickOff < o.FlickOff, "low fps " + f + ": 600 deg/s flick: most game frames warped, only the oldest ones past the limit refused (" + flick + ")");
        }
        // Sudden dips: 90 fps with 5 frames at 30 fps every 600 ms (the first slow frames come before the history knows them).
        LowStats od = LowFpsRun("lowfps-dips-old", 90.0, false, 2190, true);
        LowStats ad = LowFpsRun("lowfps-dips", 90.0, true, 2190, true);
        // The time already spent in the current frame does not raise the age limit (it cannot be told from an in-frame
        // hitch), so the FIRST slow frame of a sudden dip may still be refused: at most one frame per dip.
        int nDips = ad.DipFrames / 5;
        Check(ad.SteadyFrames > 150 && ad.SteadyOff <= nDips && ad.SteadyOff < od.SteadyOff && ad.Bad == 0, "dips 90 -> 30 fps: at most the first slow frame of a dip refused, every warp exact (" + ad.SteadyFrames + " frames, " + ad.DipFrames + " of them slow in " + nDips + " dips, not warped " + ad.SteadyOff + ", changes " + ad.Transitions + ", bad " + ad.Bad + "; old settings: not warped " + od.SteadyOff + ", changes " + od.Transitions + ")");
        // Hitches inside the frame below the 150 ms ceiling: the adaptive limit must not let them through.
        LowStats h60 = LowFpsRun("lowfps-60-hitch80", 60.0, true, 2260, false, 80.0);
        Check(h60.HitchFillRefused == 1 && h60.FirstAfterHitch >= 0 && h60.FirstAfterHitch - h60.HitchFrame <= 2,
              "60 fps, 80 ms hitch inside the frame: refused at once (" + h60.HitchReason + "), warp back " + (h60.FirstAfterHitch - h60.HitchFrame) + " frame(s) after; age limit " + h60.AgeLimit.ToString("F0") + " ms");
        LowStats h30 = LowFpsRun("lowfps-30-hitch110", 30.0, true, 2230, false, 110.0);
        Check(h30.HitchFillRefused == 1 && h30.FirstAfterHitch >= 0 && h30.FirstAfterHitch - h30.HitchFrame <= 2,
              "30 fps, 110 ms hitch inside the frame: refused at once (" + h30.HitchReason + "), warp back " + (h30.FirstAfterHitch - h30.HitchFrame) + " frame(s) after; age limit " + h30.AgeLimit.ToString("F0") + " ms");
        // High fps with a short stutter: look-ahead scale, movement fade and re-arm count must stay as before.
        LowStats s144 = LowFpsRun("lowfps-144-stutter", 144.0, true, 2344, true, 150.0, 1000.0 / 30.0, 2);
        Check(s144.MaxScaleAvg <= 1.0 && 1000.0 / s144.MaxAvgMs >= 60.0 && s144.MinNeed == 12,
              "144 fps with 2 frames of 30 ms every 600 ms: look-ahead scale stays 1 (max " + s144.MaxScaleAvg.ToString("F2") + "), movement fade stays 1 (lowest average fps " + (1000.0 / s144.MaxAvgMs).ToString("F0") + "), re-arm count stays 12 (lowest " + s144.MinNeed + "); held frame time for the age limit " + s144.FrameMs.ToString("F1") + " ms");
    }

    static LateInput NewLi()
    {
        var li = new LateInput();
        if (!li.Start(null, LiNative.BackendSynthetic)) { Console.WriteLine("LiStart failed: " + li.Reason); fails++; return null; }
        return li;
    }

    static void RememberRuns()
    {
        string dir = System.IO.Path.Combine(AppContext.BaseDirectory, "simcal");
        System.IO.Directory.CreateDirectory(dir);
        string good = System.IO.Path.Combine(dir, "learned.txt"), wrongK = System.IO.Path.Combine(dir, "wrong-deg-per-axis.txt"),
               wrongU = System.IO.Path.Combine(dir, "wrong-axis-per-count.txt"), corrupt = System.IO.Path.Combine(dir, "corrupt.txt");
        const string KeyA = "sim; mouse sensitivity 0.7; aiming sensitivity 0.5; invert x 0 y 0";
        Func<int, double> hip = f => 0.5;
        LiCalibration c; string why;

        Console.WriteLine("-- remembered calibration 1: learn from scratch, save");
        var li = NewLi(); if (li == null) return;
        var store = new LiCalibrationStore(good);
        bool existed = System.IO.File.Exists(good);
        var a = RunBody("learn", li, 101, 500, 1.0, AxisPerCount, 0, f => f < 250 ? 0.5 : 0.2, store, KeyA);   // ADS at 250
        li.Stop();
        bool parsed = LiCalibrationStore.TryParse(System.IO.File.ReadAllText(good), KeyA, out c, out why);
        Check(a.Writes == 1 && parsed && !System.IO.File.Exists(good + ".tmp"), "remember: learned values written once (" + a.Writes + " writes in 500 frames, ADS change included), atomically (" + (existed ? "replace" : "new file") + ", no temp file left), and read back (" + (why ?? "ok") + ")");
        Check(parsed && Math.Abs(c.DegPerAxisX - 1.0) < 0.02 && Math.Abs(c.DegPerAxisY + 1.0) < 0.02 && Math.Abs(c.AxisPerCountX - AxisPerCount) < 5e-4 && Math.Abs(c.AxisPerCountY + AxisPerCount) < 5e-4 && c.Lag == 0,
              "remember: saved values are the game's (deg/axis " + (parsed ? c.DegPerAxisX + ", " + c.DegPerAxisY + "; axis/count " + c.AxisPerCountX + ", " + c.AxisPerCountY + "; lag " + c.Lag : "-") + ")");
        Check(a.Bad == 0 && a.FirstEnabled > 60, "remember: the learning run itself calibrates as before (first warp " + a.FirstEnabled + ", bad " + a.Bad + ")");
        // a second write of the same text goes through File.Replace
        LiCalibrationStore.WriteAtomic(good, System.IO.File.ReadAllText(good));
        Check(LiCalibrationStore.TryParse(System.IO.File.ReadAllText(good), KeyA, out c, out why) && !System.IO.File.Exists(good + ".tmp"), "remember: rewrite over an existing file (replace) keeps it readable");

        Console.WriteLine("-- remembered calibration 2: fresh start with the saved values (mouse still for 20 frames, then moves; rotation multiplier 0.75 instead of the learning run's 0.5, ADS 0.3 at 300)");
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(good);
        bool loaded = store.Load(li, KeyA);
        Console.WriteLine("  load: " + store.LastMessage);
        var b = RunBody("saved", li, 202, 500, 1.0, AxisPerCount, 20, f => f < 300 ? 0.75 : 0.3, store, KeyA);   // rotation multiplier 1.5x the learning run's (sensitivity), then ADS
        li.Stop();
        Check(loaded && b.FirstEnabled >= 0 && b.FirstEnabled - b.FirstMoving <= 2, "remember: warps from the first moving frames (first warp " + b.FirstEnabled + ", mouse first moves at " + b.FirstMoving + "; learning from scratch took until " + a.FirstEnabled + ")");
        Check(b.Bad == 0 && b.Checked > 350 && b.NotOk == 0 && b.WarpedWithSaved > 0, "remember: every warp correct, saved-value warps included (checked " + b.Checked + ", with saved values " + b.WarpedWithSaved + ", bad " + b.Bad + ", Reason not \"ok\" " + b.NotOk + ")");
        Check(b.Drop < 0 && li.SavedState.StartsWith("confirmed") && b.Writes == 0, "remember: the game confirms the saved values and the file is not rewritten (" + li.SavedState + ", writes " + b.Writes + ")");
        // the key: other settings = file ignored
        var lk = NewLi(); if (lk == null) return;
        bool keyLoad = new LiCalibrationStore(good).Load(lk, "sim; mouse sensitivity 1.05; aiming sensitivity 0.5; invert x 0 y 0");
        lk.Stop();
        Check(!keyLoad && !lk.UsingSaved, "remember: file saved under other sensitivity settings is ignored");

        Console.WriteLine("-- remembered calibration 3: saved degrees per axis unit wrong (the game's sensitivity is 1.5x what was saved, same key)");
        LiCalibrationStore.WriteAtomic(wrongK, System.IO.File.ReadAllText(good));
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(wrongK);
        loaded = store.Load(li, KeyA);
        var w = RunBody("wrong-k", li, 303, 600, 1.5, AxisPerCount, 20, hip, store, KeyA);
        li.Stop();
        Check(loaded && w.Detect >= 0 && w.Drop >= 0 && w.Drop - w.FirstMoving <= 4, "wrong saved sensitivity: dropped within a few frames (first moving " + w.FirstMoving + ", first disagreement " + w.Detect + ", dropped " + w.Drop + ": " + w.DropWhy + ")");
        Check(w.Bad == 0, "wrong saved sensitivity: no warp off by more than the accuracy tolerance (bad " + w.Bad + ", of them before the first disagreement " + w.BadBeforeDetect + ", warped with saved values " + w.WarpedWithSaved + ")");
        Check(w.FirstAfterDrop > w.Drop && Math.Abs(li.DegPerCountX - AxisPerCount * 0.5 * 1.5) < 1e-4 && w.Writes == 1, "wrong saved sensitivity: relearned and warping again (from frame " + w.FirstAfterDrop + ", deg/count " + li.DegPerCountX.ToString("F5") + " = " + (AxisPerCount * 0.75).ToString("F5") + "), file corrected (" + w.Writes + " write)");

        Console.WriteLine("-- remembered calibration 4: saved axis units per count wrong (Unity's axis scale 1.5x what was saved)");
        LiCalibrationStore.WriteAtomic(wrongU, System.IO.File.ReadAllText(good));
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(wrongU);
        loaded = store.Load(li, KeyA);
        var u = RunBody("wrong-u", li, 404, 600, 1.0, AxisPerCount * 1.5, 20, hip, store, KeyA);
        li.Stop();
        Check(loaded && u.Detect >= 0 && u.Drop >= 0 && u.Detect - u.FirstMoving <= 4, "wrong saved axis scale: detected within a few frames (first moving " + u.FirstMoving + ", first disagreement " + u.Detect + ", dropped " + u.Drop + ": " + u.DropWhy + ")");
        Check(u.Bad - u.BadBeforeDetect == 0, "wrong saved axis scale: no warp off by more than the accuracy tolerance after the first disagreement (bad after " + (u.Bad - u.BadBeforeDetect) + ", before " + u.BadBeforeDetect + ")");
        Check(u.FirstAfterDrop > u.Drop && Math.Abs(li.DegPerCountX - AxisPerCount * 1.5 * 0.5) < 1e-4, "wrong saved axis scale: relearned and warping again (from frame " + u.FirstAfterDrop + ", deg/count " + li.DegPerCountX.ToString("F5") + ")");

        Console.WriteLine("-- remembered calibration 4b: saved camera lag wrong (file says lag 1, the camera shows this frame: lag 0)");
        string wrongL = System.IO.Path.Combine(dir, "wrong-lag.txt");
        LiCalibrationStore.WriteAtomic(wrongL, System.IO.File.ReadAllText(good).Replace("lag=0", "lag=1"));
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(wrongL);
        loaded = store.Load(li, KeyA);
        var lg = RunBody("wrong-lag", li, 606, 500, 1.0, AxisPerCount, 20, hip, store, KeyA);
        li.Stop();
        Check(loaded && lg.Drop >= 0 && lg.Drop - lg.FirstMoving <= 30 && lg.Bad == 0, "wrong saved lag: no wrong warp, dropped soon after the mouse moves (first moving " + lg.FirstMoving + ", dropped " + lg.Drop + ": " + lg.DropWhy + ", bad " + lg.Bad + ", warped with saved values " + lg.WarpedWithSaved + ")");
        Check(lg.FirstAfterDrop > lg.Drop && li.Lag == 0, "wrong saved lag: warping again with lag 0 (from frame " + lg.FirstAfterDrop + ", lag " + li.Lag + ")");

        // The opposite case: file says lag 0, the camera shows last frame (lag 1). Random movement, then steady movement (the
        // per-frame turn hardly changes, so the lag vote gets no evidence inside a burst).
        string lag0 = System.IO.Path.Combine(dir, "lag0-camera-lag1.txt");
        LiCalibrationStore.WriteAtomic(lag0, System.IO.File.ReadAllText(good));
        foreach (bool steady in new[] { false, true })
        {
            string nm = steady ? "lag0-file-lag1-cam-steady" : "lag0-file-lag1-cam";
            Console.WriteLine("-- remembered calibration 4c: saved lag 0, the camera lags (lag 1), " + (steady ? "steady" : "random") + " movement");
            LiCalibrationStore.WriteAtomic(lag0, System.IO.File.ReadAllText(good));
            li = NewLi(); if (li == null) return;
            store = new LiCalibrationStore(lag0);
            loaded = store.Load(li, KeyA);
            var l0 = RunBody(nm, li, steady ? 808 : 707, 500, 1.0, AxisPerCount, 20, hip, store, KeyA, 1, steady);
            li.Stop();
            Check(loaded && l0.WrongLagBeforeDrop == 0,
                  "saved lag 0, camera lag 1 (" + (steady ? "steady" : "random") + "): no warp with the saved lag (wrong-lag warps before a drop " + l0.WrongLagBeforeDrop + ", warped " + l0.Enabled + ", with saved values " + l0.WarpedWithSaved + ", dropped " + l0.Drop + ": " + l0.DropWhy + ")");
        }
        // For comparison only (no check): the same lag-1 camera with no file at all, i.e. the behaviour before saved values.
        foreach (bool steady in new[] { false, true })
        {
            li = NewLi(); if (li == null) return;
            RunBody(steady ? "nofile-lag1-cam-steady" : "nofile-lag1-cam", li, steady ? 808 : 707, 500, 1.0, AxisPerCount, 20, hip, null, KeyA, 1, steady);
            li.Stop();
        }
        // A correct saved lag 1 (camera lag 1) is confirmed by the frames and then used: warps start soon after the mouse moves.
        string lag1 = System.IO.Path.Combine(dir, "lag1-camera-lag1.txt");
        LiCalibrationStore.WriteAtomic(lag1, System.IO.File.ReadAllText(good).Replace("lag=0", "lag=1"));
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(lag1);
        loaded = store.Load(li, KeyA);
        var l1 = RunBody("lag1-file-lag1-cam", li, 909, 500, 1.0, AxisPerCount, 20, hip, store, KeyA, 1, false);
        li.Stop();
        Check(loaded && l1.Drop < 0 && l1.WrongLagBeforeDrop == 0 && l1.FirstEnabled >= 0 && l1.FirstEnabled - l1.FirstMoving <= 10,
              "saved lag 1, camera lag 1: confirmed and used (first warp " + l1.FirstEnabled + ", mouse first moves at " + l1.FirstMoving + ", wrong-lag warps " + l1.WrongLagBeforeDrop + ", dropped " + l1.Drop + ")");

        Console.WriteLine("-- remembered calibration 5: corrupted / unusable files");
        string ok = LiCalibrationStore.Format(new LiCalibration { DegPerAxisX = 1, DegPerAxisY = -1, AxisPerCountX = 0.05, AxisPerCountY = -0.05, Lag = 0, Key = KeyA });
        var bad = new[]
        {
            new[] { "garbage", "\u0001\u0002 not a calibration file at all" },
            new[] { "empty", "" },
            new[] { "truncated", ok.Substring(0, ok.Length / 2) },
            new[] { "other version", ok.Replace(" v1", " v2") },
            new[] { "NaN", ok.Replace("degPerAxisX=1", "degPerAxisX=NaN") },
            new[] { "absurd", ok.Replace("axisPerCountX=0.05", "axisPerCountX=1e9") },
            new[] { "zero", ok.Replace("degPerAxisY=-1", "degPerAxisY=0") },
            new[] { "lag 7", ok.Replace("lag=0", "lag=7") },
            new[] { "duplicate", ok + "lag=0\n" },
            new[] { "unknown field", ok + "extra=1\n" },
            new[] { "comma decimal", ok.Replace("axisPerCountX=0.05", "axisPerCountX=0,05") },
        };
        int rejected = 0; string list = "";
        foreach (var t in bad) { if (!LiCalibrationStore.TryParse(t[1], KeyA, out c, out why)) rejected++; else list += " " + t[0]; }
        bool okParses = LiCalibrationStore.TryParse(ok, KeyA, out c, out why), otherKey = LiCalibrationStore.TryParse(ok, "other", out c, out why);
        Check(rejected == bad.Length && okParses && !otherKey, "corrupt file: every broken variant rejected (" + rejected + " of " + bad.Length + (list.Length > 0 ? ", accepted:" + list : "") + "), a good one read, another key rejected");
        System.IO.File.WriteAllText(corrupt, ok.Substring(0, ok.Length - 30) + "\u0000\u0000garbage");
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(corrupt);
        loaded = store.Load(li, KeyA);
        Console.WriteLine("  load: " + store.LastMessage);
        var k = RunBody("corrupt", li, 505, 500, 1.0, AxisPerCount, 0, hip, store, KeyA);
        li.Stop();
        Check(!loaded && !li.UsingSaved && k.FirstEnabled > 60 && k.Bad == 0 && k.WarpedWithSaved == 0, "corrupt file: ignored, calibrates from scratch as before (first warp " + k.FirstEnabled + ", bad " + k.Bad + ")");
        Check(k.Writes == 1 && LiCalibrationStore.TryParse(System.IO.File.ReadAllText(corrupt), KeyA, out c, out why), "corrupt file: replaced by the newly learned values (" + k.Writes + " write, reads back: " + (why ?? "ok") + ")");

        // ---- the game log's case: a file written one session earlier was dropped on the next start ----
        // Causes found (see LateInput.cs, _kF and CheckSavedUnit): (1) the saved axis scale came from burst ratios, and a burst in
        // which Unity lost counts the source saw gives a ratio a little low (the file held x 0.024987 against y -0.025); (2) at
        // raid start a 1.5 s freeze lost input on one side, and the "add up" check then failed on three frames in a row = drop;
        // (3) after a drop the file was not rewritten as long as the relearned values were within 1 % of it, so the same file
        // was loaded and dropped again every session.
        Console.WriteLine("-- remembered calibration 6: learning while Unity loses one X count in each burst (about 0.1 %)");
        string lossy = System.IO.Path.Combine(dir, "lossy-learned.txt");
        if (System.IO.File.Exists(lossy)) System.IO.File.Delete(lossy);
        Func<int, int> losePerBurst = f => (f % 37) == 10 ? 1 : 0;   // one count per burst (bursts are 33 moving frames)
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(lossy);
        var ls = RunBody("lossy-learn", li, 1101, 600, 1.0, AxisPerCount, 0, hip, store, KeyA, 0, false, losePerBurst, f => 1f / 120f);
        li.Stop();
        Console.WriteLine("  (not checked: the 'bad' warps above are accounting-mode warps one lost count (0.025 deg) off until the next idle checkpoint; the accounting mode tolerates AccountingSlack = 2 counts, unchanged here)");
        bool lp = System.IO.File.Exists(lossy) && LiCalibrationStore.TryParse(System.IO.File.ReadAllText(lossy), KeyA, out c, out why);
        double relU = lp ? Math.Max(Math.Abs(c.AxisPerCountX / AxisPerCount - 1), Math.Abs(-c.AxisPerCountY / AxisPerCount - 1)) : 1;
        Check(lp && ls.Writes == 1 && relU < 1e-6, "lossy learning: the saved axis scale is exact although bursts lose counts (relative error " + relU.ToString("E2") + ", " + ls.Writes + " write; a burst ratio here is ~0.1 % low)");

        Console.WriteLine("-- remembered calibration 6b: restart with that file, 1.5 s freeze at frame 25 in which Unity loses 300 X counts the source saw");
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(lossy);
        loaded = store.Load(li, KeyA);
        var hz = RunBody("hitch", li, 1202, 500, 1.0, AxisPerCount, 20, hip, store, KeyA, 0, false, f => f == 25 ? 300 : 0, f => f == 25 ? 1.5f : 1f / 120f, f => f == 25 ? 40 : 1);
        li.Stop();
        Check(loaded && hz.Drop < 0 && li.SavedState.StartsWith("confirmed") && hz.Writes == 0 && hz.FirstEnabled - hz.FirstMoving <= 2,
              "hitch at start: saved values kept and confirmed, file not rewritten, warps from the first moving frames (state: " + li.SavedState + ", failures " + li.SavedFailures + ", writes " + hz.Writes + ", first warp " + hz.FirstEnabled + ", first moving " + hz.FirstMoving + ")");

        Console.WriteLine("-- remembered calibration 6b2: the same freeze, but Unity's deltaTime capped at 0.05 s (Maximum Allowed Timestep): only the wall clock shows it (a real 150 ms stall)");
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(lossy);
        loaded = store.Load(li, KeyA);
        var hc = RunBody("hitch-capped-dt", li, 1202, 500, 1.0, AxisPerCount, 20, hip, store, KeyA, 0, false, f => f == 25 ? 300 : 0, f => f == 25 ? 0.05f : 1f / 120f, f => f == 25 ? 40 : 1, f => f == 25 ? 150 : 0);
        li.Stop();
        Check(loaded && hc.Drop < 0 && li.SavedFailures == 0 && li.SavedState.StartsWith("confirmed") && hc.Writes == 0 && li.HitchFrames >= 1 && hc.FirstEnabled - hc.FirstMoving <= 2,
              "hitch with a capped deltaTime: seen on the wall clock (hitch frames " + li.HitchFrames + "), saved values kept and confirmed with no failure, file not rewritten (state: " + li.SavedState + ", failures " + li.SavedFailures + ", writes " + hc.Writes + ", first warp " + hc.FirstEnabled + ", first moving " + hc.FirstMoving + ")");

        Console.WriteLine("-- remembered calibration 6c: the old kind of file (axis scale 0.053 % low, as in the game log), fast sweeps of 300+ counts per frame");
        string oldFile = System.IO.Path.Combine(dir, "old-biased.txt");
        LiCalibrationStore.WriteAtomic(oldFile, LiCalibrationStore.Format(new LiCalibration { DegPerAxisX = 1, DegPerAxisY = -1, AxisPerCountX = AxisPerCount * (1 - 5.3e-4), AxisPerCountY = -AxisPerCount, Lag = 0, Key = KeyA }));
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(oldFile);
        loaded = store.Load(li, KeyA);
        var ob = RunBody("old-file", li, 1303, 600, 1.0, AxisPerCount, 20, hip, store, KeyA, 0, false, null, f => 1f / 120f, f => (f / 50) % 2 == 1 ? 12 : 1);
        li.Stop();
        bool op = LiCalibrationStore.TryParse(System.IO.File.ReadAllText(oldFile), KeyA, out c, out why);
        double relO = op ? Math.Abs(c.AxisPerCountX / AxisPerCount - 1) : 1;
        Check(loaded && op && ob.Writes >= 1 && relO < 1e-6 && ob.Bad - ob.BadBeforeDetect == 0,
              "old slightly-off file: replaced by the exact value in the same session (" + ob.Writes + " write(s), x now off by " + relO.ToString("E2") + "; dropped " + ob.Drop + " " + ob.DropWhy + ")");
        Console.WriteLine("-- remembered calibration 6d: the next start with the corrected file, same fast sweeps");
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(oldFile);
        loaded = store.Load(li, KeyA);
        var nx = RunBody("corrected-file", li, 1404, 600, 1.0, AxisPerCount, 20, hip, store, KeyA, 0, false, null, f => 1f / 120f, f => (f / 50) % 2 == 1 ? 12 : 1);
        li.Stop();
        Check(loaded && nx.Drop < 0 && li.SavedFailures == 0 && li.SavedState.StartsWith("confirmed") && nx.Writes == 0 && nx.FirstEnabled - nx.FirstMoving <= 2 && nx.Bad == 0,
              "corrected file survives the restart: confirmed, no failure, no rewrite, warps from the first moving frames (state: " + li.SavedState + ", first warp " + nx.FirstEnabled + ")");

        Console.WriteLine("-- remembered calibration 6e: stale axis scale that the whole-count test cannot see (saved = half the real one: every axis is a whole number of saved units)");
        string alias = System.IO.Path.Combine(dir, "alias-half.txt");
        LiCalibrationStore.WriteAtomic(alias, LiCalibrationStore.Format(new LiCalibration { DegPerAxisX = 1, DegPerAxisY = -1, AxisPerCountX = AxisPerCount * 0.5, AxisPerCountY = -AxisPerCount * 0.5, Lag = 0, Key = KeyA }));
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(alias);
        loaded = store.Load(li, KeyA);
        var al2 = RunBody("alias-half", li, 1505, 600, 1.0, AxisPerCount, 20, hip, store, KeyA, 0, false, null, f => 1f / 120f);
        li.Stop();
        Check(loaded && al2.Detect >= 0 && al2.Detect - al2.FirstMoving <= 4 && al2.Drop >= 0 && al2.Drop - al2.FirstMoving <= 40 && al2.Bad - al2.BadBeforeDetect == 0 && al2.BadBeforeDetect == 0,
              "stale half scale: detected at once, dropped within 40 frames, no wrong warp (first moving " + al2.FirstMoving + ", first disagreement " + al2.Detect + ", dropped " + al2.Drop + ": " + al2.DropWhy + ", bad " + al2.Bad + ")");

        // ---- the 11 Dec raid: a correct file, the mouse hardly moving vertically, and Unity losing Y input three times, a
        // while apart, with no hitch the wall clock or deltaTime would show. Each loss fails the "add up" check once; before,
        // the first one blocked every warp until the live Y scale was learned (about a minute in the raid) and the third
        // dropped the file (it was then relearned to the same value and saved again). Now a clean stretch of counts clears the
        // doubt, the strike count starts again, and the file stays.
        Console.WriteLine("-- remembered calibration 7: correct file, little vertical movement, Unity loses 10 Y counts at frames 150, 500 and 855 (no hitch)");
        string raid = System.IO.Path.Combine(dir, "raid-correct.txt");
        LiCalibrationStore.WriteAtomic(raid, System.IO.File.ReadAllText(good));
        Func<int, int> loseY = f => f == 150 || f == 500 || f == 855 ? 10 : 0;
        li = NewLi(); if (li == null) return;
        store = new LiCalibrationStore(raid);
        loaded = store.Load(li, KeyA);
        var rd = RunBody("raid-y-loss", li, 1606, 1200, 1.0, AxisPerCount, 20, hip, store, KeyA, 0, false, null, f => 1f / 120f, null, null, loseY, true);
        string rdState = li.SavedState; int rdFails = li.SavedFailures, rdRec = li.SavedRecoveries; string rdLast = li.SavedLastFailure;
        li.Stop();
        // (bad warps here are the lost counts themselves: a warp includes counts Unity never turned for until the next still
        // moment, with or without a file; the same run under the old rule has them too)
        Check(loaded && rd.Drop < 0 && rd.Writes == 0 && rdFails >= 1 && rdRec >= 1 && rdLast.Contains("does not add up"),
              "correct file, Y input lost 3 times: never dropped, no rewrite, doubt cleared " + rdRec + "x after clean stretches (failures " + rdFails + ", last: " + rdLast + ", state: " + rdState + ", warped " + rd.Enabled + " of 1200, with saved values " + rd.WarpedWithSaved + ", bad " + rd.Bad + ")");
        // the same run with the clean-stretch rule off (as before): the doubt stays, warps stop, the third loss drops the file
        li = NewLi(); if (li == null) return;
        li.SavedRecoverCounts = int.MaxValue;
        store = new LiCalibrationStore(raid);
        loaded = store.Load(li, KeyA);
        var rdOld = RunBody("raid-y-loss-old-rule", li, 1606, 1200, 1.0, AxisPerCount, 20, hip, store, KeyA, 0, false, null, f => 1f / 120f, null, null, loseY, true);
        li.Stop();
        Check(rdOld.Enabled < rd.Enabled && rd.Bad <= rdOld.Bad, "the old rule on the same run (reproduces the raid): warped " + rdOld.Enabled + " of 1200 against " + rd.Enabled + " now, dropped at " + rdOld.Drop + " (" + rdOld.DropWhy + "), bad " + rdOld.Bad + " against " + rd.Bad + " now");
    }

    // ---- the game's turn limit (sprint), modelled on the decompiled code ----
    // MovementState.ClampRotation: d = delta x GetRotationMultiplier() x StateSensitivity; |d| > RotationSpeedClamp -> scaled to it;
    // the excess is discarded. One Rotate per frame (InputManager.Update). FrameSweep 1.0.0: in sprint the limit is
    // RotationSpeedClamp x ReferenceFps x Time.deltaTime (float arithmetic as there).
    // State values as the game hands them to LateUpdate: entering a state (animator, after Update) shows the new values before
    // the game turns with them (from the next frame on); a re-entry with Universal Sensitivity installed shows the container's
    // StateSensitivity for one frame while the next turn uses 1 again (its ClampRotation prefix).
    sealed class SprintStats
    {
        public int Pauses, OldFails, Warped, Checked, OnLimited, Beyond, ExtraChecked, ExtraBeyond, Exact, ExactBad, LimitedGame, Refused, Pending, EntryWarps;
        public double MaxOver = double.NegativeInfinity, MaxAxisDev;
        // state-change runs: moving frames in a coming sprint / jump window (flag set, state not entered yet, or airborne), and
        // how many of them warped; warps shown cut to the turn limit (game frame / extra frames); the table check
        public int PendingMoving, WarpedInPending, ExtraInPending, Clamped, ExtraClamped, ThroughChanged, ThroughPending, TableMismatches;
        // lag 0, moving frames with a coming sprint / jump: the game-frame warp shown (0 if none) against the ideal, i.e. the game's
        // turn for the same counts cut to the limit it then applies (how much of the possible warp is shown, not just "warped")
        public double PendShown, PendIdeal;
        public double PendShare { get { return PendIdeal > 0 ? PendShown / PendIdeal : 0; } }
    }

    // sameFrame: the animator runs BEFORE the input delivery, so a state entry shows in LateUpdate only in the frame the game
    // first turns with it (the default, false: it shows one frame earlier). The sprint command (IsSprintEnabled) comes 3 frames
    // before the game turns with the sprint state. jump: a jump inside the segment (jump flag from the command one frame before
    // the Jump state turns, JumpPlayerState limit jumpCap for 30 frames, then JumpLanding with landCap for 10, then sprint again).
    // The mouse runs fast from 5 frames before the segment, so the entry frame has late counts worth more than the sprint limit.
    // State-change runs (KeepThroughStateChanges / ClampToTurnLimit): table = GameLook carries the per-state table (tableCap: the
    // sprint limit it claims, NaN = the true one); keep / clamp = the two settings; runUp = frames the sprint command comes
    // before the game turns with sprint (log: 10-19); jumpAt / air / land = jump start in the segment, Jump and JumpLanding
    // frames (log: whole jumps of 30-120 frames).
    sealed class ChangeOpts
    {
        public bool Table, Keep = true, Clamp = true, Forgive = true; public int RunUp = 3, JumpAt = 200, Air = 30, Land = 10; public float TableCap = float.NaN;
        // TableSens: the sprint sensitivity the table claims (the game turns with 0.9 / 1; 0.9 = no margin). Glitch: the
        // Universal-Sensitivity-style read of 0.8 on a re-entry. Us: Universal Sensitivity 1.1.0 as installed: the game turns
        // and LateUpdate reads StateSensitivity 1 everywhere and limit 99 in Jump / JumpLanding, the table keeps the
        // containers' values (live values ABOVE the table).
        public float TableSens = 0.8f; public bool Glitch = true, Us;
        // UsTable: the table as EftLook gives it when it sees Universal Sensitivity 1.1.0 (sensitivity 1, Jump / JumpLanding 99)
        public bool UsTable;
        // LogTable: the group minima come from EftLook.FillGroups fed with the table of the live raid log (0.6.5, 11 Dec:
        // ProneIdle limit 0..5 sens 0..0.33, ...; sprint container limit 10 = cap), Universal Sensitivity followed when UsTable.
        // PronePose: MovementContext.IsInPronePose as read (1 / 0, -1 not read). JumpSens / LandSens: StateSensitivity the game
        // turns with (and LateUpdate reads) in Jump / JumpLanding without Universal Sensitivity (1 = as before).
        public bool LogTable; public int PronePose; public float JumpSens = 1f, LandSens = 1f;
    }

    // The table of the live log: per EPlayerState lowest / highest limit and sensitivity (NaN = no container). "10 other states
    // limit 99 sens 1": the names are not in the log; Idle, Run, FallDown, Sidestep, ClimbOver, ClimbUp, VaultingFallDown,
    // VaultingLanding, BlindFire, Loot taken here (every one of them 99 / 1, so the minima do not depend on the pick).
    static void LogTable(out float[] clampLo, out float[] sensLo, out float[] sensHi)
    {
        clampLo = new float[256]; sensLo = new float[256]; sensHi = new float[256];
        for (int k = 0; k < 256; k++) clampLo[k] = sensLo[k] = sensHi[k] = float.NaN;
        float[] cl = clampLo, sl = sensLo, sh = sensHi;
        Action<int, float, float, float> set = (k, c, lo, hi) => { cl[k] = c; sl[k] = lo; sh[k] = hi; };
        set(2, 0f, 0f, 0.33f); set(3, 5f, 0.4f, 0.4f); set(5, 10f, 0.5f, 0.5f); set(6, 5f, 0.33f, 0.5f); set(8, 10f, 0.2f, 0.2f);
        set(9, 1f, 0.1f, 0.1f); set(17, 0f, 0f, 0f); set(18, 30f, 0.33f, 0.33f); set(19, 30f, 0.25f, 0.33f); set(21, 0.5f, 0.5f, 0.5f);
        set(22, 5f, 0.33f, 0.33f); set(23, 5f, 0.33f, 0.33f);
        foreach (int k in new[] { 1, 4, 7, 15, 24, 25, 26, 27, 28, 10 }) set(k, 99f, 1f, 1f);
    }

    static SprintStats SprintRun(string name, int fsMode, int camLag, float cap, float refFps, double dtBase, double dtJitter, int slowV, int fastV, int seed,
                                 bool sameFrame = false, bool jump = false, float jumpCap = 99f, float landCap = 99f, ChangeOpts co = null)
    {
        // fsMode 0: vanilla; 1: FrameSweep, settings read; -1: FrameSweep applies but LateInput is told it cannot read it.
        var st = new SprintStats();
        var li = NewLi(); if (li == null) return st;
        if (co == null) co = new ChangeOpts();
        li.KeepThroughStateChanges = co.Keep; li.ClampToTurnLimit = co.Clamp; li.ForgiveOneOddFrame = co.Forgive;
        var rng = new Random(seed);
        const double k = 1.0, mult = 0.5; double u = AxisPerCount;
        var g = new GameLook { valid = true, yaw = 30f, pitch = 3f, headValid = false };
        float[] view = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 }, outView = new float[16], outExtra = new float[16];
        long srcX = 0, srcY = 0, pumpedX = 0, pumpedY = 0;
        const int segStart = 400, segEnd = 800, frames = 900;
        float sensUsed = 1f;               // sprint StateSensitivity the game turns with (vanilla re-entries change it)
        float camPrev = g.yaw;
        // the previous frame's warps, judged once the game has turned the next frame
        bool wHave = false, eHave = false, wCut = false, wLow = false; double wY = 0, wP = 0, eY = 0, eP = 0, tPrevY = 0, tPrevP = 0; long wUnseenX = 0, wUnseenY = 0; int wMode = 0, wLateX = 0, wLateY = 0;
        int thrC0 = 0, thrP0 = 0;
        bool pJudge = false; double pShown = 0; long pCx = 0, pCy = 0;
        for (int f = 0; f < frames; f++)
        {
            double dt = dtBase * (1 + dtJitter * (2 * rng.NextDouble() - 1));
            // state the game turns with in frame f: 0 run, 1 sprint, 2 jump, 3 landing
            int jA = co.JumpAt, jL = co.JumpAt + co.Air, jE = co.JumpAt + co.Air + co.Land;
            Func<int, int> stateAt = ff => ff <= segStart || ff > segEnd ? 0 : jump && ff - segStart >= jA && ff - segStart < jL ? 2 : jump && ff - segStart >= jL && ff - segStart < jE ? 3 : 1;
            int sRot = stateAt(f), sRead = sameFrame ? stateAt(f) : stateAt(f + 1);
            bool sprintRot = sRot == 1, sprintRead = sRead == 1, inSeg = f >= segStart - 5 && f <= segEnd + 2;
            int phase = f - segStart;
            bool reEnter = sprintRead && phase % 100 == 67;                                // vanilla-style re-entry (after this turn): new value read now, turned with from the next frame on
            bool usGlitch = co.Glitch && sprintRead && phase % 100 == 17;                             // Universal Sensitivity re-entry: read 0.8, turns with sensUsed
            bool moving = inSeg ? (phase % 60) < 57 : f % 37 < 33;
            int v = (phase % 40) < 24 ? fastV : slowV;
            // mouse: before the pump, the pump, between pump and mark
            // new runs: the mouse keeps the segment's direction for the frame that judges the last segment warp (a reversal
            // right after a warp makes any late warp show more than the game then turns; not what these runs test)
            bool segMouse = inSeg || (co.Table && f <= segEnd + 4 && f >= segStart);
            if (moving) for (int q = 0; q < 6; q++) { int dx = segMouse ? v + rng.Next(0, 3) : rng.Next(-3, 9), dy = segMouse ? rng.Next(-1, 2) : rng.Next(-4, 5); LiNative.LiDebugPush(dx, dy); srcX += dx; srcY += dy; }
            float axisX = (float)((srcX - pumpedX) * u), axisY = (float)(-(srcY - pumpedY) * u);
            pumpedX = srcX; pumpedY = srcY;
            if (moving && f % 3 == 0) { int gx = inSeg ? v / 2 : rng.Next(0, 4), gy = rng.Next(-1, 2); LiNative.LiDebugPush(gx, gy); srcX += gx; srcY += gy; }
            li.BeginFrame(axisX, axisY);
            // the game turns (values in force at Rotate)
            Func<int, float> contOf = s => s == 1 ? cap : s == 2 ? jumpCap : s == 3 ? landCap : 99f;   // the containers' values
            Func<int, float> capOf = s => co.Us && (s == 2 || s == 3) ? 99f : contOf(s);
            Func<int, float> airSensOf = s => co.Us ? 1f : s == 2 ? co.JumpSens : s == 3 ? co.LandSens : 1f;   // 1 unless LogTable runs set them
            float sensRot = sprintRot && !co.Us ? sensUsed : airSensOf(sRot), capRot = capOf(sRot);
            bool fsRot = sprintRot && fsMode != 0;
            double aRot = fsRot ? (double)(capRot * (refFps * (float)dt)) : capRot;
            double dYaw = axisX * mult * k * sensRot, dPitch = -axisY * mult * k * sensRot, mg = Math.Sqrt(dYaw * dYaw + dPitch * dPitch);
            bool limitedNow = mg > aRot;
            if (limitedNow) { dYaw *= aRot / mg; dPitch *= aRot / mg; }
            if (inSeg && limitedNow) st.LimitedGame++;
            if (pJudge)
            {   // last frame's warp in a coming-state window against the ideal (the game's turn of those counts, cut to its limit now)
                double dpcI = u * mult * k * sensRot;
                st.PendShown += pShown; st.PendIdeal += Math.Min(Math.Sqrt((double)pCx * pCx + (double)pCy * pCy) * dpcI, aRot);
                pJudge = false;
            }
            // judge last frame's warps against what the game did now
            double tY = dYaw, tP = dPitch;
            if (camLag == 1) { tY += tPrevY; tP += tPrevP; }
            double tLen = Math.Sqrt(tY * tY + tP * tP);
            if (wHave)
            {
                double wl = Math.Sqrt(wY * wY + wP * wP);
                st.Checked++; if (limitedNow) st.OnLimited++;
                st.MaxOver = Math.Max(st.MaxOver, wl - tLen);
                if (wl > tLen + 0.002) { st.Beyond++; if (st.Beyond <= 3) Console.WriteLine("  [{0}] frame {1}: warp {2:F4} deg, the game then turned {3:F4} (limit {4:F4})", name, f - 1, wl, tLen, aRot); }
                if (camLag == 0 && !limitedNow && !wCut && !wLow)
                {   // exact, as in RunBody: what the game turns for the counts the warp saw, at the sensitivity it turns with now
                    // (not for a warp cut to the turn limit, or made with a lower candidate multiplier: those show less on purpose)
                    double dpc = u * mult * k * sensRot;
                    double wantY = (wMode == 1 ? wUnseenX : wLateX) * dpc, wantP = (wMode == 1 ? wUnseenY : wLateY) * dpc;
                    double e = Math.Max(Math.Abs(wY - wantY), Math.Abs(wP - wantP));
                    st.Exact++;
                    if (e > 0.002 + 0.01 * Math.Abs(wantY)) { st.ExactBad++; if (st.ExactBad <= 3) Console.WriteLine("  [{0}] frame {1}: mode {2} want ({3:F4},{4:F4}) got ({5:F4},{6:F4})", name, f - 1, wMode, wantY, wantP, wY, wP); }
                }
            }
            if (eHave)
            {
                double el = Math.Sqrt(eY * eY + eP * eP);
                st.ExtraChecked++;
                st.MaxOver = Math.Max(st.MaxOver, el - tLen);
                if (el > tLen + 0.002) { st.ExtraBeyond++; if (st.ExtraBeyond <= 3) Console.WriteLine("  [{0}] frame {1}: extra-frame warp {2:F4} deg, the game then turned {3:F4} (limit {4:F4})", name, f - 1, el, tLen, aRot); }
            }
            wHave = eHave = false;
            tPrevY = dYaw; tPrevP = dPitch;
            g.yaw = (g.yaw + (float)dYaw) % 360f; g.pitch = Math.Max(-90f, Math.Min(90f, g.pitch + (float)dPitch));
            if (reEnter) sensUsed = sensUsed == 1f ? 0.9f : 1f;   // the animator enters the state again after the game turned
            // what LateUpdate reads
            g.rotMult = (float)mult;
            g.stateSens = sprintRead && !co.Us ? (usGlitch ? 0.8f : sensUsed) : airSensOf(sRead);
            g.speedClamp = capOf(sRead);
            g.capMode = sprintRead ? fsMode : 0; g.capRefFps = refFps; g.deltaTime = (float)dt;
            g.stateName = sRead == 1 ? "SprintPlayerState" : sRead == 2 ? "JumpPlayerState" : sRead == 3 ? "JumpLandingState" : "RunPlayerState";
            // command flags as LateUpdate reads them (see GameLook.stateFlagsRead)
            g.stateFlagsRead = true;
            g.sprintState = sprintRead; g.jumpState = sRead == 2;
            g.sprintOn = f >= segStart - co.RunUp && f < segEnd;
            g.jumpSet = jump && phase >= jA - 1 && phase < jL - 1;
            bool pendingNow = (g.sprintOn && !g.sprintState) || g.jumpSet || g.jumpState;
            if (co.Table)
            {   // the table as EftLook builds it: sprint container sens 0.8 (Universal Sensitivity reads it) x SprintSensitivity 0.9 / 1
                float tc = float.IsNaN(co.TableCap) ? cap : co.TableCap;
                g.tableRead = true;
                g.sprintClampMin = tc; g.sprintSensMin = co.TableSens;
                g.airClampMin = Math.Min(jumpCap, landCap); g.airSensMin = 1f;
                g.groundClampMin = 99f; g.groundSensMin = 1f;
                g.fsState = fsMode == 0 ? 0 : fsMode == 1 ? 1 : -1; g.fsRefFps = fsMode == 1 ? refFps : 30f;
                g.curClampLo = g.curClampHi = sRead == 1 ? tc : contOf(sRead);
                g.curSensLo = sRead == 1 ? co.TableSens : 1f; g.curSensHi = 1f;
                g.stateId = sRead == 1 ? 5 : sRead == 2 ? 6 : sRead == 3 ? 23 : 4;   // Sprint / Jump / JumpLanding / Run
                if (co.UsTable) { g.sprintSensMin = g.airSensMin = g.groundSensMin = 1f; g.airClampMin = 99f; }   // EftLook.ReadTable with Universal Sensitivity seen
                if (co.LogTable)
                {   // the group minima as EftLook.ReadTable gives them for the live log's table (SprintSensitivity 1 here)
                    float[] tcl, tsl, tsh; LogTable(out tcl, out tsl, out tsh);
                    EftLook.FillGroups(g, tcl, tsl, 1f, co.UsTable);
                    g.pronePose = co.PronePose;
                    if (sRead == 2 || sRead == 3) { int n = sRead == 2 ? 6 : 23; g.curSensLo = tsl[n]; g.curSensHi = tsh[n]; }
                }
            }
            // the old test (before this change): read values only, vanilla limit only
            if (inSeg && moving && li.DegPerAxisStable)
            {
                double ox = axisX * mult * k * g.stateSens, oy = -axisY * mult * k * g.stateSens, om = Math.Sqrt(ox * ox + oy * oy);
                if (om > g.speedClamp) { ox *= g.speedClamp / om; oy *= g.speedClamp / om; }
                if (Math.Abs(dYaw - ox) > 0.01 + 0.03 * Math.Abs(ox) || Math.Abs(dPitch - oy) > 0.01 + 0.03 * Math.Abs(oy)) st.OldFails++;
            }
            li.ObserveGame(g, true);
            var p = new LiParams();
            bool en = li.FillParams(ref p, camLag == 1 ? camPrev : g.yaw);
            bool through = li.ThroughChangedFrames != thrC0 || li.ThroughPendingFrames != thrP0;
            thrC0 = li.ThroughChangedFrames; thrP0 = li.ThroughPendingFrames;
            camPrev = g.yaw;
            if (inSeg && li.Reason.StartsWith("game rotation does not follow")) st.Pauses++;
            if (inSeg && (li.Reason.StartsWith("turn limit: sprint starting") || li.Reason.StartsWith("turn limit: jumping"))) st.Pending++;
            if (inSeg && li.DegPerAxisStable) st.MaxAxisDev = Math.Max(st.MaxAxisDev, Math.Max(Math.Abs(li.DegPerAxisX - k), Math.Abs(li.DegPerAxisY + k)));
            if (f == segStart + 30 || f == segStart + 230) Console.WriteLine("  [{0} {1}] {2}", name, f, li.Status().Split(new[] { " | free look" }, StringSplitOptions.None)[0]);
            int lateX = 0, lateY = 0;
            if (moving) for (int q = 0; q < 3; q++) { int dx = segMouse ? v + rng.Next(0, 3) : rng.Next(-2, 7), dy = segMouse ? rng.Next(-1, 2) : rng.Next(-3, 4); LiNative.LiDebugPush(dx, dy); srcX += dx; srcY += dy; lateX += dx; lateY += dy; }
            LiResult res;
            LiNative.LiBuildTargetView(ref p, view, outView, out res);
            // lateinput.cpp REFUSES a late turn longer than maxDeltaDeg (-5); the older out\LateInput.dll this sim loads clamps it
            // instead. Judge what the game build shows: longer than the limit = no warp.
            // ClampToTurnLimit: a turn up to LiParams.reserved (when above maxDeltaDeg) is shown cut to maxDeltaDeg, by the new
            // lateinput.cpp and (it always cuts) by the older DLL alike; the judged warp is the cut one (res.yawDeg / pitchDeg).
            Func<LiParams, LiResult, double> rawLen = (pp, rr) => Math.Sqrt(Math.Pow(rr.dx * (double)pp.degPerCountX, 2) + Math.Pow(rr.dy * (double)pp.degPerCountY, 2));
            Func<LiParams, LiResult, bool> shown = (pp, rr) => rr.applied == 1 && (rawLen(pp, rr) <= pp.maxDeltaDeg + 1e-6 || (pp.reserved > pp.maxDeltaDeg && rawLen(pp, rr) <= pp.reserved));
            if (inSeg && moving && pendingNow) { st.PendingMoving++; if (en && shown(p, res)) st.WarpedInPending++; }
            pJudge = inSeg && moving && pendingNow && camLag == 0;
            if (pJudge)
            {
                pShown = en && shown(p, res) ? Math.Sqrt((double)res.yawDeg * res.yawDeg + (double)res.pitchDeg * res.pitchDeg) : 0;
                pCx = en && p.mode == 1 ? srcX - pumpedX : lateX; pCy = en && p.mode == 1 ? srcY - pumpedY : lateY;
            }
            if (en && inSeg)
            {
                if (shown(p, res) && sRot != stateAt(f + 1)) st.EntryWarps++;   // a warp on the last frame before a state change
                bool cut = shown(p, res) && rawLen(p, res) > p.maxDeltaDeg + 1e-6;
                if (cut) st.Clamped++;
                if (shown(p, res)) { st.Warped++; wHave = true; wY = res.yawDeg; wP = res.pitchDeg; wUnseenX = srcX - pumpedX; wUnseenY = srcY - pumpedY; wMode = p.mode; wLateX = lateX; wLateY = lateY; wCut = cut; wLow = through; }
                else if (res.applied != 0) st.Refused++;
                if (moving)
                {   // a presenter extra frame: more counts, maxDeltaDeg scaled as presenter.cpp does (key 9 = 3, key 10 = 45)
                    for (int q = 0; q < 4; q++) { int dx = v, dy = 0; LiNative.LiDebugPush(dx, dy); srcX += dx; srcY += dy; }
                    var pe = p;
                    if (pe.maxDeltaDeg > 0f) { float lm = Math.Min(pe.maxDeltaDeg * 3f, 45f); if (lm > pe.maxDeltaDeg) pe.maxDeltaDeg = lm; }
                    LiResult re; LiNative.LiBuildTargetView(ref pe, view, outExtra, out re);
                    if (shown(pe, re)) { eHave = true; eY = re.yawDeg; eP = re.pitchDeg; if (rawLen(pe, re) > pe.maxDeltaDeg + 1e-6) st.ExtraClamped++; if (pendingNow) st.ExtraInPending++; }
                }
            }
        }
        Console.WriteLine("{0}: segment frames {1} (game turn limited on {2}); rotation-test pauses {3} (the old test would have failed {4} frames); limited frames passed {5}, passed on previous values {6}; warps {7} (refused by the limit {8}), judged {9} (next frame limited {10}), beyond the game's turn {11} + extra frames {12} of {13}, largest excess {14:F4} deg; exact checks {15}, bad {16}; deg/axis max deviation {17:E2}{18}",
            name, segEnd - segStart + 3, st.LimitedGame, st.Pauses, st.OldFails, li.LimitedFrames, li.PrevValueFrames, st.Warped, st.Refused, st.Checked, st.OnLimited, st.Beyond, st.ExtraBeyond, st.ExtraChecked, st.MaxOver, st.Exact, st.ExactBad, st.MaxAxisDev,
            li.LastMiss.Length > 0 ? "; last miss: " + li.LastMiss : "");
        Console.WriteLine("  {0}: refused for a coming sprint / jump {1} (LateInput counted {2}), warps on the last frame before a state change {3}", name, st.Pending, li.PendingStateFrames, st.EntryWarps);
        st.ThroughChanged = li.ThroughChangedFrames; st.ThroughPending = li.ThroughPendingFrames; st.TableMismatches = li.TableMismatches;
        Console.WriteLine("  {0}: moving frames with a coming sprint / jump {1}, warped {2} (extra frames {9}), shown {10:P0} of the possible late turn there; warped through changed values {3}, through a coming state {4}; cut to the turn limit {5} + extra frames {6}; table mismatches {7}{8}",
            name, st.PendingMoving, st.WarpedInPending, st.ThroughChanged, st.ThroughPending, st.Clamped, st.ExtraClamped, st.TableMismatches, li.TableMismatch.Length > 0 ? " (" + li.TableMismatch + ")" : "", st.ExtraInPending, st.PendShare);
        li.Stop();
        return st;
    }

    static void SprintRuns()
    {
        // Sprint limit 2 deg (vanilla, per frame; the real value is animator data, read live in game), 0.025 deg per count:
        // 80 counts per frame. Fast phases ~150 counts per frame (the mouse outruns the limit), slow ~50.
        Console.WriteLine("-- turn limit 1: vanilla sprint limit 2 deg per frame, 120 fps, mouse outruns it; state entry and re-entries (vanilla and Universal Sensitivity style)");
        var a = SprintRun("sprint-vanilla", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 2101);
        Check(a.LimitedGame > 100 && a.Pauses == 0 && a.OldFails > 0, "vanilla sprint: no rotation-test pause although the limit cut " + a.LimitedGame + " turns (the old test: " + a.OldFails + " failed frames)");
        Check(a.MaxAxisDev < 1e-3, "vanilla sprint: degrees per axis unit unaffected by limited turns (max deviation " + a.MaxAxisDev.ToString("E2") + ")");
        Check(a.Beyond == 0 && a.ExtraBeyond == 0 && a.Checked > 50 && a.ExtraChecked > 50 && a.ExactBad == 0 && a.Exact > 30,
              "vanilla sprint: no late warp beyond what the game then turns, extra frames included (tolerance 0.002 deg; judged " + a.Checked + " + " + a.ExtraChecked + ", largest excess " + a.MaxOver.ToString("F4") + " deg), unlimited ones exact (" + a.Exact + ")");

        Console.WriteLine("-- turn limit 2: FrameSweep 1.0.0 (Reference FPS 60) at ~144 fps, frame time +-15 %: limit 2 x 60 x dt = ~0.83 deg per frame");
        var b = SprintRun("sprint-framesweep", 1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 8, 2202);
        Check(b.LimitedGame > 100 && b.Pauses == 0 && b.OldFails > 0, "FrameSweep sprint: no rotation-test pause although its limit cut " + b.LimitedGame + " turns (the old test: " + b.OldFails + " failed frames)");
        Check(b.MaxAxisDev < 1e-3, "FrameSweep sprint: degrees per axis unit unaffected (max deviation " + b.MaxAxisDev.ToString("E2") + ")");
        Check(b.Beyond == 0 && b.ExtraBeyond == 0 && b.Checked > 20 && b.ExtraChecked > 50 && b.ExactBad == 0,
              "FrameSweep sprint: no late warp beyond what the game then turns, extra frames included (judged " + b.Checked + " + " + b.ExtraChecked + ", largest excess " + b.MaxOver.ToString("F4") + " deg)");

        Console.WriteLine("-- turn limit 3: FrameSweep present but unreadable (LateInput told capMode -1): limit found from the data, refused as before");
        var c = SprintRun("sprint-framesweep-unknown", -1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 8, 2303);
        Check(c.MaxAxisDev < 1e-3 && c.Beyond == 0 && c.ExtraBeyond == 0, "FrameSweep unreadable: estimators unaffected, no warp beyond the game's turn (deviation " + c.MaxAxisDev.ToString("E2") + ", judged " + c.Checked + " + " + c.ExtraChecked + ", pauses " + c.Pauses + ")");

        Console.WriteLine("-- turn limit 4: vanilla sprint, the camera one frame behind (lag 1)");
        var d = SprintRun("sprint-vanilla-lag1", 0, 1, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 2404);
        Check(d.Pauses == 0 && d.Beyond == 0 && d.ExtraBeyond == 0 && d.Checked + d.ExtraChecked > 50, "lag 1 sprint: no pause, no warp beyond the game's turn over both frames (judged " + d.Checked + " + " + d.ExtraChecked + ")");

        // The other update order (review): the animator runs before the input delivery, so LateUpdate shows the sprint / jump /
        // landing state only in the frame the game first turns with it. The entry frame's warp would be limited by the previous
        // state's limit (99 deg) while the next turn gets the new one. Tight limits here so that the late counts alone outrun
        // them (vanilla sprint 1 deg, jump 0.6, landing 0.8; FrameSweep sprint 2 x 60 x dt ~ 0.83 at 144 fps).
        Console.WriteLine("-- turn limit 5: state shown only in the frame the game turns with it, vanilla sprint 1 deg + jump 0.6 / landing 0.8, fast mouse into the entry");
        var e = SprintRun("sprint-vanilla-sameframe", 0, 0, 1f, 60f, 1.0 / 120, 0.0, 5, 16, 2505, true, true, 0.6f, 0.8f);
        Check(e.Beyond == 0 && e.ExtraBeyond == 0 && e.Pending > 0 && e.Checked + e.ExtraChecked > 20 && e.MaxAxisDev < 1e-3,
              "same-frame order, vanilla sprint + jump: no late warp beyond the game's turn, extra frames included (tolerance 0.002 deg; judged " + e.Checked + " + " + e.ExtraChecked + ", largest excess " + e.MaxOver.ToString("F4") + " deg; refused for a coming sprint / jump " + e.Pending + ", warps on a last frame before a state change " + e.EntryWarps + ")");
        Console.WriteLine("-- turn limit 6: same order, FrameSweep sprint (Reference FPS 60, ~144 fps) + jump");
        var h = SprintRun("sprint-framesweep-sameframe", 1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 16, 2606, true, true, 0.3f, 0.4f);
        Check(h.Beyond == 0 && h.ExtraBeyond == 0 && h.Pending > 0 && h.Checked + h.ExtraChecked > 20 && h.MaxAxisDev < 1e-3,
              "same-frame order, FrameSweep sprint + jump: no late warp beyond the game's turn (judged " + h.Checked + " + " + h.ExtraChecked + ", largest excess " + h.MaxOver.ToString("F4") + " deg; refused " + h.Pending + ")");
        StateChangeRuns();
    }

    // ---- Keep warping through state changes / cut large flicks to the turn limit (raid log, 11 Dec: 33 sprint run-ups of
    // 10-19 frames and ~19 jumps of 25-124 frames with no warp, 48 one-frame "values changed" pauses) ----
    static void StateChangeRuns()
    {
        // Each case twice: both settings off (today: the pause) and on, the game identical (same seed).
        Func<string, int, int, float, float, double, double, int, int, int, bool, bool, float, float, ChangeOpts, SprintStats> run = SprintRun;
        Action<string, SprintStats, SprintStats> both = (what, off, on) =>
        {
            Check(off.Pending > 0 && off.WarpedInPending == 0 && off.Beyond == 0 && off.ExtraBeyond == 0,
                  what + ", settings off: the old pause is reproduced (refused for a coming sprint / jump " + off.Pending + ", warped " + off.WarpedInPending + " of " + off.PendingMoving + " moving frames there)");
            // lag 1: the game frame's own late turn also holds this frame's turn and is over its share of the limit there, so the
            // game frame stays unwarped as before; only the presenter's extra frames (larger share) gain
            bool lag1 = what.Contains("lag 1");
            if (lag1)
                Check(on.Pending == 0 && on.PendingMoving > 10 && on.ExtraInPending * 10 >= on.PendingMoving * 6,
                      what + ": no longer refused for the coming state, but only the extra frames warp there (game frame " + on.WarpedInPending + ", extra frames " + on.ExtraInPending + " of " + on.PendingMoving + " moving frames; off: " + off.ExtraInPending + "): the single warp is not improved with lag 1");
            else
                Check(on.Pending == 0 && on.PendingMoving > 10 && on.WarpedInPending * 10 >= on.PendingMoving * 8,
                      what + ": warps through it (warped " + on.WarpedInPending + " of " + on.PendingMoving + " moving frames with a coming sprint / jump, shown " + on.PendShare.ToString("P0") + " of the possible late turn there (off: " + off.PendShare.ToString("P0") + "), none refused for it; through changed values " + on.ThroughChanged + ", through a coming state " + on.ThroughPending + ")");
            Check(on.Beyond == 0 && on.ExtraBeyond == 0 && on.Checked + on.ExtraChecked > 100 && on.MaxAxisDev < 1e-3 && on.TableMismatches == 0,
                  what + ": never beyond what the game then turns, extra frames included (tolerance 0.002 deg; judged " + on.Checked + " + " + on.ExtraChecked + ", largest excess " + on.MaxOver.ToString("F4") + " deg; cut to the limit " + on.Clamped + " + " + on.ExtraClamped + ")");
        };
        // Off-state proof: the six turn-limit runs above with both settings off give exactly the numbers they gave before this
        // change (game-frame warps / refused by the limit, refused for a coming sprint / jump), measured on 11 Dec.
        // (Forgive one odd frame off as well: it came later, and with it on the unreadable-FrameSweep run tries a few more warps,
        // which the limit refuses, so its refused count differs from the 11 Dec number.)
        var offOld = new ChangeOpts { Keep = false, Clamp = false, Forgive = false };
        var o1 = SprintRun("sprint-vanilla-off", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 2101, co: offOld);
        var o2 = SprintRun("sprint-framesweep-off", 1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 8, 2202, co: offOld);
        var o3 = SprintRun("sprint-framesweep-unknown-off", -1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 8, 2303, co: offOld);
        var o4 = SprintRun("sprint-vanilla-lag1-off", 0, 1, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 2404, co: offOld);
        var o5 = SprintRun("sprint-vanilla-sameframe-off", 0, 0, 1f, 60f, 1.0 / 120, 0.0, 5, 16, 2505, true, true, 0.6f, 0.8f, offOld);
        var o6 = SprintRun("sprint-framesweep-sameframe-off", 1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 16, 2606, true, true, 0.3f, 0.4f, offOld);
        Func<SprintStats, int, int, int, bool> was = (x, w, r, pd) => x.Warped == w && x.Refused == r && x.Pending == pd && x.Beyond == 0 && x.ExtraBeyond == 0;
        Check(was(o1, 152, 224, 3) && was(o2, 28, 348, 3) && was(o3, 2, 18, 3) && was(o4, 6, 108, 3) && was(o5, 4, 336, 45) && was(o6, 35, 306, 45),
              "both settings off: the six turn-limit runs give the numbers from before this change (warps / refused / refused for a coming state: " +
              o1.Warped + "/" + o1.Refused + "/" + o1.Pending + ", " + o2.Warped + "/" + o2.Refused + "/" + o2.Pending + ", " + o3.Warped + "/" + o3.Refused + "/" + o3.Pending + ", " +
              o4.Warped + "/" + o4.Refused + "/" + o4.Pending + ", " + o5.Warped + "/" + o5.Refused + "/" + o5.Pending + ", " + o6.Warped + "/" + o6.Refused + "/" + o6.Pending +
              "; before: 152/224/3, 28/348/3, 2/18/3, 6/108/3, 4/336/45, 35/306/45)");

        var off0 = new ChangeOpts { Table = true, Keep = false, Clamp = false, RunUp = 15, Air = 80, Land = 10 };
        var on0 = new ChangeOpts { Table = true, RunUp = 15, Air = 80, Land = 10 };

        Console.WriteLine("-- state changes 1: sprint run-up 15 frames, jump of 80 + landing 10 frames, vanilla sprint 2 deg / jump 0.6 / landing 0.8, 120 fps, state shown one frame before the game turns with it");
        both("sprint start + jump, vanilla", run("chg-vanilla-off", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 3101, false, true, 0.6f, 0.8f, off0),
                                             run("chg-vanilla-on", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 3101, false, true, 0.6f, 0.8f, on0));
        Console.WriteLine("-- state changes 2: same, but the state shows only in the frame the game turns with it");
        both("sprint start + jump, vanilla, same-frame order", run("chg-vanilla-same-off", 0, 0, 1f, 60f, 1.0 / 120, 0.0, 5, 16, 3202, true, true, 0.6f, 0.8f, off0),
                                                             run("chg-vanilla-same-on", 0, 0, 1f, 60f, 1.0 / 120, 0.0, 5, 16, 3202, true, true, 0.6f, 0.8f, on0));
        Console.WriteLine("-- state changes 3: FrameSweep sprint (Reference FPS 60) at ~144 fps +-15 %, same-frame order, jump 0.3 / landing 0.4");
        both("sprint start + jump, FrameSweep, same-frame order", run("chg-fs-same-off", 1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 16, 3303, true, true, 0.3f, 0.4f, off0),
                                                                run("chg-fs-same-on", 1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 16, 3303, true, true, 0.3f, 0.4f, on0));
        Console.WriteLine("-- state changes 4: FrameSweep present but unreadable, ~144 fps (Reference FPS assumed >= 30)");
        var u0 = run("chg-fs-unknown-on", -1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 16, 3404, false, true, 0.6f, 0.8f, on0);
        Check(u0.Beyond == 0 && u0.ExtraBeyond == 0 && u0.Pending == 0, "FrameSweep unreadable: never beyond the game's turn, no pause for a coming sprint / jump (judged " + u0.Checked + " + " + u0.ExtraChecked + ", warped " + u0.WarpedInPending + " of " + u0.PendingMoving + ")");
        // (lag 1 never warps over a frame whose own turn the limit cut, as before: a slower mouse here, ~0.75 deg per frame,
        // under the sprint limit 2 and the jump / landing limit 1.5)
        Console.WriteLine("-- state changes 5: camera one frame behind (lag 1), vanilla, same-frame order, mouse under the limits");
        both("sprint start + jump, lag 1", run("chg-lag1-off", 0, 1, 2f, 60f, 1.0 / 120, 0.0, 2, 4, 3505, true, true, 1.5f, 1.5f, off0),
                                         run("chg-lag1-on", 0, 1, 2f, 60f, 1.0 / 120, 0.0, 2, 4, 3505, true, true, 1.5f, 1.5f, on0));

        // A state change in the middle of a flick: the mouse runs at ~5 deg of late turn per frame from before the run-up
        // through the sprint entry and the jump, far over the sprint limit (2 deg) and the jump's (0.6).
        Console.WriteLine("-- state changes 6: state change mid-flick (late turn ~5 deg per frame, sprint limit 2, jump 0.6), vanilla, both orders");
        var f0 = run("chg-flick-off", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 60, 70, 3606, false, true, 0.6f, 0.8f, off0);
        var f1 = run("chg-flick-on", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 60, 70, 3606, false, true, 0.6f, 0.8f, on0);
        var f2 = run("chg-flick-same-on", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 60, 70, 3607, true, true, 0.6f, 0.8f, on0);
        Check(f1.Beyond == 0 && f1.ExtraBeyond == 0 && f2.Beyond == 0 && f2.ExtraBeyond == 0 && f1.Checked > 100 && f2.Checked > 100,
              "mid-flick state change: never beyond the game's turn, either order (judged " + f1.Checked + " + " + f1.ExtraChecked + " / " + f2.Checked + " + " + f2.ExtraChecked + ", largest excess " + Math.Max(f1.MaxOver, f2.MaxOver).ToString("F4") + " deg)");
        Check(f1.Clamped > 100 && f1.Warped > 2 * f0.Warped + 100 && f1.Pending == 0,
              "mid-flick: a late turn over the limit is shown cut to it instead of not at all (game-frame warps " + f1.Warped + " against " + f0.Warped + " with both settings off; cut " + f1.Clamped + " + extra frames " + f1.ExtraClamped + ")");

        // A flick in a state with no tight limit (limit 99): ~30 deg per frame, late turn ~16-20 deg, over the general limit
        // (15 deg at this frame rate). That limit is the count-slip guard, not the game's: still refused, never cut.
        Console.WriteLine("-- state changes 6b: fast flick with limit 99: late turn over the general 15 deg limit stays refused (count-slip guard)");
        var rf0 = run("chg-run-flick-off", 0, 0, 99f, 60f, 1.0 / 120, 0.0, 200, 230, 3656, false, false, 99f, 99f, new ChangeOpts { Table = true, Keep = false, Clamp = false });
        var rf1 = run("chg-run-flick-on", 0, 0, 99f, 60f, 1.0 / 120, 0.0, 200, 230, 3656, false, false, 99f, 99f, new ChangeOpts { Table = true });
        Check(rf1.Beyond == 0 && rf1.ExtraBeyond == 0 && rf1.Clamped == 0 && rf1.ExtraClamped == 0 && rf1.Refused > 100 && rf1.Warped >= rf0.Warped && rf1.Warped - rf0.Warped <= rf1.ThroughChanged + rf1.ThroughPending,
              "flick over the general limit: still refused, never cut; the only extra warps are through state changes (game-frame warps " + rf1.Warped + " against " + rf0.Warped + " off, through changes " + (rf1.ThroughChanged + rf1.ThroughPending) + "; refused " + rf1.Refused + " against " + rf0.Refused + "; cut " + rf1.Clamped + " + extra frames " + rf1.ExtraClamped + ")");

        // The table guard: a table that claims a higher sprint limit than the game's (something changes the values on entry).
        Console.WriteLine("-- state changes 7: wrong table (claims sprint limit 4, the game turns with 2): found on the first sprint frame, the old pause after");
        var w = run("chg-wrong-table", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 3707, false, true, 0.6f, 0.8f, new ChangeOpts { Table = true, RunUp = 15, Air = 80, Land = 10, TableCap = 4f });
        Check(w.TableMismatches == 1 && w.Beyond == 0 && w.ExtraBeyond == 0 && w.Pending > 0,
              "wrong table: dropped at once (mismatches " + w.TableMismatches + "), never beyond the game's turn, the jump pauses as before (refused " + w.Pending + ")");
        // Same, state shown only in the frame the game turns with it: the last run-up frame is warped with the wrong sprint limit
        // before the check can see the live value. One such frame (and its extra frames) per sprint entry is the known cost.
        Console.WriteLine("-- state changes 7b: wrong table, same-frame order: one over-warped entry frame, then the old pause");
        var w2 = run("chg-wrong-table-same", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 3708, true, true, 0.6f, 0.8f, new ChangeOpts { Table = true, RunUp = 15, Air = 80, Land = 10, TableCap = 4f });
        Check(w2.TableMismatches == 1 && w2.Beyond <= 1 && w2.ExtraBeyond <= 1 && w2.Pending > 0,
              "wrong table, same-frame order: dropped on the first sprint frame; over-warped frames " + w2.Beyond + " + extra frames " + w2.ExtraBeyond + " (at most the one entry frame), largest excess " + w2.MaxOver.ToString("F4") + " deg");

        // No margin: the table's sprint sensitivity is exactly the lowest the game turns with (0.9), no 0.8 reads.
        Console.WriteLine("-- state changes 8: table sprint sensitivity = the game's lowest (0.9), no margin, both orders");
        var t1 = run("chg-tight-on", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 3801, false, true, 0.6f, 0.8f, new ChangeOpts { Table = true, RunUp = 15, Air = 80, Land = 10, TableSens = 0.9f, Glitch = false });
        var t2 = run("chg-tight-same-on", 0, 0, 2f, 60f, 1.0 / 120, 0.0, 5, 16, 3802, true, true, 0.6f, 0.8f, new ChangeOpts { Table = true, RunUp = 15, Air = 80, Land = 10, TableSens = 0.9f, Glitch = false });
        Check(t1.Beyond == 0 && t1.ExtraBeyond == 0 && t2.Beyond == 0 && t2.ExtraBeyond == 0 && t1.TableMismatches == 0 && t2.TableMismatches == 0 && t1.Pending == 0 && t2.Pending == 0,
              "no-margin table: never beyond the game's turn, no pause (warped " + t1.WarpedInPending + " of " + t1.PendingMoving + " / " + t2.WarpedInPending + " of " + t2.PendingMoving + ", largest excess " + Math.Max(t1.MaxOver, t2.MaxOver).ToString("F4") + " deg)");

        // Universal Sensitivity 1.1.0 (installed in the test game): live StateSensitivity 1 and jump / landing limit 99, above
        // the containers' values the table holds. The table is a floor: no mismatch, the feature stays on, and it under-warps.
        Console.WriteLine("-- state changes 9: Universal Sensitivity (live values above the table), FrameSweep, same-frame order");
        var us = run("chg-us-on", 1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 16, 3901, true, true, 0.3f, 0.4f, new ChangeOpts { Table = true, RunUp = 15, Air = 80, Land = 10, Us = true });
        Check(us.TableMismatches == 0 && us.Beyond == 0 && us.ExtraBeyond == 0 && us.Pending == 0 && us.WarpedInPending * 10 >= us.PendingMoving * 8,
              "Universal Sensitivity, containers' values: table kept (mismatches " + us.TableMismatches + "), never beyond the game's turn, warped " + us.WarpedInPending + " of " + us.PendingMoving + " moving frames with a coming sprint / jump, but shown only " + us.PendShare.ToString("P0") + " of the possible late turn there");
        // The same game with the table EftLook gives once it sees Universal Sensitivity (sensitivity 1, Jump / JumpLanding 99).
        var us2 = run("chg-us-table-on", 1, 0, 2f, 60f, 1.0 / 144, 0.15, 2, 16, 3901, true, true, 0.3f, 0.4f, new ChangeOpts { Table = true, RunUp = 15, Air = 80, Land = 10, Us = true, UsTable = true });
        Check(us2.TableMismatches == 0 && us2.Beyond == 0 && us2.ExtraBeyond == 0 && us2.Pending == 0 && us2.PendShare > us.PendShare + 0.1,
              "Universal Sensitivity followed: never beyond the game's turn (largest excess " + us2.MaxOver.ToString("F4") + " deg), shown " + us2.PendShare.ToString("P0") + " of the possible late turn with a coming sprint / jump (containers' values: " + us.PendShare.ToString("P0") + ")");

        // ---- The live log's table (0.6.5 raid, 11 Dec): ProneIdle's containers hold limit 0 / sens 0, and the wide jump group
        // (EftLook.JumpReach) took it, so every jump paused ("turn limit: the coming state does not turn", ~38 frames, 14 jumps).
        // Sprint container limit 10 (sim cap 10), Jump 5..10 / JumpLanding 5 (sim jump / landing limit 5, sensitivity 0.33).
        Console.WriteLine("-- state changes 10: the live log's table (ProneIdle limit 0), sprint 10 / jump 5 / landing 5, FrameSweep off, 120 fps");
        var logUsOn = new ChangeOpts { Table = true, LogTable = true, UsTable = true, Us = true, RunUp = 15, Air = 38, Land = 10 };
        var logUsOff = new ChangeOpts { Table = true, LogTable = true, UsTable = true, Us = true, RunUp = 15, Air = 38, Land = 10, Keep = false, Clamp = false };
        var logVanOn = new ChangeOpts { Table = true, LogTable = true, RunUp = 15, Air = 38, Land = 10, JumpSens = 0.33f, LandSens = 0.33f };
        var logVanOff = new ChangeOpts { Table = true, LogTable = true, RunUp = 15, Air = 38, Land = 10, JumpSens = 0.33f, LandSens = 0.33f, Keep = false, Clamp = false };
        // the groups themselves (EftLook.FillGroups on the log's table)
        {
            float[] tcl, tsl, tsh; LogTable(out tcl, out tsl, out tsh);
            var gu = new GameLook(); EftLook.FillGroups(gu, tcl, tsl, 1f, true);
            var gv = new GameLook(); EftLook.FillGroups(gv, tcl, tsl, 1f, false);
            Console.WriteLine("  log table groups: Universal Sensitivity: wide jump limit {0} sens {1}, jump (no prone family) limit {2} sens {3}; vanilla: wide {4} / {5}, jump {6} / {7}; sprint {8} / {9}",
                gu.airClampMin, gu.airSensMin, gu.jumpClampMin, gu.jumpSensMin, gv.airClampMin, gv.airSensMin, gv.jumpClampMin, gv.jumpSensMin, gv.sprintClampMin, gv.sprintSensMin);
            Check(gu.airClampMin == 0f && gv.airClampMin == 0f && gv.airSensMin == 0f && gu.jumpClampMin == 30f && gu.jumpSensMin == 1f && gv.jumpClampMin == 5f && Math.Abs(gv.jumpSensMin - 0.25f) < 1e-6,
                  "log table: the wide jump group holds ProneIdle's limit 0 (the live pause); without the prone family: Universal Sensitivity limit 30 (Transit2Prone) sens 1, vanilla limit 5 sens 0.25 (Transit2Prone)");
        }
        // (a) Universal Sensitivity followed (as in the live game)
        var la0 = run("chg-log-us-off", 0, 0, 10f, 60f, 1.0 / 120, 0.0, 5, 16, 4101, false, true, 99f, 99f, logUsOff);
        var la1 = run("chg-log-us-on", 0, 0, 10f, 60f, 1.0 / 120, 0.0, 5, 16, 4101, false, true, 99f, 99f, logUsOn);
        both("live log table, Universal Sensitivity, jump of 38 frames", la0, la1);
        Check(la1.PendShare > 0.5 && la1.TableMismatches == 0, "live log table, Universal Sensitivity: the jump warps with sensitivity 1 and the sprint limit 10 (shown " + la1.PendShare.ToString("P0") + " of the possible late turn with a coming sprint / jump)");
        var la2 = run("chg-log-us-same-on", 0, 0, 10f, 60f, 1.0 / 120, 0.0, 5, 16, 4102, true, true, 99f, 99f, logUsOn);
        Check(la2.Pending == 0 && la2.Beyond == 0 && la2.ExtraBeyond == 0 && la2.WarpedInPending * 10 >= la2.PendingMoving * 8,
              "live log table, Universal Sensitivity, same-frame order: no pause, never beyond the game's turn (warped " + la2.WarpedInPending + " of " + la2.PendingMoving + ")");
        // (b) no Universal Sensitivity: the jump group without the prone family is limit 5 / sens 0.25, overall sens 0.2 (Transition)
        var lb0 = run("chg-log-vanilla-off", 0, 0, 10f, 60f, 1.0 / 120, 0.0, 5, 16, 4201, false, true, 5f, 5f, logVanOff);
        var lb1 = run("chg-log-vanilla-on", 0, 0, 10f, 60f, 1.0 / 120, 0.0, 5, 16, 4201, false, true, 5f, 5f, logVanOn);
        both("live log table, vanilla (jump / landing limit 5, sens 0.33)", lb0, lb1);
        Check(lb1.PendShare > 0 && lb1.TableMismatches == 0, "live log table, vanilla: the jump warps with the lower values (shown " + lb1.PendShare.ToString("P0") + " of the possible late turn)");
        // A fast mouse (flick speed) through the run-up and the jump: never beyond the game's turn
        var lb2 = run("chg-log-vanilla-flick-on", 0, 0, 10f, 60f, 1.0 / 120, 0.0, 60, 70, 4202, false, true, 5f, 5f, logVanOn);
        Check(lb2.Beyond == 0 && lb2.ExtraBeyond == 0 && lb2.Pending == 0 && lb2.Checked > 100,
              "live log table, vanilla, flick through the jump: never beyond the game's turn (judged " + lb2.Checked + " + " + lb2.ExtraChecked + ", largest excess " + lb2.MaxOver.ToString("F4") + " deg, cut " + lb2.Clamped + " + " + lb2.ExtraClamped + ")");
        // the prone flag on (or not readable): the wide group with ProneIdle's 0, the pause as before
        var lp1 = run("chg-log-us-prone-on", 0, 0, 10f, 60f, 1.0 / 120, 0.0, 5, 16, 4101, false, true, 99f, 99f,
                      new ChangeOpts { Table = true, LogTable = true, UsTable = true, Us = true, RunUp = 15, Air = 38, Land = 10, PronePose = 1 });
        var lp2 = run("chg-log-us-proneunread-on", 0, 0, 10f, 60f, 1.0 / 120, 0.0, 5, 16, 4101, false, true, 99f, 99f,
                      new ChangeOpts { Table = true, LogTable = true, UsTable = true, Us = true, RunUp = 15, Air = 38, Land = 10, PronePose = -1 });
        Check(lp1.Pending == 0 && lp1.WarpedInPending * 2 < lp1.PendingMoving && lp1.Beyond == 0 && lp1.ExtraBeyond == 0 && lp2.WarpedInPending == lp1.WarpedInPending && lp2.Refused == lp1.Refused,
              "live log table, prone flag on / unread: the wide group (ProneIdle limit 0), the jump stays unwarped as in the live log (warped " + lp1.WarpedInPending + " / " + lp2.WarpedInPending + " of " + lp1.PendingMoving + ")");
        // (c) setting off: same numbers whatever the prone flag (ComingValues is not reached)
        var lc = run("chg-log-us-off-prone", 0, 0, 10f, 60f, 1.0 / 120, 0.0, 5, 16, 4101, false, true, 99f, 99f,
                     new ChangeOpts { Table = true, LogTable = true, UsTable = true, Us = true, RunUp = 15, Air = 38, Land = 10, Keep = false, Clamp = false, PronePose = 1 });
        Check(lc.Warped == la0.Warped && lc.Refused == la0.Refused && lc.Pending == la0.Pending && la0.Pending > 0 && la0.WarpedInPending == 0,
              "live log table, setting off: the jump pauses as before, the prone flag changes nothing (warps / refused / refused for a coming state " + la0.Warped + "/" + la0.Refused + "/" + la0.Pending + " and " + lc.Warped + "/" + lc.Refused + "/" + lc.Pending + ")");

        // The native rule itself: 400 counts x 0.025 = 10 deg of late turn (yaw 8, pitch 6), limit 2.
        var ln = NewLi(); if (ln == null) return;
        long t0 = LiNative.LiNowQpc();
        System.Threading.Thread.Sleep(2);
        LiNative.LiDebugPush(320, 240);
        float[] v0 = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 }, vo = new float[16];
        Func<float, LiResult> build = rs => { var pp = new LiParams { enable = 1, mode = 0, sinceQpc = t0, degPerCountX = 0.025f, degPerCountY = 0.025f, maxDeltaDeg = 2f, reserved = rs }; LiResult rr; LiNative.LiBuildTargetView(ref pp, v0, vo, out rr); return rr; };
        LiResult rIn = build(15f), rOut = build(5f), rOff = build(0f);
        ln.Stop();
        Check(rIn.applied == 1 && Math.Abs(rIn.yawDeg - 1.6) < 1e-4 && Math.Abs(rIn.pitchDeg - 1.2) < 1e-4,
              "native: a 10 deg late turn under reserved 15 is shown cut to the limit 2, same direction (applied " + rIn.applied + ", yaw " + rIn.yawDeg.ToString("F4") + ", pitch " + rIn.pitchDeg.ToString("F4") + ")");
        // lateinput.cpp refuses (-5) beyond reserved and with reserved 0; the older out\LateInput.dll cuts every time (applied 1).
        Console.WriteLine("  native: beyond reserved 5: applied {0}; reserved 0: applied {1} ({2})", rOut.applied, rOff.applied,
            rOut.applied == -5 && rOff.applied == -5 ? "this DLL has the clamp of ClampToTurnLimit" : rOut.applied == 1 && rOff.applied == 1 ? "older DLL: cuts every late turn; rebuild lateinput for the game's rule" : "unexpected");
    }

    [System.Runtime.InteropServices.DllImport("LateInput")]
    static extern int LiBuildTargetViewExtra(ref LiParams p, float[] renderedView, float[] outView, out LiResult result);

    // ---- Input delay (Advanced: Prediction / Input delay): each warp aims at the counts up to max(now - D, sinceQpc) ----
    static void DelayRuns()
    {
        Console.WriteLine("-- input delay 1: bursts (25 counts the game had not used at its sample, +100 at 2 ms, +40 at 20 ms, warp at ~21 ms)");
        var ln = NewLi(); if (ln == null) return;
        float[] v0 = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 }, vo = new float[16];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        LiNative.LiDebugPush(25, 0);
        long cx0, cy0, lq; ulong ev; LiNative.LiTotals(out cx0, out cy0, out lq, out ev);
        WaitUntil(sw, 1.0);
        long t0 = LiNative.LiNowQpc();
        WaitUntil(sw, 3.0); LiNative.LiDebugPush(100, 0);
        WaitUntil(sw, 21.0); LiNative.LiDebugPush(40, 0);
        WaitUntil(sw, 22.0);
        Func<float, int, bool, LiResult> build = (d, mode, extra) =>
        {
            LiNative.LiSetInputDelayMs(d);
            var pp = new LiParams { enable = 1, mode = mode, sinceQpc = t0, baseCumX = cx0 - 25, baseCumY = cy0, degPerCountX = 0.01f, degPerCountY = 0.01f };
            LiResult rr;
            if (extra) LiBuildTargetViewExtra(ref pp, v0, vo, out rr); else LiNative.LiBuildTargetView(ref pp, v0, vo, out rr);
            return rr;
        };
        LiResult m0d0 = build(0f, 0, false), m0d8 = build(8f, 0, false), m0d30 = build(30f, 0, false), m0e8 = build(8f, 0, true);
        LiResult m1d0 = build(0f, 1, false), m1d8 = build(8f, 1, false), m1d30 = build(30f, 1, false), m1e8 = build(8f, 1, true);
        float back = LiNative.LiSetInputDelayMs(0f);
        Console.WriteLine("  counts (mode 0 / mode 1): delay 0 -> {0} / {1}, delay 8 -> {2} / {3} (extra frame {4} / {5}), delay 30 -> {6} / {7}; age {8:F1} ms",
            m0d0.dx, m1d0.dx, m0d8.dx, m1d8.dx, m0e8.dx, m1e8.dx, m0d30.dx, m1d30.dx, m0d0.ageMs);
        Check(m0d0.dx == 140 && m1d0.dx == 165 && m0d0.applied == 1 && Math.Abs(m0d0.yawDeg - 1.4) < 1e-5,
              "input delay 0: the newest counts, as before (mode 0: " + m0d0.dx + ", mode 1: " + m1d0.dx + ")");
        Check(m0d8.dx == 100 && m1d8.dx == 125 && m0e8.dx == 100 && m1e8.dx == 125 && Math.Abs(m0d8.yawDeg - 1.0) < 1e-5,
              "input delay 8 ms: the 40 counts of the last 8 ms are left out, the same in the extra frames (mode 0: " + m0d8.dx + ", mode 1: " + m1d8.dx + ", extra " + m0e8.dx + " / " + m1e8.dx + ")");
        Check(m0d30.dx == 0 && m0d30.applied == 0 && m1d30.dx == 25 && m1d30.applied == 1,
              "input delay longer than the age: never before the frame's own sample (mode 0: " + m0d30.dx + " counts, no turn; mode 1: exactly the unused " + m1d30.dx + ")");

        Console.WriteLine("-- input delay 2: steady turn, 4 counts per ms (40 deg/s at 0.01 deg per count), warps every ms, delay 0 against 8 ms");
        sw.Restart();
        // mode 1: 25 counts not used by the game at its sample (totals read after the push: build() uses cx0 - 25 as the base)
        LiNative.LiDebugPush(25, 0);
        LiNative.LiTotals(out cx0, out cy0, out lq, out ev);
        WaitUntil(sw, 0.5);
        t0 = LiNative.LiNowQpc();
        int n = 0, neg = 0, overNow = 0, zeroBefore = 0, young = 0, belowBacklog = 0; double sumDiff = 0, minDiff = double.MaxValue, maxDiff = double.MinValue;
        int nextPush = 1;
        for (int ms = 1; ms <= 40; ms++)
        {
            while (nextPush <= 2 * ms) { WaitUntil(sw, 0.5 + nextPush * 0.5); LiNative.LiDebugPush(2, 0); nextPush++; }
            WaitUntil(sw, 0.5 + ms + 0.25);
            LiResult a0 = build(0f, 0, false), a8 = build(8f, 0, false), b8 = build(8f, 1, false), a8x = build(8f, 0, true);
            if (a8.yawDeg < 0f || a8x.yawDeg < 0f) neg++;
            if (a8.dx > a0.dx) overNow++;
            if (b8.dx < 25) belowBacklog++;
            // Younger than the delay: mode 0 (game frame and extra frame) shows nothing, mode 1 exactly the 25 unused counts
            // (b8 / a8x are built a few microseconds after a8: 0.5 ms of margin).
            if (a8.ageMs < 7.5f) { young++; if (a8.dx == 0 && a8x.dx == 0 && b8.dx == 25) zeroBefore++; }
            else if (a8.ageMs > 10f) { double d = a0.yawDeg - a8.yawDeg; n++; sumDiff += d; minDiff = Math.Min(minDiff, d); maxDiff = Math.Max(maxDiff, d); }
        }
        LiNative.LiSetInputDelayMs(0f);
        ln.Stop();
        double mean = n > 0 ? sumDiff / n : double.NaN, want = 40.0 * 0.008;
        Console.WriteLine("  steady turn: {0} warps older than 10 ms: turn shown is {1:F3} deg less with 8 ms delay (range {2:F3} .. {3:F3}; speed x delay = {4:F3}); younger than 8 ms: {5} warps, {6} of them exactly 0; backwards {7}; ahead of the newest {8}; mode 1 below the unused counts {9}",
            n, mean, minDiff, maxDiff, want, young, zeroBefore, neg, overNow, belowBacklog);
        Check(n >= 25 && Math.Abs(mean - want) <= 0.03 && minDiff >= want - 0.06 && maxDiff <= want + 0.06,
              "input delay 8 ms, steady 40 deg/s turn: the warp turns speed x delay less (" + mean.ToString("F3") + " deg on average, expected " + want.ToString("F3") + ")");
        Check(neg == 0 && overNow == 0 && young > 0 && zeroBefore == young && belowBacklog == 0,
              "input delay 8 ms: never turns back past the frame's own camera (backwards " + neg + ", 0 for all " + young + " warps younger than the delay: " + zeroBefore + "), never more than the newest counts (" + overNow + "), mode 1 never below the unused counts (" + belowBacklog + ")");

        Console.WriteLine("-- input delay 3: the managed side hands the setting over once and again after every Start");
        var la = NewLi(); if (la == null) return;
        la.InputDelayMs = 8f; var pq = new LiParams(); la.FillParams(ref pq);
        float n8 = LiNative.LiGetInputDelayMs(), u8 = la.InputDelayInUse;
        la.InputDelayMs = 99f; la.FillParams(ref pq);
        float n99 = LiNative.LiGetInputDelayMs();
        la.Stop();
        var lb = NewLi(); if (lb == null) return;
        lb.FillParams(ref pq);
        float nb = LiNative.LiGetInputDelayMs();
        lb.Stop();
        Check(n8 == 8f && u8 == 8f && n99 == 30f && nb == 0f && back == 0f,
              "managed: delay 8 in force (" + n8 + ", in use " + u8 + "), 99 clamped to 30 (" + n99 + "), a new LateInput with the default puts 0 back (" + nb + ")");
        LiNative.LiSetInputDelayMs(0f);
    }

    // ---- Forgive one odd frame (graded trust) ----
    // A steady body run (calibrates from scratch). From frame 300 on the game turns only half as far as the mouse says on
    // scripted frames (a miss on which it did turn), or not at all (the game ignoring the mouse). Warps need the trust score.
    static bool[] TrustRun(string name, bool forgive, Func<int, int> missAt, int frames, out LateInput liOut)
    {
        var en = new bool[frames];
        var li = NewLi(); liOut = li; if (li == null) return en;
        li.ForgiveOneOddFrame = forgive;
        var rng = new Random(4242);
        var g = new GameLook { valid = true, yaw = 30f, pitch = 3f, headValid = false };
        long srcX = 0, srcY = 0, pumpedX = 0, pumpedY = 0;
        const double mult = 0.5;
        for (int f = 0; f < frames; f++)
        {
            bool moving = (f % 37) < 33;
            if (moving) for (int k = 0; k < 6; k++) { int dx = rng.Next(-3, 9), dy = rng.Next(-4, 5); LiNative.LiDebugPush(dx, dy); srcX += dx; srcY += dy; }
            float axisX = (float)((srcX - pumpedX) * AxisPerCount), axisY = (float)(-(srcY - pumpedY) * AxisPerCount);
            pumpedX = srcX; pumpedY = srcY;
            li.BeginFrame(axisX, axisY);
            int miss = missAt(f);
            double k2 = miss == 1 ? 0.5 : miss == 2 ? 0.0 : 1.0;
            g.rotMult = (float)mult;
            g.yaw = (g.yaw + (float)(axisX * mult * k2)) % 360f;
            g.pitch = Math.Max(-90f, Math.Min(90f, g.pitch + (float)(-axisY * mult * k2)));
            li.ObserveGame(g, true);
            var p = new LiParams();
            en[f] = li.FillParams(ref p, g.yaw);
            if (Environment.GetEnvironmentVariable("SIM_TRUSTDBG") == "1" && f >= 378 && f <= 405) Console.WriteLine("    [{0} {1}] miss {2} en {3} {4}", name, f, miss, en[f], li.Reason);
        }
        Console.WriteLine("  [{0}] {1}", name, li.Status().Split(new[] { " | turn limit" }, StringSplitOptions.None)[0]);
        li.Stop();
        return en;
    }

    static void TrustRuns()
    {
        Console.WriteLine("-- forgive one odd frame: at full trust one miss (300), two in a row (340, 341), three in a row (380-382); below full trust two misses 3 frames apart (395, 398); the game ignores the mouse once (420), one miss right after the warp is back (433)");
        Func<int, int> script = f => f == 300 || f == 340 || f == 341 || f == 380 || f == 381 || f == 382 || f == 395 || f == 398 || f == 433 ? 1 : f == 420 ? 2 : 0;
        LateInput lOn, lOff;
        bool[] on = TrustRun("trust-on", true, script, 470, out lOn), off = TrustRun("trust-off", false, script, 470, out lOff);
        Func<bool[], int, int, int> lost = (e, a, b) => { int c = 0; for (int f = a; f < b; f++) if (!e[f]) c++; return c; };
        Func<bool[], int, int, int> firstBack = (e, a, b) => { for (int f = a; f < b; f++) if (e[f]) return f; return -1; };
        int need = 12;
        bool armed = lost(on, 280, 300) == 0 && lost(off, 280, 300) == 0;
        Console.WriteLine("  frames without a warp (forgive on / off): one miss {0} / {1}; two in a row {2} / {3}; three in a row {4} / {5} (back at {6} / {7}); game ignores the mouse {8} / {9} (back at {10} / {11}); a miss just after that {12} / {13}; misses forgiven {14}",
            lost(on, 300, 330), lost(off, 300, 330), lost(on, 340, 370), lost(off, 340, 370), lost(on, 380, 410), lost(off, 380, 410), firstBack(on, 382, 410), firstBack(off, 382, 410),
            lost(on, 420, 433), lost(off, 420, 433), firstBack(on, 420, 433), firstBack(off, 420, 433), lost(on, 433, 460), lost(off, 433, 460), lOn.ForgivenMisses);
        Check(armed, "trust runs: warping before the first miss, both settings (frames 280-299)");
        Check(lost(on, 300, 330) == 0 && lost(off, 300, 330) == need,
              "forgive on: one odd frame at full trust costs no warp frame (off: " + lost(off, 300, 330) + " frames, as before)");
        Check(lost(on, 340, 370) == 0 && lost(on, 380, 394) == 6 && firstBack(on, 382, 394) == 388,
              "forgive on: two misses in a row at full trust still keep the warp (score 24 -> 18 -> 12); the third stops it (frames 382-387, back at " + firstBack(on, 382, 394) + ")");
        Check(on[395] && on[396] && on[397] && !on[398] && lost(on, 395, 404) == 4 && firstBack(on, 398, 404) == 402,
              "forgive on, below full trust (score 18 six frames after the warp came back): one miss keeps the warp (18 -> 12), a second one 3 frames later stops it (14 -> 8; back at " + firstBack(on, 398, 404) + "; off: " + lost(off, 395, 404) + " of these 9 frames lost)");
        Check(lost(on, 420, 433) == need && lost(off, 420, 433) == need && on[432],
              "the game ignoring the mouse (no turn at all) stops the warp at once, either setting (" + lost(on, 420, 433) + " / " + lost(off, 420, 433) + " frames)");
        Check(on[432] && !on[433] && lost(on, 433, 460) == 6 && firstBack(on, 433, 460) == 439,
              "forgive on: a miss on the first frames after the warp came back (score 12 -> 6) stops it, for 6 frames instead of 12 (back at " + firstBack(on, 433, 460) + "; off: " + firstBack(off, 433, 460) + ")");
        Check(lOn.ForgivenMisses == 6 && lOff.ForgivenMisses == 0, "misses forgiven counted for the log (" + lOn.ForgivenMisses + ", off " + lOff.ForgivenMisses + ")");
    }
}

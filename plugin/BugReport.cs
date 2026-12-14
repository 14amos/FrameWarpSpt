// BugReport: one text file with everything a bug report needs, so nobody has to collect five files by hand.
//   BepInEx\FrameWarpSpt\FrameWarp-crash-report-<time>.txt   written by itself at the next game start after a session that
//       did not close normally (crash, freeze, killed), from THAT session's logs; never overwritten, the 5 newest kept
//   BepInEx\FrameWarpSpt\FrameWarp-report.txt                 on demand (F12 > Testing > Make bug report now), running session
//
// How the crashed session's logs survive the restart:
//   - BepInEx empties LogOutput.log at every start, before any plugin runs. So while the game runs, a log listener writes a
//     second copy of the whole BepInEx log to session-log.txt; at the next start that becomes session-log-prev.txt.
//   - FwNative empties fwnative.log in FwSetup. Start() copies it to fwnative-prev.log first (call it before FwSetup).
//   - Unity keeps the log of the start before as Player-prev.log by itself.
//   - "Did not close normally" = the marker file session-running.txt is still there (OnApplicationQuit deletes it).
// Reads and writes only inside BepInEx\FrameWarpSpt (plus reading the game's own logs and crash folder). Nothing is sent
// anywhere. Every entry point swallows its errors: a failed report must never stop the mod.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx.Logging;
using UnityEngine;

namespace FrameWarpSpt
{
    public static class BugReport
    {
        public const string FileName = "FrameWarp-report.txt";
        static string _dir, _cfgPath, _version;
        static SessionLog _listener;
        /// <summary>Not null when this start found that the session before did not close normally: the report's path.</summary>
        public static string CrashReportPath { get; private set; }

        /// <summary>Call once, early in Plugin.Awake, BEFORE Native.FwSetup (which empties fwnative.log).</summary>
        public static void Start(string outDir, string cfgPath, string version, ManualLogSource log)
        {
            try
            {
                _dir = outDir; _cfgPath = cfgPath; _version = version;
                string marker = Path.Combine(outDir, "session-running.txt");
                bool unclean = File.Exists(marker);
                string lastStart = unclean ? SafeRead(marker, 4096).Trim() : "";
                Rotate("fwnative.log", "fwnative-prev.log");
                Rotate("session-log.txt", "session-log-prev.txt");
                try { File.WriteAllText(marker, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")); } catch { }
                try
                {
                    _listener = new SessionLog(Path.Combine(outDir, "session-log.txt"), Path.Combine(BepInEx.Paths.BepInExRootPath, "LogOutput.log"));
                    BepInEx.Logging.Logger.Listeners.Add(_listener);
                }
                catch (Exception e) { log.LogWarning("bug report: could not start the session log copy: " + e.Message); }
                if (unclean)
                {
                    CrashReportPath = Build(true, "The game session before this one (started " + (lastStart.Length > 0 ? lastStart : "at an unknown time") +
                        ") did not close normally: a crash, a freeze, or the game was ended from outside. The logs below are from THAT session.");
                    if (CrashReportPath != null)
                        log.LogWarning("The last game session did not close normally. One file with its logs is ready for a bug report: " + CrashReportPath);
                }
            }
            catch (Exception e) { try { log.LogWarning("bug report: " + e.Message); } catch { } }
        }

        /// <summary>The game is closing normally: no crash report at the next start.</summary>
        public static void CleanExit()
        {
            try { if (_dir != null) File.Delete(Path.Combine(_dir, "session-running.txt")); } catch { }
            try { if (_listener != null) _listener.Dispose(); } catch { }
        }

        /// <summary>Writes the report from the running session. Returns its path, or null.</summary>
        public static string MakeNow() { return Build(false, "Made on request while the game was running. The logs below are from the running session."); }

        static void Rotate(string name, string prev)
        {
            try
            {
                string a = Path.Combine(_dir, name), b = Path.Combine(_dir, prev);
                if (!File.Exists(a)) { if (File.Exists(b)) File.Delete(b); return; }
                File.Copy(a, b, true);
            }
            catch { }
        }

        static string Build(bool previous, string reason)
        {
            try
            {
                if (_dir == null) return null;
                // A crash report gets the time in its name, so later starts and later reports never overwrite it. The 5 newest are kept.
                string outName = previous ? "FrameWarp-crash-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt" : FileName;
                if (previous)
                    try
                    {
                        var old = new List<string>(Directory.GetFiles(_dir, "FrameWarp-crash-report-*.txt"));
                        old.Sort(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < old.Count - 4; i++) File.Delete(old[i]);
                    }
                    catch { }
                var sb = new StringBuilder(1 << 20);
                sb.AppendLine("FRAME WARP BUG REPORT (FrameWarpSpt " + _version + ")");
                sb.AppendLine("Made " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine(reason);
                sb.AppendLine("Send this one file with a short note on what you were doing when it went wrong.");
                sb.AppendLine("It holds logs, your Frame Warp settings and your plugin list. Sign-in tokens and your Windows user name are taken out.");

                Section(sb, "PC");
                Line(sb, () => "Windows: " + SystemInfo.operatingSystem);
                Line(sb, () => "Processor: " + SystemInfo.processorType + ", " + SystemInfo.processorCount + " threads");
                Line(sb, () => "Memory: " + SystemInfo.systemMemorySize + " MB");
                Line(sb, () => "Graphics card: " + SystemInfo.graphicsDeviceName + ", " + SystemInfo.graphicsMemorySize + " MB");
                Line(sb, () => "Graphics driver: " + SystemInfo.graphicsDeviceVersion);
                Line(sb, () => "Screen now: " + Screen.width + "x" + Screen.height + " " + Screen.fullScreenMode + ", monitor " + Screen.currentResolution);
                Line(sb, () => "Game: " + Application.productName + " " + Application.version + ", Unity " + Application.unityVersion);

                Section(sb, "FRAME WARP FILES");
                string plug = Path.GetDirectoryName(typeof(BugReport).Assembly.Location);
                string gameRoot = BepInEx.Paths.GameRootPath;
                foreach (string f in new[] {
                    Path.Combine(plug, "FrameWarpSpt.dll"), Path.Combine(plug, "FwNative.dll"), Path.Combine(plug, "lateinput_helper.exe"), Path.Combine(plug, "nvngx_latewarp.dll"),
                    Path.Combine(gameRoot, "EscapeFromTarkov_Data", "Plugins", "x86_64", "nvngx_latewarp.dll"), Path.Combine(gameRoot, "EscapeFromTarkov_Data", "Plugins", "x86_64", "nvngx_dlss.dll") })
                    Line(sb, () => FileLine(f, gameRoot));

                Section(sb, "OTHER PLUGINS (BepInEx\\plugins)");
                try
                {
                    var names = new List<string>();
                    foreach (string e in Directory.GetFileSystemEntries(BepInEx.Paths.PluginPath)) names.Add(Path.GetFileName(e));
                    names.Sort(StringComparer.OrdinalIgnoreCase);
                    sb.AppendLine(string.Join(", ", names.ToArray()));
                }
                catch (Exception e) { sb.AppendLine("(not read: " + e.Message + ")"); }

                Section(sb, "FRAME WARP SETTINGS (local.framewarp.spt.cfg, without the descriptions)");
                try
                {
                    foreach (string l in ReadShared(_cfgPath).Split('\n'))
                    {
                        string t = l.Trim();
                        if (t.Length > 0 && t[0] != '#') sb.AppendLine(t);
                    }
                }
                catch (Exception e) { sb.AppendLine("(not read: " + e.Message + ")"); }

                Section(sb, "GAME CRASH FOLDER (newest)");
                try { CrashFolder(sb); } catch (Exception e) { sb.AppendLine("(not read: " + e.Message + ")"); }

                Section(sb, "FRAME WARP NATIVE LOG (" + (previous ? "fwnative-prev.log" : "fwnative.log") + ", last 3000 lines)");
                AppendLog(sb, Path.Combine(_dir, previous ? "fwnative-prev.log" : "fwnative.log"), 200, 3000);

                string playerDir = null;
                try { playerDir = Path.GetDirectoryName(Application.consoleLogPath); } catch { }
                string player = playerDir == null ? null : Path.Combine(playerDir, previous ? "Player-prev.log" : "Player.log");
                Section(sb, "GAME LOG (" + (previous ? "Player-prev.log" : "Player.log") + ", first 150 and last 1500 lines)");
                if (player == null) sb.AppendLine("(its place is not known)"); else AppendLog(sb, player, 150, 1500);

                Section(sb, "BEPINEX LOG (" + (previous ? "the session that did not close normally" : "this session") + ", first 1500 and last 5000 lines)");
                AppendLog(sb, Path.Combine(_dir, previous ? "session-log-prev.txt" : "session-log.txt"), 1500, 5000);

                string text = Clean(sb.ToString());
                string path = Path.Combine(_dir, outName);
                File.WriteAllText(path, text, new UTF8Encoding(false));
                return path;
            }
            catch { return null; }
        }

        static void Section(StringBuilder sb, string title)
        {
            sb.AppendLine(); sb.AppendLine("==================== " + title + " ====================");
        }
        static void Line(StringBuilder sb, Func<string> f)
        {
            try { sb.AppendLine(f()); } catch (Exception e) { sb.AppendLine("(not read: " + e.Message + ")"); }
        }

        static string FileLine(string path, string root)
        {
            string shown = path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path.Substring(root.Length).TrimStart('\\', '/') : path;
            if (!File.Exists(path)) return shown + ": MISSING";
            var fi = new FileInfo(path);
            string ver = "";
            try { ver = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion; } catch { }
            return shown + ": " + fi.Length + " bytes, " + fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + (string.IsNullOrEmpty(ver) ? "" : ", version " + ver);
        }

        static void CrashFolder(StringBuilder sb)
        {
            string root = Path.Combine(Path.GetTempPath(), Application.companyName, Application.productName, "Crashes");
            if (!Directory.Exists(root)) { sb.AppendLine("The game has written no crash folder on this PC (a freeze or a driver crash often leaves none)."); return; }
            DirectoryInfo newest = null;
            foreach (DirectoryInfo d in new DirectoryInfo(root).GetDirectories())
                if (newest == null || d.LastWriteTime > newest.LastWriteTime) newest = d;
            if (newest == null) { sb.AppendLine("The crash folder is empty."); return; }
            sb.AppendLine(newest.Name + ", written " + newest.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") +
                ((DateTime.Now - newest.LastWriteTime).TotalDays > 2 ? "  (OLD: more than two days ago, probably not this problem)" : ""));
            foreach (FileInfo f in newest.GetFiles())
            {
                sb.AppendLine("  file " + f.Name + ", " + f.Length + " bytes");
                string ext = f.Extension.ToLowerInvariant();
                if ((ext == ".log" || ext == ".txt") && f.Length < 4 * 1024 * 1024)
                {
                    sb.AppendLine("  ---- " + f.Name + " ----");
                    AppendLog(sb, f.FullName, 400, 400);
                }
            }
            sb.AppendLine("(The crash.dmp in that folder is not in this report. Keep the folder in case it is asked for: " + newest.FullName + ")");
        }

        // The first `head` and the last `tail` lines of a text file another program may still have open.
        static void AppendLog(StringBuilder sb, string path, int head, int tail)
        {
            try
            {
                if (!File.Exists(path)) { sb.AppendLine("(no such file: " + path + ")"); return; }
                string[] lines = ReadShared(path).Split('\n');
                if (lines.Length <= head + tail) { foreach (string l in lines) sb.AppendLine(l.TrimEnd('\r')); return; }
                for (int i = 0; i < head; i++) sb.AppendLine(lines[i].TrimEnd('\r'));
                sb.AppendLine("........ " + (lines.Length - head - tail) + " lines left out ........");
                for (int i = lines.Length - tail; i < lines.Length; i++) sb.AppendLine(lines[i].TrimEnd('\r'));
            }
            catch (Exception e) { sb.AppendLine("(not read: " + e.Message + ")"); }
        }

        static string ReadShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs))
                return sr.ReadToEnd();
        }
        static string SafeRead(string path, int max)
        {
            try { string s = ReadShared(path); return s.Length > max ? s.Substring(0, max) : s; } catch { return ""; }
        }

        static readonly Regex _token = new Regex("(?i)(-token=|\"token\"\\s*:\\s*\"|-bC5vLmcuaS5u=|session(id)?\"?\\s*[:=]\\s*\"?)[^\\s\"&,}]+", RegexOptions.Compiled);
        static readonly Regex _user = new Regex("(?i)([\\\\/]Users[\\\\/])[^\\\\/\\r\\n\"]+", RegexOptions.Compiled);
        static string Clean(string s)
        {
            try { s = _token.Replace(s, "$1<removed>"); } catch { }
            try { s = _user.Replace(s, "$1<user>"); } catch { }
            return s;
        }

        // A second copy of the BepInEx log that the next start can still read (see the top).
        sealed class SessionLog : ILogListener
        {
            readonly object _lock = new object();
            StreamWriter _w;
            public SessionLog(string path, string bepinexLog)
            {
                _w = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
                try { _w.Write(ReadShared(bepinexLog)); } catch { }   // what BepInEx logged before this plugin loaded
            }
            public void LogEvent(object sender, LogEventArgs e)
            {
                lock (_lock) { try { if (_w != null) _w.WriteLine(e.ToString()); } catch { } }
            }
            public void Dispose()
            {
                lock (_lock) { try { if (_w != null) _w.Dispose(); } catch { } _w = null; }
            }
        }
    }
}

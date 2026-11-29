// Lantern: a status light for every running Claude Code chat.
//   Lantern.exe        -> tray app + small always-on-top window (follows you across virtual desktops)
//   Lantern.exe hook   -> Claude Code hook handler; reads hook JSON from stdin and
//                         writes <data>\sessions\<session>.json
//   Lantern.exe dump   -> prints what the window would show, as JSON (tests / debugging)
// Built with the .NET Framework csc (C# 5) that ships with Windows, see build.ps1.
// MIT licensed, see LICENSE.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Lantern")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace Lantern
{
    static class AppInfo
    {
        public const string Name = "Lantern";
        public const string Version = "1.0.0";
        // A completed chat shows green for this long, then turns idle (red).
        public static readonly TimeSpan CompletedToIdle = TimeSpan.FromMinutes(5);
        // A "working" chat with no hook event and no transcript write for this long is treated as idle
        // (covers Esc interrupts, where no Stop hook fires).
        public static readonly TimeSpan StaleWorking = TimeSpan.FromMinutes(30);
        // Records with no live owning process are dropped after this long.
        public static readonly TimeSpan OrphanMaxAge = TimeSpan.FromHours(12);
    }

    static class Paths
    {
        // Claude Code's config dir (honours CLAUDE_CONFIG_DIR like Claude Code itself)
        public static readonly string ClaudeHome = Env("CLAUDE_CONFIG_DIR") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        // Lantern's own data (override with LANTERN_HOME)
        public static readonly string Root = Env("LANTERN_HOME") ?? Path.Combine(ClaudeHome, "lantern");
        public static readonly string Sessions = Path.Combine(Root, "sessions");
        public static readonly string WindowState = Path.Combine(Root, "window.txt");
        public static readonly string HookLog = Path.Combine(Root, "hook-errors.log");
        public static string ExeDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }

        static string Env(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(v) ? null : v;
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0].Equals("hook", StringComparison.OrdinalIgnoreCase))
                return Hook.Run();
            if (args.Length > 0 && args[0].Equals("dump", StringComparison.OrdinalIgnoreCase))
                return Dump();

            bool created;
            using (var mutex = new Mutex(true, @"Local\Lantern", out created))
            {
                var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LanternShow");
                if (!created)
                {
                    showEvent.Set(); // ask the running instance to show its window
                    return 0;
                }
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var form = new LanternForm(showEvent);
                Application.Run(form);
                GC.KeepAlive(mutex);
            }
            return 0;
        }

        // Prints the chats the window would show (state, title, last output) as JSON.
        static int Dump()
        {
            var rows = Store.Load().Select(c => new Dictionary<string, object>
            {
                { "sessionId", c.Id },
                { "state", c.State.ToString().ToLowerInvariant() },
                { "title", c.Title },
                { "cwd", c.Cwd },
                { "lastOutput", Store.LastOutput(c.Transcript) }
            }).ToList();
            var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            using (var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
                stdout.Write(ser.Serialize(rows));
            return 0;
        }

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();
    }

    // ---------------------------------------------------------------- hook side

    static class Hook
    {
        public static int Run()
        {
            try
            {
                string input;
                using (var stdin = Console.OpenStandardInput())
                using (var reader = new StreamReader(stdin, new UTF8Encoding(false), true))
                    input = reader.ReadToEnd();
                input = input.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
                var ser = new JavaScriptSerializer();
                var d = ser.Deserialize<Dictionary<string, object>>(input);
                if (d == null) return 0;
                string sid = Str(d, "session_id");
                if (string.IsNullOrEmpty(sid)) return 0;
                string ev = Str(d, "hook_event_name") ?? "";

                Directory.CreateDirectory(Paths.Sessions);
                string file = Path.Combine(Paths.Sessions, SafeName(sid) + ".json");

                if (ev == "SessionEnd")
                {
                    if (File.Exists(file)) File.Delete(file);
                    return 0;
                }

                Dictionary<string, object> rec = null;
                if (File.Exists(file))
                {
                    try { rec = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(file)); } catch { }
                }
                if (rec == null) rec = new Dictionary<string, object>();
                string prev = Str(rec, "state");

                string state = null;
                switch (ev)
                {
                    case "SessionStart":
                        // compaction restarts the session mid-work, keep whatever we had
                        state = (Str(d, "source") == "compact" && prev != null) ? prev : "idle";
                        break;
                    case "UserPromptSubmit":
                        state = "working";
                        break;
                    case "PreToolUse":
                        {
                            string tool = Str(d, "tool_name");
                            state = (tool == "AskUserQuestion" || tool == "ExitPlanMode") ? "waiting" : "working";
                            break;
                        }
                    case "PostToolUse":
                    case "PostToolUseFailure":
                        state = "working";
                        break;
                    case "Notification":
                        {
                            string nt = Str(d, "notification_type");
                            string msg = Str(d, "message") ?? "";
                            if (nt == "permission_prompt" || nt == "elicitation_dialog" ||
                                (nt == null && msg.IndexOf("permission", StringComparison.OrdinalIgnoreCase) >= 0))
                                state = "waiting";
                            break;
                        }
                    case "Stop":
                        state = "completed";
                        break;
                }

                long now = DateTime.UtcNow.Ticks;
                if (state != null && (state != prev || ev == "Stop" || ev == "UserPromptSubmit" || !rec.ContainsKey("since")))
                    rec["since"] = now;
                if (state != null) rec["state"] = state;
                else if (prev == null) { rec["state"] = "idle"; rec["since"] = now; }

                rec["sessionId"] = sid;
                rec["updated"] = now;
                rec["event"] = ev;
                string cwd = Str(d, "cwd"); if (!string.IsNullOrEmpty(cwd)) rec["cwd"] = cwd;
                string tp = Str(d, "transcript_path"); if (!string.IsNullOrEmpty(tp)) rec["transcript"] = tp;

                if (!rec.ContainsKey("pid"))
                {
                    string chain;
                    int pid = Proc.FindClaudeAncestor(out chain);
                    rec["chain"] = chain;
                    if (pid > 0)
                    {
                        rec["pid"] = pid;
                        long st = Proc.StartTicks(pid);
                        if (st > 0) rec["pidStart"] = st;
                    }
                }

                string tmp = file + "." + Process.GetCurrentProcess().Id + ".tmp";
                File.WriteAllText(tmp, ser.Serialize(rec), new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(tmp, file, null, true);
                else File.Move(tmp, file);
            }
            catch (Exception ex)
            {
                try
                {
                    Directory.CreateDirectory(Paths.Root);
                    File.AppendAllText(Paths.HookLog, DateTime.Now.ToString("s") + " " + ex + Environment.NewLine);
                }
                catch { }
            }
            return 0; // never block or fail Claude
        }

        public static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToString(v);
            return null;
        }

        public static string SafeName(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }
    }

    static class Proc
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32
        {
            public uint dwSize; public uint cntUsage; public uint th32ProcessID; public IntPtr th32DefaultHeapID;
            public uint th32ModuleID; public uint cntThreads; public uint th32ParentProcessID; public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        // Walks up the parent chain from this process and returns the first claude.exe (falls back to node.exe).
        public static int FindClaudeAncestor(out string chain)
        {
            var parent = new Dictionary<int, int>();
            var name = new Dictionary<int, string>();
            IntPtr snap = CreateToolhelp32Snapshot(0x2, 0);
            try
            {
                var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32)) };
                if (Process32FirstW(snap, ref e))
                {
                    do { parent[(int)e.th32ProcessID] = (int)e.th32ParentProcessID; name[(int)e.th32ProcessID] = e.szExeFile; }
                    while (Process32NextW(snap, ref e));
                }
            }
            finally { CloseHandle(snap); }

            var names = new List<string>();
            int cur = Process.GetCurrentProcess().Id, nodePid = 0;
            for (int i = 0; i < 40; i++)
            {
                int p;
                if (!parent.TryGetValue(cur, out p) || p == 0 || p == cur) break;
                cur = p;
                string n;
                if (!name.TryGetValue(cur, out n)) break;
                names.Add(n + ":" + cur);
                if (n.Equals("claude.exe", StringComparison.OrdinalIgnoreCase)) { chain = string.Join(" > ", names); return cur; }
                if (nodePid == 0 && n.Equals("node.exe", StringComparison.OrdinalIgnoreCase)) nodePid = cur;
            }
            chain = string.Join(" > ", names);
            return nodePid;
        }

        public static long StartTicks(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return p.StartTime.ToUniversalTime().Ticks; }
            catch { return 0; }
        }

        public static bool IsAlive(int pid, long startTicks)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (p.HasExited) return false;
                    if (startTicks <= 0) return true;
                    long st = p.StartTime.ToUniversalTime().Ticks;
                    return Math.Abs(st - startTicks) < TimeSpan.TicksPerSecond * 2; // guard against pid reuse
                }
            }
            catch (ArgumentException) { return false; }
            catch { return true; } // access denied etc: assume alive
        }
    }

    // ---------------------------------------------------------------- model

    enum ChatState { Waiting = 0, Completed = 1, Working = 2, Idle = 3 }

    class Chat
    {
        public string Id, Title, Cwd, Transcript, File;
        public ChatState State;
        public DateTime Since;
    }

    static class Store
    {
        static readonly JavaScriptSerializer Ser = new JavaScriptSerializer();
        static readonly Dictionary<string, Tuple<long, string>> TitleCache = new Dictionary<string, Tuple<long, string>>();
        static readonly Regex CustomRx = new Regex("\"customTitle\"\\s*:\\s*(\"(?:[^\"\\\\]|\\\\.)*\")", RegexOptions.Compiled);
        static readonly Regex AiRx = new Regex("\"aiTitle\"\\s*:\\s*(\"(?:[^\"\\\\]|\\\\.)*\")", RegexOptions.Compiled);
        static readonly Regex PromptRx = new Regex("\"lastPrompt\"\\s*:\\s*(\"(?:[^\"\\\\]|\\\\.)*\")", RegexOptions.Compiled);

        // Claude Code's own live-session registry: %USERPROFILE%\.claude\sessions\<pid>.json
        static readonly string Registry = Path.Combine(Paths.ClaudeHome, "sessions");
        static readonly string Projects = Path.Combine(Paths.ClaudeHome, "projects");
        static readonly Dictionary<string, string> TranscriptCache = new Dictionary<string, string>();

        class RegEntry { public int Pid; public string SessionId, Cwd, Status; public DateTime StatusAt; }

        static List<RegEntry> LoadRegistry()
        {
            var res = new List<RegEntry>();
            if (!Directory.Exists(Registry)) return res;
            foreach (string f in Directory.GetFiles(Registry, "*.json"))
            {
                try
                {
                    var r = Ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                    if (r == null) continue;
                    int pid = (int)ToLong(r, "pid");
                    string sid = Hook.Str(r, "sessionId");
                    if (pid <= 0 || string.IsNullOrEmpty(sid)) continue;
                    long procStart = 0;
                    long.TryParse(Hook.Str(r, "procStart") ?? "", out procStart);
                    long startTicks = 0;
                    try { if (procStart > 0) startTicks = DateTime.FromFileTimeUtc(procStart).Ticks; } catch { }
                    if (!Proc.IsAlive(pid, startTicks)) continue; // stale file from a closed chat
                    long ms = ToLong(r, "statusUpdatedAt");
                    if (ms == 0) ms = ToLong(r, "updatedAt");
                    res.Add(new RegEntry
                    {
                        Pid = pid,
                        SessionId = sid,
                        Cwd = Hook.Str(r, "cwd") ?? "",
                        Status = (Hook.Str(r, "status") ?? "").ToLowerInvariant(),
                        StatusAt = ms > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms) : DateTime.UtcNow
                    });
                }
                catch { }
            }
            return res;
        }

        static string FindTranscript(string sessionId)
        {
            string p;
            if (TranscriptCache.TryGetValue(sessionId, out p) && p != null && File.Exists(p)) return p;
            p = null;
            try
            {
                if (Directory.Exists(Projects))
                    foreach (string d in Directory.GetDirectories(Projects))
                    {
                        string cand = Path.Combine(d, sessionId + ".jsonl");
                        if (File.Exists(cand)) { p = cand; break; }
                    }
            }
            catch { }
            TranscriptCache[sessionId] = p;
            return p;
        }

        static ChatState FromRegistry(string status)
        {
            if (status == "busy" || status == "working" || status == "running") return ChatState.Working;
            if (status.Contains("wait") || status.Contains("input") || status.Contains("permission") || status.Contains("attention"))
                return ChatState.Waiting;
            return ChatState.Idle;
        }

        public static List<Chat> Load()
        {
            DateTime now = DateTime.UtcNow;
            var registry = LoadRegistry();
            var regBySid = new Dictionary<string, RegEntry>();
            var regPids = new Dictionary<int, string>();
            foreach (var e in registry) { regBySid[e.SessionId] = e; regPids[e.Pid] = e.SessionId; }

            var bySid = new Dictionary<string, Chat>();

            // 1. hook records (fine-grained: waiting / completed)
            if (Directory.Exists(Paths.Sessions))
            {
                foreach (string f in Directory.GetFiles(Paths.Sessions, "*.json"))
                {
                    Dictionary<string, object> r;
                    try { r = Ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f)); }
                    catch { continue; }
                    if (r == null) continue;

                    string sid = Hook.Str(r, "sessionId");
                    DateTime updated = new DateTime(ToLong(r, "updated"), DateTimeKind.Utc);
                    int pid = (int)ToLong(r, "pid");
                    bool alive = pid > 0 ? Proc.IsAlive(pid, ToLong(r, "pidStart")) : (now - updated) < AppInfo.OrphanMaxAge;
                    string regSid;
                    // same process moved on to a new session (/clear, /resume): old record is stale
                    if (alive && pid > 0 && regPids.TryGetValue(pid, out regSid) && regSid != sid) alive = false;
                    if (!alive || string.IsNullOrEmpty(sid)) { TryDelete(f); continue; }

                    var c = new Chat
                    {
                        Id = sid,
                        Cwd = Hook.Str(r, "cwd") ?? "",
                        Transcript = Hook.Str(r, "transcript"),
                        File = f,
                        Since = new DateTime(Math.Max(ToLong(r, "since"), 1), DateTimeKind.Utc)
                    };
                    switch (Hook.Str(r, "state"))
                    {
                        case "working": c.State = ChatState.Working; break;
                        case "waiting": c.State = ChatState.Waiting; break;
                        case "completed": c.State = ChatState.Completed; break;
                        default: c.State = ChatState.Idle; break;
                    }

                    RegEntry reg;
                    if (regBySid.TryGetValue(sid, out reg) && reg.StatusAt > updated.AddSeconds(2))
                    {
                        // Claude's registry saw something newer than our last hook event
                        ChatState rs = FromRegistry(reg.Status);
                        if (rs == ChatState.Idle && (c.State == ChatState.Working || c.State == ChatState.Waiting))
                        { c.State = ChatState.Idle; c.Since = reg.StatusAt; } // e.g. Esc interrupt, no Stop hook
                        else if (rs == ChatState.Working && c.State != ChatState.Working && c.State != ChatState.Waiting)
                        { c.State = ChatState.Working; c.Since = reg.StatusAt; }
                    }
                    else if (reg == null && c.State == ChatState.Working && now - updated > AppInfo.StaleWorking && now - TranscriptWrite(c.Transcript) > AppInfo.StaleWorking)
                        c.State = ChatState.Idle;

                    bySid[sid] = c;
                }
            }

            // 2. live chats with no hook record yet (opened before Lantern was installed, or quiet since)
            foreach (var e in registry)
            {
                if (bySid.ContainsKey(e.SessionId)) continue;
                bySid[e.SessionId] = new Chat
                {
                    Id = e.SessionId,
                    Cwd = e.Cwd,
                    Transcript = FindTranscript(e.SessionId),
                    File = null,
                    State = FromRegistry(e.Status),
                    Since = e.StatusAt
                };
            }

            var list = new List<Chat>();
            foreach (var c in bySid.Values)
            {
                if (c.State == ChatState.Completed && now - c.Since > AppInfo.CompletedToIdle)
                {
                    c.State = ChatState.Idle;
                    c.Since += AppInfo.CompletedToIdle;
                }
                if (string.IsNullOrEmpty(c.Transcript)) c.Transcript = FindTranscript(c.Id);
                c.Title = TitleFor(c);
                list.Add(c);
            }
            return list.OrderBy(x => (int)x.State).ThenByDescending(x => x.Since).ToList();
        }

        // ---- last output (for the expanded row)

        static readonly Dictionary<string, Tuple<long, string>> OutputCache = new Dictionary<string, Tuple<long, string>>();
        static readonly JavaScriptSerializer BigSer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };
        const int MaxSummaryChars = 700;

        // Latest thing Claude said in the chat: the last assistant text block, or the pending
        // AskUserQuestion if that came after it.
        public static string LastOutput(string transcript)
        {
            if (string.IsNullOrEmpty(transcript)) return "No transcript found for this chat.";
            try
            {
                var fi = new FileInfo(transcript);
                if (!fi.Exists) return "No transcript found for this chat.";
                Tuple<long, string> cached;
                if (OutputCache.TryGetValue(transcript, out cached) && cached.Item1 == fi.Length) return cached.Item2;

                string text;
                using (var fs = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long take = Math.Min(fs.Length, 4L * 1024 * 1024);
                    fs.Seek(-take, SeekOrigin.End);
                    var buf = new byte[take];
                    int read = 0;
                    while (read < take) { int n = fs.Read(buf, read, (int)take - read); if (n <= 0) break; read += n; }
                    text = Encoding.UTF8.GetString(buf, 0, read);
                }

                string result = null;
                var lines = text.Split('\n');
                for (int i = lines.Length - 1; i >= 0 && result == null; i--)
                {
                    string line = lines[i];
                    if (line.IndexOf("\"type\":\"assistant\"", StringComparison.Ordinal) < 0) continue;
                    Dictionary<string, object> entry;
                    try { entry = BigSer.Deserialize<Dictionary<string, object>>(line); } catch { continue; }
                    if (entry == null || Hook.Str(entry, "type") != "assistant") continue;
                    object msgObj;
                    if (!entry.TryGetValue("message", out msgObj)) continue;
                    var msg = msgObj as Dictionary<string, object>;
                    object contentObj;
                    if (msg == null || !msg.TryGetValue("content", out contentObj)) continue;
                    var content = contentObj as System.Collections.ArrayList;
                    if (content == null) continue;
                    for (int b = content.Count - 1; b >= 0 && result == null; b--)
                    {
                        var block = content[b] as Dictionary<string, object>;
                        if (block == null) continue;
                        string bt = Hook.Str(block, "type");
                        if (bt == "text")
                        {
                            string t = Hook.Str(block, "text");
                            if (!string.IsNullOrWhiteSpace(t)) result = CleanMarkdown(t);
                        }
                        else if (bt == "tool_use" && Hook.Str(block, "name") == "AskUserQuestion")
                        {
                            result = QuestionText(block);
                        }
                    }
                }
                if (string.IsNullOrEmpty(result)) result = "No output yet.";
                OutputCache[transcript] = Tuple.Create(fi.Length, result);
                return result;
            }
            catch (Exception ex) { return "Could not read transcript: " + ex.Message; }
        }

        static string QuestionText(Dictionary<string, object> block)
        {
            var sb = new StringBuilder("Question:");
            try
            {
                var input = block["input"] as Dictionary<string, object>;
                var qs = input["questions"] as System.Collections.ArrayList;
                foreach (var qo in qs)
                {
                    var q = qo as Dictionary<string, object>;
                    if (q == null) continue;
                    sb.Append("\n").Append(Hook.Str(q, "question"));
                    var opts = q.ContainsKey("options") ? q["options"] as System.Collections.ArrayList : null;
                    if (opts != null)
                        foreach (var oo in opts)
                        {
                            var o = oo as Dictionary<string, object>;
                            if (o != null) sb.Append("\n  \u2022 ").Append(Hook.Str(o, "label"));
                        }
                }
            }
            catch { }
            return Truncate(sb.ToString());
        }

        static readonly Regex FenceRx = new Regex("^\\s*```.*$", RegexOptions.Multiline);
        static readonly Regex HeadingRx = new Regex("^\\s{0,3}#{1,6}\\s*", RegexOptions.Multiline);
        static readonly Regex TableSepRx = new Regex("^\\s*\\|?\\s*:?-{3,}.*$", RegexOptions.Multiline);
        static readonly Regex BulletRx = new Regex("^(\\s*)[-*+]\\s+", RegexOptions.Multiline);
        static readonly Regex LinkRx = new Regex("\\[([^\\]]+)\\]\\([^)]*\\)");
        static readonly Regex BlankRx = new Regex("\\n{3,}");

        static string CleanMarkdown(string s)
        {
            s = s.Replace("\r", "");
            s = FenceRx.Replace(s, "");
            s = TableSepRx.Replace(s, "");
            s = HeadingRx.Replace(s, "");
            s = BulletRx.Replace(s, "$1\u2022 ");
            s = LinkRx.Replace(s, "$1");
            s = s.Replace("**", "").Replace("__", "").Replace("`", "");
            s = Regex.Replace(s, "^\\s*\\|\\s*|\\s*\\|\\s*$", "", RegexOptions.Multiline);
            s = s.Replace(" | ", "  \u00B7  ");
            s = BlankRx.Replace(s, "\n\n").Trim();
            return Truncate(s);
        }

        static string Truncate(string s)
        {
            if (s.Length <= MaxSummaryChars) return s;
            int cut = s.LastIndexOf(' ', MaxSummaryChars);
            if (cut < MaxSummaryChars / 2) cut = MaxSummaryChars;
            return s.Substring(0, cut).TrimEnd() + " \u2026";
        }

        static DateTime TranscriptWrite(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) return File.GetLastWriteTimeUtc(path); } catch { }
            return DateTime.MinValue;
        }

        static string TitleFor(Chat c)
        {
            string fallback = "New chat";
            if (string.IsNullOrEmpty(c.Transcript)) return fallback;
            try
            {
                var fi = new FileInfo(c.Transcript);
                if (!fi.Exists) return fallback;
                Tuple<long, string> cached;
                if (TitleCache.TryGetValue(c.Transcript, out cached) && cached.Item1 == fi.Length) return cached.Item2;

                string text;
                using (var fs = new FileStream(c.Transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long take = Math.Min(fs.Length, 2L * 1024 * 1024);
                    fs.Seek(-take, SeekOrigin.End);
                    var buf = new byte[take];
                    int read = 0;
                    while (read < take) { int n = fs.Read(buf, read, (int)take - read); if (n <= 0) break; read += n; }
                    text = Encoding.UTF8.GetString(buf, 0, read);
                }
                string title = LastMatch(CustomRx, text) ?? LastMatch(AiRx, text);
                if (title == null && cached != null && cached.Item2 != fallback) title = cached.Item2;
                if (title == null)
                {
                    string p = LastMatch(PromptRx, text);
                    if (!string.IsNullOrEmpty(p)) title = p.Replace('\n', ' ').Replace('\r', ' ').Trim();
                }
                if (string.IsNullOrEmpty(title)) title = fallback;
                TitleCache[c.Transcript] = Tuple.Create(fi.Length, title);
                return title;
            }
            catch { return fallback; }
        }

        static string LastMatch(Regex rx, string text)
        {
            var ms = rx.Matches(text);
            if (ms.Count == 0) return null;
            try { return Ser.Deserialize<string>(ms[ms.Count - 1].Groups[1].Value); } catch { return null; }
        }

        static long ToLong(Dictionary<string, object> r, string key)
        {
            object v;
            if (r.TryGetValue(key, out v) && v != null) { try { return Convert.ToInt64(v); } catch { } }
            return 0;
        }

        public static void TryDelete(string f) { try { File.Delete(f); } catch { } }
    }

    // ---------------------------------------------------------------- UI

    static class Theme
    {
        public static readonly Color Back = Color.FromArgb(24, 24, 27);
        public static readonly Color Header = Color.FromArgb(33, 33, 37);
        public static readonly Color Border = Color.FromArgb(63, 63, 70);
        public static readonly Color Hover = Color.FromArgb(39, 39, 44);
        public static readonly Color Text = Color.FromArgb(236, 236, 240);
        public static readonly Color Muted = Color.FromArgb(150, 150, 160);

        public static Color For(ChatState s)
        {
            switch (s)
            {
                case ChatState.Working: return Color.FromArgb(245, 158, 11);   // orange
                case ChatState.Waiting: return Color.FromArgb(59, 130, 246);   // blue
                case ChatState.Completed: return Color.FromArgb(34, 197, 94);  // green
                default: return Color.FromArgb(239, 68, 68);                   // red
            }
        }

        public static string Label(ChatState s)
        {
            switch (s)
            {
                case ChatState.Working: return "Working";
                case ChatState.Waiting: return "Waiting for you";
                case ChatState.Completed: return "Just completed";
                default: return "Idle";
            }
        }
    }

    class LanternForm : Form
    {
        [ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IVirtualDesktopManager
        {
            [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr hwnd, out bool onCurrent);
            [PreserveSig] int GetWindowDesktopId(IntPtr hwnd, out Guid desktopId);
            [PreserveSig] int MoveWindowToDesktop(IntPtr hwnd, ref Guid desktopId);
        }
        [ComImport, Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")] class VirtualDesktopManagerClass { }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer refreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly System.Windows.Forms.Timer fastTimer = new System.Windows.Forms.Timer { Interval = 120 };
        readonly EventWaitHandle showEvent;
        IVirtualDesktopManager vdm;
        Bitmap logo;
        IntPtr trayIconHandle = IntPtr.Zero;
        ChatState? trayState;
        int trayCount = -1;

        List<Chat> chats = new List<Chat>();
        readonly HashSet<string> dismissed = new HashSet<string>();
        string expandedId, expandedText;
        int expandedH; // pixel height of the expanded panel (0 when nothing is open)
        int hoverIndex = -1;
        bool hoverClose;
        float scale = 1f;
        double pulse;
        bool exiting;

        int HeaderH { get { return S(30); } }
        int RowH { get { return S(46); } }
        const int MaxRows = 12;

        public LanternForm(EventWaitHandle showEvent)
        {
            this.showEvent = showEvent;
            Text = AppInfo.Name;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Back;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            using (var g = CreateGraphics()) scale = g.DpiX / 96f;
            Font = new Font("Segoe UI", 9f);

            logo = LoadLogo();
            try { Icon = MakeIcon(null); } catch { }
            try { vdm = (IVirtualDesktopManager)new VirtualDesktopManagerClass(); } catch { vdm = null; }

            BuildTray();
            chats = Store.Load();
            LayoutWindow(true);

            refreshTimer.Tick += delegate { Reload(); KeepOnTop(); };
            fastTimer.Tick += delegate { OnFastTick(); };
            refreshTimer.Start();
            fastTimer.Start();

            var t = new Thread(() =>
            {
                while (true)
                {
                    showEvent.WaitOne();
                    try { BeginInvoke((Action)ShowWindow); } catch { return; }
                }
            }) { IsBackground = true };
            t.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80;       // WS_EX_TOOLWINDOW: no taskbar / alt-tab entry
                cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
                return cp;
            }
        }

        int S(int v) { return (int)Math.Round(v * scale); }

        // ---- tray

        void BuildTray()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("About", null, delegate { ShowAbout(); });
            menu.Items.Add("Help", null, delegate { ShowHelp(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Close", null, delegate { ExitApp(); });
            tray.ContextMenuStrip = menu;
            tray.Text = AppInfo.Name;
            tray.MouseClick += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                if (Visible) HideToTray(); else ShowWindow();
            };
            UpdateTray();
            tray.Visible = true;
        }

        void UpdateTray()
        {
            ChatState? top = chats.Count == 0 ? (ChatState?)null : chats.Min(c => c.State);
            if (top != trayState || trayCount != chats.Count || trayIconHandle == IntPtr.Zero)
            {
                var old = tray.Icon;
                IntPtr oldHandle = trayIconHandle;
                tray.Icon = MakeIcon(top);
                if (old != null) old.Dispose();
                if (oldHandle != IntPtr.Zero) DestroyIcon(oldHandle);
                trayState = top;
                trayCount = chats.Count;
            }
            string tip;
            if (chats.Count == 0) tip = AppInfo.Name + ": no running chats";
            else
            {
                var parts = new List<string>();
                foreach (ChatState s in new[] { ChatState.Waiting, ChatState.Completed, ChatState.Working, ChatState.Idle })
                {
                    int n = chats.Count(c => c.State == s);
                    if (n > 0) parts.Add(n + " " + Theme.Label(s).ToLowerInvariant());
                }
                tip = AppInfo.Name + "\n" + string.Join(", ", parts);
            }
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        Icon MakeIcon(ChatState? badge)
        {
            const int sz = 32;
            using (var bmp = new Bitmap(sz, sz))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.Clear(Color.Transparent);
                    g.DrawImage(logo, 0, 0, sz, sz);
                    if (badge.HasValue)
                    {
                        using (var ring = new SolidBrush(Color.FromArgb(24, 24, 27))) g.FillEllipse(ring, sz - 17, sz - 17, 17, 17);
                        using (var b = new SolidBrush(Theme.For(badge.Value))) g.FillEllipse(b, sz - 15, sz - 15, 13, 13);
                    }
                }
                IntPtr h = bmp.GetHicon();
                trayIconHandle = h;
                return (Icon)Icon.FromHandle(h).Clone();
            }
        }

        // icon.png next to the exe overrides the built-in lantern drawing.
        static Bitmap LoadLogo()
        {
            try
            {
                string p = Path.Combine(Paths.ExeDir, "icon.png");
                if (File.Exists(p)) using (var img = Image.FromFile(p)) return new Bitmap(img);
            }
            catch { }
            return DrawLantern(64);
        }

        static Bitmap DrawLantern(int size)
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.ScaleTransform(size / 64f, size / 64f);

                using (var glowPath = new GraphicsPath())
                {
                    glowPath.AddEllipse(2, 10, 60, 52);
                    using (var glow = new PathGradientBrush(glowPath))
                    {
                        glow.CenterColor = Color.FromArgb(150, 255, 196, 70);
                        glow.SurroundColors = new[] { Color.FromArgb(0, 255, 196, 70) };
                        g.FillPath(glow, glowPath);
                    }
                }
                var metal = Color.FromArgb(161, 161, 170);
                using (var handle = new Pen(metal, 4f)) g.DrawArc(handle, 22, 2, 20, 18, 180, 180);
                using (var m = new SolidBrush(metal))
                {
                    g.FillRectangle(m, 16, 12, 32, 7);
                    g.FillRectangle(m, 14, 51, 36, 7);
                }
                var body = new Rectangle(19, 19, 26, 32);
                using (var amber = new LinearGradientBrush(body, Color.FromArgb(255, 214, 120), Color.FromArgb(245, 158, 11), LinearGradientMode.Vertical))
                    g.FillRectangle(amber, body);
                using (var flame = new SolidBrush(Color.FromArgb(255, 248, 220))) g.FillEllipse(flame, 27, 26, 10, 17);
                using (var bars = new Pen(metal, 3f))
                {
                    g.DrawLine(bars, 19, 19, 19, 51);
                    g.DrawLine(bars, 45, 19, 45, 51);
                }
            }
            return bmp;
        }

        void ShowAbout()
        {
            MessageBox.Show(
                AppInfo.Name + " " + AppInfo.Version + "\n" +
                "A status light for every running Claude Code chat.\n\n" +
                "https://github.com/akibeulah/Lantern\n" +
                "MIT License\n\n" +
                "Status data: " + Paths.Sessions + "\n" +
                "Program: " + Paths.ExeDir,
                "About " + AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void ShowHelp()
        {
            MessageBox.Show(
                "Status colours\n" +
                "   Red: idle (open, nothing happening)\n" +
                "   Orange: working\n" +
                "   Blue: waiting for your answer or permission\n" +
                "   Green: just completed (turns red after " + (int)AppInfo.CompletedToIdle.TotalMinutes + " min)\n\n" +
                "Window\n" +
                "   Drag the header to move it. The window stays on top and follows you across virtual desktops.\n" +
                "   The x button hides it to the tray. Left-click the tray icon to show or hide it.\n" +
                "   Click a chat to expand it and see its latest output; click again to collapse.\n" +
                "   Right-click a chat to dismiss a stale entry.\n\n" +
                "Tray\n" +
                "   The badge on the tray icon shows the most urgent status.\n" +
                "   Right-click the tray icon for About, Help and Close (exits the app).\n\n" +
                "Every open chat is listed. Blue and green need Lantern's hooks, so chats opened " +
                "before Lantern was installed show only red or orange until their next prompt.",
                AppInfo.Name + " Help", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void ExitApp()
        {
            exiting = true;
            tray.Visible = false;
            Close();
        }

        void HideToTray() { SaveWindowPos(); Hide(); }

        void ShowWindow()
        {
            if (!Visible) Show();
            FollowDesktop();
            TopMost = true;
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            SaveWindowPos();
            tray.Visible = false;
            tray.Dispose();
            if (trayIconHandle != IntPtr.Zero) DestroyIcon(trayIconHandle);
            base.OnFormClosing(e);
        }

        // ---- refresh / layout

        void Reload()
        {
            try
            {
                var loaded = Store.Load();
                // a dismissed chat comes back once it does something new
                foreach (var c in loaded.Where(c => dismissed.Contains(c.Id) && c.State != ChatState.Idle).ToList()) dismissed.Remove(c.Id);
                chats = loaded.Where(c => !dismissed.Contains(c.Id)).ToList();
            }
            catch { }
            RefreshExpanded();
            UpdateTray();
            LayoutWindow(false);
            Invalidate();
        }

        void OnFastTick()
        {
            pulse += 0.12;
            if (Visible && chats.Any(c => c.State == ChatState.Working || c.State == ChatState.Waiting)) Invalidate();
            FollowDesktop();
        }

        // Keep the window on whatever virtual desktop is active (documented IVirtualDesktopManager; works for our own windows).
        void FollowDesktop()
        {
            if (vdm == null || !Visible || !IsHandleCreated) return;
            try
            {
                bool on;
                if (vdm.IsWindowOnCurrentVirtualDesktop(Handle, out on) != 0 || on) return;
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == Handle) return;
                Guid id;
                if (vdm.GetWindowDesktopId(fg, out id) != 0 || id == Guid.Empty) return;
                vdm.MoveWindowToDesktop(Handle, ref id);
            }
            catch { }
        }

        // ---- accordion

        Font summaryFont;
        Font SummaryFont { get { return summaryFont ?? (summaryFont = new Font("Segoe UI", 8.5f)); } }
        int SummaryTextX { get { return S(34); } }
        int SummaryTextW { get { return S(320) - SummaryTextX - S(14); } }
        int MaxSummaryH { get { return S(220); } }

        void ToggleExpand(Chat c)
        {
            expandedId = expandedId == c.Id ? null : c.Id;
            RefreshExpanded();
            LayoutWindow(false);
            Invalidate();
        }

        void RefreshExpanded()
        {
            Chat c = expandedId == null ? null : chats.FirstOrDefault(x => x.Id == expandedId);
            if (c == null) { expandedId = null; expandedText = null; expandedH = 0; return; }
            try { expandedText = Store.LastOutput(c.Transcript); } catch (Exception ex) { expandedText = ex.Message; }
            using (var g = CreateGraphics())
            {
                var sz = g.MeasureString(expandedText, SummaryFont, SummaryTextW);
                expandedH = Math.Min(MaxSummaryH, (int)Math.Ceiling(sz.Height)) + S(16);
            }
        }

        int VisibleRows { get { return Math.Min(chats.Count, MaxRows); } }

        int RowTop(int i)
        {
            int top = HeaderH + i * RowH;
            if (expandedId != null)
            {
                int ei = chats.FindIndex(x => x.Id == expandedId);
                if (ei >= 0 && ei < i) top += expandedH;
            }
            return top;
        }

        int RowFullH(int i) { return RowH + (chats[i].Id == expandedId ? expandedH : 0); }

        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        // Other topmost windows (full-screen Remote Desktop, some players) go above us when activated;
        // re-assert our place without taking focus.
        void KeepOnTop()
        {
            if (!Visible || !IsHandleCreated || GetForegroundWindow() == Handle) return;
            const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
            SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }

        void LayoutWindow(bool initial)
        {
            int rows = Math.Max(1, VisibleRows);
            int w = S(320), h = HeaderH + rows * RowH + (expandedId != null ? expandedH : 0) + S(4);
            if (initial)
            {
                Point? saved = LoadWindowPos();
                var wa = Screen.PrimaryScreen.WorkingArea;
                Point p = saved ?? new Point(wa.Right - w - S(16), wa.Bottom - h - S(16));
                Bounds = Clamp(new Rectangle(p, new Size(w, h)));
            }
            else if (Size.Width != w || Size.Height != h)
            {
                // grow upward if the window sits in the lower half of the screen
                var wa = Screen.FromControl(this).WorkingArea;
                var r = new Rectangle(Location, new Size(w, h));
                if (Top + Height / 2 > wa.Top + wa.Height / 2) r.Y = Bottom - h;
                Bounds = Clamp(r);
            }
            else
            {
                var c = Clamp(Bounds); // screen / taskbar layout changed (RDP, docking)
                if (c != Bounds) Bounds = c;
            }
        }

        Rectangle Clamp(Rectangle r)
        {
            var wa = Screen.FromRectangle(r).WorkingArea;
            r.X = Math.Max(wa.Left, Math.Min(r.X, wa.Right - r.Width));
            r.Y = Math.Max(wa.Top, Math.Min(r.Y, wa.Bottom - r.Height));
            return r;
        }

        Point? LoadWindowPos()
        {
            try
            {
                var parts = File.ReadAllText(Paths.WindowState).Split(',');
                return new Point(int.Parse(parts[0]), int.Parse(parts[1]));
            }
            catch { return null; }
        }

        void SaveWindowPos()
        {
            try { Directory.CreateDirectory(Paths.Root); File.WriteAllText(Paths.WindowState, Left + "," + Top); } catch { }
        }

        // ---- painting

        Rectangle CloseRect { get { return new Rectangle(Width - S(30), 0, S(30), HeaderH); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // header
            using (var hb = new SolidBrush(Theme.Header)) g.FillRectangle(hb, 0, 0, Width, HeaderH);
            int x = S(10);
            if (logo != null) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(logo, x, (HeaderH - S(16)) / 2, S(16), S(16)); x += S(22); }
            using (var hf = new Font("Segoe UI Semibold", 9f))
            using (var tb = new SolidBrush(Theme.Text))
            using (var mb = new SolidBrush(Theme.Muted))
            {
                string title = AppInfo.Name;
                var sz = g.MeasureString(title, hf);
                g.DrawString(title, hf, tb, x, (HeaderH - sz.Height) / 2);
                g.DrawString(chats.Count.ToString(), Font, mb, x + sz.Width + S(2), (HeaderH - sz.Height) / 2 + S(1));
            }
            var cr = CloseRect;
            if (hoverClose) using (var b = new SolidBrush(Color.FromArgb(196, 43, 28))) g.FillRectangle(b, cr);
            using (var p = new Pen(hoverClose ? Color.White : Theme.Muted, Math.Max(1f, 1.3f * scale)))
            {
                int cx = cr.X + cr.Width / 2, cy = cr.Y + cr.Height / 2, d = S(4);
                g.DrawLine(p, cx - d, cy - d, cx + d, cy + d);
                g.DrawLine(p, cx - d, cy + d, cx + d, cy - d);
            }

            // rows
            if (chats.Count == 0)
            {
                using (var mb = new SolidBrush(Theme.Muted))
                {
                    var r = new RectangleF(0, HeaderH, Width, RowH);
                    g.DrawString("No running chats", Font, mb, r, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
                }
            }
            using (var titleFont = new Font("Segoe UI Semibold", 9.5f))
            using (var subFont = new Font("Segoe UI", 8.25f))
            {
                for (int i = 0; i < Math.Min(chats.Count, MaxRows); i++)
                    DrawRow(g, chats[i], i, titleFont, subFont);
            }

            using (var bp = new Pen(Theme.Border)) g.DrawRectangle(bp, 0, 0, Width - 1, Height - 1);
        }

        void DrawRow(Graphics g, Chat c, int i, Font titleFont, Font subFont)
        {
            int top = RowTop(i);
            bool expanded = c.Id == expandedId;
            var row = new Rectangle(0, top, Width, RowH);
            if (i == hoverIndex || expanded) using (var hb = new SolidBrush(Theme.Hover)) g.FillRectangle(hb, new Rectangle(0, top, Width, RowFullH(i)));

            // chevron (right = collapsed, down = expanded)
            using (var cp = new Pen(Theme.Muted, Math.Max(1f, 1.3f * scale)))
            {
                int cx = Width - S(16), cy = top + RowH / 2, d = S(3);
                if (expanded) g.DrawLines(cp, new[] { new Point(cx - d, cy - d / 2), new Point(cx, cy + d / 2 + 1), new Point(cx + d, cy - d / 2) });
                else g.DrawLines(cp, new[] { new Point(cx - d / 2, cy - d), new Point(cx + d / 2 + 1, cy), new Point(cx - d / 2, cy + d) });
            }

            if (expanded && expandedText != null)
            {
                var panel = new Rectangle(SummaryTextX - S(8), top + RowH - S(4), Width - SummaryTextX - S(4), expandedH - S(6));
                using (var pb = new SolidBrush(Color.FromArgb(30, 30, 34))) g.FillRectangle(pb, panel);
                using (var ap = new SolidBrush(Theme.For(c.State))) g.FillRectangle(ap, panel.X, panel.Y, Math.Max(2, S(2)), panel.Height);
                var sf = new StringFormat(StringFormatFlags.LineLimit) { Trimming = StringTrimming.EllipsisWord };
                using (var tb = new SolidBrush(Color.FromArgb(205, 205, 212)))
                    g.DrawString(expandedText, SummaryFont, tb, new RectangleF(SummaryTextX, panel.Y + S(6), SummaryTextW, panel.Height - S(10)), sf);
            }
            if (i > 0) using (var sp = new Pen(Color.FromArgb(40, 40, 46))) g.DrawLine(sp, S(10), top, Width - S(10), top);

            Color col = Theme.For(c.State);
            int dot = S(10), dx = S(12), dy = top + (RowH - dot) / 2;
            if (c.State == ChatState.Working || c.State == ChatState.Waiting)
            {
                double speed = c.State == ChatState.Waiting ? 1.6 : 1.0;
                int alpha = (int)(70 * (0.5 + 0.5 * Math.Sin(pulse * speed * 2)));
                int grow = S(4);
                using (var halo = new SolidBrush(Color.FromArgb(alpha, col))) g.FillEllipse(halo, dx - grow, dy - grow, dot + 2 * grow, dot + 2 * grow);
            }
            using (var db = new SolidBrush(col)) g.FillEllipse(db, dx, dy, dot, dot);

            int tx = dx + dot + S(12);
            int tw = Width - tx - S(28);
            var fmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
            using (var tb = new SolidBrush(Theme.Text))
                g.DrawString(c.Title, titleFont, tb, new RectangleF(tx, top + S(6), tw, S(18)), fmt);

            string label = Theme.Label(c.State);
            using (var sb = new SolidBrush(col))
                g.DrawString(label, subFont, sb, tx, top + S(25));
            float lw = g.MeasureString(label, subFont).Width;
            string folder = "";
            try { folder = string.IsNullOrEmpty(c.Cwd) ? "" : Path.GetFileName(c.Cwd.TrimEnd('\\', '/')); } catch { }
            if (string.IsNullOrEmpty(folder)) folder = c.Cwd;
            string rest = "  \u00B7  " + Ago(DateTime.UtcNow - c.Since) + (string.IsNullOrEmpty(folder) ? "" : "  \u00B7  " + folder);
            using (var mb = new SolidBrush(Theme.Muted))
                g.DrawString(rest, subFont, mb, new RectangleF(tx + lw - S(2), top + S(25), tw - lw, S(16)), fmt);
        }

        static string Ago(TimeSpan t)
        {
            if (t.TotalSeconds < 0) t = TimeSpan.Zero;
            if (t.TotalMinutes < 1) return (int)t.TotalSeconds + "s";
            if (t.TotalHours < 1) return (int)t.TotalMinutes + "m";
            if (t.TotalDays < 1) return (int)t.TotalHours + "h " + t.Minutes + "m";
            return (int)t.TotalDays + "d";
        }

        // ---- mouse

        int RowAt(Point p)
        {
            if (p.Y < HeaderH) return -1;
            for (int i = 0; i < VisibleRows; i++)
            {
                int t = RowTop(i);
                if (p.Y >= t && p.Y < t + RowFullH(i)) return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hi = RowAt(e.Location);
            bool hc = CloseRect.Contains(e.Location);
            if (hi != hoverIndex || hc != hoverClose)
            {
                hoverIndex = hi; hoverClose = hc; Invalidate();
                tip.SetToolTip(this, hi >= 0 ? chats[hi].Title + "\n" + chats[hi].Cwd : "");
            }
        }
        readonly ToolTip tip = new ToolTip();

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverIndex = -1; hoverClose = false; Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && e.Y < HeaderH && !CloseRect.Contains(e.Location))
            {
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); // drag by header
                SaveWindowPos();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && CloseRect.Contains(e.Location)) { HideToTray(); return; }
            if (e.Button == MouseButtons.Left)
            {
                int li = RowAt(e.Location);
                if (li >= 0) ToggleExpand(chats[li]);
                return;
            }
            if (e.Button == MouseButtons.Right)
            {
                int i = RowAt(e.Location);
                if (i < 0) return;
                var chat = chats[i];
                var m = new ContextMenuStrip();
                m.Items.Add("Dismiss \"" + (chat.Title.Length > 40 ? chat.Title.Substring(0, 40) + "..." : chat.Title) + "\"", null,
                    delegate { if (chat.File != null) Store.TryDelete(chat.File); dismissed.Add(chat.Id); Reload(); });
                m.Items.Add("Copy folder path", null, delegate { try { Clipboard.SetText(chat.Cwd ?? ""); } catch { } });
                m.Show(this, e.Location);
            }
        }
    }
}

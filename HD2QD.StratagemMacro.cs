// StratagemMacro companion, reworked as a HD2 Mod Quick Deploy plugin.
//
// Updated to companion 0.7.2 behavior:
//   * Request.Problem / refused bad_request
//   * NoCallKey: Windows/menu/sleep/browser/volume/media/launch keys refused
//   * 8192-byte link file limit
//   * cancel and keys requests are done even when late; stale applies only to calls
//   * repress release wait capped at 100 ms
//   * link file time/length polling during waits so cancel/supersede still stops keys
//   * input_settings.config empty/half-written retry logic
//
// Build as a class library (the manager loads HD2QD.StratagemMacro.dll):
//   csc /nologo /optimize /target:library /out:HD2QD.StratagemMacro.dll
//       /reference:PresentationCore.dll /reference:PresentationFramework.dll /reference:WindowsBase.dll
//       HD2QD.StratagemMacro.cs
// Add it in the manager's "plugins" page (the puzzle button by the gear) or with: hd2qd plugin-add <file>

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using System.Reflection;
using System.Windows.Threading;

[assembly: AssemblyTitle("HD2QD.StratagemMacro")]
[assembly: AssemblyProduct("Stratagem Macro Companion")]
[assembly: AssemblyDescription("Presses stratagem codes for the StratagemMacro mod")]
[assembly: AssemblyVersion("0.7.2.0")]
[assembly: AssemblyFileVersion("0.7.2.0")]

namespace HD2QD.StratagemMacro
{
    // The plugin the manager calls by name. It is the only public type in the assembly.
    public class Plugin
    {
        // ---- required members -------------------------------------------------------------
        public const int Api = 2;
        public const string Kind = "window";

        public static string Title(string lang) { return Words.Get(lang, "title"); }
        public static string Summary(string lang) { return Words.Get(lang, "summary"); }

        // A companion runs in the background and needs no in-game window of its own.
        public const string OverlayKey = "";

        // ---- optional: command line -------------------------------------------------------
        public static readonly string[][] Commands =
        {
            new[] { "stratagem-companion", "Report the companion's state, or check the link protocol (--selftest / --parse <file>)" },
        };

        public static int Run(string command, string[] args, TextWriter output, Dictionary<string, object> host)
        {
            if (command != "stratagem-companion") return 2;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--selftest") return SelfTest.Run(output);
                if (args[i] == "--parse" && i + 1 < args.Length) return ParseFile(output, args[i + 1]);
            }
            lock (gate)
            {
                output.WriteLine("Stratagem Macro Companion " + Version);
                if (worker == null) output.WriteLine("  " + Words.Get(host["lang"] as string, "state_stopped"));
                else output.WriteLine("  " + Words.Get(host["lang"] as string, "state_running"));
                if (!string.IsNullOrEmpty(linkPath)) output.WriteLine("  link:   " + linkPath);
                if (!string.IsNullOrEmpty(statusPath)) output.WriteLine("  status: " + statusPath);
                if (!string.IsNullOrEmpty(keysPath)) output.WriteLine("  keys:   " + keysPath);
            }
            return 0;
        }

        // ---- optional: background start ---------------------------------------------------
        public static bool Start(Dictionary<string, object> host)
        {
            Prepare(host);
            EnsureWorker(host);
            return true;
        }

        // ---- window: Open -----------------------------------------------------------------
        static Action showTab;

        public static void Open(Window owner, Dictionary<string, object> host)
        {
            if (showTab != null) { showTab(); return; }
            Prepare(host);
            EnsureWorker(host);

            string lang = Lang(host);
            FrameworkElement content = MakeContent(host);

            if (host.TryGetValue("tab", out var t)
                && t is Func<string, FrameworkElement, Action, Dictionary<string, object>> tab)
            {
                var handle = tab(Title(lang), content, OnTabClosed);
                showTab = handle != null && handle.TryGetValue("show", out var show) ? show as Action : null;
                return;
            }
            if (host.TryGetValue("window", out var w)
                && w is Func<string, FrameworkElement, Window> window)
            {
                window(Title(lang), content).Show();
            }
        }

        static void OnTabClosed()
        {
            showTab = null;
            logBox = null;
            dispatcher = null;
            if (statusTimer != null) { statusTimer.Stop(); statusTimer = null; }
        }

        static string StatusLine(string lang)
        {
            bool alive = worker != null && worker.IsAlive;
            if (alive) return Words.Get(lang, "state_running") + " " + (string.IsNullOrEmpty(watchDir) ? "" : watchDir);
            if (!pathsReady) return Words.Get(lang, "no_dir");
            return Words.Get(lang, "state_stopped");
        }

        // ---- the interface ----------------------------------------------------------------
        static TextBox logBox;
        static TextBlock stateLine;
        static Dispatcher dispatcher;
        static DispatcherTimer statusTimer;

        static FrameworkElement MakeContent(Dictionary<string, object> host)
        {
            string lang = Lang(host);
            var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16), MaxWidth = 720 };

            var head = new TextBlock
            {
                Text = Title(lang),
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush(host, "Ink"),
            };
            panel.Children.Add(head);

            var blurb = new TextBlock
            {
                Text = Summary(lang),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
                Foreground = Brush(host, "Muted"),
            };
            panel.Children.Add(blurb);

            stateLine = new TextBlock
            {
                Text = StatusLine(lang),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 10),
                Foreground = Brush(host, "Blue"),
            };
            panel.Children.Add(stateLine);

            statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            statusTimer.Tick += delegate { if (stateLine != null) stateLine.Text = StatusLine(lang); };
            statusTimer.Start();

            logBox = new TextBox
            {
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Height = 320,
                FontFamily = new FontFamily("Consolas, Microsoft YaHei UI, monospace"),
                FontSize = 13,
                BorderThickness = new Thickness(1),
                BorderBrush = Brush(host, "Grid"),
                Background = Brush(host, "Ground900"),
                Foreground = Brush(host, "Ink"),
            };
            lock (ring) foreach (string line in ring) logBox.AppendText(line + "\n");
            logBox.CaretIndex = logBox.Text.Length;
            panel.Children.Add(logBox);

            var hint = new TextBlock
            {
                Text = Words.Get(lang, "hint"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
                Foreground = Brush(host, "Muted"),
            };
            panel.Children.Add(hint);

            dispatcher = panel.Dispatcher ?? (Application.Current != null ? Application.Current.Dispatcher : null);
            return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        static Brush Brush(Dictionary<string, object> host, string key)
        {
            try
            {
                object b = Application.Current != null ? Application.Current.TryFindResource(key) : null;
                if (b is Brush brush) return brush;
            }
            catch { }
            return Brushes.Black;
        }

        // ---- shared host / paths ----------------------------------------------------------
        const string Version = "0.7.2";
        const string LinkName = "StratagemMacro-Link.txt";
        const string StatusName = "StratagemMacro-Companion.txt";
        const string KeysName = "StratagemMacro-Keys.txt";

        static readonly object gate = new object();
        static string linkPath, statusPath, keysPath, watchDir;
        static bool pathsReady;
        static Dictionary<string, object> saved;

        static void Prepare(Dictionary<string, object> host)
        {
            if (host == null) return;
            saved = host;
            if (pathsReady) return;

            string appdata = host.TryGetValue("appdata", out var a) ? a as string : null;
            if (string.IsNullOrEmpty(appdata))
                appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(appdata)) return;
            string dir = Path.Combine(appdata, "Arrowhead", "Helldivers2");
            watchDir = dir;
            linkPath = Path.Combine(dir, LinkName);
            statusPath = Path.Combine(dir, StatusName);
            keysPath = Path.Combine(dir, KeysName);
            pathsReady = true;
        }

        static string Lang(Dictionary<string, object> host)
        {
            object v = host != null && host.TryGetValue("lang", out var o) ? o : null;
            return v as string ?? "en";
        }

        // ---- the background watcher -------------------------------------------------------
        static Thread worker;

        static void EnsureWorker(Dictionary<string, object> host)
        {
            lock (gate)
            {
                if (worker != null && worker.IsAlive) return;
                worker = null;
                if (!pathsReady)
                {
                    Post(host, Words.Get(Lang(host), "no_dir"));
                    return;
                }
                if (!Directory.Exists(watchDir))
                {
                    Post(host, Words.Get(Lang(host), "no_dir") + " " + watchDir);
                    return;
                }
                var start = host;
                worker = new Thread(() => GuardedWatcher(start)) { IsBackground = true, Name = "StratagemMacro" };
                worker.Start();
            }
        }

        static void GuardedWatcher(Dictionary<string, object> host)
        {
            try
            {
                RunWatcher(host);
            }
            catch (Exception e)
            {
                Post(host, "watcher stopped by an error: " + e.Message);
            }
            finally
            {
                lock (gate) if (worker != null && !worker.IsAlive) worker = null;
            }
        }

        static void RunWatcher(Dictionary<string, object> host)
        {
            string lang = Lang(host);
            bool alone;
            using (var mutex = new Mutex(true, "Local\\StratagemMacroCompanion_" + FolderKey(watchDir), out alone))
            {
                if (!alone)
                {
                    Post(host, Words.Get(lang, "already_running"));
                    return;
                }

                Native.timeBeginPeriod(1);
                try
                {
                    using (var watcher = new FileSystemWatcher(watchDir, LinkName))
                    {
                        watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size
                            | NotifyFilters.FileName | NotifyFilters.CreationTime;
                        FileSystemEventHandler touched = delegate { linkTouched = true; Changed.Set(); };
                        watcher.Changed += touched;
                        watcher.Created += touched;
                        watcher.Renamed += delegate { linkTouched = true; Changed.Set(); };
                        watcher.EnableRaisingEvents = true;

                        // A request from before this start is never run.
                        Request current = ReadRequest();
                        lastSeq = current != null ? current.Seq : "";
                        WriteStatus(host, lang, lastSeq, "ready");
                        Post(host, Words.Get(lang, "watching") + " " + linkPath);
                        CheckKeys(host, lang);

                        while (!quitting)
                        {
                            // The watcher wakes it at once; the timeout covers a missed event.
                            bool woken = Changed.WaitOne(500);
                            linkTouched = false;
                            if (!woken && !LinkChanged()) continue;
                            Request request = ReadRequest();
                            if (request == null || request.Seq == lastSeq) continue;
                            lastSeq = request.Seq;
                            Handle(host, lang, request);
                        }
                    }
                }
                finally
                {
                    Native.timeEndPeriod(1);
                    Stopped.Set();
                }
                Post(host, Words.Get(lang, "stopped"));
            }
        }

        // request handling --------------------------------------------------------------
        const double StaleSeconds = 2.0;
        const int ReleaseMs = 100;
        const int StampEveryMs = 50;

        static string lastSeq = "";
        static volatile bool linkTouched;
        static volatile bool quitting;
        static readonly AutoResetEvent Changed = new AutoResetEvent(false);
        static readonly ManualResetEvent Stopped = new ManualResetEvent(false);
        static string lastProblem;

        static void Handle(Dictionary<string, object> host, string lang, Request request)
        {
            if (request.Problem != null)
            {
                Finish(host, lang, request, "refused bad_request", "not run, a bad request: " + request.Problem);
                return;
            }

            // A cancel and a keys request press nothing: done however late they were seen.
            if (request.Cancel)
            {
                Finish(host, lang, request, "done 0", Words.Get(lang, "done"));
                return;
            }
            if (request.Keys)
            {
                CheckKeys(host, lang);
                WriteStatus(host, lang, request.Seq, "done 0");
                return;
            }

            double age = (DateTime.UtcNow - SafeWriteTime(linkPath)).TotalSeconds;
            if (age > StaleSeconds)
            {
                Finish(host, lang, request, "refused stale", "not run: written "
                    + age.ToString("0.0", CultureInfo.InvariantCulture) + " s ago");
                return;
            }
            if (!Keys.GameInFront())
            {
                Finish(host, lang, request, "refused not_in_front", Words.Get(lang, "not_in_front"));
                return;
            }
            var clock = Stopwatch.StartNew();
            string result = Press(request);
            long ms = clock.ElapsedMilliseconds;
            if (result == null) Finish(host, lang, request, "done " + ms, Words.Get(lang, "done_in") + ms + Words.Get(lang, "ms"));
            else Finish(host, lang, request, result, result.Replace('_', ' ') + Words.Get(lang, "after") + ms + Words.Get(lang, "ms"));
        }

        // Presses the request's keys; null when every one went in, else the result to report.
        static string Press(Request request)
        {
            var pressed = new List<Step>();
            string outcome = null;
            try
            {
                foreach (Step step in request.Steps)
                {
                    outcome = Interrupted();
                    if (outcome != null) return outcome;
                    if (step.Down && step.Repress && Keys.Held(step.Vk) && !pressed.Exists(s => s.Vk == step.Vk))
                    {
                        // The player holds this key: release it first, so the press is new. The release
                        // only has to be seen by the game; the wait is at most 100 ms.
                        if (!Keys.Send(step, false, request.ScanCodesOnly)) return "failed input_refused";
                        outcome = Wait(Math.Max(16, Math.Min(step.WaitMs, ReleaseMs)));
                        if (outcome != null) return outcome;
                    }
                    if (!Keys.Send(step, step.Down, request.ScanCodesOnly)) return "failed input_refused";
                    if (step.Down) pressed.Add(step);
                    else pressed.RemoveAll(s => s.Vk == step.Vk);
                    outcome = Wait(step.WaitMs);
                    if (outcome != null) return outcome;
                }
                return null;
            }
            finally
            {
                foreach (Step step in pressed) Keys.Send(step, false, request.ScanCodesOnly);
            }
        }

        static string Interrupted()
        {
            if (quitting) return "aborted quitting";
            if (!Keys.GameInFront()) return "aborted not_in_front";
            if (linkTouched)
            {
                linkTouched = false;
                Request next = ReadRequest();
                if (next != null && next.Seq != lastSeq)
                {
                    Changed.Set();
                    return next.Cancel ? "aborted cancelled" : "aborted superseded";
                }
            }
            return null;
        }

        static string Wait(int ms)
        {
            var clock = Stopwatch.StartNew();
            long stampAt = StampEveryMs;
            while (clock.ElapsedMilliseconds < ms)
            {
                // The watcher may miss a change: look at the link file's time and length now and then
                // too, so a cancel or a newer request still stops the keys.
                if (clock.ElapsedMilliseconds >= stampAt)
                {
                    stampAt += StampEveryMs;
                    if (LinkChanged()) linkTouched = true;
                }
                string outcome = Interrupted();
                if (outcome != null) return outcome;
                Thread.Sleep(1);
            }
            return null;
        }

        static void Finish(Dictionary<string, object> host, string lang, Request request, string result, string line)
        {
            WriteStatus(host, lang, request.Seq, result);
            string label = request.Keys ? "keys" : request.Cancel ? "cancel"
                : request.Name.Length > 0 ? "call " + request.Name : "request " + request.Seq;
            Post(host, label + ": " + line);
        }

        // status / keys files -------------------------------------------------------------
        static void WriteStatus(Dictionary<string, object> host, string lang, string seq, string result)
        {
            WriteText(statusPath, Link.Status(Version, seq, result));
        }

        static void CheckKeys(Dictionary<string, object> host, string lang)
        {
            string why = null;
            string path = GameKeys.Locate(out why);
            bool there = false, folderThere = false;
            long time = 0;
            if (path != null)
            {
                try
                {
                    there = File.Exists(path);
                    if (there) time = File.GetLastWriteTimeUtc(path).Ticks;
                    folderThere = Directory.Exists(Path.GetDirectoryName(path));
                }
                catch (IOException) { return; }
                catch (UnauthorizedAccessException) { return; }
                catch (ArgumentException) { why = Words.Get(lang, "steam_unusable"); path = null; }
            }
            string seen = (path ?? "?" + why) + "|" + there + "|" + time + "|" + folderThere;
            if (seen == keysSeen) return;

            string text = null;
            if (there)
            {
                text = ReadShared(path);
                // Empty: the game is rewriting it now; read once more a moment later.
                if (text != null && text.Trim().Length == 0)
                {
                    Thread.Sleep(150);
                    text = ReadShared(path);
                }
                if (text == null || text.Trim().Length == 0) return;
            }

            string keys = GameKeys.Describe(Version, text, folderThere, why);
            if (there && keys.Contains("\nfrom none\n"))
            {
                // The game may be writing it: read once more a moment later; still unreadable,
                // read again at the next request.
                Thread.Sleep(150);
                text = ReadShared(path);
                if (text == null) return;
                keys = GameKeys.Describe(Version, text, folderThere, why);
                if (keys.Contains("\nfrom none\n")) seen = null;
            }
            if (keys != keysWritten)
            {
                if (!WriteText(keysPath, keys)) return;
                keysWritten = keys;
                Post(host, GameKeys.Summary(lang, keys));
            }
            keysSeen = seen;
        }

        static string keysSeen, keysWritten;
        static readonly Encoding Bytes = Encoding.GetEncoding(28591);

        static bool WriteText(string path, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                    }
                    return true;
                }
                catch (IOException) { Thread.Sleep(2); }
                catch (UnauthorizedAccessException) { Thread.Sleep(2); }
            }
            Post(saved, "could not write " + path);
            return false;
        }

        static string ReadShared(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    if (stream.Length > 1024 * 1024) return null;
                    return reader.ReadToEnd();
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        // The link file's write time and length when it was read last.
        static long readTime, readLength = -2;

        static void Stamp(out long time, out long length)
        {
            time = 0;
            length = -1;
            try
            {
                var info = new FileInfo(linkPath);
                if (!info.Exists) return;
                time = info.LastWriteTimeUtc.Ticks;
                length = info.Length;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static bool LinkChanged()
        {
            long time, length;
            Stamp(out time, out length);
            return time != readTime || length != readLength;
        }

        static Request ReadRequest()
        {
            // Its time and length taken first: a change while it is read shows at the next look.
            Stamp(out readTime, out readLength);
            string text = null;
            for (int attempt = 0; attempt < 5 && text == null; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(linkPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, Bytes))
                    {
                        // A request's longest and one byte more: Parse refuses a longer file.
                        var buffer = new char[Link.MaxBytes + 1];
                        text = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
                    }
                }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                catch (IOException) { Thread.Sleep(2); }
                catch (UnauthorizedAccessException) { Thread.Sleep(2); }
            }
            string why;
            bool incomplete;
            Request request = Link.Parse(text, out why, out incomplete);
            // Not read, or caught while it was being written: read again at the next look.
            if (text == null || (incomplete && text.Length > 0)) readLength = -2;
            if (request == null && !incomplete && why != lastProblem)
            {
                lastProblem = why;
                Post(saved, "ignored the link file: " + why);
            }
            return request;
        }

        static DateTime SafeWriteTime(string path)
        {
            try { return File.GetLastWriteTimeUtc(path); }
            catch (IOException) { return DateTime.MinValue; }
            catch (UnauthorizedAccessException) { return DateTime.MinValue; }
        }

        static int ParseFile(TextWriter output, string path)
        {
            string why;
            bool incomplete;
            Request request = Link.Parse(File.ReadAllText(path, Bytes), out why, out incomplete);
            if (request == null || request.Problem != null)
            {
                output.WriteLine("bad: " + why
                    + (incomplete ? " (incomplete)" : request != null ? " (refused bad_request)" : ""));
                return 1;
            }
            var keys = new StringBuilder();
            foreach (Step step in request.Steps)
            {
                keys.Append(step.Mouse ? 'm' : 'k').Append(step.Vk).Append(step.Down ? '+' : '-');
                if (step.Extended) keys.Append('x');
                if (step.Repress) keys.Append('r');
                keys.Append(' ');
            }
            output.WriteLine("ok: seq " + request.Seq
                + (request.Cancel ? " cancel" : request.Keys ? " keys" : " call " + request.Name)
                + " scancode " + (request.ScanCodesOnly ? 1 : 0) + " steps " + request.Steps.Count
                + " ms " + request.TotalMs
                + (request.Steps.Count > 0 ? " keys " + keys.ToString().TrimEnd() : ""));
            return 0;
        }

        // The log line is shown in the panel (when open), the status bar, and kept for a re-open.
        static readonly List<string> ring = new List<string>();

        static void Post(Dictionary<string, object> host, string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            string stamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + line;
            lock (ring)
            {
                ring.Add(stamp);
                while (ring.Count > 400) ring.RemoveAt(0);
            }
            var d = dispatcher;
            if (d != null && !d.HasShutdownStarted)
            {
                d.BeginInvoke(new Action(delegate
                {
                    var box = logBox;
                    if (box != null) { box.AppendText(stamp + "\n"); box.CaretIndex = box.Text.Length; }
                }));
            }
            if (host != null && host.TryGetValue("foot", out var f) && f is Action<string, string> foot)
            {
                var dd = dispatcher;
                if (dd != null && !dd.HasShutdownStarted) dd.BeginInvoke(new Action(delegate { foot(line, "Muted"); }));
            }
        }

        // FNV-1a of the folder's full path, lower-cased: the same folder always gives the same key.
        static string FolderKey(string dir)
        {
            string path = Path.GetFullPath(dir).TrimEnd('\\', '/').ToLowerInvariant();
            uint hash = 2166136261;
            foreach (char c in path) { hash ^= c; hash *= 16777619; }
            return hash.ToString("x8", CultureInfo.InvariantCulture);
        }
    }

    // ---- wording, in the manager's language ---------------------------------------------
    static class Words
    {
        static readonly Dictionary<string, Dictionary<string, string>> Langs =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            {
                "en", new Dictionary<string, string>
                {
                    { "title", "Stratagem Macro Companion" },
                    { "summary", "Presses the keys of a stratagem code for the StratagemMacro mod while Helldivers 2 is in front." },
                    { "hint", "Keep the manager running while you play. The companion watches the game's link file and presses codes; closing this tab only hides the log." },
                    { "state_running", "Running: watching the game's link file." },
                    { "state_stopped", "Stopped." },
                    { "no_dir", "Game folder not found (start Helldivers 2 once first):" },
                    { "already_running", "Another companion is already running for this folder." },
                    { "watching", "Watching" },
                    { "stopped", "Stopped." },
                    { "done", "done" },
                    { "done_in", "done in " },
                    { "after", " after " },
                    { "ms", " ms" },
                    { "not_in_front", "not run: the game's window is not in front" },
                    { "steam_unusable", "Steam's folder unusable" },
                    { "keys_none", "the game's stratagem keys: not known" },
                    { "keys_head", "the game's stratagem keys" },
                }
            },
            {
                "zh-CN", new Dictionary<string, string>
                {
                    { "title", "Stratagem-Macro-Companion" },
                    { "summary", "在《绝地潜兵 2》窗口位于前台时，为 StratagemMacro MOD 按下战备代码对应的按键。" },
                    { "hint", "游戏期间请保持管理器运行。Companion会监视游戏的链接文件并按键；关闭此标签只是隐藏日志，后台仍在运行。" },
                    { "state_running", "正在运行：监视游戏的链接文件。" },
                    { "state_stopped", "已停止。" },
                    { "no_dir", "未找到游戏目录（请先启动一次《绝地潜兵 2》）：" },
                    { "already_running", "该目录已有另一个Companion在运行。" },
                    { "watching", "正在监视" },
                    { "stopped", "已停止。" },
                    { "done", "已完成" },
                    { "done_in", "已完成，用时 " },
                    { "after", "，用时 " },
                    { "ms", " 毫秒" },
                    { "not_in_front", "未执行：游戏窗口不在前台" },
                    { "steam_unusable", "Steam 目录不可用" },
                    { "keys_none", "游戏的战备菜单按键：未知" },
                    { "keys_head", "游戏的战备菜单按键" },
                }
            },
        };

        public static string Get(string lang, string key)
        {
            if (!string.IsNullOrEmpty(lang))
            {
                if (Langs.TryGetValue(lang, out var whole) && whole.TryGetValue(key, out var full)) return full;
                int dash = lang.IndexOf('-');
                string base_ = dash > 0 ? lang.Substring(0, dash) : lang;
                if (Langs.TryGetValue(base_, out var part) && part.TryGetValue(key, out var p)) return p;
            }
            return Langs["en"].TryGetValue(key, out var en) ? en : key;
        }
    }

    // ---- protocol model (0.7.2) ----------------------------------------------------------
    sealed class Step
    {
        public bool Mouse;
        public int Vk;
        public bool Down;
        public int WaitMs;
        public bool Extended;
        public bool Repress;
    }

    sealed class Request
    {
        public string Seq = "";
        public bool Cancel;
        public bool Keys;
        public string Name = "";
        public bool ScanCodesOnly;
        public readonly List<Step> Steps = new List<Step>();
        public int TotalMs;
        // Why a whole request breaks a rule (answered refused bad_request, never run), or null.
        public string Problem;
    }

    static class Link
    {
        public const string RequestHeader = "StratagemMacro link 1";
        public const string StatusHeader = "StratagemMacro companion 1";
        public const int MaxSteps = 64;
        public const int MaxWaitMs = 1000;
        public const int MaxTotalMs = 6000;
        public const int MaxName = 64;
        // A link file longer than this is no request (the mod's are under 2 KB): read no further.
        public const int MaxBytes = 8192;

        static readonly int[] MouseButtons = { 1, 2, 4, 5, 6 };

        // The request in text, or null while it is not whole (its header, seq and end lines): why says what is
        // wrong; incomplete: the file is being written (no end line yet), so it is read again later. A whole
        // request that breaks a rule comes back with its Problem (why too): it is refused, never run.
        public static Request Parse(string text, out string why, out bool incomplete)
        {
            why = null;
            incomplete = false;
            if (text == null) { why = "no file"; incomplete = true; return null; }
            if (text.Length > MaxBytes) { why = "over " + MaxBytes + " bytes"; return null; }
            string[] lines = text.Replace("\r", "").Split('\n');
            int last = lines.Length - 1;
            while (last >= 0 && lines[last].Length == 0) last--;
            if (last < 0 || lines[0] != RequestHeader)
            {
                why = last < 0 ? "empty" : "not a request";
                incomplete = last < 0;
                return null;
            }
            if (last < 2 || !lines[1].StartsWith("seq ", StringComparison.Ordinal))
            {
                why = "no seq line";
                incomplete = true;
                return null;
            }
            var request = new Request();
            request.Seq = lines[1].Substring(4);
            if (!ValidSeq(request.Seq)) { why = "bad seq"; return null; }
            if (lines[last] != "end " + request.Seq) { why = "no end line"; incomplete = true; return null; }
            for (int i = 2; i < last && why == null; i++)
            {
                string problem = ParseLine(request, lines[i]);
                if (problem != null) why = "line " + (i + 1) + ": " + problem;
            }
            if (why == null && !request.Cancel && !request.Keys)
            {
                if (request.Name.Length == 0) why = "no call line";
                else if (request.Steps.Count == 0) why = "no steps";
            }
            request.Problem = why;
            return request;
        }

        static bool ValidSeq(string seq)
        {
            string[] parts = seq.Split(' ');
            if (parts.Length != 2) return false;
            foreach (string part in parts)
            {
                if (part.Length == 0 || part.Length > 12) return false;
                foreach (char c in part) if (c < '0' || c > '9') return false;
            }
            return true;
        }

        static string ParseLine(Request request, string line)
        {
            string[] words = line.Split(' ');
            switch (words[0])
            {
                case "cancel":
                    if (words.Length != 1) return "cancel takes nothing";
                    request.Cancel = true;
                    return null;
                case "keys":
                    if (words.Length != 1) return "keys takes nothing";
                    request.Keys = true;
                    return null;
                case "call":
                    string name = line.Length > 5 ? line.Substring(5) : "";
                    if (name.Length == 0 || name.Length > MaxName) return "bad name";
                    foreach (char c in name) if (c < 32 || c > 126) return "name is not printable ASCII";
                    request.Name = name;
                    return null;
                case "scancode":
                    if (words.Length != 2 || (words[1] != "0" && words[1] != "1")) return "scancode takes 0 or 1";
                    request.ScanCodesOnly = words[1] == "1";
                    return null;
                case "step":
                    return ParseStep(request, words);
            }
            return "unknown line";
        }

        // A key no stratagem's keys can be: the Windows and menu keys, sleep, and the browser, volume,
        // media and launch keys. Never pressed.
        static bool NoCallKey(int vk)
        {
            return (vk >= 0x5B && vk <= 0x5D) || vk == 0x5F || (vk >= 0xA6 && vk <= 0xB7);
        }

        static string ParseStep(Request request, string[] words)
        {
            if (words.Length != 6) return "a step has 5 fields";
            if (request.Steps.Count >= MaxSteps) return "more than " + MaxSteps + " steps";
            var step = new Step();
            if (words[1] == "m") step.Mouse = true;
            else if (words[1] != "k") return "device is k or m";
            int vk, down, wait;
            if (!Number(words[2], out vk) || vk < 1 || vk > 254) return "bad key";
            if (step.Mouse && Array.IndexOf(MouseButtons, vk) < 0) return "not a mouse button";
            if (!step.Mouse && NoCallKey(vk)) return "key " + vk + " is no call's";
            if (!Number(words[3], out down) || down > 1) return "press is 1 or 0";
            if (!Number(words[4], out wait) || wait > MaxWaitMs) return "wait is 0 to " + MaxWaitMs + " ms";
            foreach (char c in words[5])
            {
                if (c == 'x') step.Extended = true;
                else if (c == 'r') step.Repress = true;
                else if (c != '-') return "unknown flag " + (c > ' ' && c <= '~' ? c.ToString() : "#" + (int)c);
            }
            step.Vk = vk;
            step.Down = down == 1;
            step.WaitMs = wait;
            request.TotalMs += wait;
            if (request.TotalMs > MaxTotalMs) return "over " + MaxTotalMs + " ms in all";
            request.Steps.Add(step);
            return null;
        }

        static bool Number(string text, out int value)
        {
            value = 0;
            if (text.Length == 0 || text.Length > 6) return false;
            foreach (char c in text) if (c < '0' || c > '9') return false;
            value = int.Parse(text, CultureInfo.InvariantCulture);
            return true;
        }

        public static string Status(string version, string seq, string result)
        {
            return StatusHeader + "\nversion " + version + "\nseq " + seq + "\nresult " + result + "\nend " + seq + "\n";
        }
    }

    // ---- SJSON reader --------------------------------------------------------------------
    sealed class Sjson
    {
        readonly string text;
        int at;

        Sjson(string text) { this.text = text; }

        public static Dictionary<string, object> Parse(string text, out string why)
        {
            why = null;
            try { return new Sjson(text ?? "").Members('\0'); }
            catch (FormatException e) { why = e.Message; return null; }
        }

        void Skip()
        {
            while (at < text.Length)
            {
                char c = text[at];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == ',' || c == '\uFEFF') at++;
                else if (c == '/' && at + 1 < text.Length && text[at + 1] == '/')
                {
                    while (at < text.Length && text[at] != '\n') at++;
                }
                else if (c == '/' && at + 1 < text.Length && text[at + 1] == '*')
                {
                    int end = text.IndexOf("*/", at + 2, StringComparison.Ordinal);
                    at = end < 0 ? text.Length : end + 2;
                }
                else break;
            }
        }

        FormatException Fail(string what)
        {
            int line = 1;
            for (int i = 0; i < at && i < text.Length; i++) if (text[i] == '\n') line++;
            return new FormatException(what + " (line " + line + ")");
        }

        Dictionary<string, object> Members(char close)
        {
            var members = new Dictionary<string, object>(StringComparer.Ordinal);
            while (true)
            {
                Skip();
                if (at >= text.Length)
                {
                    if (close != '\0') throw Fail("no closing " + close);
                    return members;
                }
                if (text[at] == close) { at++; return members; }
                string name = Word();
                Skip();
                if (at >= text.Length || (text[at] != '=' && text[at] != ':')) throw Fail("no = after " + name);
                at++;
                members[name] = Value();
            }
        }

        object Value()
        {
            Skip();
            if (at >= text.Length) throw Fail("no value");
            if (text[at] == '{') { at++; return Members('}'); }
            if (text[at] != '[') return Word();
            at++;
            var items = new List<object>();
            while (true)
            {
                Skip();
                if (at >= text.Length) throw Fail("no closing ]");
                if (text[at] == ']') { at++; return items; }
                items.Add(Value());
            }
        }

        string Word()
        {
            if (at < text.Length && text[at] == '"')
            {
                var word = new StringBuilder();
                at++;
                while (at < text.Length && text[at] != '"')
                {
                    if (text[at] == '\\' && at + 1 < text.Length) at++;
                    word.Append(text[at]);
                    at++;
                }
                if (at >= text.Length) throw Fail("no closing quote");
                at++;
                return word.ToString();
            }
            int start = at;
            while (at < text.Length)
            {
                char c = text[at];
                if (char.IsWhiteSpace(c) || c == '=' || c == ':' || c == ',' || c == '{' || c == '}' || c == '['
                    || c == ']' || c == '"') break;
                at++;
            }
            if (at == start) throw Fail(at < text.Length ? "unexpected " + text[at] : "unexpected end");
            return text.Substring(start, at - start);
        }
    }

    // ---- the game's key bindings ---------------------------------------------------------
    static class GameKeys
    {
        public const string Header = "StratagemMacro keys 1";
        public const string InputFile = "input_settings.config";
        static readonly string[] Actions = { "Start", "Up", "Down", "Left", "Right" };
        static readonly string[] DefaultKeys = { "left ctrl", "w", "s", "a", "d" };
        static readonly string[] DefaultTriggers = { "Hold", "Press", "Press", "Press", "Press" };

        public static string Locate(out string why)
        {
            why = null;
            try
            {
                using (RegistryKey steam = Registry.CurrentUser.OpenSubKey("Software\\Valve\\Steam"))
                {
                    string root = steam == null ? null : steam.GetValue("SteamPath") as string;
                    if (string.IsNullOrEmpty(root)) { why = "Steam not found"; return null; }
                    int user = 0;
                    using (RegistryKey active = steam.OpenSubKey("ActiveProcess"))
                    {
                        object value = active == null ? null : active.GetValue("ActiveUser");
                        if (value is int) user = (int)value;
                    }
                    if (user == 0) { why = "no Steam user logged in"; return null; }
                    return Path.Combine(root.Replace('/', '\\'), "userdata",
                        ((uint)user).ToString(CultureInfo.InvariantCulture), "553850", "remote", InputFile);
                }
            }
            catch (System.Security.SecurityException) { why = "Steam's registry entries unreadable"; }
            catch (UnauthorizedAccessException) { why = "Steam's registry entries unreadable"; }
            catch (IOException) { why = "Steam's registry entries unreadable"; }
            catch (ArgumentException) { why = "Steam's folder unusable"; }
            return null;
        }

        public static string Describe(string version, string text, bool folderThere, string why)
        {
            Dictionary<string, object> stratagem = null;
            string from = "none";
            if (text != null)
            {
                string problem;
                Dictionary<string, object> root = Sjson.Parse(text, out problem);
                if (root == null) why = InputFile + " unreadable: " + problem;
                else
                {
                    from = "game";
                    object section;
                    if (root.TryGetValue("Stratagem", out section)) stratagem = section as Dictionary<string, object>;
                }
            }
            else if (folderThere) from = "default";
            else if (why == null) why = "the game's folder not found";
            var keys = new StringBuilder(Header + "\nversion " + version + "\nfrom " + from + "\n");
            if (from == "none") keys.Append("why ").Append(Ascii(why)).Append('\n');
            else
            {
                for (int i = 0; i < Actions.Length; i++)
                {
                    object listed = null;
                    if (stratagem != null) stratagem.TryGetValue(Actions[i], out listed);
                    string input = listed == null ? DefaultTriggers[i] + " 0 Keyboard " + DefaultKeys[i] : Pick(listed as List<object>);
                    keys.Append("key ").Append(Actions[i].ToLowerInvariant()).Append(' ').Append(input ?? "none").Append('\n');
                }
            }
            return keys.Append("end\n").ToString();
        }

        static string Pick(List<object> inputs)
        {
            if (inputs == null) return null;
            bool combined = false;
            foreach (object item in inputs)
            {
                var input = item as Dictionary<string, object>;
                if (input == null) continue;
                bool part = combined;
                string combine = Field(input, "combine");
                combined = combine != null && combine != "None";
                if (part || combined) continue;
                string device = Field(input, "device_type"), name = Field(input, "input"), trigger = Field(input, "trigger");
                string kind = Field(input, "input_type");
                if (device != "Keyboard" && device != "Mouse") continue;
                if (kind != null && kind != "Button") continue;
                if (!Plain(name) || !Plain(trigger) || trigger.IndexOf(' ') >= 0) continue;
                return trigger + " " + Seconds(Field(input, "threshold")) + " " + device + " " + name;
            }
            return null;
        }

        static string Seconds(string text)
        {
            double value;
            if (text == null || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                || value < 0 || value > 10) value = 0;
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        static string Field(Dictionary<string, object> input, string name)
        {
            object value;
            return input.TryGetValue(name, out value) ? value as string : null;
        }

        static bool Plain(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (char c in text) if (c < ' ' || c > '~') return false;
            return true;
        }

        static string Ascii(string text)
        {
            var plain = new StringBuilder();
            foreach (char c in text ?? "") plain.Append(c >= ' ' && c <= '~' ? c : '?');
            return plain.ToString();
        }

        public static string Summary(string lang, string keys)
        {
            var parts = new List<string>();
            string from = "", why = "";
            foreach (string line in keys.Split('\n'))
            {
                if (line.StartsWith("from ", StringComparison.Ordinal)) from = line.Substring(5);
                else if (line.StartsWith("why ", StringComparison.Ordinal)) why = line.Substring(4);
                else if (line.StartsWith("key ", StringComparison.Ordinal)) parts.Add(line.Substring(4));
            }
            if (from == "none") return Words.Get(lang, "keys_none") + " (" + why + ")";
            return Words.Get(lang, "keys_head") + (from == "default" ? " (the game's defaults)" : "") + ": "
                + string.Join(", ", parts.ToArray());
        }
    }

    // ---- Win32 ---------------------------------------------------------------------------
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MouseInput { public int Dx; public int Dy; public uint Data; public uint Flags; public uint Time; public IntPtr Extra; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KeyInput { public ushort Vk; public ushort Scan; public uint Flags; public uint Time; public IntPtr Extra; }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyInput Key; }

        [StructLayout(LayoutKind.Sequential)]
        public struct Input { public uint Type; public InputUnion U; }

        [DllImport("user32.dll")]
        public static extern uint SendInput(uint count, Input[] inputs, int size);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vk);

        [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
        public static extern uint MapVirtualKey(uint code, uint kind);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        [DllImport("winmm.dll")]
        public static extern uint timeBeginPeriod(uint ms);

        [DllImport("winmm.dll")]
        public static extern uint timeEndPeriod(uint ms);
    }

    static class Keys
    {
        static readonly IntPtr Mark = new IntPtr(0x534D4143);
        const uint InputMouse = 0, InputKeyboard = 1;
        const uint KeyExtended = 0x1, KeyUp = 0x2, KeyScanCode = 0x8;
        static readonly Native.Input[] One = new Native.Input[1];
        static readonly int Size = Marshal.SizeOf(typeof(Native.Input));
        static uint gamePid;

        public static bool Held(int vk)
        {
            return (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        public static bool Send(Step step, bool down, bool scanCodesOnly)
        {
            var input = new Native.Input();
            if (step.Mouse)
            {
                input.Type = InputMouse;
                uint pressFlag, releaseFlag, data = 0;
                switch (step.Vk)
                {
                    case 1: pressFlag = 0x0002; releaseFlag = 0x0004; break;
                    case 2: pressFlag = 0x0008; releaseFlag = 0x0010; break;
                    case 4: pressFlag = 0x0020; releaseFlag = 0x0040; break;
                    default: pressFlag = 0x0080; releaseFlag = 0x0100; data = step.Vk == 5 ? 1u : 2u; break;
                }
                input.U.Mouse.Data = data;
                input.U.Mouse.Flags = down ? pressFlag : releaseFlag;
                input.U.Mouse.Extra = Mark;
            }
            else
            {
                uint flags = 0;
                if (step.Extended) flags |= KeyExtended;
                if (!down) flags |= KeyUp;
                if (scanCodesOnly) flags |= KeyScanCode;
                input.Type = InputKeyboard;
                input.U.Key.Vk = scanCodesOnly ? (ushort)0 : (ushort)step.Vk;
                input.U.Key.Scan = (ushort)Native.MapVirtualKey((uint)step.Vk, 0);
                input.U.Key.Flags = flags;
                input.U.Key.Extra = Mark;
            }
            One[0] = input;
            return Native.SendInput(1, One, Size) == 1;
        }

        public static bool GameInFront()
        {
            IntPtr window = Native.GetForegroundWindow();
            if (window == IntPtr.Zero) return false;
            uint pid;
            Native.GetWindowThreadProcessId(window, out pid);
            if (pid == 0) return false;
            if (pid == gamePid) return true;
            try
            {
                using (Process process = Process.GetProcessById((int)pid))
                {
                    if (!string.Equals(process.ProcessName, "helldivers2", StringComparison.OrdinalIgnoreCase)) return false;
                }
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            gamePid = pid;
            return true;
        }
    }

    // ---- self test -----------------------------------------------------------------------
    static class SelfTest
    {
        static int failures;

        static void Check(TextWriter o, bool ok, string what)
        {
            o.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
            if (!ok) failures++;
        }

        static Request Parse(string text, out string why, out bool incomplete)
        {
            return Link.Parse(text, out why, out incomplete);
        }

        static bool Refused(string text)
        {
            string why;
            bool incomplete;
            Request r = Link.Parse(text, out why, out incomplete);
            return r != null && r.Problem != null && r.Problem == why && !incomplete;
        }

        static string Steps(int count, int lastMs)
        {
            var text = new StringBuilder("StratagemMacro link 1\nseq 1 1\ncall X\n");
            for (int i = 0; i < count; i++)
                text.Append("step k 87 1 ").Append(i < 6 ? 1000 : i == count - 1 ? lastMs : 0).Append(" -\n");
            return text.Append("end 1 1\n").ToString();
        }

        public static int Run(TextWriter o)
        {
            string why;
            bool incomplete;
            string good = "StratagemMacro link 1\nseq 1793000000 3\ncall Orbital Laser\nscancode 0\n"
                + "step k 162 1 50 -\nstep k 87 1 30 r\nstep k 87 0 30 -\nstep k 38 1 30 xr\nstep k 38 0 30 x\n"
                + "step m 6 1 30 -\nstep m 6 0 30 -\nstep k 162 0 0 -\nend 1793000000 3\n";
            Request r = Parse(good, out why, out incomplete);
            Check(o, r != null && r.Problem == null, "a whole request parses" + (why != null ? " (" + why + ")" : ""));
            if (r != null)
            {
                Check(o, r.Seq == "1793000000 3" && r.Name == "Orbital Laser" && !r.Cancel, "seq and name");
                Check(o, r.Steps.Count == 8 && r.TotalMs == 230, "8 steps, 230 ms");
                Check(o, r.Steps[1].Repress && !r.Steps[1].Extended && r.Steps[3].Extended && r.Steps[3].Repress, "flags");
                Check(o, r.Steps[5].Mouse && r.Steps[5].Vk == 6 && r.Steps[5].Down, "a mouse button");
            }
            r = Parse(good.Replace("\n", "\r\n"), out why, out incomplete);
            Check(o, r != null && r.Problem == null, "CRLF is read too");
            r = Parse(good.Substring(0, good.Length - 20), out why, out incomplete);
            Check(o, r == null && incomplete, "a file being written is incomplete");
            r = Parse("StratagemMacro link 1\nseq 5 6\ncancel\nend 5 6\n", out why, out incomplete);
            Check(o, r != null && r.Problem == null && r.Cancel && r.Steps.Count == 0, "a cancel");
            r = Parse("StratagemMacro link 1\nseq 5 7\nkeys\nend 5 7\n", out why, out incomplete);
            Check(o, r != null && r.Problem == null && r.Keys && !r.Cancel && r.Steps.Count == 0,
                "a keys request (read the game's bindings again)");
            Check(o, Parse("StratagemMacro link 2\nseq 5 6\ncancel\nend 5 6\n", out why, out incomplete) == null && !incomplete,
                "another protocol: not answered");
            Check(o, Parse(good.Replace("seq 1793000000 3", "seq x 3").Replace("end 1793000000 3", "end x 3"), out why, out incomplete) == null
                && !incomplete, "a bad seq: not answered (no number to answer)");
            r = Parse(good.Replace("step k 87 1 30 r", "step k 87 1 3000 r"), out why, out incomplete);
            Check(o, Refused(good.Replace("step k 87 1 30 r", "step k 87 1 3000 r")) && r.Seq == "1793000000 3"
                && r.Name == "Orbital Laser", "a wait over 1000 ms is refused, the request's number kept to answer it");
            Check(o, Refused(good.Replace("step m 6 1 30 -", "step m 7 1 30 -")), "a mouse button that is none is refused");
            Check(o, Refused(good.Replace("step k 162 1 50 -", "step k 0 1 50 -")), "key 0 is refused");
            Check(o, Refused(good.Replace("step k 162 1 50 -", "step k 91 1 50 -")), "the Windows key is refused");
            Check(o, Refused(good.Replace("step k 162 1 50 -", "step k 173 1 50 -")), "a volume key is refused");
            Check(o, Refused(good.Replace("step k 162 1 50 -", "step k 95 1 50 -")), "the sleep key is refused");
            r = Parse(good.Replace("step k 162 1 50 -", "step k 90 1 50 -").Replace("step k 87 0 30 -",
                "step k 192 0 30 -"), out why, out incomplete);
            Check(o, r != null && r.Problem == null, "Z and ` are keys a call has");
            r = Parse(good.Replace("scancode 0\n", "scancode 0\n" + new string('\n', Link.MaxBytes)), out why,
                out incomplete);
            Check(o, r == null && !incomplete && why == "over " + Link.MaxBytes + " bytes",
                "a link file over " + Link.MaxBytes + " bytes is no request (" + why + ")");
            Check(o, Refused(good.Replace("step k 162 1 50 -", "step k 162 1 50 q")), "an unknown flag is refused");
            Parse(good.Replace("step k 162 1 50 -", "step k 162 1 50 \u001b"), out why, out incomplete);
            Check(o, why == "line 5: unknown flag #27", "an unknown flag not printable: its number in the window (" + why + ")");
            Check(o, Refused(good.Replace("call Orbital Laser", "call Orbital\u00e9")), "a name that is not ASCII is refused");
            Check(o, Refused(good.Replace("scancode 0", "volume 11")), "a line not known is refused");
            Check(o, Refused("StratagemMacro link 1\nseq 5 8\ncall X\nscancode 0\nend 5 8\n"), "a call with no step is refused");
            Check(o, Refused("StratagemMacro link 1\nseq 5 9\nkeys now\nend 5 9\n"), "a keys request with more is refused");
            r = Parse(Steps(64, 0), out why, out incomplete);
            Check(o, r != null && r.Problem == null && r.Steps.Count == 64 && r.TotalMs == 6000, "64 steps, 6000 ms in all: run"
                + (why != null ? " (" + why + ")" : ""));
            Check(o, Refused(Steps(65, 0)), "65 steps are refused");
            Check(o, Refused(Steps(7, 1)), "6001 ms in all is refused");
            string status = Link.Status("0.7.2", "1 2", "done 120");
            Check(o, status == "StratagemMacro companion 1\nversion 0.7.2\nseq 1 2\nresult done 120\nend 1 2\n", "the status text");
            Check(o, Marshal.SizeOf(typeof(Native.Input)) == (IntPtr.Size == 8 ? 40 : 28), "the INPUT record's size");
            string head = GameKeys.Header + "\nversion 0.7.2\n";
            string input = "// This file is the input config save file.\nPlayer = {\n\tX = [ { trigger = \"Tap\" device_type = \"Keyboard\" input = \"q\" } ]\n}\n"
                + "Stratagem = {\n\tStart = [\n\t\t{\n\t\t\ttrigger = \"Hold\"\n\t\t\tdevice_type = \"PadDS\"\n\t\t\tinput = \"L1\"\n\t\t}\n"
                + "\t\t{\n\t\t\ttrigger = \"Press\"\n\t\t\tdevice_type = \"Keyboard\"\n\t\t\tinput = \"b\"\n\t\t\tthreshold = 0.20000000298023224\n"
                + "\t\t\tinput_type = \"Button\"\n\t\t\tfixed_layout_id = 48\n\t\t}\n\t]\n"
                + "\tUp = [ { trigger = \"Press\" device_type = \"Keyboard\" input = \"left ctrl\" combine = \"Overlap\" }"
                + " { trigger = \"Press\" device_type = \"Keyboard\" input = \"w\" }"
                + " { trigger = \"Press\" device_type = \"Mouse\" input = \"MouseButton4\" } ]\n"
                + "\tDown = [ { trigger = \"Press\" device_type = \"PadXBOX\" input = \"XboxDown\" } ]\n}\n"
                + "settings = {\n\tmouse_sensitivity = [\n\t\t0.08999999612569809\n\t\t0.08999999612569809\n\t]\n}\n";
            string keys = GameKeys.Describe("0.7.2", input, true, null);
            Check(o, keys == head + "from game\nkey start Press 0.2 Keyboard b\nkey up Press 0 Mouse MouseButton4\nkey down none\n"
                + "key left Press 0 Keyboard a\nkey right Press 0 Keyboard d\nend\n",
                "the game's keys: those changed, a combination left out, a gamepad's only none, the rest the game's defaults");
            Check(o, GameKeys.Describe("0.7.2", input.Replace("\n", "\r\n"), true, null) == keys, "the game's keys: CRLF read too");
            Check(o, GameKeys.Describe("0.7.2", null, true, null) == head + "from default\nkey start Hold 0 Keyboard left ctrl\n"
                + "key up Press 0 Keyboard w\nkey down Press 0 Keyboard s\nkey left Press 0 Keyboard a\nkey right Press 0 Keyboard d\nend\n",
                "no input file in the game's folder: the game's defaults");
            Check(o, GameKeys.Describe("0.7.2", null, false, "no Steam user logged in") == head + "from none\nwhy no Steam user logged in\nend\n",
                "no folder: not known, and why");
            Check(o, GameKeys.Describe("0.7.2", "Stratagem = {\n\tStart = [ { input = \"b\"", true, null).StartsWith(head
                + "from none\nwhy " + GameKeys.InputFile + " unreadable: ", StringComparison.Ordinal), "a broken input file: not known");
            Check(o, GameKeys.Summary("en", keys) == "the game's stratagem keys: start Press 0.2 Keyboard b, up Press 0 Mouse MouseButton4, "
                + "down none, left Press 0 Keyboard a, right Press 0 Keyboard d", "the keys in the window");
            o.WriteLine(failures == 0 ? "all passed" : failures + " failed");
            return failures == 0 ? 0 : 1;
        }
    }
}

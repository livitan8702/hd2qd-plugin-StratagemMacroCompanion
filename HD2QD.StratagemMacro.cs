// HD2QD.StratagemMacro: presses the keys of a stratagem code for the Stratagem Macro mod,
// as a plugin for HD2 Mod Quick Deploy.
//
// Since Steam build 25988413 the game's Lua cannot send input any more, so the mod (inside the game)
// writes each call to %APPDATA%\Arrowhead\Helldivers2\StratagemMacro-Link.txt: the keys to press and
// release, with the time to wait after each. This plugin watches that file, presses those keys with
// SendInput while the game's window is the foreground window, and writes how it went to
// StratagemMacro-Companion.txt beside it, which the mod reads back. It also reads the game's own key
// bindings for the stratagem menu (input_settings.config in Steam's cloud folder of the Steam user logged
// in, found through Steam's registry entries; the mod cannot find that folder) at its start and when the mod
// asks (a keys request: the game's menu closed, where its options are), and writes them to
// StratagemMacro-Keys.txt beside the others, for the mod to follow. It reads and writes nothing else, and
// never touches the game's process or memory.
//
// Build as a .NET Framework 4.8 class library: HD2QD.StratagemMacro.dll
// Add it in HD2 Mod Quick Deploy's Plugins page.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

[assembly: AssemblyTitle("HD2QD Stratagem Macro Companion")]
[assembly: AssemblyProduct("HD2 Mod Quick Deploy Plugin")]
[assembly: AssemblyVersion("0.7.2.0")]
[assembly: AssemblyFileVersion("0.7.2.0")]

namespace Hd2Qd.StratagemMacro
{
    // The HD2QD plugin entry point.
    public static class Plugin
    {
        public const int Api = 2;
        public const string Kind = "window";

        // The key that brings the plugin's tab up over the game.
        public const string OverlayKey = "";

        // The companion's version.
        const string Version = "0.7.2";

        // File names in the game's appdata folder.
        const string LinkName = "StratagemMacro-Link.txt";
        const string StatusName = "StratagemMacro-Companion.txt";
        const string KeysName = "StratagemMacro-Keys.txt";
        const double StaleSeconds = 2.0;
        const int ReleaseMs = 100, StampEveryMs = 50;

        static string linkPath, statusPath, keysPath;
        static string keysSeen, keysWritten;
        static readonly AutoResetEvent Changed = new AutoResetEvent(false);
        static volatile bool linkTouched;
        static volatile bool quitting;
        static string lastSeq = "";
        static readonly ManualResetEvent Stopped = new ManualResetEvent(false);
        static readonly Encoding Bytes = Encoding.GetEncoding(28591);
        static long readTime, readLength = -2;
        static string lastProblem;
        static bool holding;
        static readonly List<string> heldLines = new List<string>();

        // WPF log display.
        static ScrollViewer logScroller;
        static StackPanel logPanel;
        static readonly object logLock = new object();
        static volatile bool watcherStarted;

        public static string Title(string lang)
        {
            if (lang != null && lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                return "战备宏助手";
            return "Stratagem Macro Companion";
        }

        public static string Summary(string lang)
        {
            if (lang != null && lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                return "为 Stratagem Macro MOD 执行按键输入：监视游戏内 MOD 写入的请求文件，用 SendInput 替你按下战备代码。";
            return "Executes key presses for the Stratagem Macro mod: watches the game's link file and presses stratagem codes with SendInput while the game is in front.";
        }

        // Runs once in the background when the manager starts: begins watching the link file.
        public static bool Start(Dictionary<string, object> host)
        {
            if (watcherStarted) return false;
            watcherStarted = true;

            string appdata = host.TryGetValue("appdata", out var a) ? a as string : null;
            if (string.IsNullOrEmpty(appdata))
                appdata = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Arrowhead", "Helldivers2");

            if (!Directory.Exists(appdata))
            {
                Log("Game folder not found: " + appdata + " (start Helldivers 2 once first).");
                return false;
            }

            linkPath = Path.Combine(appdata, LinkName);
            statusPath = Path.Combine(appdata, StatusName);
            keysPath = Path.Combine(appdata, KeysName);

            // Write ready status so the mod knows this plugin is active.
            Request current = ReadRequest();
            if (current != null) lastSeq = current.Seq;
            WriteStatus(lastSeq, "ready");
            Log("Watching " + linkPath);
            Log("Waiting for calls from the game. The manager must stay running.");
            CheckKeys();

            // Start the watcher on a background thread.
            var thread = new Thread(WatchLoop) { IsBackground = true, Name = "StratagemMacroWatcher" };
            thread.Start();
            return false;
        }

        public static void Open(Window owner, Dictionary<string, object> host)
        {
            if (showTab != null) { showTab(); return; }

            // Ensure the watcher is started.
            if (!watcherStarted) Start(host);

            var lang = host.TryGetValue("lang", out var l) ? l as string : null;

            // Build the log panel UI.
            lock (logLock)
            {
                logPanel = new StackPanel { Margin = new Thickness(12) };
                foreach (var line in logLines)
                {
                    logPanel.Children.Add(new TextBlock
                    {
                        Text = line,
                        FontFamily = new FontFamily("Consolas, monospace"),
                        FontSize = 12,
                        Margin = new Thickness(0, 1, 0, 1),
                        TextWrapping = TextWrapping.Wrap,
                    });
                }
            }
            logScroller = new ScrollViewer { Content = logPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            // Add a refresh button at the top.
            var topBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 12, 12, 0) };
            var refreshBtn = new Button { Content = lang != null && lang.StartsWith("zh") ? "刷新按键" : "Refresh keys", Padding = new Thickness(12, 4, 12, 4) };
            refreshBtn.Click += delegate { CheckKeys(); };
            topBar.Children.Add(refreshBtn);

            var statusText = new TextBlock { Margin = new Thickness(12, 0, 12, 0), FontSize = 11, Foreground = Brushes.Gray };
            statusText.Text = lang != null && lang.StartsWith("zh")
                ? "插件版本 " + Version + " | 接口 Api 2 | 需要 HD2 Mod Quick Deploy 0.15.0+"
                : "Plugin version " + Version + " | Api 2 | Requires HD2 Mod Quick Deploy 0.15.0+";

            var content = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(topBar, Dock.Top);
            DockPanel.SetDock(statusText, Dock.Bottom);
            content.Children.Add(topBar);
            content.Children.Add(statusText);
            content.Children.Add(logScroller);

            if (host.TryGetValue("tab", out var t) && t is Func<string, FrameworkElement, Action, Dictionary<string, object>> tab)
            {
                var handle = tab(Title(lang), content, delegate
                {
                    showTab = null;
                    lock (logLock) { logScroller = null; logPanel = null; }
                });
                showTab = handle.TryGetValue("show", out var show) ? show as Action : null;
                return;
            }
            var make = (Func<string, FrameworkElement, Window>)host["window"];
            make(Title(lang), content).Show();
        }

        static Action showTab;

        // The watcher loop, running on a background thread.
        static void WatchLoop()
        {
            string dir = Path.GetDirectoryName(linkPath);
            try
            {
                using (var watcher = new FileSystemWatcher(dir, LinkName))
                {
                    watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime;
                    FileSystemEventHandler touched = delegate { linkTouched = true; Changed.Set(); };
                    watcher.Changed += touched;
                    watcher.Created += touched;
                    watcher.Renamed += delegate { linkTouched = true; Changed.Set(); };
                    watcher.EnableRaisingEvents = true;

                    while (!quitting)
                    {
                        bool woken = Changed.WaitOne(500);
                        linkTouched = false;
                        if (!woken && !LinkChanged()) continue;
                        Request request = ReadRequest();
                        if (request == null || request.Seq == lastSeq) continue;
                        lastSeq = request.Seq;
                        Handle(request);
                    }
                }
            }
            finally
            {
                Stopped.Set();
            }
        }

        static void Handle(Request request)
        {
            if (request.Problem != null)
            {
                Finish(request, "refused bad_request", "not run, a bad request: " + request.Problem);
                return;
            }
            if (request.Cancel)
            {
                Finish(request, "done 0", "done");
                return;
            }
            if (request.Keys)
            {
                CheckKeys();
                WriteStatus(request.Seq, "done 0");
                return;
            }
            double age = (DateTime.UtcNow - SafeWriteTime(linkPath)).TotalSeconds;
            if (age > StaleSeconds)
            {
                Finish(request, "refused stale", "not run: written " + age.ToString("0.0", CultureInfo.InvariantCulture) + " s ago");
                return;
            }
            if (!KeysHelper.GameInFront())
            {
                Finish(request, "refused not_in_front", "not run: the game's window is not in front");
                return;
            }
            var clock = Stopwatch.StartNew();
            string result = Press(request);
            long ms = clock.ElapsedMilliseconds;
            if (result == null) Finish(request, "done " + ms, "done in " + ms + " ms");
            else Finish(request, result, result.Replace('_', ' ') + " after " + ms + " ms");
        }

        static string Press(Request request)
        {
            var pressed = new List<StepLine>();
            string outcome = null;
            bool fineTimer = Native.timeBeginPeriod(1) == 0;
            holding = true;
            try
            {
                foreach (StepLine step in request.Steps)
                {
                    outcome = Interrupted();
                    if (outcome != null) return outcome;
                    if (step.Down && step.Repress && KeysHelper.Held(step.Vk) && !pressed.Exists(s => s.Vk == step.Vk))
                    {
                        if (!KeysHelper.Send(step, false, request.ScanCodesOnly)) return "failed input_refused";
                        outcome = Wait(Math.Max(16, Math.Min(step.WaitMs, ReleaseMs)));
                        if (outcome != null) return outcome;
                    }
                    if (!KeysHelper.Send(step, step.Down, request.ScanCodesOnly)) return "failed input_refused";
                    if (step.Down) pressed.Add(step);
                    else pressed.RemoveAll(s => s.Vk == step.Vk);
                    outcome = Wait(step.WaitMs);
                    if (outcome != null) return outcome;
                }
                return null;
            }
            finally
            {
                foreach (StepLine step in pressed) KeysHelper.Send(step, false, request.ScanCodesOnly);
                holding = false;
                if (fineTimer) Native.timeEndPeriod(1);
            }
        }

        static string Interrupted()
        {
            if (quitting) return "aborted quitting";
            if (!KeysHelper.GameInFront()) return "aborted not_in_front";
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

        static void Finish(Request request, string result, string line)
        {
            WriteStatus(request.Seq, result);
            Log((request.Keys ? "keys" : request.Cancel ? "cancel" : request.Name.Length > 0 ? "call " + request.Name
                : "request " + request.Seq) + ": " + line);
        }

        static DateTime SafeWriteTime(string path)
        {
            try { return File.GetLastWriteTimeUtc(path); }
            catch (IOException) { return DateTime.MinValue; }
            catch (UnauthorizedAccessException) { return DateTime.MinValue; }
        }

        static bool LinkChanged()
        {
            long time, length;
            Stamp(out time, out length);
            return time != readTime || length != readLength;
        }

        static void Stamp(out long time, out long length)
        {
            time = 0; length = -1;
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

        static Request ReadRequest()
        {
            Stamp(out readTime, out readLength);
            string text = null;
            for (int attempt = 0; attempt < 5 && text == null; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(linkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, Bytes))
                    {
                        var buffer = new char[LinkParser.MaxBytes + 1];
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
            Request request = LinkParser.Parse(text, out why, out incomplete);
            if (text == null || (incomplete && text.Length > 0)) readLength = -2;
            if (request == null && !incomplete && why != lastProblem)
            {
                lastProblem = why;
                Log("ignored the link file: " + why);
            }
            return request;
        }

        static void WriteStatus(string seq, string result)
        {
            WriteText(statusPath, LinkParser.Status(seq, result, Version));
        }

        static bool WriteText(string path, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                    }
                    return true;
                }
                catch (IOException) { Thread.Sleep(2); }
                catch (UnauthorizedAccessException) { Thread.Sleep(2); }
            }
            Log("could not write " + path);
            return false;
        }

        static void CheckKeys()
        {
            string why = null;
            string path = GameKeysReader.Locate(out why);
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
                catch (ArgumentException) { why = "Steam's folder unusable"; path = null; }
            }
            string seen = (path ?? "?" + why) + "|" + there + "|" + time + "|" + folderThere;
            if (seen == keysSeen) return;
            string text = null;
            if (there)
            {
                text = ReadShared(path);
                if (text != null && text.Trim().Length == 0)
                {
                    Thread.Sleep(150);
                    text = ReadShared(path);
                }
                if (text == null || text.Trim().Length == 0) return;
            }
            string keys = GameKeysReader.Describe(text, folderThere, why, Version);
            if (there && keys.Contains("\nfrom none\n"))
            {
                Thread.Sleep(150);
                text = ReadShared(path);
                if (text == null) return;
                keys = GameKeysReader.Describe(text, folderThere, why, Version);
                if (keys.Contains("\nfrom none\n")) seen = null;
            }
            if (keys != keysWritten)
            {
                if (!WriteText(keysPath, keys)) return;
                keysWritten = keys;
                Log(GameKeysReader.Summary(keys));
            }
            keysSeen = seen;
        }

        static string ReadShared(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    if (stream.Length > 1024 * 1024) return null;
                    return reader.ReadToEnd();
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        // Log lines for the WPF UI.
        static readonly List<string> logLines = new List<string>();
        static readonly int MaxLogLines = 200;

        static void Log(string line)
        {
            line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + line;
            if (holding)
            {
                heldLines.Add(line);
                return;
            }
            foreach (string held in heldLines) AppendLog(held);
            heldLines.Clear();
            AppendLog(line);
        }

        static void AppendLog(string line)
        {
            lock (logLock)
            {
                logLines.Add(line);
                while (logLines.Count > MaxLogLines) logLines.RemoveAt(0);
                // Update UI if the tab is open.
                if (logPanel != null && logScroller != null)
                {
                    try
                    {
                        logPanel.Dispatcher.BeginInvoke(new Action(delegate
                        {
                            logPanel.Children.Add(new TextBlock
                            {
                                Text = line,
                                FontFamily = new FontFamily("Consolas, monospace"),
                                FontSize = 12,
                                Margin = new Thickness(0, 1, 0, 1),
                                TextWrapping = TextWrapping.Wrap,
                            });
                            while (logPanel.Children.Count > MaxLogLines) logPanel.Children.RemoveAt(0);
                            logScroller.ScrollToEnd();
                        }));
                    }
                    catch { }
                }
            }
        }

        // Optional: mark the Stratagem Macro mod's folder.
        public static Dictionary<string, object> ModNote(string modFolder, Dictionary<string, object> host)
        {
            // Check if this mod is the Stratagem Macro mod by looking for its characteristic files.
            try
            {
                if (File.Exists(Path.Combine(modFolder, "StratagemMacro.lua")) ||
                    Directory.GetFiles(modFolder, "StratagemMacro*").Length > 0)
                {
                    string lang = host.TryGetValue("lang", out var l) ? l as string : "en";
                    string text = lang != null && lang.StartsWith("zh") ? "需要按键助手" : "needs key companion";
                    string tip = lang != null && lang.StartsWith("zh")
                        ? "此 MOD 需要本插件在后台运行以执行按键输入"
                        : "This mod needs this plugin running to execute key input";
                    return new Dictionary<string, object>
                    {
                        ["text"] = text,
                        ["tip"] = tip,
                        ["colour"] = "Blue",
                    };
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }
    }

    // === Logic classes (unchanged from the original companion) ===

    sealed class StepLine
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
        public readonly List<StepLine> Steps = new List<StepLine>();
        public int TotalMs;
        public string Problem;
    }

    static class LinkParser
    {
        public const string RequestHeader = "StratagemMacro link 1";
        public const string StatusHeader = "StratagemMacro companion 1";
        public const int MaxSteps = 64;
        public const int MaxWaitMs = 1000;
        public const int MaxTotalMs = 6000;
        public const int MaxName = 64;
        public const int MaxBytes = 8192;

        static readonly int[] MouseButtons = { 1, 2, 4, 5, 6 };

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

        static bool NoCallKey(int vk)
        {
            return (vk >= 0x5B && vk <= 0x5D) || vk == 0x5F || (vk >= 0xA6 && vk <= 0xB7);
        }

        static string ParseStep(Request request, string[] words)
        {
            if (words.Length != 6) return "a step has 5 fields";
            if (request.Steps.Count >= MaxSteps) return "more than " + MaxSteps + " steps";
            var step = new StepLine();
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

        public static string Status(string seq, string result, string version)
        {
            return StatusHeader + "\nversion " + version + "\nseq " + seq + "\nresult " + result + "\nend " + seq + "\n";
        }
    }

    sealed class SjsonParser
    {
        readonly string text;
        int at;

        SjsonParser(string text) { this.text = text; }

        public static Dictionary<string, object> Parse(string text, out string why)
        {
            why = null;
            try { return new SjsonParser(text ?? "").Members('\0'); }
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

    static class GameKeysReader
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

        public static string Describe(string text, bool folderThere, string why, string version)
        {
            Dictionary<string, object> stratagem = null;
            string from = "none";
            if (text != null)
            {
                string problem;
                Dictionary<string, object> root = SjsonParser.Parse(text, out problem);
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

        public static string Summary(string keys)
        {
            var parts = new List<string>();
            string from = "", why = "";
            foreach (string line in keys.Split('\n'))
            {
                if (line.StartsWith("from ", StringComparison.Ordinal)) from = line.Substring(5);
                else if (line.StartsWith("why ", StringComparison.Ordinal)) why = line.Substring(4);
                else if (line.StartsWith("key ", StringComparison.Ordinal)) parts.Add(line.Substring(4));
            }
            if (from == "none") return "the game's stratagem keys: not known (" + why + "); the mod uses its own settings";
            return "the game's stratagem keys" + (from == "default" ? " (the game's defaults)" : "") + ": "
                + string.Join(", ", parts.ToArray());
        }
    }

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

    static class KeysHelper
    {
        static readonly IntPtr Mark = new IntPtr(0x534D4143);
        const uint InputMouse = 0, InputKeyboard = 1;
        const uint KeyExtended = 0x1, KeyUp = 0x2, KeyScanCode = 0x8;
        static readonly Native.Input[] One = new Native.Input[1];
        static readonly int Size = Marshal.SizeOf(typeof(Native.Input));
        static uint gamePid;
        const string GameProcess = "helldivers2";

        public static bool Held(int vk)
        {
            return (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        public static bool Send(StepLine step, bool down, bool scanCodesOnly)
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
                    if (!string.Equals(process.ProcessName, GameProcess, StringComparison.OrdinalIgnoreCase)) return false;
                }
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            gamePid = pid;
            return true;
        }
    }
}

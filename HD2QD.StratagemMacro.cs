// StratagemMacro companion, reworked as a HD2 Mod Quick Deploy plugin.
//
// The original file was a standalone console program (StratagemMacroCompanion.exe) that watches the
// StratagemMacro link file written by the in-game mod, presses those keys with SendInput while the game's
// window is in front, and reports back through a status file and a keys file. This build keeps that whole
// behaviour but wraps it in the Plugin form required by the plugin authoring guide
// (docs/plugin-authors.zh-CN.md): a .NET Framework 4.8 class library named HD2QD.StratagemMacro.dll, with
// exactly one public type named Plugin, the required Api / Kind / Title / Summary members, a "window" card
// opened through the manager's tab or window host, and all blocking work (file watching, the registry read
// of the game's key bindings) moved to a background thread so the manager's window is never blocked.
//
// What changed for the plugin contract:
//   * public const int Api = 2; and public const string Kind = "window"; (read before any plugin code runs).
//   * Title(lang) / Summary(lang) return the manager's wording; every visible string goes through Words,
//     which looks up the manager's BCP 47 tag, then its language part, then English. Only English is
//     required; the Chinese texts below mirror what would, in a full build, live in Lang/en.json and
//     Lang/zh-CN.json embedded resources.
//   * The folder to watch is no longer a --dir argument: it comes from host["appdata"] (the player's Roaming
//     AppData, where Arrowhead\Helldivers2 lives), exactly where the mod writes its files.
//   * The console loop's Main became Start + Open. Start brings the watcher up once when the manager's
//     window starts; Open shows the live log as a tab (or a manager-framed window) for the player to read.
//     The console --selftest and --parse flags became a registered command line (Commands / Run), which
//     prints into the output writer the manager hands it.
//   * Nothing is written to the console; status lines go to the manager's status bar (host["foot"]) and to
//     the plugin's own log panel. Dialogues, when needed, use host["ask"] / host["tell"].
//   * The process/memory rules are unchanged: it still reads and writes only the three link/status/keys
//     files and the game's input_settings.config, and never touches the game process.
//
// Build as a class library (the manager loads HD2QD.StratagemMacro.dll):
//   csc /nologo /optimize /target:library /out:HD2QD.StratagemMacro.dll
//       /reference:PresentationCore.dll /reference:PresentationFramework.dll /reference:WindowsBase.dll
//       StratagemMacroPlugin.cs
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
[assembly: AssemblyVersion("0.8.0.0")]
[assembly: AssemblyFileVersion("0.8.0.0")]

namespace HD2QD.StratagemMacro
{
    // The plugin the manager calls by name. It is the only public type in the assembly.
    public class Plugin
    {
        // ---- required members -------------------------------------------------------------
        // Interface version. Must be a compile-time constant: the manager reads it before running any
        // plugin code.
        public const int Api = 2;

        // This plugin draws its own interface, opened from a card: a window.
        public const string Kind = "window";

        public static string Title(string lang) { return Words.Get(lang, "title"); }

        public static string Summary(string lang) { return Words.Get(lang, "summary"); }

        // ---- optional: game overlay -------------------------------------------------------
        // The official way to get an in-game hotkey (plugin-authors, the "call it up in game" section,
        // Quick Deploy 0.26.0+): the plugin only declares the key, the manager registers it with
        // RegisterHotKey itself (taken only while helldivers2.exe runs, nothing is injected into the game),
        // and on a press it calls Open() and lifts this plugin's tab above the game. Pressing it again
        // hides the tab and hands the keyboard back to the game.
        // Installing our own hook is explicitly forbidden by the guide: the same key would be registered
        // twice, and anti-cheat may block low-level hooks.
        // Key names follow the HD2 Mod Setting GUI: lower case, the numeric pad written "numpad 0" with a
        // space, optional ctrl+/shift+/alt+ prefixes. The player can change or clear it on the card; this
        // value is only the default.
        public const string OverlayKey = "numpad 0";

        // ---- optional: command line -------------------------------------------------------
        // Replaces the old --selftest / --parse flags. Each row is [name, description].
        public static readonly string[][] Commands =
        {
            new[] { "stratagem-companion", "Report the companion's state, or check the link protocol (--selftest / --parse <file>)" },
        };

        // Runs a registered command. 0 done, 1 refused, 2 bad usage. An exception the manager catches is
        // treated as refused.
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
                RefreshHotkeySettings();
                output.WriteLine("  hotkey: " + (string.IsNullOrEmpty(OverlayKey) ? "(none)" : OverlayKey)
                    + "  enabled=" + hkEnabled + "  autoHide=" + hkAutoHide
                    + "  hold=" + hkHold + "ms  gap=" + hkGap + "ms");
            }
            return 0;
        }

        // ---- optional: background start ---------------------------------------------------
        // Brought up once when the manager's window starts, so the companion presses codes without the
        // player ever opening the log. Returns true so the manager re-reads status (it shows the card).
        public static bool Start(Dictionary<string, object> host)
        {
            Prepare(host);
            EnsureWorker(host);
            // Return true so the manager re-reads status and shows this card running.
            return true;
        }

        // ---- window: Open -----------------------------------------------------------------
        // Three callers: the card's "open" button, the manager restoring the tab at startup, and (0.26.0+)
        // the OverlayKey press. The order the manager uses on a hotkey press is what makes an in-game
        // trigger work here: it calls Open FIRST and only then lifts the tab above the game and takes the
        // keyboard. So the reinforcement code is sent synchronously inside Open, while the game is still
        // the foreground window - moving that to a background thread would fire after the manager has
        // taken the focus, and the keys would land in the manager's window instead of in the game.
        static Action showTab;
        static Action closeTab;

        public static void Open(Window owner, Dictionary<string, object> host)
        {
            Prepare(host);
            EnsureWorker(host);
            string lang = Lang(host);

            // A hotkey call-up is the only time the game is in front when Open runs, so this doubles as
            // the discriminator: opening the card with the mouse never fires the code by accident.
            bool fired = TryCallReinforcement(host, lang);

            if (showTab != null)
            {
                showTab();
                if (fired && hkAutoHide) HideTabSoon();
                return;   // already open: just switch to it
            }

            FrameworkElement content = MakeContent(host);

            if (host.TryGetValue("tab", out var t)
                && t is Func<string, FrameworkElement, Action, Dictionary<string, object>> tab)
            {
                var handle = tab(Title(lang), content, OnTabClosed);
                if (handle != null)
                {
                    if (handle.TryGetValue("show", out var show)) showTab = show as Action;
                    if (handle.TryGetValue("close", out var cls)) closeTab = cls as Action;
                }
                if (fired && hkAutoHide) HideTabSoon();
                return;
            }
            // A manager before 0.25.0 has no tabs: use its window frame.
            if (host.TryGetValue("window", out var w)
                && w is Func<string, FrameworkElement, Window> window)
            {
                var win = window(Title(lang), content);
                win.Show();
                if (fired && hkAutoHide)
                {
                    var d = dispatcher;
                    if (d != null)
                        d.BeginInvoke(DispatcherPriority.Input, new Action(delegate { try { win.Close(); } catch { } }));
                }
            }
        }

        // Close the tab after Open has returned, so the manager's own "lift above the game" step still
        // runs first; closing from inside Open would fight it.
        static void HideTabSoon()
        {
            var close = closeTab;
            var d = dispatcher;
            if (close == null || d == null) return;
            d.BeginInvoke(DispatcherPriority.Input, new Action(delegate { try { close(); } catch { } }));
        }

        static void OnTabClosed()
        {
            showTab = null;
            closeTab = null;
            // The log panel is gone; keep the watcher running (Start raised it for the whole session),
            // so only the reference is dropped here.
            logBox = null;
            dispatcher = null;
            if (statusTimer != null) { statusTimer.Stop(); statusTimer = null; }
        }

        // ---- 一键呼叫增援 ---------------------------------------------------------------
        // Ctrl held from the first direction key to the last, exactly the way Helldivers 2 reads a
        // stratagem: up, down, right, left, up. The direction keys are NOT hard-coded: they are read back
        // from StratagemMacro-Keys.txt, the file this companion writes from the game's own
        // input_settings.config, so whatever the player bound in the game is what gets pressed.
        // It is fired by the manager's OverlayKey (see above), which is the sanctioned hotkey route.
        static int hkBusy;
        static int hkFired;

        const string SettingsName = "StratagemMacro.settings.txt";
        static long hkSettingsStamp = long.MinValue;
        static bool hkEnabled = true, hkAutoHide;
        static int hkHold = 30, hkGap = 25;

        // Sends the reinforcement code when this Open came from the in-game hotkey: only while the game is
        // the foreground window, and never twice at once (an overlapping run would leave Ctrl stuck down).
        static bool TryCallReinforcement(Dictionary<string, object> host, string lang)
        {
            RefreshHotkeySettings();
            if (!hkEnabled) return false;
            if (!Keys.GameInFront()) return false;
            if (Interlocked.CompareExchange(ref hkBusy, 1, 0) != 0) return false;
            try
            {
                string problem = CallReinforcement();
                hkFired++;
                Post(host, problem == null
                    ? Words.Get(lang, "fired") + " (" + hkFired + ")"
                    : Words.Get(lang, "fire_failed") + problem);
                return true;
            }
            catch (Exception e)
            {
                Post(host, Words.Get(lang, "fire_failed") + e.Message);
                return true;
            }
            finally { Interlocked.Exchange(ref hkBusy, 0); }
        }

        // The sequence itself, on the caller's (UI) thread: a handful of SendInput calls and ~200 ms of
        // waits, short enough that the manager's window does not visibly stall, and synchronous so it
        // finishes before the manager lifts the tab over the game and takes the keyboard.
        static string CallReinforcement()
        {
            var bind = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                { "start", 162 },   // left ctrl
                { "up", 87 },       // w
                { "down", 83 },     // s
                { "left", 65 },     // a
                { "right", 68 },    // d
            };
            ReadBindings(bind);
            int hold = hkHold < 1 ? 1 : hkHold;
            int gap = hkGap < 0 ? 0 : hkGap;
            int start = bind["start"];
            int[] code = { bind["up"], bind["down"], bind["right"], bind["left"], bind["up"] };

            if (!SendVk(start, true, false)) return "input_refused";
            try
            {
                foreach (int vk in code)
                {
                    if (!Keys.GameInFront()) return "not_in_front";
                    if (!SendVk(vk, true, true)) return "input_refused";
                    Thread.Sleep(hold);
                    if (!SendVk(vk, false, true)) return "input_refused";
                    Thread.Sleep(gap);
                }
                return null;
            }
            finally { SendVk(start, false, false); }
        }

        static bool SendVk(int vk, bool down, bool extended)
        {
            var step = new Step { Mouse = false, Vk = vk, Down = down, WaitMs = 0, Extended = extended };
            return Keys.Send(step, down, false);
        }

        // The game's real bindings, from the keys file this companion writes (see CheckKeys). Its lines are
        //   key <action> <trigger> <seconds> <device> <input name>
        // A gamepad-only or mouse-only binding is skipped, so the keyboard default stays in force.
        static void ReadBindings(Dictionary<string, int> into)
        {
            if (string.IsNullOrEmpty(keysPath)) return;
            string text = ReadShared(keysPath);
            if (string.IsNullOrEmpty(text)) return;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (!line.StartsWith("key ", StringComparison.Ordinal)) continue;
                string[] p = line.Split(' ');
                if (p.Length < 6) continue;
                if (p[4] != "Keyboard") continue;
                string name = line.Substring(("key " + p[1] + " " + p[2] + " " + p[3] + " " + p[4]).Length).Trim();
                int vk = NameToVk(name);
                if (vk > 0 && into.ContainsKey(p[1].ToLowerInvariant())) into[p[1].ToLowerInvariant()] = vk;
            }
        }

        // Key names as the game writes them. No System.Windows.Forms reference: the manager compiles this
        // against PresentationCore only, so virtual-key codes stay plain numbers.
        static int NameToVk(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            string n = name.Trim().ToLowerInvariant();
            if (n.Length == 1)
            {
                char c = n[0];
                if (c >= 'a' && c <= 'z') return c - 'a' + 0x41;
                if (c >= '0' && c <= '9') return c - '0' + 0x30;
            }
            switch (n)
            {
                case "up": return 38;
                case "down": return 40;
                case "left": return 37;
                case "right": return 39;
                case "left ctrl": case "lctrl": return 162;
                case "right ctrl": case "rctrl": return 163;
                case "left shift": case "lshift": return 160;
                case "right shift": case "rshift": return 161;
                case "left alt": case "lalt": return 164;
                case "right alt": case "ralt": return 165;
                case "space": return 32;
                case "enter": case "return": return 13;
                case "tab": return 9;
                case "esc": case "escape": return 27;
                case "backspace": return 8;
                case "delete": case "del": return 46;
                case "insert": return 45;
                case "home": return 36;
                case "end": return 35;
                case "page up": case "pageup": return 33;
                case "page down": case "pagedown": return 34;
                case "caps lock": case "capslock": return 20;
                case "backtick": return 192;
                case "minus": return 189;
                case "equal": return 187;
                case "comma": return 188;
                case "period": return 190;
                case "slash": return 191;
            }
            if (n.StartsWith("numpad ") && n.Length == 8)
            {
                char d = n[7];
                if (d >= '0' && d <= '9') return 0x60 + (d - '0');
            }
            if (n.Length >= 2 && n.Length <= 3 && (n[0] == 'f' || n[0] == 'F'))
            {
                int k;
                if (int.TryParse(n.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out k)
                    && k >= 1 && k <= 24) return 0x6F + k;
            }
            return 0;
        }

        // Optional tweaks, read from the manager's settings folder (host["home"]), one key=value per line.
        // The manager offers no config keys of its own, so the plugin keeps its own small file here:
        //   hotkeyEnabled=1        0 = the hotkey only opens the panel, it does not send a code
        //   hotkeyHide=0           1 = fold the panel back up at once after sending
        //   keyHoldMs=30           how long each direction key stays down
        //   keyGapMs=25            pause between direction keys
        static void RefreshHotkeySettings()
        {
            Dictionary<string, object> h = saved;
            if (h == null) return;
            string home = h.TryGetValue("home", out var v) ? v as string : null;
            if (string.IsNullOrEmpty(home)) return;
            string path = Path.Combine(home, SettingsName);
            long stamp;
            try { stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0; }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            catch (ArgumentException) { return; }
            if (stamp == hkSettingsStamp) return;
            hkSettingsStamp = stamp;
            hkEnabled = true; hkAutoHide = false; hkHold = 30; hkGap = 25;
            if (stamp == 0) return;
            string text = ReadShared(path);
            if (text == null) return;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();
                int num;
                bool yes = val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                switch (key)
                {
                    case "hotkeyenabled":
                        hkEnabled = val != "0" && !string.Equals(val, "false", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "hotkeyhide": hkAutoHide = yes; break;
                    case "keyholdms":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out num)
                            && num >= 1 && num <= 500) hkHold = num;
                        break;
                    case "keygapms":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out num)
                            && num >= 0 && num <= 500) hkGap = num;
                        break;
                }
            }
        }

        // A one-line state for the panel: running/watching, or why it is not. Names the folder so a wrong
        // appdata or a game that has not been started once shows up plainly.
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

            var hotkey = new TextBlock
            {
                Text = HotkeyNote(lang),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10),
                Foreground = Brush(host, "Yellow"),
            };
            panel.Children.Add(hotkey);

            // Refresh the state line every second so the player can see, without opening a terminal,
            // whether the companion is actually watching and which folder it watches (this is what the
            // mod reads back; if this line says "not running" the mod's "Companion is not running" is
            // explained by the folder/path shown here).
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

        // Quick Deploy 0.26.0 is the first manager that reads OverlayKey. Older builds still work, they
        // just have no in-game hotkey: the player opens the tab from the card instead.
        static bool ManagerHasOverlay(Dictionary<string, object> host)
        {
            string v = null;
            if (host != null) { object o; if (host.TryGetValue("version", out o)) v = o as string; }
            if (string.IsNullOrEmpty(v)) return false;   // no version key at all: an older manager
            string[] p = v.Trim().Split('.');
            int major = 0, minor = 0;
            if (p.Length > 0) int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out major);
            if (p.Length > 1) int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out minor);
            return major > 0 || minor >= 26;
        }

        static string ManagerVersion(Dictionary<string, object> host)
        {
            if (host == null) return "";
            object o;
            string v = host.TryGetValue("version", out o) ? o as string : null;
            return string.IsNullOrEmpty(v) ? "?" : v;
        }

        static string HotkeyNote(string lang)
        {
            Dictionary<string, object> h = saved;
            if (!ManagerHasOverlay(h))
                return Words.Get(lang, "hotkey_old") + ManagerVersion(h) + Words.Get(lang, "hotkey_old2");
            if (string.IsNullOrEmpty(OverlayKey)) return Words.Get(lang, "hotkey_none");
            return Words.Get(lang, "hotkey") + ": " + OverlayKey + ". " + Words.Get(lang, "hotkey_body");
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
        const string Version = "0.8.0";
        const string LinkName = "StratagemMacro-Link.txt";
        const string StatusName = "StratagemMacro-Companion.txt";
        const string KeysName = "StratagemMacro-Keys.txt";

        static readonly object gate = new object();
        static string linkPath, statusPath, keysPath, watchDir;
        static bool pathsReady;
        static Dictionary<string, object> saved;

        // Resolves the folder from the manager's host. Called on the UI thread; cheap.
        static void Prepare(Dictionary<string, object> host)
        {
            if (host == null) return;
            saved = host;
            if (pathsReady) return;
            // The mod writes its link / status / keys files ONLY to %APPDATA%\Arrowhead\Helldivers2
            // (the Roaming AppData), exactly where the original StratagemMacroCompanion.exe watched.
            // host["data"] is the game's INSTALL folder (…\steamapps\common\Helldivers 2\data) - it is
            // NOT where the mod talks, so it must never be used as the watch folder here.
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
                // A thread that has already died must be replaceable, or a crash in the watcher would
                // leave the card saying "running" forever while nothing actually watches.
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

        // One companion per folder (the mod's build may run its own on another folder).
        static string folderKey;

        // The watcher thread's entry. Any unexpected throw is reported into the log and the manager's
        // status bar (and the thread handle is cleared so a retry can happen) instead of dying in silence
        // the way a background thread does - a silent death is exactly what makes the mod say
        // "Companion is not running".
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
                            // The watcher wakes it at once; the timeout only covers a missed event.
                            Changed.WaitOne(500);
                            linkTouched = false;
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
        static string lastSeq = "";
        static volatile bool linkTouched;
        static volatile bool quitting;
        static readonly AutoResetEvent Changed = new AutoResetEvent(false);
        static readonly ManualResetEvent Stopped = new ManualResetEvent(false);
        static string lastProblem;

        static void Handle(Dictionary<string, object> host, string lang, Request request)
        {
            double age = (DateTime.UtcNow - SafeWriteTime(linkPath)).TotalSeconds;
            if (age > StaleSeconds)
            {
                Finish(host, lang, request, "refused stale", "not run: written "
                    + age.ToString("0.0", CultureInfo.InvariantCulture) + " s ago");
                return;
            }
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
                        if (!Keys.Send(step, false, request.ScanCodesOnly)) return "failed input_refused";
                        outcome = Wait(Math.Max(16, step.WaitMs));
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
            while (clock.ElapsedMilliseconds < ms)
            {
                string outcome = Interrupted();
                if (outcome != null) return outcome;
                Thread.Sleep(1);
            }
            return null;
        }

        static void Finish(Dictionary<string, object> host, string lang, Request request, string result, string line)
        {
            WriteStatus(host, lang, request.Seq, result);
            string label = request.Keys ? "keys" : request.Cancel ? "cancel" : "call " + request.Name;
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
                if (text == null) return;
            }
            string keys = GameKeys.Describe(Version, text, folderThere, why);
            if (there && keys.Contains("\nfrom none\n"))
            {
                Thread.Sleep(150);
                text = ReadShared(path);
                if (text == null) return;
                keys = GameKeys.Describe(Version, text, folderThere, why);
                if (keys.Contains("\nfrom none\n")) seen = null;
            }
            if (keys != keysWritten && WriteText(keysPath, keys))
            {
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
                    if (stream.Length > 1024 * 1024) return "";
                    return reader.ReadToEnd();
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        static Request ReadRequest()
        {
            string text = null;
            for (int attempt = 0; attempt < 5 && text == null; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(linkPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, Bytes))
                    {
                        text = reader.ReadToEnd();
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
            if (request == null)
            {
                output.WriteLine("bad: " + why + (incomplete ? " (incomplete)" : ""));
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
    // In a full plugin each language is its own embedded resource (Lang/en.json, Lang/zh-CN.json) read by a
    // Words loader. Kept inline here so the single source file is self-contained; the lookup order is the
    // manager's: full tag, then language part, then English.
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
                    { "fired", "one-key reinforcement sent" },
                    { "fire_failed", "reinforcement not sent: " },
                    { "hotkey", "In-game hotkey" },
                    { "hotkey_body", "Press it in the game to call the reinforcement code (Ctrl + up + down + right + left + up). The manager lifts this panel above the game; press the key again to fold it back and hand the keyboard to the game. The game needs borderless window mode. Set, change or clear the key on the plugin card." },
                    { "hotkey_none", "No in-game hotkey is set: set one on the plugin card to call the reinforcement code from inside the game." },
                    { "hotkey_old", "The in-game hotkey needs Quick Deploy 0.26.0 or newer; this manager is " },
                    { "hotkey_old2", "." },
                }
            },
            {
                "zh-CN", new Dictionary<string, string>
                {
                    { "title", "战术宏伴侣" },
                    { "summary", "在《绝地潜兵 2》窗口位于前台时，为 StratagemMacro MOD 按下战术代码对应的按键。" },
                    { "hint", "游戏期间请保持管理器运行。伴侣会监视游戏的链接文件并按键；关闭此标签只是隐藏日志，后台仍在运行。" },
                    { "state_running", "正在运行：监视游戏的链接文件。" },
                    { "state_stopped", "已停止。" },
                    { "no_dir", "未找到游戏目录（请先启动一次《绝地潜兵 2》）：" },
                    { "already_running", "该目录已有另一个伴侣在运行。" },
                    { "watching", "正在监视" },
                    { "stopped", "已停止。" },
                    { "done", "已完成" },
                    { "done_in", "已完成，用时 " },
                    { "after", "，用时 " },
                    { "ms", " 毫秒" },
                    { "not_in_front", "未执行：游戏窗口不在前台" },
                    { "steam_unusable", "Steam 目录不可用" },
                    { "keys_none", "游戏的战术菜单按键：未知" },
                    { "keys_head", "游戏的战术菜单按键" },
                    { "fired", "一键呼叫增援：已发送" },
                    { "fire_failed", "一键呼叫增援未执行：" },
                    { "hotkey", "游戏内快捷键" },
                    { "hotkey_body", "在游戏中按下它即可呼叫增援（按住 Ctrl，依次 上 下 右 左 上）。管理器会把本面板呼出到游戏画面上方；再按一次收起面板，键盘交还游戏。游戏需使用无边框窗口模式。按键可在插件卡片上设置、更改或清除。" },
                    { "hotkey_none", "尚未设置游戏内快捷键：请在插件卡片上设置一个，即可在游戏中直接呼叫增援。" },
                    { "hotkey_old", "游戏内快捷键需要 Quick Deploy 0.26.0 或更新版本；当前管理器为 " },
                    { "hotkey_old2", "。" },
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

    // ---- protocol model (unchanged) ------------------------------------------------------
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
    }

    static class Link
    {
        public const string RequestHeader = "StratagemMacro link 1";
        public const string StatusHeader = "StratagemMacro companion 1";
        public const int MaxSteps = 64;
        public const int MaxWaitMs = 1000;
        public const int MaxTotalMs = 6000;
        public const int MaxName = 64;

        static readonly int[] MouseButtons = { 1, 2, 4, 5, 6 };

        public static Request Parse(string text, out string why, out bool incomplete)
        {
            why = null;
            incomplete = false;
            if (text == null) { why = "no file"; incomplete = true; return null; }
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
            for (int i = 2; i < last; i++)
            {
                string problem = ParseLine(request, lines[i]);
                if (problem != null) { why = "line " + (i + 1) + ": " + problem; return null; }
            }
            if (!request.Cancel && !request.Keys && request.Name.Length == 0) { why = "no call line"; return null; }
            if (!request.Cancel && !request.Keys && request.Steps.Count == 0) { why = "no steps"; return null; }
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
            if (!Number(words[3], out down) || down > 1) return "press is 1 or 0";
            if (!Number(words[4], out wait) || wait > MaxWaitMs) return "wait is 0 to " + MaxWaitMs + " ms";
            foreach (char c in words[5])
            {
                if (c == 'x') step.Extended = true;
                else if (c == 'r') step.Repress = true;
                else if (c != '-') return "unknown flag " + c;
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

    // ---- SJSON reader (unchanged) --------------------------------------------------------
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

    // ---- the game's key bindings (unchanged logic, version passed in) --------------------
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

    // ---- Win32 (unchanged) ---------------------------------------------------------------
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

    // ---- self test (was --selftest; prints into the manager's output writer) -------------
    static class SelfTest
    {
        static int failures;

        static void Check(TextWriter o, bool ok, string what)
        {
            o.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
            if (!ok) failures++;
        }

        public static int Run(TextWriter o)
        {
            string why;
            bool incomplete;
            string good = "StratagemMacro link 1\nseq 1793000000 3\ncall Orbital Laser\nscancode 0\n"
                + "step k 162 1 50 -\nstep k 87 1 30 r\nstep k 87 0 30 -\nstep k 38 1 30 xr\nstep k 38 0 30 x\n"
                + "step m 6 1 30 -\nstep m 6 0 30 -\nstep k 162 0 0 -\nend 1793000000 3\n";
            Request r = Link.Parse(good, out why, out incomplete);
            Check(o, r != null, "a whole request parses (" + why + ")");
            if (r != null)
            {
                Check(o, r.Seq == "1793000000 3" && r.Name == "Orbital Laser" && !r.Cancel, "seq and name");
                Check(o, r.Steps.Count == 8 && r.TotalMs == 230, "8 steps, 230 ms");
                Check(o, r.Steps[1].Repress && !r.Steps[1].Extended && r.Steps[3].Extended && r.Steps[3].Repress, "flags");
                Check(o, r.Steps[5].Mouse && r.Steps[5].Vk == 6 && r.Steps[5].Down, "a mouse button");
            }
            Check(o, Link.Parse(good.Replace("\n", "\r\n"), out why, out incomplete) != null, "CRLF is read too");
            Check(o, Link.Parse(good.Substring(0, good.Length - 20), out why, out incomplete) == null && incomplete,
                "a file being written is incomplete");
            var cancel = Link.Parse("StratagemMacro link 1\nseq 5 6\ncancel\nend 5 6\n", out why, out incomplete);
            Check(o, cancel != null && cancel.Cancel && cancel.Steps.Count == 0, "a cancel");
            var keysreq = Link.Parse("StratagemMacro link 1\nseq 5 7\nkeys\nend 5 7\n", out why, out incomplete);
            Check(o, keysreq != null && keysreq.Keys && !keysreq.Cancel && keysreq.Steps.Count == 0, "a keys request");
            Check(o, Link.Parse("StratagemMacro link 2\nseq 5 6\ncancel\nend 5 6\n", out why, out incomplete) == null && !incomplete,
                "another protocol is refused");
            Check(o, Link.Parse(good.Replace("step k 87 1 30 r", "step k 87 1 3000 r"), out why, out incomplete) == null && !incomplete,
                "a wait over 1000 ms is refused");
            Check(o, Link.Parse(good.Replace("step m 6 1 30 -", "step m 7 1 30 -"), out why, out incomplete) == null,
                "a mouse button that is none is refused");
            Check(o, Link.Parse(good.Replace("step k 162 1 50 -", "step k 0 1 50 -"), out why, out incomplete) == null, "key 0 is refused");
            Check(o, Link.Parse(good.Replace("step k 162 1 50 -", "step k 162 1 50 q"), out why, out incomplete) == null, "an unknown flag is refused");
            Check(o, Link.Parse(good.Replace("call Orbital Laser", "call Orbital\u00e9"), out why, out incomplete) == null, "a non-ASCII name is refused");
            Check(o, Link.Parse(good.Replace("seq 1793000000 3", "seq x 3").Replace("end 1793000000 3", "end x 3"), out why, out incomplete) == null,
                "a bad seq is refused");
            var many = new StringBuilder("StratagemMacro link 1\nseq 1 1\ncall X\n");
            for (int i = 0; i < 65; i++) many.Append("step k 87 1 0 -\n");
            many.Append("end 1 1\n");
            Check(o, Link.Parse(many.ToString(), out why, out incomplete) == null, "65 steps are refused");
            string status = Link.Status("0.7.0", "1 2", "done 120");
            Check(o, status == "StratagemMacro companion 1\nversion 0.7.0\nseq 1 2\nresult done 120\nend 1 2\n", "the status text");
            Check(o, Marshal.SizeOf(typeof(Native.Input)) == (IntPtr.Size == 8 ? 40 : 28), "the INPUT record's size");
            string head = GameKeys.Header + "\nversion 0.7.0\n";
            string input = "// This file is the input config save file.\nPlayer = {\n\tX = [ { trigger = \"Tap\" device_type = \"Keyboard\" input = \"q\" } ]\n}\n"
                + "Stratagem = {\n\tStart = [\n\t\t{\n\t\t\ttrigger = \"Hold\"\n\t\t\tdevice_type = \"PadDS\"\n\t\t\tinput = \"L1\"\n\t\t}\n"
                + "\t\t{\n\t\t\ttrigger = \"Press\"\n\t\t\tdevice_type = \"Keyboard\"\n\t\t\tinput = \"b\"\n\t\t\tthreshold = 0.20000000298023224\n"
                + "\t\t\tinput_type = \"Button\"\n\t\t\tfixed_layout_id = 48\n\t\t}\n\t]\n"
                + "\tUp = [ { trigger = \"Press\" device_type = \"Keyboard\" input = \"left ctrl\" combine = \"Overlap\" }"
                + " { trigger = \"Press\" device_type = \"Keyboard\" input = \"w\" }"
                + " { trigger = \"Press\" device_type = \"Mouse\" input = \"MouseButton4\" } ]\n"
                + "\tDown = [ { trigger = \"Press\" device_type = \"PadXBOX\" input = \"XboxDown\" } ]\n}\n"
                + "settings = {\n\tmouse_sensitivity = [\n\t\t0.08999999612569809\n\t\t0.08999999612569809\n\t]\n}\n";
            string keys = GameKeys.Describe("0.7.0", input, true, null);
            Check(o, keys == head + "from game\nkey start Press 0.2 Keyboard b\nkey up Press 0 Mouse MouseButton4\nkey down none\n"
                + "key left Press 0 Keyboard a\nkey right Press 0 Keyboard d\nend\n",
                "the game's keys: changed, a combination left out, a gamepad's only none, the rest defaults");
            Check(o, GameKeys.Describe("0.7.0", input.Replace("\n", "\r\n"), true, null) == keys, "the game's keys: CRLF read too");
            Check(o, GameKeys.Describe("0.7.0", null, true, null) == head + "from default\nkey start Hold 0 Keyboard left ctrl\n"
                + "key up Press 0 Keyboard w\nkey down Press 0 Keyboard s\nkey left Press 0 Keyboard a\nkey right Press 0 Keyboard d\nend\n",
                "no input file: the game's defaults");
            Check(o, GameKeys.Describe("0.7.0", null, false, "no Steam user logged in")
                == head + "from none\nwhy no Steam user logged in\nend\n", "no folder: not known, and why");
            Check(o, GameKeys.Describe("0.7.0", "Stratagem = {\n\tStart = [ { input = \"b\"", true, null).StartsWith(head
                + "from none\nwhy " + GameKeys.InputFile + " unreadable: ", StringComparison.Ordinal), "a broken input file: not known");
            o.WriteLine(failures == 0 ? "all passed" : failures + " failed");
            return failures == 0 ? 0 : 1;
        }
    }
}

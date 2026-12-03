// HD2QD.StratagemMacro.cs
// Stratagem Macro Companion -- HD2 Mod Quick Deploy 插件版（按官方 plugin-authors 规范重写）
// 契约：单个名为 Plugin 的公开类；Api/Kind 为 const；host 为纯 Dictionary<string,object>；
//       不引用任何宿主类型；不使用键盘钩子（官方禁止，反作弊风险）。
// 功能：1) 后台监听 %APPDATA%\Arrowhead\Helldivers2\StratagemMacro-Link.txt，逐 seq 应答 mod 请求，
//          回写 StratagemMacro-Companion.txt（seq / result done <ms> / end）
//       2) 卡片按钮【一键呼叫增援】：按住 Ctrl，依次发 上 下 右 左 上，键位/延迟可在插件配置文件自定义
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

public class Plugin
{
    // ---------- 必需成员（管理器在运行插件任何代码前读取 Api/Kind） ----------
    public const int Api = 2;
    public const string Kind = "panel";

    // ---------- 功能命名 ----------
    private const string FeatureName = "一键呼叫增援";

    // ---------- 监视目录 / 状态 ----------
    private static string watchDir;
    private static string homeDir;
    private static string statusLine = "Stopped.";
    private static volatile bool running;
    private static Thread worker;
    private static Mutex singleInstance;
    private static string settingsPath;

    private static int lastSeq = -1;
    private static int lastElapsedMs = -1;
    private static DateTime lastAnswerAt = DateTime.MinValue;

    public static string Title(string lang)
    {
        return IsZh(lang) ? "战备宏助手" : "Stratagem Macro Companion";
    }

    public static string Summary(string lang)
    {
        return IsZh(lang)
            ? "监听 StratagemMacro-Link.txt，替游戏内 mod 自动按战备码；并提供一键呼叫增援按钮。"
            : "Watches StratagemMacro-Link.txt and presses stratagem keys for the in-game mod; plus a one-key reinforcement button.";
    }

    private static bool IsZh(string lang)
    {
        return lang != null && lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
    }

    // ---------- 生命周期：管理器启动时在后台跑一次 ----------
    public static bool Start(Dictionary<string, object> host)
    {
        ResolveDirs(host);
        EnsureWatcher();
        return false;
    }

    // ---------- 卡片正文 ----------
    private static TextBlock statusText;
    private static DispatcherTimer uiTimer;

    public static FrameworkElement Panel(Window owner, Dictionary<string, object> host)
    {
        ResolveDirs(host);
        EnsureWatcher();

        var root = new StackPanel { Margin = new Thickness(12) };

        statusText = new TextBlock
        {
            Text = BuildStatus(),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 10)
        };
        root.Children.Add(statusText);

        var btn = new Button
        {
            Content = FeatureName,
            Padding = new Thickness(14, 6, 14, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            FontSize = 14
        };
        btn.Click += (s, e) => TriggerReinforcement();
        root.Children.Add(btn);

        var hint = new TextBlock
        {
            Text = IsZh(GetLang(host))
                ? "提示：游戏里按 mod 快捷键由本助手自动应答；本按钮在当前激活的游戏窗口里直接发送增援码。\n自定义键位与延迟请编辑配置文件：" + (settingsPath ?? "")
                : "Tip: in-game mod hotkeys are answered automatically; this button sends the reinforcement code to the active game window.\nCustomize keys/delays in: " + (settingsPath ?? ""),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Opacity = 0.75,
            Margin = new Thickness(0, 10, 0, 0)
        };
        root.Children.Add(hint);

        if (uiTimer == null)
        {
            uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            uiTimer.Tick += (s, e) => { if (statusText != null) statusText.Text = BuildStatus(); };
            uiTimer.Start();
        }
        return root;
    }

    private static string GetLang(Dictionary<string, object> host)
    {
        object v;
        return (host != null && host.TryGetValue("lang", out v) && v is string) ? (string)v : "en";
    }

    private static string BuildStatus()
    {
        string dir = string.IsNullOrEmpty(watchDir) ? "(unknown dir)" : watchDir;
        if (!running)
            return "已停止 / Stopped.\n监视目录 / Watching: " + dir;

        string ans = lastSeq < 0
            ? "等待 mod 请求... / waiting for mod requests..."
            : "最近应答 seq " + lastSeq.ToString(CultureInfo.InvariantCulture) +
              "，用时 " + lastElapsedMs.ToString(CultureInfo.InvariantCulture) + " ms @ " +
              lastAnswerAt.ToString("HH:mm:ss");
        return "运行中 / Running.\n监视目录 / Watching: " + dir + "\n" + ans;
    }

    // ---------- 目录：始终用 Roaming（官方 host["appdata"] 即玩家 Roaming） ----------
    private static void ResolveDirs(Dictionary<string, object> host)
    {
        object h;
        if (host != null && host.TryGetValue("home", out h) && h is string)
            homeDir = (string)h;

        string appdata = null;
        object a;
        if (host != null && host.TryGetValue("appdata", out a) && a is string)
            appdata = (string)a;
        if (string.IsNullOrEmpty(appdata))
            appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        watchDir = Path.Combine(appdata, "Arrowhead", "Helldivers2");
        try { Directory.CreateDirectory(watchDir); } catch { }

        if (!string.IsNullOrEmpty(homeDir))
        {
            try { Directory.CreateDirectory(homeDir); } catch { }
            settingsPath = Path.Combine(homeDir, "StratagemMacro.settings.txt");
        }
        else
        {
            settingsPath = Path.Combine(watchDir ?? ".", "StratagemMacro.settings.txt");
        }
    }

    // ---------- 单实例 + 监视线程 ----------
    private static void EnsureWatcher()
    {
        if (running) return;
        if (string.IsNullOrEmpty(watchDir)) return;

        bool createdNew;
        try
        {
            singleInstance = new Mutex(true, @"Local\StratagemMacroCompanion", out createdNew);
            if (!createdNew)
            {
                statusLine = "Another companion instance is already running.";
                return;
            }
        }
        catch { /* 无命名对象权限时降级 */ }

        running = true;
        worker = new Thread(WatchLoop) { IsBackground = true, Name = "SMC-Watcher" };
        worker.Start();
    }

    private static void WatchLoop()
    {
        try
        {
            while (running)
            {
                try { Handle(); } catch (Exception ex) { statusLine = "watch error: " + ex.Message; }
                Thread.Sleep(20);
            }
        }
        catch (Exception ex) { statusLine = "watcher stopped: " + ex.Message; }
    }

    // ---------- mod 请求应答（核心，逐 seq） ----------
    private static void Handle()
    {
        if (string.IsNullOrEmpty(watchDir)) return;
        string link = Path.Combine(watchDir, "StratagemMacro-Link.txt");
        if (!File.Exists(link)) return;

        string content;
        try { content = File.ReadAllText(link, Encoding.UTF8); }
        catch { return; } // 可能正被 mod 写，跳过本轮
        if (string.IsNullOrWhiteSpace(content)) return;

        int seq = ParseInt(content, "seq");
        if (seq < 0) return;

        string statusPath = Path.Combine(watchDir, "StratagemMacro-Companion.txt");
        if (File.Exists(statusPath))
        {
            string prev;
            try { prev = File.ReadAllText(statusPath, Encoding.UTF8); } catch { prev = ""; }
            if (prev.Contains("seq " + seq.ToString(CultureInfo.InvariantCulture)) &&
                prev.Contains("end " + seq.ToString(CultureInfo.InvariantCulture)))
                return;
        }

        var keys = ParseKeys(content);
        if (keys.Count == 0) return;

        int hold = GetInt("keyHoldMs", 40);
        int delay = GetInt("keyDelayMs", 40);

        int startMs = Environment.TickCount;
        try
        {
            SendKey(VK_CONTROL, true);
            try
            {
                foreach (var k in keys)
                {
                    ushort vk = NameToVk(k);
                    SendKey(vk, true);
                    Thread.Sleep(hold);
                    SendKey(vk, false);
                    Thread.Sleep(delay);
                }
            }
            finally { SendKey(VK_CONTROL, false); }
        }
        catch (Exception ex) { statusLine = "press error: " + ex.Message; return; }

        int elapsed = Environment.TickCount - startMs;
        WriteStatus(statusPath, seq, elapsed);
        lastSeq = seq; lastElapsedMs = elapsed; lastAnswerAt = DateTime.Now;
    }

    private static void WriteStatus(string path, int seq, int elapsedMs)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("seq " + seq.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("result done " + elapsedMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("end " + seq.ToString(CultureInfo.InvariantCulture));
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex) { statusLine = "status write error: " + ex.Message; }
    }

    private static int ParseInt(string content, string keyword)
    {
        foreach (var raw in content.Split('\n'))
        {
            var t = raw.Trim();
            if (t.StartsWith(keyword + " ", StringComparison.OrdinalIgnoreCase))
            {
                int n;
                if (int.TryParse(t.Substring(keyword.Length + 1).Trim(),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                    return n;
            }
        }
        return -1;
    }

    private static List<string> ParseKeys(string content)
    {
        var list = new List<string>();
        foreach (var raw in content.Split('\n'))
        {
            var t = raw.Trim();
            if (t.StartsWith("key ", StringComparison.OrdinalIgnoreCase))
            {
                var k = t.Substring(4).Trim();
                if (!string.IsNullOrEmpty(k)) list.Add(k);
            }
        }
        return list;
    }

    // ---------- 一键呼叫增援（按钮触发，无键盘钩子） ----------
    private static int seqBusy;

    private static void TriggerReinforcement()
    {
        if (!IsGameForeground())
        {
            statusLine = "请把游戏窗口置于前台后再点【" + FeatureName + "】。";
            return;
        }
        if (Interlocked.CompareExchange(ref seqBusy, 1, 0) != 0)
            return;

        var t = new Thread(() =>
        {
            try { RunReinforcement(); }
            catch (Exception ex) { statusLine = FeatureName + " error: " + ex.Message; }
            finally { Interlocked.Exchange(ref seqBusy, 0); }
        }) { IsBackground = true };
        t.Start();
    }

    private static void RunReinforcement()
    {
        int hold = GetInt("keyHoldMs", 40);
        int delay = GetInt("keyDelayMs", 40);

        bool wasd = GetInt("useWASD", 0) == 1;
        string[] dirs = wasd
            ? new[] { "W", "S", "D", "A", "W" }
            : new[] { "Up", "Down", "Right", "Left", "Up" };

        SendKey(VK_CONTROL, true);
        try
        {
            foreach (var d in dirs)
            {
                ushort vk = NameToVk(d);
                SendKey(vk, true);
                Thread.Sleep(hold);
                SendKey(vk, false);
                Thread.Sleep(delay);
            }
        }
        finally { SendKey(VK_CONTROL, false); }
        statusLine = FeatureName + " 已发送：Ctrl + " + string.Join(" ", dirs);
    }

    // ---------- 插件自定义配置（存于 home 目录，key=value 文本） ----------
    private static readonly Dictionary<string, string> settings = LoadSettings();

    private static Dictionary<string, string> LoadSettings()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (settingsPath != null && File.Exists(settingsPath))
            {
                foreach (var raw in File.ReadAllLines(settingsPath, Encoding.UTF8))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq > 0) d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }
        }
        catch { }
        return d;
    }

    private static int GetInt(string key, int fallback)
    {
        string v;
        if (settings.TryGetValue(key, out v))
        {
            int n;
            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n > 0)
                return n;
        }
        return fallback;
    }

    // ---------- 键名 -> 虚拟键码（零 WinForms / 零 Enum.Parse） ----------
    private const ushort VK_BACK = 0x08, VK_TAB = 0x09, VK_RETURN = 0x0D, VK_SHIFT = 0x10,
        VK_CONTROL = 0x11, VK_MENU = 0x12, VK_ESCAPE = 0x1B, VK_SPACE = 0x20,
        VK_LEFT = 0x25, VK_UP = 0x26, VK_RIGHT = 0x27, VK_DOWN = 0x28,
        VK_INSERT = 0x2D, VK_DELETE = 0x2E;

    private static ushort NameToVk(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        string n = name.Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "");

        switch (n)
        {
            case "ctrl": case "control": case "ctrlkey": return VK_CONTROL;
            case "shift": return VK_SHIFT;
            case "alt": case "menu": return VK_MENU;
            case "space": return VK_SPACE;
            case "enter": case "return": return VK_RETURN;
            case "esc": case "escape": return VK_ESCAPE;
            case "tab": return VK_TAB;
            case "backspace": case "back": return VK_BACK;
            case "up": case "w": return VK_UP;
            case "down": case "s": return VK_DOWN;
            case "left": case "a": return VK_LEFT;
            case "right": case "d": return VK_RIGHT;
            case "insert": return VK_INSERT;
            case "delete": case "del": return VK_DELETE;
        }

        if (n.StartsWith("f"))
        {
            int f;
            if (int.TryParse(n.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out f)
                && f >= 1 && f <= 24) return (ushort)(0x6F + f);
        }
        if (n.StartsWith("numpad") || n.StartsWith("num"))
        {
            string tail = n.StartsWith("numpad") ? n.Substring(6) : n.Substring(3);
            int d;
            if (int.TryParse(tail, NumberStyles.Integer, CultureInfo.InvariantCulture, out d)
                && d >= 0 && d <= 9) return (ushort)(0x60 + d);
        }
        if (n.Length == 1)
        {
            char c = n[0];
            if (c >= 'a' && c <= 'z') return (ushort)(c - 32);
            if (c >= '0' && c <= '9') return (ushort)c;
        }
        return 0;
    }

    // ---------- SendInput ----------
    private static void SendKey(ushort vk, bool down)
    {
        if (vk == 0) return;
        const ushort KEYEVENTF_KEYUP = 0x0002;
        const ushort KEYEVENTF_EXTENDEDKEY = 0x0001;

        bool extended = vk == VK_UP || vk == VK_DOWN || vk == VK_LEFT || vk == VK_RIGHT
                        || vk == VK_INSERT || vk == VK_DELETE || vk == VK_RETURN;

        var inp = new INPUT { type = 1 };
        inp.ki.wVk = vk;
        inp.ki.wScan = 0;
        inp.ki.time = 0;
        inp.ki.dwExtraInfo = IntPtr.Zero;
        ushort f = 0;
        if (extended) f |= KEYEVENTF_EXTENDEDKEY;
        if (!down) f |= KEYEVENTF_KEYUP;
        inp.ki.dwFlags = f;

        SendInput(1, new[] { inp }, Marshal.SizeOf(typeof(INPUT)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public KEYBDINPUT ki; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int max);

    private static bool IsGameForeground()
    {
        try
        {
            var sb = new StringBuilder(256);
            GetWindowText(GetForegroundWindow(), sb, sb.Capacity);
            return sb.ToString().IndexOf("Helldivers", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return false; }
    }
}

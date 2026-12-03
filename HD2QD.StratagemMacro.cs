// HD2QD.StratagemMacro.cs - Stratagem Macro Companion 插件版
// 功能：1) 监听 Link.txt 应答 mod 请求  2) 一键呼叫增援（默认小键盘0）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Threading;

// ---------- 插件宿主接口（与 HD2 管理器约定一致，置于全局命名空间） ----------
public interface IHD2QDPlugin
{
    string Name { get; }
    string Description { get; }
    void Init(IHD2QDPluginHost host);
    bool Start();
    void Stop();
}

public interface IHD2QDPluginHost
{
    string this[string key] { get; }
    void Log(string message);
}

public class HD2QDStratagemMacro : IHD2QDPlugin
{
    // ---------- 插件宿主接口 ----------
    private IHD2QDPluginHost host;
    private Thread worker;
    private volatile bool running;
    private string watchDir;
    private string statusLine = "Stopped.";

    // ---------- 热键与序列状态 ----------
    private IntPtr hookHandle = IntPtr.Zero;
    private LowLevelKeyboardProc hookProc;
    private volatile int seqBusy;
    private string hotkeyName = "NumPad0";

    // ---------- 功能命名 ----------
    private const string FeatureName = "一键呼叫增援";

    public string Name => "Stratagem Macro Companion";
    public string Description =>
        "Watches StratagemMacro-Link.txt and presses stratagem keys. " +
        "【一键呼叫增援】默认小键盘0触发 Ctrl+↑↓→←↑ 序列，可在面板自定义热键。";

    public void Init(IHD2QDPluginHost host)
    {
        this.host = host;
        Prepare();
    }

    // ---------- 目录推导：始终用 Roaming ----------
    private void Prepare()
    {
        string appdata = null;
        try { appdata = host != null ? host["appdata"] : null; } catch { }
        if (string.IsNullOrEmpty(appdata))
        {
            appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }
        watchDir = Path.Combine(appdata, "Arrowhead", "Helldivers2");
        try { Directory.CreateDirectory(watchDir); } catch { }
    }

    public bool Start()
    {
        if (worker != null && worker.IsAlive) return true;

        if (!TryAcquireLock(watchDir))
        {
            statusLine = "Another companion is already running for this folder.";
            Log(statusLine);
            return false;
        }

        running = true;
        worker = new Thread(WatchLoop) { IsBackground = true, Name = "SMC-Watcher" };
        worker.Start();

        InstallHook();
        Log("Running: watching " + watchDir);
        Log(FeatureName + " 已就绪，热键：" + ResolveHotkeyName());
        return true;
    }

    public void Stop()
    {
        running = false;
        RemoveHook();
        ReleaseLock();
        var w = worker; worker = null;
        try { w?.Join(500); } catch { }
        statusLine = "Stopped.";
    }

    // ---------- 低级键盘钩子 ----------
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN     = 0x0100;
    private const int WM_SYSKEYDOWN  = 0x0104;

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public IntPtr dwExtraInfo;
    }

    private void InstallHook()
    {
        if (hookHandle != IntPtr.Zero) return;
        hookProc = HookCallback;
        using (var p = Process.GetCurrentProcess())
        using (var m = p.MainModule)
        {
            hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, hookProc,
                                          GetModuleHandle(m.ModuleName), 0);
        }
        if (hookHandle == IntPtr.Zero)
            Log("Failed to install keyboard hook: " + Marshal.GetLastWin32Error());
    }

    private void RemoveHook()
    {
        if (hookHandle != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(hookHandle); } catch { }
            hookHandle = IntPtr.Zero;
        }
        hookProc = null;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 &&
                (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                int target = ResolveHotkey();
                if (target > 0 && (int)info.vkCode == target)
                {
                    if (IsGameForeground() && Interlocked.CompareExchange(ref seqBusy, 1, 0) == 0)
                    {
                        var t = new Thread(() =>
                        {
                            try { CallReinforcement(); }
                            catch (Exception ex) { Log(FeatureName + " error: " + ex.Message); }
                            finally { Interlocked.Exchange(ref seqBusy, 0); }
                        }) { IsBackground = true };
                        t.Start();
                        return (IntPtr)1;
                    }
                }
            }
        }
        catch (Exception ex) { Log("hook error: " + ex.Message); }
        return CallNextHookEx(hookHandle, nCode, wParam, lParam);
    }

    private int ResolveHotkey()
    {
        try
        {
            string name = host != null ? (host["hotkey"] ?? hotkeyName) : hotkeyName;
            if (string.IsNullOrWhiteSpace(name)) name = "NumPad0";
            return (int)(System.Windows.Forms.Keys)Enum.Parse(
                typeof(System.Windows.Forms.Keys), name.Trim(), true);
        }
        catch { return (int)System.Windows.Forms.Keys.NumPad0; }
    }

    private string ResolveHotkeyName()
    {
        try
        {
            string name = host != null ? (host["hotkey"] ?? hotkeyName) : hotkeyName;
            return string.IsNullOrWhiteSpace(name) ? "NumPad0" : name.Trim();
        }
        catch { return "NumPad0"; }
    }

    // ---------- 一键呼叫增援：Ctrl+↑↓→←↑ ----------
    private void CallReinforcement()
    {
        int hold  = ReadModSetting("keyHoldMs", 40);
        int delay = ReadModSetting("keyDelayMs", 40);

        var seq = new[] { "Up", "Down", "Right", "Left", "Up" };

        SendKey((ushort)System.Windows.Forms.Keys.ControlKey, true);
        try
        {
            foreach (var d in seq)
            {
                ushort vk = ResolveKey(d);
                SendKey(vk, true);
                Thread.Sleep(hold);
                SendKey(vk, false);
                Thread.Sleep(delay);
            }
        }
        finally
        {
            SendKey((ushort)System.Windows.Forms.Keys.ControlKey, false);
        }
        Log(FeatureName + "：Ctrl+" + string.Join("+", seq) + " 已发送");
    }

    // ---------- 原有：监视循环 ----------
    private void WatchLoop()
    {
        try
        {
            while (running)
            {
                try { Handle(); }
                catch (Exception ex) { Log("watch error: " + ex.Message); }
                Thread.Sleep(20);
            }
        }
        catch (Exception ex) { Log("watcher stopped by an error: " + ex.Message); }
    }

    // ---------- 原有：Link.txt 请求应答 ----------
    private void Handle()
    {
        string link = Path.Combine(watchDir, "StratagemMacro-Link.txt");
        if (!File.Exists(link)) return;

        try
        {
            string content = File.ReadAllText(link, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(content)) return;

            // 解析 seq
            int seq = -1;
            foreach (var line in content.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith("seq ", StringComparison.OrdinalIgnoreCase))
                {
                    int n;
                    if (int.TryParse(t.Substring(4).Trim(), NumberStyles.Integer,
                                     CultureInfo.InvariantCulture, out n))
                        seq = n;
                    break;
                }
            }
            if (seq < 0) return;

            // 检查是否已处理过该 seq
            string statusPath = Path.Combine(watchDir, "StratagemMacro-Companion.txt");
            if (File.Exists(statusPath))
            {
                string prev = File.ReadAllText(statusPath, Encoding.UTF8);
                if (prev.Contains("seq " + seq) && prev.Contains("end " + seq))
                    return;
            }

            // 执行按键
            var keys = ParseKeys(content);
            if (keys.Count == 0) return;

            int hold  = ReadModSetting("keyHoldMs", 40);
            int delay = ReadModSetting("keyDelayMs", 40);

            int startMs = Environment.TickCount;
            SendKey((ushort)System.Windows.Forms.Keys.ControlKey, true);
            try
            {
                foreach (var k in keys)
                {
                    ushort vk = ResolveKey(k);
                    SendKey(vk, true);
                    Thread.Sleep(hold);
                    SendKey(vk, false);
                    Thread.Sleep(delay);
                }
            }
            finally
            {
                SendKey((ushort)System.Windows.Forms.Keys.ControlKey, false);
            }
            int elapsed = Environment.TickCount - startMs;

            // 回写状态（原有 Finish 逻辑）
            WriteStatus(statusPath, seq, elapsed);
        }
        catch (Exception ex) { Log("handle error: " + ex.Message); }
    }

    private List<string> ParseKeys(string content)
    {
        var list = new List<string>();
        foreach (var line in content.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("key ", StringComparison.OrdinalIgnoreCase))
            {
                var k = t.Substring(4).Trim();
                if (!string.IsNullOrEmpty(k)) list.Add(k);
            }
        }
        return list;
    }

    private void WriteStatus(string path, int seq, int elapsedMs)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("seq " + seq.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("result done " + elapsedMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("end " + seq.ToString(CultureInfo.InvariantCulture));
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex) { Log("status write error: " + ex.Message); }
    }

    private ushort ResolveKey(string name)
    {
        try
        {
            string map = host != null ? host["bind_" + name] : null;
            if (!string.IsNullOrWhiteSpace(map))
                return (ushort)(int)(System.Windows.Forms.Keys)Enum.Parse(
                    typeof(System.Windows.Forms.Keys), map.Trim(), true);
        }
        catch { }
        switch (name)
        {
            case "Up":    return (ushort)System.Windows.Forms.Keys.Up;
            case "Down":  return (ushort)System.Windows.Forms.Keys.Down;
            case "Left":  return (ushort)System.Windows.Forms.Keys.Left;
            case "Right": return (ushort)System.Windows.Forms.Keys.Right;
        }
        return (ushort)System.Windows.Forms.Keys.Up;
    }

    private int ReadModSetting(string key, int fallback)
    {
        try
        {
            string v = host != null ? host[key] : null;
            int n;
            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n > 0)
                return n;
        }
        catch { }
        return fallback;
    }

    private void SendKey(ushort vk, bool down)
    {
        const ushort KEYEVENTF_KEYUP = 0x0002;
        const ushort KEYEVENTF_EXTENDEDKEY = 0x0001;

        var inp = new INPUT { type = 1 };
        inp.ki.wVk = vk;
        inp.ki.wScan = 0;
        inp.ki.time = 0;
        inp.ki.dwExtraInfo = IntPtr.Zero;
        inp.ki.dwFlags = (uint)(down ? KEYEVENTF_EXTENDEDKEY : (KEYEVENTF_KEYUP | KEYEVENTF_EXTENDEDKEY));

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

    private bool IsGameForeground()
    {
        try
        {
            var sb = new StringBuilder(256);
            GetWindowText(GetForegroundWindow(), sb, sb.Capacity);
            string t = sb.ToString();
            return t.IndexOf("Helldivers", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return false; }
    }

    private void Log(string msg)
    {
        statusLine = msg;
        try { host?.Log(msg); } catch { }
    }

    // ---------- 互斥锁 ----------
    private FileStream lockStream;
    private bool TryAcquireLock(string dir)
    {
        try
        {
            string f = Path.Combine(dir, ".stratagemmacro.lock");
            lockStream = new FileStream(f, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch { return false; }
    }
    private void ReleaseLock()
    {
        try { lockStream?.Close(); } catch { }
        lockStream = null;
    }
}

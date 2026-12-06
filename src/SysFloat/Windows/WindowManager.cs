using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using SysFloat.Configuration;

namespace SysFloat.Windows
{
    internal sealed class WindowManager : IDisposable
    {
        private readonly string journal;
        private readonly List<HiddenWindow> hidden;
        private readonly int self = Environment.ProcessId;
        private readonly int session;
        private readonly Native.WinEvent callback;
        private readonly Timer debounce;
        private readonly HotkeyWindow hotkeys;
        private IntPtr showHook, minimizeHook;
        private Rule[] rules = Array.Empty<Rule>();
        private HashSet<string> autoCollect = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<(Rule Rule, int Pid, long Started)> handled = new();
        private long suppressUntil;
        public event Action Changed;

        public WindowManager(string directory)
        {
            using var process = Process.GetCurrentProcess();
            session = process.SessionId;
            journal = Path.Combine(directory, "hidden-windows.json");
            hidden = File.Exists(journal) ? JsonSerializer.Deserialize<List<HiddenWindow>>(File.ReadAllText(journal))
                ?? new List<HiddenWindow>() : new List<HiddenWindow>();
            callback = OnWindowEvent;
            debounce = new Timer { Interval = 550 };
            debounce.Tick += (_, _) => { debounce.Stop(); ApplyRules(); };
            hotkeys = new HotkeyWindow(
                () => { var window = GetWindows().FirstOrDefault(w => w.Handle == Native.GetForegroundWindow()); if (window != null) Hide(window); },
                () => RestoreAll());
            RestoreAll();
        }

        public IReadOnlyList<WindowEntry> GetWindows()
        {
            var result = new List<WindowEntry>();
            Native.EnumWindows((handle, _) =>
            {
                if (!Native.IsWindowVisible(handle) || Native.GetWindow(handle, 4) != IntPtr.Zero || !Native.IsWindowEnabled(handle) ||
                    (Native.GetWindowLong(handle, -20) & 0x80) != 0)
                    return true;
                if (hidden.Any(entry => entry.Hwnd == handle.ToInt64() && OwnsWindow(entry))) return true;
                if (Native.DwmGetWindowAttribute(handle, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;
                uint thread = Native.GetWindowThreadProcessId(handle, out int pid);
                if (pid <= 0 || pid == self || thread == 0) return true;
                var title = new StringBuilder(512);
                Native.GetWindowText(handle, title, title.Capacity);
                if (title.Length == 0) return true;
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (process.SessionId != session || !IsManageableProcessWindow(process.ProcessName, handle))
                        return true;
                    using var processHandle = Native.OpenProcess(0x1000, false, pid);
                    var path = new StringBuilder(1024);
                    int size = path.Capacity;
                    if (!processHandle.IsInvalid && Native.QueryFullProcessImageName(processHandle, 0, path, ref size))
                    {
                        result.Add(new WindowEntry(handle, pid, thread, process.StartTime.ToUniversalTime().Ticks, title.ToString(), path.ToString()));
                    }
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
                    ex is System.ComponentModel.Win32Exception || ex is NotSupportedException) { }
                return true;
            }, IntPtr.Zero);
            return result;
        }

        private static bool IsManageableProcessWindow(string name, IntPtr handle)
        {
            if (string.Equals(name, "tray-manager", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "HideTrayManager", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "SysFloat", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.Equals(name, "explorer", StringComparison.OrdinalIgnoreCase)) return true;
            // Explorer also owns the desktop and the taskbar. Expose only its file windows.
            var windowClass = new StringBuilder(128);
            Native.GetClassName(handle, windowClass, windowClass.Capacity);
            return windowClass.ToString() is "CabinetWClass" or "ExploreWClass";
        }

        public IReadOnlyList<HiddenWindow> GetHidden() => hidden.Where(OwnsWindow).ToArray();
        public bool HotkeysEnabled => hotkeys.Enabled;
        public bool SetHotkeys(bool enabled) => hotkeys.SetEnabled(enabled);
        public bool RulesEnabled => rules.Length > 0 && showHook != IntPtr.Zero && minimizeHook != IntPtr.Zero;

        public bool SetAutoCollectApps(IEnumerable<string> files)
        {
            var previous = autoCollect;
            autoCollect = new HashSet<string>(files.Where(file => !string.IsNullOrWhiteSpace(file)), StringComparer.OrdinalIgnoreCase);
            if (UpdateHooks()) return true;
            autoCollect = previous;
            UpdateHooks();
            return false;
        }

        public bool Hide(WindowEntry window)
        {
            if (Native.GetWindowThreadProcessId(window.Handle, out int pid) != window.Thread || pid != window.Pid ||
                !Native.IsWindowVisible(window.Handle) || !Native.IsWindowEnabled(window.Handle) ||
                Native.GetWindow(window.Handle, 4) != IntPtr.Zero || hidden.Any(x => x.Hwnd == window.Handle.ToInt64() && OwnsWindow(x)))
                return false;

            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.StartTime.ToUniversalTime().Ticks != window.Started) return false;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
                ex is System.ComponentModel.Win32Exception) { return false; }

            var entry = new HiddenWindow
            {
                Hwnd = window.Handle.ToInt64(),
                Pid = window.Pid,
                Thread = window.Thread,
                Marker = "tray-manager." + Guid.NewGuid().ToString("N"),
                Label = window.Title,
                ShowCommand = Native.IsZoomed(window.Handle) ? 3 : 9
            };
            if (!Native.SetProp(window.Handle, entry.Marker, new IntPtr(1))) return false;
            hidden.Add(entry);
            if (!SaveJournal())
            {
                hidden.Remove(entry);
                Native.RemoveProp(window.Handle, entry.Marker);
                return false;
            }

            if (OwnsWindow(entry) && Native.ShowWindowAsync(window.Handle, 0))
            {
                Changed?.Invoke();
                return true;
            }
            Forget(entry);
            SaveJournal();
            return false;
        }

        public bool Restore(HiddenWindow entry, bool foreground)
        {
            var handle = new IntPtr(entry.Hwnd);
            if (!OwnsWindow(entry))
            {
                hidden.Remove(entry);
                SaveJournal();
                Changed?.Invoke();
                return true;
            }
            if (!Native.ShowWindowAsync(handle, entry.ShowCommand)) return false;

            // The target UI thread may be busy. Keep the receipt until visibility is confirmed.
            var until = Stopwatch.StartNew();
            while (!Native.IsWindowVisible(handle) && until.ElapsedMilliseconds < 100)
                System.Threading.Thread.Sleep(10);
            if (!OwnsWindow(entry) || Native.IsWindowVisible(handle))
            {
                if (foreground && OwnsWindow(entry)) Native.SetForegroundWindow(handle);
                Forget(entry);
                SaveJournal();
                Changed?.Invoke();
                return true;
            }
            return false;
        }

        public int RestoreAll()
        {
            if (hidden.Count > 0) suppressUntil = Environment.TickCount64 + 1500;
            foreach (var entry in hidden.ToArray()) Restore(entry, false);
            return hidden.Count;
        }

        private void Forget(HiddenWindow entry)
        {
            if (OwnsWindow(entry)) Native.RemoveProp(new IntPtr(entry.Hwnd), entry.Marker);
            hidden.Remove(entry);
        }

        private static bool OwnsWindow(HiddenWindow entry)
        {
            var handle = new IntPtr(entry.Hwnd);
            return entry.Marker?.StartsWith("tray-manager.", StringComparison.Ordinal) == true &&
                entry.Thread != 0 && Native.GetWindowThreadProcessId(handle, out int pid) == entry.Thread &&
                pid == entry.Pid && Native.GetProp(handle, entry.Marker) == new IntPtr(1);
        }

        private bool SaveJournal()
        {
            try
            {
                // Keep persistent recovery data free of window titles and executable paths.
                if (hidden.Count == 0) File.Delete(journal);
                else AtomicWrite(journal, JsonSerializer.Serialize(hidden));
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static void AtomicWrite(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text);
                File.Move(temp, path, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public bool SetRules(string text, bool enabled)
        {
            handled.Clear();
            rules = Array.Empty<Rule>();
            if (enabled)
            {
                var ini = IniFile.Parse(text);
                rules = ini.SectionNames.Where(section => !section.Equals("General", StringComparison.OrdinalIgnoreCase) &&
                    ini.GetBool(section, "Enabled", true)).Select(s => new Rule(ini, s)).Where(r => r.Exe.Length != 0).ToArray();
            }
            if (!UpdateHooks())
            {
                rules = Array.Empty<Rule>();
                UpdateHooks();
                return false;
            }
            if (!enabled) return true;
            if (!RulesEnabled) return false;
            ApplyRules();
            return true;
        }

        private bool UpdateHooks()
        {
            bool legacy = rules.Length > 0;
            bool minimize = SetHook(ref minimizeHook, 0x0016, legacy || autoCollect.Count > 0);
            bool show = SetHook(ref showHook, 0x8002, legacy);
            return minimize && show;
        }

        private bool SetHook(ref IntPtr hook, uint eventId, bool required)
        {
            if (required && hook == IntPtr.Zero)
                hook = Native.SetWinEventHook(eventId, eventId, IntPtr.Zero, callback, 0, 0, 2);
            if (!required && hook != IntPtr.Zero)
            {
                Native.UnhookWinEvent(hook);
                hook = IntPtr.Zero;
            }
            return !required || hook != IntPtr.Zero;
        }

        private void ApplyRules()
        {
            if (minimizeHook == IntPtr.Zero || Environment.TickCount64 < suppressUntil) return;
            var windows = GetWindows();
            foreach (var window in windows)
                if (autoCollect.Contains(window.File) && Native.IsIconic(window.Handle)) Hide(window);
            if (!RulesEnabled) return;
            var active = windows.Select(w => (w.Pid, w.Started))
                .Concat(GetHidden().SelectMany(h => handled.Where(x => x.Pid == h.Pid).Select(x => (x.Pid, x.Started))))
                .ToHashSet();
            handled.RemoveWhere(x => !active.Contains((x.Pid, x.Started)));
            foreach (var rule in rules)
            foreach (var group in windows.Where(rule.Matches).GroupBy(w => (w.Pid, w.Started)))
            {
                bool first = handled.Add((rule, group.Key.Pid, group.Key.Started));
                foreach (var window in group)
                {
                    if ((first && rule.OnLaunch) || (rule.OnMinimize && Native.IsIconic(window.Handle))) Hide(window);
                }
            }
        }

        private void OnWindowEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time)
        {
            if (objectId != 0 || childId != 0 || window == IntPtr.Zero || debounce.Enabled) return;
            if (Native.GetWindow(window, 4) != IntPtr.Zero || (Native.GetWindowLong(window, -20) & 0x80) != 0 ||
                Native.GetWindowTextLength(window) == 0) return;
            debounce.Start();
        }

        private void StopRules()
        {
            debounce.Stop();
            SetHook(ref showHook, 0x8002, false);
            SetHook(ref minimizeHook, 0x0016, false);
            handled.Clear();
        }

        public void Dispose()
        {
            StopRules();
            hotkeys.Dispose();
            debounce.Dispose();
            RestoreAll();
        }

        internal sealed record WindowEntry(IntPtr Handle, int Pid, uint Thread, long Started, string Title, string File)
        {
            public override string ToString() => Title.Replace("&", "&&");
        }

        internal sealed class HiddenWindow
        {
            public long Hwnd { get; set; }
            public int Pid { get; set; }
            public uint Thread { get; set; }
            public string Marker { get; set; }
            public int ShowCommand { get; set; }
            [System.Text.Json.Serialization.JsonIgnore]
            public string Label { get; set; }
        }

        private sealed class Rule
        {
            public string Exe { get; }
            private readonly string path;
            private readonly string title;
            public readonly bool OnLaunch, OnMinimize;

            public Rule(IniFile ini, string section)
            {
                path = ini.Get(section, "ProcessPath", "");
                Exe = ini.Get(section, "Exe", "");
                if (Exe.Length == 0) Exe = Path.GetFileName(ini.Get(section, "Path", ""));
                title = ini.Get(section, "TitleContains", "");
                OnLaunch = ini.GetBool(section, "HideOnLaunch", true);
                OnMinimize = ini.GetBool(section, "HideWhenMinimized", true);
            }

            public bool Matches(WindowEntry item) =>
                string.Equals(Exe, Path.GetFileName(item.File), StringComparison.OrdinalIgnoreCase) &&
                (path.Length == 0 || string.Equals(path, item.File, StringComparison.OrdinalIgnoreCase)) &&
                item.Title.Contains(title, StringComparison.OrdinalIgnoreCase);
        }

        private sealed class HotkeyWindow : NativeWindow, IDisposable
        {
            private readonly Action hide, restore;
            public bool Enabled { get; private set; }
            public HotkeyWindow(Action hide, Action restore) { this.hide = hide; this.restore = restore; }
            public bool SetEnabled(bool enable)
            {
                if (Enabled == enable) return true;
                if (enable)
                {
                    CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
                    if (!Native.RegisterHotKey(Handle, 1, 0x4003, (uint)Keys.F11) ||
                        !Native.RegisterHotKey(Handle, 2, 0x4003, (uint)Keys.F12))
                    {
                        Native.UnregisterHotKey(Handle, 1);
                        DestroyHandle();
                        return false;
                    }
                }
                else
                {
                    Native.UnregisterHotKey(Handle, 1);
                    Native.UnregisterHotKey(Handle, 2);
                    DestroyHandle();
                }
                Enabled = enable;
                return true;
            }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0312) { if (m.WParam.ToInt32() == 1) hide(); else restore(); }
                base.WndProc(ref m);
            }
            public void Dispose() => SetEnabled(false);
        }

        private static class Native
        {
            public delegate bool EnumProc(IntPtr h, IntPtr l);
            public delegate void WinEvent(IntPtr hook, uint e, IntPtr hwnd, int obj, int child, uint thread, uint time);
            [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc proc, IntPtr l);
            [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
            [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
            [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr h);
            [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
            [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
            [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr h, int command);
            [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint command);
            [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder text, int size);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLength(IntPtr h);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder text, int size);
            [DllImport("kernel32.dll")] public static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
            public static extern bool QueryFullProcessImageName(SafeProcessHandle handle, int flags, StringBuilder file, ref int count);
            [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] public static extern int GetWindowLong(IntPtr h, int index);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SetProp(IntPtr h, string name, IntPtr value);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetProp(IntPtr h, string name);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr RemoveProp(IntPtr h, string name);
            [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint key);
            [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
            [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEvent callback, uint pid, uint tid, uint flags);
            [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
            [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, uint attr, out int value, int size);
        }
    }
}

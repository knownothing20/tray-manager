using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using SysFloat.Configuration;
using SysFloat.UI;
using SysFloat.Windows;

namespace SysFloat.Tray
{
    internal sealed class ManagerPanels : IDisposable
    {
        private readonly WindowManager windows;
        private readonly string rulesPath, shortcutPath, optionsPath, monitorPath;
        private readonly Action<AppSettings> applyMonitor;
        private readonly List<TrayConnection> connections = new();
        private readonly List<Shortcut> shortcuts;
        private readonly ManagerOptions options;
        private Form windowPanel, trayPanel, settingsPanel;
        private Task<List<ShellTrayInventory.Entry>> inventoryTask;
        private bool disposed;

        public ManagerPanels(string directory, string monitorPath, Action<AppSettings> applyMonitor)
        {
            this.monitorPath = monitorPath;
            this.applyMonitor = applyMonitor;
            rulesPath = Path.Combine(directory, "window-rules.ini");
            shortcutPath = Path.Combine(directory, "tray-shortcuts.json");
            optionsPath = Path.Combine(directory, "manager.json");
            options = Read<ManagerOptions>(optionsPath) ?? new ManagerOptions();
            shortcuts = Read<List<Shortcut>>(shortcutPath) ?? new List<Shortcut>();
            windows = new WindowManager(directory);
            if (options.Hotkeys) windows.SetHotkeys(true);
            if (options.Rules && File.Exists(rulesPath)) windows.SetRules(File.ReadAllText(rulesPath), true);
        }

        private static T Read<T>(string path) where T : class
        {
            try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException) { return null; }
        }

        private static string L(string zh, string en) => UIStrings.Language == UILanguage.English ? en : zh;
        private static void Status(string message) => MessageBox.Show(message, "tray-manager", MessageBoxButtons.OK, MessageBoxIcon.Information);
        private static string MenuText(string label) => label.Replace("&", "&&");

        public void PopulateHidden(ToolStripItemCollection items)
        {
            ReplaceItems(items);
            foreach (var entry in windows.GetHidden())
                items.Add(MenuText(entry.Label ?? L("待恢复窗口", "Window awaiting recovery")), null, (_, _) =>
                {
                    if (!windows.Restore(entry, true)) Status(L("窗口仍在等待响应。", "The window is still waiting to respond."));
                });
            if (items.Count == 0) items.Add(new ToolStripMenuItem(L("没有隐藏的窗口", "No hidden windows")) { Enabled = false });
        }

        public void PopulateTray(ToolStripItemCollection items)
        {
            ReplaceItems(items);
            foreach (var connection in connections.Where(c => c.Connected && c.Hidden))
            {
                var row = new ToolStripMenuItem(MenuText(connection.Endpoint));
                row.DropDownItems.Add(L("打开程序", "Open app"), null, async (_, _) => await Run(connection, 3));
                row.DropDownItems.Add(L("原程序菜单", "Original menu"), null, async (_, _) => await Run(connection, 4));
                row.DropDownItems.Add(L("恢复原图标", "Restore icon"), null, async (_, _) => await Run(connection, 2));
                items.Add(row);
            }
            foreach (var shortcut in shortcuts)
                items.Add(MenuText(shortcut.Label) + L("（快捷入口）", " (shortcut)"), null, (_, _) => Launch(shortcut));
            if (items.Count > 0) items.Add(new ToolStripSeparator());
            items.Add(L("管理托盘…", "Manage tray…"), null, (_, _) => ShowTray());
        }

        private static void ReplaceItems(ToolStripItemCollection items)
        {
            foreach (ToolStripItem item in items.Cast<ToolStripItem>().ToArray()) item.Dispose();
        }

        public int RestoreAll()
        {
            foreach (var connection in connections) connection.Dispose();
            connections.Clear();
            return windows.RestoreAll();
        }

        public void RestoreFromMenu()
        {
            int count = RestoreAll();
            if (count != 0) Status(L("有窗口仍在等待响应。再次启动可重试恢复。", "Some windows are still responding. Relaunch to retry recovery."));
        }

        private static Form Panel(string title, int height)
        {
            return new Form
            {
                Text = title + " · tray-manager", StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(680, height), MinimumSize = new Size(625, 340), ShowIcon = false,
                AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96, 96)
            };
        }

        private static TableLayoutPanel Layout(Form form)
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 3 };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            form.Controls.Add(layout);
            return layout;
        }

        private static Label Hint(string text) => new Label
        {
            Text = text, AutoSize = true, Dock = DockStyle.Top, Margin = new Padding(3, 0, 3, 12),
            MaximumSize = new Size(620, 0)
        };

        private static FlowLayoutPanel Actions() => new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 8, 0, 0)
        };

        private static Button AddButton(FlowLayoutPanel bar, string text, EventHandler click)
        {
            var button = new Button { AutoSize = true, Text = text, Padding = new Padding(5, 2, 5, 2) };
            button.Click += click;
            bar.Controls.Add(button);
            return button;
        }

        private static void Focus(Form form)
        {
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Activate();
        }

        public void ShowWindows()
        {
            if (windowPanel != null) { Focus(windowPanel); return; }
            var form = windowPanel = Panel(L("窗口管理", "Window manager"), 410);
            form.FormClosed += (_, _) => windowPanel = null;
            var layout = Layout(form);
            var tree = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false };
            var bar = Actions();
            void Refresh()
            {
                tree.Items.Clear();
                foreach (var entry in windows.GetHidden())
                    tree.Items.Add(new Item(L("[隐藏] ", "[Hidden] ") + (entry.Label ?? ""), entry));
                foreach (var window in windows.GetWindows())
                    tree.Items.Add(new Item(window.Title + "  ·  " + Path.GetFileName(window.File), window));
            }
            layout.Controls.Add(Hint(L("选择窗口后隐藏或恢复。之后可从主托盘菜单找到隐藏的窗口。",
                "Select a window to hide or restore it. Hidden windows are listed in the main tray menu.")), 0, 0);
            layout.Controls.Add(tree, 0, 1);
            layout.Controls.Add(bar, 0, 2);
            AddButton(bar, L("刷新", "Refresh"), (_, _) => Refresh());
            AddButton(bar, L("隐藏 / 恢复", "Hide / restore"), (_, _) =>
            {
                bool result = (tree.SelectedItem as Item)?.Value switch
                {
                    WindowManager.HiddenWindow hidden => windows.Restore(hidden, true),
                    WindowManager.WindowEntry visible => windows.Hide(visible),
                    _ => true
                };
                if (!result) Status(L("未能完成。窗口可能已关闭或权限不足。", "The window may have closed or access was denied."));
                Refresh();
            });
            AddButton(bar, L("加入规则…", "Add rule…"), (_, _) =>
            {
                if ((tree.SelectedItem as Item)?.Value is WindowManager.WindowEntry entry) ShowSettings(entry.File);
            });
            Refresh();
            form.Show();
        }

        public void ShowTray()
        {
            if (trayPanel != null) { Focus(trayPanel); return; }
            var form = trayPanel = Panel(L("托盘管理", "Tray manager"), 435);
            form.FormClosed += (_, _) => trayPanel = null;
            var layout = Layout(form);
            var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false };
            list.Columns.Add(L("图标或入口", "Icon or shortcut"), 330);
            list.Columns.Add(L("类型 / 状态", "Type / status"), 260);
            var images = new ImageList { ImageSize = new Size(16, 16), ColorDepth = ColorDepth.Depth32Bit };
            images.Images.Add(SystemIcons.Application);
            images.Images.Add(SystemIcons.Information);
            list.SmallImageList = images;
            form.Disposed += (_, _) => images.Dispose();
            var hintText = L("打开 Windows 折叠区后刷新可读取其中的图标。只有已接入的图标可以完全收纳。",
                "Open Windows overflow and refresh to read its icons. Only connected icons can be fully collected.");
            var caption = Hint(hintText);
            var bar = Actions();
            layout.Controls.Add(caption, 0, 0);
            layout.Controls.Add(list, 0, 1);
            layout.Controls.Add(bar, 0, 2);
            List<ShellTrayInventory.Entry> shell = new();
            void Row(string title, string state, object value, int image)
            {
                var item = new ListViewItem(title, image) { Tag = value };
                item.SubItems.Add(state);
                list.Items.Add(item);
            }
            void Render()
            {
                if (form.IsDisposed) return;
                list.Items.Clear();
                connections.RemoveAll(connection => !connection.Connected);
                foreach (var connection in connections)
                    Row(connection.Endpoint, connection.Hidden ? L("适配 · 已收纳", "Adapter · collected") : L("适配 · 原图标可显示", "Adapter · icon managed by app"), connection, 0);
                foreach (var shortcut in shortcuts)
                    Row(shortcut.Label, L("快捷入口", "Shortcut"), shortcut, 0);
                foreach (var entry in shell)
                    Row(entry.Label, entry.Location == ShellTrayInventory.Area.Overflow
                        ? L("Windows 折叠区", "Windows overflow") : L("Windows 通知区", "Windows notification area"), entry, 1);
            }
            object Selected() => list.SelectedItems.Count == 0 ? null : list.SelectedItems[0].Tag;
            bool reading = false;
            async Task Refresh(bool waitForOverflow = false)
            {
                if (reading) return;
                reading = true;
                if (waitForOverflow)
                {
                    caption.Text = L("请在 3 秒内打开任务栏折叠区。", "Open the taskbar overflow within three seconds.");
                    await Task.Delay(3000);
                    if (form.IsDisposed) { reading = false; return; }
                }
                try
                {
                    if (inventoryTask == null || inventoryTask.IsCompleted) inventoryTask = Task.Run(ShellTrayInventory.Read);
                    if (await Task.WhenAny(inventoryTask, Task.Delay(2200)) == inventoryTask)
                    {
                        shell = await inventoryTask;
                        if (!form.IsDisposed) caption.Text = hintText;
                    }
                    else if (!form.IsDisposed) caption.Text = L("Windows 托盘读取超时，已保留上次结果。", "Windows tray read timed out. Showing the previous result.");
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is COMException)
                {
                    if (!form.IsDisposed) caption.Text = L("当前无法读取 Windows 托盘。", "Windows tray is unavailable.");
                }
                finally { reading = false; }
                Render();
            }
            AddButton(bar, L("刷新", "Refresh"), async (_, _) => await Refresh());
            AddButton(bar, L("读折叠区（延时）", "Read overflow (delay)"), async (_, _) => await Refresh(true));
            AddButton(bar, L("接入…", "Connect…"), async (sender, _) =>
            {
                var button = (Button)sender;
                using var prompt = Panel(L("接入托盘图标", "Connect tray icon"), 170);
                prompt.ClientSize = new Size(425, 150);
                prompt.MinimumSize = new Size(370, 180);
                using var input = new TextBox { Dock = DockStyle.Fill };
                var stack = Layout(prompt);
                stack.Controls.Add(Hint(L("输入应用提供的适配标识。每个图标使用独立标识。",
                    "Enter the adapter name provided by the app. Each icon uses its own name.")), 0, 0);
                stack.Controls.Add(input, 0, 1);
                var buttons = Actions();
                stack.Controls.Add(buttons, 0, 2);
                prompt.AcceptButton = AddButton(buttons, L("接入", "Connect"), (_, _) => prompt.DialogResult = DialogResult.OK);
                if (prompt.ShowDialog(form) != DialogResult.OK) return;
                string endpoint = input.Text.Trim();
                if (connections.Any(c => c.Connected && c.Endpoint.Equals(endpoint, StringComparison.OrdinalIgnoreCase))) return;
                button.Enabled = false;
                try
                {
                    var connection = await TrayConnection.Connect(endpoint);
                    if (disposed || form.IsDisposed) connection.Dispose();
                    else connections.Add(connection);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is TimeoutException || ex is UnauthorizedAccessException)
                {
                    if (!form.IsDisposed) Status(L("未连接。请确认应用正在运行且适配标识正确。",
                        "Connection failed. Check the adapter name and whether the app is running."));
                }
                if (!form.IsDisposed) button.Enabled = true;
                Render();
            });
            AddButton(bar, L("收纳 / 恢复", "Collect / restore"), async (_, _) =>
            {
                if (Selected() is TrayConnection connection) await Run(connection, connection.Hidden ? (byte)2 : (byte)1);
                else Status(L("此操作需要应用提供适配。Windows 图标可在任务栏设置中折叠。", "This requires an app adapter. Use Windows taskbar settings for overflow."));
                Render();
            });
            AddButton(bar, L("快捷入口…", "Shortcut…"), (_, _) =>
            {
                if (Selected() is Shortcut shortcut)
                {
                    if (MessageBox.Show(L("移除这个快捷入口？", "Remove this shortcut?"), "tray-manager",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                    shortcuts.Remove(shortcut);
                }
                else
                {
                    using var picker = new OpenFileDialog { Filter = L("可执行程序|*.exe", "Applications|*.exe") };
                    if (picker.ShowDialog(form) != DialogResult.OK) return;
                    string label = (Selected() as ShellTrayInventory.Entry)?.Label ?? Path.GetFileNameWithoutExtension(picker.FileName);
                    shortcuts.Add(new Shortcut { Label = label, File = picker.FileName });
                }
                Save(shortcutPath, shortcuts);
                Render();
            });
            AddButton(bar, L("Windows 任务栏设置", "Windows taskbar settings"), (_, _) =>
                Launch(new Shortcut { File = "ms-settings:taskbar" }));
            list.DoubleClick += async (_, _) =>
            {
                if (Selected() is TrayConnection connection) await Run(connection, 3);
                else if (Selected() is Shortcut shortcut) Launch(shortcut);
            };
            var menu = new ContextMenuStrip();
            menu.Opening += (_, e) => e.Cancel = Selected() is not TrayConnection;
            menu.Items.Add(L("原程序菜单", "Original menu"), null, async (_, _) =>
            {
                if (Selected() is TrayConnection connection) await Run(connection, 4);
            });
            list.ContextMenuStrip = menu;
            form.Disposed += (_, _) => menu.Dispose();
            form.Show();
            Render();
            _ = Refresh();
        }

        private static async Task Run(TrayConnection connection, byte command)
        {
            if (!await connection.Send(command))
                Status(L("操作未确认。应用可能断开或没有提供此操作。", "The action was not confirmed. The app may have disconnected or does not support it."));
        }

        private static void Launch(Shortcut shortcut)
        {
            try { Process.Start(new ProcessStartInfo(shortcut.File) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            { Status(L("无法打开该入口。", "The shortcut could not be opened.")); }
        }

        public void ShowSettings(string addExe = null)
        {
            if (settingsPanel != null) { Focus(settingsPanel); return; }
            var form = settingsPanel = Panel(L("设置与迁移", "Settings and migration"), 476);
            form.FormClosed += (_, _) => settingsPanel = null;
            var layout = Layout(form);
            var header = Hint(L("保存规则后可开启自动隐藏。导入前会显示预览；已有配置不会被覆盖。",
                "Save rules before enabling auto-hide. Imports show a preview and preserve existing settings."));
            var rules = new TextBox { Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Both,
                WordWrap = false, Text = File.Exists(rulesPath) ? File.ReadAllText(rulesPath) : Migration.DefaultRules };
            if (!string.IsNullOrEmpty(addExe))
            {
                string section = "App-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                rules.AppendText("\r\n[" + section + "]\r\nExe=" + Path.GetFileName(addExe) +
                    "\r\nProcessPath=" + addExe + "\r\nHideOnLaunch=0\r\nHideWhenMinimized=1\r\n");
            }
            var actions = Actions();
            layout.Controls.Add(header, 0, 0);
            layout.Controls.Add(rules, 0, 1);
            layout.Controls.Add(actions, 0, 2);
            var enabled = new CheckBox { Text = L("启用规则", "Enable rules"), AutoSize = true, Checked = windows.RulesEnabled };
            var keys = new CheckBox { Text = L("启用 Ctrl+Alt+F11/F12", "Enable Ctrl+Alt+F11/F12"), AutoSize = true,
                Checked = windows.HotkeysEnabled };
            actions.Controls.Add(enabled);
            actions.Controls.Add(keys);
            AddButton(actions, L("应用", "Apply"), (_, _) =>
            {
                try
                {
                    WindowManager.AtomicWrite(rulesPath, rules.Text);
                    bool keyResult = windows.SetHotkeys(keys.Checked);
                    bool ruleResult = windows.SetRules(rules.Text, enabled.Checked);
                    options.Hotkeys = windows.HotkeysEnabled;
                    options.Rules = windows.RulesEnabled;
                    Save(optionsPath, options);
                    keys.Checked = options.Hotkeys;
                    enabled.Checked = options.Rules;
                    if (!keyResult || !ruleResult)
                        Status(L("部分设置未启用。请检查热键冲突或有效的规则条目。", "Some settings could not be enabled. Check for hotkey conflicts and valid rules."));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
                { Status(L("设置保存失败。", "Settings could not be saved.")); }
            });
            AddButton(actions, L("导入监控设置…", "Import monitor settings…"), (_, _) => Import(form, true, rules));
            AddButton(actions, L("导入窗口规则…", "Import rules…"), (_, _) => Import(form, false, rules));
            form.Show();
        }

        private void Import(Form owner, bool monitor, TextBox rules)
        {
            string target = monitor ? monitorPath : rulesPath;
            using var picker = new OpenFileDialog { Filter = monitor ? "SysFloat settings (*.json)|*.json" : "HideTrayManager rules (*.ini)|*.ini" };
            if (monitor)
                picker.InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysFloat");
            if (picker.ShowDialog(owner) != DialogResult.OK) return;
            try
            {
                if (new FileInfo(picker.FileName).Length > 1024 * 1024) throw new ArgumentException();
                string source = File.ReadAllText(picker.FileName);
                AppSettings settings = monitor ? Migration.ParseMonitor(source) : null;
                string summary = monitor
                    ? L("布局 ", "Layout ") + settings.Layout + " · " + settings.ScalePercent + "% · " + settings.SamplingIntervalSeconds + " s"
                    : string.Join(", ", Migration.ReadRules(source).Take(12));
                if (File.Exists(target))
                {
                    Status(summary + "\n\n" + L("目标已存在，未导入。", "Destination already exists. Import skipped."));
                    return;
                }
                if (MessageBox.Show(owner, summary + "\n\n" + L("导入到 tray-manager？", "Import into tray-manager?"),
                        "tray-manager", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                if (!Migration.WriteNew(target, source))
                {
                    Status(L("目标已存在，未导入。", "Destination already exists. Import skipped."));
                    return;
                }
                if (monitor) applyMonitor(settings);
                else rules.Text = source;
                Status(L("导入完成。", "Import completed."));
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is JsonException || ex is UnauthorizedAccessException)
            { Status(L("无法读取或导入这个文件。", "This file could not be read or imported.")); }
        }

        private static void Save<T>(string path, T value)
        {
            try { WindowManager.AtomicWrite(path, JsonSerializer.Serialize(value)); }
            catch (IOException) { Status(L("设置未能写入。", "Settings could not be written.")); }
            catch (UnauthorizedAccessException) { Status(L("设置未能写入。", "Settings could not be written.")); }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            windowPanel?.Dispose();
            trayPanel?.Dispose();
            settingsPanel?.Dispose();
            foreach (var connection in connections) connection.Dispose();
            connections.Clear();
            windows.Dispose();
        }

        private sealed record Item(string Label, object Value)
        {
            public override string ToString() => Label;
        }
        private sealed class Shortcut
        {
            public string Label { get; set; }
            public string File { get; set; }
        }
        private sealed class ManagerOptions
        {
            public bool Hotkeys { get; set; }
            public bool Rules { get; set; }
        }
    }
}

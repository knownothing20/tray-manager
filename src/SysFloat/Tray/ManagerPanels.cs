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

        internal WindowManager.WindowEntry SingleWindow(string path)
        {
            var matches = windows.GetWindows().Where(w => string.Equals(w.File, path, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1 || windows.GetHidden().Any(w => w.Pid == matches[0].Pid)) return null;
            return matches[0];
        }
        private readonly string rulesPath, shortcutPath, optionsPath, monitorPath;
        private readonly Action<AppSettings> applyMonitor;
        private readonly List<TrayConnection> connections = new();
        private readonly List<Shortcut> shortcuts;
        private readonly ManagerOptions options;
        private Form managementPanel, settingsPanel;
        private TabControl managementTabs;
        private TabPage windowPage, trayPage;
        private Action refreshWindows;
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
            options.AutoCollectApps ??= new List<string>();
            windows.SetAutoCollectApps(options.AutoCollectApps);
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
            var hidden = windows.GetHidden();
            foreach (var entry in hidden.OrderBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase))
                items.Add(MenuText(entry.Label ?? L("待恢复窗口", "Window awaiting recovery")), null, (_, _) =>
                {
                    if (!windows.Restore(entry, true)) Status(L("窗口仍在等待响应。", "The window is still waiting to respond."));
                });
            if (items.Count == 0) items.Add(new ToolStripMenuItem(L("没有隐藏的窗口", "No hidden windows")) { Enabled = false });
            if (hidden.Count > 1)
            {
                items.Add(new ToolStripSeparator());
                items.Add(L("恢复全部窗口", "Restore all windows"), null, (_, _) => RestoreFromMenu());
            }
        }

        private static void ReplaceItems(ToolStripItemCollection items)
        {
            foreach (ToolStripItem item in items.Cast<ToolStripItem>().ToArray()) item.Dispose();
        }

        public void RestoreFromMenu()
        {
            int count = windows.RestoreAll();
            if (count != 0) Status(L("有窗口仍在等待响应。再次启动可重试恢复。", "Some windows are still responding. Relaunch to retry recovery."));
        }

        private static Form Panel(string title, int height) =>
            new ManagementDialog(title, new Size(900, height), new Size(625, 440));

        private static TableLayoutPanel Layout(Control form, bool withDetails = false)
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Padding = new Padding(24, 18, 24, 18),
                ColumnCount = 1, RowCount = withDetails ? 4 : 3
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            if (withDetails) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            form.Controls.Add(layout);
            return layout;
        }

        private static Label Hint(string text)
        {
            var label = new Label
            {
                Text = text, AutoSize = true, Dock = DockStyle.Top, Margin = new Padding(3, 0, 3, 12),
                MaximumSize = new Size(800, 0)
            };
            SettingsSurface.Bind(label, () => label.ForeColor = SettingsSurface.Muted);
            return label;
        }

        private static FlowLayoutPanel Actions() => new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
            WrapContents = true, Margin = new Padding(0, 8, 0, 0)
        };

        private static Button AddButton(FlowLayoutPanel bar, string text, EventHandler click, bool primary = false)
        {
            var button = new Button { AutoSize = true, Text = text, Padding = new Padding(5, 2, 5, 2) };
            SettingsSurface.StyleButton(button, primary);
            button.Margin = new Padding(0, 3, 8, 3);
            button.Click += click;
            bar.Controls.Add(button);
            return button;
        }

        private static void Focus(Form form)
        {
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Activate();
        }

        private static TextBox SearchBox(string label) =>
            SettingsSurface.StyleInput(new TextBox
            {
                Dock = DockStyle.Fill, PlaceholderText = label, AccessibleName = label, Margin = new Padding(0, 0, 0, 10),
                BorderStyle = BorderStyle.FixedSingle
            });

        private static TableLayoutPanel PanelHeader(Label caption, TextBox search)
        {
            var header = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, RowCount = 2, Margin = Padding.Empty
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            header.Controls.Add(caption, 0, 0);
            header.Controls.Add(search, 0, 1);
            header.ClientSizeChanged += (_, _) =>
                caption.MaximumSize = new Size(Math.Max(120, header.ClientSize.Width - caption.Margin.Horizontal), 0);
            return header;
        }

        private static TextBox DetailBox()
        {
            var detail = new TextBox
            {
                ReadOnly = true, Multiline = true, WordWrap = true, ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.FixedSingle,
                AccessibleName = L("所选项目的完整名称", "Full name of the selected item"),
                Dock = DockStyle.Top, Margin = new Padding(0, 10, 0, 0)
            };
            detail.Height = 3 * detail.Font.Height + 8;
            detail.FontChanged += (_, _) => detail.Height = 3 * detail.Font.Height + 8;
            return SettingsSurface.StyleInput(detail);
        }

        private static void ShowDetail(ManagementGrid list, TextBox detail)
        {
            detail.Text = list.Selection?.Cells[0].ToolTipText ?? L("选择一行查看完整名称。", "Select a row to see its full name.");
            detail.SelectionStart = 0;
            detail.SelectionLength = 0;
        }

        private static object Selected(ManagementGrid list) => list.Selection?.Tag;

        private static bool Matches(string query, string text) =>
            string.IsNullOrEmpty(query) || (text?.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) ?? -1) >= 0;

        public void ShowWindows() => ShowManagement(false);
        public void ShowTray() => ShowManagement(true);

        private void ShowManagement(bool tray)
        {
            if (managementPanel != null)
            {
                if (!tray && managementTabs.SelectedTab == windowPage) refreshWindows?.Invoke();
                managementTabs.SelectedTab = tray ? trayPage : windowPage;
                Focus(managementPanel);
                return;
            }

            var form = managementPanel = Panel(L("管理中心", "Management center"), 675);
            var tabs = managementTabs = new TabControl { Dock = DockStyle.Fill, DrawMode = TabDrawMode.OwnerDrawFixed, Padding = new Point(16, 6) };
            windowPage = new TabPage(L("窗口", "Windows"));
            trayPage = new TabPage(L("托盘图标", "Tray icons"));
            foreach (var page in new[] { windowPage, trayPage })
                SettingsSurface.Bind(page, () => page.BackColor = SettingsSurface.Window);
            SettingsSurface.Bind(tabs, () => tabs.Invalidate());
            tabs.DrawItem += (_, e) =>
            {
                bool selected = e.Index == tabs.SelectedIndex;
                using var fill = new SolidBrush(selected ? SettingsSurface.Selection : SettingsSurface.Window);
                e.Graphics.FillRectangle(fill, e.Bounds);
                TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, tabs.Font, e.Bounds,
                    selected ? SettingsSurface.SelectedText : SettingsSurface.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                if (selected && tabs.Focused) ControlPaint.DrawFocusRectangle(e.Graphics, e.Bounds);
            };
            tabs.TabPages.AddRange(new[] { windowPage, trayPage });
            form.Controls.Add(tabs);
            tabs.SelectedTab = tray ? trayPage : windowPage;
            tabs.SelectedIndexChanged += (_, _) => LoadPage();
            form.FormClosed += (_, _) =>
            {
                managementPanel = null;
                managementTabs = null;
                windowPage = trayPage = null;
                refreshWindows = null;
            };

            void LoadPage()
            {
                if (tabs.SelectedTab == trayPage && trayPage.Controls.Count == 0) BuildTrayPage(form, trayPage);
                if (tabs.SelectedTab == windowPage)
                {
                    if (windowPage.Controls.Count == 0) BuildWindowPage(windowPage);
                    else refreshWindows?.Invoke();
                }
            }
            LoadPage();
            form.Show();
        }

        private void BuildWindowPage(TabPage page)
        {
            var layout = Layout(page, true);
            var detail = DetailBox();
            var list = new ManagementGrid(L("窗口", "Window"), L("程序", "Application"));
            var hiddenGroup = L("已收纳到托盘", "Collected to tray");
            var normalGroup = L("可操作的窗口", "Available windows");
            var search = SearchBox(L("搜索窗口或程序", "Search windows or apps"));
            var caption = Hint("");
            var bar = Actions();
            var visible = Array.Empty<WindowManager.WindowEntry>();
            var hidden = Array.Empty<WindowManager.HiddenWindow>();
            string failure = null;

            layout.Controls.Add(PanelHeader(caption, search), 0, 0);
            layout.Controls.Add(list, 0, 1);
            layout.Controls.Add(detail, 0, 2);
            layout.Controls.Add(bar, 0, 3);

            void Refresh()
            {
                visible = windows.GetWindows().OrderBy(entry => Path.GetFileName(entry.File), StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(entry => entry.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
                hidden = windows.GetHidden().OrderBy(entry => entry.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
                Render();
            }
            void Render()
            {
                string query = search.Text.Trim();
                object selection = Selected(list);
                list.SuspendLayout();
                try
                {
                    list.ClearEntries();
                    foreach (var entry in hidden.Where(entry => Matches(query, entry.Label)))
                        list.AddEntry(hiddenGroup, entry.Label ?? L("待恢复窗口", "Window awaiting recovery"), L("已收纳", "Collected"), entry);
                    foreach (var entry in visible.Where(entry => Matches(query, entry.Title) || Matches(query, Path.GetFileName(entry.File))))
                        list.AddEntry(normalGroup, entry.Title, Path.GetFileNameWithoutExtension(entry.File), entry);
                    foreach (var file in options.AutoCollectApps.Where(file => !visible.Any(entry =>
                                 string.Equals(entry.File, file, StringComparison.OrdinalIgnoreCase))))
                        if (Matches(query, Path.GetFileName(file)))
                            list.AddEntry(L("已开启自动收纳", "Auto-collect enabled"), Path.GetFileName(file), L("最小化时收纳", "Collect on minimize"), file);
                    list.SelectEntry(selection);
                }
                finally { list.ResumeLayout(); }
                caption.Text = failure ?? (list.EntryCount > 0
                    ? L("选中窗口后可立即收进托盘，或设置以后点最小化时自动收纳。用托盘菜单的「恢复窗口」找回。",
                        "Collect a window now or set its app to collect on minimize. Use Restore window from the tray menu to bring it back.")
                    : query.Length == 0
                        ? L("没有找到可操作的窗口。打开一个普通应用窗口后刷新试试。",
                            "No manageable windows found. Open a desktop app and refresh.")
                        : L("没有匹配此搜索的窗口。", "No windows match your search."));
            }

            var action = AddButton(bar, L("收进托盘", "Collect to tray"), (_, _) =>
            {
                bool result = Selected(list) switch
                {
                    WindowManager.HiddenWindow entry => windows.Restore(entry, true),
                    WindowManager.WindowEntry entry => windows.Hide(entry),
                    _ => true
                };
                failure = result ? null : L("窗口可能已关闭或权限不足，未能完成操作。",
                    "The window may have closed or access was denied.");
                Refresh();
            }, true);
            string SelectedFile() => Selected(list) is WindowManager.WindowEntry entry ? entry.File : Selected(list) as string;
            bool AutoCollect(string file) => options.AutoCollectApps.Contains(file, StringComparer.OrdinalIgnoreCase);
            var rule = AddButton(bar, L("最小化时收纳", "Collect on minimize"), (_, _) =>
            {
                string file = SelectedFile();
                if (file == null) return;
                var previous = options.AutoCollectApps;
                var next = previous.Where(item => !string.Equals(item, file, StringComparison.OrdinalIgnoreCase)).ToList();
                bool enable = !AutoCollect(file);
                if (enable) next.Add(file);
                if (!windows.SetAutoCollectApps(next))
                    failure = L("无法启用最小化收纳。", "Could not enable collection on minimize.");
                else
                {
                    options.AutoCollectApps = next;
                    try
                    {
                        WindowManager.AtomicWrite(optionsPath, JsonSerializer.Serialize(options));
                        failure = enable ? L("已开启。下次点该程序窗口的最小化按钮，即可收进托盘。",
                            "Enabled. Minimize a window of this app to collect it to the tray.") : null;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        windows.SetAutoCollectApps(previous);
                        options.AutoCollectApps = previous;
                        failure = L("设置未能保存。", "Could not save this setting.");
                    }
                }
                Render();
            });
            AddButton(bar, L("刷新", "Refresh"), (_, _) => { failure = null; Refresh(); });
            void ClearSelectionState()
            {
                bool restore = Selected(list) is WindowManager.HiddenWindow;
                action.Text = restore ? L("恢复窗口", "Restore window") : L("收进托盘", "Collect to tray");
                action.Enabled = restore || Selected(list) is WindowManager.WindowEntry;
                string file = SelectedFile();
                rule.Text = file != null && AutoCollect(file) ? L("关闭最小化收纳", "Stop collecting on minimize") : L("最小化时收纳", "Collect on minimize");
                rule.Enabled = file != null;
                ShowDetail(list, detail);
            }
            list.SelectionChanged += (_, _) => ClearSelectionState();
            list.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && list.Rows[e.RowIndex].Tag is WindowManager.HiddenWindow) action.PerformClick(); };
            search.TextChanged += (_, _) => { failure = null; Render(); ClearSelectionState(); };
            ClearSelectionState();
            refreshWindows = Refresh;
            windows.Changed += Refresh;
            page.Disposed += (_, _) => windows.Changed -= Refresh;
            Refresh();
        }

        private void BuildTrayPage(Form form, TabPage page)
        {
            var layout = Layout(page, true);
            var detail = DetailBox();
            var list = new ManagementGrid(L("图标或入口", "Icon or shortcut"), L("状态", "Status"));
            var adapters = L("可收纳的图标", "Collectible icons");
            var visible = L("Windows 通知区", "Windows notification area");
            var folded = L("Windows 折叠区", "Windows overflow");
            var links = L("快捷入口", "Shortcuts");
            var search = SearchBox(L("搜索图标或入口", "Search icons or shortcuts"));
            var caption = Hint("");
            var bar = Actions();
            layout.Controls.Add(PanelHeader(caption, search), 0, 0);
            layout.Controls.Add(list, 0, 1);
            layout.Controls.Add(detail, 0, 2);
            layout.Controls.Add(bar, 0, 3);

            List<ShellTrayInventory.Entry> shell = new();
            bool reading = false;
            bool changing = false;
            bool rendering = false;
            Button action = null, makeShortcut = null, refresh = null, overflow = null, collect = null, restoreAll = null, openApp = null;
            string notice = null;

            void Render()
            {
                if (form.IsDisposed) return;
                object selection = Selected(list);
                string query = search.Text.Trim();
                rendering = true;
                list.SuspendLayout();
                try
                {
                    list.ClearEntries();
                    connections.RemoveAll(connection => !connection.Connected);
                    foreach (var connection in connections.OrderBy(c => c.Endpoint, StringComparer.CurrentCultureIgnoreCase))
                        if (Matches(query, connection.Endpoint))
                            list.AddEntry(adapters, connection.Endpoint,
                                connection.Hidden ? L("已收纳", "Collected") : L("图标显示中", "Icon visible"), connection);
                    foreach (var entry in shell.OrderBy(e => e.Location).ThenBy(e => e.Label, StringComparer.CurrentCultureIgnoreCase))
                        if (Matches(query, entry.Label))
                            list.AddEntry(entry.Location == ShellTrayInventory.Area.Overflow ? folded : visible, entry.Label,
                                entry.Location == ShellTrayInventory.Area.Overflow
                                    ? L("已折叠", "In overflow") : L("显示中", "Visible"), entry);
                    foreach (var shortcut in shortcuts.OrderBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase))
                        if (Matches(query, shortcut.Label))
                            list.AddEntry(links, shortcut.Label, L("快捷入口", "Shortcut"), shortcut);
                    list.SelectEntry(selection);
                }
                finally { list.ResumeLayout(); rendering = false; }
            }

            async Task Refresh(bool waitForOverflow = false)
            {
                if (reading) return;
                reading = true;
                notice = waitForOverflow
                    ? L("请在 3 秒内打开任务栏的折叠区。", "Open the taskbar overflow within three seconds.")
                    : L("正在读取 Windows 托盘…", "Reading Windows tray…");
                UpdateActions();
                try
                {
                    if (waitForOverflow) await Task.Delay(3000);
                    if (form.IsDisposed) return;
                    if (inventoryTask == null || inventoryTask.IsCompleted) inventoryTask = Task.Run(ShellTrayInventory.Read);
                    if (await Task.WhenAny(inventoryTask, Task.Delay(2200)) == inventoryTask)
                    {
                        shell = await inventoryTask;
                        notice = waitForOverflow && !shell.Any(entry => entry.Location == ShellTrayInventory.Area.Overflow)
                            ? L("未读到折叠区图标。请确认箭头菜单已展开再重试。",
                                "No overflow icons were read. Open the arrow menu and try again.")
                            : null;
                    }
                    else notice = L("Windows 托盘读取超时，保留上次结果。",
                        "Reading Windows tray timed out. The previous list is still shown.");
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is COMException)
                {
                    notice = L("Windows 托盘暂时无法读取，请刷新重试。", "The Windows tray is unavailable. Refresh to try again.");
                }
                finally { reading = false; }
                if (!form.IsDisposed) { Render(); UpdateActions(); }
            }

            void OpenWindowsSettings(ShellTrayInventory.Entry entry)
            {
                notice = entry?.Location == ShellTrayInventory.Area.Overflow
                    ? L("在设置的「其他系统托盘图标」中打开对应开关，即可显示到任务栏。",
                        "Turn on the matching item under Other system tray icons to show it on the taskbar.")
                    : L("在设置的「其他系统托盘图标」中关闭对应开关，即可收进折叠区。",
                        "Turn off the matching item under Other system tray icons to move it to overflow.");
                UpdateActions();
                Launch(new Shortcut { File = "ms-settings:taskbar" });
            }

            async Task CollectionAction()
            {
                if (changing || Selected(list) is not TrayConnection connection) return;
                changing = true;
                bool restore = connection.Hidden;
                UpdateActions();
                try
                {
                    notice = await connection.Send(restore ? (byte)2 : (byte)1)
                        ? (restore
                            ? L("图标已恢复到 Windows 托盘。", "The icon was restored to the Windows tray.")
                            : L("图标已收纳。可在此打开程序或恢复原图标。", "Icon collected. Open the app or restore its icon here."))
                        : L("应用未确认操作。请检查它是否仍在运行。", "The app did not confirm the action. Check that it is running.");
                }
                finally
                {
                    changing = false;
                    if (!form.IsDisposed) { Render(); UpdateActions(); }
                }
            }

            async Task ChangeAll(bool restore)
            {
                if (changing) return;
                var targets = connections.Where(c => c.Connected && c.Hidden == restore).ToArray();
                if (targets.Length == 0) return;
                changing = true;
                UpdateActions();
                try
                {
                    int accepted = 0;
                    foreach (var connection in targets)
                        if (!form.IsDisposed && await connection.Send(restore ? (byte)2 : (byte)1)) accepted++;
                    notice = restore ? L($"已恢复 {accepted}/{targets.Length} 个已接入图标。", $"Restored {accepted}/{targets.Length} connected icons.")
                        : L($"已收纳 {accepted}/{targets.Length} 个已接入图标。", $"Collected {accepted}/{targets.Length} connected icons.");
                }
                finally
                {
                    changing = false;
                    if (!form.IsDisposed) { Render(); UpdateActions(); }
                }
            }

            action = AddButton(bar, L("Windows 托盘设置…", "Windows tray settings…"), async (_, _) =>
            {
                switch (Selected(list))
                {
                    case TrayConnection _: await CollectionAction(); break;
                    case Shortcut shortcut: Launch(shortcut); break;
                    case ShellTrayInventory.Entry entry: OpenWindowsSettings(entry); break;
                    default: OpenWindowsSettings(null); break;
                }
            }, true);
            openApp = AddButton(bar, L("打开程序", "Open app"), async (_, _) =>
            {
                if (Selected(list) is TrayConnection connection) await Run(connection, 3);
            });
            collect = AddButton(bar, L("收纳所有已接入图标", "Collect all connected icons"), async (_, _) => await ChangeAll(false));
            restoreAll = AddButton(bar, L("恢复已收纳图标", "Restore collected icons"), async (_, _) => await ChangeAll(true));
            makeShortcut = AddButton(bar, L("添加快捷入口…", "Add shortcut…"), (_, _) =>
            {
                if (Selected(list) is Shortcut shortcut)
                {
                    if (MessageBox.Show(form, L("移除这个快捷入口？", "Remove this shortcut?"), "tray-manager",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                    shortcuts.Remove(shortcut);
                }
                else
                {
                    using var picker = new OpenFileDialog { Filter = L("可执行程序|*.exe", "Applications|*.exe") };
                    if (picker.ShowDialog(form) != DialogResult.OK) return;
                    string label = (Selected(list) as ShellTrayInventory.Entry)?.Label ?? Path.GetFileNameWithoutExtension(picker.FileName);
                    if (shortcuts.Any(s => string.Equals(s.File, picker.FileName, StringComparison.OrdinalIgnoreCase)))
                    {
                        notice = L("该程序已有快捷入口。", "This app already has a shortcut.");
                        UpdateActions();
                        return;
                    }
                    shortcuts.Add(new Shortcut { Label = label, File = picker.FileName });
                }
                Save(shortcutPath, shortcuts);
                notice = null;
                Render();
                UpdateActions();
            });
            refresh = AddButton(bar, L("刷新", "Refresh"), async (_, _) => await Refresh());
            overflow = AddButton(bar, L("读取折叠区…", "Read overflow…"), async (_, _) => await Refresh(true));
            AddButton(bar, L("接入应用…", "Connect app…"), async (sender, _) =>
            {
                var button = (Button)sender;
                using var prompt = new ManagementDialog(L("接入托盘图标", "Connect tray icon"),
                    new Size(430, 166), new Size(390, 180));
                var input = SearchBox(L("例如应用提供的适配标识", "Adapter name supplied by the app"));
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
                    else
                    {
                        connections.Add(connection);
                        notice = L("连接成功。选择该图标后即可收纳。", "Connected. Select the icon to collect it.");
                    }
                }
                catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is TimeoutException || ex is UnauthorizedAccessException)
                {
                    notice = L("连接失败。请确认应用正在运行且适配标识正确。",
                        "Connection failed. Check the adapter name and whether the app is running.");
                }
                if (!form.IsDisposed) { button.Enabled = true; Render(); UpdateActions(); }
            });

            void UpdateActions()
            {
                object value = Selected(list);
                ShowDetail(list, detail);
                action.Text = value switch
                {
                    TrayConnection connection => connection.Hidden ? L("恢复图标", "Restore icon") : L("收纳图标", "Collect icon"),
                    Shortcut _ => L("打开程序", "Open app"),
                    ShellTrayInventory.Entry entry when entry.Location == ShellTrayInventory.Area.Overflow =>
                        L("显示到任务栏…", "Show on taskbar…"),
                    ShellTrayInventory.Entry _ => L("折叠到任务栏箭头…", "Move to overflow…"),
                    _ => L("Windows 托盘设置…", "Windows tray settings…")
                };
                action.Enabled = !changing;
                openApp.Visible = value is TrayConnection;
                openApp.Enabled = !changing;
                collect.Enabled = !changing && connections.Any(c => c.Connected && !c.Hidden);
                restoreAll.Enabled = !changing && connections.Any(c => c.Connected && c.Hidden);
                makeShortcut.Text = value is Shortcut ? L("移除快捷入口…", "Remove shortcut…") : L("添加快捷入口…", "Add shortcut…");
                refresh.Enabled = !reading;
                overflow.Enabled = !reading;
                caption.Text = notice ?? (value switch
                {
                    TrayConnection _ => L("接入的应用可将图标收进 tray-manager，应用仍在后台运行。",
                        "Collect the connected app's icon while the app keeps running."),
                    ShellTrayInventory.Entry _ => L("普通图标可在 Windows 设置中折叠或显示。",
                        "Use Windows settings to move standard icons to or from overflow."),
                    Shortcut _ => L("选中快捷入口后可在此打开程序。", "Select a shortcut to launch its app here."),
                    _ => list.EntryCount == 0 && search.TextLength > 0
                        ? L("没有匹配此搜索的图标。", "No tray icons match your search.")
                        : L("已接入的图标可批量收纳。普通图标可用 Windows 托盘设置折叠到任务栏箭头。",
                            "Collect all connected icons together. Use Windows tray settings to move standard icons to overflow.")
                });
            }

            list.SelectionChanged += (_, _) => { if (rendering) return; if (!reading && !changing) notice = null; UpdateActions(); };
            search.TextChanged += (_, _) => { if (!reading) notice = null; Render(); UpdateActions(); };
            list.CellDoubleClick += async (_, e) =>
            {
                if (e.RowIndex < 0 || list.Rows[e.RowIndex].Tag == null) return;
                if (Selected(list) is TrayConnection connection) await Run(connection, 3);
                else if (Selected(list) != null) action.PerformClick();
            };
            var menu = new ContextMenuStrip();
            new TrayMenuRenderer().Style(menu);
            list.MouseDown += (_, e) =>
            {
                int row = list.HitTest(e.X, e.Y).RowIndex;
                if (e.Button == MouseButtons.Right && row >= 0)
                    list.SelectEntry(list.Rows[row].Tag);
            };
            menu.Opening += (_, e) => e.Cancel = Selected(list) is not TrayConnection;
            menu.Items.Add(L("原程序菜单", "Original menu"), null, async (_, _) =>
            {
                if (Selected(list) is TrayConnection connection) await Run(connection, 4);
            });
            list.ContextMenuStrip = menu;
            form.Disposed += (_, _) => menu.Dispose();
            Render();
            UpdateActions();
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

        public void ShowSettings()
        {
            if (settingsPanel != null)
            {
                Focus(settingsPanel);
                return;
            }
            var form = settingsPanel = Panel(L("规则与热键", "Rules and hotkeys"), 590);
            form.FormClosed += (_, _) => settingsPanel = null;
            var layout = Layout(form);
            var header = Hint(L("保存规则后可开启自动隐藏。导入前会显示预览；已有配置不会被覆盖。",
                "Save rules before enabling auto-hide. Imports show a preview and preserve existing settings."));
            var rules = SettingsSurface.StyleInput(new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Text = File.Exists(rulesPath) ? File.ReadAllText(rulesPath) : Migration.DefaultRules
            });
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
            managementPanel?.Dispose();
            settingsPanel?.Dispose();
            foreach (var connection in connections) connection.Dispose();
            connections.Clear();
            windows.Dispose();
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
            public List<string> AutoCollectApps { get; set; } = new();
        }
    }
}

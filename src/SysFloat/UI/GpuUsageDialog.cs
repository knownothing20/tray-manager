using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using SysFloat.Configuration;
using SysFloat.Monitoring;
using SysFloat.Windows;

namespace SysFloat.UI
{
    internal sealed class GpuUsageDialog
    {
        private static string L(string zh, string en) => UIStrings.Language == UILanguage.English ? en : zh;
        private readonly ManagementDialog form = new(L("显卡占用", "GPU usage"), new Size(850, 590), new Size(680, 490));
        private readonly ManagementGrid grid = new(L("应用", "Application"), L("专用显存", "Dedicated GPU memory"));
        private readonly Label summary = Caption("", true);
        private readonly Label encoder = Caption("");
        private readonly Label policy = Caption("");
        private readonly TextBox path = SettingsSurface.StyleInput(new TextBox { ReadOnly = true, Dock = DockStyle.Fill });
        private readonly ComboBox gpu = Choices();
        private readonly ComboBox remote = Choices();
        private readonly Button save = ActionButton(L("仅保存", "Save only"));
        private readonly Button restart = ActionButton(L("切换并重开…", "Apply and reopen…"), true);
        private readonly Label result = Caption("");
        private readonly Button change = ActionButton(L("更改策略…", "Change policy…"));
        private readonly Button refresh = ActionButton(L("刷新", "Refresh"));
        private readonly Button devices = ActionButton(L("显卡设备与远程…", "Devices and RDP…"));
        private readonly Button browse = ActionButton(L("选择 EXE…", "Browse EXE…"));
        private readonly HashSet<string> picked = new(StringComparer.OrdinalIgnoreCase);
        private GpuUsageSnapshot snapshot;
        private bool loading, applying;
        private RdpMode currentPolicy;
        private AppGpu currentPreference = AppGpu.Unknown;
        private GpuApp Selected => grid.Selection?.Tag as GpuApp;

        internal static ManagementDialog Create(Func<GpuUsageSnapshot> capture = null,
            Func<string, WindowManager.WindowEntry> findWindow = null, Func<DesktopGpuSnapshot> desktop = null) =>
            new GpuUsageDialog(capture ?? GpuUsageSnapshot.Capture, findWindow, desktop).form;

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        internal static void ShowOrActivate(ManagementDialog dialog)
        {
            if (!dialog.Visible) dialog.Show();
            if (dialog.WindowState == FormWindowState.Minimized)
                dialog.WindowState = FormWindowState.Normal;
            // A hidden launch can leave the native window hidden even after WinForms raises Shown.
            const int SW_SHOW = 5;
            if (!IsWindowVisible(dialog.Handle)) ShowWindow(dialog.Handle, SW_SHOW);
            dialog.Activate();
        }

        private readonly Func<GpuUsageSnapshot> capture;
        private readonly Func<string, WindowManager.WindowEntry> findWindow;

        private GpuUsageDialog(Func<GpuUsageSnapshot> capture, Func<string, WindowManager.WindowEntry> findWindow,
            Func<DesktopGpuSnapshot> desktop)
        {
            this.capture = capture;
            this.findWindow = findWindow;
            form.SuspendLayout();
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16, 10, 16, 12),
                AutoScroll = true, RowCount = 0
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.Name = "gpuApps";
            remote.Name = "remotePolicy";
            gpu.Name = "appPreference";
            restart.Name = "restartApp";
            result.Name = "gpuResult";
            change.Name = "changePolicy";
            refresh.Name = "refreshSnapshot";
            void Row(Control child, bool stretch = false)
            {
                layout.RowStyles.Add(new RowStyle(stretch ? SizeType.Percent : SizeType.AutoSize, stretch ? 100 : 0));
                layout.Controls.Add(child, 0, layout.RowCount++);
            }

            grid.Columns[0].FillWeight = 32;
            grid.Columns[1].FillWeight = 48;
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = L("首选项", "Preference"), FillWeight = 20,
                MinimumWidth = 100, SortMode = DataGridViewColumnSortMode.NotSortable });
            grid.MinimumSize = new Size(0, 125);
            grid.AccessibleName = L("按应用查看显卡占用", "GPU memory by application");
            path.AccessibleName = L("应用路径", "Application path");
            gpu.AccessibleName = L("应用显卡首选项", "Application GPU preference");
            remote.AccessibleName = L("远程桌面编码策略", "Remote Desktop encoding policy");
            devices.Name = "displayDevices";
            Row(Line(summary, devices, browse, refresh));
            Row(grid, true);
            Row(path);
            Row(Line(gpu, save, restart));
            Row(result);
            var separator = new Panel { Height = 1, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 7) };
            SettingsSurface.Bind(separator, () => separator.BackColor = SettingsSurface.Border);
            Row(separator);
            Row(Caption(L("远程桌面  ·  H.264 / AVC", "Remote Desktop  ·  H.264 / AVC"), true));
            Row(encoder);
            remote.Items.AddRange(new object[] { RemoteText(RdpMode.Default), RemoteText(RdpMode.Hardware), RemoteText(RdpMode.Software) });
            Row(Line(remote, change));
            Row(policy);
            Row(Caption(L("整机策略，需管理员权限。硬件模式由 Windows 选卡。保存后请重新连接，必要时重启系统。",
                "Machine policy requires admin rights. Windows selects the hardware encoder. Reconnect after saving. A restart may be needed.")));
            form.Controls.Add(layout);
            grid.SelectionChanged += (_, _) => SelectApp();
            gpu.SelectedIndexChanged += (_, _) => { UpdateActions(); UpdateResult(); };
            remote.SelectedIndexChanged += (_, _) => UpdateActions();
            refresh.Click += async (_, _) => await Reload();
            devices.Click += async (_, _) =>
            {
                using var panel = GpuDeviceDialog.Create(desktop);
                panel.ShowDialog(form);
                if (!form.IsDisposed && panel.Tag is true) await Reload();
            };
            browse.Click += (_, _) => Browse();
            save.Click += (_, _) => SavePreference();
            restart.Click += async (_, _) => await RestartApp();
            change.Click += async (_, _) => await ChangePolicy();
            form.Shown += async (_, _) => await Reload();
            form.KeyPreview = true;
            form.KeyDown += async (_, e) =>
            {
                if (e.KeyCode == Keys.Escape && !applying) form.Close();
                if (e.KeyCode == Keys.F5 && refresh.Enabled) await Reload();
            };
            form.FormClosing += (_, e) => { if (applying && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
            form.ResumeLayout();
        }

        internal static TableLayoutPanel Line(Control field, params Button[] buttons)
        {
            var line = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty,
                ColumnCount = 1 + buttons.Length, RowCount = 1 };
            line.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            line.Controls.Add(field, 0, 0);
            for (int i = 0; i < buttons.Length; i++)
            {
                line.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                line.Controls.Add(buttons[i], i + 1, 0);
            }
            return line;
        }

        internal static Label Caption(string text, bool accent = false)
        {
            var label = new Label { Text = text, AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false,
                Margin = new Padding(3, 3, 3, 4), TextAlign = ContentAlignment.MiddleLeft };
            SettingsSurface.Bind(label, () => label.ForeColor = accent ? SettingsSurface.GroupText : SettingsSurface.Muted);
            return label;
        }

        private static ComboBox Choices()
        {
            var list = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat };
            SettingsSurface.Bind(list, () => { list.BackColor = SettingsSurface.Input; list.ForeColor = SettingsSurface.Text; });
            if (!SystemInformation.HighContrast)
            {
                list.DrawMode = DrawMode.OwnerDrawFixed;
                list.HandleCreated += (_, _) => list.ItemHeight = list.Font.Height + list.LogicalToDeviceUnits(6);
                list.DrawItem += (_, e) =>
                {
                    bool selected = (e.State & DrawItemState.Selected) != 0;
                    using var brush = new SolidBrush(selected ? SettingsSurface.Selection : SettingsSurface.Input);
                    e.Graphics.FillRectangle(brush, e.Bounds);
                    if (e.Index < 0) return;
                    TextRenderer.DrawText(e.Graphics, list.Items[e.Index].ToString(), list.Font, e.Bounds,
                        selected ? SettingsSurface.SelectedText : SettingsSurface.Text,
                        TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                };
            }
            return list;
        }

        internal static Button ActionButton(string caption, bool primary = false)
        {
            var button = new Button { Text = caption, AutoSize = true, Padding = new Padding(9, 3, 9, 3), Enabled = false };
            SettingsSurface.StyleButton(button, primary);
            button.Paint += (_, e) =>
            {
                if (button.Enabled || SystemInformation.HighContrast || SettingsSurface.Theme != AppTheme.Dark) return;
                var inside = Rectangle.Inflate(button.ClientRectangle, -1, -1);
                using var background = new SolidBrush(SettingsSurface.Panel);
                e.Graphics.FillRectangle(background, inside);
                TextRenderer.DrawText(e.Graphics, button.Text, button.Font, inside, SettingsSurface.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            };
            return button;
        }

        private static string AppText(AppGpu mode) => mode switch
        {
            AppGpu.Default => L("系统默认", "System default"),
            AppGpu.PowerSaving => L("节能", "Power saving"),
            AppGpu.HighPerformance => L("高性能", "High performance"),
            _ => L("请核对", "Check settings")
        };

        private static string RemoteText(RdpMode mode) => mode switch
        {
            RdpMode.Default => L("系统默认（未配置）", "System default (not configured)"),
            RdpMode.Hardware => L("优先硬件编码", "Prefer hardware encoding"),
            RdpMode.Software => L("软件编码", "Software encoding"),
            _ => L("无法读取", "Unavailable")
        };

        internal static string EncoderText(EncoderRecord record)
        {
            if (record == null) return L("没有可读取的编码记录", "No readable encoder event");
            string mode = record.Hardware ? L("硬件", "Hardware") : L("软件", "Software");
            string name = string.IsNullOrEmpty(record.Name) ? "" : " · " + record.Name;
            return L("本机最近编码记录", "Last encoder event on this PC") + $"  {record.Time:yyyy-MM-dd HH:mm:ss}  ·  {mode}{name}";
        }

        private void UpdateActions()
        {
            grid.Enabled = !applying;
            gpu.Enabled = !applying && !loading && Selected != null;
            restart.Enabled = gpu.Enabled && gpu.SelectedIndex >= 0 && CanReopen(Selected.Path);
            browse.Enabled = !loading && !applying && snapshot != null;
            refresh.Enabled = !loading && !applying;
            devices.Enabled = !applying;
            remote.Enabled = !loading && !applying && currentPolicy != RdpMode.Unknown;
            change.Enabled = remote.Enabled && remote.SelectedIndex >= 0 && remote.SelectedIndex != (int)currentPolicy;
            save.Enabled = !loading && !applying && Selected != null && gpu.SelectedIndex >= 0 && gpu.SelectedIndex != (int)currentPreference;
        }

        private async Task Reload(string focus = null)
        {
            if (loading || applying) return;
            loading = true;
            UpdateActions();
            summary.Text = L("正在读取显存…", "Reading GPU memory…");
            try
            {
                var data = await Task.Run(capture);
                if (form.IsDisposed) return;
                snapshot = data;
                gpu.Items.Clear();
                gpu.Items.AddRange(new object[] { AppText(AppGpu.Default),
                    AppText(AppGpu.PowerSaving) + (data.LowPower == null ? "" : "  ·  " + data.LowPower),
                    AppText(AppGpu.HighPerformance) + (data.HighPerformance == null ? "" : "  ·  " + data.HighPerformance) });
                encoder.Text = EncoderText(data.Encoder);
                ReadPolicy();
                ShowRows(focus ?? Selected?.Path);
            }
            catch (Exception)
            {
                if (!form.IsDisposed)
                {
                    snapshot = null;
                    grid.ClearEntries();
                    SelectApp();
                    summary.Text = L("读取失败，请刷新重试。", "Could not read GPU usage. Try refreshing.");
                }
            }
            finally
            {
                loading = false;
                if (!form.IsDisposed) UpdateActions();
            }
        }

        private void ShowRows(string focus)
        {
            foreach (var file in picked) snapshot.Apps.TryAdd(file, new GpuApp(file));
            grid.SuspendLayout();
            try
            {
                grid.ClearEntries();
                int selected = 0;
                foreach (var app in snapshot.Apps.Values.OrderByDescending(a => a.Bytes.Values.Sum(n => (double)n))
                    .ThenBy(a => Path.GetFileName(a.Path), StringComparer.CurrentCultureIgnoreCase))
                {
                    string usage = string.Join("\n", app.Bytes.OrderByDescending(p => p.Value).Select(p =>
                        $"{snapshot.Adapters.GetValueOrDefault(p.Key, "GPU " + p.Key)}  ·  {p.Value / 1048576.0:N1} MiB"));
                    AppGpu setting;
                    try { setting = GpuPreferences.Current(app); }
                    catch (Exception) { setting = AppGpu.Unknown; }
                    int i = grid.Rows.Add(Path.GetFileName(app.Path), usage.Length == 0 ? "—" : usage, AppText(setting));
                    grid.Rows[i].Tag = app;
                    if (string.Equals(app.Path, focus, StringComparison.OrdinalIgnoreCase)) selected = i;
                }
                if (grid.Rows.Count > 0) grid.CurrentCell = grid[0, selected];
            }
            finally { grid.ResumeLayout(); }
            SelectApp();
            summary.Text = snapshot.CountersAvailable
                ? L("应用显存", "App GPU memory") + $"  ·  {snapshot.CapturedAt:HH:mm:ss}"
                : L("显存计数器不可用，仍可选择 EXE", "Counters unavailable. Browse for an EXE.");
        }

        private void SelectApp()
        {
            var app = Selected;
            path.Text = app?.Path ?? "";
            AppGpu mode;
            try { mode = app == null ? AppGpu.Unknown : GpuPreferences.Current(app); }
            catch (Exception) { mode = AppGpu.Unknown; }
            currentPreference = mode;
            gpu.SelectedIndex = mode == AppGpu.Unknown ? -1 : (int)mode;
            UpdateActions();
            UpdateResult();
        }

        private void UpdateResult()
        {
            if (applying) return;
            if (Selected == null || gpu.SelectedIndex < 0)
                result.Text = L("请选择应用和目标显卡。", "Select an app and a GPU.");
            else if (gpu.SelectedIndex != (int)currentPreference)
                result.Text = L("尚未保存。仅保存不会切换运行中的进程。请先保存工作再重开。",
                    "Not saved. Running apps keep their GPU until restarted. Save your work first.");
            else if (currentPreference == AppGpu.Default)
                result.Text = L("当前由系统或应用选卡。选择显卡后可重开并核对显存。",
                    "Windows or the app chooses the GPU. Pick a preference to reopen and check memory.");
            else result.Text = snapshot.Compare(Selected, currentPreference) switch
            {
                GpuUsageSnapshot.Placement.Matches => L("显存占用符合首选项。", "GPU memory matches the preference."),
                GpuUsageSnapshot.Placement.Multiple => L("多张卡均有显存占用，包含首选显卡。", "Memory on multiple GPUs, including the preferred GPU."),
                GpuUsageSnapshot.Placement.Other => L("显存仍在其他卡上。请完全退出并重开，部分应用会自行选卡。",
                    "Memory on another GPU. Fully exit and reopen. Some apps override the preference."),
                _ => L("没有可核实的显存读数。请在应用运行后刷新。", "No verified GPU memory reading. Refresh once the app is running.")
            };
        }

        internal static bool CanReopen(string file) => GpuPreferences.IsExecutable(file) &&
            !file.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\", StringComparison.OrdinalIgnoreCase) &&
            !file.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(file, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);

        private async Task RestartApp()
        {
            var app = Selected;
            if (!restart.Enabled || app == null || applying || loading) return;
            var mode = (AppGpu)gpu.SelectedIndex;
            bool saved = false;
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                {
                    Notice(L("请以普通用户运行托盘程序，或仅保存后手动重开。", "Run the tray as a standard user, or save and reopen manually."));
                    return;
                }
                var entry = findWindow?.Invoke(app.Path);
                if (entry == null)
                {
                    Notice(L("请仅保留目标应用的一个可见窗口。后台程序请仅保存后手动重开。",
                        "Keep one visible window of the app open. For background apps, save and restart manually."));
                    return;
                }
                string prompt = L("请先保存工作。将保存首选项，正常关闭下列应用，再不带参数启动并检查显存。不会强制结束进程。",
                    "Save your work. This saves the preference, requests a normal close, then launches without arguments and checks GPU memory. No forced exit.");
                if (MessageBox.Show(form, prompt + "\n\n" + entry.File + "\n→ " + gpu.Text,
                    form.Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
                var current = findWindow(app.Path);
                using var process = Process.GetProcessById(entry.Pid);
                if (current == null || current.Handle != entry.Handle || current.Pid != entry.Pid || current.Started != entry.Started ||
                    process.StartTime.ToUniversalTime().Ticks != entry.Started || process.MainWindowHandle != entry.Handle ||
                    !File.Exists(entry.File) || GpuPreferences.Current(app) != currentPreference)
                {
                    Notice(L("应用窗口或设置已变化，请刷新重试。", "The window or preference changed. Refresh and try again."));
                    return;
                }
                applying = true;
                UpdateActions();
                GpuPreferences.Save(app, mode);
                saved = true;
                result.Text = L("等待正常退出，请处理应用的保存提示…", "Waiting for exit. Check for save prompts…");
                if (!process.CloseMainWindow() || !await Task.Run(() => process.WaitForExit(15000)))
                {
                    Notice(L("首选项已保存。原进程未退出，未重复启动。请从应用菜单退出再打开。",
                        "Preference saved. The original process is still running. Quit from the app menu and reopen."));
                    return;
                }
                result.Text = L("正在重开应用并检查显存…", "Reopening and checking GPU memory…");
                if (form.IsDisposed || findWindow(app.Path) == null)
                {
                    using var launched = Process.Start(new ProcessStartInfo(entry.File)
                    {
                        UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(entry.File)
                    });
                }
                await Task.Delay(4000);
                picked.Add(app.Path);
            }
            catch (Exception)
            {
                if (!form.IsDisposed) Notice(saved ?
                    L("首选项已保存，无法确认重开。请检查应用后刷新。", "Saved. Reopen could not be confirmed. Check the app and refresh.") :
                    L("无法核对应用或保存设置，未请求退出。", "Could not verify the app or save the setting. No close requested."));
            }
            finally
            {
                applying = false;
                if (!form.IsDisposed && saved) await Reload(app.Path);
                if (!form.IsDisposed) { UpdateActions(); UpdateResult(); }
            }
        }

        private void Browse()
        {
            using var picker = new OpenFileDialog { Filter = L("应用程序", "Application") + " (*.exe)|*.exe", CheckFileExists = true };
            if (picker.ShowDialog(form) != DialogResult.OK) return;
            if (!GpuPreferences.IsExecutable(picker.FileName))
            {
                Notice(L("请选择本地 EXE 文件。", "Choose a local EXE file."));
                return;
            }
            picked.Add(picker.FileName);
            ShowRows(picker.FileName);
        }

        private void SavePreference()
        {
            var app = Selected;
            if (app == null || gpu.SelectedIndex < 0) return;
            try
            {
                GpuPreferences.Save(app, (AppGpu)gpu.SelectedIndex);
                ShowRows(app.Path);
                summary.Text = L("已保存，尚未重开应用。", "Saved. App not restarted.");
            }
            catch (Exception) { Notice(L("保存失败，请刷新后核对应用设置。", "Save failed. Refresh to check the app preference.")); }
        }

        private void ReadPolicy()
        {
            try { currentPolicy = RemoteEncoding.Current(); }
            catch (Exception) { currentPolicy = RdpMode.Unknown; }
            policy.Text = L("当前策略  ·  ", "Current policy  ·  ") + RemoteText(currentPolicy);
            remote.SelectedIndex = currentPolicy == RdpMode.Unknown ? -1 : (int)currentPolicy;
        }

        private async Task ChangePolicy()
        {
            if (!change.Enabled) return;
            var next = (RdpMode)remote.SelectedIndex;
            string message = L("将更改此电脑所有用户的远程桌面编码策略，当前连接不会被主动断开。",
                "This changes the Remote Desktop encoding policy for all users on this PC. This app will not disconnect your session.");
            if (next == RdpMode.Default) message += "\n" + L("将删除此策略值。", "The policy value will be removed.");
            if (MessageBox.Show(form, message + "\n\n" + RemoteText(currentPolicy) + "  →  " + RemoteText(next),
                form.Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            applying = true;
            UpdateActions();
            try
            {
                if (RemoteEncoding.Current() != currentPolicy)
                {
                    Notice(L("策略刚刚发生变化，请核对后再试。", "The policy changed. Review it and try again."));
                    return;
                }
                await RemoteEncoding.ApplyAsync(next);
                if (!form.IsDisposed) Notice(L("策略已保存。重新连接后刷新，核对最新编码记录。", "Policy saved. Reconnect and refresh to check the latest encoder event."));
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223) { }
            catch (Exception) { if (!form.IsDisposed) Notice(L("未能确认策略生效，请检查管理员权限和组策略。", "Could not verify the policy. Check administrator rights and Group Policy.")); }
            finally
            {
                applying = false;
                if (!form.IsDisposed) { ReadPolicy(); UpdateActions(); }
            }
        }

        private void Notice(string text) => MessageBox.Show(form, text, form.Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}

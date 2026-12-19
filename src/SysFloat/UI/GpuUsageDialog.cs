using System;
using System.Collections.Generic;
using System.ComponentModel;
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
        private readonly Button save = ActionButton(L("保存首选项", "Save preference"), true);
        private readonly Button change = ActionButton(L("更改策略…", "Change policy…"));
        private readonly Button refresh = ActionButton(L("刷新", "Refresh"));
        private readonly Button browse = ActionButton(L("选择 EXE…", "Browse EXE…"));
        private readonly HashSet<string> picked = new(StringComparer.OrdinalIgnoreCase);
        private GpuUsageSnapshot snapshot;
        private bool loading, applying;
        private RdpMode currentPolicy;
        private AppGpu currentPreference = AppGpu.Unknown;
        private GpuApp Selected => grid.Selection?.Tag as GpuApp;

        internal static ManagementDialog Create(Func<GpuUsageSnapshot> capture = null) =>
            new GpuUsageDialog(capture ?? GpuUsageSnapshot.Capture).form;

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

        private GpuUsageDialog(Func<GpuUsageSnapshot> capture)
        {
            this.capture = capture;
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
            Row(Line(summary, browse, refresh));
            Row(grid, true);
            Row(path);
            Row(Line(gpu, save));
            Row(Caption(L("仅对当前用户生效。保存后请重新打开目标应用，显存读数不会立即改变。",
                "For this user only. Reopen the app to use its new preference. GPU memory may not change immediately.")));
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
            gpu.SelectedIndexChanged += (_, _) => UpdateActions();
            remote.SelectedIndexChanged += (_, _) => UpdateActions();
            refresh.Click += async (_, _) => await Reload();
            browse.Click += (_, _) => Browse();
            save.Click += (_, _) => SavePreference();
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

        private static TableLayoutPanel Line(Control field, params Button[] buttons)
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

        private static Label Caption(string text, bool accent = false)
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

        private static Button ActionButton(string caption, bool primary = false)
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
            browse.Enabled = !loading && !applying && snapshot != null;
            refresh.Enabled = !loading && !applying;
            remote.Enabled = !loading && !applying && currentPolicy != RdpMode.Unknown;
            change.Enabled = remote.Enabled && remote.SelectedIndex >= 0 && remote.SelectedIndex != (int)currentPolicy;
            save.Enabled = !loading && !applying && Selected != null && gpu.SelectedIndex >= 0 && gpu.SelectedIndex != (int)currentPreference;
        }

        private async Task Reload()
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
                ShowRows(Selected?.Path);
            }
            catch (Exception)
            {
                if (!form.IsDisposed) summary.Text = L("读取失败，请刷新重试。", "Could not read GPU usage. Try refreshing.");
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
            gpu.Enabled = app != null;
            AppGpu mode;
            try { mode = app == null ? AppGpu.Unknown : GpuPreferences.Current(app); }
            catch (Exception) { mode = AppGpu.Unknown; }
            currentPreference = mode;
            gpu.SelectedIndex = mode == AppGpu.Unknown ? -1 : (int)mode;
            UpdateActions();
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
                summary.Text = L("已保存，重新打开目标应用后生效。", "Saved. Reopen the target app to apply.");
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

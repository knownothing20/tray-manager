using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SysFloat.Configuration;
using SysFloat.Windows;
using static SysFloat.UI.GpuUsageDialog;

namespace SysFloat.UI
{
    internal static class GpuDeviceDialog
    {
        internal const string Helper = "--gpu-reconnect";
        private static string L(string zh, string en) => UIStrings.Language == UILanguage.English ? en : zh;
        private static string Title => L("显卡设备与远程桌面", "Display devices and Remote Desktop");
        private static string MiB(ulong? n) => n.HasValue ? $"{n.Value / 1048576d:N0} MiB" : "—";
        private static string Usage(Dictionary<string, ulong> values) => values.Count == 0 ?
            L("未读到专用显存占用", "No dedicated memory reading") :
            string.Join("\n", values.Select(pair => $"{pair.Key}   ·   {MiB(pair.Value)}"));

        internal static ManagementDialog Create(Func<DesktopGpuSnapshot> capture = null)
        {
            capture ??= () => DesktopGpuSnapshot.Read(null);
            var form = new ManagementDialog(Title, new Size(680, 435), new Size(540, 390));
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, ColumnCount = 1,
                Padding = new Padding(16, 12, 16, 12) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            void Row(Control c)
            {
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(c, 0, layout.RowCount++);
            }
            var status = Caption("", true);
            var cards = Caption("");
            var memory = Caption("");
            var sessions = Caption("");
            var encoder = Caption("");
            var note = Caption("");
            var refresh = ActionButton(L("刷新", "Refresh"));
            var action = ActionButton(L("临时禁用独显…", "Temporarily disable…"));
            action.Name = "gpuDeviceAction";
            memory.Name = "adapterMemory";
            sessions.Name = "sessionUsage";
            Row(Line(status, refresh));
            Row(cards);
            Row(memory);
            Row(Caption(L("桌面与远程  ·  专用显存", "Desktop and RDP  ·  dedicated memory"), true));
            Row(sessions);
            Row(encoder);
            Row(Caption(L("远程桌面切回核显", "Move Remote Desktop to integrated graphics"), true));
            Row(Caption(L("1. 保存工作，停止生成及其他 GPU 任务，再临时禁用 NVIDIA 独显。\n2. 手动断开远程并重新连接，请勿注销。\n3. 在倒计时窗口点「立即恢复独显」，或等待 120 秒自动尝试恢复。",
                "1. Save work and stop GPU jobs before disabling the NVIDIA GPU.\n2. Disconnect and reconnect manually. Do not sign out.\n3. Restore from the countdown window or wait 120 seconds for automatic recovery.")));
            Row(Caption(L("可能黑屏或断线，恢复和选卡均无法保证。操作需管理员确认。",
                "Display or connection may drop. Recovery and GPU selection are not guaranteed. Requires admin approval.")));
            var footer = Line(note, action);
            footer.Dock = DockStyle.Top;
            Row(footer);
            form.Controls.Add(layout);

            DesktopGpuSnapshot data = null;
            bool busy = false;
            async Task Read()
            {
                action.Enabled = refresh.Enabled = false;
                status.Text = L("正在读取设备…", "Reading devices…");
                try
                {
                    data = await Task.Run(capture);
                    if (form.IsDisposed) return;
                    status.Text = L("物理显卡", "Physical GPUs") + $"   ·   {DateTime.Now:HH:mm:ss}";
                    var devices = data.Devices;
                    cards.Text = string.Join("\n", devices.Cards.OrderBy(c => c.Nvidia).Select(c => c.Name + "   ·   " +
                        (c.Status == 0 ? L("已启用", "Enabled") : c.Status == GpuDevices.Disabled ? L("已禁用", "Disabled") :
                        L("设备状态 ", "Device code ") + c.Status)));
                    memory.Text = (data.LowPower ?? L("节能显卡", "Power-saving GPU")) + "\n" +
                        L("专用 ", "Dedicated ") + MiB(data.Used) + " / " + MiB(data.Reserved) + "     " +
                        L("共享已用 ", "Shared in use ") + MiB(data.Shared) + L("（按需分配）", " (dynamic)");
                    sessions.Text = L("本会话桌面   ", "Session desktop   ") + Usage(data.Desktop) + "\n" +
                        L("远程桌面服务   ", "Remote Desktop service   ") + Usage(data.Remote);
                    encoder.Text = EncoderText(data.Encoder);
                    action.Text = devices.CanRestore ? L("启用独显…", "Enable GPU…") : L("临时禁用独显…", "Temporarily disable…");
                    action.Enabled = devices.CanRestore || devices.Ready;
                    note.Text = action.Enabled ? devices.Target.Name :
                        L("需要明确的 NVIDIA 独显和另一张正常工作的 AMD 或 Intel 显卡。", "Requires one NVIDIA GPU and a working AMD or Intel adapter.");
                }
                catch
                {
                    if (!form.IsDisposed)
                    {
                        status.Text = L("设备读取失败，操作已锁定。", "Cannot read devices. Controls locked.");
                        cards.Text = memory.Text = sessions.Text = encoder.Text = note.Text = "";
                    }
                }
                finally { if (!form.IsDisposed) refresh.Enabled = true; }
            }

            form.Shown += async (_, _) => await Read();
            refresh.Click += async (_, _) => await Read();
            form.FormClosing += (_, e) => { if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
            action.Click += async (_, _) =>
            {
                if (!action.Enabled || busy) return;
                var devices = data.Devices;
                bool enable = devices.CanRestore;
                string prompt = enable ? L("申请管理员权限以启用这张独显？", "Request admin approval to enable this GPU?") :
                    L("将申请管理员权限。请先停止所有生成任务。继续后仍需确认，可能出现黑屏或断线。",
                      "Admin approval is required. Stop all GPU jobs first. A final confirmation follows. Display and RDP may disconnect.");
                if (MessageBox.Show(form, prompt + "\n\n" + devices.Target.Name, Title, MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
                busy = true;
                action.Enabled = refresh.Enabled = false;
                note.Text = L("请查看独立确认或恢复窗口…", "Check the separate confirmation or recovery window…");
                try
                {
                    using var self = Process.GetCurrentProcess();
                    var exe = self.MainModule.FileName;
                    if (!Path.GetFileName(exe).Equals("tray-manager.exe", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
                    var start = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory };
                    start.ArgumentList.Add(Helper);
                    start.ArgumentList.Add(enable ? "enable" : "temporary");
                    start.ArgumentList.Add(devices.Target.Id);
                    start.ArgumentList.Add(UIStrings.Language == UILanguage.English ? "en" : "zh");
                    start.ArgumentList.Add(SettingsSurface.Theme == AppTheme.Dark ? "dark" : "light");
                    using var proc = Process.Start(start);
                    await proc.WaitForExitAsync();
                    if (form.IsDisposed) return;
                    form.Tag = true;
                    if (proc.ExitCode != 0 && proc.ExitCode != 2)
                        MessageBox.Show(form, L("操作未完整完成，请核对设备状态。必要时在设备管理器中手动启用独显。",
                            "Operation incomplete. Check the device and enable it manually in Device Manager if necessary."), Title);
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
                catch { if (!form.IsDisposed) MessageBox.Show(form, L("无法完成操作，请检查显卡状态。", "Could not finish. Check the GPU state."), Title); }
                finally
                {
                    busy = false;
                    if (!form.IsDisposed) await Read();
                }
            };
            return form;
        }

        internal static int RunHelper(string[] args)
        {
            if (args.Length != 5 || args[0] != Helper || (args[1] != "enable" && args[1] != "temporary")) return 1;
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            UIStrings.SetLanguage(args[3] == "en" ? UILanguage.English : UILanguage.Chinese);
            SettingsSurface.Theme = args[4] == "dark" ? AppTheme.Dark : AppTheme.Light;
            bool enable = args[1] == "enable";
            string id = args[2];
            try
            {
                using var gate = new Mutex(true, @"Global\tray-manager.gpu-reconnect.v1", out bool owned);
                if (!owned) return 1;
                bool Confirm()
                {
                    var devices = GpuDevices.Read();
                    if (!devices.Allows(id, enable)) return false;
                    var message = devices.Target.Name + "\n\n";
                    if (enable) message += L("启用此设备？", "Enable this device?");
                    else
                    {
                        int? clients = GpuDevices.ComputeClients();
                        message += clients == null ? L("无法核实计算任务。", "Compute activity unknown.") :
                            L($"检测到 {clients} 个 NVIDIA 计算进程。", $"NVIDIA compute processes detected: {clients}.");
                        message += "\n" + L("禁用会中断 GPU 任务，可能导致黑屏和远程断线。请确认所有任务已停止，且有备用连接方式。\n\n确定临时禁用？120 秒后将尝试恢复。",
                            "Disabling interrupts GPU jobs and can disconnect displays or RDP. Stop all jobs and have another way to connect.\n\nDisable temporarily? Recovery will be attempted after 120 seconds.");
                    }
                    return MessageBox.Show(message, Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2) == DialogResult.Yes;
                }
                var outcome = GpuDevices.Run(id, enable, GpuDevices.Read, Confirm, GpuDevices.Change, WaitForReconnect);
                return outcome == GpuDevices.Outcome.Restored ? 0 : outcome == GpuDevices.Outcome.Cancelled ? 2 : 1;
            }
            catch { return 1; }
        }

        private static void WaitForReconnect()
        {
            var clock = Stopwatch.StartNew();
            using var panel = Countdown(() => (int)clock.Elapsed.TotalSeconds);
            panel.ShowDialog();
        }

        internal static ManagementDialog Countdown(Func<int> elapsedSeconds)
        {
            var panel = new ManagementDialog(Title, new Size(500, 180), new Size(390, 155));
            var label = Caption("", true);
            label.TextAlign = ContentAlignment.MiddleCenter;
            var restore = ActionButton(L("立即恢复独显", "Restore GPU now"), true);
            restore.Name = "restoreNow";
            restore.Enabled = true;
            restore.Dock = DockStyle.Bottom;
            restore.Click += (_, _) => panel.Close();
            panel.Controls.Add(label);
            panel.Controls.Add(restore);
            var timer = new System.Windows.Forms.Timer { Interval = 500 };
            void Tick()
            {
                int left = GpuDevices.RestoreSeconds - elapsedSeconds();
                if (left <= 0) { panel.Close(); return; }
                label.Text = L($"独显已禁用。请断开并重连远程桌面，勿注销。\n将在 {left} 秒后尝试恢复。关闭此窗口也会恢复。",
                    $"GPU disabled. Disconnect and reconnect. Do not sign out.\nRestoring in {left}s. Closing also requests recovery.");
            }
            timer.Tick += (_, _) => Tick();
            panel.Shown += (_, _) => { timer.Start(); Tick(); };
            panel.Disposed += (_, _) => timer.Dispose();
            return panel;
        }
    }
}

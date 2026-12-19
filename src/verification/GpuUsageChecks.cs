using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using SysFloat.Configuration;
using SysFloat.Monitoring;
using SysFloat.UI;
using SysFloat.Windows;

internal static class GpuUsageChecks
{
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    public static void Run(Action<bool, string> check)
    {
        GpuDeviceChecks.Run(check);
        check(GpuUsageSnapshot.AdapterId("pid_9_luid_0x00000001_0x00ab0123_phys_0") == "0000000100AB0123",
            "GPU counter uses both halves of adapter LUID");
        check(GpuUsageSnapshot.AdapterId("pid_9_luid_bad") == null, "unknown GPU instances are not guessed");
        check(GpuPreferences.Parse("Other=1;GpuPreference=2;") == AppGpu.HighPerformance &&
            GpuPreferences.Parse("GpuPreference=8;") == AppGpu.Unknown, "read GPU preference safely");
        check(GpuPreferences.Merge("Other=1;GpuPreference=1;Test=abc;", AppGpu.HighPerformance) ==
            "Other=1;Test=abc;GpuPreference=2;", "switching adapters preserves unrelated options");
        check(GpuPreferences.Merge("GpuPreference=1;", AppGpu.Default) == null &&
            GpuPreferences.Merge("Other=1;GpuPreference=2;", AppGpu.Default) == "Other=1;", "restore app defaults");
        var app = new GpuApp(@"C:\GpuTest\sample.exe") { PackageAppId = "Sample_000000!App" };
        var sample = new GpuUsageSnapshot { CountersAvailable = true, LowPowerId = "A", HighPerformanceId = "B" };
        sample.Adapters["A"] = sample.Adapters["B"] = "Same adapter name";
        check(sample.Compare(app, AppGpu.PowerSaving) == GpuUsageSnapshot.Placement.Unknown, "no usage is not a verified switch");
        app.Bytes["B"] = 100;
        check(sample.Compare(app, AppGpu.PowerSaving) == GpuUsageSnapshot.Placement.Other &&
            sample.Compare(app, AppGpu.HighPerformance) == GpuUsageSnapshot.Placement.Matches, "compare actual adapter IDs, not display names");
        app.Bytes["A"] = 50;
        check(sample.Compare(app, AppGpu.PowerSaving) == GpuUsageSnapshot.Placement.Multiple, "report memory on both adapters");
        sample.CountersAvailable = false;
        check(sample.Compare(app, AppGpu.PowerSaving) == GpuUsageSnapshot.Placement.Unknown, "missing counters cannot imply a match");
        check(!GpuUsageDialog.CanReopen(Application.ExecutablePath) &&
            !GpuUsageDialog.CanReopen(Path.Combine(Environment.SystemDirectory, "example.exe")) &&
            !GpuUsageDialog.CanReopen(@"C:\Program Files\WindowsApps\Package\App.exe"), "exclude system, packaged and tray executables");
        string sandbox = @"Software\TrayManager.Verification\" + Guid.NewGuid().ToString("N");
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(sandbox);
            key.SetValue(app.Path, "OtherFlag=1;");
            GpuPreferences.Update(key, app, AppGpu.PowerSaving);
            check((string)key.GetValue(app.Path) == "OtherFlag=1;GpuPreference=1;" &&
                (string)key.GetValue(app.PackageAppId) == "GpuPreference=1;", "apply per-user EXE and package keys in an isolated fixture");
            GpuPreferences.Update(key, app, AppGpu.Default);
            check((string)key.GetValue(app.Path) == "OtherFlag=1;" && key.GetValue(app.PackageAppId) == null,
                "restore only the selected app setting");
        }
        finally { Registry.CurrentUser.DeleteSubKey(sandbox, false); }
        var hw = RemoteEncoding.Request(RdpMode.Hardware);
        var sw = RemoteEncoding.Request(RdpMode.Software);
        var reset = RemoteEncoding.Request(RdpMode.Default);
        check(hw.Verb == "runas" && Path.GetDirectoryName(hw.FileName) == Environment.SystemDirectory &&
            hw.Arguments.Contains("/v AVCHardwareEncodePreferred /t REG_DWORD /d 1 ") &&
            sw.Arguments.Contains("/d 0 ") && reset.Arguments.StartsWith("delete ") &&
            reset.Arguments.Contains("/v AVCHardwareEncodePreferred /f"), "RDP changes are limited to one machine policy value");
        check(EncoderRecord.Parse(DateTime.Now, "0", "MFT")?.Hardware == false &&
            EncoderRecord.Parse(DateTime.Now, "1", "AMD")?.Name == "AMD" &&
            EncoderRecord.Parse(null, "1", "AMD") == null && EncoderRecord.Parse(DateTime.Now, "?", "") == null,
            "encoder records distinguish hardware, software and missing evidence");
    }

    internal static void Desktop(Action<bool, string> check, string output)
    {
        GpuDeviceChecks.Desktop(check, output);
        var live = GpuUsageSnapshot.Capture();
        Console.WriteLine($"DXGI {live.LowPower} / {live.HighPerformance}, PDH {live.CountersAvailable}, apps {live.Apps.Count}, encoder {live.Encoder?.Name}");
        check(live.CountersAvailable && live.Adapters.Count >= 2 && live.LowPower != null && live.HighPerformance != null,
            "read dual adapter preferences and live memory counters");
        foreach (var lang in new[] { UILanguage.Chinese, UILanguage.English })
        {
            UIStrings.SetLanguage(lang);
            SettingsSurface.Theme = lang == UILanguage.Chinese ? AppTheme.Light : AppTheme.Dark;
            var fixture = new GpuUsageSnapshot { CountersAvailable = true, LowPower = "Integrated Graphics",
                HighPerformance = "Discrete Graphics", LowPowerId = "A", HighPerformanceId = "B",
                Encoder = new EncoderRecord(new DateTime(2026,1,1,12,0,0), true, "H.264 Encoder MFT") };
            fixture.Adapters["A"] = fixture.LowPower;
            fixture.Adapters["B"] = fixture.HighPerformance;
            for (int i = 0; i < 7; i++)
            {
                var app = new GpuApp(@"C:\GpuTest\Sample" + i + ".exe");
                app.Bytes[i % 2 == 0 ? "A" : "B"] = (ulong)(10 + 30 * i) << 20;
                fixture.Apps.Add(app.Path, app);
            }
            int calls = 0;
            using var dialog = GpuUsageDialog.Create(() => { Interlocked.Increment(ref calls); return fixture; });
            dialog.Opacity = 0;
            dialog.ShowInTaskbar = false;
            GpuUsageDialog.ShowOrActivate(dialog);
            var grid = (ManagementGrid)dialog.Controls.Find("gpuApps", true)[0];
            var refresh = (Button)dialog.Controls.Find("refreshSnapshot", true)[0];
            var combo = (ComboBox)dialog.Controls.Find("appPreference", true)[0];
            var timer = Stopwatch.StartNew();
            while (!refresh.Enabled && timer.ElapsedMilliseconds < 4000) { Application.DoEvents(); Thread.Sleep(10); }
            Application.DoEvents();
            check(calls == 1 && grid.Rows.Count == 7 && grid.Selection != null && combo.Items.Count == 3,
                $"{lang} on-demand list loads with one selected application");
            var handle = dialog.Handle;
            ShowWindow(handle, 0); // SW_HIDE, outside WinForms
            check(!IsWindowVisible(handle), $"{lang} fixture hides the native GPU window");
            GpuUsageDialog.ShowOrActivate(dialog);
            check(IsWindowVisible(handle) && dialog.Visible, $"{lang} menu reveals a hidden native GPU window");
            dialog.Hide();
            GpuUsageDialog.ShowOrActivate(dialog);
            check(IsWindowVisible(handle) && dialog.Visible, $"{lang} menu reopens a hidden form");
            dialog.WindowState = FormWindowState.Minimized;
            GpuUsageDialog.ShowOrActivate(dialog);
            Application.DoEvents();
            check(dialog.WindowState == FormWindowState.Normal && IsWindowVisible(handle) && calls == 1,
                $"{lang} restoring the same GPU window does not sample again");
            var policy = (ComboBox)dialog.Controls.Find("remotePolicy", true)[0];
            var reopen = (Button)dialog.Controls.Find("restartApp", true)[0];
            var result = (Label)dialog.Controls.Find("gpuResult", true)[0];
            string before = result.Text;
            combo.SelectedIndex = 1;
            check(reopen.Enabled && result.Text != before && calls == 1, $"{lang} changing target shows a pending choice without restarting");
            combo.SelectedIndex = 0;
            check(reopen.Enabled && result.Text == before, $"{lang} can reopen even when the preference is already saved");
            var change = (Button)dialog.Controls.Find("changePolicy", true)[0];
            check(!change.Enabled, $"{lang} no policy change when nothing is selected");
            if (policy.Enabled)
            {
                int current = policy.SelectedIndex;
                policy.SelectedIndex = current == 2 ? 1 : 2;
                check(change.Enabled && (int)RemoteEncoding.Current() == current, $"{lang} selecting a new policy does not apply it");
                policy.SelectedIndex = current;
            }
            grid.CurrentCell = grid.Rows[1].Cells[0];
            refresh.PerformClick();
            while (!refresh.Enabled && timer.ElapsedMilliseconds < 7000) { Application.DoEvents(); Thread.Sleep(10); }
            check(calls == 2 && grid.CurrentRow?.Index == 1, $"{lang} manual refresh preserves selection");
            using var bitmap = new Bitmap(dialog.Width, dialog.Height);
            dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save(Path.Combine(output, $"gpu-{lang}.png"), ImageFormat.Png);
            dialog.Close();
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using SysFloat.Configuration;
using SysFloat.UI;
using SysFloat.Windows;

internal static class GpuDeviceChecks
{
    private static readonly DisplayCard Integrated = new(@"PCI\VEN_1002&DEV_0001\SAMPLE", "Integrated Graphics", 0);
    private static readonly DisplayCard Dedicated = new(@"PCI\VEN_10DE&DEV_0002\SAMPLE", "Discrete Graphics", 0);

    internal static void Run(Action<bool,string> check)
    {
        var id = Dedicated.Id;
        var normal = new GpuDevices(Integrated, Dedicated);
        var offline = new GpuDevices(Integrated, Dedicated with { Status = 22 });
        check(normal.Ready && normal.Allows(id, false) && !normal.Allows(Integrated.Id, false),
            "only the expected NVIDIA instance can be suspended");
        check(!new GpuDevices(Dedicated).Ready && !new GpuDevices(Integrated with { Status = 22 }, Dedicated).Ready &&
            !new GpuDevices(Integrated, Dedicated, Dedicated).Ready &&
            !new GpuDevices(Integrated with { Id = @"ROOT\VIRTUAL" }, Dedicated).Ready,
            "reject single, ambiguous, virtual or disabled fallback devices");
        check(!offline.Ready && offline.CanRestore && offline.Allows(id, true) && !normal.Allows(id, true),
            "recovery only targets a disabled device");
        foreach (bool enable in new[] { false, true })
        {
            var command = GpuDevices.Request(id, enable);
            check(command.FileName == Path.Combine(Environment.SystemDirectory, "pnputil.exe") &&
                !command.UseShellExecute && command.ArgumentList.SequenceEqual(new[] { enable ? "/enable-device" : "/disable-device", id }),
                "only one instance, no force or reboot flags");
        }
        bool rejected = false;
        try { GpuDevices.Request(id + " *", false); } catch (InvalidOperationException) { rejected = true; }
        check(rejected, "reject wildcard and argument injection");
        var actions = new List<string>();
        bool Change(string device, bool enable)
        {
            if (device != id) throw new Exception("wrong device");
            actions.Add(enable ? "restore" : "disable");
            return true;
        }
        void Wait() => actions.Add("wait");
        var cancelled = GpuDevices.Run(id, false, () => normal, () => false, Change, Wait);
        int reads = 0;
        GpuDevices.Run(id, false, () => ++reads == 1 ? normal : new GpuDevices(Dedicated), () => true, Change, Wait);
        check(cancelled == GpuDevices.Outcome.Cancelled && reads == 2 && actions.Count == 0, "cancel or changed hardware makes no changes");
        var ok = GpuDevices.Run(id, false, () => normal, () => true, Change, Wait);
        check(ok == GpuDevices.Outcome.Restored && actions.SequenceEqual(new[] {"disable","wait","restore"}), "simulated suspend waits then restores");
        actions.Clear();
        try { GpuDevices.Run(id, false, () => normal, () => true, Change, () => throw new TimeoutException()); }
        catch (TimeoutException) { }
        check(actions.SequenceEqual(new[] {"disable","restore"}), "restore even when the reconnect window fails");
        actions.Clear();
        var failed = GpuDevices.Run(id, false, () => normal, () => true, (device, enable) => Change(device, enable) && enable, Wait);
        check(failed == GpuDevices.Outcome.Failed && actions.SequenceEqual(new[] {"disable","restore"}), "failed suspension skips waiting and attempts recovery");
        actions.Clear();
        var recovery = GpuDevices.Run(id, true, () => offline, () => true, Change, Wait);
        check(recovery == GpuDevices.Outcome.Restored && actions.SequenceEqual(new[] {"restore"}), "manual recovery never disables");
        check(GpuDevices.Run(id, false, () => normal, () => true, (_, enable) => !enable, () => {}) == GpuDevices.Outcome.CheckDevice,
            "unverified restore is reported");
    }

    internal static void Desktop(Action<bool,string> check, string output)
    {
        foreach (bool manual in new[] { false, true })
        {
            int elapsed = 0;
            using var panel = GpuDeviceDialog.Countdown(() => elapsed);
            panel.Opacity = 0;
            panel.ShowInTaskbar = false;
            panel.Show();
            Application.DoEvents();
            check(panel.Visible, "recovery dialog waits for reconnect");
            if (manual) ((Button)panel.Controls.Find("restoreNow", true)[0]).PerformClick();
            else elapsed = GpuDevices.RestoreSeconds;
            var clock = Stopwatch.StartNew();
            while (panel.Visible && clock.ElapsedMilliseconds < 2000) { Application.DoEvents(); Thread.Sleep(10); }
            check(!panel.Visible, manual ? "manual restore ends the wait" : "simulated 120s deadline ends the wait");
        }
        using var sensors = new SysFloat.Monitoring.GpuMemoryMonitor();
        var actual = DesktopGpuSnapshot.Read(sensors.GetGpuMemoryInfo());
        Console.WriteLine($"Device read only: cards={actual.Devices.Cards.Length} ready={actual.Devices.Ready} low={actual.LowPower} dedicated={actual.Used}/{actual.Reserved} shared={actual.Shared} services={actual.Remote.Count} desktop={actual.Desktop.Count}");
        check(actual.Devices.Cards.Length > 0 && actual.Used.HasValue && actual.Shared.HasValue, "read actual dedicated and shared bytes, no changes");
        foreach (var lang in new[] { UILanguage.Chinese, UILanguage.English })
        {
            UIStrings.SetLanguage(lang);
            SettingsSurface.Theme = lang == UILanguage.Chinese ? AppTheme.Light : AppTheme.Dark;
            var fixture = new DesktopGpuSnapshot { Devices = new GpuDevices(Integrated, Dedicated), LowPower = Integrated.Name,
                Reserved = 512UL << 20, Used = 374UL << 20, Shared = 1260UL << 20,
                Encoder = new EncoderRecord(new DateTime(2026,1,1,10,0,0), true, "H.264 Encoder") };
            fixture.Desktop.Add(Integrated.Name, 180UL << 20);
            fixture.Remote.Add(Integrated.Name, 32UL << 20);
            using var dialog = GpuDeviceDialog.Create(() => fixture);
            dialog.Opacity = 0;
            dialog.ShowInTaskbar = false;
            dialog.Show();
            var button = (Button)dialog.Controls.Find("gpuDeviceAction", true)[0];
            var memory = (Label)dialog.Controls.Find("adapterMemory", true)[0];
            var time = Stopwatch.StartNew();
            while (!button.Enabled && time.ElapsedMilliseconds < 3500) { Application.DoEvents(); Thread.Sleep(10); }
            check(button.Enabled && memory.Text.Contains("512 MiB") && memory.Text.Contains("374 MiB") &&
                memory.Text.Contains((1260).ToString("N0")), $"{lang} device status separates shared and dedicated memory");
            using var bitmap = new Bitmap(dialog.Width, dialog.Height);
            dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save(Path.Combine(output, $"devices-{lang}.png"), ImageFormat.Png);
            dialog.Close();
        }
    }
}

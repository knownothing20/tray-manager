using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using SysFloat.Configuration;
using SysFloat.Monitoring;
using SysFloat.UI;

internal static class MemoryCleanupChecks
{
    internal static int HoldMemory()
    {
        var memory = new byte[128 * 1024 * 1024];
        for (int i = 0; i < memory.Length; i += 4096) memory[i] = 1;
        Console.WriteLine("MEMORY_READY");
        Console.Out.Flush();
        Console.ReadLine();
        GC.KeepAlive(memory);
        return 0;
    }

    internal static void Run(Action<bool, string> check, string output, bool includeUi)
    {
        var serviceType = typeof(MemoryMonitor).Assembly.GetType("SysFloat.Monitoring.MemoryCleanupService");
        object service = Activator.CreateInstance(serviceType, true);
        var trim = serviceType.GetMethod("TrimProcess", BindingFlags.Instance | BindingFlags.NonPublic);
        using (var ownProcess = Process.GetCurrentProcess())
        {
            check(trim.Invoke(service, new object[] { ownProcess.Id, 0 }).ToString() == "Skipped",
                "memory cleanup preserves its own monitoring process");
        }
        check(trim.Invoke(service, new object[] { -1, 0 }).ToString() == "Skipped" &&
            trim.Invoke(service, new object[] { int.MaxValue, 0 }).ToString() == "Skipped",
            "memory cleanup safely skips invalid and exited process IDs");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SysFloat.Verification.exe"), "--memory-holder") {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        using (var child = Process.Start(start))
        {
            try
            {
                var ready = child.StandardOutput.ReadLineAsync();
                check(ready.Wait(30000) && ready.Result == "MEMORY_READY", "isolated memory fixture has resident allocation");
                check(trim.Invoke(service, new object[] { child.Id, child.Id }).ToString() == "Skipped",
                    "memory cleanup skips the foreground process");
                child.Refresh();
                long before = child.WorkingSet64;
                string outcome = trim.Invoke(service, new object[] { child.Id, 0 }).ToString();
                child.Refresh();
                long after = child.WorkingSet64;
                check(outcome == "Trimmed" && after < before - 32 * 1024 * 1024 && !child.HasExited,
                    $"native cleanup reduces isolated working set and preserves process ({before / 1048576.0:F1}->{after / 1048576.0:F1} MiB)");
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.StandardInput.WriteLine("exit");
                    if (!child.WaitForExit(5000)) child.Kill();
                }
            }
        }

        if (!includeUi) return;
        using (var monitor = new MonitorService())
        using (var widget = new WidgetForm(monitor, new SettingsStore(Path.Combine(output, "cleanup-menu-settings.json")),
            new AppSettings { AlwaysOnTop = false, Visible = false }))
        {
            ToolStripMenuItem item = null;
            foreach (ToolStripItem entry in widget.ContextMenuStrip.Items)
                if (entry.Tag as string == "menu.cleanMemory") item = (ToolStripMenuItem)entry;
            check(item != null, "widget context menu exposes memory cleanup");
            int requested = 0;
            widget.MemoryCleanupRequested += () => requested++;
            item.PerformClick();
            check(requested == 1, "widget cleanup action reaches the application handler event");
            UILanguage saved = UIStrings.Language;
            foreach (UILanguage language in new[] { UILanguage.Chinese, UILanguage.English })
            {
                UIStrings.SetLanguage(language);
                widget.SetMemoryCleanupBusy(true);
                item.PerformClick();
                check(!item.Enabled && requested == 1 && item.Text == UIStrings.Get("memory.cleaning"),
                    $"{language} cleanup disables repeat requests and displays its progress state");
                widget.SetMemoryCleanupBusy(false);
                check(item.Enabled && item.Text == UIStrings.Get("menu.cleanMemory"), $"{language} cleanup menu restores after completion");
                string feedback = UIStrings.Format("memory.result", 2, 3, 1, "1.00 GiB", "1.25 GiB");
                check(feedback.Contains("1.00 GiB") && feedback.Contains("1.25 GiB") && !feedback.Contains("{0}"),
                    $"{language} cleanup result shows before/after memory and process outcomes");
            }
            UIStrings.SetLanguage(saved);
        }
    }
}

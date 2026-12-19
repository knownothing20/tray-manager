using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SysFloat.Monitoring;

namespace SysFloat.Windows
{
    internal record DisplayCard(string Id, string Name, int Status)
    {
        public bool Nvidia => Id.StartsWith(@"PCI\VEN_10DE&", StringComparison.OrdinalIgnoreCase);
        public bool Alternative => Id.StartsWith(@"PCI\VEN_1002&", StringComparison.OrdinalIgnoreCase) ||
            Id.StartsWith(@"PCI\VEN_8086&", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class GpuDevices
    {
        public const int RestoreSeconds = 120;
        public const int Disabled = 22;
        public readonly DisplayCard[] Cards;
        public DisplayCard Target => Cards.Count(c => c.Nvidia) == 1 ? Cards.First(c => c.Nvidia) : null;
        public bool Ready => Target?.Status == 0 && Cards.Length == 2 && Cards.Any(c => c.Alternative && c.Status == 0);
        public bool CanRestore => Target?.Status == Disabled;
        public GpuDevices(params DisplayCard[] cards) => Cards = cards;

        // Use the built-in WMI automation interface. System.Management's netstandard
        // fallback in the bundled sensor dependencies does not implement WMI on .NET 5.
        internal static void Query(string query, Action<Dictionary<string, object>> consume)
        {
            static void Release(object value)
            {
                if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
            }
            dynamic locator = null, service = null, rows = null;
            try
            {
                locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true));
                service = locator.ConnectServer(".", @"root\cimv2");
                rows = service.ExecQuery(query);
                foreach (dynamic row in rows)
                {
                    dynamic properties = null;
                    try
                    {
                        properties = row.Properties_;
                        var fields = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        foreach (dynamic field in properties)
                        {
                            try { fields[(string)field.Name] = field.Value; }
                            finally { Release(field); }
                        }
                        consume(fields);
                    }
                    finally { Release(properties); Release(row); }
                }
            }
            finally { Release(rows); Release(service); Release(locator); }
        }

        public static GpuDevices Read()
        {
            var cards = new List<DisplayCard>();
            Query("SELECT Name,PNPDeviceID,ConfigManagerErrorCode,Present FROM Win32_PnPEntity WHERE PNPClass='Display'", row =>
            {
                var id = row["PNPDeviceID"] as string;
                if (id == null || !id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) || row["Present"] is not true) return;
                cards.Add(new DisplayCard(id, row["Name"] as string ?? "PCI Display",
                    row["ConfigManagerErrorCode"] == null ? -1 : Convert.ToInt32(row["ConfigManagerErrorCode"])));
            });
            return new GpuDevices(cards.ToArray());
        }

        // Re-resolve the exact instance in the elevated process. Never accept a device class or wildcard.
        public bool Allows(string id, bool enable) => (enable ? CanRestore : Ready) &&
            string.Equals(Target.Id, id, StringComparison.OrdinalIgnoreCase);

        internal static ProcessStartInfo Request(string id, bool enable)
        {
            if (string.IsNullOrEmpty(id) || !id.StartsWith(@"PCI\VEN_10DE&", StringComparison.OrdinalIgnoreCase) ||
                id.Any(c => !char.IsLetterOrDigit(c) && !@"\&_".Contains(c))) throw new InvalidOperationException();
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory
            };
            info.ArgumentList.Add(enable ? "/enable-device" : "/disable-device");
            info.ArgumentList.Add(id);
            return info;
        }

        internal static bool Change(string id, bool enable)
        {
            using var child = Process.Start(Request(id, enable));
            if (child == null || !child.WaitForExit(20000) || child.ExitCode != 0) return false;
            for (int i = 0; i < 8; i++)
            {
                if (Read().Cards.Any(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                    c.Status == (enable ? 0 : Disabled))) return true;
                Thread.Sleep(350);
            }
            return false;
        }

        // Used only on explicit user request. Unknown GPU activity is never reported as idle.
        internal static int? ComputeClients()
        {
            try
            {
                var cmd = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                    "--query-compute-apps=pid --format=csv,noheader,nounits")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                    WorkingDirectory = Environment.SystemDirectory
                };
                using var process = Process.Start(cmd);
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(5000) || process.ExitCode != 0 || !output.Wait(500)) return null;
                var rows = output.Result.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                if (rows.Any(r => !int.TryParse(r.Trim(), out _))) return null;
                return rows.Length;
            }
            catch { return null; }
        }

        internal enum Outcome { Cancelled, Restored, Failed, CheckDevice }

        internal static Outcome Run(string id, bool enable, Func<GpuDevices> read, Func<bool> confirm,
            Func<string, bool, bool> change, Action waitForReconnect)
        {
            if (!read().Allows(id, enable) || !confirm()) return Outcome.Cancelled;
            if (!read().Allows(id, enable)) return Outcome.Cancelled;
            if (enable) return change(id, true) ? Outcome.Restored : Outcome.CheckDevice;
            bool disabled = false, restored = false;
            try
            {
                disabled = change(id, false);
                if (disabled) waitForReconnect();
            }
            finally
            {
                // Even a timeout or exception can follow an actual hardware change.
                restored = change(id, true);
            }
            if (!restored) return Outcome.CheckDevice;
            return disabled ? Outcome.Restored : Outcome.Failed;
        }
    }

    internal sealed class DesktopGpuSnapshot
    {
        public GpuDevices Devices;
        public string LowPower;
        public ulong? Reserved, Used, Shared;
        public readonly Dictionary<string, ulong> Desktop = new();
        public readonly Dictionary<string, ulong> Remote = new();
        public EncoderRecord Encoder;

        public static DesktopGpuSnapshot Read(IReadOnlyList<GpuMemoryInfo> readings)
        {
            var data = new DesktopGpuSnapshot { Devices = GpuDevices.Read(), Encoder = EncoderRecord.Latest() };
            var gpu = new GpuUsageSnapshot();
            gpu.ReadAdapters();
            data.LowPower = gpu.LowPower;
            // DXGI's reported video budget may differ from the hardware sensor total.
            var sensor = readings?.FirstOrDefault(card => string.Equals(card.Name, data.LowPower, StringComparison.OrdinalIgnoreCase));
            if (sensor != null)
            {
                if (sensor.TotalBytes > 0) data.Reserved = sensor.TotalBytes;
                if (sensor.Available) data.Used = sensor.UsedBytes;
                if (sensor.SharedAvailable) data.Shared = sensor.SharedUsedBytes;
            }
            try
            {
                int service = 0;
                GpuDevices.Query("SELECT ProcessId FROM Win32_Service WHERE Name='TermService'",
                    row => service = Convert.ToInt32(row["ProcessId"]));
                using var me = Process.GetCurrentProcess();
                var dwm = new HashSet<int>();
                foreach (var process in Process.GetProcessesByName("dwm"))
                    using (process) { if (process.SessionId == me.SessionId) dwm.Add(process.Id); }
                using var monitor = new ProcessVramMonitor();
                monitor.ObserveAdapter = (pid, instance, bytes) =>
                {
                    if (bytes == 0 || pid <= 0 || (pid != service && !dwm.Contains(pid))) return;
                    var target = pid == service ? data.Remote : data.Desktop;
                    var luid = GpuUsageSnapshot.AdapterId(instance) ?? "?";
                    var name = gpu.Adapters.GetValueOrDefault(luid, "GPU " + luid);
                    target[name] = target.GetValueOrDefault(name) + bytes;
                };
                monitor.SetGeneration(1, true);
                monitor.ReadUsageByProcess(1);
            }
            catch { }
            return data;
        }
    }
}

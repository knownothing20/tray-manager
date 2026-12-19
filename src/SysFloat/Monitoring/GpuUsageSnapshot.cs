using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SysFloat.Windows;

namespace SysFloat.Monitoring
{
    internal sealed class GpuApp
    {
        public string Path { get; }
        public string PackageAppId { get; set; }
        public Dictionary<string, ulong> Bytes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public GpuApp(string path) => Path = path;
        public IEnumerable<string> Keys
        {
            get
            {
                yield return Path;
                if (!string.IsNullOrEmpty(PackageAppId)) yield return PackageAppId;
            }
        }
    }

    internal sealed class GpuUsageSnapshot
    {
        public readonly Dictionary<string, GpuApp> Apps = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> Adapters = new(StringComparer.OrdinalIgnoreCase);
        public string LowPower, HighPerformance;
        internal string LowPowerId, HighPerformanceId;

        internal enum Placement { Unknown, Matches, Other, Multiple }

        internal Placement Compare(GpuApp app, AppGpu preference)
        {
            string target = preference == AppGpu.PowerSaving ? LowPowerId :
                preference == AppGpu.HighPerformance ? HighPerformanceId : null;
            if (!CountersAvailable || app == null || target == null) return Placement.Unknown;
            bool found = false, other = false;
            foreach (var pair in app.Bytes)
            {
                if (pair.Value == 0) continue;
                if (!Adapters.ContainsKey(pair.Key)) return Placement.Unknown;
                if (StringComparer.OrdinalIgnoreCase.Equals(pair.Key, target)) found = true;
                else other = true;
            }
            if (found) return other ? Placement.Multiple : Placement.Matches;
            return other ? Placement.Other : Placement.Unknown;
        }
        public readonly DateTime CapturedAt = DateTime.Now;
        public bool CountersAvailable;
        public EncoderRecord Encoder;

        internal static string AdapterId(string instance)
        {
            int pos = instance.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
            if (pos < 0) return null;
            string[] parts = instance.Substring(pos + 6).Split('_');
            if (parts.Length < 2) return null;
            bool Half(string part, out uint number)
            {
                number = 0;
                return part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    uint.TryParse(part.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out number);
            }
            return Half(parts[0], out uint hi) && Half(parts[1], out uint lo) ? $"{hi:X8}{lo:X8}" : null;
        }

        public static GpuUsageSnapshot Capture()
        {
            var snapshot = new GpuUsageSnapshot();
            snapshot.ReadAdapters();
            var byPid = new Dictionary<int, GpuApp>();
            var paths = new ProcessMemoryReader();
            using (var monitor = new ProcessVramMonitor())
            {
                monitor.ObserveAdapter = (pid, instance, bytes) =>
                {
                    if (!byPid.TryGetValue(pid, out var app))
                    {
                        var path = paths.ReadIdentity(pid)?.ImagePath;
                        if (GpuPreferences.IsExecutable(path))
                        {
                            if (!snapshot.Apps.TryGetValue(path, out app))
                                snapshot.Apps[path] = app = new GpuApp(path);
                            if (app.PackageAppId == null && path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
                                app.PackageAppId = PackageId(pid);
                        }
                        byPid[pid] = app;
                    }
                    if (app == null) return;
                    var id = AdapterId(instance) ?? "?";
                    app.Bytes.TryGetValue(id, out ulong before);
                    app.Bytes[id] = before + bytes;
                };
                monitor.SetGeneration(1, true);
                snapshot.CountersAvailable = monitor.ReadUsageByProcess(1).Available;
            }
            if (!snapshot.CountersAvailable) snapshot.Apps.Clear();
            foreach (var path in GpuPreferences.SavedPaths())
                snapshot.Apps.TryAdd(path, new GpuApp(path));
            snapshot.Encoder = EncoderRecord.Latest();
            return snapshot;
        }

        private static string PackageId(int pid)
        {
            using var process = OpenProcess(0x1000, false, pid);
            if (process.IsInvalid) return null;
            var id = new StringBuilder(512);
            int size = id.Capacity;
            return GetApplicationUserModelId(process, ref size, id) == 0 && id.ToString().Contains('!')
                ? id.ToString() : null;
        }

        [DllImport("kernel32.dll")]
        private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref int length, StringBuilder id);

        // IDXGIFactory6::EnumAdapterByGpuPreference and IDXGIAdapter::GetDesc.
        // Keep the native objects local to this one snapshot, even on driver failure.
        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Enumerate(IntPtr factory, uint index, uint preference, ref Guid iid, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Describe(IntPtr adapter, out AdapterDescription desc);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AdapterDescription
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
            public uint VendorId, DeviceId, SubsystemId, Revision;
            public UIntPtr Video, System, Shared;
            public ulong Luid;
        }
        private static T Method<T>(IntPtr unknown, int index) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(unknown), index * IntPtr.Size));

        internal void ReadAdapters()
        {
            var factoryId = new Guid("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
            var adapterId = new Guid("29038f61-3839-4626-91fd-086879011a05");
            IntPtr factory = IntPtr.Zero;
            try
            {
                if (CreateDXGIFactory1(ref factoryId, out factory) < 0) return;
                var enumerate = Method<Enumerate>(factory, 29);
                for (uint preference = 0; preference <= 2; preference++)
                {
                    for (uint i = 0; i < (preference == 0 ? 32 : 1); i++)
                    {
                        if (enumerate(factory, i, preference, ref adapterId, out var adapter) < 0) break;
                        try
                        {
                            if (Method<Describe>(adapter, 8)(adapter, out var d) < 0) continue;
                            var id = d.Luid.ToString("X16");
                            Adapters[id] = d.Name;
                            if (preference == 1) { LowPower = d.Name; LowPowerId = id; }
                            if (preference == 2) { HighPerformance = d.Name; HighPerformanceId = id; }
                        }
                        finally { Marshal.Release(adapter); }
                    }
                }
            }
            catch (ExternalException) { }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            finally { if (factory != IntPtr.Zero) Marshal.Release(factory); }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;
using SysFloat.Monitoring;

namespace SysFloat.Windows
{
    internal enum AppGpu { Default, PowerSaving, HighPerformance, Unknown }
    internal enum RdpMode { Default, Hardware, Software, Unknown }

    internal static class GpuPreferences
    {
        internal const string SubKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
        private const string Prefix = "GpuPreference=";

        internal static bool IsExecutable(string path) => !string.IsNullOrWhiteSpace(path) &&
            path.Length > 3 && path[1] == ':' && Path.IsPathFullyQualified(path) &&
            path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

        internal static string[] SavedPaths()
        {
            using var key = Registry.CurrentUser.OpenSubKey(SubKey);
            return key?.GetValueNames().Where(IsExecutable).ToArray() ?? Array.Empty<string>();
        }

        internal static AppGpu Parse(string value)
        {
            var fields = (value ?? "").Split(';').Where(s => s.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Substring(Prefix.Length)).Distinct().ToArray();
            if (fields.Length == 0) return AppGpu.Default;
            if (fields.Length != 1) return AppGpu.Unknown;
            return fields[0] switch { "0" => AppGpu.Default, "1" => AppGpu.PowerSaving,
                "2" => AppGpu.HighPerformance, _ => AppGpu.Unknown };
        }

        internal static string Merge(string value, AppGpu mode)
        {
            if (mode < AppGpu.Default || mode > AppGpu.HighPerformance) throw new ArgumentOutOfRangeException(nameof(mode));
            var parts = (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Where(s => !s.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            if (mode != AppGpu.Default) parts.Add(Prefix + (int)mode);
            return parts.Count == 0 ? null : string.Join(";", parts) + ";";
        }

        private static string Read(RegistryKey key, string name)
        {
            var value = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value != null && key.GetValueKind(name) != RegistryValueKind.String)
                throw new InvalidDataException();
            return (string)value;
        }

        internal static AppGpu Current(GpuApp app)
        {
            using var key = Registry.CurrentUser.OpenSubKey(SubKey);
            var values = app.Keys.Select(name => Parse(Read(key, name))).Where(m => m != AppGpu.Default)
                .Distinct().ToArray();
            return values.Length > 1 ? AppGpu.Unknown : values.FirstOrDefault();
        }

        internal static void Save(GpuApp app, AppGpu mode)
        {
            using var key = Registry.CurrentUser.CreateSubKey(SubKey);
            Update(key, app, mode);
        }

        internal static void Update(RegistryKey key, GpuApp app, AppGpu mode)
        {
            if (!IsExecutable(app.Path)) throw new ArgumentException(nameof(app));
            var changes = app.Keys.Select(name => (Name: name, Before: Read(key, name)))
                .Select(c => (c.Name, c.Before, After: Merge(c.Before, mode))).Where(c => c.Before != c.After).ToList();
            void Set(string name, string value)
            {
                if (value == null) key.DeleteValue(name, false);
                else key.SetValue(name, value, RegistryValueKind.String);
            }
            int done = 0;
            try
            {
                foreach (var c in changes)
                {
                    if (Read(key, c.Name) != c.Before) throw new IOException();
                    Set(c.Name, c.After);
                    done++;
                    if (Read(key, c.Name) != c.After) throw new IOException();
                }
            }
            catch
            {
                foreach (var c in changes.Take(done).Reverse())
                    if (Read(key, c.Name) == c.After) Set(c.Name, c.Before);
                throw;
            }
        }
    }

    internal sealed record EncoderRecord(DateTime Time, bool Hardware, string Name)
    {
        internal static EncoderRecord Parse(DateTime? time, string enabled, string name)
        {
            if (time == null || (enabled != "1" && enabled != "0")) return null;
            return new EncoderRecord(time.Value, enabled == "1", name?.Trim() ?? "");
        }

        internal static EncoderRecord Latest()
        {
            const string log = "Microsoft-Windows-RemoteDesktopServices-RdpCoreTS/Operational";
            try
            {
                // The last machine-wide encoder record may predate the current session.
                var query = new EventLogQuery(log, PathType.LogName, "*[System[EventID=170]]") { ReverseDirection = true };
                using var reader = new EventLogReader(query) { BatchSize = 1 };
                using var entry = reader.ReadEvent();
                var data = entry?.Properties;
                if (data == null || data.Count < 2) return null;
                return Parse(entry.TimeCreated, data[0].Value?.ToString(), data[1].Value?.ToString());
            }
            catch (EventLogException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }
        }
    }

    internal static class RemoteEncoding
    {
        private const string Policy = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
        private const string Name = "AVCHardwareEncodePreferred";

        internal static RdpMode Current()
        {
            using var key = Registry.LocalMachine.OpenSubKey(Policy);
            return key?.GetValue(Name) switch
            {
                null => RdpMode.Default, 1 => RdpMode.Hardware, 0 => RdpMode.Software, _ => RdpMode.Unknown
            };
        }

        internal static ProcessStartInfo Request(RdpMode mode)
        {
            string target = " \"HKLM\\" + Policy + "\" /v " + Name;
            string args = mode switch
            {
                RdpMode.Default => "delete" + target,
                RdpMode.Hardware => "add" + target + " /t REG_DWORD /d 1",
                RdpMode.Software => "add" + target + " /t REG_DWORD /d 0",
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
            // Only elevate the fixed policy operation, never the tray or a command shell.
            return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe"), args + " /f /reg:64")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Environment.SystemDirectory
            };
        }

        internal static async Task ApplyAsync(RdpMode mode)
        {
            if (mode == Current()) return;
            using var child = Process.Start(Request(mode)) ?? throw new IOException();
            await child.WaitForExitAsync();
            if (child.ExitCode != 0 || Current() != mode) throw new IOException();
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SysFloat.Windows;

namespace SysFloat.Configuration
{
    internal static class Migration
    {
        public const string DefaultRules = "[General]\r\n\r\n; [Example]\r\n; Enabled=0\r\n; Exe=Example.exe\r\n; HideOnLaunch=0\r\n; HideWhenMinimized=1\r\n";
        public static AppSettings ParseMonitor(string content)
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.EnumerateObject().Any(p => p.Name is "layout" or "samplingIntervalSeconds" or "scalePercent"))
                throw new ArgumentException("Invalid SysFloat settings");
            var settings = JsonSerializer.Deserialize<AppSettings>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new ArgumentException("Invalid SysFloat settings");
            settings.Normalize();
            return settings;
        }

        public static string[] ReadRules(string content)
        {
            var ini = IniFile.Parse(content);
            var rules = ini.SectionNames.Where(s => !s.Equals("General", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (rules.Length == 0) throw new ArgumentException("No window rule sections");
            return rules;
        }

        public static bool WriteNew(string path, string content)
        {
            if (File.Exists(path)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, content);
                File.Move(temp, path);
                return true;
            }
            catch (IOException) when (File.Exists(path)) { return false; }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}

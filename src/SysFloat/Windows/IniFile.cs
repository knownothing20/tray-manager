using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

internal sealed class IniFile
{
    private readonly Dictionary<string, Dictionary<string, string>> sections =
        new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> SectionNames { get { return sections.Keys; } }

    public static IniFile Load(string path)
    {
        return Parse(File.ReadAllText(path, Encoding.UTF8));
    }

    public static IniFile Parse(string text)
    {
        var ini = new IniFile();
        var current = "";
        foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#"))
                continue;

            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                current = line.Substring(1, line.Length - 2).Trim();
                if (!ini.sections.ContainsKey(current))
                    ini.sections[current] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            var pos = line.IndexOf('=');
            if (pos <= 0 || current.Length == 0)
                continue;

            ini.sections[current][line.Substring(0, pos).Trim()] = line.Substring(pos + 1).Trim();
        }
        return ini;
    }

    public string Get(string section, string key, string defaultValue)
    {
        Dictionary<string, string> values;
        string value;
        return sections.TryGetValue(section, out values) && values.TryGetValue(key, out value) ? value : defaultValue;
    }

    public bool GetBool(string section, string key, bool defaultValue)
    {
        var value = Get(section, key, defaultValue ? "1" : "0").Trim().ToLowerInvariant();
        return value == "1" || value == "true" || value == "yes" || value == "on";
    }

    public int GetInt(string section, string key, int defaultValue)
    {
        int value;
        return int.TryParse(Get(section, key, defaultValue.ToString()), out value) ? value : defaultValue;
    }
}

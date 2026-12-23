using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SysFloat
{
    internal static class ReleaseCheck
    {
        private const string ReleasesApi = "https://api.github.com/repos/knownothing20/tray-manager/releases?per_page=30";
        internal const string ReleasePage = "https://github.com/knownothing20/tray-manager/releases/tag/v";
        internal static readonly Version Current = new(typeof(ReleaseCheck).Assembly.GetName().Version.ToString(3));

        private static readonly HttpClient Client = new()
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 2 * 1024 * 1024,
            DefaultRequestHeaders = { { "User-Agent", "tray-manager/" + Current } }
        };

        internal static async Task<Version> LatestAsync()
        {
            var json = await Client.GetStringAsync(ReleasesApi).ConfigureAwait(false);
            return LatestPackage(json);
        }

        // The project publishes numbered previews as well as stable releases.
        internal static Version LatestPackage(string json)
        {
            using var document = JsonDocument.Parse(json);
            Version latest = null;
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.GetProperty("draft").GetBoolean() ||
                    release.GetProperty("published_at").ValueKind != JsonValueKind.String) continue;
                string tag = release.GetProperty("tag_name").GetString();
                if (tag == null || !Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") ||
                    !Version.TryParse(tag.Substring(1), out var version) || tag != "v" + version) continue;
                if (latest != null && version <= latest) continue;
                if (release.GetProperty("assets").EnumerateArray().Any(asset =>
                    asset.GetProperty("name").GetString() == "tray-manager-win-x64.zip" &&
                    asset.GetProperty("state").GetString() == "uploaded"))
                    latest = version;
            }
            return latest ?? throw new JsonException("No published Windows package found.");
        }
    }
}

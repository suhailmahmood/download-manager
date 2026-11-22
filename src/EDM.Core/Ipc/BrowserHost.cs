using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace EDM.Ipc;

/// <summary>
/// Registers <c>edm.exe</c> as the native messaging host the browser extension talks to. Each browser finds the host
/// through a registry key under HKCU that points at a host manifest in <see cref="AppConfig.Dir"/>; the manifest
/// names the exe and the extensions allowed to start it. Chrome and Edge share one manifest (allowed_origins);
/// Firefox needs its own (allowed_extensions).
/// </summary>
public static class BrowserHost
{
    /// <summary>The id of the EDM extension in Chrome and Edge, fixed by the "key" in extension/manifest.json.</summary>
    public const string ChromeId = "hhjchgppegejfafhoeokdehlblmgdcch";
    /// <summary>The id of the EDM add-on in Firefox (browser_specific_settings in extension/manifest.firefox.json).</summary>
    public const string FirefoxId = "edm@easy-download-manager";

    public static readonly string HostName = "edm_host" + (Instance.Name.Length == 0 ? "" : "_" + Instance.Name);
    static readonly string[] ChromiumRegKeys =
    {
        @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
    };
    static readonly string FirefoxRegKey = @"Software\Mozilla\NativeMessagingHosts\" + HostName;

    public static string ChromiumManifestPath => Path.Combine(AppConfig.Dir, HostName + ".json");
    public static string FirefoxManifestPath => Path.Combine(AppConfig.Dir, HostName + "_firefox.json");

    public static bool IsChromeId(string id) => Regex.IsMatch(id, "^[a-p]{32}$");
    /// <summary>Add-on ids are an email-like "name@domain" or a "{uuid}".</summary>
    public static bool IsFirefoxId(string id) => Regex.IsMatch(id, @"^([\w.+-]+@[\w.-]+|\{[0-9a-fA-F-]{36}\})$");

    /// <summary>
    /// The <c>edm.exe</c> that belongs to the running program: the running exe itself when it is edm.exe, else edm.exe
    /// beside it (the GUI and the CLI are published to one folder). Null when none exists.
    /// </summary>
    public static string? FindCli()
    {
        var self = Environment.ProcessPath;
        if (self != null && Path.GetFileName(self).Equals("edm.exe", StringComparison.OrdinalIgnoreCase)) return self;
        var beside = Path.Combine(AppContext.BaseDirectory, "edm.exe");
        if (File.Exists(beside)) return Path.GetFullPath(beside);
        return null;
    }

    /// <summary>Whether each browser family reaches <paramref name="exe"/>: its registry key, manifest and exe path all line up.</summary>
    public static (bool Chromium, bool Firefox) Status(string exe) =>
        (ChromiumRegKeys.All(k => Points(k, ChromiumManifestPath, exe)), Points(FirefoxRegKey, FirefoxManifestPath, exe));

    static bool Points(string regKey, string manifest, string exe)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(regKey);
            if (k?.GetValue("") is not string m || !string.Equals(Path.GetFullPath(m), manifest, StringComparison.OrdinalIgnoreCase)) return false;
            var path = JsonNode.Parse(File.ReadAllText(manifest))?["path"]?.GetValue<string>();
            return path != null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase) && File.Exists(path);
        }
        catch { return false; }
    }

    /// <summary>Points the given browsers at <paramref name="exe"/>. A null id leaves that browser family as it is.</summary>
    public static void Register(string exe, string? chromeId, string? firefoxId)
    {
        if (chromeId != null && !IsChromeId(chromeId)) throw new ArgumentException("bad extension id");
        if (firefoxId != null && !IsFirefoxId(firefoxId)) throw new ArgumentException("bad firefox add-on id");
        Directory.CreateDirectory(AppConfig.Dir);
        if (chromeId != null)
        {
            WriteManifest(ChromiumManifestPath, exe, "allowed_origins", $"chrome-extension://{chromeId}/");
            foreach (var k in ChromiumRegKeys) { using var key = Registry.CurrentUser.CreateSubKey(k); key.SetValue("", ChromiumManifestPath); }
        }
        if (firefoxId != null)
        {
            WriteManifest(FirefoxManifestPath, exe, "allowed_extensions", firefoxId);
            using var key = Registry.CurrentUser.CreateSubKey(FirefoxRegKey);
            key.SetValue("", FirefoxManifestPath);
        }
    }

    /// <summary>
    /// Registers <paramref name="exe"/> for each browser family whose registration is missing or names an exe that no longer
    /// exists. A working registration of another EDM copy is left alone. Returns whether anything was written.
    /// </summary>
    public static bool RegisterIfBroken(string exe)
    {
        bool chromium = ChromiumRegKeys.Any(k => !Works(k)), firefox = !Works(FirefoxRegKey);
        if (chromium || firefox) Register(exe, chromium ? ChromeId : null, firefox ? FirefoxId : null);
        return chromium || firefox;
    }

    static bool Works(string regKey)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(regKey);
            if (k?.GetValue("") is not string m || !File.Exists(m)) return false;
            var path = JsonNode.Parse(File.ReadAllText(m))?["path"]?.GetValue<string>();
            return path != null && File.Exists(path);
        }
        catch { return false; }
    }

    public static void Unregister()
    {
        foreach (var k in ChromiumRegKeys.Append(FirefoxRegKey)) Registry.CurrentUser.DeleteSubKeyTree(k, throwOnMissingSubKey: false);
        foreach (var f in new[] { ChromiumManifestPath, FirefoxManifestPath }) try { File.Delete(f); } catch { }
    }

    static void WriteManifest(string path, string exe, string allowedKey, string allowedValue) =>
        File.WriteAllText(path, new JsonObject
        {
            ["name"] = HostName,
            ["description"] = "Easy Download Manager",
            ["path"] = exe,
            ["type"] = "stdio",
            [allowedKey] = new JsonArray(allowedValue),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
}

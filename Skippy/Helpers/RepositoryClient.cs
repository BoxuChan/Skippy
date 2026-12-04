using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

using ECommons.DalamudServices;
using ECommons.Reflection;

namespace Skippy.Helpers;

internal enum InstallSource {
    None,
    GitHub,
    Punish,
    Dalamud
}

internal sealed class RepositoryEntry {
    public string Name { get; set; } = string.Empty;
    public string InternalName { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string? AssemblyVersion { get; set; }
    public string? Punchline { get; set; }
    public string? Description { get; set; }
    public string? RepoUrl { get; set; }
    public string? IconUrl { get; set; }
    public int? DownloadCount { get; set; }
    public bool? IsHide { get; set; }
    public int? PunishDownloadCount { get; set; }
    public int? OfficialDownloadCount { get; set; }
    public string? OfficialIconUrl { get; set; }
}

internal sealed class RepositoryClient : IDisposable {
    internal const string repoURL = "https://raw.githubusercontent.com/BoxuChan/Hako/main/repo.json";
    internal const string punishURL = "https://puni.sh/api/repository/boxu";
    private const string dalamudURL = "https://kamori.goats.dev/Plugin/PluginMaster";

    private static readonly TimeSpan cacheDuration = TimeSpan.FromMinutes(10);

    private static readonly HttpClient http = new() {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private static readonly JsonSerializerOptions repoOptions = new() {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new LenientBoolConverter() }
    };

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ITextureProvider _textureProvider;

    internal readonly object SyncRoot = new();
    internal List<RepositoryEntry> Entries = new();

    private DateTime _lastFetchedAt = DateTime.MinValue;
    internal bool IsFetching;

    internal string? ErrorMessage;

    private readonly Dictionary<string, IDalamudTextureWrap> _iconCache = new();
    private readonly HashSet<string> _iconsLoading = new();
    private readonly HashSet<string> _failedIcons = new();
    internal readonly HashSet<string> Installing = new(StringComparer.OrdinalIgnoreCase);

    internal sealed class LenientBoolConverter : JsonConverter<bool?> {
        public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
            switch (reader.TokenType) {
                case JsonTokenType.True:
                    return true;

                case JsonTokenType.False:
                    return false;

                case JsonTokenType.String:
                    return bool.TryParse(reader.GetString(), out var parsed) ? parsed : null;

                case JsonTokenType.Number:
                    return reader.TryGetInt32(out var number) ? number != 0 : null;

                default:
                    reader.Skip();
                    return null;
            }
        }

        public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options) {
            if (value.HasValue) {
                writer.WriteBooleanValue(value.Value);
            } else {
                writer.WriteNullValue();
            }
        }
    }

    internal RepositoryClient(IDalamudPluginInterface pluginInterface, ITextureProvider texture) {
        _pluginInterface = pluginInterface;
        _textureProvider = texture;
    }

    internal static string GetPluginMatch(RepositoryEntry entry) {
        if (!string.IsNullOrWhiteSpace(entry.InternalName)) {
            return entry.InternalName.Trim();
        }

        return entry.Name.Trim();
    }

    internal static bool IsDevPlugin(object plugin) {
        var type = plugin.GetType();
        var isDevProp = type.GetProperty("IsDev");
        if (isDevProp?.PropertyType == typeof(bool) && (bool)(isDevProp.GetValue(plugin) ?? false)) {
            return true;
        }

        return type.Name.Contains("Dev", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetInstalledFromURL(object plugin) {
        string[] directNames = ["InstalledFromUrl", "RepositoryUrl", "RepoUrl", "SourceUrl"];
        foreach (var name in directNames) {
            if (plugin.GetFoP(name) is string direct && !string.IsNullOrWhiteSpace(direct)) {
                return direct.Trim();
            }
        }

        string[] manifestNames = ["EffectiveManifest", "Manifest", "CurrentManifest"];
        foreach (var manifestName in manifestNames) {
            var manifest = plugin.GetFoP(manifestName);
            if (manifest == null) {
                continue;
            }

            foreach (var name in directNames) {
                if (manifest.GetFoP(name) is string nested && !string.IsNullOrWhiteSpace(nested)) {
                    return nested.Trim();
                }
            }
        }

        return null;
    }

    private static bool IsGitHubURL(string? url) {
        if (string.IsNullOrWhiteSpace(url)) {
            return false;
        }

        return url.Contains("github.com", StringComparison.OrdinalIgnoreCase) || url.Contains("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static InstallSource GetDetectedRepoSource(RepositoryEntry entry) {
        if (entry.PunishDownloadCount.HasValue && entry.PunishDownloadCount.Value > 0) {
            return InstallSource.Punish;
        }

        if (IsGitHubURL(entry.RepoUrl) || IsGitHubURL(entry.IconUrl) || IsGitHubURL(entry.OfficialIconUrl)) {
            return InstallSource.GitHub;
        }

        return InstallSource.Dalamud;
    }

    internal static InstallSource GetInstalledRepoSource(RepositoryEntry entry, IReadOnlyList<IExposedPlugin> matchingInstalled) {
        var prioritized = matchingInstalled.OrderByDescending(plugin => plugin.IsLoaded).FirstOrDefault();

        if (prioritized == null) {
            return GetDetectedRepoSource(entry);
        }

        if (IsDevPlugin(prioritized)) {
            return InstallSource.Dalamud;
        }

        var repoUrl = GetInstalledFromURL(prioritized);
        if (string.IsNullOrWhiteSpace(repoUrl)) {
            return InstallSource.Dalamud;
        }

        if (repoUrl.Contains("puni.sh", StringComparison.OrdinalIgnoreCase)) {
            return InstallSource.Punish;
        }

        if (IsGitHubURL(repoUrl)) {
            return InstallSource.GitHub;
        }

        return InstallSource.Dalamud;
    }

    private static async Task<string?> TryFetchManifestAsync(string url, string label) {
        try {
            return await http.GetStringAsync(url).ConfigureAwait(false);
        } catch {
            return null;
        }
    }

    private static Dictionary<string, (int? Downloads, string? IconUrl)> ParseExternalManifest(string? json) {
        var result = new Dictionary<string, (int? Downloads, string? IconUrl)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) {
            return result;
        }

        try {
            using var document = JsonDocument.Parse(json);
            JsonElement arrayElem = default;

            if (document.RootElement.ValueKind == JsonValueKind.Array) {
                arrayElem = document.RootElement;
            } else if (document.RootElement.ValueKind == JsonValueKind.Object) {
                foreach (var prop in document.RootElement.EnumerateObject()) {
                    if (prop.Value.ValueKind == JsonValueKind.Array) {
                        arrayElem = prop.Value;
                        break;
                    }
                }
            }

            if (arrayElem.ValueKind != JsonValueKind.Array) {
                return result;
            }

            foreach (var item in arrayElem.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.Object) {
                    continue;
                }

                string? internalName = null;
                string? name = null;
                int? downloads = null;
                string? iconUrl = null;

                foreach (var prop in item.EnumerateObject()) {
                    switch (prop.Name.ToLowerInvariant()) {
                        case "internalname":
                            internalName = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
                            break;

                        case "name":
                            name = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
                            break;

                        case "downloadcount":
                            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var downloadCount)) {
                                downloads = downloadCount;
                            }
                            break;

                        case "iconurl":
                        case "icon":
                            if (prop.Value.ValueKind == JsonValueKind.String) {
                                iconUrl = prop.Value.GetString();
                            }
                            break;
                    }
                }

                var key = !string.IsNullOrWhiteSpace(internalName) ? internalName!.Trim() : name?.Trim();
                if (!string.IsNullOrEmpty(key)) {
                    result[key!] = (downloads, iconUrl);
                }
            }
        } catch { }

        return result;
    }

    private static IEnumerable<string> GetGitHubIconCandidates(RepositoryEntry entry) {
        if (string.IsNullOrWhiteSpace(entry.RepoUrl)) {
            yield break;
        }

        if (!Uri.TryCreate(entry.RepoUrl.Trim(), UriKind.Absolute, out var uri)) {
            yield break;
        }

        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)) {
            yield break;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) {
            yield break;
        }

        var owner = segments[0];
        var repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? segments[1][..^4] : segments[1];

        yield return $"https://raw.githubusercontent.com/{owner}/{repo}/main/images/icon.png";
        yield return $"https://raw.githubusercontent.com/{owner}/{repo}/master/images/icon.png";
    }

    internal void EnsureRepoLoaded(bool force = false) {
        lock (SyncRoot) {
            if (IsFetching) {
                return;
            }

            var expired = (DateTime.UtcNow - _lastFetchedAt) > cacheDuration;
            if (!force && _lastFetchedAt != DateTime.MinValue && !expired) {
                return;
            }

            IsFetching = true;
            ErrorMessage = null;
        }

        if (force) {
            lock (_failedIcons) {
                _failedIcons.Clear();
            }
        }

        _ = Task.Run(async () => {
            try {
                var mainTask = http.GetStringAsync(repoURL);
                var punishTask = TryFetchManifestAsync(punishURL, "Puni.sh");
                var dalamudTask = TryFetchManifestAsync(dalamudURL, "Official Dalamud");

                await Task.WhenAll(new Task[] { mainTask, punishTask, dalamudTask }).ConfigureAwait(false);

                var mainJson = await mainTask.ConfigureAwait(false);
                var punishJson = await punishTask.ConfigureAwait(false);
                var dalamudJson = await dalamudTask.ConfigureAwait(false);

                var parsed = JsonSerializer.Deserialize<List<RepositoryEntry>>(mainJson, repoOptions) ?? new List<RepositoryEntry>();
                var punishByKey = ParseExternalManifest(punishJson);
                var dalamudByKey = ParseExternalManifest(dalamudJson);

                var visible = parsed.Where(manifestEntry => !string.IsNullOrWhiteSpace(manifestEntry.Name) && manifestEntry.IsHide != true).ToList();

                foreach (var entry in visible) {
                    var key = GetPluginMatch(entry);
                    if (string.IsNullOrEmpty(key)) {
                        continue;
                    }

                    if (punishByKey.TryGetValue(key, out var punishData)) {
                        entry.PunishDownloadCount = punishData.Downloads;
                    }

                    if (dalamudByKey.TryGetValue(key, out var dalamudData)) {
                        entry.OfficialDownloadCount = dalamudData.Downloads;
                        entry.OfficialIconUrl = dalamudData.IconUrl;
                    }
                }

                lock (SyncRoot) {
                    Entries = visible;
                    _lastFetchedAt = DateTime.UtcNow;
                    ErrorMessage = null;
                }
            } catch (Exception e) {
                lock (SyncRoot) {
                    ErrorMessage = e.Message;
                    _lastFetchedAt = DateTime.UtcNow;
                }
            } finally {
                lock (SyncRoot) {
                    IsFetching = false;
                }
            }
        });
    }

    internal void ToggleInstaller(string? searchText) {
        if (string.IsNullOrWhiteSpace(searchText)) {
            Svc.Commands.ProcessCommand("/xlplugins");
        } else if (!_pluginInterface.OpenPluginInstallerTo(PluginInstallerOpenKind.AllPlugins, searchText)) {
            Svc.Commands.ProcessCommand("/xlplugins");
        }
    }

    internal void ToggleSettings() {
        Svc.Commands.ProcessCommand("/xlsettings");
    }

    internal async Task InstallPluginWithFallback(RepositoryEntry entry) {
        var matchKey = GetPluginMatch(entry);
        if (string.IsNullOrEmpty(matchKey)) {
            return;
        }

        if (!Installing.Add(matchKey)) {
            return;
        }

        try {
            if (!await TryInstallViaDalamud(repoURL, entry).ConfigureAwait(false)) {
                ToggleInstaller(entry.Name);
            }
        }
        catch (Exception e) {
            Svc.Log.Warning(e, $"[Skippy] Repository: Couldn't install {entry.Name} directly.");
            ToggleInstaller(entry.Name);
        }
        finally {
            Installing.Remove(matchKey);
        }
    }

    private async Task<bool> TryInstallViaDalamud(string repoUrl, RepositoryEntry entry) {
        var plugins = await DalamudReflector.GetPluginMaster(repoUrl).ConfigureAwait(false);
        if (plugins == null || plugins.Count == 0) {
            Svc.Log.Warning($"[Skippy] Repository: No plugin manifests were returned from {repoUrl}.");
            return false;
        }

        object? manifest = plugins.FirstOrDefault(candidate => {
            var candInternal = (string?)candidate.GetFoP("InternalName");
            var candName = (string?)candidate.GetFoP("Name");
            return (!string.IsNullOrWhiteSpace(entry.InternalName) && string.Equals(candInternal, entry.InternalName, StringComparison.OrdinalIgnoreCase)) || (!string.IsNullOrWhiteSpace(entry.Name) && string.Equals(candName, entry.Name, StringComparison.OrdinalIgnoreCase));
        });

        if (manifest == null) {
            Svc.Log.Warning($"[Skippy] Repository: {entry.Name} ({entry.InternalName}) was not found in {repoUrl}.");
            return false;
        }

        if (!DalamudReflector.HasRepo(repoUrl)) {
            DalamudReflector.AddRepo(repoUrl, enabled: true);
        }

        DalamudReflector.SaveDalamudConfig();
        DalamudReflector.ReloadPluginMasters();

        object pluginManager = DalamudReflector.GetPluginManager();
        MethodInfo? installMethod = pluginManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(method => method.Name == "InstallPluginAsync").OrderBy(method => method.GetParameters().Length).FirstOrDefault();
        if (installMethod == null) {
            Svc.Log.Warning("[Skippy] Repository: PluginManager.InstallPluginAsync was not found.");
            return false;
        }

        object?[] args = BindInstallArguments(installMethod, manifest);
        if (installMethod.Invoke(pluginManager, args) is not Task installTask) {
            Svc.Log.Warning("[Skippy] Repository: InstallPluginAsync did not return a Task.");
            return false;
        }

        await installTask.ConfigureAwait(false);
        object? localPlugin = installTask.GetFoP("Result");

        return localPlugin != null && (bool)(localPlugin.GetFoP("IsLoaded") ?? false);
    }

    private static object?[] BindInstallArguments(MethodInfo installMethod, object manifest) {
        ParameterInfo[] parameters = installMethod.GetParameters();
        var args = new object?[parameters.Length];

        for (int i = 0; i < parameters.Length; i++) {
            args[i] = parameters[i].Name switch {
                "repoManifest" => manifest,
                "useTesting" => false,
                "reason" => PluginLoadReason.Installer,
                _ => parameters[i].HasDefaultValue ? parameters[i].DefaultValue : parameters[i].ParameterType.IsValueType ? Activator.CreateInstance(parameters[i].ParameterType) : null
            };
        }

        return args;
    }

    internal static bool TryOpenExposedPluginUI(IExposedPlugin plugin, bool useMainUI) {
        try {
            if (useMainUI) {
                if (plugin.HasMainUi) {
                    plugin.OpenMainUi();
                    return true;
                }

                if (plugin.HasConfigUi) {
                    plugin.OpenConfigUi();
                    return true;
                }
            } else {
                if (plugin.HasConfigUi) {
                    plugin.OpenConfigUi();
                    return true;
                }

                if (plugin.HasMainUi) {
                    plugin.OpenMainUi();
                    return true;
                }
            }
        } catch (Exception e) {
            Svc.Log.Warning(e, $"[Skippy] Repository: Couldn't open the window of {plugin.InternalName}.");
        }

        return false;
    }

    internal IDalamudTextureWrap? GetRepoIconWrap(string? iconUrl) {
        if (string.IsNullOrWhiteSpace(iconUrl)) {
            return null;
        }

        lock (_iconCache) {
            if (_iconCache.TryGetValue(iconUrl, out var cached)) {
                return cached;
            }
        }

        lock (_failedIcons) {
            if (_failedIcons.Contains(iconUrl)) {
                return null;
            }
        }

        bool shouldStart;
        lock (_iconsLoading) {
            shouldStart = _iconsLoading.Add(iconUrl);
        }

        if (shouldStart) {
            _ = Task.Run(async () => {
                try {
                    var bytes = await http.GetByteArrayAsync(iconUrl).ConfigureAwait(false);
                    var wrap = await _textureProvider.CreateFromImageAsync(bytes).ConfigureAwait(false);
                    lock (_iconCache) {
                        _iconCache[iconUrl] = wrap;
                    }
                } catch {
                    lock (_failedIcons) {
                        _failedIcons.Add(iconUrl);
                    }
                } finally {
                    lock (_iconsLoading) {
                        _iconsLoading.Remove(iconUrl);
                    }
                }
            });
        }

        return null;
    }

    private bool IsIconFailed(string? url) {
        if (string.IsNullOrWhiteSpace(url)) {
            return true;
        }

        lock (_failedIcons) {
            return _failedIcons.Contains(url);
        }
    }

    internal bool IsIconLoading(string? url) {
        if (string.IsNullOrWhiteSpace(url)) {
            return false;
        }

        lock (_iconsLoading) {
            return _iconsLoading.Contains(url);
        }
    }

    internal IDalamudTextureWrap? ResolveGitHubIconWrap(RepositoryEntry entry) {
        foreach (var candidate in GetGitHubIconCandidates(entry)) {
            var wrap = GetRepoIconWrap(candidate);
            if (wrap != null) {
                return wrap;
            }

            if (!IsIconFailed(candidate)) {
                return null;
            }
        }

        return null;
    }

    public void Dispose() {
        lock (_iconCache) {
            foreach (var wrap in _iconCache.Values) {
                wrap.Dispose();
            }

            _iconCache.Clear();
        }
    }
}

using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Runtime.InteropServices;
using Bevdox.Models;
using Boxboard.Models;

namespace Boxboard.Services;

public sealed record WindowsAppAccount(string UserName, Guid TenantId, Guid ResourceId = default);

public static class WindowsAppPinnedConnections
{
    private static readonly HashSet<string> AllowedParameters =
        new(["environment", "resourceid", "source", "username", "version"],
            StringComparer.OrdinalIgnoreCase);

    public static Uri ValidateUri(string? link)
    {
        const string invalid = "The imported Windows App link is invalid; no client was launched.";
        if (link is null || link.Length > 2048 ||
            !link.StartsWith("ms-cloudpc:connect?", StringComparison.OrdinalIgnoreCase) ||
            link.Any(char.IsControl) || !Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
            !uri.IsWellFormedOriginalString() || uri.Fragment.Length != 0)
            throw new InvalidDataException(invalid);

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in uri.Query.TrimStart('?').Split('&'))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0 || separator == pair.Length - 1 ||
                pair.AsSpan().Contains('%') && HasInvalidEscape(pair))
                throw new InvalidDataException(invalid);
            var key = Uri.UnescapeDataString(pair[..separator]);
            var value = Uri.UnescapeDataString(pair[(separator + 1)..]);
            if (!AllowedParameters.Contains(key) || !parameters.TryAdd(key, value) ||
                value.Any(char.IsControl) || value.Length > 256)
                throw new InvalidDataException(invalid);
        }
        if (parameters.Count != AllowedParameters.Count ||
            !Guid.TryParseExact(parameters["resourceid"], "D", out var resourceId) || resourceId == Guid.Empty ||
            !IsUserName(parameters["username"]) ||
            parameters["source"] != "PinToDesktop" ||
            new[] { "environment", "source", "version" }
                .Any(key => !IsSimpleValue(parameters[key])))
            throw new InvalidDataException(invalid);
        return uri;
    }

    public static Uri ValidateForAccount(string link, WindowsAppAccount account)
    {
        var uri = ValidateUri(link);
        var parameters = ParseParameters(uri);
        if (!string.Equals(parameters["username"], account.UserName, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(parameters["resourceid"], out var resourceId) || resourceId != account.ResourceId)
            throw new InvalidDataException("The Windows App link does not match the saved device's Windows App identity.");
        return uri;
    }

    public static Guid DeviceId(string link) =>
        Guid.Parse(ParseParameters(ValidateUri(link))["resourceid"]);

    public static string ReadDesktopShortcut(string machineName) =>
        ReadDesktopShortcut(machineName, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            path =>
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application")
                    ?? throw new InvalidDataException("Windows Shell integration is unavailable.");
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic? folder = shell.NameSpace(Path.GetDirectoryName(path)!);
                dynamic? item = folder?.ParseName(Path.GetFileName(path));
                if (item is null)
                    throw new InvalidDataException("Windows Shell cannot read the Desktop shortcut.");
                try { return (string?)item.ExtendedProperty("System.Link.TargetParsingPath"); }
                catch (COMException)
                {
                    throw new InvalidDataException("Windows Shell cannot resolve the Desktop shortcut.");
                }
            });

    public static string ReadDesktopShortcut(string machineName, string desktop, Func<string, string?> readTarget)
    {
        var matches = Directory.EnumerateFiles(desktop, "*.lnk").Where(path =>
            Path.GetFileName(path).StartsWith(machineName + " (", StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
            throw new InvalidDataException("The Desktop shortcut name is missing or ambiguous; no link was imported.");
        var link = readTarget(matches[0]);
        ValidateUri(link);
        return link!;
    }

    public static WindowsAppAccount ReadAccount(string machineName)
    {
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", "MicrosoftCorporationII.Windows365_8wekyb3d8bbwe", "LocalCache");
        return ReadAccount(machineName, cache, TimeProvider.System);
    }

    public static WindowsAppAccount ReadAccount(string machineName, string cache, TimeProvider clock)
    {
        var launchFiles = Path.Combine(cache, "LaunchFiles");
        var resourceCache = Path.Combine(cache, "ResourceCache");
        if (!Directory.Exists(launchFiles) || !Directory.Exists(resourceCache))
            throw new InvalidDataException("Windows App launch metadata is unavailable; no link was used.");
        var accounts = new List<WindowsAppAccount>();
        foreach (var path in Directory.EnumerateFiles(launchFiles, "*.json"))
        {
            var file = new FileInfo(path);
            if (file.Length > 64 * 1024)
                throw new InvalidDataException("Windows App launch metadata exceeds the allowed size.");
            using var document = ParseCache(path);
            var root = document.RootElement;
            if (!root.TryGetProperty("WorkspaceDisplayName", out var name) ||
                name.ValueKind != JsonValueKind.String ||
                !string.Equals(name.GetString(), machineName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (file.LastWriteTimeUtc < clock.GetUtcNow().UtcDateTime.AddDays(-30))
                continue;
            if (!root.TryGetProperty("UserName", out var user) ||
                !root.TryGetProperty("FeedAADTenantId", out var tenant) ||
                user.ValueKind != JsonValueKind.String || tenant.ValueKind != JsonValueKind.String ||
                !IsUserName(user.GetString()) ||
                !Guid.TryParse(tenant.GetString(), out var tenantId) || tenantId == Guid.Empty)
                throw new InvalidDataException("Windows App account metadata is invalid; no link was used.");
            accounts.Add(new WindowsAppAccount(user.GetString()!, tenantId));
        }
        if (accounts.Count == 0 || accounts.Any(account =>
            !string.Equals(account.UserName, accounts[0].UserName, StringComparison.OrdinalIgnoreCase) ||
            account.TenantId != accounts[0].TenantId))
            throw new InvalidDataException("Windows App account metadata is missing or ambiguous; no link was used.");
        var resources = new List<Guid>();
        var otherResources = new List<Guid>();
        foreach (var path in Directory.EnumerateFiles(resourceCache, "*.json"))
        {
            var file = new FileInfo(path);
            if (file.LastWriteTimeUtc < clock.GetUtcNow().UtcDateTime.AddDays(-30))
                continue;
            if (file.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("Windows App resource metadata exceeds the allowed size.");
            using var document = ParseCache(path);
            var root = document.RootElement;
            if (!root.TryGetProperty("resourceType", out var kind) || kind.GetString() != "cloudPC" ||
                !root.TryGetProperty("data", out var entries) || entries.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var entry in entries.EnumerateArray())
            {
                if (!entry.TryGetProperty("workspaceName", out var name) ||
                    name.ValueKind != JsonValueKind.String)
                    continue;
                if (!entry.TryGetProperty("id", out var id) ||
                    !entry.TryGetProperty("workspaceId", out var workspaceId) ||
                    !Guid.TryParse(id.GetString(), out var parsed) || parsed == Guid.Empty ||
                    !Guid.TryParse(workspaceId.GetString(), out var workspace) || workspace != parsed)
                {
                    if (string.Equals(name.GetString(), machineName, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Windows App resource identity is invalid; no link was used.");
                    continue;
                }
                if (string.Equals(name.GetString(), machineName, StringComparison.OrdinalIgnoreCase))
                    resources.Add(parsed);
                else
                    otherResources.Add(parsed);
            }
        }
        if (resources.Count == 0 || resources.Distinct().Count() != 1 ||
            otherResources.Contains(resources[0]))
            throw new InvalidDataException("Windows App resource identity is missing or ambiguous; no link was used.");
        return accounts[0] with { ResourceId = resources[0] };
    }

    private static JsonDocument ParseCache(string path)
    {
        try { return JsonDocument.Parse(File.ReadAllText(path)); }
        catch (JsonException)
        {
            throw new InvalidDataException("Windows App cache contains invalid JSON; no link was used.");
        }
    }

    public static async Task<Uri> ResolveAsync(DevBoxInstance machine, BoardSettings settings,
        Func<DevBoxInstance, CancellationToken, Task<Uri>> getDevCenterLink,
        Func<string, WindowsAppAccount> getAccount, CancellationToken ct = default)
    {
        try { return await getDevCenterLink(machine, ct); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound &&
            settings.ImportedWindowsAppLinks.Keys.Any(key => BoardSettings.SameId(key, machine.UniqueId)))
        {
            var link = settings.ImportedWindowsAppLinks.Single(entry =>
                BoardSettings.SameId(entry.Key, machine.UniqueId)).Value;
            return ValidateForAccount(link, getAccount(machine.OriginalName));
        }
    }

    private static Dictionary<string, string> ParseParameters(Uri uri) => uri.Query.TrimStart('?')
        .Split('&').Select(pair => pair.Split('=', 2))
        .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]), StringComparer.OrdinalIgnoreCase);

    private static bool HasInvalidEscape(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '%')
                continue;
            if (index + 2 >= value.Length ||
                !Uri.IsHexDigit(value[index + 1]) || !Uri.IsHexDigit(value[index + 2]))
                return true;
            index += 2;
        }
        return false;
    }

    private static bool IsUserName(string? value) =>
        value is { Length: > 3 and < 256 } && value.Count(c => c == '@') == 1 &&
        value.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c) && c is not ('?' or '#' or '&'));

    private static bool IsSimpleValue(string value) =>
        value is { Length: > 0 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

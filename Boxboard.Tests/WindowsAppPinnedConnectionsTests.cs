using System.Net;
using System.Text.Json;
using Bevdox.Models;
using Boxboard.Models;
using Boxboard.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Boxboard.Tests;

[TestClass]
public sealed class WindowsAppPinnedConnectionsTests
{
    private const string DeviceId = "11111111-1111-1111-1111-111111111111";
    private const string TenantId = "22222222-2222-2222-2222-222222222222";
    private const string Link = "ms-cloudpc:connect?resourceId=" + DeviceId +
        "&username=person%40example.invalid&source=PinToDesktop&environment=prod&version=2";
    private static readonly WindowsAppAccount Account = new("person@example.invalid", Guid.Parse(TenantId),
        Guid.Parse(DeviceId));
    private static DevBoxInstance Machine => DemoData.Machines()[0];

    private static BoardSettings Settings(string link = Link) => DemoData.Settings() with
    {
        Version = 6,
        ImportedWindowsAppLinks = new Dictionary<string, string> { [Machine.UniqueId] = link }
    };

    [TestMethod]
    public void ValidateUri_PinnedCloudPcLink_RequiresExactSafeFields()
    {
        var uri = WindowsAppPinnedConnections.ValidateForAccount(Link, Account);
        Assert.AreEqual("ms-cloudpc", uri.Scheme);
        Assert.AreEqual(Link, uri.OriginalString);
        Settings().Validate();
    }

    [TestMethod]
    public void ValidateUri_UnknownDuplicateMissingAndSecretFields_AreRejectedWithoutEchoingLink()
    {
        var invalid = new[]
        {
            Link + "&token=secret",
            Link + "&username=other%40example.invalid",
            Link.Replace("&source=PinToDesktop", ""),
            Link.Replace("resourceId=" + DeviceId, "resourceId=other"),
            Link.Replace("source=PinToDesktop", "source=Different"),
            Link.Replace("ms-cloudpc:connect?", "ms-avd:connect?"),
            Link.Replace("ms-cloudpc:connect?", "https://example.invalid/?"),
            Link.Replace("username=person%40example.invalid", "username=person%0A%40example.invalid"),
            Link.Replace("environment=prod", "environment=prod%ZZ"),
            Link + "#fragment"
        };
        for (var index = 0; index < invalid.Length; index++)
        {
            var value = invalid[index];
            var error = Assert.ThrowsExactly<InvalidDataException>(() =>
                WindowsAppPinnedConnections.ValidateUri(value), $"Invalid URI case {index}.");
            Assert.DoesNotContain("person", error.Message);
            Assert.DoesNotContain("secret", error.Message);
            Assert.ThrowsExactly<InvalidDataException>(() => Settings(value).Validate());
        }
    }

    [TestMethod]
    public void ValidateForAccount_DifferentUserOrTenant_RejectsWithoutLinkDetails()
    {
        var wrongUser = Assert.ThrowsExactly<InvalidDataException>(() =>
            WindowsAppPinnedConnections.ValidateForAccount(Link, Account with { UserName = "other@example.invalid" }));
        var wrongResource = Assert.ThrowsExactly<InvalidDataException>(() =>
            WindowsAppPinnedConnections.ValidateForAccount(Link, Account with { ResourceId = Guid.NewGuid() }));
        Assert.DoesNotContain("person", wrongUser.Message);
        Assert.DoesNotContain("person", wrongResource.Message);
    }

    [TestMethod]
    public void ValidateSettings_SameDeviceWithDifferentUriOrder_CannotBeBoundToTwoMachines()
    {
        var reordered = Link.Replace("resourceId=" + DeviceId +
            "&username=person%40example.invalid",
            "username=person%40example.invalid&resourceId=" + DeviceId);
        var settings = Settings() with
        {
            ImportedWindowsAppLinks = new Dictionary<string, string>
            {
                [Machine.UniqueId] = Link,
                [DemoData.Machines()[1].UniqueId] = reordered
            }
        };
        var error = Assert.ThrowsExactly<InvalidDataException>(() => settings.Validate());
        Assert.DoesNotContain(DeviceId, error.Message);
    }

    [TestMethod]
    public void ReadDesktopShortcut_ExactNamedShortcut_ReturnsOnlyItsShellTarget()
    {
        var desktop = Path.Combine(Path.GetTempPath(), "boxboard-link-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(desktop);
        try
        {
            var named = Path.Combine(desktop, "azdo1 (Microsoft) (account).lnk");
            File.WriteAllBytes(named, []);
            File.WriteAllBytes(Path.Combine(desktop, "azdo11 (Microsoft).lnk"), []);
            var seen = "";
            var imported = WindowsAppPinnedConnections.ReadDesktopShortcut("azdo1", desktop, path =>
            {
                seen = path;
                return Link;
            });
            Assert.AreEqual(named, seen);
            Assert.AreEqual(Link, imported);
        }
        finally { Directory.Delete(desktop, recursive: true); }
    }

    [TestMethod]
    public void ReadDesktopShortcut_MissingDuplicateOrWrongTarget_RefusesImport()
    {
        var desktop = Path.Combine(Path.GetTempPath(), "boxboard-link-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(desktop);
        try
        {
            Assert.ThrowsExactly<InvalidDataException>(() =>
                WindowsAppPinnedConnections.ReadDesktopShortcut("azdo1", desktop,
                    _ => throw new AssertFailedException("No shortcut should be read.")));
            File.WriteAllBytes(Path.Combine(desktop, "azdo1 (one).lnk"), []);
            Assert.ThrowsExactly<InvalidDataException>(() =>
                WindowsAppPinnedConnections.ReadDesktopShortcut("azdo1", desktop,
                    _ => "ms-avd:connect?resourceid=other"));
            File.WriteAllBytes(Path.Combine(desktop, "azdo1 (two).lnk"), []);
            Assert.ThrowsExactly<InvalidDataException>(() =>
                WindowsAppPinnedConnections.ReadDesktopShortcut("azdo1", desktop,
                    _ => throw new AssertFailedException("Ambiguous shortcut should not be read.")));
        }
        finally { Directory.Delete(desktop, recursive: true); }
    }

    [TestMethod]
    public void ReadAccount_MatchingFreshRecords_ReturnsSingleIdentityWithoutUsingLegacyUri()
    {
        var directory = Path.Combine(Path.GetTempPath(), "boxboard-link-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "LaunchFiles"));
            Directory.CreateDirectory(Path.Combine(directory, "ResourceCache"));
            File.WriteAllText(Path.Combine(directory, "LaunchFiles", "recent.json"), $$"""
                {"WorkspaceDisplayName":"azdo1","UserName":"person@example.invalid",
                 "FeedAADTenantId":"{{TenantId}}","LaunchUri":"ms-remotedesktop-launch:?settings=true"}
                """);
            File.WriteAllText(Path.Combine(directory, "LaunchFiles", "other.json"), """
                {"WorkspaceDisplayName":"azdo2","UserName":"other@example.invalid",
                 "FeedAADTenantId":"33333333-3333-3333-3333-333333333333"}
                """);
            File.WriteAllText(Path.Combine(directory, "ResourceCache", "resources.json"), $$"""
                {"resourceType":"cloudPC","data":[
                 {"workspaceName":"azdo1","id":"{{DeviceId}}","workspaceId":"{{DeviceId}}"}]}
                """);
            Assert.AreEqual(Account, WindowsAppPinnedConnections.ReadAccount("azdo1", directory, TimeProvider.System));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void ReadAccount_StaleMissingAndConflictingRecords_RefuseIdentity()
    {
        var directory = Path.Combine(Path.GetTempPath(), "boxboard-link-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "LaunchFiles"));
            Directory.CreateDirectory(Path.Combine(directory, "ResourceCache"));
            var record = Path.Combine(directory, "LaunchFiles", "old.json");
            File.WriteAllText(record, $$"""
                {"WorkspaceDisplayName":"azdo1","UserName":"person@example.invalid",
                 "FeedAADTenantId":"{{TenantId}}"}
                """);
            File.SetLastWriteTimeUtc(record, DateTime.UtcNow.AddDays(-40));
            Assert.ThrowsExactly<InvalidDataException>(() =>
                WindowsAppPinnedConnections.ReadAccount("azdo1", directory, TimeProvider.System));
            File.WriteAllText(Path.Combine(directory, "LaunchFiles", "new.json"), $$"""
                {"WorkspaceDisplayName":"azdo1","UserName":"person@example.invalid",
                 "FeedAADTenantId":"{{TenantId}}"}
                """);
            Assert.ThrowsExactly<InvalidDataException>(() =>
                WindowsAppPinnedConnections.ReadAccount("azdo1", directory, TimeProvider.System));
            File.WriteAllText(Path.Combine(directory, "ResourceCache", "resources.json"), $$"""
                {"resourceType":"cloudPC","data":[
                 {"workspaceName":"azdo1","id":"{{DeviceId}}","workspaceId":"{{DeviceId}}"}]}
                """);
            Assert.AreEqual(Account, WindowsAppPinnedConnections.ReadAccount("azdo1", directory, TimeProvider.System));
            File.WriteAllText(Path.Combine(directory, "LaunchFiles", "conflict.json"), """
                {"WorkspaceDisplayName":"azdo1","UserName":"other@example.invalid",
                 "FeedAADTenantId":"22222222-2222-2222-2222-222222222222"}
                """);
            Assert.ThrowsExactly<InvalidDataException>(() =>
                WindowsAppPinnedConnections.ReadAccount("azdo1", directory, TimeProvider.System));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void ReadAccount_ResourceIdSharedWithOtherName_RejectsAmbiguousDevice()
    {
        var directory = Path.Combine(Path.GetTempPath(), "boxboard-link-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "LaunchFiles"));
        Directory.CreateDirectory(Path.Combine(directory, "ResourceCache"));
        try
        {
            File.WriteAllText(Path.Combine(directory, "LaunchFiles", "device.json"), $$"""
                {"WorkspaceDisplayName":"azdo1","UserName":"person@example.invalid",
                 "FeedAADTenantId":"{{TenantId}}"}
                """);
            File.WriteAllText(Path.Combine(directory, "ResourceCache", "resources.json"), $$"""
                {"resourceType":"cloudPC","data":[
                 {"workspaceName":"azdo1","id":"{{DeviceId}}","workspaceId":"{{DeviceId}}"},
                 {"workspaceName":"azdo2","id":"{{DeviceId}}","workspaceId":"{{DeviceId}}"}]}
                """);
            Assert.ThrowsExactly<InvalidDataException>(() =>
                WindowsAppPinnedConnections.ReadAccount("azdo1", directory, TimeProvider.System));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void ReadAccount_LargeUnrelatedAvdCache_StillFindsCloudPcDevice()
    {
        var directory = Path.Combine(Path.GetTempPath(), "boxboard-link-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "LaunchFiles"));
        Directory.CreateDirectory(Path.Combine(directory, "ResourceCache"));
        try
        {
            File.WriteAllText(Path.Combine(directory, "LaunchFiles", "device.json"), $$"""
                {"WorkspaceDisplayName":"azdo1","UserName":"person@example.invalid",
                 "FeedAADTenantId":"{{TenantId}}"}
                """);
            File.WriteAllText(Path.Combine(directory, "ResourceCache", "avd.json"),
                JsonSerializer.Serialize(new { resourceType = "avd", padding = new string('x', 640_633),
                    data = Array.Empty<object>() }));
            File.WriteAllText(Path.Combine(directory, "ResourceCache", "cloudPC.json"), $$"""
                {"resourceType":"cloudPC","data":[
                 {"workspaceName":"azdo1","id":"{{DeviceId}}","workspaceId":"{{DeviceId}}"}]}
                """);

            Assert.AreEqual(Account, WindowsAppPinnedConnections.ReadAccount("azdo1", directory, TimeProvider.System));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void ReadAccount_ResourceCacheAboveEightMiB_RejectsBeforeParsing()
    {
        var directory = Path.Combine(Path.GetTempPath(), "boxboard-link-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "LaunchFiles"));
        Directory.CreateDirectory(Path.Combine(directory, "ResourceCache"));
        try
        {
            File.WriteAllText(Path.Combine(directory, "LaunchFiles", "device.json"), $$"""
                {"WorkspaceDisplayName":"azdo1","UserName":"person@example.invalid",
                 "FeedAADTenantId":"{{TenantId}}"}
                """);
            var large = Path.Combine(directory, "ResourceCache", "oversized.json");
            using (var stream = new FileStream(large, FileMode.CreateNew, FileAccess.Write))
                stream.SetLength(8 * 1024 * 1024 + 1);
            var error = Assert.ThrowsExactly<InvalidDataException>(() =>
                WindowsAppPinnedConnections.ReadAccount("azdo1", directory, TimeProvider.System));
            Assert.Contains("exceeds the allowed size", error.Message);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public async Task Resolve_HealthyDevCenter_IgnoresImportedUriAndAccountCache()
    {
        var direct = new Uri("ms-cloudpc:connect?cpcid=healthy");
        var resolved = await WindowsAppPinnedConnections.ResolveAsync(Machine, Settings(),
            (_, _) => Task.FromResult(direct),
            _ => throw new AssertFailedException("Healthy DevCenter must not read the fallback account cache."));
        Assert.AreSame(direct, resolved);
    }

    [TestMethod]
    public async Task Resolve_NotFoundOnly_UsesValidatedLinkForExactlyTheSavedMachine()
    {
        var requests = 0;
        var result = await WindowsAppPinnedConnections.ResolveAsync(Machine, Settings() with
        {
            ImportedWindowsAppLinks = new Dictionary<string, string>
            {
                [Machine.UniqueId.ToUpperInvariant()] = Link
            }
        }, (_, _) =>
        {
            requests++;
            throw new HttpRequestException("404", null, HttpStatusCode.NotFound);
        }, name =>
        {
            Assert.AreEqual(Machine.OriginalName, name);
            return Account;
        });
        Assert.AreEqual(Link, result.OriginalString);
        Assert.AreEqual(1, requests);
    }

    [TestMethod]
    public async Task Resolve_MissingImportOrNon404Error_DoesNotFallback()
    {
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.ServiceUnavailable })
        {
            var settings = status == HttpStatusCode.NotFound ? DemoData.Settings() : Settings();
            var original = new HttpRequestException("DevCenter error", null, status);
            var thrown = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
                WindowsAppPinnedConnections.ResolveAsync(Machine, settings,
                    (_, _) => throw original,
                    _ => throw new AssertFailedException("No fallback account lookup expected.")));
            Assert.AreSame(original, thrown);
        }
    }

    [TestMethod]
    public async Task Resolve_ChangedWindowsAppAccount_RefusesStaleImportWithoutLeakingUri()
    {
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            WindowsAppPinnedConnections.ResolveAsync(Machine, Settings(),
                (_, _) => throw new HttpRequestException("404", null, HttpStatusCode.NotFound),
                _ => Account with { UserName = "different@example.invalid" }));
        Assert.DoesNotContain("resourceId", error.Message);
        Assert.DoesNotContain("person", error.Message);
    }
}

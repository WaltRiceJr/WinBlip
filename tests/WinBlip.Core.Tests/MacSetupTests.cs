using System.Formats.Tar;
using WinBlip.Core.Services;
using WinBlip.Core.Bridge;

namespace WinBlip.Core.Tests;

public class MacSetupTests
{
    [Fact]
    public void PayloadIncludesInstallerDependenciesAndNotice()
    {
        using var archive = new TarReader(new MemoryStream(MacSetup.Payload("test-key")));
        var files = new Dictionary<string, string>();
        while (archive.GetNextEntry() is { } entry)
        {
            using var reader = new StreamReader(entry.DataStream!);
            files.Add(entry.Name, reader.ReadToEnd());
        }
        Assert.Equal("test-key\n", files["winblip.pub"]);
        Assert.Contains("restrict,command=", files["enrol.sh"]);
        Assert.Contains("Fred Nix", files["bridge/LICENSE"]);
        var tools = files["bridge/install.sh"].Split("for t in ")[1].Split("; do")[0];
        foreach (var tool in tools.Split(' ')) Assert.Contains("bridge/" + tool, files.Keys);
        Assert.All(files.Values, contents => Assert.DoesNotContain("\r", contents));
    }

    [Fact]
    public async Task SetupRejectsUnverifiedTargetBeforeCreatingKey()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => MacSetup.InstallAsync(new SshOptions(), "", default));
    }

    [SshFact]
    public async Task SetupVerifiesHostAndReadsMessagesWithExistingKey()
    {
        var mac = SshTransportTests.Options!;
        var fingerprint = await MacSetup.ProbeAsync(mac, default);
        await Assert.ThrowsAsync<IOException>(() => MacSetup.ProbeAsync(mac with { HostKeyFingerprint = "wrong" }, default));
        mac = mac with { HostKeyFingerprint = fingerprint };
        Assert.True(await MacSetup.PairedAsync(mac, default));
        await MacSetup.CheckAsync(mac, default);
    }
}

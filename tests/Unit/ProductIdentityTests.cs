using System.Reflection;
using ScanBridge.Common;
using ScanBridge.Protocol;
using Xunit;

namespace ScanBridge.Tests.Unit;

/// <summary>
/// ScanBridge's names are on the wire, in the registry and on disk of machines already
/// deployed, so they are pinned here as literals. Parameterising the shared code by product
/// must not move any of them; a second product must not collide with them.
/// </summary>
public sealed class ProductIdentityTests
{
    [Fact]
    public void ScanBridge_strings_are_unchanged()
    {
        var p = ProtocolNames.ScanBridge;
        Assert.Equal("ScanBridge", p.DvcChannelName);
        Assert.Equal("ScanBridge.Agent", p.AgentPipeName);
        Assert.Equal("ScanBridge.Session.S-1-5-21-1.3", p.SessionPipeName("S-1-5-21-1", 3));
        Assert.Equal("ScanBridge/v1/initiator", p.InitiatorLabel);
        Assert.Equal("ScanBridge/v1/responder", p.ResponderLabel);
        Assert.Equal("ScanBridge/v1/lan/initiator", p.LanInitiatorLabel);
        Assert.Equal("ScanBridge/v1/lan/responder", p.LanResponderLabel);

        var id = ProductIdentity.ScanBridge;
        Assert.Equal(@"Software\ScanBridge", id.RegistryKeyPath);
        Assert.Equal("ScanBridge", id.FolderName);
        Assert.Equal("ScanBridge", id.AddInName);
        Assert.Equal("ScanBridge", id.EventLogSource);
        Assert.Equal("ScanBridge.Payload.", id.PayloadPrefix);
        Assert.Equal("ScanBridge", id.DpapiDescription);
    }

    [Fact]
    public void PrintBridge_strings_match_the_spec()
    {
        var p = ProtocolNames.PrintBridge;
        Assert.Equal("PrintBridge", p.Product);
        Assert.Equal("PrintBridge", p.DvcChannelName);
        Assert.Equal("PrintBridge.Agent", p.AgentPipeName);
        Assert.Equal("PrintBridge.Session.S-1.7", p.SessionPipeName("S-1", 7));
        Assert.Equal("PrintBridge/v1/initiator", p.InitiatorLabel);
        Assert.Equal("PrintBridge/v1/responder", p.ResponderLabel);
        Assert.Equal("PrintBridge/v1/lan/initiator", p.LanInitiatorLabel);
        Assert.Equal("PrintBridge/v1/lan/responder", p.LanResponderLabel);

        var id = ProductIdentity.PrintBridge;
        Assert.Same(p, id.Protocol);
        Assert.Equal("PrintBridge", id.FolderName);
        Assert.Equal(@"Software\PrintBridge", id.RegistryKeyPath);
        Assert.Equal("PrintBridge.Payload.", id.PayloadPrefix);
    }

    [Fact]
    public void Current_defaults_to_ScanBridge() => Assert.Same(ProtocolNames.ScanBridge, ProtocolNames.Current);

    [Fact]
    public void Statics_delegate_to_ScanBridge()
    {
        Assert.Equal(ProtocolNames.ScanBridge.DvcChannelName, Wire.DvcChannelName);
        Assert.Equal(ProtocolNames.ScanBridge.AgentPipeName, Wire.AgentPipeName);
        Assert.Equal("ScanBridge.Session.S-1.2", Wire.SessionPipeName("S-1", 2));
        Assert.Equal("ScanBridge/v1/initiator", ChannelAuth.InitiatorLabel);
        Assert.Equal("ScanBridge/v1/responder", ChannelAuth.ResponderLabel);
        Assert.Equal("ScanBridge", Log.EventLogSource);
        Assert.Equal(new ProductPaths(ProductIdentity.ScanBridge).ConfigFile, AppPaths.ConfigFile);
        Assert.Equal(new ProductPaths(ProductIdentity.ScanBridge).InstallDirectory, AppPaths.InstallDirectory);
    }

    [Fact]
    public void PrintBridge_paths_live_under_PrintBridge_folder()
    {
        var paths = new ProductPaths(ProductIdentity.PrintBridge);
        Assert.EndsWith(Path.Combine("PrintBridge", "config.json"), paths.ConfigFile);
        Assert.EndsWith(Path.Combine("PrintBridge", "logs"), paths.LogDirectory);
        Assert.EndsWith(Path.Combine("PrintBridge", "logs"), paths.MachineLogDirectory);
        Assert.EndsWith("PrintBridge", paths.Root);
        Assert.EndsWith("PrintBridge", paths.InstallDirectory);
        Assert.DoesNotContain("ScanBridge", paths.ConfigFile);
    }

    [Fact]
    public void PrintBridge_shares_no_name_with_ScanBridge()
    {
        foreach (var (a, b) in new[] { (Strings(ProductIdentity.ScanBridge), Strings(ProductIdentity.PrintBridge)),
                                       (Strings(ProtocolNames.ScanBridge), Strings(ProtocolNames.PrintBridge)) })
        {
            Assert.NotEmpty(a);
            Assert.Equal(a.Count, b.Count);
            for (int i = 0; i < a.Count; i++)
                Assert.NotEqual(a[i], b[i]);
            Assert.Empty(a.Intersect(b));
        }

        static List<string> Strings(object o) => o.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => (string)p.GetValue(o)!)
            .ToList();
    }

    [Fact]
    public void LanKeys_unchanged_for_ScanBridge()
    {
        // Computed from the code as it was before the refactor.
        var (ik, rk) = SecureLink.DeriveKeys(Fill(0x01), Fill(0x02), Fill(0x03));
        Assert.Equal("986DE56EC288944F799DAA67E6ABC37DAE7B118A3BAF1B11AC30554EE44015F9", Convert.ToHexString(ik));
        Assert.Equal("157722DB4C1DB6E0B8EC644D4A66511A063FB744A15902BF024FEC550EFBADD8", Convert.ToHexString(rk));

        var (pi, pr) = SecureLink.DeriveKeys(Fill(0x01), Fill(0x02), Fill(0x03), ProtocolNames.PrintBridge);
        Assert.NotEqual(ik, pi);
        Assert.NotEqual(rk, pr);

        static byte[] Fill(byte v) => Enumerable.Repeat(v, 32).ToArray();
    }

    [Fact]
    public void ChannelAuth_overload_uses_the_given_products_labels()
    {
        byte[] key = Enumerable.Repeat((byte)9, 32).ToArray(), n1 = new byte[32], n2 = new byte[32];

        Assert.Equal(
            ChannelAuth.ComputeMac(key, ChannelAuth.InitiatorLabel, n1, n2, 4),
            ChannelAuth.ComputeMac(key, true, ProtocolNames.ScanBridge, n1, n2, 4));
        Assert.Equal(
            ChannelAuth.ComputeMac(key, "PrintBridge/v1/responder", n1, n2, 4),
            ChannelAuth.ComputeMac(key, false, ProtocolNames.PrintBridge, n1, n2, 4));
        Assert.NotEqual(
            ChannelAuth.ComputeMac(key, true, ProtocolNames.ScanBridge, n1, n2, 4),
            ChannelAuth.ComputeMac(key, true, ProtocolNames.PrintBridge, n1, n2, 4));
    }
}

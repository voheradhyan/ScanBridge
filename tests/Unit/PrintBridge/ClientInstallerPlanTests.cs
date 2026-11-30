using PrintBridge.Core;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

public sealed class ClientInstallerPlanTests
{
    private static readonly string Dir = Path.Combine("C", "Programs", "RemoteBridge");
    private static readonly string Old = Path.Combine("C", "Programs", "ScanBridge");

    private static ClientInstallPlan.Options Options(bool startWithWindows = true, bool desktop = true) =>
        new(Dir, Old, startWithWindows, desktop, Is64BitOs: true);

    [Fact]
    public void Install_registers_both_addins()
    {
        var steps = ClientInstallPlan.ForInstall(Options());

        var addIns = steps.OfType<RegisterAddIn>().ToDictionary(a => a.AddInName, a => a.PluginPath);
        Assert.Equal(2, addIns.Count);
        Assert.Equal(Path.Combine(Dir, "x64", "ScanBridge.DvcPlugin.dll"), addIns["ScanBridge"]);
        Assert.Equal(Path.Combine(Dir, "x64", "PrintBridge.DvcPlugin.dll"), addIns["PrintBridge"]);

        // Both are laid down in both bitnesses so the registered file always exists.
        var extracted = steps.OfType<ExtractPayload>().Select(e => e.Destination).ToList();
        foreach (string a in new[] { "x64", "x86" })
        {
            Assert.Contains(Path.Combine(Dir, a, "ScanBridge.DvcPlugin.dll"), extracted);
            Assert.Contains(Path.Combine(Dir, a, "PrintBridge.DvcPlugin.dll"), extracted);
        }
    }

    [Fact]
    public void Install_on_32_bit_windows_registers_the_x86_addins()
    {
        var steps = ClientInstallPlan.ForInstall(Options() with { Is64BitOs = false });

        Assert.All(steps.OfType<RegisterAddIn>(), a => Assert.Contains("x86", a.PluginPath));
    }

    [Fact]
    public void Install_sets_one_run_key_and_one_shortcut_for_the_suite()
    {
        var steps = ClientInstallPlan.ForInstall(Options());

        var run = Assert.Single(steps.OfType<SetRunKey>());
        Assert.Equal("RemoteBridge", run.ValueName);
        Assert.Equal("\"" + Path.Combine(Dir, "RemoteBridge-Client.exe") + "\"", run.Command);

        Assert.Equal("RemoteBridge Suite", Assert.Single(steps.OfType<CreateStartMenuShortcut>()).Name);
        Assert.Equal("RemoteBridge Suite", Assert.Single(steps.OfType<CreateDesktopShortcut>()).Name);
    }

    [Fact]
    public void Install_removes_legacy_ScanBridge_run_key()
    {
        var steps = ClientInstallPlan.ForInstall(Options());

        Assert.Contains(new RemoveRunKey("ScanBridge"), steps);
        Assert.Contains(new RemoveShortcuts("ScanBridge"), steps);
        Assert.Contains(new RemoveUninstallEntry("ScanBridge"), steps);
        Assert.Contains(new DeleteDirectory(Old, OnlyIfAllAddInsRegistered: true), steps);

        // The legacy value is removed, never written.
        Assert.DoesNotContain(steps.OfType<SetRunKey>(), s => s.ValueName == "ScanBridge");
    }

    [Fact]
    public void Legacy_folder_deletion_is_conditional_on_every_addin_being_registered()
    {
        var steps = ClientInstallPlan.ForInstall(Options());

        var legacy = Assert.Single(steps.OfType<DeleteDirectory>());
        Assert.True(legacy.OnlyIfAllAddInsRegistered);
        // and it comes after both registrations, so the runner knows whether one was skipped
        int lastRegister = steps.ToList().FindLastIndex(x => x is RegisterAddIn);
        Assert.True(steps.ToList().IndexOf(legacy) > lastRegister);
    }

    [Fact]
    public void Install_leaves_a_legacy_directory_that_is_the_install_directory()
    {
        var steps = ClientInstallPlan.ForInstall(new(Dir, Dir + Path.DirectorySeparatorChar));

        Assert.DoesNotContain(steps.OfType<DeleteDirectory>(), _ => true);
    }

    [Fact]
    public void Install_without_start_with_windows_removes_the_new_run_key()
    {
        var steps = ClientInstallPlan.ForInstall(Options(startWithWindows: false, desktop: false));

        Assert.Empty(steps.OfType<SetRunKey>());
        Assert.Contains(new RemoveRunKey("RemoteBridge"), steps);
        Assert.Empty(steps.OfType<CreateDesktopShortcut>());
        Assert.Contains(new RemoveDesktopShortcut("RemoteBridge Suite"), steps);
    }

    [Fact]
    public void Uninstall_removes_both_addins_run_key_shortcut_and_folder()
    {
        var steps = ClientInstallPlan.ForUninstall(Dir, Old);

        Assert.Contains(new UnregisterAddIn("ScanBridge"), steps);
        Assert.Contains(new UnregisterAddIn("PrintBridge"), steps);
        Assert.Contains(new RemoveRunKey("RemoteBridge"), steps);
        Assert.Contains(new RemoveShortcuts("RemoteBridge Suite"), steps);
        Assert.Contains(new DeleteDirectory(Dir), steps);
    }

    [Fact]
    public void Uninstall_keeps_user_settings()
    {
        var steps = ClientInstallPlan.ForUninstall(Dir, Old);

        // The only deletions are the program folders; settings, secrets and logs live elsewhere
        // (AppData\ScanBridge, AppData\PrintBridge, HKCU\Software\...), and no step can name them.
        var deleted = steps.OfType<DeleteDirectory>().Select(d => d.Path).ToHashSet();
        Assert.Equal(new[] { Dir, Old }.ToHashSet(), deleted);
        Assert.All(steps, s => Assert.True(
            s is UnregisterAddIn or RemoveRunKey or RemoveShortcuts or RemoveUninstallEntry or DeleteDirectory,
            $"unexpected uninstall step {s}"));
    }

    [Fact]
    public void Uninstall_removes_the_folder_the_install_registered_when_it_holds_the_program()
    {
        string chosen = @"D:\Apps\RemoteBridge";

        Assert.Equal(chosen, ClientInstallPlan.UninstallDirectory(chosen, @"C:\Default", _ => true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Uninstall_falls_back_to_the_default_folder_when_nothing_is_registered(string? registered) =>
        Assert.Equal(@"C:\Default", ClientInstallPlan.UninstallDirectory(registered, @"C:\Default", _ => true));

    [Fact]
    public void Uninstall_never_deletes_a_registered_folder_that_does_not_hold_the_program() =>
        Assert.Equal(@"C:\Default", ClientInstallPlan.UninstallDirectory(@"D:\Documents", @"C:\Default", _ => false));
}

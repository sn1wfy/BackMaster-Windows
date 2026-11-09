using BackMaster.Core.Filtering;
using BackMaster.Core.Policy;
using Xunit;

namespace BackMaster.Core.Tests.Filtering;

public class ProcessBlockListTests
{
    private static readonly ProcessBlockList List = new(new[]
    {
        "steam", "Minecraft.exe", "Badlion*", "*BeachBuggy*", "qemu-system*",
    });

    [Theory]
    [InlineData("steam")]          // exact
    [InlineData("STEAM")]          // case-insensitive
    [InlineData("steam.exe")]      // .exe stripped
    [InlineData("Minecraft")]      // pattern given with .exe, process without
    [InlineData("Badlion Client")] // suffix wildcard
    [InlineData("BeachBuggyRacing")]   // surrounded wildcard
    [InlineData("BeachBuggyRacing2")]
    [InlineData("qemu-system-x86_64")] // prefix text then wildcard tail
    public void Blocks_matching_programs(string process) => Assert.True(List.Blocks(process));

    [Theory]
    [InlineData("notepad")]
    [InlineData("steamworks")]     // not a prefix match without a wildcard
    [InlineData("winword")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Leaves_other_programs_alone(string? process) => Assert.False(List.Blocks(process));

    [Theory]
    [InlineData("explorer")]
    [InlineData("csrss")]
    [InlineData("winlogon")]
    [InlineData("lsass")]
    [InlineData("BackMaster.Service")]
    public void Never_blocks_critical_processes_even_if_listed(string critical)
    {
        var reckless = new ProcessBlockList(new[] { critical, "*" });
        Assert.False(reckless.Blocks(critical));
    }

    [Fact]
    public void A_lone_star_matches_nothing()
    {
        var list = new ProcessBlockList(new[] { "*" });
        Assert.Equal(0, list.Count);
        Assert.False(list.Blocks("anything"));
    }

    [Fact]
    public void Default_policy_blocks_the_named_games()
    {
        var list = ProcessBlockList.From(ClassroomPolicy.Default);
        Assert.True(list.Blocks("steam"));
        Assert.True(list.Blocks("EpicGamesLauncher"));
        Assert.True(list.Blocks("Minecraft.Windows"));
        Assert.True(list.Blocks("RobloxPlayerBeta"));
    }

    [Fact]
    public void Default_policy_leaves_virtual_machines_alone()
    {
        var list = ProcessBlockList.From(ClassroomPolicy.Default);
        Assert.False(list.Blocks("VirtualBox"));
        Assert.False(list.Blocks("VBoxHeadless"));
        Assert.False(list.Blocks("vmware"));
    }
}

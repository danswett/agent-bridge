using System.Reflection;

namespace AgentBridge.Quality.Tests;

[Collection("Reply confirm process state")]
public sealed class MergeRuleCheckoutTests : GitRepoTestBase
{
    [Theory]
    [InlineData("src/AgentBridge.Transport/ProfileFolders.cs")]
    [InlineData("src/AgentBridge.App.Core/SelfTestShard.cs")]
    public void A_locally_modified_linked_source_makes_the_evaluator_dirty(string linked)
    {
        Commit("evaluator inputs", ("quality/merge-rule.yml", "base: main"), (linked, "original"));
        Git("update-ref", "refs/remotes/origin/main", "HEAD");
        var saved = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(Repo);
            var configPath = Path.Combine(ChangedFiles.RepoRoot(Repo), "quality", "merge-rule.yml");
            var read = typeof(MergeRuleCommand).GetMethod("ReadCheckout", BindingFlags.Static | BindingFlags.NonPublic)!;
            MergeRuleCommand.CheckoutFacts Checkout() =>
                (MergeRuleCommand.CheckoutFacts)read.Invoke(null, ["main", configPath])!;
            var clean = Checkout();
            Assert.False(clean.Dirty);
            Assert.Equal(clean.Head, clean.BaseCommit);
            Assert.False(clean.OtherRules);
            File.AppendAllText(Path.Combine(Repo, linked), "changed");
            Assert.True(Checkout().Dirty);
        }
        finally { Directory.SetCurrentDirectory(saved); }
    }
}

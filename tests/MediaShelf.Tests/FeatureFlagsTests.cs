using MediaShelf.Core.Features;

namespace MediaShelf.Tests;

public sealed class FeatureFlagsTests
{
    [Fact]
    public void ExistingUsers_KeepWhatTheyHave_AndNewUsersChoose()
    {
        var flags = new FeatureFlags(null, existing: true);
        Assert.All([Feature.Collect, Feature.Create, Feature.Phone, Feature.Comike, Feature.AiTags, Feature.Recovery], f => Assert.True(flags.IsOn(f)));
        Assert.All(FeatureFlags.All, f => Assert.Equal(f.Id is Feature.Collections or Feature.Photos or Feature.Records or Feature.Watch or Feature.Recommend or Feature.SimilarVideos or Feature.ContentSearch or Feature.SemanticSearch or Feature.Transcripts, new FeatureFlags(null, existing: false).IsOn(f.Id))); // 新しく入れた人は、選んでから
    }

    [Fact]
    public void SavedChoice_Wins_AndUnknownKeysAreIgnored()
    {
        var flags = new FeatureFlags(new Dictionary<string, bool> { ["comike"] = false, ["なくした機能"] = true }, existing: true);
        Assert.False(flags.IsOn(Feature.Comike));
        Assert.True(flags.IsOn(Feature.Create));
    }

    [Fact]
    public void RoundTrips_ThroughSettings()
    {
        var flags = new FeatureFlags(null, existing: false).With(Feature.Recovery, true).With(Feature.Comike, true);
        var read = new FeatureFlags(flags.ToSaved(), existing: true);
        Assert.All(FeatureFlags.All, f => Assert.Equal(flags.IsOn(f.Id), read.IsOn(f.Id)));
    }
}

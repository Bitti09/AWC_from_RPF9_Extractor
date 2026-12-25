using Awc.Core;
using Awc.Core.Packs;
using Awc.Radio.Engine;
using Xunit;
using Awc.Plugin.Rage;

namespace Awc.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void CoreAndPackConstantsMatchSpecification()
    {
        Assert.Equal(0x0B, RageConstants.OpusCodecId);
        Assert.Equal(48_000, AwcConstants.OpusSampleRate);
        Assert.Equal("AWCPACK1", AwcPackFormat.Magic);
        Assert.Equal(32, AwcPackFormat.HeaderSize);
    }
}

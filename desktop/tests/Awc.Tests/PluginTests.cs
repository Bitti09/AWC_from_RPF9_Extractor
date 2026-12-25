using Awc.Audio;
using Awc.Core.Games;
using Awc.Plugin.Rage;
using Xunit;

namespace Awc.Tests;

/// <summary>Build-time game plugin seam: registry, RAGE plugin metadata and codec mapping.</summary>
public sealed class PluginTests
{
    [Fact]
    public void RagePlugin_RegistersAndMatchesItsExtensions()
    {
        GameRegistry.Register(new RagePlugin());

        var plugin = GameRegistry.FindByGameId("rage");
        Assert.NotNull(plugin);
        Assert.Equal("rage", plugin!.GameId);
        Assert.Contains(".rpf", plugin.FileExtensions);
        Assert.Contains(".awc", plugin.FileExtensions);
        Assert.True(plugin.CanOpen("foo/bar.rpf"));
        Assert.True(plugin.CanOpen("foo/bar.AWC"));
        Assert.False(plugin.CanOpen("foo/bar.txt"));
        Assert.Same(plugin, GameRegistry.FindForPath("foo/bar.rpf"));
    }

    [Fact]
    public void RageCodecMap_MapsAdatBytesToNeutralCodecs()
    {
        Assert.Equal(AudioCodec.Pcm16, RageCodecMap.ToAudioCodec(0x00));
        Assert.Equal(AudioCodec.PcmFloat32, RageCodecMap.ToAudioCodec(0x02));
        Assert.Equal(AudioCodec.Xma2, RageCodecMap.ToAudioCodec(0x05));
        Assert.Equal(AudioCodec.Opus, RageCodecMap.ToAudioCodec(0x0B));
        Assert.Equal(AudioCodec.Unknown, RageCodecMap.ToAudioCodec(0x7F));
        Assert.Equal(AwcCodecSupport.NeedsFfmpeg, RageCodecMap.Support(0x05));
        Assert.Equal(AwcCodecSupport.Supported, RageCodecMap.Support(0x0B));
        Assert.Equal(PcmSampleFormat.S16Le, RageCodecMap.PcmFormat(0x00));
    }
}

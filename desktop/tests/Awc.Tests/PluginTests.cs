using System.Text.Json;
using Awc.Audio;
using Awc.Core.Games;
using Awc.Core.Localization;
using Awc.Core.Storage;
using Awc.Plugin.Rage;
using Xunit;

namespace Awc.Tests;

/// <summary>Build-time game plugin seam: registry, capability flags, migrator, and RAGE plugin metadata.</summary>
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
        Assert.True(plugin.HasCapability(GameCapabilities.InteractiveScore));
        Assert.True(plugin.HasCapability(GameCapabilities.MissionFlow));
        Assert.True(plugin.HasCapability(GameCapabilities.RawArchiveBrowser));
        Assert.True(plugin.HasCapability(GameCapabilities.LiveRadio));
        Assert.False(plugin.HasCapability(GameCapabilities.DirectorySource));
        Assert.IsAssignableFrom<IMissionFlowProvider>(plugin);
        Assert.IsAssignableFrom<IExportMetadataProvider>(plugin);
        Assert.Contains(plugin, GameRegistry.FindWithCapability(GameCapabilities.MissionFlow));
        Assert.Contains(plugin, GameRegistry.FindWithCapability(GameCapabilities.LiveRadio));
        Assert.Contains(".rpf", GameRegistry.GetCombinedFileExtensions());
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

    [Fact]
    public void AppPaths_ForPluginAndMigrator_CopiesPreviousNextWithoutDeleting()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"awc_mig_test_{Guid.NewGuid():N}");
        try
        {
            string prev = Path.Combine(tmp, "AWC-Tool-next");
            string legacy = Path.Combine(tmp, "AWC-Tool");
            string next = Path.Combine(tmp, "GameAudioSuite");

            Directory.CreateDirectory(Path.Combine(prev, "names"));
            File.WriteAllText(Path.Combine(prev, "names", "tracks.json"), "{\"ok\":true}");
            File.WriteAllText(Path.Combine(prev, "migration.json"), "{\"old\":true}");

            var paths = new AppPaths(next, legacy, prev);
            Assert.Equal(Path.Combine(next, "plugins", "lotus"), paths.ForPlugin("Lotus!"));

            var rec = LegacyDataMigrator.RunIfNeeded(paths);
            Assert.NotNull(rec);
            Assert.Equal(prev, rec!.SourceDirectory);
            Assert.True(File.Exists(Path.Combine(next, "names", "tracks.json")));
            Assert.True(File.Exists(Path.Combine(prev, "names", "tracks.json")));
            Assert.Null(LegacyDataMigrator.RunIfNeeded(paths));
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void I18n_RegisterAddsPluginStrings()
    {
        string key = "test_plugin_key_commit1";
        I18n.Register("test", new Dictionary<string, string> { [key] = "Hello Plugin" });
        Assert.Equal("Hello Plugin", I18n.Tr(key));
    }

    [Fact]
    public void RadioIndexDocument_JsonRoundTrip_PreservesSchema()
    {
        var doc = new RadioIndexDocument
        {
            AlbumName = "Test Album",
            Stations =
            [
                new RadioStationDefinition
                {
                    Name = "Test FM",
                    AccentHex = "#112233",
                    Songs = [new RadioTrackEntry { Title = "Song", Artist = "Artist", BaseOffset = 42, StreamIndex = 1, DurationSeconds = 120 }],
                },
            ],
        };

        string json = JsonSerializer.Serialize(doc, NextJson.Options);
        var loaded = JsonSerializer.Deserialize<RadioIndexDocument>(json, NextJson.Options);
        Assert.NotNull(loaded);
        Assert.Equal("Test Album", loaded!.AlbumName);
        Assert.Single(loaded.Stations);
        Assert.Equal("Test FM", loaded.Stations[0].Name);
        Assert.Equal("42_1", loaded.Stations[0].Songs[0].Key);
    }
}

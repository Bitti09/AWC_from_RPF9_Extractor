using Awc.Core.Games;
using Xunit;

namespace Awc.Tests;

/// <summary>
/// Structural guards proving shared libraries and base UI apps never import concrete game plugins
/// (composition roots App.axaml.cs and Awc.Tests are the sole allowed references), plus a minimal
/// FakeGamePlugin verifying a third game plugs in with zero Core/Audio/UI edits.
/// </summary>
public sealed class ArchitectureGuardTests
{
    private static string FindDesktopRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AwcSuite.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate desktop/AwcSuite.slnx.");
    }

    [Fact]
    public void SharedProjectsAndViewModels_NeverReferenceConcretePlugins()
    {
        string root = FindDesktopRoot();
        string[] guardedDirs =
        [
            "src/Awc.Core",
            "src/Awc.Audio",
            "src/Awc.Radio.Engine",
            "src/Awc.UI.Common",
            "src/Awc.Tool.App",
            "src/Awc.Radio.App",
        ];

        var violations = new List<string>();
        foreach (string rel in guardedDirs)
        {
            string full = Path.Combine(root, rel);
            foreach (string file in Directory.EnumerateFiles(full, "*.cs", SearchOption.AllDirectories))
            {
                string norm = file.Replace('\\', '/');
                if (norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                    || norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                    || norm.EndsWith("/App.axaml.cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string text = File.ReadAllText(file);
                if (text.Contains("Awc.Plugin.", StringComparison.Ordinal))
                {
                    violations.Add(Path.GetRelativePath(root, file));
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Concrete plugin references found outside composition roots:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void SharedLibraryCsprojFiles_NeverReferencePluginProjects()
    {
        string root = FindDesktopRoot();
        string[] guardedCsproj =
        [
            "src/Awc.Core/Awc.Core.csproj",
            "src/Awc.Audio/Awc.Audio.csproj",
            "src/Awc.Radio.Engine/Awc.Radio.Engine.csproj",
            "src/Awc.UI.Common/Awc.UI.Common.csproj",
        ];

        foreach (string rel in guardedCsproj)
        {
            string content = File.ReadAllText(Path.Combine(root, rel));
            Assert.DoesNotContain("Plugins\\", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Plugins/", content, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class FakeGamePlugin : IGamePlugin
    {
        public string GameId => "fake";
        public string DisplayName => "Fake Game";
        public GameCapabilities Capabilities => GameCapabilities.DirectorySource;
        public GameSourceKind SourceKind => GameSourceKind.Directory;
        public IReadOnlyList<string> FileExtensions { get; } = [".fake"];
        public bool CanOpen(string path) => path.EndsWith(".fake", StringComparison.OrdinalIgnoreCase);
        public IGameDataArchive Open(string path) => new FakeArchive();
    }

    private sealed class FakeArchive : IGameDataArchive
    {
        public string GameId => "fake";
        public IEnumerable<IAudioEntryHandle> EnumerateAudio(Action<double, string>? progress = null, CancellationToken cancellationToken = default)
        {
            progress?.Invoke(1.0, "done");
            yield return new FakeHandle(new FakeEntry());
        }
        public Stream OpenAudio(IAudioEntryHandle handle) => new MemoryStream([1, 2, 3, 4], writable: false);
        public void Dispose() { }
    }

    private sealed record FakeHandle(IAudioEntry Entry) : IAudioEntryHandle
    {
        public int Channel => 0;
        public string Source => "fake.fake";
        public long BaseOffset => 0;
        public string Kind => "fake";
    }

    private sealed class FakeEntry : IAudioEntry
    {
        public string Name => "clip.wav";
        public uint Id => 7;
        public AudioCodec Codec => AudioCodec.Pcm16;
        public string CodecName => "PCM16";
        public int SampleRate => 48000;
        public int Channels => 2;
        public uint HeaderSamples => 2;
        public short Headroom => 0;
        public uint? Peak => null;
        public double EstimatedSeconds => 0.01;
        public IReadOnlyList<AudioRawChunk> RawChunks => [];
        public AudioLoopInfo Loop => default;
        public string GroupPath => "sfx/fake";
    }

    [Fact]
    public void FakeGamePlugin_PlugsInWithMinimalCapabilities()
    {
        var fake = new FakeGamePlugin();
        Assert.True(fake.HasCapability(GameCapabilities.DirectorySource));
        Assert.False(fake.HasCapability(GameCapabilities.InteractiveScore));
        Assert.False(fake.HasCapability(GameCapabilities.LiveRadio));
        Assert.False(fake.HasCapability(GameCapabilities.RawArchiveBrowser));

        using var archive = fake.Open("sample.fake");
        double lastProgress = 0;
        var entries = archive.EnumerateAudio((p, _) => lastProgress = p).ToList();
        Assert.Single(entries);
        Assert.Equal(1.0, lastProgress);
        Assert.Equal("sfx/fake", entries[0].Entry.GroupPath);
        using var data = archive.OpenAudio(entries[0]);
        Assert.Equal(4, data.Length);
    }
}

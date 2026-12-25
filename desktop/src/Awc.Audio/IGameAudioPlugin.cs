using Awc.Core.Games;

namespace Awc.Audio;

/// <summary>
/// Audio-layer companion to <see cref="IGamePlugin"/> keeping <c>Awc.Core</c> free of
/// <c>Awc.Audio</c> / SoundFlow dependencies.
/// </summary>
public interface IGameAudioPlugin
{
    /// <summary>Opens a random-access Opus packet source for an entry, or null if not Opus or unavailable.</summary>
    IAwcOpusPacketSource? OpenOpusPackets(IGameDataArchive archive, IAudioEntryHandle handle, bool applyHeadroom = true);

    /// <summary>Optional plugin-specific decoded WAV/PCM stream override; default pipeline uses OpenAudio + AwcCodecs + FFmpeg.</summary>
    Stream? OpenDecodedStream(IGameDataArchive archive, IAudioEntryHandle handle) => null;
}

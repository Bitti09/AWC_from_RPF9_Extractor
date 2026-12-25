using Awc.Core.Games;
using Awc.Plugin.Rage.Mission;
using Xunit;

namespace Awc.Tests;

public sealed class MissionScriptParserTests
{
    [Fact]
    public void ParseScriptCalls_ResolvesSwitchHelperAndSeparatesVerbs()
    {
        const string sample = """
            var func_10(arg0)
            {
                switch (arg0)
                {
                    case 0:
                        local0 = { .d_0 = 0x11111111 };
                        break;
                    case 1:
                        local0 = { .d_0 = 0x22222222 };
                        break;
                    case 10:
                        local0 = { .d_0 = 0x33333333 };
                        break;
                }
            }
            void main()
            {
                AUDIO::PREPARE_MUSIC_EVENT(func_10(1));
                AUDIO::_TRIGGER_MUSIC_EVENT(func_10(0xA));
                AUDIO::_TRIGGER_MUSIC_EVENT(func_10(0));
                AUDIO::CANCEL_MUSIC_EVENT(func_10(1));
            }
            """;

        var (_, orderedHashes, calls, prepareCount, cancelCount) = MissionMixEngine.ParseScriptCalls(sample, "spark");

        Assert.Equal(1, prepareCount);
        Assert.Equal(1, cancelCount);
        Assert.Equal(4, calls.Count);
        Assert.Equal(new ScriptMusicCall(ScriptMusicAction.Prepare, 0x22222222u, calls[0].Offset), calls[0]);
        Assert.Equal(new ScriptMusicCall(ScriptMusicAction.Trigger, 0x33333333u, calls[1].Offset), calls[1]);
        Assert.Equal(new ScriptMusicCall(ScriptMusicAction.Trigger, 0x11111111u, calls[2].Offset), calls[2]);
        Assert.Equal(new ScriptMusicCall(ScriptMusicAction.Cancel, 0x22222222u, calls[3].Offset), calls[3]);
        // TRIGGER hashes appear first in actual call order (0x33333333 before 0x11111111).
        Assert.Equal(0x33333333u, orderedHashes[0]);
        Assert.Equal(0x11111111u, orderedHashes[1]);
    }
}

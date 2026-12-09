using System.Threading.Channels;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

public sealed partial class SharedSpeechPreparationTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "SpeechToolProtocol")]
    [Fact]
    public async Task PreparedOnlyWorkerReportsNamedAssemblyGenericRecordingAndMissingAudio()
    {
        string pack=Path.Combine(directory,"recordings");
        const string before="即将进入", after="城区，请注意减速慢行。", generic="即将进入城区，请注意减速慢行。";
        await SpeechPackBuilder.BuildAsync(pack,"model","voice",[before,after,generic],
            (_,_)=>Task.FromResult(new byte[]{1,0}),cancellationToken:Token);
        await SpeechPackBuilder.BuildAsync(Path.Combine(pack,"CityNames"),"model","voice",["Oslo"],
            (_,_)=>Task.FromResult(new byte[]{4,0}),cancellationToken:Token);
        await using var worker=new KokoroSpeechProcess(new SpeechOptions
        {
            Enabled=true,PreparedSpeechOnly=true,PackDirectory=pack,
            CacheDirectory=Path.Combine(directory,"audio"),WorkerPath=typeof(SpeechPack).Assembly.Location
        });
        SpeechUtterance Utterance(string name)=>new(before+name+after,new(Names:new NamedSpeech(before,name,after,generic)
            { AllowRecordedFallback = true }));
        var named=await worker.PrepareAsync(Utterance("Oslo"),Token);
        Assert.Equal(Utterance("Oslo").Text,named.SpokenText);
        Assert.Equal(SpeechAudioSource.RecordedFragments,named.Source);
        Assert.Equal(new byte[]{1,0,4,0,1,0},PcmAudio.Read(named.File));
        var fallback=await worker.PrepareAsync(Utterance("No recording"),Token);
        Assert.Equal(generic,fallback.SpokenText);
        Assert.Equal(SpeechAudioSource.RecordedFallback,fallback.Source);
        var absent=await Assert.ThrowsAsync<SpeechUnavailableException>(()=>worker.PrepareAsync(new("没有录音"),Token));
        Assert.Equal(SpeechUnavailableReason.MissingRecording,absent.Reason);
    }
}

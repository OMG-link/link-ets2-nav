using System.Threading.Channels;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

public sealed partial class SharedSpeechPreparationTests
{
    [Trait("Group", "SpeechAssets")]
    [Fact]
    public async Task SelectionValidatesAllFragmentsAndOnlyStartupCreatesTheSnapshot()
    {
        string pack=Path.Combine(directory,"pack");
        string journey=Path.Combine(pack,"Journey");
        await SpeechPackBuilder.BuildAsync(journey,"model","voice",["clause"],(_,_)=>Task.FromResult(new byte[]{1,0,2,0}),cancellationToken:Token);
        var settings=new SpeechPackSettings(directory);
        await settings.SaveAsync(pack,Token);
        Assert.False(Directory.Exists(settings.ResourceCache));
        await using var speech = new ReloadableSpeech(new() { PackDirectory = pack }, settings);
        string snapshot = Assert.Single(Directory.GetDirectories(settings.ResourceCache));
        var pinned=SpeechPackResources.ValidateSource(Path.Combine(snapshot,"Journey"), TestContext.Current.CancellationToken).Fixed;
        string configuration = Path.Combine(directory, "Settings", "LinkEts2Nav.Speech.json");
        string before = File.ReadAllText(configuration);
        var original=SpeechPackResources.ValidateSource(journey, TestContext.Current.CancellationToken).Fixed;
        File.WriteAllBytes(original["clause"],[1,2,3]);
        await Assert.ThrowsAsync<InvalidDataException>(()=>settings.SaveAsync(pack,Token));
        Assert.Equal(before, File.ReadAllText(configuration));
        Assert.Equal(new byte[]{1,0,2,0},PcmAudio.Read(pinned["clause"]));
    }

    [Trait("Group", "SpeechAssets")]
    [Fact]
    public async Task ARecordingCacheWriteFaultDoesNotSelectTheVoiceOrBecomeUnavailable()
    {
        string pack=Path.Combine(directory,"recordings");
        await SpeechPackBuilder.BuildAsync(pack,"model","voice",["提示。"],
            (_,_)=>Task.FromResult(new byte[]{1,0}),cancellationToken:Token);
        string blocked=Path.Combine(directory,"not-a-directory");
        File.WriteAllText(blocked,"occupied");
        var source=new SpeechPack(pack,blocked);
        Assert.ThrowsAny<IOException>(()=>source.Generate("提示。",_=>throw new InvalidOperationException("Local fallback was attempted")));
    }
}

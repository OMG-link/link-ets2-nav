using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;
namespace LinkEts2Nav.UnitTests;

[Trait("Group", "GuidancePlayback")]
public sealed class ReloadableSpeechHandoffTests:IDisposable
{
    private readonly string directory=Path.Combine(Path.GetTempPath(),"speech-handoff-"+Guid.NewGuid().ToString("N"));
    [Fact]
    public async Task SelectionDoesNotInterruptAnInFlightWorkerOrChangeNamesUntilRestart()
    {
        var token = TestContext.Current.CancellationToken;
        var yard = new SpeechValues.CompanyName("Tree-ET");
        var city = new SpeechValues.CityName("Paris");
        var old = await Pack("old", city.AudioKey);
        var next = await Pack("next", yard.AudioKey);
        var settings = new SpeechPackSettings(directory);
        var worker = new Worker();
        await using (var speech = new ReloadableSpeech(new() { PackDirectory = old, PreparedSpeechOnly = true },
            settings, create: _ => worker))
        {
            var generating = speech.SynthesizeAsync("test", token);
            var validation = Task.Run(() => (speech.CanSpeakName(yard), speech.CanSpeakName(city)), token);
            Assert.Equal((false, true), await validation.WaitAsync(TimeSpan.FromSeconds(3), token));
            await settings.SaveAsync(next, token);
            Assert.Equal(old, settings.ActiveDirectory);
            Assert.False(generating.IsCompleted);
            Assert.False(worker.Disposed);
            Assert.True(speech.CanSpeakName(city));
            worker.Completion.SetResult("old.wav");
            Assert.Equal("old.wav", await generating);
        }
        Assert.True(worker.Disposed);
        await using var restarted = new ReloadableSpeech(new() { PackDirectory = settings.Read().ResolvedDirectory, PreparedSpeechOnly = true },
            settings, create: _ => new Worker());
        Assert.True(restarted.CanSpeakName(yard));
        Assert.False(restarted.CanSpeakName(city));
    }

    private async Task<string> Pack(string name, string text)
    {
        string path = Path.Combine(directory, name);
        await SpeechPackBuilder.BuildAsync(path, "model", "voice", [text], (_, _) => Task.FromResult(new byte[] { 1, 0 }),
            cancellationToken: TestContext.Current.CancellationToken);
        return path;
    }

    private sealed class Worker : ISpeechSynthesizer
    {
        internal TaskCompletionSource<string> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed { get; private set; }
        public Task<string> SynthesizeAsync(string text, CancellationToken token) => Completion.Task.WaitAsync(token);
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}

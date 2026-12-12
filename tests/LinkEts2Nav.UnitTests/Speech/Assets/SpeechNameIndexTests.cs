using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;
using HostPackFormat = LinkEts2Nav.Runtime.SpeechFiles.SpeechPackFormat;
using KokoroSpeechData = LinkEts2Nav.Runtime.SpeechFiles.KokoroSpeechData;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "SpeechAssets")]
public sealed class SpeechNameIndexTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("speech-name-index-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChoosesValidatedNamesFromRecordingsCacheAndPronunciation(bool preparedOnly)
    {
        var yard = new SpeechValues.CompanyName("Tree-ET");
        var city = new SpeechValues.CityName("Paris");
        var composed = new SpeechValues.CompanyName("Composed");
        var cached = new SpeechValues.CompanyName("Cached");
        var changedModel = new SpeechValues.CompanyName("Other");
        var missing = new SpeechValues.CityName("Missing");
        var invalid = new SpeechValues.CityName("Invalid");
        var late = new SpeechValues.CityName("Later");
        string pack = Path.Combine(root, "pack");
        var manifest = await SpeechPackBuilder.BuildAsync(pack, "test", "voice", [yard.AudioKey, composed.AudioKey],
            (_, _) => Task.FromResult(new byte[] { 1, 0 }), cancellationToken: Token);
        File.WriteAllText(Path.Combine(pack, "manifest.json"), JsonSerializer.Serialize(manifest with
        {
            Entries = manifest.Entries.Select(entry => entry with { Composed = entry.Text == composed.AudioKey }).ToArray()
        }));
        string model = WriteModel();
        string cache = Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;
        var data = new KokoroSpeechData(model, "zf_067", 2);
        WriteCached(data, cache, cached.Text);
        WriteCached(new KokoroSpeechData(model, "zf_067", 3), cache, changedModel.Text);
        WriteCached(data, cache, invalid.Text, correctHash: false);

        // Files suffice for the rule check. No native inference session is loaded for this model.
        Assert.False(data.ReadPronunciation().CanSpeak(yard.Text));
        await using var speech = new ReloadableSpeech(new()
        {
            PackDirectory = pack, ModelDirectory = model, CacheDirectory = cache, PreparedSpeechOnly = preparedOnly
        }, new(root));
        Assert.True(speech.CanSpeakName(yard));
        Assert.False(speech.CanSpeakName(composed));
        Assert.False(speech.CanSpeakName(missing));
        Assert.False(speech.CanSpeakName(invalid));
        Assert.False(speech.CanSpeakName(changedModel));
        Assert.Equal(!preparedOnly, speech.CanSpeakName(city));
        Assert.Equal(!preparedOnly, speech.CanSpeakName(cached));

        Assert.False(speech.CanSpeakName(late));
        string wave = WriteCached(data, cache, late.Text);
        if (!preparedOnly)
        {
            await Until(() => speech.CanSpeakName(late));
            File.Delete(wave);
            await Until(() => !speech.CanSpeakName(late));
        }
        else Assert.False(speech.CanSpeakName(late));
    }

    private string WriteModel()
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "model")).FullName;
        File.WriteAllText(Path.Combine(directory, "model.onnx"), "fingerprint fixture");
        File.WriteAllText(Path.Combine(directory, "voices.bin"), "voice fixture");
        File.WriteAllText(Path.Combine(directory, "tokens.txt"), "a 0\n");
        File.WriteAllText(Path.Combine(directory, "lexicon-us-en.txt"), "tree a\nparis a\n");
        File.WriteAllText(Path.Combine(directory, "lexicon-zh.txt"), "货 a\n场 a\n城 a\n区 a\n");
        return directory;
    }

    private static string WriteCached(KokoroSpeechData model, string cache, string text, bool correctHash = true)
    {
        string key = model.CacheKey(text);
        string file = Path.Combine(cache, key + ".wav");
        string temporaryWave = file + ".tmp.wav";
        PcmAudio.Write(temporaryWave, [2, 0]);
        string temporary = Path.Combine(cache, key + ".tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(new KokoroSpeechData.CacheEntry(
            key, model.Fingerprint, text, "zf_067", 36, correctHash ? HostPackFormat.HashFile(temporaryWave) : "invalid")));
        File.Move(temporaryWave, file);
        File.Move(temporary, Path.ChangeExtension(file, ".json"));
        return file;
    }

    private static async Task Until(Func<bool> test)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (!test()) await Task.Delay(10, deadline.Token);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}

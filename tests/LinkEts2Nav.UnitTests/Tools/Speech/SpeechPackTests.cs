using System.Text.Json;
using LinkEts2Nav.Speech;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "SpeechAssets")]
public sealed class SpeechPackTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "nav-pack-" + Guid.NewGuid().ToString("N"));
    private string Pack => Path.Combine(root, "pack");
    private string Cache => Path.Combine(root, "cache");
    private readonly List<string> localRequests = [];

    private PackEntry Entry(string text, byte[] samples)
    {
        string name = SpeechPack.FileName(text), path = Path.Combine(Pack, name);
        PcmAudio.Write(path, samples);
        return new(text, name, SpeechPack.Hash(File.ReadAllBytes(path)));
    }
    private SpeechPack Create(params PackEntry[] entries)
    {
        Directory.CreateDirectory(Pack);
        File.WriteAllText(Path.Combine(Pack, "manifest.json"),
            JsonSerializer.Serialize(new PackManifest(1, "test-model", "test-voice", entries)));
        return new(Pack, Cache);
    }
    private (string Path, bool CacheHit) Local(string text)
    {
        localRequests.Add(text);
        string path = Path.Combine(Cache, SpeechPack.FileName(text));
        if (File.Exists(path)) return (path, true);
        PcmAudio.Write(path, text == "五百" ? [1, 0, 2, 0] : [9, 0]);
        return (path, false);
    }

    [Theory]
    [InlineData(1000, "一千")]
    [InlineData(1050, "一千零五十")]
    [InlineData(2000, "二千")]
    [InlineData(2150, "二千一百五十")]
    public void NavigationDistancesSupportThousands(int value, string expected)
        => Assert.Equal(expected, SpeechPack.Number(value));

    [Fact]
    public void CommonSentenceUsesCloudFileWithoutLocalInferenceAndRepairsCache()
    {
        const string text = "五百米处，有测速照相，限速九十。";
        var pack = Create(Entry(text, [10, 0, 11, 0]));
        var first = pack.Generate(text, Local);
        Assert.Empty(localRequests);
        Assert.StartsWith(Cache, first.Path);
        Assert.Equal(new byte[] { 10, 0, 11, 0 }, PcmAudio.Read(first.Path));
        Assert.True(pack.Generate(text, Local).CacheHit);
        File.WriteAllText(first.Path, "broken");
        Assert.False(pack.Generate(text, Local).CacheHit);
        Assert.Equal(new byte[] { 10, 0, 11, 0 }, PcmAudio.Read(first.Path));
    }

    [Fact]
    public void SpecialLimitJoinsOnlyLocalNumbersInCorrectOrderAndReusesCache()
    {
        var pack = Create(Entry("米处，有测速照相，限速", [3, 0, 4, 0]));
        const string text = "五百米处，有测速照相，限速六十五。";
        var first = pack.Generate(text, Local);
        Assert.Equal(new[] { "五百", "六十五" }, localRequests);
        Assert.Equal(new byte[] { 1, 0, 2, 0, 3, 0, 4, 0, 9, 0 }, PcmAudio.Read(first.Path));
        var second = pack.Generate(text, Local);
        Assert.Equal(first.Path, second.Path);
        Assert.True(second.CacheHit);
        File.WriteAllText(first.Path, "broken");
        Assert.False(pack.Generate(text, Local).CacheHit);
        // Updating cloud content invalidates the combined cache.
        pack = Create(Entry("米处，有测速照相，限速", [6, 0]));
        Assert.NotEqual(first.Path, pack.Generate(text, Local).Path);
    }

    [Fact]
    public void SpecialDistanceWithoutLimitUsesNumberAndCloudTemplate()
    {
        var pack = Create(Entry("米处，有测速照相。", [4, 0]));
        var result = pack.Generate("三百米处，有测速照相。", Local);
        Assert.Equal("三百", Assert.Single(localRequests));
        Assert.Equal(new byte[] { 9, 0, 4, 0 }, PcmAudio.Read(result.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CorruptOrEscapingManifestFallsBackToWholeLocalSentence(bool traversal)
    {
        const string text = "五百米处，有测速照相。";
        var entry = Entry(text, [1, 0]);
        if (traversal) entry = entry with { File = "../outside.wav" };
        else File.WriteAllText(Path.Combine(Pack, entry.File), "corrupt");
        var pack = Create(entry);
        var result = pack.Generate(text, Local);
        Assert.Equal(text, Assert.Single(localRequests));
        Assert.StartsWith(Cache, result.Path);
    }

    [Fact]
    public void MissingFragmentsOrPackUseWholeLocalSentence()
    {
        var pack = Create(Entry("不相关模板。", [1, 0]));
        const string text = "五百米处，有测速照相，限速六十五。";
        pack.Generate(text, Local);
        Assert.Equal(text, Assert.Single(localRequests));
        localRequests.Clear();
        new SpeechPack(null, Cache).Generate(text, Local);
        Assert.Equal(text, Assert.Single(localRequests));
    }

    [Fact]
    public void InvalidPcmDoesNotCreateOutputAndInvalidWaveIsRejected()
    {
        string path = Path.Combine(root, "bad.wav");
        Assert.Throws<InvalidDataException>(() => PcmAudio.Write(path, [1]));
        Directory.CreateDirectory(root);
        File.WriteAllText(path, "not-wave");
        Assert.Throws<InvalidDataException>(() => PcmAudio.Read(path));
    }

    [Theory]
    [InlineData(10, "十")]
    [InlineData(20, "二十")]
    [InlineData(65, "六十五")]
    [InlineData(100, "一百")]
    [InlineData(105, "一百零五")]
    [InlineData(110, "一百一十")]
    public void PackNumbersAndAllCommonCombinationsAreWellFormed(int number, string expected)
    {
        Assert.Equal(expected, SpeechPack.Number(number));
        Assert.Equal(SpeechPack.DefaultTexts().Count(), SpeechPack.DefaultTexts().Distinct().Count());
        Assert.NotEmpty(SpeechPack.DefaultTexts());
        Assert.Contains("两百米处，有测速照相，限速九十。", SpeechPack.DefaultTexts());
    }

    [Fact]
    public void NullManifestEntriesFallBackWithoutCrashingTheWorker()
    {
        Directory.CreateDirectory(Pack);
        File.WriteAllText(Path.Combine(Pack, "manifest.json"), """{"Schema":1,"Model":"test","Voice":"test","Entries":null}""");
        new SpeechPack(Pack, Cache).Generate("前方有测速照相。", Local);
        Assert.Equal("前方有测速照相。", Assert.Single(localRequests));
    }
    [Theory]
    [InlineData("两百米内，有测速照相，限速一百一十。", "米内，有测速照相，限速", true)]
    [InlineData("前方有测速照相，限速一百一十。", "前方有测速照相，限速", false)]
    public void SpecialLimitsSupportLateWarningTemplates(string text, string fragment, bool distance)
    {
        var pack = Create(Entry(fragment, [3, 0]));
        var result = pack.Generate(text, Local);
        Assert.Equal(distance ? new[] { "两百", "一百一十" } : new[] { "一百一十" }, localRequests);
        Assert.Equal(distance ? new byte[] { 9, 0, 3, 0, 9, 0 } : new byte[] { 3, 0, 9, 0 }, PcmAudio.Read(result.Path));
    }

    [Fact]
    public void DefaultPackCoversAllWarningFormsWithoutUnitsAndStopsAt100()
    {
        Assert.Equal(new[] { 30, 40, 50, 60, 70, 80, 90, 100 }, SpeechPack.CommonLimits);
        var texts = SpeechPack.DefaultTexts().ToArray();
        Assert.DoesNotContain(texts, text => text.Contains("测速照相") && (text.Contains("公里") || text.Contains("一百一十")));
        foreach (string prefix in new[] { "五百米处，有测速照相", "两百米处，有测速照相", "两百米内，有测速照相", "前方有测速照相" })
            foreach (int limit in SpeechPack.CommonLimits)
                Assert.Contains(prefix + "，限速" + SpeechPack.Number(limit) + "。", texts);
    }
    [Theory]
    [InlineData("五百米后，进入")]
    [InlineData("两百米后，进入")]
    [InlineData("即将进入")]
    public void CityNameUsesCloudFragmentBetweenLocalChinesePieces(string prefix)
    {
        const string name="Patreksfjörður",suffix="城区，请注意减速慢行。";
        string names=Path.Combine(Pack,"CityNames");Directory.CreateDirectory(names);
        string file=SpeechPack.FileName(name);PcmAudio.Write(Path.Combine(names,file),[3,0,4,0]);
        var entry=new PackEntry(name,file,SpeechPack.Hash(File.ReadAllBytes(Path.Combine(names,file))));
        File.WriteAllText(Path.Combine(names,"manifest.json"),JsonSerializer.Serialize(new PackManifest(1,"qwen","voice",[entry])));
        var pack=new SpeechPack(Pack,Cache);string text=prefix+name+suffix;
        var result=pack.Generate(text,Local);
        Assert.Equal(new[]{prefix,suffix},localRequests);
        Assert.Equal(new byte[]{9,0,3,0,4,0,9,0},PcmAudio.Read(result.Path));
        Assert.True(pack.Generate(text,Local).CacheHit);
        Assert.DoesNotContain(localRequests,t=>t.Contains(name));
        File.WriteAllText(Path.Combine(names,file),"corrupt");
        var fallback=pack.Generate(text,Local);
        Assert.Equal(prefix+suffix,localRequests.Last());Assert.DoesNotContain(localRequests,t=>t.Contains(name));
    }
    [Fact]
    public void CompanyNameUsesExactValidatedClipAndMissingClipNeverReachesLocalVoice()
    {
        const string name="Stórmarkaður",text="到达Stórmarkaður货场附近，本次导航结束。";
        string names=Path.Combine(Pack,"CityNames");Directory.CreateDirectory(names);
        string file=SpeechPack.FileName(name);PcmAudio.Write(Path.Combine(names,file),[3,0,4,0]);
        var entry=new PackEntry(name,file,SpeechPack.Hash(File.ReadAllBytes(Path.Combine(names,file))));
        File.WriteAllText(Path.Combine(names,"manifest.json"),JsonSerializer.Serialize(new PackManifest(1,"external","voice",[entry])));
        var result=new SpeechPack(Pack,Cache).Generate(text,Local);
        Assert.Equal(new[]{"到达","货场附近，本次导航结束。"},localRequests);
        Assert.Equal(new byte[]{9,0,3,0,4,0,9,0},PcmAudio.Read(result.Path));
        localRequests.Clear();File.Delete(Path.Combine(names,file));
        new SpeechPack(Pack,Cache).Generate(text,Local);
        Assert.Equal("到达目的地附近，导航结束。",Assert.Single(localRequests));
    }

    [Theory]
    [InlineData("右转，然后五十米到达")]
    [InlineData("右转，然后到达")]
    public void ThenCompanyArrivalUsesNameClipAndRetainsFirstActionOnFallback(string prefix)
    {
        const string name="Stórmarkaður";
        string names=Path.Combine(Pack,"CityNames");Directory.CreateDirectory(names);
        string file=SpeechPack.FileName(name);PcmAudio.Write(Path.Combine(names,file),[3,0]);
        var entry=new PackEntry(name,file,SpeechPack.Hash(File.ReadAllBytes(Path.Combine(names,file))));
        File.WriteAllText(Path.Combine(names,"manifest.json"),JsonSerializer.Serialize(new PackManifest(1,"external","voice",[entry])));
        var result=new SpeechPack(Pack,Cache).Generate(prefix+name+"货场。",Local);
        Assert.Equal(new[]{prefix,"货场。"},localRequests);
        Assert.Equal(new byte[]{9,0,3,0,9,0},PcmAudio.Read(result.Path));
        localRequests.Clear();File.Delete(Path.Combine(names,file));
        new SpeechPack(Pack,Cache).Generate(prefix+name+"货场。",Local);
        Assert.Equal(prefix+"目的地。",Assert.Single(localRequests));
    }

    [Fact]
    public void MissingNameNeverSendsTheForeignWordToLocalSynthesis()
    {
        new SpeechPack(Pack,Cache).Generate("五百米后，进入Þórshöfn城区，请注意减速慢行。",Local);
        Assert.Equal("五百米后，进入城区，请注意减速慢行。",Assert.Single(localRequests));
    }

    private void NameClips(params (string Name,byte[] Samples)[] names)
    {
        string directory=Path.Combine(Pack,"CityNames");Directory.CreateDirectory(directory);
        var entries=names.Select(n=>
        {
            string file=SpeechPack.FileName(n.Name);PcmAudio.Write(Path.Combine(directory,file),n.Samples);
            return new PackEntry(n.Name,file,SpeechPack.Hash(File.ReadAllBytes(Path.Combine(directory,file))));
        }).ToArray();
        File.WriteAllText(Path.Combine(directory,"manifest.json"),JsonSerializer.Serialize(new PackManifest(1,"external","voice",entries)));
    }

    [Theory]
    [InlineData("一百米后，")]
    [InlineData("")]
    [InlineData("即将")]
    [InlineData("一点二公里后，")]
    public void FerryNamesAreJoinedInSailingOrderWithoutForeignWordsReachingLocalVoice(string prefix)
    {
        const string from="Brjánslækur",to="Stykkishólmur";
        NameClips((from,[1,0]),(to,[2,0]));
        var pack=new SpeechPack(Pack,Cache);
        string text=prefix+"进入"+from+"码头，乘坐前往"+to+"的轮渡。";
        var result=pack.Generate(text,Local);
        Assert.Equal(new[]{prefix+"进入","码头，乘坐前往","的轮渡。"},localRequests);
        Assert.Equal(new byte[]{9,0,1,0,9,0,2,0,9,0},PcmAudio.Read(result.Path));
        Assert.True(pack.Generate(text,Local).CacheHit);
        Assert.DoesNotContain(localRequests,t=>t.Contains(from)||t.Contains(to));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EitherMissingFerryNameUsesOneGenericSentence(bool sourcePresent)
    {
        NameClips((sourcePresent?"Brjánslækur":"Stykkishólmur",[1,0]));
        new SpeechPack(Pack,Cache).Generate("一百米后，进入Brjánslækur码头，乘坐前往Stykkishólmur的轮渡。",Local);
        Assert.Equal("一百米后，进入码头，按导航方向乘坐轮渡。",Assert.Single(localRequests));
    }

    [Fact]
    public void UpdatedFerryNameInvalidatesCompositionAndCorruptionFallsBackBeforeLocalPieces()
    {
        const string from="Brjánslækur",to="Stykkishólmur",text="进入Brjánslækur码头，乘坐前往Stykkishólmur的轮渡。";
        NameClips((from,[1,0]),(to,[2,0]));var pack=new SpeechPack(Pack,Cache);
        string first=pack.Generate(text,Local).Path;
        NameClips((from,[1,0]),(to,[3,0]));string second=pack.Generate(text,Local).Path;
        Assert.NotEqual(first,second);Assert.Equal(new byte[]{9,0,1,0,9,0,3,0,9,0},PcmAudio.Read(second));
        localRequests.Clear();File.WriteAllText(Path.Combine(Pack,"CityNames",SpeechPack.FileName(to)),"broken");
        pack.Generate(text,Local);
        Assert.Equal("进入码头，按导航方向乘坐轮渡。",Assert.Single(localRequests));
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}

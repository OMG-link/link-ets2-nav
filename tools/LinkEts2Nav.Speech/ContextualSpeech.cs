using System.Text;
using System.Text.Json;

namespace LinkEts2Nav.Speech;

public sealed record ContextFragment(string Text,string CarrierText,string[] FilledWords,int StartChar,int EndChar);
public sealed record ContextPlan(int Schema,ContextFragment[] Items);
public sealed record TimestampOutput(JsonElement Output,long ReceivedSamples);
public sealed record ContextTimestamps(int Schema,string SourceText,string PcmSha256,TimestampOutput[] Events)
{
    public string? DedicatedPlan { get; init; }
}
public sealed record ContextSlice(int StartSample,int EndSample,string Method);

/// <summary>Generate complete carrier sentences, then extract fragments at verified word boundaries.</summary>
public static class ContextualSpeech
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented=true };

    internal static string DedicatedId(string source, IEnumerable<ContextFragment> targets) =>
        SpeechPack.Hash(JsonSerializer.SerializeToUtf8Bytes(new { source,
            targets = targets.OrderBy(part => part.Text, StringComparer.Ordinal).ToArray() }));

    private static ContextTimestamps ReadDedicatedTiming(string directory, string source, string expectedPlan)
    {
        string path = Path.Combine(directory, SpeechPack.FileName(source) + ".timestamps.json");
        var timing = JsonSerializer.Deserialize<ContextTimestamps>(File.ReadAllText(path));
        if (timing is null || timing.DedicatedPlan != expectedPlan)
            throw new InvalidDataException($"Recording has no matching dedicated cut plan for {source}.");
        return timing;
    }
    public static ContextPlan ReadPlan(string? file=null)
    {
        using var stream=file is null?typeof(ContextualSpeech).Assembly.GetManifestResourceStream("LinkEts2Nav.Speech.contextual-fragments.json")!
            :File.OpenRead(file);
        var plan=JsonSerializer.Deserialize<ContextPlan>(stream);
        if(plan is not {Schema:1,Items:not null} || plan.Items.Length < 1
            ||plan.Items.Any(f=>f is null)||plan.Items.Select(f=>f.Text).Distinct(StringComparer.Ordinal).Count()!=plan.Items.Length)
            throw new InvalidDataException("Invalid contextual fragment plan.");
        foreach(var f in plan.Items)
            if(string.IsNullOrWhiteSpace(f.Text)||string.IsNullOrWhiteSpace(f.CarrierText)||f.CarrierText.Length>2048
                ||f.StartChar<0||f.EndChar>f.CarrierText.Length||f.EndChar<=f.StartChar
                ||f.CarrierText[f.StartChar..f.EndChar]!=f.Text||f.FilledWords is null||f.FilledWords.Length==0
                ||f.FilledWords.Any(w=>string.IsNullOrWhiteSpace(w)||!f.CarrierText.Contains(w,StringComparison.Ordinal)))
                throw new InvalidDataException("Fragment text must match a real range of its complete carrier sentence.");
        return plan;
    }

    public static ContextSlice Locate(ContextFragment fragment,ContextTimestamps timestamps,byte[] pcm, bool voicedOnly = false)
    {
        if(timestamps.Schema!=1||timestamps.SourceText!=fragment.CarrierText||timestamps.PcmSha256!=SpeechPack.Hash(pcm)
            ||timestamps.Events is null)throw new InvalidDataException("Carrier audio/timestamp provenance mismatch.");
        var ends=timestamps.Events.Where(e=>e.Output.TryGetProperty("type",out var type)&&type.GetString()=="sentence-end").ToArray();
        if(ends.Length!=1)throw new InvalidDataException("Expected one timed carrier sentence; inspect preserved events before slicing multiple sentences.");
        var output=ends[0].Output;
        if(output.GetProperty("original_text").GetString()!=fragment.CarrierText)
            throw new InvalidDataException("Provider carrier text differs from requested text.");
        var sentence=output.GetProperty("sentence");
        if(sentence.GetProperty("index").GetInt32()!=0)throw new InvalidDataException("Unsupported carrier sentence index.");
        if (voicedOnly) return LocateVoiced(fragment, sentence, pcm.Length / 2);
        var covered=new bool[fragment.CarrierText.Length];
        int? first=null,last=null;int previousIndex=0,previousTime=0,textCursor=0;
        foreach(var word in sentence.GetProperty("words").EnumerateArray())
        {
            int beginIndex=word.GetProperty("begin_index").GetInt32(),endIndex=word.GetProperty("end_index").GetInt32();
            string text=word.GetProperty("text").GetString()??"";
            // Provider indices count spoken characters, while text can attach punctuation
            // to the next character. Recover raw text offsets by an exact sequential match.
            int a=textCursor,b=checked(a+text.Length);
            int begin=word.GetProperty("begin_time").GetInt32(),end=word.GetProperty("end_time").GetInt32();
            if(beginIndex<previousIndex||endIndex<=beginIndex||b<=a||b>fragment.CarrierText.Length||begin<previousTime||end<=begin
                ||begin<0||text!=fragment.CarrierText[a..b])
                throw new InvalidDataException("Non-monotone or mismatched provider word alignment.");
            previousIndex=endIndex;previousTime=end;textCursor=b;
            if(b<=fragment.StartChar||a>=fragment.EndChar)continue;
            if(a<fragment.StartChar||b>fragment.EndChar)throw new InvalidDataException("Fragment boundary would split a timed word.");
            first??=checked(begin*24);last=checked(end*24);
            for(int i=a;i<b;i++)covered[i]=true;
        }
        if(textCursor!=fragment.CarrierText.Length)throw new InvalidDataException("Provider words do not reconstruct the complete carrier text.");
        if(first is null||last is null)throw new InvalidDataException("No word timestamps for fragment.");
        for(int i=fragment.StartChar;i<fragment.EndChar;i++)
            if(char.IsLetterOrDigit(fragment.CarrierText[i])&&!covered[i])throw new InvalidDataException("Incomplete fragment word coverage.");
        int start=fragment.StartChar==0?0:first.Value,endSample=fragment.EndChar==fragment.CarrierText.Length?pcm.Length/2:last.Value;
        if(start<0||endSample<=start||endSample>pcm.Length/2)throw new InvalidDataException("Word timestamps exceed source PCM duration.");
        return new(start,endSample,"qwen-word-timestamps");
    }

    private static ContextSlice LocateVoiced(ContextFragment fragment, JsonElement sentence, int sampleCount)
    {
        // Timestamp text can omit punctuation or attach it to an adjoining word.
        // Match all sounded characters against the original positions before using a boundary.
        static bool HasVoice(char c) => !char.IsWhiteSpace(c) && !char.IsPunctuation(c);
        var expected = fragment.CarrierText.Select((character, index) => (character, index))
            .Where(value => HasVoice(value.character)).ToArray();
        int offset = 0, previousEnd = 0;
        int? first = null, last = null;
        foreach (var word in sentence.GetProperty("words").EnumerateArray())
        {
            var voiced = (word.GetProperty("text").GetString() ?? "").Where(HasVoice).ToArray();
            if (voiced.Length == 0) continue;
            int begin = checked(word.GetProperty("begin_time").GetInt32() * 24);
            int end = checked(word.GetProperty("end_time").GetInt32() * 24);
            if (begin < previousEnd || end <= begin || end > sampleCount ||
                voiced.Length > expected.Length - offset)
                throw new InvalidDataException("Invalid voiced word timing.");
            int startChar = expected[offset].index;
            foreach (char character in voiced)
                if (expected[offset++].character != character)
                    throw new InvalidDataException("Timed words do not match the carrier text.");
            int lastChar = expected[offset - 1].index;
            previousEnd = end;
            if (lastChar < fragment.StartChar || startChar >= fragment.EndChar) continue;
            if (startChar < fragment.StartChar || lastChar >= fragment.EndChar)
                throw new InvalidDataException("Fragment boundary would split a timed word.");
            first ??= begin;
            last = end;
        }
        if (offset != expected.Length || first is null || last is null)
            throw new InvalidDataException("Incomplete voiced word alignment.");
        return new(first.Value, last.Value, "qwen-word-timestamps");
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var options=new Dictionary<string,string>(StringComparer.Ordinal);
        for(int i=1;i<args.Length;i+=2)
            if(i+1>=args.Length||args[i] is not ("--plan" or "--output" or "--keys" or "--carriers" or "--cache")
                ||!options.TryAdd(args[i],args[i+1]))throw new ArgumentException("Unknown, repeated or incomplete context option.");
        string Required(string key)=>options.GetValueOrDefault(key)??throw new ArgumentException("Missing "+key);
        var plan=ReadPlan(options.GetValueOrDefault("--plan"));
        string output=Path.GetFullPath(Required("--output"));Directory.CreateDirectory(output);
        string[] carriers=plan.Items.Select(f=>f.CarrierText).Distinct(StringComparer.Ordinal).ToArray();
        if(args[0]=="--export-context-jobs")
        {
            await File.WriteAllTextAsync(Path.Combine(output,"contextual-fragments.json"),JsonSerializer.Serialize(plan,Json));
            await File.WriteAllLinesAsync(Path.Combine(output,"carrier-texts.txt"),carriers,new UTF8Encoding(false));
            var fragments=plan.Items.Select(f=>f.Text).ToHashSet(StringComparer.Ordinal);
            await File.WriteAllLinesAsync(Path.Combine(output,"direct-texts.txt"),SpeechTextCatalog.DefaultTexts.Where(t=>!fragments.Contains(t)),new UTF8Encoding(false));
            Console.WriteLine($"Context fragments: {plan.Items.Length}; complete carrier sentences: {carriers.Length}.");return 0;
        }
        var targets = plan.Items.ToLookup(part => part.CarrierText, StringComparer.Ordinal);
        var requests = carriers.ToDictionary(source => source, source => DedicatedId(source, targets[source]), StringComparer.Ordinal);
        var clips = new Dictionary<string, ContextClip>(StringComparer.Ordinal);
        string model, voice;
        if(args[0]=="--generate-context-pack")
        {
            model = QwenPackGenerator.Model;
            voice = QwenPackGenerator.Voice;
            var cache = new ContextClipCache(Path.GetFullPath(options.GetValueOrDefault("--cache") ?? output + ".fragment-cache"), model, voice);
            if (options.ContainsKey("--carriers"))
                throw new ArgumentException("Use --cache to retain verified clips. --carriers is an input for offline slicing.");
            string? key = null;
            foreach (var source in targets)
            {
                var missing = new List<ContextFragment>();
                foreach (var fragment in source)
                {
                    if (cache.Read(fragment.Text, fragment) is {} clip) clips.Add(fragment.Text, clip);
                    else missing.Add(fragment);
                }
                if (missing.Count == 0) continue;
                key ??= await QwenPackGenerator.ReadKeyAsync(Required("--keys"));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var events = new List<TimestampOutput>();
                byte[] pcm = await QwenPackGenerator.GenerateAsync(key, source.Key, timeout.Token, timestamps: true,
                    observeOutput: (item, samples) => events.Add(new(item, samples)));
                string request = requests[source.Key];
                var timing = new ContextTimestamps(1, source.Key, SpeechPack.Hash(pcm), events.ToArray());
                foreach (var fragment in missing)
                {
                    var clip = cache.Cut(fragment.Text, fragment, request, pcm, timing);
                    cache.Save(clip);
                    clips.Add(fragment.Text, clip);
                }
            }
        }
        else if(args[0]=="--slice-context-pack")
        {
            string sourceDirectory = Path.GetFullPath(Required("--carriers"));
            if (string.Equals(sourceDirectory, output, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("Carrier input and fragment output directories must differ.");
            var sourcePack = SpeechPackFormat.ReadManifest(Path.Combine(sourceDirectory, "manifest.json"));
            model = sourcePack.Model;
            voice = sourcePack.Voice;
            if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(voice))
                throw new InvalidDataException("Carrier recordings require a known model and voice.");
            var cache = new ContextClipCache(Path.GetFullPath(options.GetValueOrDefault("--cache") ?? output + ".fragment-cache"), model, voice);
            foreach (var source in targets)
            {
                var entry = sourcePack.Entries.Single(e => e.Text == source.Key);
                if (!NavigationSpeechPack.InVoice(entry, sourcePack))
                    throw new InvalidDataException("Carrier recording cannot be used as a fragment.");
                string request = requests[source.Key];
                var timing = ReadDedicatedTiming(sourceDirectory, source.Key, request);
                byte[] pcm = SpeechPackFormat.ReadEntry(sourceDirectory, entry);
                foreach (var fragment in source)
                {
                    var clip = cache.Cut(fragment.Text, fragment, request, pcm, timing);
                    cache.Save(clip);
                    clips.Add(fragment.Text, clip);
                }
            }
        }
        else throw new ArgumentException("Unknown contextual speech command.");
        var provenance = clips.Values.Select(clip =>
        {
            var p = clip.Provenance;
            return new { p.Fragment.Text, p.Fragment.CarrierText, p.Fragment.FilledWords, p.Fragment.StartChar, p.Fragment.EndChar,
                p.RecordingPlanId, p.SourcePcmSha256, p.Slice.StartSample, p.Slice.EndSample, SampleRate = 24000, p.Slice.Method, p.Model, p.Voice };
        });
        await SpeechPackBuilder.BuildAsync(output,model,voice,plan.Items.Select(i=>i.Text),
            (text,_)=>Task.FromResult(clips[text].Samples),Console.WriteLine,reuseCachedAudio:false);
        await File.WriteAllTextAsync(Path.Combine(output,"context-provenance.json"),JsonSerializer.Serialize(provenance,Json));
        Console.WriteLine("Context fragments ready: "+plan.Items.Length);return 0;
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

/// <summary>Only explicitly generated pack entries can override the local voice.</summary>
public sealed class SpeechPack(string? directory, string cacheDirectory)
{
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static string FileName(string text) => SpeechPackFormat.FileName(text);
    public static readonly int[] CommonLimits = [30, 40, 50, 60, 70, 80, 90, 100];
    public const string UncalibratedText = "正靠近未校准的探头，无法获取其监测方向，请减速慢行。";
    public static IEnumerable<string> DefaultTexts() => SpeechTextCatalog.DefaultTexts;

    public static string NavigationDistance(int meters)
    {
        if (meters < 1000) return Number(meters).Replace("二百", "两百", StringComparison.Ordinal) + "米";
        string text = Number(meters / 1000);
        string fraction = (meters % 1000).ToString("000", System.Globalization.CultureInfo.InvariantCulture).TrimEnd('0');
        if (fraction.Length > 0) text += "点" + string.Concat(fraction.Select(c => JourneySpeechText.Digits[c - '0']));
        if (fraction.Length == 0) text = meters / 1000 == 2 ? "两" : text.Replace("二百", "两百", StringComparison.Ordinal);
        return text + "公里";
    }

    public static string Number(int number)
    {
        if (number is < 1 or > 9999) throw new ArgumentOutOfRangeException(nameof(number));
        return JourneySpeechText.BelowTenThousand(number);
    }

    public (string Path, bool CacheHit) Generate(string text, Func<string, (string Path, bool CacheHit)> local,
        bool preparedOnly = false)
    {
        var result = Render(new(text, LegacyContent(text)), local, preparedOnly, legacy: true);
        return (result.Path,result.CacheHit);
    }

    internal sealed record Rendered(string Path,bool CacheHit,string SpokenText,SpeechAudioSource Source);

    internal Rendered Render(SpeechUtterance utterance, Func<string,(string Path,bool CacheHit)> local,
        bool preparedOnly, bool asFragment = false, bool legacy = false,
        Func<string, bool>? canSpeak = null, bool originalOnly = false)
    {
        string text = utterance.Text;
        if(preparedOnly)local = _ => throw new PreparedSpeechUnavailableException();
        PackManifest? pack = null;
        byte[]? exactSamples = null;
        string? exactHash = null;
        var exactSource = SpeechAudioSource.Recording;
        try
        {
            if(directory is not null&&File.Exists(Path.Combine(directory,"manifest.json")))
            {
                pack=SpeechPackFormat.ReadManifest(Path.Combine(directory,"manifest.json"));
                if(pack.Entries.SingleOrDefault(entry=>entry.Text==text) is {} exact)
                {
                    using var source=File.OpenRead(SpeechPackFormat.EntryPath(directory,exact));
                    SpeechPackFormat.Verify(source,exact.Sha256);
                    source.Position=0;
                    using var bytes=new MemoryStream();
                    source.CopyTo(bytes);
                    exactSamples=bytes.ToArray();exactHash=exact.Sha256;
                    if (exact.Composed) exactSource = SpeechAudioSource.RecordedFragments;
                }
            }
        }
        catch(Exception error) when(SpeechPackFormat.IsReadFailure(error))
        {Console.Error.WriteLine("Speech pack unavailable: "+error.GetType().Name);pack=null;}
        if(exactSamples is not null)
        {
            string target=Path.Combine(cacheDirectory,"qwen-"+exactHash+".wav");
            if(File.Exists(target)&&new FileInfo(target).Length==exactSamples.Length
                &&string.Equals(SpeechPackFormat.HashFile(target),exactHash,StringComparison.OrdinalIgnoreCase))
                return new(target,true,text,exactSource);
            using var source=new MemoryStream(exactSamples,false);
            PcmAudio.Copy(target,source);
            return new(target,false,text,exactSource);
        }

        var content=utterance.Content;
        if (content?.Template is { } use)
            return RenderTemplate(utterance, use, pack, local, canSpeak);
        if (directory is not null && RenderV1Fragments(utterance) is {} v1)
            return Audio(v1, SpeechAudioSource.RecordedFragments);
        var printed=content?.Journey is {} estimate
            ?new JourneySpeechText(estimate.Heading,estimate.DistanceNumber,estimate.Kilometers,estimate.Minutes):null;
        if(printed is not null&&text.TrimEnd('。')!=(printed.Heading+printed.DistanceClause+printed.TimeClause).TrimEnd('。'))
            throw new InvalidDataException("Journey wording does not match its preparation clauses.");
        var journey=printed is null?null:printed with
        {
            DistanceNumber=SpokenNumber(printed.DistanceNumber),
            Minutes=SpokenNumber(printed.Minutes)
        };
        var brief=directory is not null&&journey is not null?JourneySpeechPack.Read(directory,journey):null;
        if(brief?.Save(cacheDirectory) is {} trip)return Audio(trip,SpeechAudioSource.RecordedFragments);
        var navigation=directory is null?null:NavigationSpeechPack.Open(directory,pack);
        if((!preparedOnly||content?.Names is null)&&navigation?.Render(text) is {} recorded)
            return Audio(NavigationSpeechPack.Save(cacheDirectory,"navigation",recorded),SpeechAudioSource.RecordedFragments);

        if(content?.Names is {} names)return RenderNames(utterance, names, local, pack, preparedOnly, legacy, canSpeak, originalOnly);
        if(preparedOnly)throw new PreparedSpeechUnavailableException();
        if (!legacy) return Audio(local(text),SpeechAudioSource.LocalSynthesis);
        if(brief is not null&&printed is not null&&(brief.Distance is null)!=(brief.Time is null))
        {
            var hybrid=brief.Distance is null
                ?brief with{Distance=PcmAudio.Read(local(printed.DistanceClause).Path)}
                :brief with{Time=PcmAudio.Read(local(printed.TimeClause).Path)};
            if(hybrid.Save(cacheDirectory,hybrid:true) is {} tripWithLocal)
                return Audio(tripWithLocal,SpeechAudioSource.Hybrid);
        }

        if(content?.Camera is {} camera&&pack is not null&&directory is not null)
        {
            byte[]? carrier=null;
            try
            {
                if(pack.Entries.SingleOrDefault(entry=>entry.Text==camera.Carrier) is {} clip)
                    carrier=ReadVerified(clip,directory);
            }
            catch(Exception error) when(SpeechPackFormat.IsReadFailure(error))
            {Console.Error.WriteLine("Camera recording unavailable: "+error.GetType().Name);}
            if(carrier is not null)
            {
                var samples=new List<byte[]>(3);
                if(camera.DistanceNumber is {} distance)samples.Add(PcmAudio.Read(local(distance).Path));
                samples.Add(carrier);
                if(camera.SpeedNumber is {} speed)samples.Add(PcmAudio.Read(local(speed).Path));
                return Audio(NavigationSpeechPack.Save(cacheDirectory,"hybrid",samples.SelectMany(sample=>sample).ToArray()),SpeechAudioSource.Hybrid);
            }
        }
        return Audio(local(text),SpeechAudioSource.LocalSynthesis);

        Rendered Audio((string Path,bool CacheHit) sample,SpeechAudioSource source)
            =>new(sample.Path,sample.CacheHit,text,source);
    }

    internal bool CanSpeakName(PlaceSpeechValue name, Func<string, bool> canSpeak)
    {
        PackManifest? pack = null;
        if (directory is not null)
            try { pack = SpeechPackFormat.ReadManifest(Path.Combine(directory, "manifest.json")); }
            catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { }
        return ReadTemplateClip(pack, directory, name.AudioKey) is not null || canSpeak(name.Text);
    }

    private PlaceSpeechValue? FindUnavailableName(IEnumerable<PlaceSpeechValue> names, PackManifest? pack, Func<string, bool> canSpeak)
        => names.FirstOrDefault(name => ReadTemplateClip(pack, directory, name.AudioKey) is null && !canSpeak(name.Text));

    // PCM16 at 24 kHz, with one silent interval for each template comma.
    internal const int TemplateCommaMilliseconds = 150;

    private Rendered RenderTemplate(SpeechUtterance utterance, SpeechTemplateUse use, PackManifest? root,
        Func<string, (string Path, bool CacheHit)> local, Func<string, bool>? canSpeak)
    {
        var tree = use.Audio();
        if (tree.Text != utterance.Text) throw new InvalidDataException("Wording does not match its speech template.");
        string? navigation = directory is null ? null : Path.Combine(directory, NavigationSpeechPack.DirectoryName);
        var scoped = navigation is null ? null : NavigationSpeechPack.Read(navigation);
        var rendered = Render(tree, isRoot: true);
        if (rendered.File is {} file)
            return new(file.Path, file.CacheHit, tree.Text, rendered.Source);
        var result = NavigationSpeechPack.Save(cacheDirectory, "template", rendered.Samples);
        return new(result.Path, result.CacheHit, tree.Text, rendered.Source);

        (byte[] Samples, SpeechAudioSource Source, (string Path, bool CacheHit)? File) Render(SpeechAudioNode node, bool isRoot = false)
        {
            if (Read(node) is {} recording) return (recording.Samples, recording.Source, null);
            if (node.Children is null)
            {
                if (node.Key is null) return ([], SpeechAudioSource.RecordedFragments, null);
                if (node.Name is not null && canSpeak?.Invoke(node.Text) == false)
                    throw new SpeechNameUnavailableException(node.Text);
                return Synthesize(node.Text);
            }
            if (!node.ContainsName && node.Children.Any(child => child.Fixed && Read(child) is null))
                return Synthesize(node.Text, isRoot);

            using var joined = new MemoryStream();
            bool pause = false, synthesized = false, recorded = false;
            foreach (var child in node.Children)
            {
                pause |= child.PauseBefore;
                if (child.Key is null) continue;
                var part = Render(child);
                if (part.Source is SpeechAudioSource.LocalSynthesis or SpeechAudioSource.Hybrid) synthesized = true;
                if (part.Source != SpeechAudioSource.LocalSynthesis) recorded = true;
                if (pause && !NavigationSpeechPack.CompletePause(joined, part.Samples, 24 * TemplateCommaMilliseconds)
                    || !NavigationSpeechPack.Append(joined, part.Samples))
                    throw new InvalidDataException("Speech template audio exceeds the WAV size limit.");
                pause = false;
            }
            return (joined.ToArray(), synthesized
                ? recorded ? SpeechAudioSource.Hybrid : SpeechAudioSource.LocalSynthesis
                : SpeechAudioSource.RecordedFragments, null);
        }

        (byte[] Samples, SpeechAudioSource Source, (string Path, bool CacheHit)? File) Synthesize(string text, bool isRoot = false)
        {
            var file = local(text);
            return (isRoot ? [] : PcmAudio.Read(file.Path), SpeechAudioSource.LocalSynthesis, isRoot ? file : null);
        }

        (byte[] Samples, SpeechAudioSource Source)? Read(SpeechAudioNode node)
        {
            if (node.SlotKey is {} slot && ReadTemplateClip(scoped, navigation, slot) is {} clip)
                return (clip, SpeechAudioSource.Recording);
            if (node.Key is null || directory is null || root?.Entries.SingleOrDefault(entry => entry.Text == node.Key && (node.Name is null || !entry.Composed)) is not {} entry)
                return null;
            try { return (ReadVerified(entry, directory), entry.Composed ? SpeechAudioSource.RecordedFragments : SpeechAudioSource.Recording); }
            catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { return null; }
        }
    }

    private static byte[]? ReadTemplateClip(PackManifest? manifest, string? folder, string key)
    {
        if (folder is null || manifest?.Entries.SingleOrDefault(entry =>
            entry.Text == key && !entry.Composed) is not { } found) return null;
        try { return ReadVerified(found, folder); }
        catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { return null; }
    }

    private static string SpokenNumber(string text)
        => int.TryParse(text,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out int number)
            ? JourneySpeechText.SpokenNumber(number) : text;

    private Rendered RenderNames(SpeechUtterance utterance,NamedSpeech names,
        Func<string,(string Path,bool CacheHit)> local, PackManifest? fixedPack, bool preparedOnly, bool legacy,
        Func<string, bool>? canSpeak, bool originalOnly)
    {
        var parts=names.Parts().Where(part=>part.Text.Length>0).ToArray();
        var nameKeys=parts.Where(part=>part.IsName).Select(part=>part.Text).Distinct(StringComparer.Ordinal).ToArray();
        if(string.Concat(parts.Select(part=>part.Text))!=utterance.Text
            ||nameKeys.Length==0||nameKeys.Any(string.IsNullOrWhiteSpace)||string.IsNullOrWhiteSpace(names.GenericText))
            throw new InvalidDataException("Place-name wording does not match its preparation parts.");
        Rendered Generic()
        {
            var unavailable = canSpeak is null ? null : FindUnavailableName(names.YardNames(), fixedPack, canSpeak);
            if (!originalOnly && legacy) return Render(new(names.GenericText),local,preparedOnly,legacy:true);
            if (!originalOnly && names.AllowRecordedFallback && SpeechFallbackCatalog.Texts.Contains(names.GenericText, StringComparer.Ordinal)
                && !parts.Any(part => !part.IsName && part.Text.Any(c => char.IsDigit(c) || JourneySpeechText.NumberSounds.Contains(c)))
                && fixedPack?.Entries.SingleOrDefault(e => e.Text == names.GenericText && !e.Composed) is {} entry)
            {
                byte[]? samples = null;
                try { samples = ReadVerified(entry, directory!); }
                catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
                { Console.Error.WriteLine("Fallback recording unavailable: " + error.GetType().Name); }
                if (samples is not null)
                {
                    var (path, hit) = NavigationSpeechPack.Save(cacheDirectory, "fallback", samples);
                    return new(path, hit, names.GenericText, SpeechAudioSource.RecordedFallback);
                }
            }
            if (unavailable is not null) throw new SpeechNameUnavailableException(unavailable.Text);
            if (preparedOnly) throw new PreparedSpeechUnavailableException();
            var generated = local(utterance.Text);
            return new(generated.Path, generated.CacheHit, utterance.Text, SpeechAudioSource.LocalSynthesis);
        }
        if(directory is null)return Generic();
        var nameDirectory=Path.Combine(directory,"CityNames");
        var manifest=Path.Combine(nameDirectory,"manifest.json");
        if(!File.Exists(manifest))return Generic();

        PackManifest? pack=null;
        var recordings=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        bool namesInVoice=true;
        try
        {
            pack=SpeechPackFormat.ReadManifest(manifest,SpeechPackFormat.MaximumNameEntries,SpeechPackFormat.MaximumNameManifestBytes);
            foreach(string name in nameKeys)
            {
                if(pack.Entries.SingleOrDefault(entry=>entry.Text==name) is not {} clip)break;
                namesInVoice &= NavigationSpeechPack.InVoice(clip,pack);
                recordings.Add(name,ReadVerified(clip,nameDirectory));
            }
        }
        catch(Exception error) when(SpeechPackFormat.IsReadFailure(error))
        {
            Console.Error.WriteLine("Place-name fragment unavailable: "+error.GetType().Name);
            recordings.Clear();
        }
        if(recordings.Count!=nameKeys.Length)return Generic();
        var book=namesInVoice?NavigationSpeechPack.Open(directory,fixedPack,pack):null;
        if(book is not null)
        {
            using var joined=new MemoryStream();
            bool complete=parts.All(part=>(part.IsName?recordings[part.Text]:book.Render(part.Text)) is {} pcm
                &&NavigationSpeechPack.Append(joined,pcm));
            if(complete)return Audio(joined.ToArray(),SpeechAudioSource.RecordedFragments);
        }
        if(preparedOnly||!legacy)return Generic();
        var samples=parts.Select(part=>part.IsName?recordings[part.Text]
            :PcmAudio.Read(Render(new(part.Text),local,false,asFragment:true).Path));
        return Audio(samples.SelectMany(sample=>sample).ToArray(),SpeechAudioSource.Hybrid);

        Rendered Audio(byte[] samples,SpeechAudioSource source)
        {
            var (path,hit)=NavigationSpeechPack.Save(cacheDirectory,"names-"+source,samples);
            return new(path,hit,utterance.Text,source);
        }
    }

    private (string Path, bool CacheHit)? RenderV1Fragments(SpeechUtterance utterance)
    {
        var parts = SpeechFragmentPlan.Resolve(utterance);
        if (parts.Count == 0) return null;
        string fragmentDirectory = Path.Combine(directory!, NavigationSpeechPack.DirectoryName);
        var pack = NavigationSpeechPack.Read(fragmentDirectory);
        if (pack is null) return null;
        using var joined = new MemoryStream();
        string? source = null;
        foreach (var part in parts)
        {
            if (pack.Entries.SingleOrDefault(entry => entry.Text == part.Key && !entry.Composed && entry.VoiceProfile != "") is not {} entry)
                return null;
            try
            {
                string origin = entry.VoiceProfile ?? pack.ApiProfile ?? "";
                source ??= origin;
                if (source != origin || !NavigationSpeechPack.Append(joined, ReadVerified(entry, fragmentDirectory))) return null;
            }
            catch (Exception error) when (SpeechPackFormat.IsReadFailure(error)) { return null; }
        }
        return NavigationSpeechPack.Save(cacheDirectory, "fragments-v1", joined.ToArray());
    }

    // Text-only offline callers still use the legacy pack interface. The runtime
    // worker always receives producer-supplied content, including an empty value.
    internal static SpeechContent? LegacyContent(string text)
    {
        if(JourneySpeechText.Parse(text) is {} trip)
        {
            int start=trip.Heading.Length+JourneySpeechText.DistancePrefix.Length;
            int end=text.IndexOf(trip.DistanceUnit,start,StringComparison.Ordinal);
            int time=end+trip.DistanceUnit.Length+JourneySpeechText.TimePrefix.Length;
            return new(Journey:new(trip.Heading,text[start..end],trip.Kilometers,text[time..^(JourneySpeechText.TimeSuffix.Length - (text.EndsWith('。') ? 0 : 1))],0,0));
        }
        Match Match(string pattern)=>Regex.Match(text,pattern,RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        var company=Match(@"^(?<prefix>(?:.*，然后)?.*?)到达(?<name>[^

]+?)货场(?<suffix>附近，本次导航结束。|。)$");
        if(company.Success)
        {
            string prefix=company.Groups["prefix"].Value, suffix="货场"+company.Groups["suffix"].Value;
            string fallback=prefix+(suffix=="货场。"?"到达目的地。":"到达目的地附近，导航结束。");
            return new(Names:new(prefix+"到达",company.Groups["name"].Value,suffix,fallback));
        }
        var ferry=Match(@"^(?<prefix>.*?)进入(?<from>[^，。

]+)码头，乘坐前往(?<to>[^，。

]+)的轮渡。$");
        if(ferry.Success)
        {
            string prefix=ferry.Groups["prefix"].Value;
            return new(Names:new(prefix+"进入",ferry.Groups["from"].Value,"的轮渡。",prefix+"进入码头，按导航方向乘坐轮渡。",
                "码头，乘坐前往",ferry.Groups["to"].Value));
        }
        var city=Match(@"^(?<prefix>.*?进入)(?<name>[^，。

]+)城区，请注意减速慢行。$");
        if(city.Success)
        {
            string prefix=city.Groups["prefix"].Value, suffix="城区，请注意减速慢行。";
            return new(Names:new(prefix,city.Groups["name"].Value,suffix,prefix+suffix));
        }
        var camera=Match(@"^(?:(?<distance>[零一二两三四五六七八九十百0-9]+)(?<where>米处|米内)，有测速照相|(?<ahead>前方有测速照相))(?:，限速(?<speed>[零一二两三四五六七八九十百0-9]+))?。$");
        if(!camera.Success)return null;
        string carrier=camera.Groups["ahead"].Success?"前方有测速照相":camera.Groups["where"].Value+"，有测速照相";
        var speed=camera.Groups["speed"];var distance=camera.Groups["distance"];
        return new(Camera:new(carrier+(speed.Success?"，限速":"。"),distance.Success?distance.Value:null,speed.Success?speed.Value:null,null));
    }

    internal static byte[] ReadVerified(PackEntry entry, string directory) => SpeechPackFormat.ReadEntry(directory, entry);
}

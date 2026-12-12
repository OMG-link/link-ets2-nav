using System.Collections.Concurrent;
using LinkEts2Nav.Runtime.SpeechFiles;

namespace LinkEts2Nav.Runtime;

/// <summary>Loads model data once and validates cache updates outside the navigation loop.</summary>
internal sealed class KokoroNameIndex : IDisposable
{
    private readonly KokoroSpeechData model;
    private readonly KokoroPronunciation pronunciation;
    private readonly FileSystemWatcher watcher;
    private readonly Dictionary<string, string> textByKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> recordings = new(StringComparer.Ordinal);
    private readonly object updates = new();
    private readonly Action<string>? log;
    private bool disposed;

    private KokoroNameIndex(SpeechOptions options, Action<string>? log)
    {
        this.log = log;
        model = new(options.ModelDirectory!, options.Voice, options.Threads);
        pronunciation = model.ReadPronunciation();
        Directory.CreateDirectory(options.CacheDirectory);
        watcher = new(options.CacheDirectory) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
        watcher.Filters.Add("*.wav");
        watcher.Filters.Add("*.json");
        watcher.Created += (_, change) => Update(change.FullPath);
        watcher.Changed += (_, change) => Update(change.FullPath);
        watcher.Deleted += (_, change) => Update(change.FullPath);
        watcher.Renamed += (_, change) => { Update(change.OldFullPath); Update(change.FullPath); };
        watcher.Error += (_, _) => Reload();
        try
        {
            lock (updates)
            {
                watcher.EnableRaisingEvents = true;
                ReadAll();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static KokoroNameIndex? Load(SpeechOptions options, Action<string>? log)
    {
        if (options.PreparedSpeechOnly || options.ModelDirectory is null) return null;
        try { return new(options, log); }
        catch (Exception error) when (error is UnavailableModelResource || SpeechPackFormat.IsReadFailure(error))
        {
            log?.Invoke("Could not initialize the local speech name index: " + error.Message);
            return null;
        }
    }

    internal bool CanSpeak(string text) => recordings.ContainsKey(text) || pronunciation.CanSpeak(text);

    private void ReadAll()
    {
        var files = Directory.EnumerateFiles(watcher.Path, "*.json").ToArray();
        var keys = files.Select(file => Path.GetFileNameWithoutExtension(file)).ToHashSet(StringComparer.Ordinal);
        foreach (string key in textByKey.Keys.Where(key => !keys.Contains(key)).ToArray()) Remove(key);
        foreach (string file in files) Read(file);
    }

    private void Reload()
    {
        lock (updates)
        {
            if (disposed) return;
            try { ReadAll(); }
            catch (Exception error) when (SpeechPackFormat.IsReadFailure(error))
            {
                recordings.Clear();
                textByKey.Clear();
                log?.Invoke("Could not refresh the local speech cache index: " + error.Message);
            }
        }
    }

    private void Update(string path)
    {
        lock (updates)
            if (!disposed) Read(path);
    }

    private void Read(string path)
    {
        string key = Path.GetFileNameWithoutExtension(path);
        if (key.Length != 64 || !key.All(char.IsAsciiHexDigit)) return;
        string? text = model.ReadCachedText(Path.ChangeExtension(path, ".wav"), Path.ChangeExtension(path, ".json"));
        if (text is null) Remove(key);
        else
        {
            textByKey[key] = text;
            recordings[text] = 0;
        }
    }

    private void Remove(string key)
    {
        if (textByKey.Remove(key, out string? text)) recordings.TryRemove(text, out _);
    }

    public void Dispose()
    {
        lock (updates) disposed = true;
        watcher.Dispose();
    }
}

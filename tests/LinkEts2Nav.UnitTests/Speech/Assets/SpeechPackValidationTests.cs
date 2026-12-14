using System.Text.Json;
using LinkEts2Nav.Runtime.SpeechFiles;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "SpeechAssets")]
public sealed class SpeechPackValidationTests:IDisposable
{
    private readonly string directory=Path.Combine(Path.GetTempPath(),"LinkNav-preload-"+Guid.NewGuid().ToString("N"));
    private string Manifest=>Path.Combine(directory,"manifest.json");
    [Fact]
    public void MissingDirectoryOrManifestDoesNotValidateAsAnInstalledPack()
    {
        Assert.Throws<DirectoryNotFoundException>(()=>SpeechPackResources.ValidateSource(directory, TestContext.Current.CancellationToken).Fixed);
        Directory.CreateDirectory(directory);Assert.Throws<InvalidDataException>(()=>SpeechPackResources.ValidateSource(directory, TestContext.Current.CancellationToken).Fixed);
    }
    [Fact]
    public void MalformedExistingManifestDoesNotSelectSynthesisFallback()
    {
        Directory.CreateDirectory(directory);File.WriteAllText(Manifest,"{");
        var error=Assert.Throws<InvalidDataException>(()=>SpeechPackResources.ValidateSource(directory, TestContext.Current.CancellationToken).Fixed);
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
    }
    [Fact]
    public void MissingSchemaIdentifiesTheInvalidManifestField()
    {
        Directory.CreateDirectory(directory);File.WriteAllText(Manifest,"{}");
        Assert.Contains("Schema",Assert.Throws<InvalidDataException>(()=>SpeechPackResources.ValidateSource(directory, TestContext.Current.CancellationToken).Fixed).Message);
    }
    [Fact]
    public void DirectoryNamedManifestIsInvalidRatherThanAnAbsentOptionalPack()
    {
        Directory.CreateDirectory(Manifest);
        var error=Record.Exception(()=>SpeechPackResources.ValidateSource(directory, TestContext.Current.CancellationToken).Fixed);
        Assert.NotNull(error);
        Assert.True(SpeechPackFormat.IsReadFailure(error));
        Directory.Delete(Manifest);
    }
    [Fact]
    public void MissingReferencedAudioIsAnExplicitFileError()
    {
        Directory.CreateDirectory(directory);
        const string text="左转。";string file=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))+".wav";
        File.WriteAllText(Manifest,JsonSerializer.Serialize(new{Schema=1,Entries=new[]{new{Text=text,File=file,Sha256="missing"}}}));
        var error=Assert.Throws<InvalidDataException>(()=>SpeechPackResources.ValidateSource(directory, TestContext.Current.CancellationToken).Fixed);
        Assert.IsType<FileNotFoundException>(error.InnerException);
    }
    public void Dispose()
    {
        if(File.Exists(Manifest))File.Delete(Manifest);
        if(Directory.Exists(Manifest))Directory.Delete(Manifest);
        if(Directory.Exists(directory))Directory.Delete(directory);
    }
}

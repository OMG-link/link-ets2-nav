using System.Text;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "MapData")]
public sealed class CompanyPlaceReaderTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompaniesAndPrefabsObservedInDifferentWindowsStillValidateSerializedSectors(bool companyFirst)
    {
        var prefab=new Prefab{Uid=31};
        var company=new Company{Uid=41,Prefab=prefab};
        var left=new CompanyOwnershipEvidence();
        var right=new CompanyOwnershipEvidence();
        left.Record(company,new(-3,4));
        right.Record(prefab,new(-2,4));
        var known=new CompanyOwnershipEvidence();
        known.ObserveWindow(companyFirst?left:right);
        var error=Assert.Throws<NavigationContractException>(()=>known.ObserveWindow(companyFirst?right:left));
        Assert.Contains($"Company {company.Uid:X16} in sector (-3, 4)",error.Message);
        Assert.Contains($"prefab {prefab.Uid:X16} in sector (-2, 4)",error.Message);
    }

    [Fact]
    public void AbsentAndUntranslatedDisplayNamesDoNotInventCompanyNames()
    {
        var fs=new Files();fs.Content["/def/company.sii"]="""
            SiiNunit {
              company_permanent : company.permanent.named { name: "  Stórmarkaður  " }
              company_permanent : company.permanent.absent { }
              company_permanent : company.permanent.empty { name: "" }
              company_permanent : company.permanent.untranslated { name: "@@company_name@@" }
            }
            """;
        var reader=new CompanyPlaceReader(fs);var names=reader.ReadNames();
        Assert.Equal("Stórmarkaður",names["named"]);Assert.False(names.ContainsKey("absent"));
        Assert.Null(names["empty"]);Assert.Null(names["untranslated"]);
        Assert.Equal(2,reader.Diagnostics.Count);Assert.Same(names,reader.ReadNames());
    }
    [Fact]
    public void MissingCatalogueIsLegitimatelyEmpty()
    {
        var reader=new CompanyPlaceReader(new Files());Assert.Empty(reader.ReadNames());Assert.Empty(reader.Diagnostics);
    }
    [Fact]
    public void ReferencedCatalogueReadFailureRetainsOriginalErrorAndStack()
    {
        var fs=new Files();fs.Content["/def/company.sii"]="present";
        var original=new IOException("company catalogue read failed");fs.Failure=original;
        var reader=new CompanyPlaceReader(fs);
        Assert.Same(original,Assert.Throws<IOException>(()=>reader.ReadNames()));
        Assert.Contains(nameof(Files.ReadAllBytes),original.StackTrace);
        Assert.Same(original,Assert.Throws<IOException>(()=>reader.ReadNames()));
        Assert.Empty(reader.Diagnostics);
    }
    [Fact]
    public void MalformedCatalogueDoesNotBecomeSuccessfulPartialNames()
    {
        var fs=new Files();fs.Content["/def/company.sii"]="SiiNunit";
        using var data=new GameDataManager(fs);
        var original=Record.Exception(()=>data.GetSii("/def/company.sii"));Assert.NotNull(original);
        Assert.Same(original,Record.Exception(()=>new CompanyPlaceReader(data).ReadNames()));
    }
    private sealed class Files:IFileSystem
    {
        public Dictionary<string,string> Content {get;}=new();
        public Exception? Failure {get;set;}
        public char DirectorySeparator=>'/';
        public bool FileExists(string path)=>Content.ContainsKey(path);
        public bool DirectoryExists(string path)=>Content.Keys.Any(p=>p.StartsWith(path.TrimEnd('/')+"/",StringComparison.Ordinal));
        public IList<string> GetFiles(string path)=>Content.Keys.Where(p=>GetParent(p)==path.TrimEnd('/')).ToArray();
        public byte[] ReadAllBytes(string path)=>Failure is {} error?throw error:Encoding.UTF8.GetBytes(Content[path]);
        public Stream Open(string path)=>new MemoryStream(ReadAllBytes(path),false);
        public string ReadAllText(string path)=>ReadAllText(path,Encoding.UTF8);
        public string ReadAllText(string path,Encoding encoding)=>encoding.GetString(ReadAllBytes(path));
        public string GetParent(string path)=>path[..path.LastIndexOf('/')];
    }
}

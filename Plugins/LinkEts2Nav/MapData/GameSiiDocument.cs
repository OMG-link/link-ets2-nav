using System.Collections.ObjectModel;
using TruckLib.Sii;

namespace LinkEts2Nav.Map;

/// <summary>Parsed once; consumers borrow units without mutating them.</summary>
public sealed class GameSiiDocument
{
    public IReadOnlyList<Unit> Units {get;}
    private readonly IReadOnlyDictionary<string,IReadOnlyList<Unit>> byClass;
    internal GameSiiDocument(SiiFile file)
    {
        Units=Array.AsReadOnly(file.Units.ToArray());
        byClass=new ReadOnlyDictionary<string,IReadOnlyList<Unit>>(Units.GroupBy(u=>u.Class).ToDictionary(g=>g.Key,g=>(IReadOnlyList<Unit>)Array.AsReadOnly(g.ToArray()),StringComparer.Ordinal));
    }
    public IReadOnlyList<Unit> OfClass(string name)=>byClass.GetValueOrDefault(name)??[];
}

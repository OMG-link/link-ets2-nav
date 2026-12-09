using TruckLib.Models.Ppd;
using System.Numerics;
using LinkEts2Nav.Core;
namespace LinkEts2Nav.Map;

/// <summary>Native PPD crossing groups distinguish at-grade junctions from forks and merges.</summary>
public static class PrefabJunctionClassifier
{
    // SCS Blender Tools PrefabLocators.PIF protocol constants:
    // https://github.com/SCSSoftware/BlenderTools/blob/master/addon/io_scs_tools/consts.py
    private const uint StartOrEnd = 0x00030000;
    private const uint SiblingMask = 0x000000F0;
    public static PrefabJunctionInfo Analyze(PrefabDescriptor descriptor)
        => Analyze(descriptor, out _);

    internal static PrefabJunctionInfo Analyze(PrefabDescriptor descriptor, out IReadOnlyList<Intersection> conflicts)
    {
        var crossingCurves = new List<Intersection>();
        conflicts = crossingCurves;
        PrefabDescriptorInput.AssertCurveIndices(descriptor);
        int count=descriptor.NavCurves.Count;
        static bool Present(int i)=>i!=-1;
        int entrances=descriptor.Nodes.Count(n=>n.InputLines.Any(Present));
        int exits=descriptor.Nodes.Count(n=>n.OutputLines.Any(Present));
        var widths=descriptor.Nodes.Select(n=>
        {
            var points=n.InputLines.Where(Present).Select(i=>descriptor.NavCurves[i].StartPosition)
                .Concat(n.OutputLines.Where(Present).Select(i=>descriptor.NavCurves[i].EndPosition)).ToArray();
            double width=0;
            for(int a=0;a<points.Length;a++)for(int b=a+1;b<points.Length;b++)
                width=Math.Max(width,Vector2.Distance(new(points[a].X,points[a].Z),new(points[b].X,points[b].Z)));
            return width;
        }).ToArray();
        PrefabJunctionInfo Result(int crossings)=>new(entrances,exits,crossings)
        {InterfaceCount=descriptor.Nodes.Count(n=>n.InputLines.Any(Present)||n.OutputLines.Any(Present)),InterfaceWidths=widths};
        if(entrances<2||exits<2||count>8192)return Result(0);
        var starts=Enumerable.Range(0,count).Select(_=>new HashSet<int>()).ToArray();
        var ends=Enumerable.Range(0,count).Select(_=>new HashSet<int>()).ToArray();
        var reverse=Enumerable.Range(0,count).Select(_=>new List<int>()).ToArray();
        for(int i=0;i<count;i++)foreach(int next in descriptor.NavCurves[i].NextLines)reverse[next].Add(i);
        void Reach(int owner,IEnumerable<int> seeds,HashSet<int>[] owners,bool forward)
        {
            var pending=new Stack<int>(seeds.Where(Present));
            while(pending.TryPop(out int i))
                if(owners[i].Add(owner))
                    foreach(int next in forward?(IEnumerable<int>)descriptor.NavCurves[i].NextLines:reverse[i])pending.Push(next);
        }
        for(int n=0;n<descriptor.Nodes.Count;n++)
        {
            Reach(n,descriptor.Nodes[n].InputLines,starts,true);
            Reach(n,descriptor.Nodes[n].OutputLines,ends,false);
        }
        int crossings=0;
        for(int i=0;i<descriptor.Intersections.Count;i++)
        {
            var head=descriptor.Intersections[i];uint flags=head.Flags.Bits;
            int siblings=(int)((flags&SiblingMask)>>4);
            if(siblings<2||i+siblings>descriptor.Intersections.Count)continue;
            if((flags&StartOrEnd)==0)
            {
                var curves=descriptor.Intersections.Skip(i).Take(siblings).Select(p=>(int)p.CurveId).ToArray();
                if(curves.All(i=>i>=0&&i<count)&&curves.Distinct().Count()==curves.Length)
                {
                    var involved = new HashSet<int>();
                    for(int a=0;a<curves.Length;a++)for(int b=a+1;b<curves.Length;b++)
                        if(starts[curves[a]].Any(x=>starts[curves[b]].Any(y=>x!=y))
                            &&ends[curves[a]].Any(x=>ends[curves[b]].Any(y=>x!=y)))
                        {
                            involved.Add(a);
                            involved.Add(b);
                        }
                    if(involved.Count > 0)
                    {
                        crossings++;
                        foreach (int index in involved.Order()) crossingCurves.Add(descriptor.Intersections[i + index]);
                    }
                }
            }
            i+=siblings-1;
        }
        return Result(crossings);
    }
}

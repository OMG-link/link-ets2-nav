using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NavigationStructurePlanTests
{
    [Trait("Group", "Runtime")]
    [Fact]
    public void MovementAndSdkObjectRefreshOnlyAdvanceExistingPlans()
    {
        var scene=Scene();var coordinator=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:coordinator);
        var native=new NativeLaneGraph(new RoadPathSource(scene.Scene.Map,scene.Scene.PrefabPaths).GetNavigationGraph());
        var auxiliaries=AuxiliaryLaneIndex.Build(native,TestContext.Current.CancellationToken);
        scene=(scene.Scene with{AuxiliaryLanes=auxiliaries},scene.Route);
        var reused=new RoadPathSource(scene.Scene.Map,scene.Scene.PrefabPaths,native:native);
        Assert.Same(native.Edges,reused.GetNavigationGraph());
        var routed=reused.GetRouteComponents(scene.Route)[0];
        Assert.Contains(native.Edges,e=>ReferenceEquals(e,routed[0]));
        runtime.Process(Data(scene.Route,10,Now),scene.Scene,Now);
        var original=coordinator.Timeline.Sources.Single(p=>p.Source=="navigation").Sequences;
        for(int i=1;i<30;i++)
        {
            var now=Now.AddMilliseconds(i*200);
            var route=scene.Route with{ReceivedAt=now,Revision="irrelevant test revision "+i,
                Nodes=scene.Route.Nodes.Select(n=>n with{DistanceToEndMeters=n.DistanceToEndMeters*2,TimeToEndSeconds=n.TimeToEndSeconds+3}).ToArray()};
            var data=Data(route,10+i*3,now);
            // A new wrapper and new equivalent annotation dictionary are not map changes.
            runtime.Process(data,scene.Scene with{RoadStructures=new Dictionary<ulong,RoundaboutStructure>()},now);
            coordinator.Tick(data,now);
            var current=coordinator.Timeline.Sources.Single(p=>p.Source=="navigation");
            Assert.Same(original,current.Sequences);Assert.Equal(now,current.ObservedAt);
        }
        Assert.Equal(1,runtime.StructureBuildCount);Assert.Equal(1,runtime.EventPlanBuildCount);
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void PassingRoadAndPrefabBoundariesDoesNotRebuildTheGraphOrEventTable()
    {
        var scene=Scene();var coordinator=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:coordinator);
        var poses=new[]{(0f,600f,.5),(0f,695f,.5),(-30f,730f,.25),(-100f,730f,.25),(-300f,730f,.25)};
        IReadOnlyList<SpeechSequence>? sequences=null;
        for(int i=0;i<poses.Length;i++)
        {
            var (x,z,heading)=poses[i];var now=Now.AddMilliseconds(i*200);
            var data=Data(scene.Route,z,now) with{Vehicle=new(x,0,z,heading,15,1000,true,false,100,now)};
            runtime.Process(data,scene.Scene,now);coordinator.Tick(data,now);
            var current=coordinator.Timeline.Sources.Single(p=>p.Source=="navigation").Sequences;
            sequences??=current;Assert.Same(sequences,current);
        }
        Assert.Equal(1,runtime.StructureBuildCount);Assert.Equal(1,runtime.EventPlanBuildCount);
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void ReadOnlyAnalysisAlsoPlansOnceInsteadOfReenteringTheLegacyPolicyOnEachPosition()
    {
        var scene=Scene();var runtime=new NavigationRuntime();
        for(int i=0;i<25;i++)
        {
            var now=Now.AddMilliseconds(i*200);
            runtime.Process(Data(scene.Route,20+i*10,now),scene.Scene,now);
        }
        Assert.Equal(1,runtime.StructureBuildCount);Assert.Equal(1,runtime.EventPlanBuildCount);
    }
}

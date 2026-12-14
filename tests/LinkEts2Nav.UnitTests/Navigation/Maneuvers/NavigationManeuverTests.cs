using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class NavigationManeuverTests
{
    private static Vector3 P(float x, float z) => new(x, 0, z);
    private static RouteEdge R(string id, ulong start, ulong end, params Vector3[] points)
        => new(id, start, end, points) {
            // Short synthetic connections describe only the outgoing leg;
            // their independent native entry direction is southbound.
            NativeEntryTangent=id.StartsWith("prefab:")&&points.Length<4?-Vector3.UnitZ:null,
            NativeExitTangent=id.StartsWith("prefab:")&&points.Length<4?points[^1]-points[0]:null };
    // Synthetic confirmed crossing: branches share a prefab, with explicit PPD classification.
    private static RouteEdge J(string id, ulong start, ulong end, params Vector3[] points)
        => R($"prefab:{start}:0:{end}", start, end, points) with { Junction = new(2, 2, 1) };
    private static readonly NavigationManeuverDetector Detector = new();

    [Theory]
    [InlineData(false,false,false,false,ManeuverKind.ChooseLanes,"直行，走左侧两车道")]
    [InlineData(false,true,false,false,ManeuverKind.ChooseLanes,"直行，走左侧两车道")]
    [InlineData(true,false,false,false,ManeuverKind.TurnRight,"右转，走最右侧车道")]
    [InlineData(false,true,true,false,ManeuverKind.Straight,null)]
    [InlineData(false,true,false,true,ManeuverKind.Straight,null)]
    public void OrdinaryJunctionSpeaksOnlyAProvenLaneRestriction(bool turning,bool shallowBranch,
        bool allThrough,bool missingConnection,ManeuverKind expectedKind,string? instruction)
    {
        var incoming=R("in",1,2,P(0,500),P(0,0));
        var through=J("through",2,3,P(0,0),P(0,-60));
        var right=J("right",2,4,P(0,0),shallowBranch?P(16,-60):P(60,0));
        // Native slots need not run left-to-right. The other approach has its own slot 3.
        int[] slots=[5,1,3];
        var geometry=new NativeLaneGeometry(2,[]){Inputs=[new(2,5,0,0),new(2,1,1,1),new(2,3,2,2),new(7,3,0,3)]};
        var connections=new List<LaneConnection>{new(2,5,3,0),new(2,1,3,1),new(7,3,3,0)};
        if(!missingConnection)connections.Add(new(2,3,4,0));
        if(allThrough)connections.Add(new(2,3,3,2));
        PrefabLanePath Lane(RouteEdge passage,int order,int exit)=>new(2,2,passage.EndNodeUid,slots[order],exit,
            order,exit,3,3,[order],passage.Points,RouteGeometry.Length(passage)){NativeGeometry=geometry};
        through=through with{LaneConnections=connections,LanePaths=Enumerable.Range(0,allThrough?3:2).Select(i=>Lane(through,i,i)).ToArray()};
        right=right with{LaneConnections=connections,LanePaths=[Lane(right,2,0)]};
        if (!missingConnection)
        {
            var layout = new JunctionLaneLayout(JunctionLaneBoundary.Conflict,
                [new(0, P(-4, -1), -4, new HashSet<ulong> { 3 }), new(1, P(0, -1), 0, new HashSet<ulong> { 3 }),
                    new(2, P(4, -1), 4, allThrough ? new HashSet<ulong> { 3, 4 } : new HashSet<ulong> { 4 })]);
            through = through with { JunctionLanes = layout };
            right = right with { JunctionLanes = layout };
        }
        var target=turning?right:through;
        var action=Assert.Single(Detector.FindSequence([incoming,target],0,[incoming,through,right]));
        Assert.Equal(expectedKind,action.Kind);
        Assert.Equal(instruction,action.JunctionLaneInstruction);

        var now=DateTimeOffset.UnixEpoch;
        var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        var planner=new NavigationEventPlanner();
        string[] Step(int distance)
        {
            double along=500-distance;
            timeline.Publish(planner.Build("s",now,along,[action with{DistanceMeters=distance,
                EndDistanceMeters=action.EndDistanceMeters-along}],true,false,false,scheduler));
            return scheduler.Update(timeline,now,0).Where(r=>r.Disposition==TriggerDisposition.Queued).Select(r=>r.Trigger.Text).ToArray();
        }
        if(turning)Assert.Equal("五百米后，右转",Assert.Single(Step(500)));else Assert.Empty(Step(500));
        Assert.Empty(Step(201));
        if(instruction is null)Assert.Empty(Step(200));
        else
        {
            Assert.Equal("两百米后，"+instruction+"",Assert.Single(Step(200)));
            Assert.Empty(Step(199));
            Assert.Equal(instruction+"",Assert.Single(Step(20)));
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void SideRoadInternalContractionIntoADisjointNewLaneIsNotAMainRoadMerge(int side)
    {
        var main=R("prefab:SEPARATE:0:1",1,3,P(0,100),P(0,100),P(0,50),P(0,0),P(0,0));
        var branch=R("prefab:SEPARATE:2:1",2,3,P(20*side,100),P(20*side,100),P(20*side,50),P(20*side,0),P(0,0));
        LaneConnection[] lanes=[new(1,0,3,0),new(1,1,3,1),new(2,0,3,2),new(2,1,3,2)];
        main=main with{LaneConnections=lanes};branch=branch with{LaneConnections=lanes};
        var before=R("branch",4,2,P(20*side,150),P(20*side,100));
        var after=R("exit",3,6,P(0,0),P(0,-100));
        var role=RoadJoinClassifier.Classify(branch);
        Assert.Equal(RoadJoinRole.Ambiguous,role.Role);Assert.Null(role.MainEntry);
        Assert.NotEmpty(RoadJoinTopology.IndependentEntries(lanes,3));
        var detector=new NavigationManeuverDetector();
        var actions=detector.FindSequence([before,branch,after],0,[before,main,branch,after],out _,out bool unresolved);
        Assert.DoesNotContain(actions,a=>a.Kind is ManeuverKind.MergeLeft or ManeuverKind.MergeRight);
        Assert.True(unresolved);
    }

    [Theory]
    [InlineData(-8,-49)] [InlineData(8,49)]
    public void ExternalRoadBendsDoNotChangeNativeJunctionDirections(double through,double side)
    {
        Vector3 End(double degrees)=>P((float)(100*Math.Sin(degrees*Math.PI/180)),(float)(-100-100*Math.Cos(degrees*Math.PI/180)));
        var entry=R("entry",1,2,P(0,0),P(0,-100));
        var chosen=R("prefab:CROSS:0:1",2,3,P(0,-100),End(through)) with{Junction=new(3,3,1),NativeEntryTangent=-Vector3.UnitZ,NativeExitTangent=-Vector3.UnitZ};
        var other=R("prefab:CROSS:0:2",2,4,P(0,-100),End(side)) with{Junction=chosen.Junction,NativeEntryTangent=-Vector3.UnitZ,NativeExitTangent=side<0?-Vector3.UnitX:Vector3.UnitX};
        var result=Detector.FindSequence([entry,chosen],0,[entry,chosen,other]).FirstOrDefault();
        Assert.Equal(ManeuverKind.Straight,result!.Kind);
    }

    [Fact]
    public void AmbiguousRoadJoinBlocksContinuationWithoutInventingAnAction()
    {
        var main=R("prefab:ADD:0:1",1,3,P(0,100),P(0,100),P(0,50),P(0,0),P(0,0));
        var ramp=R("prefab:ADD:2:1",2,3,P(20,100),P(20,100),P(20,50),P(20,0),P(0,0));
        LaneConnection[] lanes=[new(1,0,3,0),new(2,0,3,1)];
        main=main with{LaneConnections=lanes};ramp=ramp with{LaneConnections=lanes};
        var before=R("ramp",4,2,P(20,150),P(20,100));
        var after=R("exit",3,6,P(0,0),P(0,-2000));
        var result=Detector.FindSequence([before,ramp,after],0,[before,main,ramp,after],out double confirmed,out bool unresolved);
        Assert.Empty(result);
        Assert.True(confirmed>800);
        Assert.True(unresolved);
    }

    [Theory]
    [InlineData(1000, 0, 1000)]
    [InlineData(1000, 500, 1000)]
    [InlineData(1000, 1050, 1000)]
    [InlineData(1000, 1200, 1000)]
    public void StaticUnresolvedJoinRetainsItsPositionUntilTheConsumerAppliesProgress(
        float approach, double vehicleAlong, double expected)
    {
        var before = R("road", 4, 1, P(0, 0), P(0, approach));
        LaneConnection[] lanes = [new(1, 0, 3, 0), new(2, 0, 3, 1)];
        var main = R("prefab:ADD:0:1", 1, 3, P(0, approach), P(0, approach),
            P(0, approach+50), P(0, approach+100), P(0, approach+100)) with { LaneConnections = lanes };
        var side = main with { Id = "prefab:ADD:2:1", StartNodeUid = 2 };
        var after = R("exit", 3, 5, P(0, approach+100), P(0, approach+2100));
        Detector.FindSequence([before, main, after], vehicleAlong, [before, main, side, after],
            out _, out bool unresolved, out double firstJoin);
        Assert.Equal(expected, firstJoin);
        Assert.Equal(double.IsFinite(expected), unresolved);
    }

    [Fact]
    public void MultipleLaneCurvesWithSameEntranceAreNotAnEntryToMainRoad()
    {
        var before=R("road",1,2,P(0,100),P(0,50));
        var left=R("prefab:NARROW:0:1",2,3,P(0,50),P(-3,50),P(-1,25),P(0,0),P(0,0));
        var right=R("prefab:NARROW:0:1:lane",2,3,P(0,50),P(3,50),P(1,25),P(0,0),P(0,0));
        var after=R("exit",3,4,P(0,0),P(0,-100));
        Assert.Empty(Detector.FindSequence([before,left,after],0,[before,left,right,after]));
    }

    [Theory]
    [InlineData(.072, 32.684, null, null, null, ManeuverKind.Straight, true)]
    [InlineData(20, -20, "main", "main", "ramp", ManeuverKind.Straight, true)]
    [InlineData(1, 30, "same", "same", "same", ManeuverKind.Straight, true)]
    [InlineData(-20, 20, "same", "same", "same", ManeuverKind.KeepLeft, false)]
    [InlineData(1.77168, 8.65269, "ger18", "ger16", "ger2", ManeuverKind.Straight, true)]
    [InlineData(1, 30, "ramp", "main", "ramp", ManeuverKind.KeepLeft, false)]
    [InlineData(-20, 20, null, null, null, ManeuverKind.KeepLeft, false)]
    public void MainRoadContinuationUsesUniqueTypeBeforeNearStraightGeometry(double selectedAngle,
        double otherAngle, string? entryType, string? selectedType, string? otherType,
        ManeuverKind? expected, bool continuation)
    {
        Vector3 Exit(double angle) => P((float)(100 * Math.Sin(angle * Math.PI / 180)),
            -100 - (float)(100 * Math.Cos(angle * Math.PI / 180)));
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100)) with { RoadType = entryType };
        var selected = J("selected", 2, 3, P(0, -100), Exit(selectedAngle)) with { RoadType = selectedType };
        var other = J("other", 2, 4, P(0, -100), Exit(otherAngle)) with { RoadType = otherType };
        var selectedRoad = R("selected-road", 3, 30, selected.Points[^1], selected.Points[^1] + selected.Points[^1] - selected.Points[0]) with { RoadType = selectedType };
        var otherRoad = R("other-road", 4, 40, other.Points[^1], other.Points[^1] + other.Points[^1] - other.Points[0]) with { RoadType = otherType };
        var result = Detector.FindSequence([entry, selected, selectedRoad], 0, [entry, selected, other, selectedRoad, otherRoad]).FirstOrDefault();
        if(expected is null){Assert.Null(result);return;}
        Assert.Equal(expected, result!.Kind);
        Assert.Equal(continuation, result.IsMainRoadContinuation);
    }

    [Fact]
    public void PrefabMainRoadUsesItsExternalRoadTypes()
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0)) with { RoadType = "main" };
        var chosen = R("prefab:FORK:0:1", 2, 3, P(0, 0), P(0, -30)) with { Junction = new(2, 2, 1),NativeExitTangent=new(.3f,0,-1) };
        var side = R("prefab:FORK:0:2", 2, 4, P(0, 0), P(30, 0)) with { Junction = new(2, 2, 1),NativeExitTangent=new(-.3f,0,-1) };
        var main = R("main", 3, 5, P(0, -30), P(30, -130)) with { RoadType = "main" };
        var ramp = R("ramp", 4, 6, P(30, 0), P(0, -100)) with { RoadType = "ramp" };
        var result = Detector.FindSequence([entry, chosen, main], 0, [entry, chosen, side, main, ramp]).FirstOrDefault();
        Assert.Equal(ManeuverKind.Straight, result!.Kind);
        Assert.True(result.IsMainRoadContinuation);
    }

    [Fact]
    public void SingleLongRoadConfirmsItsEntireLengthWithoutAnInstruction()
    {
        var road = R("highway", 1, 2, P(0, 0), P(0, -2000));
        Assert.Empty(Detector.FindSequence([road], 100, [road], out double confirmed));
        Assert.Equal(2000, confirmed);
    }

    [Fact]
    public void KnownForcedPrefabExtendsConfirmedDistanceThroughFollowingRoad()
    {
        var road = R("entry", 1, 2, P(0, 0), P(0, -100));
        var bridge = R("prefab:KNOWN:0:1", 2, 3, P(0, -100), P(0, -140));
        var beyond = R("beyond", 3, 4, P(0, -140), P(0, -1000));
        RouteEdge[] route = [road, bridge, beyond];
        Assert.Empty(Detector.FindSequence(route, 20, route, out double confirmed));
        Assert.Equal(1000, confirmed);
    }

    [Fact]
    public void DisconnectedRouteConfirmsNoDistanceEvenBeforeItsGap()
    {
        var first = R("first", 1, 2, P(0, 0), P(0, -100));
        var disconnected = R("other", 3, 4, P(0, -100), P(0, -200));
        Assert.Empty(Detector.FindSequence([first, disconnected], 20, [first, disconnected], out double confirmed));
        Assert.Equal(0, confirmed);
    }

    [Theory]
    [InlineData(6.75f)]
    [InlineData(50f)]
    public void SharedUidConnectsPrefabToRoadDespiteLateralReferenceOffset(float offset)
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var bridge = R("prefab:KNOWN:0:1", 2, 3, P(offset, -100), P(offset, -140));
        var beyond = R("beyond", 3, 4, P(0, -140), P(0, -1000));
        RouteEdge[] route = [entry, bridge, beyond];
        Assert.Empty(Detector.FindSequence(route, 20, route, out double confirmed));
        Assert.Equal(1000, confirmed);
    }

    [Theory]
    [InlineData(-100, ManeuverKind.TurnLeft)]
    [InlineData(100, ManeuverKind.TurnRight)]
    public void IntersectionUsesTravelRelativeLeftAndRight(float x, ManeuverKind expected)
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var turn = J("turn", 2, 3, P(0, -100), P(x, -100));
        var straight = J("straight", 2, 4, P(0, -100), P(0, -200));
        var result = Detector.FindSequence([entry, turn], 25, [entry, turn, straight]).FirstOrDefault();
        Assert.NotNull(result);
        Assert.Equal(expected, result.Kind);
        Assert.Equal(75, result.DistanceMeters);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownNearPrefabBlocksAnOtherwiseKnownFarTurn(bool invalidAlternativeDirection)
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0));
        var near = R("prefab:NEAR:0:1", 2, 3, P(0, 0), P(0, -40));
        var nearOther = invalidAlternativeDirection
            ? R("prefab:NEAR:0:2", 2, 4, P(0, 0), P(40, 0))
            : R("prefab:NEAR:0:2", 2, 4, P(0, 0));
        var middle = R("middle", 3, 5, P(0, -40), P(0, -140));
        var farTurn = R("far-turn", 5, 6, P(0, -140), P(-100, -140));
        var farStraight = R("far-straight", 5, 7, P(0, -140), P(0, -240));
        var graph = new List<RouteEdge> { entry, near, nearOther, middle, farTurn, farStraight };
        if (invalidAlternativeDirection)
            graph.Add(R("vertical-exit", 4, 8, P(40, 0), new Vector3(40, 20, 0)));
        // The other near exit has invalid curve geometry or no usable horizontal direction.
        Assert.Null(Detector.FindSequence([entry, near, middle, farTurn], 0, graph).FirstOrDefault());
    }

    private static RouteEdge JExitAt(string id, ulong node, double angle)
        => ExitAt(id, node, angle) with { Id = $"prefab:2:0:{node}", Junction = new(2, 2, 1),
            NativeEntryTangent=-Vector3.UnitZ,NativeExitTangent=P((float)Math.Sin(angle*Math.PI/180),-(float)Math.Cos(angle*Math.PI/180)) };

    private static RouteEdge ExitAt(string id,ulong node,double angle)
    {
        double radians = angle * Math.PI / 180;
        return R(id,2,node,P(0,-100),P((float)(100*Math.Sin(radians)),(float)(-100-100*Math.Cos(radians))));
    }

    [Theory]
    [InlineData(1,false)]
    [InlineData(1,true)]
    [InlineData(-1,false)]
    [InlineData(-1,true)]
    public void UnqualifiedCollectorSplitDoesNotUseAngularSideGuidance(int mirror,bool collector)
    {
        var entry=R("entry",1,2,P(0,0),P(0,-100));
        // Measured exit tangents at the cloverleaf: only 6.881 degrees apart.
        var main=ExitAt("main",3,mirror*1.7716804);
        var auxiliary=ExitAt("auxiliary",4,mirror*8.6526888);
        var selected=collector?auxiliary:main;
        var result=Detector.FindSequence([entry,selected],10,[entry,main,auxiliary]).FirstOrDefault();
        Assert.Null(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NearlyAlignedExitsBelowTheForkSpreadRemainStraight(bool right)
    {
        var entry=R("entry",1,2,P(0,0),P(0,-100));
        var first=JExitAt("first",3,0);
        var second=JExitAt("second",4,4.9);
        Assert.Equal(ManeuverKind.Straight,
            Detector.FindSequence([entry,right?second:first],0,[entry,first,second]).FirstOrDefault()!.Kind);
    }

    [Fact]
    public void MiddleExitOfAShallowThreeWaySplitDoesNotInventASideInstruction()
    {
        var entry=R("entry",1,2,P(0,0),P(0,-100));
        var left=JExitAt("left",3,0);
        var middle=JExitAt("middle",4,3);
        var right=JExitAt("right",5,6.881);
        Assert.Equal(ManeuverKind.Straight,
            Detector.FindSequence([entry,middle],0,[entry,left,middle,right]).FirstOrDefault()!.Kind);
    }

    [Fact]
    public void InvalidNativeCurveCannotBorrowLateralReferenceConnectorsForDirection()
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0));
        var broken = R("prefab:BROKEN:0:1", 2, 3,
            P(0, 0), P(0, 0), new Vector3(0, 10, 0), P(0, -40));
        var side = R("prefab:BROKEN:0:2", 2, 4, P(0, 0), P(40, 0));
        var exit = R("exit", 3, 5, P(0, -40), P(0, -140));
        Assert.Null(Detector.FindSequence([entry, broken, exit], 0, [entry, broken, side, exit]).FirstOrDefault());
    }
    [Fact]
    public void NeighboringPrefabMaySupplyAnAlternativeBranchWithoutAnExternalRoad()
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0));
        var near = R("prefab:NEAR:0:1", 2, 3, P(0, 0), P(0, -40)) with { Junction = new(2, 2, 1) };
        var nearSide = R("prefab:NEAR:0:2", 2, 4, P(0, 0), P(40, 0)) with { Junction = new(2, 2, 1) };
        var sideNeighbor = R("prefab:SIDE:0:1", 4, 8, P(40, 0), P(80, 0)) with { Junction = new(2, 2, 1) };
        var middle = R("middle", 3, 5, P(0, -40), P(0, -140));
        var farTurn = J("far-turn", 5, 6, P(0, -140), P(-100, -140));
        var farStraight = J("far-straight", 5, 7, P(0, -140), P(0, -240));
        var sequence = Detector.FindSequence([entry, near, middle, farTurn], 0,
            [entry, near, nearSide, sideNeighbor, middle, farTurn, farStraight]);
        Assert.Equal(new[] { ManeuverKind.Straight, ManeuverKind.TurnLeft }, sequence.Select(m => m.Kind));
        Assert.Equal("prefab:NEAR", sequence[0].JunctionId);
        Assert.True(sequence[0].HasSeparateApproachRoad);
    }

    [Fact]
    public void AdjacentPrefabTurnsUseNativeCurvesAndAreNotAssumedSeparateCountableIntersections()
    {
        var (route, graph) = AdjacentTurns();
        var sequence = Detector.FindSequence(route, 0, graph);
        Assert.Equal(new[] { ManeuverKind.TurnRight, ManeuverKind.TurnRight }, sequence.Select(m => m.Kind));
        Assert.Equal(new[] { "prefab:FIRST", "prefab:SECOND" }, sequence.Select(m => m.JunctionId));
        Assert.True(sequence[0].HasSeparateApproachRoad);
        Assert.False(sequence[1].HasSeparateApproachRoad);
    }

    [Fact]
    public void AlreadyEnteredOrdinaryPrefabDoesNotHideTheNextDecision()
    {
        var (route, graph) = AdjacentTurns();
        var sequence = Detector.FindSequence(route, 105, graph);
        var next = Assert.Single(sequence);
        Assert.Equal("prefab:SECOND", next.JunctionId);
        Assert.Equal(ManeuverKind.TurnRight, next.Kind);
        Assert.True(next.DistanceMeters > 0);
    }

    [Fact]
    public void GraphReferenceChangeRebuildsItsLookupIndex()
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0));
        var straight = J("straight", 2, 3, P(0, 0), P(0, -100));
        var side = J("side", 2, 4, P(0, 0), P(100, 0));
        RouteEdge[] fork = [entry, straight, side];
        RouteEdge[] forced = [entry, straight];
        Assert.False(Detector.FindSequence([entry, straight], 0, fork).FirstOrDefault()!.IsMainRoadContinuation);
        Assert.True(Detector.FindSequence([entry, straight], 0, forced).FirstOrDefault()!.IsMainRoadContinuation);
        Assert.False(Detector.FindSequence([entry, straight], 0, fork).FirstOrDefault()!.IsMainRoadContinuation);
    }

    private static (RouteEdge[] Route, RouteEdge[] Graph) AdjacentTurns()
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0));
        var first = R("prefab:FIRST:0:1", 2, 3, P(0, 0), P(0, -1),
            P(0, -5), P(5, -10), P(15, -10), P(20, -10)) with { Junction = new(2, 2, 1) };
        var firstStraight = R("prefab:FIRST:0:2", 2, 4, P(0, 0), P(0, -40)) with { Junction = new(2, 2, 1) };
        var second = R("prefab:SECOND:0:1", 3, 5, P(20, -10), P(21, -10),
            P(25, -10), P(30, -5), P(30, 5), P(30, 10)) with { Junction = new(2, 2, 1) };
        var secondStraight = R("prefab:SECOND:0:2", 3, 6,
            P(20, -10), P(21, -10), P(49, -10), P(50, -10)) with { Junction = new(2, 2, 1) };
        var exit = R("exit", 5, 7, P(30, 10), P(30, 110));
        return ([entry, first, second, exit], [entry, first, firstStraight, second, secondStraight, exit]);
    }

    [Fact]
    public void OrderedSequenceContainsStraightThenLeft()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var middle = J("middle", 2, 3, P(0, -100), P(0, -200));
        var firstSide = J("first-side", 2, 4, P(0, -100), P(100, -100));
        var selected = J("selected", 3, 5, P(0, -200), P(-100, -200));
        var secondStraight = J("second-straight", 3, 6, P(0, -200), P(0, -300));
        RouteEdge[] route = [entry, middle, selected];
        RouteEdge[] graph = [entry, middle, firstSide, selected, secondStraight];
        var sequence = Detector.FindSequence(route, 10, graph);
        Assert.Equal(new[] { ManeuverKind.Straight, ManeuverKind.TurnLeft }, sequence.Select(m => m.Kind));
        Assert.Equal(new[] { 90d, 190d }, sequence.Select(m => m.DistanceMeters));
    }

    [Fact]
    public void SequenceRetainsKnownEarlierDecisionButStopsAtUnknownNearerChoice()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var middle = J("middle", 2, 3, P(0, -100), P(0, -200));
        var firstSide = J("first-side", 2, 4, P(0, -100), P(100, -100));
        var beyond = J("beyond", 3, 5, P(0, -200), P(0, -300));
        var brokenSide = J("broken-side", 3, 6, P(float.NaN, -200), P(100, -200));
        var farTurn = J("far-turn", 5, 7, P(0, -300), P(-100, -300));
        var farStraight = J("far-straight", 5, 8, P(0, -300), P(0, -400));
        RouteEdge[] route = [entry, middle, beyond, farTurn];
        RouteEdge[] graph = [entry, middle, firstSide, beyond, brokenSide, farTurn, farStraight];
        var sequence = Detector.FindSequence(route, 0, graph);
        Assert.Equal(ManeuverKind.Straight, Assert.Single(sequence).Kind);
    }
    [Fact]
    public void InvalidNearOrdinaryForkBlocksALaterKnownTurn()
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0));
        var middle = R("middle", 2, 3, P(0, 0), P(0, -100));
        var brokenNearExit = R("near-other", 2, 4, P(float.NaN, 0), P(100, 0));
        var farTurn = R("far-turn", 3, 5, P(0, -100), P(-100, -100));
        var farStraight = R("far-straight", 3, 6, P(0, -100), P(0, -200));
        Assert.Null(Detector.FindSequence([entry, middle, farTurn], 0,
            [entry, middle, brokenNearExit, farTurn, farStraight]).FirstOrDefault());
    }

    [Fact]
    public void ForcedNearBendCanBeSkippedToFindTheNextActualChoice()
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0));
        var middle = R("middle", 2, 3, P(0, 0), P(-100, 0));
        var farTurn = J("far-turn", 3, 5, P(-100, 0), P(-100, -100));
        var farStraight = J("far-straight", 3, 6, P(-100, 0), P(-200, 0));
        var result = Detector.FindSequence([entry, middle, farTurn], 0,
            [entry, middle, farTurn, farStraight]).FirstOrDefault();
        Assert.NotNull(result);
        Assert.Equal("middle", result.EntryId);
        Assert.Equal(200, result.DistanceMeters);
    }

    [Fact]
    public void NativeWindingPassageConfirmsItsEndAndPreservesTheLaterTurn()
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0));
        var circular = R("prefab:CIRCLE:0:1", 2, 3, P(0, 0), P(0, -1),
            P(40, -1), P(40, -41), P(-40, -41), P(-40, -1), P(-41, -1)) with
            { Junction = new(2, 2, 1), NativeEntryTangent = -Vector3.UnitZ, NativeExitTangent = -Vector3.UnitX };
        var alternative = R("prefab:CIRCLE:0:2", 2, 4, P(0, 0), P(0, -60)) with{Junction=new(2,2,1)};
        var exit = R("exit", 3, 5, P(-41, -1), P(-141, -1));
        var straight = R("straight", 4, 6, P(0, -60), P(0, -160));
        var laterTurn = J("later-turn", 5, 7, P(-141, -1), P(-141, -101)) with{NativeEntryTangent=-Vector3.UnitX};
        var laterStraight = J("later-straight", 5, 8, P(-141, -1), P(-241, -1)) with{NativeEntryTangent=-Vector3.UnitX};
        RouteEdge[] route = [entry, circular, exit, laterTurn];
        RouteEdge[] graph = [entry, circular, alternative, exit, straight, laterTurn, laterStraight];
        var sequence = Detector.FindSequence(route, 0, graph, out double confirmed);
        Assert.Equal(new[] { ManeuverKind.TurnLeft, ManeuverKind.TurnRight }, sequence.Select(action => action.Kind));
        Assert.Equal(route.Sum(RouteGeometry.Length), confirmed, .001);
        var whileInside = Assert.Single(Detector.FindSequence(route, 105, graph, out confirmed));
        Assert.Equal(ManeuverKind.TurnRight, whileInside.Kind);
        Assert.Equal(route.Sum(RouteGeometry.Length), confirmed, .001);
        double circularLength = circular.Points.Zip(circular.Points.Skip(1))
            .Sum(p => (double)Vector3.Distance(p.First, p.Second));
        var after = Detector.FindSequence(route, 100 + circularLength + 10, graph).FirstOrDefault();
        Assert.Equal(ManeuverKind.TurnRight, after!.Kind);
        Assert.Equal("exit", after.EntryId);
    }

    [Fact]
    public void SoleForwardOutletRecordsWhyItDoesNotNeedAnAction()
    {
        var selected = J("prefab:SOLE:0:1", 2, 3, P(0, 0), P(0, -100))
            with { NativeEntryTangent = -Vector3.UnitZ, NativeExitTangent = -Vector3.UnitZ };
        var reversal = J("prefab:SOLE:0:2", 2, 4, P(0, 0), P(0, 100))
            with { NativeEntryTangent = -Vector3.UnitZ, NativeExitTangent = Vector3.UnitZ };
        var detector = Detector;
        Assert.Empty(detector.FindSequence([selected], 0, [selected, reversal], out double confirmed));
        Assert.Equal(RouteGeometry.Length(selected), confirmed, .001);
        Assert.Equal(JunctionNoActionReason.SoleForwardOutlet, detector.JunctionNoActions[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SoleNativeOutletIsPlannedEvenWhenJoinPriorityIsUndetermined(bool turns)
    {
        Vector3 exit = turns ? -Vector3.UnitX : -Vector3.UnitZ;
        Vector3 end = P(0, -60);
        NativeLaneGeometry geometry = new(71, [
            new(0, P(0, 0), end, -Vector3.UnitZ, exit, [], []),
            new(1, P(10, 0), end, -Vector3.UnitZ, exit, [], [])
        ]);
        LaneConnection[] lanes = [new(2, 0, 3, 0), new(4, 0, 3, 0)];
        RouteEdge Passage(ulong entry, int curve, Vector3 start)
        {
            Vector3[] points = [start, end];
            return R($"prefab:TIED:{curve}:2", entry, 3, points) with
            {
                Junction = new(2, 2, 1),
                NativeEntryTangent = -Vector3.UnitZ, NativeExitTangent = exit, LaneConnections = lanes,
                LanePaths = [new(71, entry, 3, 0, 0, 0, 0, 1, 1, [curve], points, Vector3.Distance(start, end))
                    { NativeGeometry = geometry }]
            };
        }
        var selected = Passage(2, 0, P(0, 0));
        var peer = Passage(4, 1, P(10, 0));
        Assert.Equal(RoadJoinRole.Ambiguous, RoadJoinClassifier.Classify(selected).Role);
        var detector = Detector;
        var actions = detector.FindSequence([selected], 0, [selected, peer], out double confirmed, out bool unresolved);
        Assert.False(unresolved);
        Assert.Equal(RouteGeometry.Length(selected), confirmed, .001);
        if (turns) Assert.Equal(ManeuverKind.TurnLeft, Assert.Single(actions).Kind);
        else
        {
            Assert.Empty(actions);
            Assert.Equal(JunctionNoActionReason.SoleOutletFollowsNativeLanes, detector.JunctionNoActions[0]);
        }
    }

    [Fact]
    public void LateralLaneReferenceConnectorsDoNotMakeASimplePrefabComplex()
    {
        var entry = R("entry", 1, 2, P(0, 100), P(0, 0));
        // The connectors create two right angles, but the actual internal curve is straight.
        var selected = R("prefab:SIMPLE:0:1", 2, 3,
            P(0, 0), P(10, 0), P(10, -40), P(0, -40)) with { Junction = new(2, 2, 1) };
        var alternative = R("prefab:SIMPLE:0:2", 2, 4, P(0, 0), P(0, -50)) with { Junction = new(2, 2, 1) };
        var exit = R("exit", 3, 5, P(0, -40), P(-100, -40));
        var straight = R("straight", 4, 6, P(0, -50), P(0, -150));
        var instruction = Detector.FindSequence([entry, selected, exit], 0,
            [entry, selected, alternative, exit, straight]).FirstOrDefault();
        Assert.Equal(ManeuverKind.Straight, instruction!.Kind);
    }

    [Fact]
    public void ASeparateReverseFacingExitDoesNotCreateAForwardChoice()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var outgoing = R("outgoing", 2, 3, P(0, -100), P(0, -200));
        var reversal = R("separate-return", 2, 4, P(0, -100), P(2, 0));
        Assert.Null(Detector.FindSequence([entry, outgoing], 0, [entry, outgoing, reversal]).FirstOrDefault());
    }

    [Fact]
    public void SingleContinuationAndNaturalBendDoNotProduceInstructions()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(100, 0));
        var bend = R("bend", 2, 3, P(100, 0), P(100, 100));
        Assert.Null(Detector.FindSequence([entry, bend], 0, [entry, bend]).FirstOrDefault());
    }

    [Theory]
    [InlineData(-40, ManeuverKind.KeepLeft)]
    [InlineData(40, ManeuverKind.KeepRight)]
    public void ShallowForkUsesExitOrderingRatherThanCallingEveryBendATurn(float x, ManeuverKind expected)
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var chosen = R("prefab:CROSS:0:1", 2, 3, P(0, -100), P(x, -200)) with{Junction=new(3,3,1)};
        var other = R("prefab:CROSS:0:2", 2, 4, P(0, -100), P(-x, -200)) with{Junction=new(3,3,1)};
        Assert.Equal(expected, Detector.FindSequence([entry, chosen], 0, [entry, chosen, other]).FirstOrDefault()!.Kind);
    }

    [Theory]
    [InlineData(2,2,0)]
    [InlineData(1,2,1)]
    [InlineData(2,1,1)]
    public void ForkDoesNotUseAngularSideGuidanceWithoutCrossingJunction(int entries,int exits,int crossings)
    {
        var entry=R("entry",1,2,P(0,0),P(0,-100));
        var chosen=R("prefab:FORK:0:1",2,3,P(0,-100),P(40,-200)) with{Junction=new(entries,exits,crossings)};
        var other=R("prefab:FORK:0:2",2,4,P(0,-100),P(-40,-200)) with{Junction=chosen.Junction};
        Assert.Null(Detector.FindSequence([entry,chosen],0,[entry,chosen,other]).FirstOrDefault());
    }

    [Fact]
    public void ThroughRoadWithPerpendicularAlternativeIsStraight()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var chosen = J("chosen", 2, 3, P(0, -100), P(0, -200));
        var other = J("other", 2, 4, P(0, -100), P(100, -100));
        Assert.Equal(ManeuverKind.Straight, Detector.FindSequence([entry, chosen], 0, [entry, chosen, other]).FirstOrDefault()!.Kind);
    }

    [Fact]
    public void PrefabUsesNativeTangentsInsteadOfExternalRoadsAndReferenceJoins()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        // The initial tiny lane-reference segment points right, despite the complete exit being left.
        var selected = R("prefab:ABC:0:1", 2, 3, P(0, -100), P(2, -100), P(-40, -140)) with { Junction = new(2, 2, 1),NativeEntryTangent=-Vector3.UnitZ,NativeExitTangent=-Vector3.UnitX };
        var alternative = R("prefab:ABC:0:2", 2, 4, P(0, -100), P(0, -140)) with { Junction = new(2, 2, 1) };
        var exit = R("left", 3, 5, P(-40, -140), P(-140, -140));
        var straight = R("straight", 4, 6, P(0, -140), P(0, -240));
        var result = Detector.FindSequence([entry, selected, exit], 10,
            [entry, selected, alternative, exit, straight]).FirstOrDefault();
        Assert.Equal(ManeuverKind.TurnLeft, result!.Kind);
        Assert.Equal(90, result.DistanceMeters);
    }

    [Fact]
    public void DuplicateLaneConnectionsToSamePrefabExitAreOneChoice()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var first = R("prefab:ABC:0:1", 2, 3, P(0, -100), P(0, -140));
        var duplicate = R("prefab:ABC:0:1", 2, 3, P(0, -100), P(1, -120), P(0, -140));
        var exit = R("exit", 3, 4, P(0, -140), P(0, -240));
        Assert.Null(Detector.FindSequence([entry, first, exit], 0, [entry, first, duplicate, exit]).FirstOrDefault());
    }

    [Fact]
    public void ReverseIncomingRoadIsNotAnAdditionalExit()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var reverse = R("entry", 2, 1, P(0, -100), P(0, 0));
        var outgoing = R("outgoing", 2, 3, P(0, -100), P(0, -200));
        Assert.Null(Detector.FindSequence([entry, outgoing], 0, [entry, reverse, outgoing]).FirstOrDefault());
    }

    [Fact]
    public void ExplicitPrefabCurveCanConfirmAnExitWithoutAnExternalRoad()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var chosen = R("prefab:A:0:1", 2, 3, P(0, -100), P(0, -140)) with { Junction = new(2, 2, 1) };
        var other = R("prefab:A:0:2", 2, 4, P(0, -100), P(40, -100)) with { Junction = new(2, 2, 1) };
        var exit = R("exit", 3, 5, P(0, -140), P(0, -240));
        Assert.Equal(ManeuverKind.Straight,
            Detector.FindSequence([entry, chosen, exit], 0, [entry, chosen, other, exit]).FirstOrDefault()!.Kind);
    }

    [Fact]
    public void SharedNodeAllowsEndpointOffsetButInvalidRouteProgressRemainsUnknown()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var gap = J("exit", 2, 3, P(0, -110), P(0, -200));
        var alternative = J("other", 2, 4, P(0, -100), P(100, -100));
        Assert.Equal(ManeuverKind.Straight, Detector.FindSequence([entry, gap], 0, [entry, gap, alternative]).FirstOrDefault()!.Kind);
        Assert.Null(Detector.FindSequence([entry, gap], double.NaN, [entry, gap, alternative]).FirstOrDefault());
    }

    [Fact]
    public void PassedDecisionIsSkippedAndStableIdDoesNotDependOnRoutePrefix()
    {
        var prefix = R("prefix", 7, 1, P(0, 100), P(0, 0));
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var exit = J("exit", 2, 3, P(0, -100), P(100, -100));
        var other = J("other", 2, 4, P(0, -100), P(0, -200));
        var graph = new[] { prefix, entry, exit, other };
        var first = Detector.FindSequence([prefix, entry, exit], 50, graph).FirstOrDefault();
        var trimmed = Detector.FindSequence([entry, exit], 0, graph).FirstOrDefault();
        Assert.Equal(first!.Id, trimmed!.Id);
        Assert.Null(Detector.FindSequence([entry, exit], 101, graph).FirstOrDefault());
    }

    [Fact]
    public void SelectedReversalCanBeIdentifiedAsUTurn()
    {
        var entry = R("entry", 1, 2, P(0, 0), P(0, -100));
        var reversal = J("reversal", 2, 3, P(0, -100), P(1, 0));
        var other = J("other", 2, 4, P(0, -100), P(0, -200));
        Assert.Equal(ManeuverKind.UTurn, Detector.FindSequence([entry, reversal], 0, [entry, reversal, other]).FirstOrDefault()!.Kind);
    }
    public static IEnumerable<object?[]> JunctionAngleCases()
    {
        (double Angle, ManeuverKind Kind)[] directions =
            [(-90, ManeuverKind.TurnLeft), (90, ManeuverKind.TurnRight),
             (-20, ManeuverKind.KeepLeft), (20, ManeuverKind.KeepRight),
             (179, ManeuverKind.UTurn), (0, ManeuverKind.Straight)];
        PrefabJunctionInfo?[] classifications = [null, new(2,2,0), new(1,2,1), new(2,1,1), new(2,2,1)];
        foreach (var (angle, kind) in directions)
        foreach (var junction in classifications)
            yield return [angle, kind, junction];
    }

    [Theory]
    [MemberData(nameof(JunctionAngleCases))]
    public void AllAngularDirectionsRequireTheSameConfirmedJunction(
        double angle, ManeuverKind expected, PrefabJunctionInfo? junction)
    {
        var entry = R("entry", 1, 2, P(0,0), P(0,-100));
        var chosen = JExitAt("chosen", 3, angle) with { Junction = junction };
        var other = JExitAt("other", 4, angle == 0 ? 90 : -angle) with { Junction = junction };
        var result = Detector.FindSequence([entry, chosen], 0, [entry, chosen, other]).FirstOrDefault();
        if (junction?.IsJunction == true) Assert.Equal(expected, result!.Kind);
        else Assert.Null(result);
    }

}

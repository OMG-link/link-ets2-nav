using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal enum JunctionLaneBoundary { Conflict }
internal enum JunctionLanePointKind { Section, ConflictStart, ChannelBoundary, NativeDivergence }
internal sealed record JunctionLanePoint(int Curve, float Parameter, JunctionLanePointKind Kind,
    IReadOnlyList<int> Path, ulong Exit, int BoundaryCurve, float BoundaryParameter)
{
    public int? ForkCurve { get; init; }
}

internal sealed record JunctionLane(int Curve, Vector3 Position, double Lateral, IReadOnlySet<ulong> Exits)
{
    internal IReadOnlyList<JunctionLanePoint> Points { get; init; } = [];
}

internal sealed record JunctionLaneLayout(JunctionLaneBoundary Boundary, IReadOnlyList<JunctionLane> Lanes)
{
    internal JunctionV3Evidence? V3 { get; init; }
    internal string? MapContext { get; init; }
    internal ulong Approach { get; init; }
    internal LanePolyline? Reference { get; init; }
    internal Vector3 SectionPoint { get; init; }
    internal Vector3 SectionDirection { get; init; }

    internal string BoundaryEvidence => V3 is {} v3
        ? $"conflict {v3.Conflict}, section {v3.Section}, verified reverse distance {v3.ReverseMeters:F3} m"
        : string.Join(", ", Lanes.SelectMany(lane => lane.Points)
        .Select(point => $"{point.Kind} {point.BoundaryCurve}@{point.BoundaryParameter:F3}").Distinct());

    internal string? Instruction(ulong exit)
    {
        int[] selected = Enumerable.Range(0, Lanes.Count).Where(index => Lanes[index].Exits.Contains(exit)).ToArray();
        if(selected.Length==0&&V3 is {} evidence)
            throw new JunctionOfflineContractException("native-outlet-coverage",MapContext??$"approach {Approach:X16}",
                $"Exit {exit:X16}, {BoundaryEvidence}, components [{string.Join(',',evidence.Objects.Select(uid=>$"{uid:X16}"))}].");
        if (selected.Length == 0)
            throw new NavigationContractException($"{MapContext}, approach {Approach:X16}, exit {exit:X16}, "
                + $"curves [{string.Join(',', Lanes.Select(lane => lane.Curve))}], boundaries [{BoundaryEvidence}]: "
                + "No lane at the junction boundary reaches the route exit.");
        bool contiguous = selected[^1] - selected[0] + 1 == selected.Length;
        bool interior = selected[0] > 0 && selected[^1] < Lanes.Count - 1;
        if (contiguous && interior && selected[0] == Lanes.Count - 1 - selected[^1])
            return selected.Length == 1 ? "走中间车道"
                : "走中间" + (selected.Length == 2 ? "两" : NavigationPrompts.Number(selected.Length)) + "条车道";
        if (!contiguous || interior)
            return "走左侧第" + string.Join("、第", selected.Select(index => NavigationPrompts.Number(index + 1))) + "车道";
        return LaneInstructionFormatter.Selection(Lanes.Count, selected);
    }
}

/// <summary>Determine which physical lanes exist before an at-grade junction and where each leads.</summary>
internal sealed class JunctionLaneAnalyzer
{
    private readonly record struct Stop(int Curve, float Parameter, int? ForkCurve = null);
    private sealed record Movement(int[] Curves, ulong Exit, Stop? Conflict);
    private sealed record LaneSample(Movement Movement, Stop Stop, JunctionLanePoint Proof, Vector3 Point, double Lateral);

    private readonly Prefab prefab;
    private readonly string context;
    private readonly PrefabDescriptor descriptor;
    private readonly PrefabPlacement placement;
    private readonly ILookup<int, ulong> outputs;
    private readonly ILookup<int, Intersection> conflicts;
    private readonly NativeLaneCurve[] curves;
    private readonly LanePolyline?[] geometry;
    private readonly ILookup<int, int> approachesByCurve;

    internal JunctionLaneAnalyzer(Prefab prefab, PrefabDescriptor descriptor, PrefabPlacement placement,
        IReadOnlyList<Intersection> conflicts, string context)
    {
        this.prefab = prefab;
        this.descriptor = descriptor;
        this.placement = placement;
        this.context = context;
        this.conflicts = conflicts.ToLookup(crossing => (int)crossing.CurveId);
        outputs = placement.ControlNodes.SelectMany((control, index) => control.OutputLines.Where(curve => curve >= 0)
            .Select(curve => (curve, prefab.Nodes[index].Uid))).ToLookup(pair => pair.curve, pair => pair.Uid);
        curves = descriptor.NavCurves.Select((curve, index) => new NativeLaneCurve(index, curve.StartPosition, curve.EndPosition,
            Forward(curve.StartRotation) * curve.Length, Forward(curve.EndRotation) * curve.Length,
            curve.NextLines.ToArray(), curve.PreviousLines.ToArray())).ToArray();
        geometry = new LanePolyline?[curves.Length];
        approachesByCurve = placement.ControlNodes.SelectMany((node, index) =>
            PrefabLaneTopology.ReachableCurves(descriptor, node.InputLines.Where(curve => curve >= 0))
                .Select(curve => (curve, index))).ToLookup(pair => pair.curve, pair => pair.index);
    }

    private static Vector3 Forward(Quaternion rotation) => Vector3.Transform(-Vector3.UnitZ, rotation);

    internal bool ApproachCrosses(int index) => conflicts.Any(group => approachesByCurve[group.Key].Contains(index));
    internal NavigationContractException MissingLayout(int index)
    {
        var curves = approachesByCurve.Where(group => group.Contains(index)).Select(group => group.Key).ToArray();
        var exits = curves.SelectMany(curve => outputs[curve]).Distinct().Select(exit => $"{exit:X16}");
        return new($"{context}, prefab {prefab.Uid:X16}, approach {prefab.Nodes[index].Uid:X16}, "
            + $"exits [{string.Join(',', exits)}], curves [{string.Join(',', curves)}], "
            + $"conflict ranges [{ConflictEvidence(curves)}]: no lane layout for the native crossing.");
    }

    internal JunctionLaneLayout? ForApproach(int approach)
    {
        ulong entry = prefab.Nodes[approach].Uid;
        var control = placement.ControlNodes[approach];
        var movements = new List<Movement>();
        var path = new List<int>();
        var active = new HashSet<int>();
        var approaches = control.InputLines.Where(curve => curve >= 0).Distinct().ToArray();
        foreach (int curve in approaches) Walk(curve, 0, null, double.PositiveInfinity);
        if (movements.Count == 0) return null;

        // A path with no crossing or control on this approach is an independent fork
        // or a pass-through. That approach belongs to the native component planner.
        var anchors = movements.Select(movement => (Movement: movement, Stop: movement.Conflict))
            .Where(candidate => candidate.Stop.HasValue).Select(candidate => (candidate.Movement, Stop: candidate.Stop!.Value))
            .OrderBy(candidate => DistanceTo(candidate.Movement, candidate.Stop)).ToArray();
        if (anchors.Length == 0) return null;

        var (referenceMovement, first) = anchors[0];
        var reference = Reference(referenceMovement, first);
        Vector3 referencePoint = curves[first.Curve].Position(first.Parameter);
        var referenceHeading = reference.Heading(reference.Project(referencePoint).Along);
        if (referenceHeading == Vector3.Zero)
            throw Failure(entry, referenceMovement.Exit, referenceMovement.Curves, "No directed approach tangent at the selection position.");

        var samples = movements.Select(movement =>
        {
            // A crossing movement is sampled at the entrance of its own conflict.
            // A bypass uses the common section only while still on the approach.
            var (stop, bound, kind) = movement.Conflict is { } conflict
                ? (conflict, conflict, JunctionLanePointKind.ConflictStart)
                : AtSection(movement, approach, referencePoint, referenceHeading, movements);
            var point = curves[stop.Curve].Position(stop.Parameter);
            var evidence = new JunctionLanePoint(stop.Curve, stop.Parameter, kind, movement.Curves, movement.Exit, bound.Curve, bound.Parameter)
                { ForkCurve = stop.ForkCurve };
            return new LaneSample(movement, stop, evidence, point, Lateral(reference, point));
        }).OrderBy(sample => sample.Lateral).ToArray();

        var lanes = new List<List<LaneSample>>();
        foreach (var sample in samples)
        {
            // Several PPD movements can leave the same lane at its stopping point.
            // A shared curve or a shared predecessor at the same physical point
            // preserves the union of their allowed exits.
            var shared = lanes.Where(group => group.Any(member => SameLane(member, sample))).ToArray();
            if (shared.Length == 0) lanes.Add([sample]);
            else
            {
                shared[0].Add(sample);
                foreach (var other in shared.Skip(1))
                {
                    shared[0].AddRange(other);
                    lanes.Remove(other);
                }
            }
        }
        var result = lanes.Select(group => new JunctionLane(group[0].Stop.Curve, placement.ToWorld(group[0].Point),
            group.Average(sample => sample.Lateral), group.Select(sample => sample.Movement.Exit).ToHashSet())
            { Points = group.Select(sample => sample.Proof).Distinct().ToArray() })
            .OrderBy(lane => lane.Lateral).ToArray();
        return new(JunctionLaneBoundary.Conflict, result)
        {
            MapContext = $"{context}, prefab {prefab.Uid:X16}", Approach = entry, Reference = reference,
            SectionPoint = referencePoint, SectionDirection = referenceHeading
        };

        void Walk(int index, double along, Stop? conflict, double conflictAlong)
        {
            if (!active.Add(index)) return;
            path.Add(index);
            // A record on a later curve may cover part of a preceding curve.
            // Keep the earliest entrance of any conflict along the full path.
            float? firstCrossing = conflicts[index].Select(crossing => (float?)(crossing.Position - crossing.Radius)).Min();
            if (firstCrossing is { } meters && along + meters < conflictAlong)
            {
                conflict = ConflictStart(meters);
                conflictAlong = Math.Max(0, along + meters);
            }
            foreach (ulong exit in outputs[index]) movements.Add(new(path.ToArray(), exit, conflict));
            foreach (int next in curves[index].Next) Walk(next, along + descriptor.NavCurves[index].Length, conflict, conflictAlong);
            path.RemoveAt(path.Count - 1);
            active.Remove(index);
        }

        Stop ConflictStart(float meters)
        {
            int offset = path.Count - 1;
            while (meters < 0 && offset > 0) meters += descriptor.NavCurves[path[--offset]].Length;
            int index = path[offset];
            return new(index, Math.Clamp(meters / descriptor.NavCurves[index].Length, 0, 1));
        }
    }

    private (Stop Point, Stop Boundary, JunctionLanePointKind Kind) AtSection(Movement movement, int approach,
        Vector3 point, Vector3 direction, IReadOnlyList<Movement> movements)
    {
        var bound = ChannelBoundary(movement, approach, direction);
        foreach (int index in movement.Curves)
        {
            float limit = bound is { } boundary && boundary.Curve == index ? boundary.Parameter : 1;
            if (ForwardSectionParameter(curves[index], point, direction, limit) is { } intersection)
            {
                var sample = new Stop(index, intersection);
                return (sample, bound ?? sample, JunctionLanePointKind.Section);
            }
            if (bound is { } leave && leave.Curve == index)
                return (leave, leave, JunctionLanePointKind.ChannelBoundary);
        }
        if (NativeDivergence(movement, movements) is { } fork)
            return (fork, fork, JunctionLanePointKind.NativeDivergence);
        throw Failure(prefab.Nodes[approach].Uid, movement.Exit, movement.Curves,
            "The bypass has no forward approach section or verified departure boundary.");
    }

    private Stop? NativeDivergence(Movement bypass, IReadOnlyList<Movement> movements)
    {
        // A conflict on an outbound branch can put the normal section wholly
        // beyond a bypass. Trace back to a native fork shared by the inbound
        // tracks. A companion lane can use the same cross-section on its own path.
        var branches = new HashSet<(int Curve, int Root)>();
        var conflicts = movements.Where(movement => movement.Conflict is not null).ToArray();
        foreach (var peer in movements.Where(movement => movement.Conflict is null && movement.Exit == bypass.Exit))
            foreach (var crossing in conflicts.Where(movement => movement.Exit != peer.Exit))
            {
                int shared = 0;
                while (shared < peer.Curves.Length && shared < crossing.Curves.Length
                    && peer.Curves[shared] == crossing.Curves[shared]) shared++;
                if (shared == 0 || shared == peer.Curves.Length || shared == crossing.Curves.Length) continue;
                if (Array.IndexOf(crossing.Curves, crossing.Conflict!.Value.Curve) < shared) continue;
                if (Vector3.DistanceSquared(curves[peer.Curves[^1]].End, curves[crossing.Curves[^1]].End) < .35f * .35f) continue;
                branches.Add((peer.Curves[shared - 1], peer.Curves[0]));
            }

        Stop? best = null;
        double station = double.NegativeInfinity;
        bool bestOnPath = false;
        foreach (var (fork, root) in branches.OrderBy(branch => branch.Curve))
        {
            var center = curves[fork].End;
            var heading = curves[fork].EndTangent;
            heading.Y = 0;
            if (heading.LengthSquared() <= .000001f) continue;
            heading = Vector3.Normalize(heading);
            float width = Vector3.Distance(curves[root].Start, curves[bypass.Curves[0]].Start) + 4.5f;
            foreach (int index in bypass.Curves)
            {
                if (index == fork)
                {
                    Consider(new(index, 1, fork), onPath: true);
                    break;
                }
                if (ForwardSectionParameter(curves[index], center, heading, 1) is not { } t) continue;
                var delta = curves[index].Position(t) - center;
                var tangent = curves[index].Tangent(t);
                tangent.Y = 0;
                if (delta.LengthSquared() <= width * width && tangent.LengthSquared() > .000001f
                    && Vector3.Dot(Vector3.Normalize(tangent), heading) >= .8f)
                {
                    Consider(new(index, t, fork), onPath: false);
                    break;
                }
            }
        }
        return best;

        void Consider(Stop sample, bool onPath)
        {
            double distance = DistanceTo(bypass, sample);
            if (onPath && !bestOnPath || onPath == bestOnPath && distance > station)
            {
                bestOnPath = onPath;
                station = distance;
                best = sample;
            }
        }
    }

    private static float? ForwardSectionParameter(NativeLaneCurve curve, Vector3 point, Vector3 direction, float limit)
    {
        // Project the Hermite polynomial onto the section normal. Split it into
        // monotone intervals so even multiple crossings on one curve are ordered.
        double from = Vector3.Dot(curve.Start - point, direction);
        double to = Vector3.Dot(curve.End - point, direction);
        double first = Vector3.Dot(curve.StartTangent, direction);
        double last = Vector3.Dot(curve.EndTangent, direction);
        double a = 2 * (from - to) + first + last;
        double b = 3 * (to - from) - 2 * first - last;
        var knots = new List<double> { 0, limit };
        double discriminant = b * b - 3 * a * first;
        if (Math.Abs(a) < 1e-9)
        {
            if (Math.Abs(b) > 1e-9) Add(-first / (2 * b));
        }
        else if (discriminant > 0)
        {
            double root = Math.Sqrt(discriminant);
            Add((-b - root) / (3 * a));
            Add((-b + root) / (3 * a));
        }
        knots.Sort();
        const double mapPrecision = .001;
        for (int i = 1; i < knots.Count; i++)
        {
            double lo = knots[i - 1], hi = knots[i];
            double before = Value(lo), after = Value(hi);
            if (after <= before || before > mapPrecision || after < -mapPrecision) continue;
            for (int iteration = 0; iteration < 24; iteration++)
            {
                double middle = (lo + hi) / 2;
                if (Value(middle) < 0) lo = middle;
                else hi = middle;
            }
            float parameter = (float)((lo + hi) / 2);
            if (Vector3.Dot(curve.Tangent(parameter), direction) > .001f) return parameter;
        }
        return null;

        double Value(double t) => ((a * t + b) * t + first) * t + from;
        void Add(double t) { if (t > 0 && t < limit) knots.Add(t); }
    }

    private Stop? ChannelBoundary(Movement movement, int approach, Vector3 direction)
    {
        // An uncontrolled movement can join cross traffic or turn away from the
        // incoming approach before it meets the common section.
        int first = movement.Curves[0];
        var incoming = curves[first].StartTangent;
        incoming.Y = 0;
        if (incoming.LengthSquared() > .000001f) direction = Vector3.Normalize(incoming);
        foreach (int index in movement.Curves)
        {
            if (index != first && approachesByCurve[index].Any(other => other != approach))
                return new(index, 0);
            int count = SampleCount(index);
            for (int i = 0; i <= count; i++)
            {
                var tangent = curves[index].Tangent((float)i / count);
                tangent.Y = 0;
                if (tangent.LengthSquared() > .000001f && Vector3.Dot(Vector3.Normalize(tangent), direction) <= .5f)
                    return new(index, (float)Math.Max(0, i - 1) / count);
            }
        }
        return null;
    }

    private bool SameLane(LaneSample a, LaneSample b)
    {
        if (a.Stop.Curve == b.Stop.Curve) return true;
        if (Math.Abs(a.Lateral - b.Lateral) < .001)
        {
            // A stop on the shared path precedes the point where these movements
            // become different lanes. A farther sample cannot add a lane there.
            foreach (var (left, right) in a.Movement.Curves.Zip(b.Movement.Curves))
            {
                if (left != right) break;
                if (left == a.Stop.Curve || right == b.Stop.Curve) return true;
            }
            if (a.Movement.Curves[0] == b.Movement.Curves[0])
            {
                var (earlier, later) = DistanceTo(a.Movement, a.Stop) <= DistanceTo(b.Movement, b.Stop) ? (a, b) : (b, a);
                if (SharesStoppingTrack(earlier, later)) return true;
            }
        }
        float distance = Vector3.DistanceSquared(a.Point, b.Point);
        return distance <= .35f * .35f
            && (curves[a.Stop.Curve].Previous.Intersect(curves[b.Stop.Curve].Previous).Any()
                || curves[a.Stop.Curve].Next.Contains(b.Stop.Curve) || curves[b.Stop.Curve].Next.Contains(a.Stop.Curve)
                || a.Movement.Curves[0] == b.Movement.Curves[0]);
    }

    private bool SharesStoppingTrack(LaneSample earlier, LaneSample later)
    {
        var heading = curves[earlier.Stop.Curve].Tangent(earlier.Stop.Parameter);
        heading.Y = 0;
        if (heading.LengthSquared() < .000001f) return false;
        heading = Vector3.Normalize(heading);
        // PPD movements can duplicate the same directed track up to a channel
        // departure. Prove that they still coincide at the earlier boundary.
        foreach (int index in later.Movement.Curves)
        {
            var track = Geometry(index);
            var (station, _) = track.Project(earlier.Point);
            var nearest = track.At(station);
            bool last = index == later.Stop.Curve;
            double limit = last ? track.Project(later.Point).Along : track.Length;
            if (station <= limit + .05 && Vector3.DistanceSquared(earlier.Point, nearest) <= .15f * .15f
                && Vector3.Dot(heading, track.Heading(station)) >= .98f)
                return true;
            if (last) break;
        }
        return false;
    }

    private LanePolyline Reference(Movement movement, Stop stop)
    {
        var points = new List<Vector3>();
        foreach (int index in movement.Curves)
        {
            if (index == stop.Curve)
            {
                for (int i = 0; i <= SampleCount(index); i++)
                    points.Add(curves[index].Position(stop.Parameter * i / SampleCount(index)));
                break;
            }
            points.AddRange(Geometry(index).Points);
        }
        if (points.Count == 0 || Vector3.DistanceSquared(points[0], points[^1]) < .01f)
        {
            var point = curves[stop.Curve].Position(stop.Parameter);
            var tangent = curves[stop.Curve].Tangent(stop.Parameter);
            tangent.Y = 0;
            if (tangent.LengthSquared() > .000001f) points.Insert(0, point - Vector3.Normalize(tangent));
        }
        return new(points);
    }

    private static double Lateral(LanePolyline reference, Vector3 point)
    {
        double station = reference.Project(point).Along;
        Vector3 tangent = reference.Heading(station);
        Vector3 delta = point - reference.At(station);
        return Vector3.Dot(delta, new(-tangent.Z, 0, tangent.X));
    }

    private int SampleCount(int index) => Math.Clamp((int)Math.Ceiling(descriptor.NavCurves[index].Length), 4, 256);

    private LanePolyline Geometry(int index) => geometry[index] ??= new(Enumerable.Range(0, SampleCount(index) + 1)
        .Select(i => curves[index].Position((float)i / SampleCount(index))));

    private double DistanceTo(Movement movement, Stop stop)
        => movement.Curves.TakeWhile(index => index != stop.Curve).Sum(index => descriptor.NavCurves[index].Length)
            + descriptor.NavCurves[stop.Curve].Length * stop.Parameter;

    private string ConflictEvidence(IEnumerable<int> related) => string.Join(", ", related.SelectMany(curve => conflicts[curve])
        .Select(crossing => $"{crossing.CurveId}: {crossing.Position:F3} m ? {crossing.Radius:F3} m"));

    private NavigationContractException Failure(ulong entry, ulong exit, IReadOnlyList<int> related, string reason)
        => new($"{context}, prefab {prefab.Uid:X16}, approach {entry:X16}, exit {exit:X16}, "
            + $"curves [{string.Join(',', related)}], conflict ranges [{ConflictEvidence(related)}]: {reason}");
}

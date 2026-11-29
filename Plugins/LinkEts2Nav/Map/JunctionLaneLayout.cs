using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal enum JunctionLaneBoundary { Signal, MarkedStop, Conflict }

internal sealed record JunctionLane(int Curve, Vector3 Position, double Lateral, IReadOnlySet<ulong> Exits);

internal sealed record JunctionLaneLayout(JunctionLaneBoundary Boundary, IReadOnlyList<JunctionLane> Lanes)
{
    internal string? MapContext { get; init; }
    internal ulong Approach { get; init; }

    internal string? Instruction(ulong exit)
    {
        int[] selected = Enumerable.Range(0, Lanes.Count).Where(index => Lanes[index].Exits.Contains(exit)).ToArray();
        if (selected.Length == 0)
            throw new NavigationContractException($"{MapContext}, approach {Approach:X16}, exit {exit:X16}, "
                + $"curves [{string.Join(',', Lanes.Select(lane => lane.Curve))}]: No lane at the junction boundary reaches the route exit.");
        if (selected[^1] - selected[0] + 1 != selected.Length || selected[0] > 0 && selected[^1] < Lanes.Count - 1)
            return "走左侧第" + string.Join("、第", selected.Select(index => NavigationPrompts.Number(index + 1))) + "车道";
        return LaneInstructionFormatter.Selection(Lanes.Count, selected);
    }
}

/// <summary>Determine which physical lanes exist before an at-grade junction and where each leads.</summary>
internal sealed class JunctionLaneAnalyzer
{
    private readonly record struct Stop(int Curve, float Parameter, JunctionLaneBoundary Kind);
    private sealed record Movement(int[] Curves, ulong Exit, Stop? Signal, Stop? Marked, Stop? Conflict);
    private sealed record LaneSample(Movement Movement, Stop Stop, Vector3 Point, double Lateral);

    private readonly Prefab prefab;
    private readonly string context;
    private readonly PrefabDescriptor descriptor;
    private readonly PrefabPlacement placement;
    private readonly ILookup<int, ulong> outputs;
    private readonly HashSet<int> signals;
    private readonly ILookup<int, Intersection> conflicts;
    private readonly NativeLaneCurve[] curves;
    private readonly LanePolyline?[] geometry;
    private readonly Vector3[] markedStops;

    internal JunctionLaneAnalyzer(Prefab prefab, PrefabDescriptor descriptor, PrefabPlacement placement,
        IReadOnlyList<Intersection> conflicts, IReadOnlySet<int> signals, IEnumerable<Vector3> markedStops, string context)
    {
        this.prefab = prefab;
        this.descriptor = descriptor;
        this.placement = placement;
        this.context = context;
        this.signals = signals.ToHashSet();
        this.conflicts = conflicts.ToLookup(crossing => (int)crossing.CurveId);
        this.markedStops = markedStops.ToArray();
        outputs = placement.ControlNodes.SelectMany((control, index) => control.OutputLines.Where(curve => curve >= 0)
            .Select(curve => (curve, prefab.Nodes[index].Uid))).ToLookup(pair => pair.curve, pair => pair.Uid);
        curves = descriptor.NavCurves.Select((curve, index) => new NativeLaneCurve(index, curve.StartPosition, curve.EndPosition,
            Forward(curve.StartRotation) * curve.Length, Forward(curve.EndRotation) * curve.Length,
            curve.NextLines.ToArray(), curve.PreviousLines.ToArray())).ToArray();
        geometry = new LanePolyline?[curves.Length];
    }

    private static Vector3 Forward(Quaternion rotation) => Vector3.Transform(-Vector3.UnitZ, rotation);

    internal JunctionLaneLayout? ForApproach(int approach)
    {
        ulong entry = prefab.Nodes[approach].Uid;
        var control = placement.ControlNodes[approach];
        var movements = new List<Movement>();
        var path = new List<int>();
        var active = new HashSet<int>();
        var approaches = control.InputLines.Where(curve => curve >= 0).Distinct().ToArray();
        foreach (int curve in approaches) Walk(curve, null, null, null);
        if (movements.Count == 0) return null;

        // A path with no crossing or control on this approach is an independent fork
        // or a pass-through. That approach belongs to the native component planner.
        var anchors = movements.Select(movement => (Movement: movement, Stop: movement.Signal ?? movement.Marked ?? movement.Conflict))
            .Where(candidate => candidate.Stop.HasValue).Select(candidate => (candidate.Movement, Stop: candidate.Stop!.Value))
            .OrderBy(candidate => candidate.Stop.Kind)
            .ThenBy(candidate => DistanceTo(candidate.Movement, candidate.Stop)).ToArray();
        if (anchors.Length == 0) return null;

        var (referenceMovement, first) = anchors[0];
        // Extend the common reference to the last explicit stop on a staggered
        // approach, so each lane is ranked in its own local cross-section.
        var (referenceEndMovement, referenceEnd) = first.Kind == JunctionLaneBoundary.Conflict
            ? (referenceMovement, first)
            : anchors.Last(candidate => candidate.Stop.Kind == first.Kind);
        var reference = Reference(referenceEndMovement, referenceEnd);
        Vector3 referencePoint = curves[first.Curve].Position(first.Parameter);
        var referenceHeading = reference.Heading(reference.Project(referencePoint).Along);
        if (referenceHeading == Vector3.Zero)
            throw Failure(entry, referenceMovement.Exit, referenceMovement.Curves, "No directed approach tangent at the selection position.");

        var samples = movements.Select(movement =>
        {
            // Signal stops are lane-specific. For unsignalized traffic take the same
            // cross-section on every movement before the first area of conflict.
            var stop = movement.Signal ?? movement.Marked ?? AtSection(movement, first.Kind, referencePoint, referenceHeading);
            var point = curves[stop.Curve].Position(stop.Parameter);
            return new LaneSample(movement, stop, point, Lateral(reference, point));
        }).OrderBy(sample => sample.Lateral).ToArray();

        var lanes = new List<List<LaneSample>>();
        foreach (var sample in samples)
        {
            // Several PPD movements can leave the same lane at its stopping point.
            // A shared curve or a shared predecessor at the same physical point
            // preserves the union of their allowed exits.
            var lane = lanes.FirstOrDefault(group => group.Any(member => SameLane(member, sample)));
            if (lane is null) lanes.Add([sample]);
            else lane.Add(sample);
        }
        var result = lanes.Select(group => new JunctionLane(group[0].Stop.Curve, placement.ToWorld(group[0].Point),
            group.Average(sample => sample.Lateral), group.Select(sample => sample.Movement.Exit).ToHashSet()))
            .OrderBy(lane => lane.Lateral).ToArray();
        return new(first.Kind, result) { MapContext = $"{context}, prefab {prefab.Uid:X16}", Approach = entry };

        void Walk(int index, Stop? signal, Stop? marked, Stop? conflict)
        {
            if (!active.Add(index)) return;
            path.Add(index);
            if (conflict is null)
            {
                if (signal is null && signals.Contains(index)) signal = new(index, 0, JunctionLaneBoundary.Signal);
                // In the shipped binary PPD, Position and Radius are both distances
                // in metres. The radius can extend onto an upstream curve.
                float? firstCrossing = conflicts[index].Select(crossing => (float?)(crossing.Position - crossing.Radius)).Min();
                if (firstCrossing is { } meters)
                    conflict = ConflictStart(meters);
                if (marked is null && JunctionLanePlanning.IsStopLineRule(descriptor.NavCurves[index].TrafficRule.ToString()))
                    marked = new(index, 0, JunctionLaneBoundary.MarkedStop);
                marked ??= MarkedStop(index, Math.Clamp((firstCrossing ?? descriptor.NavCurves[index].Length)
                    / descriptor.NavCurves[index].Length, 0, 1));
            }
            foreach (ulong exit in outputs[index]) movements.Add(new(path.ToArray(), exit, signal, marked, conflict));
            foreach (int next in curves[index].Next) Walk(next, signal, marked, conflict);
            path.RemoveAt(path.Count - 1);
            active.Remove(index);
        }

        Stop ConflictStart(float meters)
        {
            int offset = path.Count - 1;
            while (meters < 0 && offset > 0) meters += descriptor.NavCurves[path[--offset]].Length;
            int index = path[offset];
            return new(index, Math.Clamp(meters / descriptor.NavCurves[index].Length, 0, 1), JunctionLaneBoundary.Conflict);
        }
    }

    private Stop? MarkedStop(int curve, float limit)
    {
        if (markedStops.Length == 0) return null;
        var line = Geometry(curve);
        float? first = null;
        foreach (Vector3 marker in markedStops)
        {
            var (at, error) = line.Project(marker);
            if (error > .4 || line.Length <= .001 || Math.Abs(line.At(at).Y - marker.Y) > .5) continue;
            int sample = Array.BinarySearch(line.Along, at);
            float parameter;
            if (sample >= 0) parameter = (float)sample / SampleCount(curve);
            else
            {
                sample = ~sample;
                double fraction = (at - line.Along[sample - 1]) / (line.Along[sample] - line.Along[sample - 1]);
                parameter = (float)((sample - 1 + fraction) / SampleCount(curve));
            }
            if (parameter <= limit && (first is null || parameter < first)) first = parameter;
        }
        return first is { } stop ? new(curve, stop, JunctionLaneBoundary.MarkedStop) : null;
    }

    private Stop AtSection(Movement movement, JunctionLaneBoundary boundary, Vector3 point, Vector3 direction)
    {
        float Distance(Vector3 position) => Vector3.Dot(position - point, direction);
        foreach (int index in movement.Curves)
        {
            var curve = curves[index];
            float start = Distance(curve.Start);
            if (start >= -.01f) return new(index, 0, boundary);
            int count = SampleCount(index);
            float limit = movement.Conflict is { } conflict && conflict.Curve == index ? conflict.Parameter : 1;
            for (int i = 1; i <= count; i++)
            {
                float beginParameter = limit * (i - 1) / count;
                float endParameter = limit * i / count;
                float end = Distance(curve.Position(endParameter));
                if (end >= -.01f)
                    return new(index, beginParameter + (endParameter - beginParameter) * Math.Clamp(-start / (end - start), 0, 1), boundary);
                start = end;
            }
            if (limit < 1) return new(index, limit, boundary);
        }
        // A channelized slip lane can turn away before reaching this cross-section.
        // Its point of closest approach to the section is still on the inbound path.
        var closest = movement.Curves.SelectMany(index => Enumerable.Range(0, SampleCount(index) + 1)
                .Select(i => new Stop(index, (float)i / SampleCount(index), boundary)))
            .MinBy(stop => Math.Abs(Distance(curves[stop.Curve].Position(stop.Parameter))));
        return closest;
    }

    private bool SameLane(LaneSample a, LaneSample b)
    {
        if (a.Stop.Curve == b.Stop.Curve) return true;
        float distance = Vector3.DistanceSquared(a.Point, b.Point);
        return distance <= .35f * .35f
            && (curves[a.Stop.Curve].Previous.Intersect(curves[b.Stop.Curve].Previous).Any()
                || curves[a.Stop.Curve].Next.Contains(b.Stop.Curve) || curves[b.Stop.Curve].Next.Contains(a.Stop.Curve)
                || a.Movement.Curves[0] == b.Movement.Curves[0]);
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

    private NavigationContractException Failure(ulong entry, ulong exit, IEnumerable<int> related, string reason)
        => new($"{context}, prefab {prefab.Uid:X16}, approach {entry:X16}, exit {exit:X16}, curves [{string.Join(',', related)}]: {reason}");
}

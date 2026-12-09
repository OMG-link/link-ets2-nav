using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Map;

internal sealed record CameraRouteEvent(int Visit, RouteEdge Passage, CameraObservation Camera, CameraCrossing Entry,
    CameraActionPoint ActionPoint, double Along);

internal sealed class CameraRouteStructure
{
    private readonly CameraRouteEvent[] events;
    private readonly int[] readyUntil;
    private readonly int[] eventStarts;
    private readonly CameraPassageProjection?[] sources;

    internal CameraRouteStructure(CameraProjectionIndex index, RouteReferenceStructure reference, CameraRouteStructure? previous = null)
    {
        int count = reference.Route.Count;
        readyUntil = new int[count + 1];
        eventStarts = new int[count + 1];
        sources = new CameraPassageProjection?[count];
        var ready = new bool[count];
        var assembled = new List<CameraRouteEvent>();
        for (int i = 0; i < count; i++)
        {
            eventStarts[i] = assembled.Count;
            var edge = reference.Route[i];
            if ((sources[i] = index.For(edge)) is not { } passage) continue;
            ready[i] = true;
            if (previous is not null && SameEvents(passage, previous.sources[i]))
                assembled.AddRange(new ArraySegment<CameraRouteEvent>(previous.events, previous.eventStarts[i],
                    previous.eventStarts[i + 1] - previous.eventStarts[i]));
            else
                foreach (var item in passage.Events)
                    assembled.Add(new(i, edge, item.Camera, item.Entry, item.ActionPoint, reference.Starts[i] + item.ActionPoint.Along));
        }
        eventStarts[count] = assembled.Count;
        readyUntil[count] = count;
        for (int i = count - 1; i >= 0; i--)
            readyUntil[i] = !ready[i] ? i : i + 1 < count && reference.Route[i].EndNodeUid != reference.Route[i + 1].StartNodeUid
                ? i + 1 : readyUntil[i + 1];
        events = assembled.ToArray();
    }

    private static bool SameEvents(CameraPassageProjection next, CameraPassageProjection? previous)
        => previous is not null && (ReferenceEquals(next, previous) || next.Events.SequenceEqual(previous.Events));

    internal CameraRouteQuery? From(RouteReferenceProjection player)
    {
        int end = readyUntil[player.Visit];
        if (end == player.Visit) return null;
        int start = eventStarts[player.Visit];
        return new(player, new ArraySegment<CameraRouteEvent>(events, start, eventStarts[end] - start), end);
    }
}

internal sealed record CameraRouteQuery(RouteReferenceProjection Player, IReadOnlyList<CameraRouteEvent> Events,
    int ConfirmedVisitEnd)
{
    internal IReadOnlyList<RouteEdge> Path => Player.Structure.Route;
    internal double Along => Player.Along;
}

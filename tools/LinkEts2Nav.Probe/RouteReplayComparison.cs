using System.Text.Json;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Probe;

internal static class RouteReplayComparison
{
    internal const double PositionToleranceMeters = 0.01;

    internal sealed record Field(string Name, JsonElement Value, bool IsDistance)
    {
        internal static Field Exact<T>(string name, T value)
            => new(name, JsonSerializer.SerializeToElement(value, RandomRouteCache.Json), false);

        internal static Field Meters(string name, double? value)
            => new(name, JsonSerializer.SerializeToElement(value), true);

        internal static Field Point(string name, double x, double y, double z)
            => new(name, JsonSerializer.SerializeToElement(new[] { x, y, z }), true);
    }

    internal sealed record Row(params Field[] Fields);
    internal sealed record Frame(IReadOnlyDictionary<string, IReadOnlyList<Row>> Observations);
    internal sealed record Difference(string Observation, int? FrameOrder, string Field,
        JsonElement? FullMap, JsonElement? PerRoute, double? ToleranceMeters = null);
    internal sealed record Divergence(int FrameNumber, double X, double Y, double Z, int RouteVisit,
        string ComponentUid, string StartNodeUid, string EndNodeUid, IReadOnlyList<Difference> Differences);

    internal static Divergence? FirstDifference(RandomRouteInput input,
        IEnumerable<Frame> fullMap, IEnumerable<Frame> perRoute)
    {
        using var full = fullMap.GetEnumerator();
        using var partial = perRoute.GetEnumerator();
        for (int index = 0; index < input.Frames.Length; index++)
        {
            List<Difference> differences = [];
            bool hasFull = full.MoveNext();
            bool hasPartial = partial.MoveNext();
            if (!hasFull && !hasPartial) return null;
            if (!hasFull || !hasPartial)
            {
                differences.Add(new("frame", null, "present",
                    JsonSerializer.SerializeToElement(hasFull), JsonSerializer.SerializeToElement(hasPartial)));
            }
            else Compare(full.Current, partial.Current, differences);

            if (differences.Count == 0) continue;
            var frame = input.Frames[index];
            var step = input.Steps[frame.Visit];
            return new(index + 1, frame.X, frame.Y, frame.Z, frame.Visit, step.Owner.ToString("X16"),
                step.From.ToString("X16"), step.To.ToString("X16"), differences);
        }
        return null;
    }

    private static void Compare(Frame fullMap, Frame perRoute, List<Difference> differences)
    {
        foreach (string group in fullMap.Observations.Keys.Union(perRoute.Observations.Keys, StringComparer.Ordinal))
        {
            var full = fullMap.Observations.GetValueOrDefault(group) ?? [];
            var partial = perRoute.Observations.GetValueOrDefault(group) ?? [];
            for (int index = 0; index < Math.Max(full.Count, partial.Count); index++)
            {
                var left = index < full.Count ? full[index] : null;
                var right = index < partial.Count ? partial[index] : null;
                if (left is null || right is null)
                {
                    differences.Add(new(group, index + 1, "entry", AsReportValue(left), AsReportValue(right)));
                    continue;
                }

                var leftFields = left.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
                var rightFields = right.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
                foreach (string name in leftFields.Keys.Union(rightFields.Keys, StringComparer.Ordinal))
                {
                    var a = leftFields.GetValueOrDefault(name);
                    var b = rightFields.GetValueOrDefault(name);
                    bool meters = a?.IsDistance == true || b?.IsDistance == true;
                    if (a is not null && b is not null && Equal(a.Value, b.Value, meters)) continue;
                    differences.Add(new(group, index + 1, name, a?.Value, b?.Value,
                        meters ? PositionToleranceMeters : null));
                }
            }
        }
    }

    private static bool Equal(JsonElement left, JsonElement right, bool meters)
    {
        if (!meters || left.ValueKind != right.ValueKind) return JsonElement.DeepEquals(left, right);
        if (left.ValueKind == JsonValueKind.Number)
            return Math.Abs(left.GetDouble() - right.GetDouble()) <= PositionToleranceMeters;
        if (left.ValueKind != JsonValueKind.Array) return JsonElement.DeepEquals(left, right);

        double squared = 0;
        for (int i = 0; i < 3; i++)
        {
            double delta = left[i].GetDouble() - right[i].GetDouble();
            squared += delta * delta;
        }
        return squared <= PositionToleranceMeters * PositionToleranceMeters;
    }

    private static JsonElement? AsReportValue(Row? row)
        => row is null ? null : JsonSerializer.SerializeToElement(
            row.Fields.ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal));
}

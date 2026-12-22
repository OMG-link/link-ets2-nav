using System.Collections.ObjectModel;
using System.Numerics;
using TruckLib;

namespace LinkEts2Nav.Map;

internal readonly struct Curve
{
    public readonly Vector3 StartPosition;
    public readonly Vector3 EndPosition;
    public readonly Vector3 StartTangent;
    public readonly Vector3 EndTangent;
    public readonly float Length;

    internal Curve(Vector3 start, Vector3 end, Vector3 startTangent, Vector3 endTangent)
        : this(start, end, startTangent, endTangent, ArcLength(start, end, startTangent, endTangent)) { }

    private Curve(Vector3 start, Vector3 end, Vector3 startTangent, Vector3 endTangent, float length)
    {
        StartPosition = start;
        EndPosition = end;
        StartTangent = startTangent;
        EndTangent = endTangent;
        Length = length;
    }

    public Vector3 PositionAt(float t) => HermiteSpline.Interpolate(StartPosition, EndPosition, StartTangent, EndTangent, t);
    public Vector3 TangentAt(float t) => HermiteSpline.Derivative(StartPosition, EndPosition, StartTangent, EndTangent, t);
    public Curve Reversed() => new(EndPosition, StartPosition, -EndTangent, -StartTangent, Length);

    private static float ArcLength(Vector3 start, Vector3 end, Vector3 startTangent, Vector3 endTangent)
    {
        return (float)new ArcLengthIntegral(
            new(start.X, end.X, startTangent.X, endTangent.X),
            new(start.Y, end.Y, startTangent.Y, endTangent.Y),
            new(start.Z, end.Z, startTangent.Z, endTangent.Z)).Calculate();
    }

    private readonly struct SpeedComponent(double start, double end, double startTangent, double endTangent)
    {
        private readonly double quadratic = 6 * (start - end) + 3 * (startTangent + endTangent);
        private readonly double linear = 6 * (end - start) - 4 * startTangent - 2 * endTangent;
        internal double At(double t) => (quadratic * t + linear) * t + startTangent;
    }

    private readonly struct ArcLengthIntegral(SpeedComponent x, SpeedComponent y, SpeedComponent z)
    {
        internal double Calculate() => Refine(0, 1, Integrate(0, 1), 0.00001, 0);

        private double Refine(double start, double end, double whole, double tolerance, int depth)
        {
            var middle = (start + end) * 0.5;
            var left = Integrate(start, middle);
            var right = Integrate(middle, end);
            var split = left + right;
            if (depth == 16 || Math.Abs(split - whole) <= tolerance) return split;
            return Refine(start, middle, left, tolerance * 0.5, depth + 1)
                + Refine(middle, end, right, tolerance * 0.5, depth + 1);
        }

        private double Integrate(double start, double end)
        {
            var half = (end - start) * 0.5;
            var middle = start + half;
            return half * (Pair(middle, half * 0.1834346424956498) * 0.3626837833783620
                + Pair(middle, half * 0.5255324099163290) * 0.3137066458778873
                + Pair(middle, half * 0.7966664774136267) * 0.2223810344533745
                + Pair(middle, half * 0.9602898564975363) * 0.1012285362903763);
        }

        private double Pair(double middle, double offset) => Speed(middle - offset) + Speed(middle + offset);

        private double Speed(double t)
        {
            var dx = x.At(t);
            var dy = y.At(t);
            var dz = z.At(t);
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
}

internal sealed record Node(ulong Uid, Vector3 Position, Quaternion Rotation, ulong BackwardItemUid, ulong ForwardItemUid);

internal sealed record Road(ulong Uid, Node StartNode, Node EndNode, Curve Geometry)
{
    public float Length() => Geometry.Length;
}

internal readonly record struct Transform(Vector3 Translation, Quaternion Rotation);

internal sealed class Prefab(ulong uid, Transform placement, PrefabDescription description, Dictionary<ulong, Interface> interfaces)
{
    public ulong Uid { get; } = uid;
    public Transform Placement { get; } = placement;
    public PrefabDescription Description { get; } = description;
    public IReadOnlyDictionary<ulong, Interface> Interfaces { get; } = new ReadOnlyDictionary<ulong, Interface>(interfaces);

    public Vector3 ToWorldPosition(Vector3 localPosition) =>
        Vector3.Transform(localPosition, Placement.Rotation) + Placement.Translation;
}

internal sealed class Interface(Node node, ControlNode controlNode)
{
    public Node Node { get; } = node;
    public ControlNode ControlNode { get; } = controlNode;
    public ulong NodeUid => Node.Uid;
    public IReadOnlyList<int> Inputs => ControlNode.Inputs;
    public IReadOnlyList<int> Outputs => ControlNode.Outputs;
}

internal sealed class PrefabDescription(string path, List<ControlNode> controlNodes, List<NavCurve> navCurves)
{
    private readonly string Path = path;
    public IReadOnlyList<ControlNode> ControlNodes { get; } = controlNodes.AsReadOnly();
    public IReadOnlyList<NavCurve> NavCurves { get; } = navCurves.AsReadOnly();

    internal InvalidDataException InvalidInstance(ulong uid, string reason) =>
        new($"预制件 {uid:X16} 使用的 PPD {Path} 与实例不一致。{reason}");
}

internal sealed class ControlNode(Vector3 position, Vector3 direction, int[] inputs, int[] outputs)
{
    public Vector3 Position { get; } = position;
    public Vector3 Direction { get; } = direction;
    public IReadOnlyList<int> Inputs { get; } = Array.AsReadOnly(inputs);
    public IReadOnlyList<int> Outputs { get; } = Array.AsReadOnly(outputs);
}

internal sealed class NavCurve(Curve geometry, int[] previousLines, int[] nextLines)
{
    public Curve Geometry { get; } = geometry;
    public IReadOnlyList<int> PreviousLines { get; } = Array.AsReadOnly(previousLines);
    public IReadOnlyList<int> NextLines { get; } = Array.AsReadOnly(nextLines);
}

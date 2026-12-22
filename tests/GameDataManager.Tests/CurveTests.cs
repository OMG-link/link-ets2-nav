using System.Numerics;
using LinkEts2Nav.Map;

namespace GameDataManager.Tests;

public sealed class CurveTests
{
    [Fact]
    public void LengthAgreesWithIndependentIntegralsIncludingAnInteriorReversal()
    {
        var curves = new[]
        {
            new Curve(Vector3.Zero, Vector3.UnitX * 7, Vector3.UnitX, Vector3.UnitX),
            new Curve(new(2, 3, -1), new(4, 10, 12), new(12, 2, 5), new(-8, 7, 3)),
            new Curve(Vector3.One, Vector3.One, new(15, 0, 0), new(-15, 0, 0))
        };
        foreach (var curve in curves)
        {
            const int intervals = 32768;
            var p0 = curve.StartPosition;
            var p1 = p0 + curve.StartTangent / 3;
            var p3 = curve.EndPosition;
            var p2 = p3 - curve.EndTangent / 3;
            var reference = Speed(0) + Speed(1);
            var (lower, upper) = BezierBounds(p0, p1, p2, p3, 9);
            for (var i = 1; i < intervals; i++)
                reference += (i % 2 == 0 ? 2 : 4) * Speed((double)i / intervals);
            Assert.InRange(Math.Abs(curve.Length - reference / (3 * intervals)), 0, 0.00002);
            Assert.InRange(curve.Length, lower - 0.00002, upper + 0.00002);
            Assert.Equal(curve.Length, curve.Reversed().Length);
            Assert.Equal(curve, curve.Reversed().Reversed());

            for (var i = 0; i <= 10; i++)
            {
                var t = i / 10f;
                Assert.InRange(Vector3.Distance(curve.PositionAt(1 - t), curve.Reversed().PositionAt(t)), 0, 0.00001f);
                Assert.InRange(Vector3.Distance(-curve.TangentAt(1 - t), curve.Reversed().TangentAt(t)), 0, 0.00002f);
            }

            double Speed(double t) => SpeedOfBezier(p0, p1, p2, p3, t);
        }
    }

    private static double SpeedOfBezier(Vector3 a, Vector3 b, Vector3 c, Vector3 d, double t)
    {
        var u = 1 - t;
        var tangent = (float)(3 * u * u) * (b - a) + (float)(6 * t * u) * (c - b) + (float)(3 * t * t) * (d - c);
        return tangent.Length();
    }

    private static (double Lower, double Upper) BezierBounds(Vector3 a, Vector3 b, Vector3 c, Vector3 d, int depth)
    {
        if (depth == 0)
            return (Vector3.Distance(a, d), Vector3.Distance(a, b) + Vector3.Distance(b, c) + Vector3.Distance(c, d));
        var ab = (a + b) / 2;
        var bc = (b + c) / 2;
        var cd = (c + d) / 2;
        var abc = (ab + bc) / 2;
        var bcd = (bc + cd) / 2;
        var middle = (abc + bcd) / 2;
        var left = BezierBounds(a, ab, abc, middle, depth - 1);
        var right = BezierBounds(middle, bcd, cd, d, depth - 1);
        return (left.Lower + right.Lower, left.Upper + right.Upper);
    }
}

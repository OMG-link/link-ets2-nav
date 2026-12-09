using System.Numerics;
using LinkEts2Nav.Core;
namespace LinkEts2Nav.Map;

internal static class SpeedLimitGeometry
{
    internal static (double Along,float Error,float Vertical,Vector3 Heading,Vector3 Position)? Nearest(Vector3 point,RouteEdge road)
    {
        double along=0; (double Along,float Error,float Vertical,Vector3 Heading,Vector3 Position)? best=null;
        var points = SampledGeometry.Expand(road.Points);
        int seam = 0;
        for(int i=1;i<points.Count;i++)
        {
            if(RouteGeometry.AtSeam(road.SegmentStarts, i, ref seam))continue;
            var a=points[i-1];var b=points[i];
            var delta=b-a;double length=RouteGeometry.SegmentLength(a,b);
            if(length==0)continue;
            double t = RouteGeometry.ProjectFraction(point, a, b);
            var p = Vector3.Lerp(a, b, (float)t);
            float error=Vector2.Distance(new(point.X,point.Z),new(p.X,p.Z));
            if(best is null||error<best.Value.Error)best=(along+length*t,error,Math.Abs(point.Y-p.Y),Vector3.Normalize(new(delta.X,0,delta.Z)),p);
            along+=length;
        }
        return best;
    }
}

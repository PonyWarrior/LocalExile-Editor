namespace LocalExile.Editor.App.Controls;

/// <summary>
/// Computed circular orbit arc connecting two passive tree nodes that share the same
/// <c>GroupIndex</c> and <c>Orbit</c> (with <c>Orbit &gt; 0</c>).
/// </summary>
public readonly record struct PsgOrbitArc(
    double CenterX,
    double CenterY,
    double Radius,
    double StartAngleRad,
    double SweepAngleRad)
{
    public bool IsClockwise => SweepAngleRad >= 0.0;
    public bool IsLargeArc => Math.Abs(SweepAngleRad) > Math.PI;
}

/// <summary>
/// Pure-math helper for PoE Passive Tree circular orbit connectors and shortest-angle arc traversal.
/// </summary>
public static class PsgArcGeometry
{
    /// <summary>
    /// Wraps an angular delta in radians to the shortest signed interval <c>(-π, π]</c>,
    /// handling 0 / 2π wrap-around seamlessly.
    /// </summary>
    public static double NormalizeShortestAngle(double deltaRad)
    {
        if (!double.IsFinite(deltaRad))
        {
            return 0.0;
        }

        double d = deltaRad % (2.0 * Math.PI);
        if (d > Math.PI)
        {
            d -= 2.0 * Math.PI;
        }
        else if (d <= -Math.PI)
        {
            d += 2.0 * Math.PI;
        }

        return d;
    }

    /// <summary>
    /// Determines whether two connected PSG nodes should be drawn as a curved circular arc
    /// along their shared group orbit, and computes the shortest-angle arc geometry.
    /// </summary>
    public static bool TryComputeOrbitArc(
        int srcGroupIndex,
        int srcOrbit,
        double srcX,
        double srcY,
        int dstGroupIndex,
        int dstOrbit,
        double dstX,
        double dstY,
        double groupCenterX,
        double groupCenterY,
        out PsgOrbitArc arc)
    {
        arc = default;
        if (srcGroupIndex < 0 || srcGroupIndex != dstGroupIndex || srcOrbit <= 0 || srcOrbit != dstOrbit)
        {
            return false;
        }

        double r1 = double.Hypot(srcX - groupCenterX, srcY - groupCenterY);
        double r2 = double.Hypot(dstX - groupCenterX, dstY - groupCenterY);
        if (r1 < 1.0 || r2 < 1.0)
        {
            return false;
        }

        // Guard against malformed or manually offset nodes that no longer lie on the same orbit circle.
        if (Math.Abs(r1 - r2) > Math.Max(12.0, r1 * 0.15))
        {
            return false;
        }

        double a1 = Math.Atan2(srcY - groupCenterY, srcX - groupCenterX);
        double a2 = Math.Atan2(dstY - groupCenterY, dstX - groupCenterX);
        double sweep = NormalizeShortestAngle(a2 - a1);
        if (Math.Abs(sweep) < 1e-4)
        {
            return false;
        }

        arc = new PsgOrbitArc(groupCenterX, groupCenterY, (r1 + r2) * 0.5, a1, sweep);
        return true;
    }

    /// <summary>Evaluates a point along <paramref name="arc"/> at parameter <paramref name="t"/> in <c>[0, 1]</c>.</summary>
    public static (double X, double Y) EvaluatePoint(in PsgOrbitArc arc, double t)
    {
        double angle = arc.StartAngleRad + (arc.SweepAngleRad * t);
        return (
            arc.CenterX + (arc.Radius * Math.Cos(angle)),
            arc.CenterY + (arc.Radius * Math.Sin(angle)));
    }
}

// Elliptical footprint math for pressure cells.

using System;
using DynamicWind.PressureSystem;

namespace DynamicWind.Utils;

/// <summary>
/// Shared math for the elliptical footprint of a <see cref="PressureCell"/>. A cell is not circular. It is shorter
/// along its direction of travel than across it. <see cref="PressureCell.RadiusMinor"/> is the along-stream radius
/// and <see cref="PressureCell.Radius"/> is the cross-stream radius. <see cref="PressureCell.Orientation"/> rotates
/// the ellipse.
///
/// <c>WindField</c> uses this math for falloff and gradient samples. <c>WindFieldSimulation</c> uses it for despawn
/// radius checks.
/// </summary>
internal static class EllipseGeometry
{
    /// <summary>The two unit axes of an ellipse and an offset on those axes. The along axis is the minor
    /// (along-stream) axis. The cross axis is the major (cross-stream) axis.</summary>
    private readonly record struct Projection(double Along, double Cross, double AlongX, double AlongZ,
        double CrossX, double CrossZ);

    private static Projection Project(double orientation, double dx, double dz)
    {
        double crossX = Math.Cos(orientation), crossZ = Math.Sin(orientation);
        double alongX = -crossZ, alongZ = crossX;
        return new Projection(dx * alongX + dz * alongZ, dx * crossX + dz * crossZ, alongX, alongZ, crossX, crossZ);
    }

    /// <summary>A minor radius of zero means a circle.</summary>
    private static double MinorOrMajor(double radiusMinor, double radius) => radiusMinor > 1e-3 ? radiusMinor : radius;

    /// <summary>
    /// Returns the normalized squared distance of the elliptical gaussian from the center of a cell to a
    /// (dx, dz) offset. The offset is relative to the advected position of the cell. The value 1.0 is on the
    /// 1/e falloff contour. If <c>RadiusMinor == Radius</c>, the result equals the circular
    /// <c>dist^2/Radius^2</c>.
    /// </summary>
    public static double Norm2(PressureCell cell, double dx, double dz)
    {
        Projection axes = Project(cell.Orientation, dx, dz);
        double au = axes.Along / MinorOrMajor(cell.RadiusMinor, cell.Radius);
        double cu = axes.Cross / cell.Radius;
        return au * au + cu * cu;
    }

    /// <summary>
    /// Returns the outward radial unit direction at a (dx, dz) offset from the center of a cell, for the
    /// elliptical footprint. The value is the normalized gradient of <see cref="Norm2"/>. If
    /// <c>RadiusMinor == Radius</c>, the result equals the circular radial direction <c>(dx,dz)/dist</c>.
    /// The swirl direction therefore follows the edge of the ellipse when a cell becomes elongated.
    /// </summary>
    public static void Radial(PressureCell cell, double dx, double dz, out double nx, out double nz)
    {
        (double along, double cross, double alongX, double alongZ, double crossX, double crossZ) =
            Project(cell.Orientation, dx, dz);
        double rMinor = MinorOrMajor(cell.RadiusMinor, cell.Radius);
        double rMajor = cell.Radius;
        double gx = along / (rMinor * rMinor) * alongX + cross / (rMajor * rMajor) * crossX;
        double gz = along / (rMinor * rMinor) * alongZ + cross / (rMajor * rMajor) * crossZ;
        double glen = Math.Sqrt(gx * gx + gz * gz);
        if (glen < 1e-9) { nx = crossX; nz = crossZ; }
        else { nx = gx / glen; nz = gz / glen; }
    }

    /// <summary>
    /// Returns the radius of the elliptical footprint of the cell in the direction of
    /// (<paramref name="dx"/>, <paramref name="dz"/>). The vector points outward from the center and does not
    /// need to be normalized. The ellipse geometry is the same as in <see cref="Norm2"/>. This method
    /// evaluates it along one direction and not at a point.
    /// </summary>
    public static double RadiusToward(PressureCell cell, double dx, double dz)
        => RadiusToward(cell.Radius, cell.RadiusMinor, cell.Orientation, dx, dz);

    /// <summary>Same as <see cref="RadiusToward(PressureCell,double,double)"/>, but takes the raw ellipse
    /// parameters. Some callers hold only a snapshot of the footprint (<c>FrontMarker</c>) and not a live
    /// <see cref="PressureCell"/>. The off-screen marker clamp of <c>FrontMapLayer</c> is an example.</summary>
    public static double RadiusToward(double radius, double radiusMinor, double orientation, double dx, double dz)
    {
        double dist = Math.Sqrt(dx * dx + dz * dz);
        if (dist < 1e-6) return radius;
        Projection axes = Project(orientation, dx / dist, dz / dist);
        double along = axes.Along, cross = axes.Cross;
        double rMinor = MinorOrMajor(radiusMinor, radius);
        double rMajor = radius;
        double f = (along * along) / (rMinor * rMinor) + (cross * cross) / (rMajor * rMajor);
        return f > 1e-9 ? 1.0 / Math.Sqrt(f) : rMajor;
    }
}

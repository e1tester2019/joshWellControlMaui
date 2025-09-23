using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;
using JoshWellControl.Services;

namespace JoshWellControl.Helpers;

public static class SnapShotOps
{
private static LayerRow MapLayer(
    NumericalTripModelService.Side side,
    NumericalTripModelService.Layer L,
    Func<double,double> tvdOfMd,
    double bitMD)
{
    var topMD    = Math.Max(L.TopMD, bitMD);   // below-bit only; remove Max(...) if you want full column
    var bottomMD = L.BottomMD;
    if (bottomMD <= topMD + 1e-9) return null;

    var topTvd    = tvdOfMd(topMD);
    var bottomTvd = tvdOfMd(bottomMD);
    var dTvd      = Math.Max(0.0, bottomTvd - topTvd);

    // per-layer Δp (hydrostatic) = ρ * g * dTvd  (ρ kg/m3, g=9.80665, kPa via /1000)
    const double G = 9.80665;
    var dP_kPa = L.Rho * G * dTvd / 1000.0;

    return new LayerRow
    {
        Side = side.ToString(),
        TopMD = topMD,
        BottomMD = bottomMD,
        TopTVD = topTvd,
        BottomTVD = bottomTvd,
        Rho_kgpm3 = L.Rho,
        DeltaHydroStaticPressure_kPa = dP_kPa,
        // Optional: if you want a geometric volume between MDs:
        // Volume_m3 = _geom.VolumeInAnnulus_m3(topMD, bottomMD) or VolumeInString_m3(...)
    };
}

private static IReadOnlyList<LayerRow> SnapshotStackBelowBit(
    NumericalTripModelService.Stack stack,
    double bitMD,
    Func<double,double> tvdOfMd,
    IGeometryService geom)
{
    // Create a copy of the current list so UI won’t enumerate a live mutable list
    var src = stack.DebugLayers?.ToArray() ?? Array.Empty<NumericalTripModelService.Layer>();
    var rows = new List<LayerRow>(src.Length);
    foreach (var L in src)
    {
        if (L.BottomMD <= bitMD + 1e-9) continue; // only below-bit
        var row = MapLayer(stack.Side, L, tvdOfMd, bitMD);
        if (row != null)
        {
            // If you want volume in the grid, uncomment and compute with the right geometry:
            // row.Volume_m3 = (stack.Side == Side.Annulus)
            //     ? geom.VolumeInAnnulus_m3(row.TopMD, row.BottomMD)
            //     : geom.VolumeInString_m3(row.TopMD, row.BottomMD);
            rows.Add(row);
        }
    }
    return rows;
}

private static IReadOnlyList<LayerRow> SnapshotPocketBelowBit(
    IEnumerable<NumericalTripModelService.Layer> pocketLayers,
    double bitMD,
    Func<double,double> tvdOfMd)
{
    var src = pocketLayers?.ToArray() ?? Array.Empty<NumericalTripModelService.Layer>();
    var rows = new List<LayerRow>(src.Length);
    foreach (var L in src)
    {
        if (L.BottomMD <= bitMD + 1e-9) continue;
        var row = MapLayer(NumericalTripModelService.Side.Annulus /* or "Pocket" string if you prefer */, L, tvdOfMd, bitMD);
        if (row != null) rows.Add(row);
    }
    return rows;
}
}
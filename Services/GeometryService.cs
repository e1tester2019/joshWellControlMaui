using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;

namespace JoshWellControl.Services;
public interface IGeometryService
{
	// Primitive geometry at MD
	double PipeOD_m(double md);
	double PipeID_m(double md);
	double HoleOD_m(double md);

	// Areas at MD
	double StringArea_m2(double md);        // pipe ID area (flow inside string)
	double SteelArea_m2(double md);         // cross-sectional steel area (OD^2 - ID^2)/4*pi
	double AnnulusArea_m2(double md);       // hole area - pipe OD area

	// Hydraulics helpers
	double HydraulicDiameter_m(double md);  // Dh = D_hole - D_pipeOD

	// Capacity & conversion helpers
	double StringCapacity_m3_per_m(double md);   // = StringArea
	double AnnulusCapacity_m3_per_m(double md);  // = AnnulusArea
	double VolumeInString_m3(double mdFrom, double mdTo);
	double VolumeInAnnulus_m3(double mdFrom, double mdTo);
	double LengthForStringVolume_m(double mdStart, double volume_m3);   // piecewise across segments
	double LengthForAnnulusVolume_m(double mdStart, double volume_m3);

	// Debug / query
	DrillStringSection? DrillStringAt(double md);
	AnnulusSection? AnnulusAt(double md);
    
    /// <summary>
    /// Returns volume (m³) of steel OD displaced when pulling the string
    /// between MD1 and MD2. Integrates π·OD²/4 over the interval.
    /// </summary>
    double VolumeOfStringOD_m3(double fromMD, double toMD);
}

public sealed class GeometryService : IGeometryService
{
    private readonly List<DrillStringSection> _ds;   // sorted, non-overlapping
    private readonly List<AnnulusSection> _an;       // sorted, non-overlapping

    // For fast binary search
    private readonly double[] _dsStarts, _dsEnds;
    private readonly double[] _anStarts, _anEnds;

    public GeometryService(IEnumerable<DrillStringSection> drillString, IEnumerable<AnnulusSection> annulus)
    {
        if (drillString is null) throw new ArgumentNullException(nameof(drillString));
        if (annulus     is null) throw new ArgumentNullException(nameof(annulus));

        _ds = NormalizeDrillString(drillString);
        _an = NormalizeAnnulus(annulus);

        _dsStarts = _ds.Select(s => s.FromMD_m).ToArray();
        _dsEnds   = _ds.Select(s => s.ToMD_m).ToArray();
        _anStarts = _an.Select(s => s.FromMD_m).ToArray();
        _anEnds   = _an.Select(s => s.ToMD_m).ToArray();

        ValidateCoverage();
    }

    // ---- IGeometryService ----

    public double PipeOD_m(double md) => ToMeters(GetDS(md)?.Tubular.OuterDiameter_mm);
    public double PipeID_m(double md) => ToMeters(GetDS(md)?.Tubular.InnerDiameter_mm);
    public double HoleOD_m(double md) => ToMeters(GetAN(md)?.HoleOrCasingOD_mm);

    public double  StringArea_m2(double md)
    {
        double id = PipeID_m(md);
        return AreaCircle(id);
    }

    public double SteelArea_m2(double md)
    {
        double od = PipeOD_m(md);
        double id = PipeID_m(md);
        return AreaCircle(od) - AreaCircle(id);
    }

    public double AnnulusArea_m2(double md)
    {
        double hole = HoleOD_m(md);
        double od   = PipeOD_m(md);
        return Math.Max(AreaCircle(hole) - AreaCircle(od), 0.0);
    }

    public double HydraulicDiameter_m(double md)
    {
        // Standard oilfield annulus Dh approximation
        return Math.Max(HoleOD_m(md) - PipeOD_m(md), 0.0);
    }

    public double StringCapacity_m3_per_m(double md) => StringArea_m2(md);
    public double AnnulusCapacity_m3_per_m(double md) => AnnulusArea_m2(md);

    public double VolumeInString_m3(double mdFrom, double mdTo)
        => Integrate(mdFrom, mdTo, StringArea_m2);

    public double VolumeInAnnulus_m3(double mdFrom, double mdTo)
        => Integrate(mdFrom, mdTo, AnnulusArea_m2);

    public double LengthForStringVolume_m(double mdStart, double volume_m3)
    {
      return LengthForVolume(mdStart, volume_m3, StringArea_m2);
    }
    
    public double LengthForAnnulusVolume_m(double mdStart, double volume_m3)
        => LengthForVolume(mdStart, volume_m3, AnnulusArea_m2);

    public DrillStringSection? DrillStringAt(double md) => GetDS(md);
    public AnnulusSection?     AnnulusAt(double md)     => GetAN(md);

    // ---- Internals ----

    private static double AreaCircle(double diameter_m)
    {
        if (diameter_m <= 0) return 0.0;
        double radius = diameter_m * 0.5;
        return Math.PI * radius * radius;
    }

    private DrillStringSection? GetDS(double md)
    {
        int idx = Locate(_dsStarts, _dsEnds, md);
        return idx >= 0 ? _ds[idx] : null;
    }

    private AnnulusSection? GetAN(double md)
    {
        int idx = Locate(_anStarts, _anEnds, md);
        return idx >= 0 ? _an[idx] : null;
    }

    /// <summary>
    /// Locate segment index covering md in [starts[i], ends[i]); returns -1 if none.
    /// </summary>
    private static int Locate(double[] starts, double[] ends, double md)
    {
        // binary search lower-bound on starts
        int lo = 0, hi = starts.Length - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (md < starts[mid]) hi = mid - 1;
            else { ans = mid; lo = mid + 1; }
        }
        if (ans >= 0 && md <= ends[ans]) return ans;
        return -1;
    }

    private static List<DrillStringSection> NormalizeDrillString(IEnumerable<DrillStringSection> input)
    {
        var list = input
            .OrderBy(s => s.FromMD_m)
            .Select(CloneDS)
            .ToList();

        // basic validations & fixups
        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            if (s.ToMD_m <= s.FromMD_m)
                throw new ArgumentException($"DrillString section {i} has non-positive length.");
            if (i > 0 && s.FromMD_m < list[i - 1].ToMD_m)
                throw new ArgumentException($"DrillString sections {i-1} and {i} overlap.");
            if (s.Tubular == null)
                throw new ArgumentException($"DrillString section {i} has null Tubular.");
            if (s.Tubular.InnerDiameter_mm <= 0 || s.Tubular.OuterDiameter_mm <= 0)
                throw new ArgumentException($"DrillString section {i} has invalid diameters.");
            if (s.Tubular.InnerDiameter_mm >= s.Tubular.OuterDiameter_mm)
                throw new ArgumentException($"DrillString section {i} ID >= OD.");
        }
        return list;
    }

    private static List<AnnulusSection> NormalizeAnnulus(IEnumerable<AnnulusSection> input)
    {
        var list = input
            .OrderBy(s => s.FromMD_m)
            .Select(CloneAN)
            .ToList();

        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            if (s.ToMD_m <= s.FromMD_m)
                throw new ArgumentException($"Annulus section {i} has non-positive length.");
            if (i > 0 && s.FromMD_m < list[i - 1].ToMD_m)
                throw new ArgumentException($"Annulus sections {i-1} and {i} overlap.");
            if (s.HoleOrCasingOD_mm <= 0)
                throw new ArgumentException($"Annulus section {i} has invalid Hole/Casing OD.");
        }
        return list;
    }

    private void ValidateCoverage()
    {
        // Optional: ensure every DS segment is covered by some Annulus (warning if gaps)
        // and vice-versa. In practice you may allow uncovered intervals (service returns 0 areas).
    }

    private static DrillStringSection CloneDS(DrillStringSection s)
    {
        return new DrillStringSection
        {
            FromMD_m = s.FromMD_m,
            ToMD_m   = s.ToMD_m,
            Tubular  = new Tubular
            {
                Name = s.Tubular.Name,
                OuterDiameter_mm = s.Tubular.OuterDiameter_mm,
                InnerDiameter_mm = s.Tubular.InnerDiameter_mm,
                Length_m = s.Tubular.Length_m
            }
        };
    }

    private static AnnulusSection CloneAN(AnnulusSection s)
    {
        return new AnnulusSection
        {
            Name = s.Name,
            FromMD_m = s.FromMD_m,
            ToMD_m   = s.ToMD_m,
            HoleOrCasingOD_mm = s.HoleOrCasingOD_mm
        };
    }

    private double Integrate(double mdFrom, double mdTo, Func<double, double> areaAt)
    {
        if (mdTo == mdFrom) return 0.0;

        double sign = Math.Sign(mdTo - mdFrom);
        double a = mdFrom, b = mdTo;
        if (sign < 0) (a, b) = (b, a);

        var cuts = new SortedSet<double> { a, b };

        // Add DS breakpoints
        for (int i = 0; i < _ds.Count; i++)
        {
            var s = _ds[i];
            if (s.FromMD_m > a && s.FromMD_m < b) cuts.Add(s.FromMD_m);
            if (s.ToMD_m   > a && s.ToMD_m   < b) cuts.Add(s.ToMD_m);
        }
        // Add AN breakpoints
        for (int i = 0; i < _an.Count; i++)
        {
            var s = _an[i];
            if (s.FromMD_m > a && s.FromMD_m < b) cuts.Add(s.FromMD_m);
            if (s.ToMD_m   > a && s.ToMD_m   < b) cuts.Add(s.ToMD_m);
        }

        double vol = 0.0;
        var arr = cuts.ToArray();
        for (int i = 0; i < arr.Length - 1; i++)
        {
            double m1 = arr[i];
            double m2 = arr[i + 1];
            double mdMid = 0.5 * (m1 + m2);
            double area = areaAt(mdMid);
            vol += area * (m2 - m1);
        }

        return sign > 0 ? vol : -vol;
    }

    private double LengthForVolume(double mdStart, double volume_m3, Func<double, double> areaAt)
    {
        if (Math.Abs(volume_m3) < 1e-12) return 0.0;

        double dir = Math.Sign(volume_m3); // + forward, - backward
        double rem = Math.Abs(volume_m3);
        double md  = mdStart;

        int guard = 0;
        while (rem > 1e-12 && guard++ < 100000)
        {
            double next = NextBreakpoint(md, dir);
            if (double.IsInfinity(next)) next = md + dir * 1e6;

            double mdMid = md + 0.5 * (next - md);
            double area  = Math.Max(areaAt(mdMid), 1e-12);

            double span = Math.Abs(next - md);
            double volSpan = area * span;

            if (volSpan >= rem)
            {
                double len = rem / area;
                return len * dir; // signed length from mdStart
            }
            else
            {
                rem -= volSpan;
                md = next;
            }
        }

        return (md - mdStart);
    }

    private double NextBreakpoint(double md, double dir)
    {
        // Return the next DS or AN boundary from md in direction dir
        double next = dir > 0 ? double.PositiveInfinity : double.NegativeInfinity;

        foreach (var s in _ds)
        {
            if (dir > 0 && s.FromMD_m > md && s.FromMD_m < next) next = s.FromMD_m;
            if (dir > 0 && s.ToMD_m   > md && s.ToMD_m   < next) next = s.ToMD_m;
            if (dir < 0 && s.FromMD_m < md && s.FromMD_m > next) next = s.FromMD_m;
            if (dir < 0 && s.ToMD_m   < md && s.ToMD_m   > next) next = s.ToMD_m;
        }
        foreach (var s in _an)
        {
            if (dir > 0 && s.FromMD_m > md && s.FromMD_m < next) next = s.FromMD_m;
            if (dir > 0 && s.ToMD_m   > md && s.ToMD_m   < next) next = s.ToMD_m;
            if (dir < 0 && s.FromMD_m < md && s.FromMD_m > next) next = s.FromMD_m;
            if (dir < 0 && s.ToMD_m   < md && s.ToMD_m   > next) next = s.ToMD_m;
        }

        return next;
    }
    
    public double VolumeOfStringOD_m3(double fromMD, double toMD)
    {
        if (toMD <= fromMD) return 0.0;

        double total = 0.0;
        foreach (var section in _ds) // or however you access sections
        {
            double a = Math.Max(fromMD, section.FromMD_m);
            double b = Math.Min(toMD, section.ToMD_m);
            if (b <= a) continue;

            double length = b - a;
            double od_m = section.Tubular.OuterDiameter_mm / 1000.0;
            double area = Math.PI * od_m * od_m / 4.0;
            total += area * length;
        }
        return total;
    }

    private static double ToMeters(double? diameterMm)
    {
        return diameterMm.HasValue ? diameterMm.Value / 1000.0 : 0.0;
    }
}

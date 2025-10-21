using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;

namespace JoshWellControl.Services;

public interface ITrajectoryService
{
    IReadOnlyList<SurveyResult> Compute(IList<SurveyStation> surveys, double? vsReferenceAzimuth_deg = null);
    void ComputeTVD(IList<SurveyStation> surveys, double? vsReferenceAzimuth_deg = null);
    Func<double, double> BuildTvdOfMd(IReadOnlyList<SurveyResult> results);
    void ValidateSurveys(IList<SurveyStation> surveys);
    void SetSurveys(IReadOnlyList<SurveyStation> surveys);
    double TvdFromMd(double md);
    Func<double, double> TvdOfMd { get; }
}

public sealed class TrajectoryService : ITrajectoryService
{
    private const double Deg2Rad = Math.PI / 180.0;
    private const double Rad2Deg = 180.0 / Math.PI;

    public void ValidateSurveys(IList<SurveyStation> surveys)
    {
        if (surveys == null || surveys.Count < 1)
            throw new ArgumentException("At least one survey station (tie-on) is required.");

        for (int i = 0; i < surveys.Count; i++)
        {
            if (i > 0 && surveys[i].Md_m <= surveys[i - 1].Md_m)
                throw new ArgumentException($"Survey MD must be strictly increasing. Index {i} (MD={surveys[i].Md_m}).");

            if (double.IsNaN(surveys[i].Inc_deg) || double.IsNaN(surveys[i].Azi_deg))
                throw new ArgumentException($"Inc/Azi cannot be NaN (index {i}).");

            if (surveys[i].Inc_deg < 0 || surveys[i].Inc_deg > 180)
                throw new ArgumentException($"Inclination must be within [0,180] deg (index {i}, Inc={surveys[i].Inc_deg}).");
        }
    }

    public IReadOnlyList<SurveyResult> Compute(IList<SurveyStation> surveys, double? vsReferenceAzimuth_deg = null)
    {
        ValidateSurveys(surveys);

        double refAzi_deg = vsReferenceAzimuth_deg ?? FirstNonZeroAzimuthOrDefault(surveys);
        double refAzi_rad = NormalizeAzimuthDeg(refAzi_deg) * Deg2Rad;

        var results = new List<SurveyResult>(surveys.Count);

        var s0 = surveys[0];
        double mdPrev = s0.Md_m;
        double incPrev_rad = ClampIncDeg(s0.Inc_deg) * Deg2Rad;
        double aziPrev_rad = NormalizeAzimuthDeg(s0.Azi_deg) * Deg2Rad;

        double n = 0.0, e = 0.0, tvd = s0.Tvd_m;

        results.Add(new SurveyResult
        {
            MD_m = mdPrev,
            Inc_deg = s0.Inc_deg,
            Azi_deg = NormalizeAzimuthDeg(s0.Azi_deg),
            TVD_m = tvd,
            North_m = n,
            East_m = e,
            VS_m = ProjectToVS(n, e, refAzi_rad),
            DLS_deg_per_30m = 0.0,
            BuildRate_deg_per_30m = 0.0,
            TurnRate_deg_per_30m = 0.0
        });

        for (int i = 1; i < surveys.Count; i++)
        {
            var s1 = surveys[i];
            double md = s1.Md_m;
            double dMD = md - mdPrev;

            double inc_rad = ClampIncDeg(s1.Inc_deg) * Deg2Rad;
            double azi_rad = NormalizeAzimuthDeg(s1.Azi_deg) * Deg2Rad;

            // Minimum curvature
            double cosTheta = Math.Cos(incPrev_rad) * Math.Cos(inc_rad)
                            + Math.Sin(incPrev_rad) * Math.Sin(inc_rad) * Math.Cos(SmallestUnsignedDeltaRad(aziPrev_rad, azi_rad));
            cosTheta = Math.Clamp(cosTheta, -1.0, 1.0);
            double theta = Math.Acos(cosTheta);

            double F = theta < 1e-8 ? 1.0 - (theta * theta) / 12.0
                                    : 2.0 / theta * Math.Tan(theta / 2.0);

            double dN = 0.5 * dMD * F * (Math.Sin(incPrev_rad) * Math.Cos(aziPrev_rad) + Math.Sin(inc_rad) * Math.Cos(azi_rad));
            double dE = 0.5 * dMD * F * (Math.Sin(incPrev_rad) * Math.Sin(aziPrev_rad) + Math.Sin(inc_rad) * Math.Sin(azi_rad));
            double dTVD = 0.5 * dMD * F * (Math.Cos(incPrev_rad) + Math.Cos(inc_rad));

            n += dN; e += dE; tvd += dTVD;

            double dls_deg_per_30m = (theta * Rad2Deg) / dMD * 30.0;
            double build = ((s1.Inc_deg - s0.Inc_deg) / dMD) * 30.0;
            double dAzi_deg_signed = SmallestSignedDeltaDeg(NormalizeAzimuthDeg(s1.Azi_deg), NormalizeAzimuthDeg(s0.Azi_deg));
            double turn = (dAzi_deg_signed / dMD) * 30.0;

            results.Add(new SurveyResult
            {
                MD_m = md,
                Inc_deg = s1.Inc_deg,
                Azi_deg = NormalizeAzimuthDeg(s1.Azi_deg),
                TVD_m = tvd,
                North_m = n,
                East_m = e,
                VS_m = ProjectToVS(n, e, refAzi_rad),
                DLS_deg_per_30m = dls_deg_per_30m,
                BuildRate_deg_per_30m = build,
                TurnRate_deg_per_30m = turn
            });

            mdPrev = md;
            incPrev_rad = inc_rad;
            aziPrev_rad = azi_rad;
            s0 = s1;
        }

        return results;
    }

    public void ComputeTVD(IList<SurveyStation> surveys, double? vsReferenceAzimuth_deg = null)
    {
        var results = Compute(surveys, vsReferenceAzimuth_deg);
        for (int i = 0; i < surveys.Count; i++)
            surveys[i].Tvd_m = results[i].TVD_m;
    }

    public Func<double, double> BuildTvdOfMd(IReadOnlyList<SurveyResult> results)
    {
        if (results == null || results.Count == 0)
            throw new ArgumentException("Results required.");

        var mdArr = results.Select(r => r.MD_m).ToArray();
        var tvdArr = results.Select(r => r.TVD_m).ToArray();

        return (queryMd) =>
        {
            if (queryMd <= mdArr[0]) return tvdArr[0];
            if (queryMd >= mdArr[^1]) return tvdArr[^1];

            int lo = 0, hi = mdArr.Length - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) >> 1;
                if (mdArr[mid] <= queryMd) lo = mid; else hi = mid;
            }

            double t = (queryMd - mdArr[lo]) / (mdArr[hi] - mdArr[lo]);
            return tvdArr[lo] + t * (tvdArr[hi] - tvdArr[lo]);
        };
    }

    // ---- helpers ----
    private static double NormalizeAzimuthDeg(double aziDeg)
    {
        double a = aziDeg % 360.0;
        if (a < 0) a += 360.0;
        return a;
    }
    private static double ClampIncDeg(double incDeg) => incDeg < 0 ? 0 : (incDeg > 180 ? 180 : incDeg);

    private static double SmallestUnsignedDeltaRad(double a1, double a2)
    {
        double d = Math.Abs(a2 - a1) % (2.0 * Math.PI);
        return d > Math.PI ? 2.0 * Math.PI - d : d;
    }
    private static double SmallestSignedDeltaDeg(double to_deg, double from_deg)
    {
        double d = (to_deg - from_deg) % 360.0;
        if (d > 180.0) d -= 360.0;
        if (d < -180.0) d += 360.0;
        return d;
    }
    private static double ProjectToVS(double north_m, double east_m, double refAzi_rad)
    {
        double ux = Math.Cos(refAzi_rad); // north component
        double uy = Math.Sin(refAzi_rad); // east component
        return north_m * ux + east_m * uy;
    }
    private static double FirstNonZeroAzimuthOrDefault(IList<SurveyStation> surveys)
    {
        foreach (var s in surveys)
        {
            var a = NormalizeAzimuthDeg(s.Azi_deg);
            if (Math.Abs(a) > 1e-6) return a;
        }
        return 0.0;
    }
    
    /// <summary>
    /// Returns TVD (m) at an arbitrary measured depth (m).
    /// Assumes survey stations have Tvd_m populated. Clamps outside range.
    /// </summary>
    public double TvdFromMd(double md)
    {
        if (_surveys.Count == 0)
            return 0.0;

        // Clamp outside range
        if (md <= _surveys[0].Md_m)
            return _surveys[0].Tvd_m;
        if (md >= _surveys[^1].Md_m)
            return _surveys[^1].Tvd_m;

        // Binary search for bracketing indices i..i+1 such that Md[i] <= md <= Md[i+1]
        int lo = 0, hi = _surveys.Count - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (_surveys[mid].Md_m <= md) lo = mid; else hi = mid;
        }

        var a = _surveys[lo];
        var b = _surveys[hi];

        double mdA = a.Md_m;
        double mdB = b.Md_m;
        double tvdA = a.Tvd_m;
        double tvdB = b.Tvd_m;

        if (mdB <= mdA + 1e-9) return tvdA; // guard degenerate

        double t = (md - mdA) / (mdB - mdA);
        return tvdA + t * (tvdB - tvdA);
    }
    
    private IReadOnlyList<SurveyStation> _surveys = Array.Empty<SurveyStation>();

    public void SetSurveys(IReadOnlyList<SurveyStation> surveys)
    {
        _surveys = surveys;
    }

    // Handy delegate the rest of the app can pass around (e.g., to the numeric engine)
    public Func<double, double> TvdOfMd => md => TvdFromMd(md);

    // Optional: expose shoe TVD via a shoe MD (if you store it)
    public double ShoeTvd_m(double shoeMd) => TvdFromMd(shoeMd);
}

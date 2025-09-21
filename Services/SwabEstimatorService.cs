using System;
using System.Collections.Generic;
using JoshWellControl.Models;

namespace JoshWellControl.Services;
public enum RheologyModel { PowerLaw, Bingham }

public sealed class SwabInputService
{
    // Common
    public double Rho_kgpm3 { get; set; }              // Mud density
    public double HoistSpeed_mps { get; set; }         // Pipe upward speed
    public double EccentricityFactor { get; set; } = 1.0; // 1.0..1.3 conservative bump
    public SwabModelType Model { get; set; } = SwabModelType.PowerLawApprox;

    // Power-Law: tau = K * (gamma)^n
    public double? PL_K_Pa_s_n { get; set; }           // Consistency K [Pa·s^n]
    public double? PL_n { get; set; }                  // Flow index n [-]

    // Bingham (will be converted to equivalent PL)
    public double? BG_YieldStress_Pa { get; set; }     // τ_y [Pa]
    public double? BG_PlasticVisc_Pa_s { get; set; }   // PV [Pa·s]

    // Path / integration
    public double StartMD_m { get; set; }
    public double EndMD_m { get; set; }                // shallower MD (toward surface)
    public double Step_m { get; set; } = 5.0;

    // SABP suggestion
    public double SabpSafetyFactor { get; set; } = 1.15;
}

public sealed class SwabSegmentResult
{
    public double MD_m { get; init; }
    public double TVD_m { get; init; }
    public double Dh_m { get; init; }
    public double Va_mps { get; init; }
    public double DpPerM_PaPerM { get; init; }  // ΔP/L [Pa/m]
    public double CumSwab_kPa { get; init; }    // integrated to this MD (downstream to upstream)
    public bool   Laminar { get; init; }
    public double Re_g { get; init; }
}

public sealed class SwabEstimate
{
    public IReadOnlyList<SwabSegmentResult> Profile { get; init; } = Array.Empty<SwabSegmentResult>();
    public double TotalSwab_kPa { get; init; }     // from StartMD to EndMD
    public double RecommendedSABP_kPa { get; init; }
    public bool   NonLaminarFlag { get; init; }    // true if any segment exceeded laminar criterion
}

public interface ITrajectorySampler
{
    double TVDofMD(double md);
}

public sealed class LambdaTvd : ITrajectorySampler
{
    private readonly Func<double, double> _tvd;

    public LambdaTvd(Func<double, double> tvd) => _tvd = tvd;

    public double TVDofMD(double md) => _tvd(md);
}

public interface ISwabEstimatorService
{
    SwabEstimate Estimate(SwabInputService input, IGeometryService geom, ITrajectorySampler? traj = null);
}

public sealed class SwabEstimatorService : ISwabEstimatorService
{
    private const double G = 9.80665;

    public SwabEstimate Estimate(SwabInputService input, IGeometryService geom, ITrajectorySampler? traj = null)
    {
        Validate(input);

        // Resolve rheology to Power-Law K, n
        (double K, double n) = input.Model switch
        {
            SwabModelType.PowerLawApprox => (input.PL_K_Pa_s_n!.Value, input.PL_n!.Value),
            SwabModelType.SimpleBingham  => ToEquivalentPL(input, geom), // uses local Va/Dh at mid-path
            _ => throw new NotSupportedException()
        };

        var prof = new List<SwabSegmentResult>();
        bool anyNonLaminar = false;

        double cumSwab_Pa = 0.0;
        var sign = Math.Sign(input.EndMD_m - input.StartMD_m);
        if (sign == 0) throw new ArgumentException("StartMD and EndMD cannot be equal.");
        double step = Math.Abs(input.Step_m) * sign;

        // Integrate from deeper MD toward shallower (typical hoist)
        for (double md = input.StartMD_m; sign > 0 ? md <= input.EndMD_m : md >= input.EndMD_m; md += step)
        {
            // Geometry at this MD
            double Do = Math.Max(geom.PipeOD_m(md), 1e-6);
            double Dhole = Math.Max(geom.HoleOD_m(md), Do + 1e-6);
            double Dh = Dhole - Do;

            // Areas
            double ApipeOD = Math.PI * Do * Do / 4.0;
            double Aann = Math.PI * (Dhole * Dhole - Do * Do) / 4.0;

            // Effective annular velocity (downward)
            double Va = input.HoistSpeed_mps * (ApipeOD / Aann) * input.EccentricityFactor;

            // Power-law hydraulics (Metzner–Reed laminar)
            var (dPperM_PaPerM, Re_g, laminar) = PL_LaminarGradient(input.Rho_kgpm3, K, n, Va, Dh);
            if (!laminar) anyNonLaminar = true;

            double dL = Math.Min(Math.Abs(step), Math.Abs(md - input.EndMD_m));
            double dP = dPperM_PaPerM * dL; // Pa
            cumSwab_Pa += dP;

            prof.Add(new SwabSegmentResult
            {
                MD_m = md,
                TVD_m = traj?.TVDofMD(md) ?? 0.0,
                Dh_m = Dh,
                Va_mps = Va,
                DpPerM_PaPerM = dPperM_PaPerM,
                CumSwab_kPa = cumSwab_Pa / 1000.0,
                Laminar = laminar,
                Re_g = Re_g
            });

            if (Math.Abs(md - input.EndMD_m) < 0.5 * Math.Abs(step)) break; // stop cleanly
        }

        double total_kPa = cumSwab_Pa / 1000.0;
        double recSABP_kPa = total_kPa * input.SabpSafetyFactor;

        return new SwabEstimate
        {
            Profile = prof,
            TotalSwab_kPa = total_kPa,
            RecommendedSABP_kPa = recSABP_kPa,
            NonLaminarFlag = anyNonLaminar
        };
    }

    private static void Validate(SwabInputService i)
    {
        if (i.Rho_kgpm3 <= 500 || i.Rho_kgpm3 > 2000) throw new ArgumentException("Mud density (kg/m³) out of typical range.");
        if (i.HoistSpeed_mps <= 0) throw new ArgumentException("Hoist speed must be > 0.");
        if (i.Step_m <= 0) throw new ArgumentException("Step must be > 0 (use Start/End order to control direction).");

        if (i.Model == SwabModelType.PowerLawApprox)
        {
            if (i.PL_K_Pa_s_n is null || i.PL_n is null) throw new ArgumentException("Power-law requires K and n.");
            if (i.PL_K_Pa_s_n <= 0 || i.PL_n <= 0 || i.PL_n > 1.5) throw new ArgumentException("Check K>0 and 0<n<=1.5.");
        }
        else
        {
            if (i.BG_YieldStress_Pa is null || i.BG_PlasticVisc_Pa_s is null)
                throw new ArgumentException("Bingham requires YieldStress and PlasticViscosity.");
            if (i.BG_YieldStress_Pa < 0 || i.BG_PlasticVisc_Pa_s <= 0) throw new ArgumentException("Check Bingham inputs.");
        }
    }

    private static (double dPperM, double Re_g, bool laminar) PL_LaminarGradient(
        double rho, double K, double n, double Va, double Dh)
    {
        // Generalized Reynolds (Metzner–Reed)
        // Re_g = ρ * V^(2-n) * D_h^n / ( K * 8^(n-1) )
        double Re_g = rho * Math.Pow(Va, 2.0 - n) * Math.Pow(Dh, n) / (K * Math.Pow(8.0, n - 1.0));

        bool laminar = Re_g < 2100.0; // criterion for PL laminar (typical field threshold)
        // Friction factor laminar: f = 16 / Re_g
        double f = 16.0 / Math.Max(Re_g, 1.0); // avoid div by 0

        // ΔP/L = 2 f ρ V^2 / D_h
        double dPperM = 2.0 * f * rho * Va * Va / Math.Max(Dh, 1e-6);

        return (dPperM, Re_g, laminar);
    }

    // Convert Bingham to a local equivalent Power-Law at an effective shear rate band
    private static (double K, double n) ToEquivalentPL(SwabInputService i, IGeometryService geom)
    {
        // Use geometry at mid-depth to estimate a representative shear rate
        double mdMid = 0.5 * (i.StartMD_m + i.EndMD_m);
        double Do = Math.Max(geom.PipeOD_m(mdMid), 1e-6);
        double Dhole = Math.Max(geom.HoleOD_m(mdMid), Do + 1e-6);
        double Dh = Dhole - Do;

        double ApipeOD = Math.PI * Do * Do / 4.0;
        double Aann    = Math.PI * (Dhole * Dhole - Do * Do) / 4.0;
        double Va = i.HoistSpeed_mps * (ApipeOD / Aann) * i.EccentricityFactor;

        // Effective shear rate (pipe analog)
        double gamma = 8.0 * Va / Math.Max(Dh, 1e-6);

        double tauY = i.BG_YieldStress_Pa!.Value;
        double mu_p = i.BG_PlasticVisc_Pa_s!.Value;

        // Effective viscosity at this gamma
        double mu_eff = (tauY / Math.Max(gamma, 1e-6)) + mu_p;

        // Map to PL with n=1, K=mu_eff (Newtonian-equivalent at this band)
        return (K: mu_eff, n: 1.0);
    }
}
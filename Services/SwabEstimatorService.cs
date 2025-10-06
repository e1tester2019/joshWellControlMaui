using System;
using System.Collections.Generic;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
    // ---------------- Public DTOs ----------------

    public sealed class SwabInputService
    {
        // Fluid & speed (report-friendly)
        public double Rho_kgpm3 { get; set; }                 // mud density [kg/m^3]
        public double HoistSpeed_mpermin { get; set; }        // hoist speed [m/min]
        internal double HoistSpeed_mps => HoistSpeed_mpermin / 60.0; // internal [m/s]

        public double EccentricityFactor { get; set; } = 1.0; // 1.0–1.3
        public SwabModelType Model { get; set; } = SwabModelType.PowerLawApprox;

        // Preferred rheology: Fann 35 (dial units)
        public double? Theta600 { get; set; }
        public double? Theta300 { get; set; }

        // Manual Power-Law fallback (SI)
        public double? PL_K_Pa_s_n { get; set; }              // K [Pa·s^n]
        public double? PL_n { get; set; }                     // n [-]

        // Manual Bingham fallback (report → SI inside)
        public double? BG_YieldStress_Pa { get; set; }        // YP [Pa]
        public double? BG_PlasticVisc_mPa_s { get; set; }     // PV [mPa·s] (≡ cP)

        // Path / integration
        public double StartMD_m { get; set; }
        public double EndMD_m { get; set; }
        public double Step_m { get; set; } = 5.0;

        // SABP suggestion
        public double SabpSafetyFactor { get; set; } = 1.15;
    }

    public sealed class SwabSegmentResult
    {
        public double MD_m { get; init; }
        public double TVD_m { get; init; }
        public double Dh_m { get; init; }             // hydraulic clearance [m]
        public double Va_mps { get; init; }           // induced annular velocity [m/s]
        public double DpPerM_PaPerM { get; init; }    // ΔP/L [Pa/m]
        public double CumSwab_kPa { get; init; }      // cumulative [kPa]
        public bool   Laminar { get; init; }
        public double Re_g { get; init; }             // PL: Metzner–Reed Re_g; BG: ReB
    }

    public sealed class SwabEstimate
    {
        public IReadOnlyList<SwabSegmentResult> Profile { get; init; } = Array.Empty<SwabSegmentResult>();
        public double TotalSwab_kPa { get; init; }
        public double RecommendedSABP_kPa { get; init; }
        public bool   NonLaminarFlag { get; init; }
    }

    // Optional MD→TVD lookup for telemetry or TVD-based integration (pass null to skip)
    public interface ITrajectorySampler { double TVDofMD(double md); }
    public sealed class LambdaTvd : ITrajectorySampler
    {
        private readonly Func<double, double> _tvd;
        public LambdaTvd(Func<double, double> tvd) => _tvd = tvd;
        public double TVDofMD(double md) => _tvd(md);
    }

    // Simple layer model for your debug stack (top→bottom spans in MD)
    public sealed class Layer
    {
        public double Rho_kgpm3;  // fluid density
        public double TopMD_m;    // shallow MD
        public double BottomMD_m; // deep MD
    }

    public interface ISwabEstimatorService
    {
        SwabEstimate Estimate(SwabInputService input, IGeometryService geom, ITrajectorySampler? traj = null);

        // Overload: integrate Power-Law swab across explicit fluid layers using one 600/300 pair
        SwabEstimate EstimateFromLayers_PowerLaw(
            IReadOnlyList<Layer> layers,
            double theta600, double theta300,
            double hoistSpeed_mpermin,
            double eccentricityFactor,
            double step_m,
            IGeometryService geom,
            ITrajectorySampler? traj = null,
            double sabpSafety = 1.15);

        // Fast totals (no profile allocations)
        (double total_kPa, bool nonLaminar) EstimateTotalSwab_kPa_Fast(
            SwabInputService input, IGeometryService geom);

        double EstimateTotalSwab_kPa_FastTotalOnly(
            SwabInputService input, IGeometryService geom);

        (double total_kPa, bool nonLaminar) EstimateTotalSwabFromLayers_kPa_Fast(
            List<NumericalTripModelService.Layer> layers,
            double theta600, double theta300,
            double hoistSpeed_mpermin,
            double eccentricityFactor,
            double step_m,
            IGeometryService geom);

        double EstimateTotalSwabFromLayers_kPa_FastTotalOnly(
            List<NumericalTripModelService.Layer> layers,
            double theta600, double theta300,
            double hoistSpeed_mpermin,
            double eccentricityFactor,
            double step_m,
            IGeometryService geom);
    }

    public sealed class SwabEstimatorService : ISwabEstimatorService
    {
        // ---- constants ----
        private const double PaPerLbPer100ft2 = 0.4788; // Pa per lb/100 ft^2
        private const double g600 = 1022.0; // s^-1
        private const double g300 = 511.0;  // s^-1

        // ---------------- main API ----------------

        public SwabEstimate Estimate(SwabInputService input, IGeometryService geom, ITrajectorySampler? traj = null)
        {
            Validate(input);

            bool hasFann = input.Theta600.HasValue && input.Theta600.Value > 0 && input.Theta300.HasValue && input.Theta300.Value > 0;

            // Resolve base rheology params once
            double K_global = 0.0, n_global = 1.0; // PL (for PowerLawApprox)
            double tauY = 0.0, mu_p = 0.0;         // Bingham SI (for BG & PL-low-shear)

            if (hasFann)
            {
                (tauY, mu_p) = Bingham_From600_300(input.Theta600!.Value, input.Theta300!.Value);
                if (input.Model == SwabModelType.PowerLawApprox)
                {
                    (K_global, n_global) = PL_From600_300(input.Theta600.Value, input.Theta300.Value);
                }
            }
            else
            {
                // fallbacks if Fann missing
                tauY = input.BG_YieldStress_Pa ?? 0.0;
                mu_p = (input.BG_PlasticVisc_mPa_s ?? 0.0) * 1e-3; // mPa·s → Pa·s
                if (input.Model == SwabModelType.PowerLawApprox)
                {
                    K_global = input.PL_K_Pa_s_n!.Value;
                    n_global = input.PL_n!.Value;
                }
            }

            var prof = new List<SwabSegmentResult>();
            bool anyNonLaminar = false;
            double cumSwab_Pa = 0.0;

            int dir = Math.Sign(input.EndMD_m - input.StartMD_m);
            if (dir == 0) throw new ArgumentException("StartMD and EndMD cannot be equal.");

            double stepMag = Math.Abs(input.Step_m);
            double md = input.StartMD_m;

            while (true)
            {
                // clamp step to land exactly on EndMD_m
                double next = dir > 0 ? Math.Min(md + stepMag, input.EndMD_m)
                                      : Math.Max(md - stepMag, input.EndMD_m);
                double segLen = Math.Abs(next - md);
                if (segLen <= 0) break;

                // sample geometry at segment midpoint
                double mdMid = 0.5 * (md + next);

                // geometry (service returns mm) → convert once
                double Do_mm    = Math.Max(geom.PipeOD_m(mdMid), 0.001);
                double Dhole_mm = Math.Max(geom.HoleOD_m(mdMid), Do_mm + 0.10); // ensure hole>pipe by 0.10 mm
                double Do       = Do_mm / 1000.0;    // m
                double Dhole    = Dhole_mm / 1000.0; // m
                double Dh       = Math.Max(Dhole - Do, 1e-6);

                // areas (m^2)
                double ApipeOD = Math.PI * Do * Do / 4.0;
                double Aann    = Math.PI * (Dhole * Dhole - Do * Do) / 4.0;
                if (Aann <= 1e-10) throw new InvalidOperationException("Annulus area too small.");

                // induced annular velocity (m/s) from hoist only
                double Va = Math.Max(input.HoistSpeed_mps * (ApipeOD / Aann) * Math.Max(input.EccentricityFactor, 1.0), 1e-12);

                // model branch
                double dPperM; bool lam; double ReShown;
                if (input.Model == SwabModelType.PowerLawApprox)
                {
                    var r = PL_LaminarGradient(input.Rho_kgpm3, K_global, n_global, Va, Dh);
                    dPperM  = r.dPperM; ReShown = r.Re_g; lam = r.laminar;
                }
                else if (input.Model == SwabModelType.PowerLawLowShearMatched)
                {
                    // Fit PL locally from Bingham (τy, μp) around this segment’s shear
                    double gammaOp = Math.Max(8.0 * Va / Dh, 1e-3); // s^-1
                    var (Kloc, nloc) = PL_FitFromBinghamAtShearBand(tauY, mu_p, gammaOp);
                    var r = PL_LaminarGradient(input.Rho_kgpm3, Kloc, nloc, Va, Dh);
                    dPperM  = r.dPperM; ReShown = r.Re_g; lam = r.laminar;
                }
                else // SimpleBingham
                {
                    var r = Bingham_Laminar_BR_Solve(input.Rho_kgpm3, tauY, mu_p, Va, Dh);
                    dPperM  = r.dPperM; ReShown = r.ReB; lam = r.laminar;
                }

                double dP = dPperM * segLen; // Pa
                cumSwab_Pa += dP;
                if (!lam) anyNonLaminar = true;

                prof.Add(new SwabSegmentResult
                {
                    MD_m = next,
                    TVD_m = traj?.TVDofMD(mdMid) ?? 0.0,
                    Dh_m = Dh,
                    Va_mps = Va,
                    DpPerM_PaPerM = dPperM,
                    CumSwab_kPa = cumSwab_Pa / 1000.0,
                    Laminar = lam,
                    Re_g = ReShown
                });

                md = next;
                if (md == input.EndMD_m) break;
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

        // Overload: integrate Power-Law swab across explicit fluid layers using one 600/300 pair
        public SwabEstimate EstimateFromLayers_PowerLaw(
            IReadOnlyList<Layer> layers,
            double theta600, double theta300,
            double hoistSpeed_mpermin,
            double eccentricityFactor,
            double step_m,
            IGeometryService geom,
            ITrajectorySampler? traj = null,
            double sabpSafety = 1.15)
        {
            if (layers is null || layers.Count == 0) throw new ArgumentException("No layers.");
            if (theta600 <= 0 || theta300 <= 0) throw new ArgumentException("Need 600/300.");
            if (hoistSpeed_mpermin <= 0) throw new ArgumentException("Hoist speed must be > 0 (m/min).");
            if (step_m <= 0) throw new ArgumentException("Step must be > 0.");

            var (K, n) = PL_From600_300(theta600, theta300);
            double Vpipe_mps = hoistSpeed_mpermin / 60.0;

            // Build deep→shallow list (no LINQ inference issues)
            var ordered = new List<(double Rho, double Deep, double Shal)>(layers.Count);
            for (int i = 0; i < layers.Count; i++)
            {
                var L = layers[i];
                double deep = Math.Max(L.TopMD_m, L.BottomMD_m);
                double shal = Math.Min(L.TopMD_m, L.BottomMD_m);
                ordered.Add((L.Rho_kgpm3, deep, shal));
            }
            ordered.Sort((a, b) => b.Deep.CompareTo(a.Deep));

            var prof = new List<SwabSegmentResult>();
            double cumSwab_Pa = 0.0;
            bool anyNonLaminar = false;

            foreach (var L in ordered)
            {
                for (double md = L.Deep; md > L.Shal + 1e-12;)
                {
                    double next  = Math.Max(md - step_m, L.Shal);
                    double segLen = md - next; // positive
                    double mdMid = 0.5 * (md + next);

                    // Geometry (mm → m)
                    double Do_mm    = Math.Max(geom.PipeOD_m(mdMid), 0.001);
                    double Dhole_mm = Math.Max(geom.HoleOD_m(mdMid), Do_mm + 0.10);
                    double Do       = Do_mm / 1000.0;
                    double Dhole    = Dhole_mm / 1000.0;
                    double Dh       = Math.Max(Dhole - Do, 1e-6);

                    double ApipeOD  = Math.PI * Do * Do / 4.0;
                    double Aann     = Math.PI * (Dhole * Dhole - Do * Do) / 4.0;
                    if (Aann <= 1e-12) { md = next; continue; }

                    double Va = Math.Max(Vpipe_mps * (ApipeOD / Aann) * Math.Max(eccentricityFactor, 1.0), 1e-12);

                    var rPL = PL_LaminarGradient(L.Rho, K, n, Va, Dh);

                    double dP = rPL.dPperM * segLen; // Pa
                    cumSwab_Pa += dP;
                    if (!rPL.laminar) anyNonLaminar = true;

                    prof.Add(new SwabSegmentResult
                    {
                        MD_m = next,
                        TVD_m = traj?.TVDofMD(mdMid) ?? 0.0,
                        Dh_m = Dh,
                        Va_mps = Va,
                        DpPerM_PaPerM = rPL.dPperM,
                        CumSwab_kPa = cumSwab_Pa / 1000.0,
                        Laminar = rPL.laminar,
                        Re_g = rPL.Re_g
                    });

                    md = next;
                }
            }

            double total_kPa = cumSwab_Pa / 1000.0;
            return new SwabEstimate
            {
                Profile = prof,
                TotalSwab_kPa = total_kPa,
                RecommendedSABP_kPa = total_kPa * sabpSafety,
                NonLaminarFlag = anyNonLaminar
            };
        }

        // ==================== FAST TOTALS (no profile allocations) ====================

        // 1) Single-fluid API (uses SwabInputService) — Returns (total_kPa, anyNonLaminar)
        public (double total_kPa, bool nonLaminar) EstimateTotalSwab_kPa_Fast(
            SwabInputService input, IGeometryService geom)
        {
            Validate(input);

            // Resolve rheology once
            bool hasFann = input.Theta600.HasValue && input.Theta600.Value > 0 &&
                           input.Theta300.HasValue && input.Theta300.Value > 0;

            double K_global = 0.0, n_global = 1.0;
            double tauY = 0.0, mu_p = 0.0;

            if (hasFann)
            {
                (tauY, mu_p) = Bingham_From600_300(input.Theta600!.Value, input.Theta300!.Value);
                if (input.Model == SwabModelType.PowerLawApprox)
                    (K_global, n_global) = PL_From600_300(input.Theta600.Value, input.Theta300.Value);
            }
            else
            {
                tauY = input.BG_YieldStress_Pa ?? 0.0;
                mu_p = (input.BG_PlasticVisc_mPa_s ?? 0.0) * 1e-3;
                if (input.Model == SwabModelType.PowerLawApprox)
                {
                    K_global = input.PL_K_Pa_s_n!.Value;
                    n_global = input.PL_n!.Value;
                }
            }

            double cumSwab_Pa = 0.0;
            bool anyNonLaminar = false;

            int dir = Math.Sign(input.EndMD_m - input.StartMD_m);
            if (dir == 0) throw new ArgumentException("StartMD and EndMD cannot be equal.");

            double stepMag = Math.Abs(input.Step_m);
            double md = input.StartMD_m;

            while (true)
            {
                double next = dir > 0
                    ? Math.Min(md + stepMag, input.EndMD_m)
                    : Math.Max(md - stepMag, input.EndMD_m);
                double segLen = Math.Abs(next - md);
                if (segLen <= 0) break;

                double mdMid = 0.5 * (md + next);

                // Geometry: mm -> m
                double Do_mm    = Math.Max(geom.PipeOD_m(mdMid), 0.001);
                double Dhole_mm = Math.Max(geom.HoleOD_m(mdMid), Do_mm + 0.10);
                double Do       = Do_mm / 1000.0;
                double Dhole    = Dhole_mm / 1000.0;
                double Dh       = Math.Max(Dhole - Do, 1e-6);

                double ApipeOD  = Math.PI * Do * Do / 4.0;
                double Aann     = Math.PI * (Dhole * Dhole - Do * Do) / 4.0;
                if (Aann <= 1e-10) throw new InvalidOperationException("Annulus area too small.");

                double Va = Math.Max(input.HoistSpeed_mps * (ApipeOD / Aann) * Math.Max(input.EccentricityFactor, 1.0),
                    1e-12);

                double dPperM; bool lam;
                if (input.Model == SwabModelType.PowerLawApprox)
                {
                    var r = PL_LaminarGradient(input.Rho_kgpm3, K_global, n_global, Va, Dh);
                    dPperM = r.dPperM; lam = r.laminar;
                }
                else if (input.Model == SwabModelType.PowerLawLowShearMatched)
                {
                    double gammaOp = Math.Max(8.0 * Va / Dh, 1e-3);
                    var (Kloc, nloc) = PL_FitFromBinghamAtShearBand(tauY, mu_p, gammaOp);
                    var r = PL_LaminarGradient(input.Rho_kgpm3, Kloc, nloc, Va, Dh);
                    dPperM = r.dPperM; lam = r.laminar;
                }
                else // SimpleBingham
                {
                    var r = Bingham_Laminar_BR_Solve(input.Rho_kgpm3, tauY, mu_p, Va, Dh);
                    dPperM = r.dPperM; lam = r.laminar;
                }

                cumSwab_Pa += dPperM * segLen;
                if (!lam) anyNonLaminar = true;

                md = next;
                if (md == input.EndMD_m) break;
            }

            return (cumSwab_Pa / 1000.0, anyNonLaminar);
        }

        // Convenience: just the total (drops the flag)
        public double EstimateTotalSwab_kPa_FastTotalOnly(
            SwabInputService input, IGeometryService geom)
            => EstimateTotalSwab_kPa_Fast(input, geom).total_kPa;

        // 2) Layered, single-PL rheology (same θ600/θ300 for all layers) — Returns (total_kPa, anyNonLaminar)
        public (double total_kPa, bool nonLaminar) EstimateTotalSwabFromLayers_kPa_Fast(
            List<NumericalTripModelService.Layer> layers,
            double theta600, double theta300,
            double hoistSpeed_mpermin,
            double eccentricityFactor,
            double step_m,
            IGeometryService geom)
        {
            if (layers is null || layers.Count == 0) throw new ArgumentException("No layers.");
            if (theta600 <= 0 || theta300 <= 0) throw new ArgumentException("Need 600/300.");
            if (hoistSpeed_mpermin <= 0) throw new ArgumentException("Hoist speed must be > 0 (m/min).");
            if (step_m <= 0) throw new ArgumentException("Step must be > 0.");

            var (K, n) = PL_From600_300(theta600, theta300);
            double Vpipe_mps = hoistSpeed_mpermin / 60.0;

            // Build deep→shallow list (no LINQ inference issues)
            var ordered = new List<(double Rho, double Deep, double Shal)>(layers.Count);
            for (int i = 0; i < layers.Count; i++)
            {
                var L = layers[i];
                double deep = Math.Max(L.TopMD, L.BottomMD);
                double shal = Math.Min(L.TopMD, L.BottomMD);
                ordered.Add((L.Rho, deep, shal));
            }
            ordered.Sort((a, b) => b.Deep.CompareTo(a.Deep));

            double cumSwab_Pa = 0.0;
            bool anyNonLaminar = false;

            foreach (var L in ordered)
            {
                for (double md = L.Deep; md > L.Shal + 1e-12;)
                {
                    double next  = Math.Max(md - step_m, L.Shal);
                    double segLen = md - next;
                    double mdMid = 0.5 * (md + next);

                    // Geometry: mm -> m
                    double Do_mm    = Math.Max(geom.PipeOD_m(mdMid), 0.001);
                    double Dhole_mm = Math.Max(geom.HoleOD_m(mdMid), Do_mm + 0.10);
                    double Do       = Do_mm / 1000.0;
                    double Dhole    = Dhole_mm / 1000.0;
                    double Dh       = Math.Max(Dhole - Do, 1e-6);

                    double ApipeOD  = Math.PI * Do * Do / 4.0;
                    double Aann     = Math.PI * (Dhole * Dhole - Do * Do) / 4.0;
                    if (Aann <= 1e-12) { md = next; continue; }

                    double Va = Math.Max(Vpipe_mps * (ApipeOD / Aann) * Math.Max(eccentricityFactor, 1.0), 1e-12);

                    var rPL = PL_LaminarGradient(L.Rho, K, n, Va, Dh);
                    cumSwab_Pa += rPL.dPperM * segLen;
                    if (!rPL.laminar) anyNonLaminar = true;

                    md = next;
                }
            }

            return (cumSwab_Pa / 1000.0, anyNonLaminar);
        }

        // Convenience: just the total (drops the flag)
        public double EstimateTotalSwabFromLayers_kPa_FastTotalOnly(
            List<NumericalTripModelService.Layer> layers,
            double theta600, double theta300,
            double hoistSpeed_mpermin,
            double eccentricityFactor,
            double step_m,
            IGeometryService geom)
            => EstimateTotalSwabFromLayers_kPa_Fast(layers, theta600, theta300, hoistSpeed_mpermin, eccentricityFactor, step_m, geom).total_kPa;

        // ---------------- helpers ----------------

        private static void Validate(SwabInputService i)
        {
            if (i.Rho_kgpm3 <= 500 || i.Rho_kgpm3 > 2000)
                throw new ArgumentException("Mud density (kg/m³) out of typical range.");
            if (i.HoistSpeed_mpermin <= 0) throw new ArgumentException("Hoist speed must be > 0 (m/min).");
            if (i.Step_m <= 0) throw new ArgumentException("Step must be > 0.");

            bool hasFann = i.Theta600.HasValue && i.Theta300.HasValue;
            if (hasFann)
            {
                double th600 = i.Theta600!.Value, th300 = i.Theta300!.Value;
                if (!(th600 > th300 && th300 > 0))
                    throw new ArgumentException("Fann readings invalid: require θ600 > θ300 > 0.");
            }

            if (i.Model == SwabModelType.PowerLawApprox)
            {
                if (!hasFann)
                {
                    if (i.PL_K_Pa_s_n is null || i.PL_n is null)
                        throw new ArgumentException("Power-Law requires K and n.");
                    if (i.PL_K_Pa_s_n <= 0 || i.PL_n <= 0 || i.PL_n > 1.5)
                        throw new ArgumentException("Check K>0 and 0<n<=1.5.");
                }
            }
            else if (i.Model == SwabModelType.PowerLawLowShearMatched || i.Model == SwabModelType.SimpleBingham)
            {
                bool hasManualBG = i.BG_YieldStress_Pa.HasValue && i.BG_PlasticVisc_mPa_s.HasValue;
                if (!hasFann && !hasManualBG)
                    throw new ArgumentException("Bingham/Low-shear PL requires 600/300 or YP/PV.");
            }
        }

        // Fann → PL (SI)
        private static (double K, double n) PL_From600_300(double th600, double th300)
        {
            double tau600 = th600 * PaPerLbPer100ft2; // Pa
            double tau300 = th300 * PaPerLbPer100ft2; // Pa
            double n = Math.Log(tau600 / Math.Max(tau300, 1e-12)) / Math.Log(g600 / g300);
            double K = tau300 / Math.Pow(g300, n);
            return (K, n);
        }

        // Fann → Bingham (SI)
        private static (double tauY_Pa, double mu_p_Pa_s) Bingham_From600_300(double th600, double th300)
        {
            double PV_mPa_s = Math.Max(th600 - th300, 0.0); // mPa·s (≡ cP)
            double YP_lb100 = Math.Max(2.0 * th300 - th600, 0.0);
            double mu_p = Math.Max(PV_mPa_s, 0.0) * 1e-3;  // Pa·s
            double tauY  = YP_lb100 * PaPerLbPer100ft2;    // Pa
            mu_p = Math.Max(mu_p, 1e-6);
            return (tauY, mu_p);
        }

        // Low-shear-matched PL fit around γ_op
        private static (double K, double n) PL_FitFromBinghamAtShearBand(double tauY, double mu_p, double gammaOp)
        {
            double g1 = Math.Max(0.5 * gammaOp, 1e-3);
            double g2 = 2.0 * g1;

            double tau1 = tauY + mu_p * g1; // Pa
            double tau2 = tauY + mu_p * g2; // Pa

            double n = Math.Log(tau2 / tau1) / Math.Log(g2 / g1);
            double K = tau1 / Math.Pow(g1, n); // Pa·s^n
            return (K, n);
        }

        // Power-Law laminar using Mooney–Rabinowitsch (pipe-analog with hydraulic diameter)
        // Returns ΔP/L [Pa/m], Re_g (Metzner–Reed, for telemetry), and laminar flag
        private static (double dPperM, double Re_g, bool laminar) PL_LaminarGradient(
            double rho, double K, double n, double Va, double Dh)
        {
            Dh = Math.Max(Dh, 1e-6);
            Va = Math.Max(Va, 1e-12);

            // Wall shear rate (Mooney–Rabinowitsch)
            double gamma_w = ((3.0 * n + 1.0) / (4.0 * n)) * (8.0 * Va / Dh);

            // Wall shear stress
            double tau_w = K * Math.Pow(gamma_w, n);

            // Pressure gradient
            double dPperM = 4.0 * tau_w / Dh; // Pa/m

            // Metzner–Reed generalized Reynolds (telemetry / regime flag)
            double Re_g = rho * Math.Pow(Va, 2.0 - n) * Math.Pow(Dh, n) / (K * Math.Pow(8.0, n - 1.0));
            bool laminar = Re_g < 2100.0;

            return (dPperM, Re_g, laminar);
        }

        // Bingham laminar: solve Buckingham–Reiner (pipe-analog with Dh) for G = ΔP/L
        private static (double dPperM, double ReB, bool laminar) Bingham_Laminar_BR_Solve(
            double rho, double tauY, double mu_p, double Va, double Dh)
        {
            Dh = Math.Max(Dh, 1e-6);
            Va = Math.Max(Va, 1e-12);
            mu_p = Math.Max(mu_p, 1e-12);

            double R = 0.5 * Dh;

            double Vcalc(double G)
            {
                double tau_w = 0.5 * G * R; // Pa
                double lambda = Math.Min(tauY / Math.Max(tau_w, 1e-12), 0.999999); // 0 ≤ λ < 1
                double bracket = 1.0 - (4.0 / 3.0) * lambda + (1.0 / 3.0) * Math.Pow(lambda, 4.0);
                return (R * R / (8.0 * mu_p)) * G * bracket;
            }

            // bracket around yield → Newtonian → grow until Vcalc >= Va
            double Gmin = (2.0 * tauY / Math.Max(R, 1e-12)) * 1.0001; // just above yield
            double Gnewt = 8.0 * mu_p * Va / (R * R);                  // τy=0 estimate
            double Gmax = Math.Max(Gnewt * 10.0, Gmin * 1.1);

            double fmin = Vcalc(Gmin) - Va;
            double fmax = Vcalc(Gmax) - Va;
            int grow = 0;
            while (fmax < 0.0 && grow++ < 40)
            {
                Gmax *= 2.0;
                fmax = Vcalc(Gmax) - Va;
            }
            if (fmax < 0.0)
            {
                double ReBfail = rho * Va * Dh / mu_p;
                return (Gmin, ReBfail, ReBfail < 2100.0);
            }

            // bisection
            double a = Gmin, b = Gmax, fa = fmin, fb = fmax;
            for (int it = 0; it < 60; it++)
            {
                double c = 0.5 * (a + b);
                double fc = Vcalc(c) - Va;
                if (Math.Abs(fc) < 1e-9 * Va || (b - a) < 1e-9 * Math.Max(1.0, c))
                {
                    double ReB = rho * Va * Dh / mu_p;
                    return (c, ReB, ReB < 2100.0);
                }
                if (fa * fc <= 0.0) { b = c; fb = fc; } else { a = c; fa = fc; }
            }

            // fallback midpoint
            {
                double c = 0.5 * (a + b);
                double ReB = rho * Va * Dh / mu_p;
                return (c, ReB, ReB < 2100.0);
            }
        }
    }
}
using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
    /// <summary>
    /// A drop-in runner that simulates trip-out with float crack/reseat + rate-limited
    /// cross-flow ("slug pulse") across the bit.
    ///
    /// This service leaves NumericalTripModelService completely untouched and only REUSES
    /// its public nested types (Stack, Layer, StackOps) for layer bookkeeping.
    /// </summary>
    public interface ISlugPulseTripService
    {
        List<TripStep> Run(SlugPulseTripService.Input input, IGeometryService geom, SwabEstimatorService? swab = null);
    }

    public sealed class SlugPulseTripService : ISlugPulseTripService
    {
        private const double G   = 9.81;  // m/s^2
        private const double EPS = 1e-9;
        private const double RhoAir_kgpm3 = 1.2;

        #region DTO
        public sealed class Input
        {
            // Geometry / mapping
            public required Func<double,double> TvdOfMd { get; init; }
            public required double StartBitMD_m { get; init; }
            public required double EndMD_m      { get; init; }
            public required double ShoeTvd_m    { get; init; }

            // Fluids
            public required double BaseMudDensity_kgpm3 { get; init; }

            // Slug in the STRING from surface → SlugPlaceAtMD_m at start
            public double SlugDensity_kgpm3   { get; init; }
            public double SlugPlaceAtMD_m     { get; init; }
            public double SlugTotalVolume_m3  { get; init; }

            // Backfill
            public double BackfillDensity_kgpm3    { get; init; }
            public double FixedBackfillVolume_m3   { get; init; }
            public bool   SwitchToBaseAfterFixed   { get; init; } = true;

            // Target control
            public required double TargetESDAtBit_kgpm3 { get; init; }
            public double InitialSABP_kPa { get; init; } = 0.0;

            // Step / hoist
            public double Step_m               { get; init; } = 10.0;
            public double HoistSpeed_m_per_min{ get; init; } = 10.0; // affects step time for pulse

            // Float behavior (hysteresis) & nozzle model
            public required double CrackFloatPressure_kPa { get; init; }
            public double? ReseatFloatPressure_kPa        { get; init; } // default 0.6×crack
            public double BitFlowArea_m2      { get; init; } = 2.5e-4;  // ~0.56 in^2 equiv
            public double BitDischargeCoeff   { get; init; } = 0.62;    // orifice Cd
            public double MaxDumpFracPerStep  { get; init; } = 1.0;     // don't empty string in one go

            // Equalization options at start
            public bool   SkipSlugEqualizationInSimulation { get; init; } = false;
            public double? MeasuredPitGainAtStart_m3       { get; init; }

            // SABP policy (same as NumericalTripModelService)
            public bool HoldSABPOpen { get; init; } = false;

            // Optional Swab assist just for crack decision & dynamic SABP readout
            public bool   UseSwabAssistOnCrack { get; init; } = true;
            public double SwabTheta600         { get; init; } = 84;
            public double SwabTheta300         { get; init; } = 48;
            public double SwabEccentricity     { get; init; } = 1.0;
            public double SwabStep_m           { get; init; } = 5.0;
            public double SwabAssistFraction   { get; init; } = 1.0;
        }
        #endregion

        #region Public API
        public List<TripStep> Run(Input input, IGeometryService geom, SwabEstimatorService? swab = null)
        {
            swab ??= new SwabEstimatorService();
            var tvdOfMd = input.TvdOfMd;

            double bitMD = input.StartBitMD_m;
            double step  = Math.Max(0.1, input.Step_m);
            double sabp_kPa = input.InitialSABP_kPa;

            // Reuse NumericalTripModelService stacks for bookkeeping
            var str = new NumericalTripModelService.Stack(NumericalTripModelService.Side.String,  geom, tvdOfMd);
            var ann = new NumericalTripModelService.Stack(NumericalTripModelService.Side.Annulus, geom, tvdOfMd);

            // Seed base everywhere up to bit
            str.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);
            ann.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);

            // Paint slug into STRING from 0..PlaceAtMD
            if (input.SlugPlaceAtMD_m > 0 && input.SlugDensity_kgpm3 > 0)
                NumericalTripModelService.StackOps.PaintInterval(
                    str, 0.0, Math.Min(bitMD, input.SlugPlaceAtMD_m), input.SlugDensity_kgpm3);

            // One-time equalization across the bit (STRING only) or apply measured pit gain
            if (!input.SkipSlugEqualizationInSimulation)
            {
                EqualizeAcrossBitOnce_StringOnly(str, ann, ref sabp_kPa, bitMD, input.SlugTotalVolume_m3, geom);
            }
            else if (input.MeasuredPitGainAtStart_m3.HasValue && input.MeasuredPitGainAtStart_m3.Value > EPS)
            {
                ApplyMeasuredEqualizationPitGain_StringOnly(
                    str, bitMD, input.MeasuredPitGainAtStart_m3.Value,
                    slugRho_kgpm3: input.SlugDensity_kgpm3,
                    baseRho_kgpm3: input.BaseMudDensity_kgpm3,
                    geom: geom);
            }

            var results = new List<TripStep>(capacity: (int)Math.Ceiling((bitMD - input.EndMD_m) / step) + 8);
            var pocket  = new List<NumericalTripModelService.Layer>();
            double backfillRemaining = Math.Max(0.0, input.FixedBackfillVolume_m3);

            // Float state with hysteresis
            bool floatClosed = true; // conservative default
            double crack_kPa  = input.CrackFloatPressure_kPa;
            double reseat_kPa = input.ReseatFloatPressure_kPa ?? (0.6 * crack_kPa);

            // Loop deep→shallow
            double tdTvd = tvdOfMd(input.StartBitMD_m);
            double targetP_TD_kPa = input.TargetESDAtBit_kgpm3 /* rename to TargetESDAtTD_kgpm3 later */
                * 9.81 * tdTvd / 1000.0;
            
            while (bitMD > input.EndMD_m + 1e-9)
            {
                double nextMD = Math.Max(input.EndMD_m, bitMD - step);
                double dL     = bitMD - nextMD;
                double oldBit = bitMD;

                // Pressures BEFORE carve for crack decision
                double Pann_bit = ann.PressureAtBit_kPa(sabp_kPa, oldBit);
                double Pstr_bit = str.PressureAtBit_kPa(0.0,      oldBit);
                double dP = Pstr_bit - Pann_bit; // kPa across float

                // Optional swab assist for cracking only (use total swab-to-bit drop)
                if (input.UseSwabAssistOnCrack && dP < crack_kPa)
                {
                    var layersForSwab = ann.DebugLayers.Select(dl => new Layer
                    {
                        Rho_kgpm3 = dl.Rho,
                        TopMD_m   = dl.TopMD,
                        BottomMD_m= dl.BottomMD
                    }).ToList();

                    if (layersForSwab.Count > 0)
                    {
                        var est = swab.EstimateFromLayers_PowerLaw(
                            layersForSwab,
                            input.SwabTheta600, input.SwabTheta300,
                            hoistSpeed_mpermin: Math.Max(0.1, input.HoistSpeed_m_per_min),
                            eccentricityFactor: Math.Max(1.0, input.SwabEccentricity),
                            step_m: Math.Max(0.5, input.SwabStep_m),
                            geom: geom,
                            traj: null,
                            sabpSafety: 1.0);
                        double swabAssist_kPa = Math.Max(0.0, est.TotalSwab_kPa) * input.SwabAssistFraction;
                        dP = Pstr_bit - (Pann_bit - swabAssist_kPa);
                    }
                }

                // Hysteresis update (single transition per step)
                if (floatClosed)
                {
                    if (dP >= crack_kPa) floatClosed = false;
                }
                else
                {
                    if (dP <= reseat_kPa) floatClosed = true;
                }

                // --- 1) POCKET FIRST: carve the fluids that actually fall below the bit this step ---
                double lenA=0, vA=0, mA=0; // annulus fed to pocket
                double lenS=0, vS=0, mS=0; // string fed to pocket

                if (!floatClosed)
                {
                    // both sides drain to the pocket for length dL
                    (lenS, mS, vS) = NumericalTripModelService.StackOps.TakeBottomMassByLen(str,  sideAnnulus:false, lenReq:dL, geom:geom);
                    (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(ann, sideAnnulus:true,  lenReq:dL, geom:geom);

                    // add steel OD displacement to annulus volume for this step span
                    double vSteel = geom.SteelArea_m2(oldBit) * dL;
                    double rhoA   = vA > 1e-12 ? mA / vA : input.BaseMudDensity_kgpm3;
                    mA += rhoA * vSteel;
                    vA += vSteel;
                }
                else
                {
                    // only annulus supplies the pocket; string does NOT drain
                    (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(ann, sideAnnulus:true, lenReq:dL, geom:geom);

                    // full wet displacement into annulus side
                    double vSteel = geom.VolumeOfStringOD_m3(oldBit - dL, oldBit);
                    double rhoA   = vA > 1e-12 ? mA / vA : input.BaseMudDensity_kgpm3;
                    mA += rhoA * vSteel;
                    vA += vSteel;
                }

                double lenPocket = (!floatClosed) ? Math.Min(lenA, lenS) : lenA;
                double mPocket   = mA + mS;
                double vPocket   = vA + vS;
                double rhoMix    = (vPocket > 1e-12) ? (mPocket / vPocket) : input.BaseMudDensity_kgpm3;

                // Re-anchor stacks to the NEW bit depth
                bitMD = nextMD;
                ann.AdjustBit(bitMD);
                if (floatClosed)
                {
                    str.ShrinkFromTop(dL, bitMD);
                }
                else
                {
                    str.AdjustBit(bitMD);
                }
                
                ann.EnsureInvariants(bitMD);
                str.EnsureInvariants(bitMD);

                // Append pocket as a single slab under the new bit
                AddPocketBelowBit(pocket, bitMD, rhoMix, lenPocket);

                // --- 2) Rate-limited cross-flow across float ("slug pulse") into ANNULUS ABOVE BIT ---
                double need_m3 = floatClosed ? geom.VolumeOfStringOD_m3(0, dL)
                                              : geom.SteelArea_m2(bitMD) * dL; // what we'd otherwise need to top up

                double dt_s = dL / Math.Max(1e-6, input.HoistSpeed_m_per_min / 60.0);
                double dumpLen_m=0, dumpVol_m3=0; bool pulsed=false;
                if (!floatClosed)
                {
                    // even when open, allow a short extra dump to mimic transient surge
                    pulsed = DumpAcrossFloatForStep(
                        str, ann, bitMD, sabp_kPa,
                        crack_kPa, reseat_kPa,
                        input.HoistSpeed_m_per_min, dt_s,
                        input.BitDischargeCoeff, input.BitFlowArea_m2,
                        tvdOfMd, geom,
                        ref need_m3, input.MaxDumpFracPerStep,
                        out dumpLen_m, out dumpVol_m3);
                }
                else
                {
                    // closed → if overbalance is huge, we might crack and pulse in the same step
                    pulsed = DumpAcrossFloatForStep(
                        str, ann, bitMD, sabp_kPa,
                        crack_kPa, reseat_kPa,
                        input.HoistSpeed_m_per_min, dt_s,
                        input.BitDischargeCoeff, input.BitFlowArea_m2,
                        tvdOfMd, geom,
                        ref need_m3, input.MaxDumpFracPerStep,
                        out dumpLen_m, out dumpVol_m3);
                    if (pulsed) floatClosed = false; // it cracked
                }

                // --- 3) Backfill from surface (kill → then base) using the *reduced* need ---
                double usedKill_m3 = 0.0, usedBase_m3 = 0.0;
                if (need_m3 > 1e-12)
                {
                    double useKill = Math.Min(need_m3, backfillRemaining);
                    if (!input.SwitchToBaseAfterFixed) useKill = need_m3;

                    if (useKill > 1e-12)
                    {
                        ann.AddBackfillFromSurface(input.BackfillDensity_kgpm3, useKill, bitMD);
                        ann.EnsureInvariants(bitMD);
                        backfillRemaining -= useKill;
                        need_m3 -= useKill;
                        usedKill_m3 = useKill;
                    }

                    if (need_m3 > 1e-12 && input.SwitchToBaseAfterFixed)
                    {
                        ann.AddBackfillFromSurface(input.BaseMudDensity_kgpm3, need_m3, bitMD);
                        ann.EnsureInvariants(bitMD);
                        usedBase_m3 = need_m3;
                        need_m3 = 0.0;
                    }
                }

                // --- 4) Totals, SABP, ESD, swab readout ---
                var rowsPocket  = SnapshotPocketBelowBit(pocket, bitMD, tvdOfMd);
                var rowsAnnulus = SnapshotStackAboveBit(ann,  bitMD, tvdOfMd, geom);
                var rowsString  = SnapshotStackAboveBit(str,  bitMD, tvdOfMd, geom);

                var totalsPocket  = Sum(rowsPocket);
                var totalsAnnulus = Sum(rowsAnnulus);
                var totalsString  = Sum(rowsString);

                double sabp_kpa_raw = 0;
                double swab_kPa = 0;
                double sabpDyn_kPa = 0;

                if (input.HoldSABPOpen)
                {
                    sabp_kPa = 0;
                    sabp_kpa_raw = targetP_TD_kPa - totalsPocket.DeltaP_kPa - totalsAnnulus.DeltaP_kPa;
                }
                else
                {
                    sabp_kPa = Math.Max(0, targetP_TD_kPa - totalsPocket.DeltaP_kPa - totalsAnnulus.DeltaP_kPa);

                    // Optional swab number for UI (not used in hydraulics here)
                    if (rowsAnnulus.Count > 0)
                    {
                        var layersForSwab = ann.DebugLayers.Select(dl => new Layer
                        {
                            Rho_kgpm3 = dl.Rho,
                            TopMD_m   = dl.TopMD,
                            BottomMD_m= dl.BottomMD
                        }).ToList();
                        if (layersForSwab.Count > 0)
                        {
                            var est = swab.EstimateFromLayers_PowerLaw(
                                layersForSwab,
                                input.SwabTheta600, input.SwabTheta300,
                                hoistSpeed_mpermin: Math.Max(0.1, input.HoistSpeed_m_per_min),
                                eccentricityFactor: Math.Max(1.0, input.SwabEccentricity),
                                step_m: Math.Max(0.5, input.SwabStep_m),
                                geom: geom,
                                traj: null,
                                sabpSafety: 1.1);
                            swab_kPa = Math.Max(0.0, est.RecommendedSABP_kPa);
                        }
                        sabpDyn_kPa = Math.Max(0.0, sabp_kPa + swab_kPa);
                    }
                }

                double bitTvd = tvdOfMd(bitMD);
                double esdTD  = (totalsPocket.DeltaP_kPa + totalsAnnulus.DeltaP_kPa + sabp_kPa) / 0.00981 / tdTvd;
                double esdBit = bitTvd > 1e-9 ? (totalsAnnulus.DeltaP_kPa + sabp_kPa) / 0.00981 / bitTvd : 0.0;
                esdBit = Math.Max(0.0, esdBit);

                // ---- Record
                var kvs = new List<DebugKV>
                {
                    new() { Key = "MD step", Value = $"{F0(oldBit)} → {F0(bitMD)} (dL={F1(dL)} m)" },
                    new() { Key = "Float closed", Value = $"{floatClosed}" },
                    new() { Key = "dP across float", Value = $"{F0(dP)} kPa (crack={F0(crack_kPa)}, reseat={F0(reseat_kPa)})" },
                    new() { Key = "Pocket len / ρmix", Value = $"{F1(lenPocket)} m / {F1(rhoMix)} kg/m³" },
                    new() { Key = "Pulse dump len/vol", Value = $"{F2(dumpLen_m)} m / {F3(dumpVol_m3)} m³" },
                    new() { Key = "Backfill: kill/base", Value = $"{F3(usedKill_m3)} / {F3(usedBase_m3)} m³" },
                    new() { Key = "Backfill remaining", Value = $"{F3(backfillRemaining)} m³" },
                };

                var stepOut = new TripStep
                {
                    BitMD_m = bitMD,
                    BitTVD_m = bitTvd,
                    SABP_kPa = sabp_kPa,
                    SABP_kPa_Raw = sabp_kpa_raw,
                    ShoeTVD_m = input.ShoeTvd_m,
                    BottomTVD_m = tvdOfMd(input.StartBitMD_m),
                    ESDatBit_kgpm3 = esdBit,
                    ESDatShoe_kgpm3 = -1,
                    BackfillRemaining_m3 = Math.Max(0.0, backfillRemaining),
                    ESDatTD_kgpm3 = esdTD,
                    ESDatBottom_kgpm3 = esdTD,
                    BaseMud_kgpm3 = input.BaseMudDensity_kgpm3,

                    Details = kvs,
                    LayersPocket = rowsPocket,
                    LayersAnnulus = rowsAnnulus,
                    LayersString = rowsString,
                    TotalsPocket = totalsPocket,
                    TotalsAnnulus = totalsAnnulus,
                    TotalsString = totalsString,

                    SwabDropToBit_kPa = swab_kPa,
                    SABP_Dynamic_kPa  = sabpDyn_kPa,
                };

                results.Add(stepOut);
            }

            return results;
        }

        // =========================
        // OPTIMIZER: choose slug & kill mud densities that best exploit slug-pulse while meeting target ESD
        // =========================
        public sealed class OptimizeInput
        {
            // A baseline run to inherit all geometry/timing/controls from
            public required Input BaseRun { get; init; }

            // Search ranges (kg/m3)
            public required double SlugMin_kgpm3 { get; init; }
            public required double SlugMax_kgpm3 { get; init; }
            public double SlugStep_kgpm3 { get; init; } = 10.0;

            public required double KillMin_kgpm3 { get; init; }
            public required double KillMax_kgpm3 { get; init; }
            public double KillStep_kgpm3 { get; init; } = 10.0;

            // ESD tolerance around target (kg/m3)
            public double TargetESD_Tol_kgpm3 { get; init; } = 0.1;

            // Scoring weights (higher score is better)
            // - We prefer larger string dump (more slug mud moved to annulus)
            // - We penalize large surface top-up, especially during float-closed "wet" pulls
            // - We penalize deviation from target ESD and high SABP
            public double W_Dump_m3       { get; init; } = 1.0;
            public double W_Topup_m3      { get; init; } = 1.0;
            public double W_WetFill_m3    { get; init; } = 1.5;
            public double W_SABP_kPa      { get; init; } = 0.02;  // per kPa
            public double W_ESD_kgpm3     { get; init; } = 500.0; // per (kg/m3)^2
        }

        public sealed record OptimizeReport(
            double BestSlug_kgpm3,
            double BestKill_kgpm3,
            double BestScore,
            double TotalDump_m3,
            double TotalTopUp_m3,
            double TotalWetFill_m3,
            double AvgSABP_kPa,
            double MaxSABP_kPa,
            double FinalESD_TD_kgpm3,
            int    EvalCount
        );

        /// <summary>
        /// Grid-search over slug/kill density ranges to find a pair that:
        /// - maximizes string-to-annulus dump (slug pulse),
        /// - minimizes surface top-up (esp. wet-pipe), and
        /// - stays close to the target ESD with reasonable SABP.
        /// </summary>
        public OptimizeReport OptimizeDensities(OptimizeInput opt, IGeometryService geom, SwabEstimatorService? swab = null)
        {
            swab ??= new SwabEstimatorService();

            double bestScore = double.NegativeInfinity;
            double bestSlug  = opt.SlugMin_kgpm3;
            double bestKill  = opt.KillMin_kgpm3;
            double bestDump  = 0, bestTopUp = 0, bestWet = 0, bestAvgSabp = 0, bestMaxSabp = 0, bestEcd = 0;
            int evals = 0;

            double clamp(double x, double lo, double hi) => Math.Max(lo, Math.Min(hi, x));

            for (double slug = opt.SlugMin_kgpm3; slug <= opt.SlugMax_kgpm3 + 1e-9; slug += Math.Max(1.0, opt.SlugStep_kgpm3))
            {
                for (double kill = opt.KillMin_kgpm3; kill <= opt.KillMax_kgpm3 + 1e-9; kill += Math.Max(1.0, opt.KillStep_kgpm3))
                {
                    // Build the trial input (copy baseline and override the two densities)
                    var trial = CopyWithDensities(opt.BaseRun, slug, kill);

                    var s = EvaluateForScore(trial, geom, swab);
                    evals++;

                    // Penalties
                    double esdErr = s.FinalESD_TD_kgpm3 - trial.TargetESDAtBit_kgpm3;
                    // Soften penalty inside tolerance
                    double esdPenalty = Math.Max(0.0, Math.Abs(esdErr) - opt.TargetESD_Tol_kgpm3);
                    double score =
                        + opt.W_Dump_m3    * s.TotalDump_m3
                        - opt.W_Topup_m3   * s.TotalTopUp_m3
                        - opt.W_WetFill_m3 * s.TotalWetFill_m3
                        - opt.W_SABP_kPa   * s.SumSabp_kPa
                        - opt.W_ESD_kgpm3  * esdPenalty * esdPenalty;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestSlug  = slug;
                        bestKill  = kill;
                        bestDump  = s.TotalDump_m3;
                        bestTopUp = s.TotalTopUp_m3;
                        bestWet   = s.TotalWetFill_m3;
                        bestAvgSabp = s.SumSabp_kPa;
                        bestMaxSabp = s.MaxSabp_kPa;
                        bestEcd     = s.FinalESD_TD_kgpm3;
                    }
                }
            }

            return new OptimizeReport(
                BestSlug_kgpm3: bestSlug,
                BestKill_kgpm3: bestKill,
                BestScore: bestScore,
                TotalDump_m3: bestDump,
                TotalTopUp_m3: bestTopUp,
                TotalWetFill_m3: bestWet,
                AvgSABP_kPa: bestAvgSabp,
                MaxSABP_kPa: bestMaxSabp,
                FinalESD_TD_kgpm3: bestEcd,
                EvalCount: evals
            );
        }

        /// <summary>
        /// Convenience wrapper: run the grid optimizer, then execute the best
        /// slug/kill pair and return both the summary report and the best run.
        /// </summary>
        /// <param name="opt">Optimizer input (includes BaseRun and search ranges)</param>
        /// <param name="geom">Geometry service</param>
        /// <param name="swab">Optional swab estimator (reused across calls)</param>
        /// <returns>(report, bestRun)</returns>
        public (OptimizeReport report, List<TripStep> bestRun) OptimizeThenRun(
            OptimizeInput opt,
            IGeometryService geom,
            SwabEstimatorService? swab = null)
        {
            // Run the grid search
            var rep = OptimizeDensities(opt, geom, swab);

            // Build the best-input using the found densities
            var bestInput = CopyWithDensities(
                opt.BaseRun,
                rep.BestSlug_kgpm3,
                rep.BestKill_kgpm3);

            // Execute the best run so the caller can show the profile right away
            var bestRun = Run(bestInput, geom, swab);

            return (rep, bestRun);
        }

        // ---------- Lightweight evaluator (no TripStep allocation) ----------
        private sealed class Score
        {
            public double TotalDump_m3;
            public double TotalTopUp_m3;
            public double TotalWetFill_m3;
            public double SumSabp_kPa;
            public double MaxSabp_kPa;
            public int    Nsteps;
            public double FinalESD_TD_kgpm3;
        }

        private Score EvaluateForScore(Input input, IGeometryService geom, SwabEstimatorService? swab)
        {
            swab ??= new SwabEstimatorService();
            var tvdOfMd = input.TvdOfMd;

            double bitMD = input.StartBitMD_m;
            double step  = Math.Max(0.1, input.Step_m);
            double sabp_kPa = input.InitialSABP_kPa;

            var pocket = new List<NumericalTripModelService.Layer>();
            var str = new NumericalTripModelService.Stack(NumericalTripModelService.Side.String,  geom, tvdOfMd);
            var ann = new NumericalTripModelService.Stack(NumericalTripModelService.Side.Annulus, geom, tvdOfMd);

            // Seed
            str.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);
            ann.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);

            // Slug
            if (input.SlugPlaceAtMD_m > 0 && input.SlugDensity_kgpm3 > 0)
                NumericalTripModelService.StackOps.PaintInterval(str, 0.0, Math.Min(bitMD, input.SlugPlaceAtMD_m), input.SlugDensity_kgpm3);

            if (!input.SkipSlugEqualizationInSimulation)
            {
                EqualizeAcrossBitOnce_StringOnly(str, ann, ref sabp_kPa, bitMD, input.SlugTotalVolume_m3, geom);
            }
            else if (input.MeasuredPitGainAtStart_m3.HasValue && input.MeasuredPitGainAtStart_m3.Value > EPS)
            {
                ApplyMeasuredEqualizationPitGain_StringOnly(str, bitMD, input.MeasuredPitGainAtStart_m3.Value,
                    slugRho_kgpm3: input.SlugDensity_kgpm3, baseRho_kgpm3: input.BaseMudDensity_kgpm3, geom: geom);
            }

            double backfillRemaining = Math.Max(0.0, input.FixedBackfillVolume_m3);

            bool floatClosed = true;
            double crack_kPa  = input.CrackFloatPressure_kPa;
            double reseat_kPa = input.ReseatFloatPressure_kPa ?? (0.6 * crack_kPa);
            double tdTvd = tvdOfMd(input.StartBitMD_m);

            var score = new Score();

            while (bitMD > input.EndMD_m + 1e-9)
            {
                double nextMD = Math.Max(input.EndMD_m, bitMD - step);
                double dL     = bitMD - nextMD;
                double oldBit = bitMD;

                // BEFORE carve
                double Pann_bit = ann.PressureAtBit_kPa(sabp_kPa, oldBit);
                double Pstr_bit = str.PressureAtBit_kPa(0.0,      oldBit);
                double dP = Pstr_bit - Pann_bit;

                // Optional swab assist for crack decision
                if (input.UseSwabAssistOnCrack && dP < crack_kPa)
                {
                    var layersForSwab = ann.DebugLayers.Select(dl => new Layer
                    {
                        Rho_kgpm3 = dl.Rho,
                        TopMD_m   = dl.TopMD,
                        BottomMD_m= dl.BottomMD
                    }).ToList();

                    if (layersForSwab.Count > 0)
                    {
                        var est = swab.EstimateFromLayers_PowerLaw(
                            layersForSwab, input.SwabTheta600, input.SwabTheta300,
                            hoistSpeed_mpermin: Math.Max(0.1, input.HoistSpeed_m_per_min),
                            eccentricityFactor: Math.Max(1.0, input.SwabEccentricity),
                            step_m: Math.Max(0.5, input.SwabStep_m),
                            geom: geom, traj: null, sabpSafety: 1.0);
                        double swabAssist_kPa = Math.Max(0.0, est.TotalSwab_kPa) * input.SwabAssistFraction;
                        dP = Pstr_bit - (Pann_bit - swabAssist_kPa);
                    }
                }

                // Hysteresis
                if (floatClosed) { if (dP >= crack_kPa) floatClosed = false; }
                else             { if (dP <= reseat_kPa) floatClosed = true; }

                // --- Pocket first ---
                double lenA=0, vA=0, mA=0; // annulus fed to pocket
                double lenS=0, vS=0, mS=0; // string fed to pocket

                if (!floatClosed)
                {
                    (lenS, mS, vS) = NumericalTripModelService.StackOps.TakeBottomMassByLen(str,  sideAnnulus:false, lenReq:dL, geom:geom);
                    (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(ann, sideAnnulus:true,  lenReq:dL, geom:geom);
                    double vSteel = geom.SteelArea_m2(oldBit) * dL;
                    double rhoA   = vA > 1e-12 ? (mA / vA) : input.BaseMudDensity_kgpm3;
                    mA += rhoA * vSteel; vA += vSteel;
                }
                else
                {
                    (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(ann, sideAnnulus:true, lenReq:dL, geom:geom);
                    double vSteel = geom.VolumeOfStringOD_m3(oldBit - dL, oldBit);
                    double rhoA   = vA > 1e-12 ? (mA / vA) : input.BaseMudDensity_kgpm3;
                    mA += rhoA * vSteel; vA += vSteel;
                }

                double lenPocket = (!floatClosed) ? Math.Min(lenA, lenS) : lenA;
                double mPocket   = mA + mS;
                double vPocket   = vA + vS;
                double rhoMix    = (vPocket > 1e-12) ? (mPocket / vPocket) : input.BaseMudDensity_kgpm3;

                // Re-anchor stacks
                bitMD = nextMD;
                ann.AdjustBit(bitMD);
                if (floatClosed) str.ShrinkFromTop(dL, bitMD);
                else             str.AdjustBit(bitMD);

                ann.EnsureInvariants(bitMD);
                str.EnsureInvariants(bitMD);

                AddPocketBelowBit(pocket, bitMD, rhoMix, lenPocket);

                // --- Cross-flow pulse ---
                double need_m3 = floatClosed ? geom.VolumeOfStringOD_m3(0, dL)
                                             : geom.SteelArea_m2(bitMD) * dL;

                double dt_s = dL / Math.Max(1e-6, input.HoistSpeed_m_per_min / 60.0);
                double dumpLen_m=0, dumpVol_m3=0;
                bool pulsed = DumpAcrossFloatForStep(
                    str, ann, bitMD, sabp_kPa,
                    crack_kPa, reseat_kPa,
                    input.HoistSpeed_m_per_min, dt_s,
                    input.BitDischargeCoeff, input.BitFlowArea_m2,
                    tvdOfMd, geom,
                    ref need_m3, input.MaxDumpFracPerStep,
                    out dumpLen_m, out dumpVol_m3);

                score.TotalDump_m3 += Math.Max(0.0, dumpVol_m3);

                // --- Backfill after pulse ---
                double usedKill = 0.0, usedBase = 0.0;
                if (need_m3 > 1e-12)
                {
                    // Use remaining fixed kill volume first (unless policy says stay on kill only)
                    double useKill = Math.Min(need_m3, backfillRemaining);
                    if (!input.SwitchToBaseAfterFixed) useKill = need_m3; // all kill if not switching

                    if (useKill > 1e-12)
                    {
                        ann.AddBackfillFromSurface(input.BackfillDensity_kgpm3, useKill, bitMD);
                        ann.EnsureInvariants(bitMD);
                        backfillRemaining -= useKill;
                        need_m3 -= useKill;
                        usedKill = useKill;
                    }

                    // If policy is to switch after fixed kill volume, use base for the remainder
                    if (need_m3 > 1e-12 && input.SwitchToBaseAfterFixed)
                    {
                        ann.AddBackfillFromSurface(input.BaseMudDensity_kgpm3, need_m3, bitMD);
                        ann.EnsureInvariants(bitMD);
                        usedBase = need_m3;
                        need_m3 = 0.0;
                    }
                }

                double topped = usedKill + usedBase;
                score.TotalTopUp_m3 += topped;
                if (floatClosed) score.TotalWetFill_m3 += topped;

                // --- SABP + ESD snapshot (TD-anchored, include pocket below bit) ---
                double targetP_TD_kPa = input.TargetESDAtBit_kgpm3 * G * tdTvd / 1000.0; // rename setter clarifies TD

                var rowsAnn = SnapshotStackAboveBit(ann,  bitMD, tvdOfMd, geom);
                var rowsPok = SnapshotPocketBelowBit(pocket, bitMD, tvdOfMd);
                var totalsAnn = Sum(rowsAnn);
                var totalsPok = Sum(rowsPok);

                double newSabp = Math.Max(0.0, targetP_TD_kPa - (totalsAnn.DeltaP_kPa + totalsPok.DeltaP_kPa));
                sabp_kPa = input.HoldSABPOpen ? 0.0 : newSabp;

                double esdTD = (totalsAnn.DeltaP_kPa + totalsPok.DeltaP_kPa + sabp_kPa) / 0.00981 / tdTvd;

                score.SumSabp_kPa += sabp_kPa;
                if (sabp_kPa > score.MaxSabp_kPa) score.MaxSabp_kPa = sabp_kPa;
                score.Nsteps++;
                score.FinalESD_TD_kgpm3 = esdTD;
            }

            // finalize
            if (score.Nsteps > 0) score.SumSabp_kPa /= score.Nsteps;
            return score;
        }
        #endregion

        #region Local helpers (no dependency on NumericalTripModelService internals)
        // ===== Equalize across the bit once (STRING only) =====
        private static void EqualizeAcrossBitOnce_StringOnly(
            NumericalTripModelService.Stack str,
            NumericalTripModelService.Stack ann,
            ref double sabp_kPa,
            double bitMD,
            double slugVolume_m3,
            IGeometryService geom)
        {
            double Pstr = str.PressureAtBit_kPa(0.0, bitMD);
            double Pann = ann.PressureAtBit_kPa(sabp_kPa, bitMD);
            double pitGain = (Pann <= EPS) ? 0.0 : (Pstr / Pann - 1.0) * Math.Max(0.0, slugVolume_m3);

            double slugRho = str.DebugLayers.Count == 0 ? 0.0 : str.DebugLayers.Max(x => x.Rho);
            double baseRho = str.DebugLayers.Count == 0 ? 0.0 : str.DebugLayers.Min(x => x.Rho);
            RestructureStringForPitGain_StringOnly(str, bitMD, pitGain, slugRho, baseRho, geom);
        }

        internal static void ApplyMeasuredEqualizationPitGain_StringOnly(
            NumericalTripModelService.Stack stringStack,
            double bitMD,
            double measuredPitGain_m3,
            double slugRho_kgpm3,
            double baseRho_kgpm3,
            IGeometryService geom)
        {
            if (measuredPitGain_m3 <= EPS) return;
            RestructureStringForPitGain_StringOnly(stringStack, bitMD, measuredPitGain_m3, slugRho_kgpm3, baseRho_kgpm3, geom);
        }

        private static void RestructureStringForPitGain_StringOnly(
            NumericalTripModelService.Stack stringStack,
            double bitMD,
            double pitGainVolume_m3,
            double slugRho_kgpm3,
            double baseRho_kgpm3,
            IGeometryService geom)
        {
            if (pitGainVolume_m3 <= EPS) return;
            var layers = stringStack.DebugLayers;
            if (layers.Count == 0) return;

            double airLenTop_m = geom.LengthForStringVolume_m(Math.Max(0.0, layers[0].TopMD), pitGainVolume_m3);
            if (airLenTop_m <= EPS) return;

            var (slugTop, slugBot, found) = FindSlugSpan(layers, slugRho_kgpm3);
            double slugLen = found ? Math.Max(0.0, slugBot - slugTop) : 0.0;

            double airTop = 0.0;
            double airBot = Math.Min(bitMD, airLenTop_m);

            double sTop2 = Math.Max(airBot, slugTop + airLenTop_m);
            double sBot2 = sTop2 + slugLen;

            if (sBot2 > bitMD - EPS && slugLen > EPS)
            {
                sBot2 = bitMD;
                sTop2 = Math.Max(airBot, sBot2 - slugLen);
            }

            layers.Clear();
            if (airBot - airTop > EPS) layers.Add(new NumericalTripModelService.Layer { Rho = RhoAir_kgpm3, TopMD = airTop, BottomMD = airBot });
            if (sTop2 - airBot > EPS)  layers.Add(new NumericalTripModelService.Layer { Rho = baseRho_kgpm3, TopMD = airBot, BottomMD = sTop2 });
            if (slugLen > EPS)         layers.Add(new NumericalTripModelService.Layer { Rho = slugRho_kgpm3, TopMD = sTop2, BottomMD = sTop2 + slugLen });
            double afterTop = (slugLen > EPS) ? (sTop2 + slugLen) : airBot;
            if (bitMD - afterTop > EPS)
                layers.Add(new NumericalTripModelService.Layer { Rho = baseRho_kgpm3, TopMD = afterTop, BottomMD = bitMD });
        }

        private static (double top, double bottom, bool found) FindSlugSpan(List<NumericalTripModelService.Layer> layers, double slugRho, double tol = 1e-3)
        {
            double? t = null, b = null;
            foreach (var L in layers)
            {
                bool isSlug = Math.Abs(L.Rho - slugRho) < tol;
                if (isSlug)
                {
                    if (t == null) t = L.TopMD;
                    b = L.BottomMD;
                }
                else if (t != null) break;
            }
            return (t ?? 0.0, b ?? 0.0, t.HasValue && b.HasValue && b.Value > (t.Value + EPS));
        }

        // ===== Pocket =====
        private static void AddPocketBelowBit(List<NumericalTripModelService.Layer> pocket, double bitMD, double rho, double len)
        {
            if (len <= 1e-9) return;
            double top = bitMD, bot = bitMD + len;
            if (pocket.Count > 0)
            {
                var last = pocket[^1];
                if (Math.Abs(last.Rho - rho) < 1e-6 && Math.Abs(last.BottomMD - top) < 1e-9)
                {
                    last.BottomMD = bot; pocket[^1] = last; return;
                }
            }
            pocket.Add(new NumericalTripModelService.Layer { Rho = rho, TopMD = top, BottomMD = bot });
        }

        // ===== Pulse across float =====
        private static bool DumpAcrossFloatForStep(
            NumericalTripModelService.Stack stringStack,
            NumericalTripModelService.Stack annulusStack,
            double bitMD, double sabp_kPa,
            double crack_kPa, double reseat_kPa,
            double hoist_m_per_min, double dt_s,
            double Cd, double A_bit_m2,
            Func<double,double> tvdOfMd, IGeometryService geom,
            ref double need_m3, double maxFracAvail,
            out double dumpLen_m, out double dumpVol_m3)
        {
            dumpLen_m = 0; dumpVol_m3 = 0;

            // Current differential
            double Pann_bit = annulusStack.PressureAtBit_kPa(sabp_kPa, bitMD);
            double Pstr_bit = stringStack.PressureAtBit_kPa(0.0,      bitMD);
            double dP = Pstr_bit - Pann_bit; // kPa
            if (dP < crack_kPa - 1e-6) return false;

            // Near-bit layers
            var sLs = stringStack.DebugLayers;
            var aLs = annulusStack.DebugLayers;
            int sIdx = sLs.FindIndex(L => L.BottomMD > bitMD - 1e-9 && L.TopMD < bitMD + 1e-9);
            int aIdx = aLs.FindIndex(L => L.BottomMD > bitMD - 1e-9 && L.TopMD < bitMD + 1e-9);
            if (sIdx < 0 || aIdx < 0) return false;

            double rhoSlug = sLs[sIdx].Rho;
            double rhoAnn  = aLs[aIdx].Rho;
            if (rhoSlug <= rhoAnn + 1e-6) return false; // nothing to gain

            // Effective orifice flow
            double dP_Pa = Math.Max(0.0, dP) * 1000.0;
            double rhoOrif = 0.5 * (rhoSlug + rhoAnn);
            double q_m3s = Cd * A_bit_m2 * Math.Sqrt(2.0 * dP_Pa / Math.Max(1.0, rhoOrif));
            if (q_m3s <= 1e-10) return false;

            // Local areas from geometry
            double A_str = ApproxStringArea_m2(geom, bitMD);

            // Flow-limited length in this step
            double L_flow = (q_m3s * dt_s) / Math.Max(1e-8, A_str);
            if (L_flow <= 1e-3) return false;

            // Available heavy length contiguous above the bit (may span multiple layers)
            double availLen = 0.0;
            double cursorTop = bitMD;
            for (int i = sIdx; i >= 0; i--)
            {
                var L = sLs[i];
                if (L.Rho <= rhoAnn + 1e-6) break; // stop when we hit non-heavier fluid
                double segTop = Math.Max(0.0, L.TopMD);
                double segBot = Math.Min(cursorTop, L.BottomMD);
                if (segBot > segTop) availLen += (segBot - segTop);
                cursorTop = segTop;
                if (cursorTop <= 0.0 + 1e-9) break;
            }
            if (availLen <= 1e-6) return false;

            double dTVD_per_m = Math.Max(1e-4, tvdOfMd(bitMD) - tvdOfMd(Math.Max(0.0, bitMD - 1.0)));
            double neededDrop_kPa = Math.Max(0.0, dP - reseat_kPa);
            double h_needed_m = (neededDrop_kPa * 1000.0) / Math.Max(1.0, (rhoSlug - rhoAnn) * G);
            double L_hydro = h_needed_m / dTVD_per_m;

            double L_avail = Math.Max(1e-3, availLen * Math.Clamp(maxFracAvail, 0.05, 1.0));
            double L_dump  = Math.Max(0.0, Math.Min(L_flow, Math.Min(L_avail, L_hydro)));
            if (L_dump <= 1e-3) return false;

            var take = NumericalTripModelService.StackOps.TakeBottomMassByLen(stringStack, sideAnnulus:false, lenReq:L_dump, geom:geom);
            if (take.len <= 1e-6) return false;

            double fromMD = bitMD - take.len;
            NumericalTripModelService.StackOps.SplitAt(annulusStack, fromMD);
            NumericalTripModelService.StackOps.SplitAt(annulusStack, bitMD);
            NumericalTripModelService.StackOps.PaintInterval(annulusStack, fromMD, bitMD, rhoSlug);
            annulusStack.EnsureInvariants(bitMD);
            // Re-anchor string bottom at the bit after removing a near-bit band.
            // Important: do NOT call EnsureInvariants on the string here; we want to preserve
            // the "air growth" at the top rather than stretching layers back to MD=0.
            stringStack.AdjustBit(bitMD);

            dumpLen_m  = take.len;
            dumpVol_m3 = take.vol;
            
            stringStack.AddAirFromSurface(dumpVol_m3, bitMD, geom);

            // Pulse pushes fluid up → reduce surface top-up requirement
            need_m3 -= take.vol;
            return true;
        }

        private static double ApproxAnnulusArea_m2(IGeometryService geom, double md)
        {
            double a = Math.Max(0, md - 0.5), b = md;
            double v = geom.VolumeInAnnulus_m3(a, b);
            double L = Math.Max(1e-3, b - a);
            return Math.Max(1e-6, v / L);
        }
        private static double ApproxStringArea_m2(IGeometryService geom, double md)
        {
            double a = Math.Max(0, md - 0.5), b = md;
            double v = geom.VolumeInString_m3(a, b);
            double L = Math.Max(1e-3, b - a);
            return Math.Max(1e-6, v / L);
        }

        // ===== Snapshots (for UI grids) =====
        private static List<LayerRow> SnapshotPocketBelowBit(List<NumericalTripModelService.Layer> pocket, double bitMD, Func<double,double> tvdOfMd)
        {
            var rows = new List<LayerRow>(pocket.Count);
            foreach (var L in pocket)
            {
                if (L.BottomMD <= bitMD + 1e-9) continue;
                double a = Math.Max(L.TopMD, bitMD);
                double b = L.BottomMD;
                if (b - a <= 1e-9) continue;

                double tvdTop = tvdOfMd(a);
                double tvdBot = tvdOfMd(b);
                double dTvd   = Math.Max(0.0, tvdBot - tvdTop);
                double dPkPa  = L.Rho * G * dTvd / 1000.0;

                rows.Add(new LayerRow
                {
                    Side = "Pocket",
                    TopMD = a,
                    BottomMD = b,
                    TopTVD = tvdTop,
                    BottomTVD = tvdBot,
                    Rho_kgpm3 = L.Rho,
                    DeltaHydroStaticPressure_kPa = dPkPa,
                });
            }
            return rows;
        }

        private static List<LayerRow> SnapshotStackAboveBit(
            NumericalTripModelService.Stack stack,
            double bitMD,
            Func<double,double> tvdOfMd,
            IGeometryService geom)
        {
            var layers = stack.DebugLayers;
            var rows   = new List<LayerRow>(layers.Count);
            string sideLabel = stack.Side == NumericalTripModelService.Side.Annulus ? "Annulus" : "String";

            foreach (var L in layers)
            {
                double segTop = Math.Max(0.0, L.TopMD);
                double segBot = Math.Min(bitMD, L.BottomMD);
                if (segBot - segTop <= 1e-9) continue;

                double tvdTop = tvdOfMd(segTop);
                double tvdBot = tvdOfMd(segBot);
                double dTvd   = Math.Max(0.0, tvdBot - tvdTop);
                double dPkPa  = L.Rho * G * dTvd / 1000.0;

                double vol = sideLabel == "Annulus"
                    ? geom.VolumeInAnnulus_m3(segTop, segBot)
                    : geom.VolumeInString_m3(segTop, segBot);

                rows.Add(new LayerRow
                {
                    Side = sideLabel,
                    TopMD = segTop,
                    BottomMD = segBot,
                    TopTVD = tvdTop,
                    BottomTVD = tvdBot,
                    Rho_kgpm3 = L.Rho,
                    DeltaHydroStaticPressure_kPa = dPkPa,
                    Volume_m3 = vol,
                });
            }
            return rows;
        }
        
        private static Input CopyWithDensities(Input src, double slug, double kill)
        {
            return new Input
            {
                TvdOfMd = src.TvdOfMd,
                StartBitMD_m = src.StartBitMD_m,
                EndMD_m = src.EndMD_m,
                ShoeTvd_m = src.ShoeTvd_m,

                BaseMudDensity_kgpm3 = src.BaseMudDensity_kgpm3,

                SlugDensity_kgpm3 = slug,
                SlugPlaceAtMD_m = src.SlugPlaceAtMD_m,
                SlugTotalVolume_m3 = src.SlugTotalVolume_m3,

                BackfillDensity_kgpm3 = kill,
                FixedBackfillVolume_m3 = src.FixedBackfillVolume_m3,
                SwitchToBaseAfterFixed = src.SwitchToBaseAfterFixed,

                TargetESDAtBit_kgpm3 = src.TargetESDAtBit_kgpm3,
                InitialSABP_kPa = src.InitialSABP_kPa,

                Step_m = src.Step_m,
                HoistSpeed_m_per_min = src.HoistSpeed_m_per_min,

                CrackFloatPressure_kPa = src.CrackFloatPressure_kPa,
                ReseatFloatPressure_kPa = src.ReseatFloatPressure_kPa,
                BitFlowArea_m2 = src.BitFlowArea_m2,
                BitDischargeCoeff = src.BitDischargeCoeff,
                MaxDumpFracPerStep = src.MaxDumpFracPerStep,

                SkipSlugEqualizationInSimulation = src.SkipSlugEqualizationInSimulation,
                MeasuredPitGainAtStart_m3 = src.MeasuredPitGainAtStart_m3,

                HoldSABPOpen = src.HoldSABPOpen,

                UseSwabAssistOnCrack = src.UseSwabAssistOnCrack,
                SwabTheta600 = src.SwabTheta600,
                SwabTheta300 = src.SwabTheta300,
                SwabEccentricity = src.SwabEccentricity,
                SwabStep_m = src.SwabStep_m,
                SwabAssistFraction = src.SwabAssistFraction
            };
        }

        private static NumericalTripModelService.LayerTotals Sum(IEnumerable<LayerRow> rows)
        {
            double tvd=0, dP=0; int count=0;
            foreach (var r in rows)
            {
                tvd += Math.Max(0.0, r.BottomTVD - r.TopTVD);
                dP  += r.DeltaHydroStaticPressure_kPa;
                count++;
            }
            return new NumericalTripModelService.LayerTotals(count, tvd, dP);
        }

        private static string F0(double x) => x.ToString("F0");
        private static string F1(double x) => x.ToString("F1");
        private static string F2(double x) => x.ToString("F2");
        private static string F3(double x) => x.ToString("F3");
        #endregion
    }
}

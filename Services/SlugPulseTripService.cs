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
            public double BackfillDensity_kgpm3    { get; set; }
            public double FixedBackfillVolume_m3   { get; init; }
            public bool   SwitchToBaseAfterFixed   { get; init; } = true;

            // Target control
            public required double TargetESDAtBit_kgpm3 { get; init; }
            public double InitialSABP_kPa { get; init; } = 0.0;

            // Step / hoist
            public double Step_m               { get; set; } = 10.0;
            public double HoistSpeed_m_per_min{ get; init; } = 10.0; // affects step time for pulse

            // Float behavior (hysteresis) & nozzle model
            public required double CrackFloatPressure_kPa { get; init; }
            public double? ReseatFloatPressure_kPa        { get; init; } // default 0.6×crack
            public double BitFlowArea_m2      { get; init; } = 2.5e-4;  // ~0.56 in^2 equiv
            public double BitDischargeCoeff   { get; init; } = 0.62;    // orifice Cd
            public double MaxDumpFracPerStep  { get; init; } = 0.5;     // don't empty string in one go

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

            // Performance / diagnostics controls
            public bool   EmitSnapshots      { get; set; } = true; // set false to avoid per-step LayerRow allocations
            public bool   EmitDebugKVs       { get; set; } = true; // set false to skip DebugKV strings in TripStep
            public int    SwabEveryNSteps    { get; set; } = 1;    // 1=every step, N=every Nth, 0=disable swab calc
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

            int stepIndex = 0;
            double lastSwab_kPa = 0.0;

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
                        double swabAssist_kPa = Math.Max(0.0, est.TotalSwab_kPa) * Math.Clamp(input.SwabAssistFraction, 0.0, 1.0);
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
                List<LayerRow> rowsPocket = null, rowsAnnulus = null, rowsString = null;
                NumericalTripModelService.LayerTotals totalsPocket, totalsAnnulus, totalsString;

                if (input.EmitSnapshots)
                {
                    rowsPocket  = SnapshotPocketBelowBit(pocket, bitMD, tvdOfMd);
                    rowsAnnulus = SnapshotStackAboveBit(ann,  bitMD, tvdOfMd, geom);
                    rowsString  = SnapshotStackAboveBit(str,  bitMD, tvdOfMd, geom);

                    totalsPocket  = Sum(rowsPocket);
                    totalsAnnulus = Sum(rowsAnnulus);
                    totalsString  = Sum(rowsString);
                }
                else
                {
                    totalsPocket  = TotalsPocketBelowBitFast(pocket, bitMD, tvdOfMd);
                    totalsAnnulus = TotalsAnnulusAboveBitFast(ann, bitMD, tvdOfMd, geom);
                    totalsString  = TotalsStringAboveBitFast(str, bitMD, tvdOfMd, geom);
                }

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
                    bool hasAnnulus = input.EmitSnapshots ? (rowsAnnulus != null && rowsAnnulus.Count > 0)
                                                          : (ann.DebugLayers.Count > 0);

                    if (hasAnnulus)
                    {
                        if (input.SwabEveryNSteps > 0 && (stepIndex % input.SwabEveryNSteps == 0))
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
                                lastSwab_kPa = Math.Max(0.0, est.RecommendedSABP_kPa);
                            }
                        }
                        swab_kPa = (input.SwabEveryNSteps == 0) ? 0.0 : lastSwab_kPa;
                        sabpDyn_kPa = Math.Max(0.0, sabp_kPa + swab_kPa);
                    }
                }

                double bitTvd = tvdOfMd(bitMD);
                double esdTD  = (totalsPocket.DeltaP_kPa + totalsAnnulus.DeltaP_kPa + sabp_kPa) / 0.00981 / tdTvd;
                double esdBit = bitTvd > 1e-9 ? (totalsAnnulus.DeltaP_kPa + sabp_kPa) / 0.00981 / bitTvd : 0.0;
                esdBit = Math.Max(0.0, esdBit);

                // ---- Record
                List<DebugKV> kvs = null;
                if (input.EmitDebugKVs)
                {
                    kvs = new List<DebugKV>
                    {
                        new() { Key = "MD step", Value = $"{F0(oldBit)} → {F0(bitMD)} (dL={F1(dL)} m)" },
                        new() { Key = "Float closed", Value = $"{floatClosed}" },
                        new() { Key = "dP across float", Value = $"{F0(dP)} kPa (crack={F0(crack_kPa)}, reseat={F0(reseat_kPa)})" },
                        new() { Key = "Pocket len / ρmix", Value = $"{F1(lenPocket)} m / {F1(rhoMix)} kg/m³" },
                        new() { Key = "Pulse dump len/vol", Value = $"{F2(dumpLen_m)} m / {F3(dumpVol_m3)} m³" },
                        new() { Key = "Backfill: kill/base", Value = $"{F3(usedKill_m3)} / {F3(usedBase_m3)} m³" },
                        new() { Key = "Backfill remaining", Value = $"{F3(backfillRemaining)} m³" },
                    };
                }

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

                    Details = kvs ?? [],
                    LayersPocket = rowsPocket ?? new List<LayerRow>(0),
                    LayersAnnulus = rowsAnnulus ?? new List<LayerRow>(0),
                    LayersString = rowsString ?? new List<LayerRow>(0),
                    TotalsPocket = totalsPocket,
                    TotalsAnnulus = totalsAnnulus,
                    TotalsString = totalsString,

                    SwabDropToBit_kPa = swab_kPa,
                    SABP_Dynamic_kPa  = sabpDyn_kPa,
                };

                results.Add(stepOut);
                stepIndex++;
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
            // - Prefer larger string-to-annulus dump (slug pulse)
            // - Penalize large surface top-up, especially wet-pipe top-up
            // - Penalize deviation from target ESD and high SABP
            // - NEW: penalize non-zero end-of-well SABP explicitly
            // - NEW: encourage a sensible gap between slug and kill densities
            // - NEW: slight reward for heavier slug (relative to base)
            public double W_Dump_m3         { get; init; } = 1.0;
            public double W_Topup_m3        { get; init; } = 1.0;
            public double W_WetFill_m3      { get; init; } = 1.5;
            public double W_SABP_kPa        { get; init; } = 0.02;    // per kPa (average SABP over run)
            public double W_ESD_kgpm3       { get; init; } = 500.0;   // per (kg/m3)^2 (outside tolerance)
            public double W_EndSABP_kPa     { get; init; } = 0.5;     // per kPa at end of well (pulls to 0)
            public double MinSlugKillGap_kgpm3 { get; init; } = 50.0; // require slug - kill >= gap
            public double W_GapPenalty      { get; init; } = 0.5;     // per kg/m3 short of the desired gap
            public double W_SlugHeaviness   { get; init; } = 0.02;    // reward per kg/m3 above base mud

            // Refinement pass around the best coarse result
            public double RefineWindow_kgpm3 { get; init; } = 15.0;   // +/- window around coarse best
            public double RefineStep_kgpm3   { get; init; } = 1.0;    // fine step (set <= coarse step to enable)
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
            double EndSABP_kPa,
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
            double bestDump  = 0, bestTopUp = 0, bestWet = 0, bestAvgSabp = 0, bestMaxSabp = 0, bestEcd = 0, bestEndSabp = 0;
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

                    // Deviations & preferences
                    double esdErr = s.FinalESD_TD_kgpm3 - trial.TargetESDAtBit_kgpm3;

                    // Soften penalty inside tolerance band
                    double esdPenalty = Math.Max(0.0, Math.Abs(esdErr) - opt.TargetESD_Tol_kgpm3);

                    // Encourage a reasonable difference between slug and kill densities
                    double gapShort = Math.Max(0.0, opt.MinSlugKillGap_kgpm3 - (slug - kill));

                    // Slight reward for heavier slug relative to base mud
                    double slugHeaviness = Math.Max(0.0, slug - opt.BaseRun.BaseMudDensity_kgpm3);

                    double score =
                        + opt.W_Dump_m3       * s.TotalDump_m3
                        - opt.W_Topup_m3      * s.TotalTopUp_m3
                        - opt.W_WetFill_m3    * s.TotalWetFill_m3
                        - opt.W_SABP_kPa      * s.SumSabp_kPa       // (average SABP)
                        - opt.W_ESD_kgpm3     * esdPenalty * esdPenalty
                        - opt.W_EndSABP_kPa   * Math.Abs(s.EndSABP_kPa)
                        - opt.W_GapPenalty    * gapShort
                        + opt.W_SlugHeaviness * slugHeaviness;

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
                        bestEndSabp = s.EndSABP_kPa;
                    }
                }
            }
            
            // ----- Optional refinement pass around the coarse best -----
            if (opt.RefineStep_kgpm3 > 0 &&
                (opt.RefineStep_kgpm3 < Math.Max(opt.SlugStep_kgpm3, opt.KillStep_kgpm3)))
            {
                double sLo = Math.Max(opt.SlugMin_kgpm3, bestSlug - opt.RefineWindow_kgpm3);
                double sHi = Math.Min(opt.SlugMax_kgpm3, bestSlug + opt.RefineWindow_kgpm3);
                double kLo = Math.Max(opt.KillMin_kgpm3, bestKill - opt.RefineWindow_kgpm3);
                double kHi = Math.Min(opt.KillMax_kgpm3, bestKill + opt.RefineWindow_kgpm3);

                for (double slug = sLo; slug <= sHi + 1e-9; slug += Math.Max(0.5, opt.RefineStep_kgpm3))
                {
                    for (double kill = kLo; kill <= kHi + 1e-9; kill += Math.Max(0.5, opt.RefineStep_kgpm3))
                    {
                        var trial = CopyWithDensities(opt.BaseRun, slug, kill);
                        var s = EvaluateForScore(trial, geom, swab);
                        evals++;

                        double esdErr = s.FinalESD_TD_kgpm3 - trial.TargetESDAtBit_kgpm3;
                        double esdPenalty = Math.Max(0.0, Math.Abs(esdErr) - opt.TargetESD_Tol_kgpm3);
                        double gapShort = Math.Max(0.0, opt.MinSlugKillGap_kgpm3 - (slug - kill));
                        double slugHeaviness = Math.Max(0.0, slug - opt.BaseRun.BaseMudDensity_kgpm3);

                        double score =
                            + opt.W_Dump_m3       * s.TotalDump_m3
                            - opt.W_Topup_m3      * s.TotalTopUp_m3
                            - opt.W_WetFill_m3    * s.TotalWetFill_m3
                            - opt.W_SABP_kPa      * s.SumSabp_kPa
                            - opt.W_ESD_kgpm3     * esdPenalty * esdPenalty
                            - opt.W_EndSABP_kPa   * Math.Abs(s.EndSABP_kPa)
                            - opt.W_GapPenalty    * gapShort
                            + opt.W_SlugHeaviness * slugHeaviness;

                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestSlug  = slug;
                            bestKill  = kill;
                            bestDump  = s.TotalDump_m3;
                            bestTopUp = s.TotalTopUp_m3;
                            bestWet   = s.TotalWetFill_m3;
                            bestAvgSabp = s.SumSabp_kPa;  // average SABP
                            bestMaxSabp = s.MaxSabp_kPa;
                            bestEcd     = s.FinalESD_TD_kgpm3;
                            bestEndSabp = s.EndSABP_kPa;
                        }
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
                EndSABP_kPa: bestEndSabp,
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
            public double SumSabp_kPa;     // averaged after loop
            public double MaxSabp_kPa;
            public double EndSABP_kPa;     // SABP on final step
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
                        double swabAssist_kPa = Math.Max(0.0, est.TotalSwab_kPa) * Math.Clamp(input.SwabAssistFraction, 0.0, 1.0);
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

                var totalsAnn = TotalsAnnulusAboveBitFast(ann, bitMD, tvdOfMd, geom);
                var totalsPok = TotalsPocketBelowBitFast(pocket, bitMD, tvdOfMd);

                double newSabp = Math.Max(0.0, targetP_TD_kPa - (totalsAnn.DeltaP_kPa + totalsPok.DeltaP_kPa));
                sabp_kPa = input.HoldSABPOpen ? 0.0 : newSabp;

                double esdTD = (totalsAnn.DeltaP_kPa + totalsPok.DeltaP_kPa + sabp_kPa) / 0.00981 / tdTvd;

                score.SumSabp_kPa += sabp_kPa;
                if (sabp_kPa > score.MaxSabp_kPa) score.MaxSabp_kPa = sabp_kPa;
                score.Nsteps++;
                score.FinalESD_TD_kgpm3 = esdTD;
            }

            // finalize
            score.EndSABP_kPa = sabp_kPa;
            if (score.Nsteps > 0) score.SumSabp_kPa /= score.Nsteps;
            return score;
        }
        #endregion

        #region Local helpers (no dependency on NumericalTripModelService internals)
        private static NumericalTripModelService.LayerTotals TotalsAnnulusAboveBitFast(
            NumericalTripModelService.Stack ann,
            double bitMD,
            Func<double,double> tvdOfMd,
            IGeometryService geom)
        {
            double tvd = 0.0, dP = 0.0; int count = 0;
            var Ls = ann.DebugLayers;
            for (int i = 0; i < Ls.Count; i++)
            {
                var L = Ls[i];
                double segTop = Math.Max(0.0, L.TopMD);
                double segBot = Math.Min(bitMD, L.BottomMD);
                if (segBot <= segTop + 1e-9) continue;
                double tvdTop = tvdOfMd(segTop), tvdBot = tvdOfMd(segBot), dTvd = Math.Max(0.0, tvdBot - tvdTop);
                tvd += dTvd; dP += L.Rho * G * dTvd / 1000.0; count++;
            }
            return new NumericalTripModelService.LayerTotals(count, tvd, dP);
        }

        private static NumericalTripModelService.LayerTotals TotalsStringAboveBitFast(
            NumericalTripModelService.Stack str,
            double bitMD,
            Func<double,double> tvdOfMd,
            IGeometryService geom)
        {
            double tvd = 0.0, dP = 0.0; int count = 0;
            var Ls = str.DebugLayers;
            for (int i = 0; i < Ls.Count; i++)
            {
                var L = Ls[i];
                double segTop = Math.Max(0.0, L.TopMD);
                double segBot = Math.Min(bitMD, L.BottomMD);
                if (segBot <= segTop + 1e-9) continue;
                double tvdTop = tvdOfMd(segTop), tvdBot = tvdOfMd(segBot), dTvd = Math.Max(0.0, tvdBot - tvdTop);
                tvd += dTvd; dP += L.Rho * G * dTvd / 1000.0; count++;
            }
            return new NumericalTripModelService.LayerTotals(count, tvd, dP);
        }

        private static NumericalTripModelService.LayerTotals TotalsPocketBelowBitFast(
            List<NumericalTripModelService.Layer> pocket,
            double bitMD,
            Func<double,double> tvdOfMd)
        {
            double tvd = 0.0, dP = 0.0; int count = 0;
            for (int i = 0; i < pocket.Count; i++)
            {
                var L = pocket[i];
                if (L.BottomMD <= bitMD + 1e-9) continue;
                double a = Math.Max(L.TopMD, bitMD), b = L.BottomMD; if (b <= a + 1e-9) continue;
                double tvdTop = tvdOfMd(a), tvdBot = tvdOfMd(b), dTvd = Math.Max(0.0, tvdBot - tvdTop);
                tvd += dTvd; dP += L.Rho * G * dTvd / 1000.0; count++;
            }
            return new NumericalTripModelService.LayerTotals(count, tvd, dP);
        }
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

            // --- Simple volume-based transfer (pit-gain style) ---
            // We know how much annulus volume we'd like to satisfy this step (need_m3).
            // Move as much heavy string fluid as available near the bit, up to that volume.

            // Local cross-sectional areas at the bit (used only for MD↔volume conversion).
            double A_str = ApproxStringArea_m2(geom, bitMD);
            double A_ann = ApproxAnnulusArea_m2(geom, bitMD);

            // Available contiguous heavy length directly above the bit in the string.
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
            if (availLen <= 1e-9) return false;

            // Max volume we can source from the heavy band near the bit (more accurate than A_str*len if geometry varies).
            double availVol_str = geom.VolumeInString_m3(Math.Max(0.0, bitMD - availLen), bitMD);

            // Target volume to move from string to annulus is whatever we still "need" this step, capped by availability.
            double targetVol_m3 = Math.Max(0.0, Math.Min(need_m3, availVol_str));
            if (targetVol_m3 <= 1e-12) return false;

            // Convert target volume to an MD length to remove from the string near the bit.
            // Use local area as an efficient approximation (exact length is refined by TakeBottomMassByLen).
            double L_str_req = targetVol_m3 / Math.Max(1e-8, A_str);
            L_str_req = Math.Min(L_str_req, availLen);

            // Actually remove that band from the string (returns the precise volume removed).
            var take = NumericalTripModelService.StackOps.TakeBottomMassByLen(stringStack, sideAnnulus:false, lenReq:L_str_req, geom:geom);
            if (take.len <= 1e-9 || take.vol <= 1e-12) return false;

            // The exact volume we pulled from the string is what we will paint into the annulus.
            double movedVol_m3 = take.vol;

            // Convert that volume to an MD interval in the annulus at the bit.
            double L_ann = movedVol_m3 / Math.Max(1e-8, A_ann);
            double annFromMD = Math.Max(0.0, bitMD - L_ann);

            NumericalTripModelService.StackOps.SplitAt(annulusStack, annFromMD);
            NumericalTripModelService.StackOps.SplitAt(annulusStack, bitMD);
            NumericalTripModelService.StackOps.PaintInterval(annulusStack, annFromMD, bitMD, rhoSlug);
            annulusStack.EnsureInvariants(bitMD);

            // Re-anchor string bottom at the bit after removing a near-bit band.
            // Important: do NOT call EnsureInvariants on the string here; we want to preserve
            // the "air growth" at the top rather than stretching layers back to MD=0.
            stringStack.AdjustBit(bitMD);

            dumpLen_m  = L_ann;         // report the annulus interval length painted
            dumpVol_m3 = movedVol_m3;   // exact volume transferred

            stringStack.AddAirFromSurface(dumpVol_m3, bitMD, geom);

            // Pulse pushes fluid up → reduce surface top-up requirement
            need_m3 -= movedVol_m3;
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

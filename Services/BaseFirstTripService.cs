using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
    /// <summary>
    /// Trip simulator variant: backfill with BASE mud first (until the bit reaches the initial slug depth),
    /// then switch to the configured kill/backfill density. Goal: avoid the early ECD hump.
    /// Optionally, swab assist can be used in float crack decisions.
    /// Includes a built‑in density optimizer with progress reporting.
    /// Leaves the existing NumericalTripModelService untouched and reuses its Stack model.
    /// </summary>
    public sealed class BaseFirstTripService
    {
        private const double G = 9.81; // m/s^2
        private const double EPS = 1e-9;
        private const double RhoAir_kgpm3 = 1.2;

        // ------------ Public API (simulation input) ------------
        public sealed record Input
        {
            /// <summary>If true, swab assist is subtracted from crack pressure for float open/close logic.</summary>
            public bool UseSwabAssistOnCrack { get; init; } = true;

            // Geometry / mapping
            public required Func<double, double> TvdOfMd { get; init; } // TVD(md)
            public required double ShoeTvd_m { get; init; }
            public required double StartBitMD_m { get; init; }
            public required double EndMD_m { get; init; }
            public double Step_m { get; init; } = 10.0;

            // Fluids
            public required double BaseMudDensity_kgpm3 { get; init; }
            public required double SlugDensity_kgpm3 { get; init; }
            public required double SlugPlaceAtMD_m { get; init; }
            public required double SlugTotalVolume_m3 { get; init; }

            // Kill/backfill (used AFTER switch depth)
            public required double BackfillDensity_kgpm3 { get; init; }

            /// <summary>Max kill mud to pump (m³) before switching back to base (if SwitchToBaseAfterFixed==true).</summary>
            public double FixedBackfillVolume_m3 { get; init; } = 0.0;
            public bool SwitchToBaseAfterFixed { get; init; } = true;

            // Control target: hold ESD@TD constant
            public required double TargetESDAtBit_kgpm3 { get; init; }
            public double InitialSABP_kPa { get; init; } = 0.0;

            /// <summary>If true, forcibly hold SABP at 0 during the run.</summary>
            public bool HoldSABPOpen { get; init; } = false;

            /// <summary>Maximum SABP allowed (kPa). Default: unlimited.</summary>
            public double SabpMax_kPa { get; init; } = double.PositiveInfinity;

            // Float thresholds (hysteresis)
            public double CrackFloatPressure_kPa { get; init; } = 0.0; // open when dP >= crack
            public double ReseatFloatPressure_kPa { get; init; } = 0.0; // close when dP <= reseat

            // Equalization options
            public bool SkipSlugEqualizationInSimulation { get; init; } = false;
            public double? MeasuredPitGainAtStart_m3 { get; init; } = null; // if provided & Skip==true, apply to STRING only

            // Strategy: base-first then kill
            public bool BaseFirstUntilSlugDepth { get; init; } = true;

            /// <summary>MD at which to switch from base to kill (default: SlugPlaceAtMD_m).</summary>
            public double? SwitchToKillAtMD_m { get; init; } = null;
            /// <summary>MD at which to resume base fluid backfill (null = rely on volume rule only).</summary>
            public double? SwitchBackToBaseAtMD_m { get; init; } = null;

            // Output verbosity
            public bool EmitSnapshots { get; init; } = true; // for UI/Drawable
            public bool EmitDebugKVs { get; init; } = true;  // for Step.Details

            // Swab (optional)
            public double HoistSpeed_m_per_min { get; init; } = 10.0; // pipe speed for swab calc
            public double EccentricityFactor { get; init; } = 1.0;    // ≥1.0
            public int SwabEveryNSteps { get; init; } = 0;            // 0 = disabled; compute every N steps if >0
            public double SwabTheta600 { get; init; } = 84;           // Fann 600 for Power-Law approx
            public double SwabTheta300 { get; init; } = 48;           // Fann 300 for Power-Law approx
            public double SwabStep_m { get; init; } = 5.0;            // segment size inside estimator
            public double SwabSabpSafety { get; init; } = 1.10;       // RecommendedSABP = total * this
            /// <summary>Extra swab boost to mimic bit restriction (e.g., 0.5 open area → ~2x). 1.0 = off.</summary>
            public double BitSwabBoost { get; init; } = 1.0;

            // Slug pulse (optional): when float cracks open, dump a step-limited amount
            public bool UseSlugPulse { get; init; } = true;
            public double MaxDumpLenPerCrack_m { get; init; } = 0.0; // 0 => use Step_m
        }

        // ------------ Optimizer ------------
        public sealed class OptimizeInput
        {
            public required Input BaseRun { get; init; }

            // Search ranges (inclusive)
            public required double SlugMin_kgpm3 { get; init; }
            public required double SlugMax_kgpm3 { get; init; }
            public required double SlugStep_kgpm3 { get; init; }

            public required double KillMin_kgpm3 { get; init; }
            public required double KillMax_kgpm3 { get; init; }
            public required double KillStep_kgpm3 { get; init; }

            /// <summary>Absolute tolerance for TD ESD (kg/m³) considered “on target”.</summary>
            public double TargetESD_Tol_kgpm3 { get; init; } = 1.0;

            // Scoring weights
            public double W_Dump_m3 { get; init; } = 1.0;     // prefer more slug dumped to annulus
            public double W_Topup_m3 { get; init; } = 1.0;    // dislike topping up (total)
            public double W_WetFill_m3 { get; init; } = 1.5;  // especially dislike wet-pipe topup
            public double W_SABP_kPa { get; init; } = 0.02;   // prefer lower SABP on average
            public double W_ESD_kgpm3 { get; init; } = 500.0; // penalize being off target ESD
        }

        public sealed record OptimizeReport(
            double BestSlug_kgpm3,
            double BestKill_kgpm3,
            double FinalESD_TD_kgpm3,
            double AvgSABP_kPa,
            double TotalDump_m3,
            double TotalTopup_m3,
            double TotalWetFill_m3,
            double Score
        );

        public sealed record OptimizationProgress(
            int Tested, int Total,
            double? BestScore, double BestSlug_kgpm3, double BestKill_kgpm3,
            TimeSpan Elapsed, TimeSpan? ETA,
            string? Stage = null
        );

        // ------------ Public run APIs ------------
        /// <summary>Full run returning UI-friendly steps.</summary>
        public List<TripStep> Run(Input input, IGeometryService geom)
        {
            var (_, steps) = RunWithTally(input, geom, buildSteps: true);
            return steps;
        }

        /// <summary>Optimizer: grid-search and then re-run the best with full snapshots/debug.</summary>
        public (OptimizeReport report, List<TripStep> bestRun) OptimizeThenRun(
            OptimizeInput opt, IGeometryService geom,
            IProgress<OptimizationProgress>? progress = null,
            CancellationToken ct = default)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // Resolve grid size
            int slugCount = (int)Math.Floor((opt.SlugMax_kgpm3 - opt.SlugMin_kgpm3) / opt.SlugStep_kgpm3) + 1;
            int killCount = (int)Math.Floor((opt.KillMax_kgpm3 - opt.KillMin_kgpm3) / opt.KillStep_kgpm3) + 1;
            int total = Math.Max(1, slugCount * killCount);

            double bestScore = double.PositiveInfinity;
            double bestSlug = opt.BaseRun.SlugDensity_kgpm3;
            double bestKill = opt.BaseRun.BackfillDensity_kgpm3;
            OptimizeReport? bestReport = null;

            int tested = 0;
            const int reportEvery = 20;

            for (double slug = opt.SlugMin_kgpm3; slug <= opt.SlugMax_kgpm3 + 1e-9; slug += opt.SlugStep_kgpm3)
            {
                for (double kill = opt.KillMin_kgpm3; kill <= opt.KillMax_kgpm3 + 1e-9; kill += opt.KillStep_kgpm3)
                {
                    ct.ThrowIfCancellationRequested();

                    var trial = opt.BaseRun with
                    {
                        SlugDensity_kgpm3 = slug,
                        BackfillDensity_kgpm3 = kill,
                        // speed up scoring pass
                        EmitSnapshots = false,
                        EmitDebugKVs = false,
                        SwabEveryNSteps = 1,
                        HoldSABPOpen = true,
                        SabpMax_kPa = 0.0
                    };

                    var (tally, _) = RunWithTally(trial, geom, buildSteps: false);
                    var rpt = ScoreFromTally(tally, trial, slug, kill, opt);

                    tested++;
                    if (rpt.Score < bestScore)
                    {
                        bestScore = rpt.Score;
                        bestReport = rpt;
                        bestSlug = slug;
                        bestKill = kill;

                        progress?.Report(MakeProg());
                    }

                    if (tested % reportEvery == 0)
                        progress?.Report(MakeProg());

                    OptimizationProgress MakeProg()
                    {
                        var elapsed = sw.Elapsed;
                        TimeSpan? eta = tested > 0
                            ? TimeSpan.FromSeconds(elapsed.TotalSeconds * (total - tested) / tested)
                            : null;

                        return new OptimizationProgress(
                            Tested: tested, Total: total,
                            BestScore: double.IsInfinity(bestScore) ? null : bestScore,
                            BestSlug_kgpm3: bestSlug,
                            BestKill_kgpm3: bestKill,
                            Elapsed: elapsed, ETA: eta,
                            Stage: "Grid search");
                    }
                }
            }

            // Re-run the winner with full snapshots for UI
            var winner = opt.BaseRun with
            {
                SlugDensity_kgpm3 = bestSlug,
                BackfillDensity_kgpm3 = bestKill,
                EmitSnapshots = true,
                EmitDebugKVs = true,
                SwabEveryNSteps = Math.Max(1, opt.BaseRun.SwabEveryNSteps)
            };
            var (_, bestFull) = RunWithTally(winner, geom, buildSteps: true);
            sw.Stop();

            return (bestReport!, bestFull);
        }

        // ------------ Internal tally + run core ------------
        private readonly struct RunTally
        {
            public readonly double FinalESD_TD_kgpm3;
            public readonly double AvgSABP_kPa;
            public readonly double TotalDump_m3;
            public readonly double TotalTopup_m3;
            public readonly double TotalWetFill_m3;

            public RunTally(double finalESD_TD_kgpm3, double avgSabp_kPa, double totalDump_m3,
                double totalTopup_m3, double totalWetFill_m3)
            {
                FinalESD_TD_kgpm3 = finalESD_TD_kgpm3;
                AvgSABP_kPa = avgSabp_kPa;
                TotalDump_m3 = totalDump_m3;
                TotalTopup_m3 = totalTopup_m3;
                TotalWetFill_m3 = totalWetFill_m3;
            }
        }

        private (RunTally tally, List<TripStep> steps) RunWithTally(Input input, IGeometryService geom, bool buildSteps)
        {
            if (input.StartBitMD_m <= input.EndMD_m)
                throw new ArgumentException("StartBitMD must be > EndMD for trip-out");

            var tvdOfMd = input.TvdOfMd;
            double bitMD = input.StartBitMD_m;
            double step = Math.Max(0.1, input.Step_m);
            double sabp_kPa = input.InitialSABP_kPa;

            // Stacks
            var str = new NumericalTripModelService.Stack(NumericalTripModelService.Side.String, geom, tvdOfMd);
            var ann = new NumericalTripModelService.Stack(NumericalTripModelService.Side.Annulus, geom, tvdOfMd);

            // Seed base everywhere to the bit
            str.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);
            ann.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);

            // Place slug in STRING: 0 .. SlugPlaceAtMD
            if (input.SlugPlaceAtMD_m > 0 && input.SlugDensity_kgpm3 > 0)
                NumericalTripModelService.StackOps.PaintInterval(
                    str, 0.0, Math.Min(bitMD, input.SlugPlaceAtMD_m), input.SlugDensity_kgpm3);

            // Optional: one-time equalization across bit (STRING only)
            if (!input.SkipSlugEqualizationInSimulation)
            {
                EqualizeAcrossBit_Once(
                    str, ann, ref sabp_kPa, bitMD,
                    input.SlugTotalVolume_m3, input.SlugDensity_kgpm3, input.BaseMudDensity_kgpm3, geom);
            }
            else if (input.MeasuredPitGainAtStart_m3 is > EPS and var mGain)
            {
                RestructureStringForPitGain_StringOnly(
                    str, bitMD, mGain, input.SlugDensity_kgpm3, input.BaseMudDensity_kgpm3, geom);
            }

            double switchMD = input.SwitchToKillAtMD_m ?? input.SlugPlaceAtMD_m;
            double? switchBackMD = input.SwitchBackToBaseAtMD_m;
            if (switchBackMD is double resumeMD)
            {
                if (resumeMD > input.StartBitMD_m + EPS)
                    throw new ArgumentException("SwitchBackToBaseAtMD_m must be ≤ StartBitMD_m for a trip-out.");
                if (resumeMD < input.EndMD_m - EPS)
                    throw new ArgumentException("SwitchBackToBaseAtMD_m must be ≥ EndMD_m.");
                if (resumeMD >= switchMD - EPS)
                    throw new ArgumentException("SwitchBackToBaseAtMD_m must be shallower (lower MD) than SwitchToKillAtMD_m.");
            }

            var pocket = new List<NumericalTripModelService.Layer>();
            double killRemaining_m3 = Math.Max(0.0, input.FixedBackfillVolume_m3);
            var results = buildSteps
                ? new List<TripStep>(capacity: (int)Math.Ceiling((bitMD - input.EndMD_m) / step) + 8)
                : new List<TripStep>(0);
            double tdTvd = tvdOfMd(input.StartBitMD_m);

            // Tallies for optimizer
            double totalDump_m3 = 0.0;
            double totalTopup_m3 = 0.0;
            double totalWetFill_m3 = 0.0;
            double sabpSum = 0.0;
            int sabpCount = 0;
            double esdTD_last = 0.0;
            // --- Initial float state from current pressures (optional swab assist) ---
            bool floatClosed;
            int stepIndex = 0;
            bool wasClosedPrev;
            {
                double Pann0 = ann.PressureAtBit_kPa(sabp_kPa, bitMD);
                double Pstr0 = str.PressureAtBit_kPa(0.0, bitMD);

                // Swab assist for seed (optional + bit boost)
                double swabAssist0 = input.UseSwabAssistOnCrack
                    ? ComputeSwab_kPa(
                        ann, geom,
                        input.SwabTheta600, input.SwabTheta300,
                        input.HoistSpeed_m_per_min, input.EccentricityFactor * Math.Max(1.0, input.BitSwabBoost),
                        Math.Max(1.0, input.SwabStep_m),
                        input.SwabSabpSafety)
                    : 0.0;

                bool prevClosed = true; // conservative
                floatClosed = ShouldFloatBeClosed(
                    Pstr0, Pann0,
                    input.CrackFloatPressure_kPa, input.ReseatFloatPressure_kPa,
                    prevClosed,
                    input.UseSwabAssistOnCrack, swabAssist0);
                wasClosedPrev = floatClosed;
            }

            while (bitMD > input.EndMD_m + 1e-9)
            {
                double nextMD = Math.Max(input.EndMD_m, bitMD - step);
                double dL = bitMD - nextMD;
                double oldBitMD = bitMD;

                // 1) Float state BEFORE carve
                double Pann_bit = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                double Pstr_bit = str.PressureAtBit_kPa(0.0, oldBitMD);
                double dP = Pstr_bit - Pann_bit;

                // Swab-adjusted crack threshold for this step
                double swabAssist = input.UseSwabAssistOnCrack
                    ? ComputeSwab_kPa(
                        ann, geom,
                        input.SwabTheta600, input.SwabTheta300,
                        input.HoistSpeed_m_per_min, input.EccentricityFactor * Math.Max(1.0, input.BitSwabBoost),
                        Math.Max(1.0, input.SwabStep_m),
                        input.SwabSabpSafety)
                    : 0.0;

                bool prev = wasClosedPrev;
                floatClosed = ShouldFloatBeClosed(
                    Pstr_bit, Pann_bit,
                    input.CrackFloatPressure_kPa, input.ReseatFloatPressure_kPa,
                    prev,
                    input.UseSwabAssistOnCrack, swabAssist);
                wasClosedPrev = floatClosed;

                // Optional: slug pulse dumps while OPEN to bring dP down toward reseat
                if (input.UseSlugPulse && !floatClosed)
                {
                    double crackEffStep = input.UseSwabAssistOnCrack
                        ? Math.Max(0.0, input.CrackFloatPressure_kPa - swabAssist)
                        : input.CrackFloatPressure_kPa;
                    const double dumpWindow = double.PositiveInfinity;

                    int slugIter = 0;
                    while (slugIter++ < 25)
                    {
                        double Pann_now = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                        double Pstr_now = str.PressureAtBit_kPa(0.0, oldBitMD);
                        double dPnow = Pstr_now - Pann_now;

                        if (dPnow <= crackEffStep + 1e-9) break;

                        double vDump = DumpVolumeToTargetReseat(
                            str, ann, oldBitMD, sabp_kPa, input.ReseatFloatPressure_kPa,
                            input.SlugDensity_kgpm3, geom, tvdOfMd, dumpWindow);
                        if (vDump <= 1e-12) break;

                        totalDump_m3 += vDump;

                        // Recompute SABP immediately with updated stacks so slug can continue to balance
                        var totalsPocketLoop = QuickTotalsPocket(pocket, oldBitMD, tvdOfMd);
                        var totalsAnnulusLoop = QuickTotalsStack(ann, oldBitMD, tvdOfMd, geom);
                        double targetP_TD_kPa_loop = input.TargetESDAtBit_kgpm3 * G * tdTvd / 1000.0;
                        double sabp_raw_loop = Math.Max(0.0, targetP_TD_kPa_loop - totalsPocketLoop.DeltaP_kPa - totalsAnnulusLoop.DeltaP_kPa);
                        sabp_kPa = input.HoldSABPOpen ? 0.0 : Math.Min(sabp_raw_loop, input.SabpMax_kPa);

                        // Refresh pressures with new SABP to check balance
                        Pann_now = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                        Pstr_now = str.PressureAtBit_kPa(0.0, oldBitMD);
                        dPnow = Pstr_now - Pann_now;

                        if (dPnow <= input.ReseatFloatPressure_kPa + 1e-9)
                        {
                            floatClosed = true;
                            wasClosedPrev = true;
                            break;
                        }

                        // Update swab assist for next iteration if enabled
                        if (input.UseSwabAssistOnCrack)
                        {
                            swabAssist = ComputeSwab_kPa(
                                ann, geom,
                                input.SwabTheta600, input.SwabTheta300,
                                input.HoistSpeed_m_per_min, input.EccentricityFactor * Math.Max(1.0, input.BitSwabBoost),
                                Math.Max(1.0, input.SwabStep_m),
                                input.SwabSabpSafety);
                            crackEffStep = Math.Max(0.0, input.CrackFloatPressure_kPa - swabAssist);
                        }
                    }

                    // Ensure pressures reflect latest state before carving
                    Pann_bit = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                    Pstr_bit = str.PressureAtBit_kPa(0.0, oldBitMD);
                }

                // Refresh pressures / differential prior to carve to reflect any changes from slug movement
                Pann_bit = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                Pstr_bit = str.PressureAtBit_kPa(0.0, oldBitMD);
                dP = Pstr_bit - Pann_bit;

                // 2) Carve what actually feeds the pocket in THIS step
                double mPocket = 0, vPocket = 0, lenPocket = 0;
                double mA = 0, vA = 0, lenA = 0, mS = 0, vS = 0, lenS = 0;

                if (!floatClosed)
                {
                    (lenS, mS, vS) = NumericalTripModelService.StackOps.TakeBottomMassByLen(str, false, dL, geom);
                    (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(ann, true, dL, geom);

                    double vSteel = geom.SteelArea_m2(oldBitMD) * dL;
                    double rhoA = vA > 1e-12 ? (mA / vA) : input.BaseMudDensity_kgpm3;
                    mA += rhoA * vSteel;
                    vA += vSteel;

                    mPocket = mA + mS;
                    vPocket = vA + vS;
                    lenPocket = Math.Min(lenA, lenS);

                }
                else
                {
                    (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(ann, true, dL, geom);

                    double vSteel = geom.VolumeOfStringOD_m3(oldBitMD - dL, oldBitMD);
                    double rhoA = vA > 1e-12 ? (mA / vA) : input.BaseMudDensity_kgpm3;
                    mA += rhoA * vSteel;
                    vA += vSteel;

                    mPocket = mA;
                    vPocket = vA;
                    lenPocket = lenA;

                    // keep string coherent when closed (no fluid evaporation)
                    str.ShrinkFromTop(dL, oldBitMD - dL);
                }

                // 3) Re-anchor at the new bit, then append pocket
                bitMD = nextMD;
                ann.AdjustBit(bitMD);
                str.AdjustBit(bitMD);
                ann.EnsureInvariants(bitMD);
                str.EnsureInvariants(bitMD);

                double pocketTopMD = bitMD;
                double rhoMix = (vPocket > 1e-12) ? (mPocket / vPocket) : input.BaseMudDensity_kgpm3;
                if (!floatClosed)
                {
                    if (lenS > 1e-9 && vS > 1e-12)
                    {
                        double rhoString = mS / Math.Max(vS, 1e-12);
                        PocketAddBelowBit(pocket, pocketTopMD, rhoString, lenS);
                        pocketTopMD += lenS;
                    }
                    if (lenA > 1e-9 && vA > 1e-12)
                    {
                        double rhoAnn = mA / Math.Max(vA, 1e-12);
                        PocketAddBelowBit(pocket, pocketTopMD, rhoAnn, lenA);
                        pocketTopMD += lenA;
                    }
                }
                else
                {
                    if (lenA > 1e-9 && vA > 1e-12)
                    {
                        double rhoAnn = mA / Math.Max(vA, 1e-12);
                        PocketAddBelowBit(pocket, pocketTopMD, rhoAnn, lenA);
                        pocketTopMD += lenA;
                    }
                }

                lenPocket = Math.Max(0.0, pocketTopMD - bitMD);

                // 4) Surface top-up for this step
                double need_m3 = floatClosed
                    ? geom.VolumeOfStringOD_m3(0, dL)
                    : geom.SteelArea_m2(bitMD) * dL;
                double needBeforeFill_m3 = need_m3;
                bool basePhaseBeforeSwitch = input.BaseFirstUntilSlugDepth && (bitMD > switchMD + 1e-9);
                bool basePhaseAfterResume = switchBackMD.HasValue && (bitMD <= switchBackMD.Value + 1e-9);
                bool basePhase = basePhaseBeforeSwitch || basePhaseAfterResume;
                double usedKill_m3_step = 0.0;
                double usedBase_m3_step = 0.0;

                if (need_m3 > 1e-12)
                {
                    totalTopup_m3 += need_m3;
                    if (floatClosed) totalWetFill_m3 += need_m3;

                    if (basePhase)
                    {
                        ann.AddBackfillFromSurface(input.BaseMudDensity_kgpm3, need_m3, bitMD);
                        usedBase_m3_step += need_m3;
                    }
                    else
                    {
                        double useKill = input.SwitchToBaseAfterFixed
                            ? Math.Min(need_m3, killRemaining_m3)
                            : need_m3;

                        if (useKill > 1e-12)
                        {
                            ann.AddBackfillFromSurface(input.BackfillDensity_kgpm3, useKill, bitMD);
                            killRemaining_m3 -= useKill;
                            need_m3 -= useKill;
                            usedKill_m3_step += useKill;
                        }

                        if (need_m3 > 1e-12 && input.SwitchToBaseAfterFixed)
                        {
                            double baseAdd = need_m3;
                            ann.AddBackfillFromSurface(input.BaseMudDensity_kgpm3, baseAdd, bitMD);
                            usedBase_m3_step += baseAdd;
                            need_m3 = 0.0;
                        }
                    }

                    ann.EnsureInvariants(bitMD);
                }

                // 5) Choose SABP each step to hold ESD@TD = target
                NumericalTripModelService.LayerTotals totalsPocket;
                NumericalTripModelService.LayerTotals totalsAnnulus;
                List<LayerRow> pocketRows;
                List<LayerRow> annulusRows;

                if (buildSteps && input.EmitSnapshots)
                {
                    pocketRows = SnapshotPocketBelowBit(pocket, bitMD, tvdOfMd);
                    annulusRows = SnapshotStackAboveBit(ann, bitMD, tvdOfMd, geom);
                    totalsPocket = SumRows(pocketRows);
                    totalsAnnulus = SumRows(annulusRows);
                }
                else
                {
                    pocketRows = new List<LayerRow>();
                    annulusRows = new List<LayerRow>();
                    totalsPocket = QuickTotalsPocket(pocket, bitMD, tvdOfMd);
                    totalsAnnulus = QuickTotalsStack(ann, bitMD, tvdOfMd, geom);
                }

                double targetP_TD_kPa = input.TargetESDAtBit_kgpm3 * G * tdTvd / 1000.0;
                double sabp_raw = Math.Max(0.0, targetP_TD_kPa - totalsPocket.DeltaP_kPa - totalsAnnulus.DeltaP_kPa);
                sabp_kPa = input.HoldSABPOpen ? 0.0 : Math.Min(sabp_raw, input.SabpMax_kPa);

                sabpSum += sabp_kPa; sabpCount++;

                // Optional swab calc (every N steps or at the final step)
                // Use the lightweight swabAssist every step so SABP_Dynamic shows the cushion.
                double swab_kPa = input.UseSwabAssistOnCrack ? swabAssist : 0.0;
                double sabpDyn_kPa = Math.Max(0.0, sabp_kPa + swab_kPa);

                bool doSwab = buildSteps && input.SwabEveryNSteps > 0 &&
                              ((stepIndex % input.SwabEveryNSteps) == 0 || Math.Abs(bitMD - input.EndMD_m) <= 1e-9);
                if (doSwab)
                {
                    var swabRefined_kPa = ComputeSwab_kPa(
                        ann, geom,
                        input.SwabTheta600, input.SwabTheta300,
                        input.HoistSpeed_m_per_min, input.EccentricityFactor * Math.Max(1.0, input.BitSwabBoost),
                        input.SwabStep_m, input.SwabSabpSafety);

                    swab_kPa = Math.Max(0.0, swabRefined_kPa);
                    sabpDyn_kPa = Math.Max(0.0, sabp_kPa + swab_kPa);
                }

                // Compute ESD@TD for tally regardless of buildSteps
                esdTD_last = (totalsPocket.DeltaP_kPa + totalsAnnulus.DeltaP_kPa + sabp_kPa) / 0.00981 / tdTvd;

                // 6) Build step for UI (optional)
                if (buildSteps)
                {
                    double bitTvd = tvdOfMd(bitMD);
                    double esdBit = (totalsAnnulus.DeltaP_kPa + sabp_kPa) / Math.Max(bitTvd, 1e-6) / 0.00981;

                    var state = new StepState(
                        OldBitMD: oldBitMD,
                        BitMD: bitMD,
                        DL: dL,
                        BitTvd: bitTvd,
                        FloatClosed: floatClosed,
                        CrackFloat_kPa: input.CrackFloatPressure_kPa,
                        ReseatFloat_kPa: input.ReseatFloatPressure_kPa,
                        CrackEff_kPa: input.UseSwabAssistOnCrack ? Math.Max(0.0, input.CrackFloatPressure_kPa - swabAssist) : input.CrackFloatPressure_kPa,
                        PstrBit_kPa: Pstr_bit,
                        PannBit_kPa: Pann_bit,
                        DP_Float_kPa: dP,
                        VS: vS, MS: mS, VA: vA, MA: mA,
                        LenPocket: lenPocket,
                        RhoMix: rhoMix,
                        NeedBeforeFill_m3: needBeforeFill_m3,
                        UsedKill_m3: usedKill_m3_step,
                        UsedBase_m3: usedBase_m3_step,
                        KillRemaining_m3: Math.Max(0.0, killRemaining_m3),
                        P_ann_toBit_kPa: totalsAnnulus.DeltaP_kPa,
                        P_pocket_toTD_kPa: totalsPocket.DeltaP_kPa,
                        TargetP_TD_kPa: targetP_TD_kPa,
                        SABP_kPa: sabp_kPa,
                        BasePhase: basePhase,
                        BasePhaseBeforeSwitch: basePhaseBeforeSwitch,
                        BasePhaseAfterResume: basePhaseAfterResume,
                        SwitchMD: switchMD,
                        SwitchBackMD: switchBackMD
                    );

                    results.Add(new TripStep
                    {
                        OldBitMD_m = oldBitMD,
                        BitMD_m = bitMD,
                        BitTVD_m = bitTvd,
                        SABP_kPa = sabp_kPa,
                        SABP_kPa_Raw = sabp_kPa,
                        ShoeTVD_m = input.ShoeTvd_m,
                        BottomTVD_m = tdTvd,
                        ESDatBit_kgpm3 = Math.Max(0, esdBit),
                        ESDatShoe_kgpm3 = -1,
                        StepLength_m = dL,
                        BackfillRemaining_m3 = Math.Max(0.0, killRemaining_m3),
                        ESDatTD_kgpm3 = esdTD_last,
                        ESDatBottom_kgpm3 = esdTD_last,
                        BaseMud_kgpm3 = input.BaseMudDensity_kgpm3,
                        NeedBeforeFill_m3 = needBeforeFill_m3,
                        UsedKill_m3 = usedKill_m3_step,
                        UsedBase_m3 = usedBase_m3_step,
                        BasePhase = basePhase,
                        BasePhaseBeforeSwitch = basePhaseBeforeSwitch,
                        BasePhaseAfterResume = basePhaseAfterResume,
                        SwitchMD_m = switchMD,
                        SwitchBackMD_m = switchBackMD,
                        Details = input.EmitDebugKVs ? BuildKVs(state) : Array.Empty<DebugKV>(),
                        LayersPocket = pocketRows,
                        LayersAnnulus = annulusRows,
                        LayersString = input.EmitSnapshots
                            ? SnapshotStackAboveBit(str, bitMD, tvdOfMd, geom)
                            : new List<LayerRow>(),
                        TotalsPocket = totalsPocket,
                        TotalsAnnulus = totalsAnnulus,
                        TotalsString = SumRows(input.EmitSnapshots
                            ? SnapshotStackAboveBit(str, bitMD, tvdOfMd, geom)
                            : new List<LayerRow>()),
                        SwabDropToBit_kPa = swab_kPa,
                        SABP_Dynamic_kPa = sabpDyn_kPa
                    });
                }

                stepIndex++;
            }

            // Final metrics for optimizer
            double avgSabp = sabpCount > 0 ? (sabpSum / sabpCount) : 0.0;
            double finalESD_TD = esdTD_last;

            return (new RunTally(finalESD_TD, avgSabp, totalDump_m3, totalTopup_m3, totalWetFill_m3), results);
        }

        private OptimizeReport ScoreFromTally(RunTally t, Input run, double slug, double kill, OptimizeInput opt)
        {
            double esdErr = Math.Abs(t.FinalESD_TD_kgpm3 - run.TargetESDAtBit_kgpm3);
            double esdPenalty = esdErr <= opt.TargetESD_Tol_kgpm3 ? 0.0 : (esdErr - opt.TargetESD_Tol_kgpm3);

            // higher dump is “good” (negative contribution via -W*dump),
            // others are penalties (positive).
            double score =
                (opt.W_Topup_m3   * t.TotalTopup_m3) +
                (opt.W_WetFill_m3 * t.TotalWetFill_m3) +
                (opt.W_SABP_kPa   * t.AvgSABP_kPa) +
                (opt.W_ESD_kgpm3  * esdPenalty) -
                (opt.W_Dump_m3    * t.TotalDump_m3);

            return new OptimizeReport(
                BestSlug_kgpm3: slug,
                BestKill_kgpm3: kill,
                FinalESD_TD_kgpm3: t.FinalESD_TD_kgpm3,
                AvgSABP_kPa: t.AvgSABP_kPa,
                TotalDump_m3: t.TotalDump_m3,
                TotalTopup_m3: t.TotalTopup_m3,
                TotalWetFill_m3: t.TotalWetFill_m3,
                Score: score
            );
        }

        // ------------ Debug KVs for step details ------------
        private static List<DebugKV> BuildKVs(StepState s)
        {
            static string f0(double x) => x.ToString("F0");
            static string f1(double x) => x.ToString("F1");
            static string f3(double x) => x.ToString("F3");
            return new List<DebugKV>
            {
                new() { Key = "MD step", Value = $"{f0(s.OldBitMD)} → {f0(s.BitMD)} (dL={f1(s.DL)} m)" },
                new() { Key = "Bit TVD", Value = $"{f1(s.BitTvd)} m" },
                new() { Key = "Float closed", Value = $"{s.FloatClosed} (crack={f0(s.CrackFloat_kPa)} / eff={f0(s.CrackEff_kPa)}; reseat={f0(s.ReseatFloat_kPa)})" },
                new() { Key = "Pstr@bit / Pann@bit", Value = $"{f0(s.PstrBit_kPa)} / {f0(s.PannBit_kPa)} kPa (Δ={f0(s.DP_Float_kPa)})" },
                new() { Key = "Carve vS/mS", Value = $"{f3(s.VS)} m³ / {f1(s.MS)} kg" },
                new() { Key = "Carve vA/mA", Value = $"{f3(s.VA)} m³ / {f1(s.MA)} kg" },
                new() { Key = "Pocket len / ρmix", Value = $"{f1(s.LenPocket)} m / {f1(s.RhoMix)} kg/m³" },
                new() { Key = "Top-up need", Value = $"{f3(s.NeedBeforeFill_m3)} m³ (kill={f3(s.UsedKill_m3)} / base={f3(s.UsedBase_m3)})" },
                new() { Key = "Kill remaining", Value = $"{f3(s.KillRemaining_m3)} m³" },
                new() { Key = "P_ann→bit", Value = $"{f0(s.P_ann_toBit_kPa)} kPa" },
                new() { Key = "P_pocket→TD", Value = $"{f0(s.P_pocket_toTD_kPa)} kPa" },
                new() { Key = "Target P@TD / SABP", Value = $"{f0(s.TargetP_TD_kPa)} / {f0(s.SABP_kPa)} kPa" },
                new() { Key = "Phase", Value = PhaseLabel(s) },
            };

            static string PhaseLabel(StepState s)
            {
                static string fmt(double value) => value.ToString("F0");

                if (s.BasePhaseBeforeSwitch)
                {
                    string resume = s.SwitchBackMD.HasValue ? $" → resume@MD={fmt(s.SwitchBackMD.Value)}" : string.Empty;
                    return $"Base-first (switch@MD={fmt(s.SwitchMD)}{resume})";
                }

                if (s.BasePhaseAfterResume)
                {
                    string resume = s.SwitchBackMD.HasValue ? fmt(s.SwitchBackMD.Value) : "?";
                    return $"Base (post-resume@MD={resume})";
                }

                string suffix = s.SwitchBackMD.HasValue ? $" (resume@MD={fmt(s.SwitchBackMD.Value)})" : string.Empty;
                return $"Kill/Configured{suffix}";
            }
        }

        private record StepState(
            double OldBitMD,
            double BitMD,
            double DL,
            double BitTvd,
            bool FloatClosed,
            double CrackFloat_kPa,
            double ReseatFloat_kPa,
            double CrackEff_kPa,
            double PstrBit_kPa,
            double PannBit_kPa,
            double DP_Float_kPa,
            double VS,
            double MS,
            double VA,
            double MA,
            double LenPocket,
            double RhoMix,
            double NeedBeforeFill_m3,
            double UsedKill_m3,
            double UsedBase_m3,
            double KillRemaining_m3,
            double P_ann_toBit_kPa,
            double P_pocket_toTD_kPa,
            double TargetP_TD_kPa,
            double SABP_kPa,
            bool BasePhase,
            bool BasePhaseBeforeSwitch,
            bool BasePhaseAfterResume,
            double SwitchMD,
            double? SwitchBackMD
        );

        // ------------ helpers ------------
        private static void EqualizeAcrossBit_Once(
            NumericalTripModelService.Stack str,
            NumericalTripModelService.Stack ann,
            ref double sabp_kPa,
            double bitMD,
            double slugVolume,
            double slugRho,
            double baseRho,
            IGeometryService geom)
        {
            double Pstr = str.PressureAtBit_kPa(0.0, bitMD);
            double Pann = ann.PressureAtBit_kPa(sabp_kPa, bitMD);
            double pitGain = (Pann <= EPS) ? 0.0 : (Pstr / Pann - 1.0) * Math.Max(0.0, slugVolume);
            if (pitGain > EPS)
                RestructureStringForPitGain_StringOnly(str, bitMD, pitGain, slugRho, baseRho, geom);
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
            if (airBot - airTop > EPS)
                layers.Add(new NumericalTripModelService.Layer
                    { Rho = RhoAir_kgpm3, TopMD = airTop, BottomMD = airBot });
            if (sTop2 - airBot > EPS)
                layers.Add(new NumericalTripModelService.Layer
                    { Rho = baseRho_kgpm3, TopMD = airBot, BottomMD = sTop2 });
            if (slugLen > EPS)
                layers.Add(new NumericalTripModelService.Layer
                    { Rho = slugRho_kgpm3, TopMD = sTop2, BottomMD = sTop2 + slugLen });
            double afterTop = (slugLen > EPS) ? (sTop2 + slugLen) : airBot;
            if (bitMD - afterTop > EPS)
                layers.Add(new NumericalTripModelService.Layer
                    { Rho = baseRho_kgpm3, TopMD = afterTop, BottomMD = bitMD });
        }

        private static (double top, double bottom, bool found) FindSlugSpan(
            List<NumericalTripModelService.Layer> layers, double slugRho, double tol = 1e-3)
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

        private static void PocketAddBelowBit(
            List<NumericalTripModelService.Layer> pocket, double topMD, double rho, double len)
        {
            if (len <= 1e-9) return;
            double top = topMD;
            double bot = top + len;

            if (pocket.Count > 0)
            {
                var last = pocket[^1];
                if (Math.Abs(last.Rho - rho) < 1e-6 && Math.Abs(last.BottomMD - top) < 1e-9)
                {
                    last.BottomMD = bot;
                    pocket[^1] = last;
                    return;
                }
            }

            pocket.Add(new NumericalTripModelService.Layer { Rho = rho, TopMD = top, BottomMD = bot });
        }

        private static List<LayerRow> SnapshotPocketBelowBit(
            List<NumericalTripModelService.Layer> pocketLayers,
            double bitMD,
            Func<double, double> tvdOfMd)
        {
            var rows = new List<LayerRow>(pocketLayers.Count);
            foreach (var L in pocketLayers)
            {
                if (L.BottomMD <= bitMD + 1e-9) continue;
                double a = Math.Max(L.TopMD, bitMD);
                double b = L.BottomMD;
                if (b - a <= 1e-9) continue;

                double tvdTop = tvdOfMd(a);
                double tvdBot = tvdOfMd(b);
                double dTvd = Math.Max(0.0, tvdBot - tvdTop);
                double dPkPa = L.Rho * G * dTvd / 1000.0;

                rows.Add(new LayerRow
                {
                    Side = "Pocket",
                    TopMD = a, BottomMD = b,
                    TopTVD = tvdTop, BottomTVD = tvdBot,
                    Rho_kgpm3 = L.Rho,
                    DeltaHydroStaticPressure_kPa = dPkPa,
                });
            }

            return rows;
        }

        private static List<LayerRow> SnapshotStackAboveBit(
            NumericalTripModelService.Stack stack,
            double bitMD,
            Func<double, double> tvdOfMd,
            IGeometryService geom)
        {
            var layers = stack.DebugLayers;
            var rows = new List<LayerRow>(layers.Count);
            string sideLabel = stack.Side == NumericalTripModelService.Side.Annulus ? "Annulus" : "String";
            const double eps = 1e-9;

            foreach (var L in layers)
            {
                double segTop = Math.Max(0.0, L.TopMD);
                double segBot = Math.Min(bitMD, L.BottomMD);
                if (segBot - segTop <= eps) continue;

                double tvdTop = tvdOfMd(segTop);
                double tvdBot = tvdOfMd(segBot);
                double dTvd = Math.Max(0.0, tvdBot - tvdTop);
                double dPkPa = L.Rho * G * dTvd / 1000.0;

                double vol = sideLabel == "Annulus"
                    ? geom.VolumeInAnnulus_m3(segTop, segBot)
                    : geom.VolumeInString_m3(segTop, segBot);

                rows.Add(new LayerRow
                {
                    Side = sideLabel,
                    TopMD = segTop, BottomMD = segBot,
                    TopTVD = tvdTop, BottomTVD = tvdBot,
                    Rho_kgpm3 = L.Rho,
                    DeltaHydroStaticPressure_kPa = dPkPa,
                    Volume_m3 = vol
                });
            }

            return rows;
        }

        private static NumericalTripModelService.LayerTotals SumRows(IEnumerable<LayerRow> rows)
        {
            double tvd = 0, dP = 0;
            int count = 0;
            foreach (var r in rows)
            {
                tvd += Math.Max(0.0, r.BottomTVD - r.TopTVD);
                dP += r.DeltaHydroStaticPressure_kPa;
                count++;
            }

            return new NumericalTripModelService.LayerTotals(count, tvd, dP);
        }

        private static NumericalTripModelService.LayerTotals QuickTotalsPocket(
            List<NumericalTripModelService.Layer> pocketLayers,
            double bitMD,
            Func<double, double> tvdOfMd)
        {
            double tvd = 0.0;
            double dP = 0.0;
            int count = 0;

            foreach (var L in pocketLayers)
            {
                if (L.BottomMD <= bitMD + 1e-9) continue;
                double a = Math.Max(L.TopMD, bitMD);
                double b = L.BottomMD;
                if (b - a <= 1e-9) continue;

                double tvdTop = tvdOfMd(a);
                double tvdBot = tvdOfMd(b);
                double dTvd = Math.Max(0.0, tvdBot - tvdTop);
                double dPkPa = L.Rho * G * dTvd / 1000.0;

                tvd += dTvd;
                dP += dPkPa;
                count++;
            }

            return new NumericalTripModelService.LayerTotals(count, tvd, dP);
        }

        private static NumericalTripModelService.LayerTotals QuickTotalsStack(
            NumericalTripModelService.Stack stack,
            double bitMD,
            Func<double, double> tvdOfMd,
            IGeometryService geom)
        {
            var layers = stack.DebugLayers;
            string sideLabel = stack.Side == NumericalTripModelService.Side.Annulus ? "Annulus" : "String";
            const double eps = 1e-9;

            double tvd = 0.0;
            double dP = 0.0;
            int count = 0;

            foreach (var L in layers)
            {
                double segTop = Math.Max(0.0, L.TopMD);
                double segBot = Math.Min(bitMD, L.BottomMD);
                if (segBot - segTop <= eps) continue;

                double tvdTop = tvdOfMd(segTop);
                double tvdBot = tvdOfMd(segBot);
                double dTvd = Math.Max(0.0, tvdBot - tvdTop);
                double dPkPa = L.Rho * G * dTvd / 1000.0;

                tvd += dTvd;
                dP += dPkPa;
                count++;
            }

            return new NumericalTripModelService.LayerTotals(count, tvd, dP);
        }

        private static void InjectAtBottomAnnulus(
            NumericalTripModelService.Stack ann,
            double bitMD,
            double rho,
            double len)
        {
            if (len <= EPS) return;
            var Ls = ann.DebugLayers;
            if (Ls.Count == 0)
            {
                Ls.Add(new NumericalTripModelService.Layer
                    { Rho = rho, TopMD = Math.Max(0.0, bitMD - len), BottomMD = bitMD });
                ann.EnsureInvariants(bitMD);
                return;
            }

            // Shift above-bit column up by +len, then lay a new slug slice at bottom [bitMD-len, bitMD]
            for (int i = 0; i < Ls.Count; i++)
            {
                Ls[i].TopMD = Math.Min(bitMD, Ls[i].TopMD + len);
                Ls[i].BottomMD = Math.Min(bitMD, Ls[i].BottomMD + len);
            }

            double newTop = Math.Max(0.0, bitMD - len);
            double newBot = bitMD;
            if (Ls.Count > 0)
            {
                var last = Ls[^1];
                if (Math.Abs(last.BottomMD - newTop) < 1e-9 && Math.Abs(last.Rho - rho) < 1e-6)
                {
                    last.BottomMD = newBot;
                    Ls[^1] = last;
                }
                else
                {
                    Ls.Add(new NumericalTripModelService.Layer { Rho = rho, TopMD = newTop, BottomMD = newBot });
                }
            }
            else
            {
                Ls.Add(new NumericalTripModelService.Layer { Rho = rho, TopMD = newTop, BottomMD = newBot });
            }

            ann.EnsureInvariants(bitMD);
        }

        // Slide column down by airLen (m) and insert AIR at top (preserve layer identities)
        private static void SlideDownStringByLenPreserve(
            NumericalTripModelService.Stack str,
            double bitMD,
            double airLen_m)
        {
            if (airLen_m <= EPS) return;
            var Ls = str.DebugLayers;
            if (Ls.Count == 0) return;

            for (int i = 0; i < Ls.Count; i++)
            {
                Ls[i].TopMD = Math.Min(bitMD, Ls[i].TopMD + airLen_m);
                Ls[i].BottomMD = Math.Min(bitMD, Ls[i].BottomMD + airLen_m);
            }

            double top = 0.0;
            double bot = Math.Min(bitMD, airLen_m);
            if (bot - top > EPS)
            {
                if (Ls.Count > 0 &&
                    Math.Abs(Ls[0].TopMD) < 1e-9 &&
                    Math.Abs(Ls[0].Rho - RhoAir_kgpm3) < 1e-6)
                {
                    Ls[0].BottomMD = Math.Min(bitMD, Ls[0].BottomMD + (bot - top));
                }
                else
                {
                    Ls.Insert(0,
                        new NumericalTripModelService.Layer { Rho = RhoAir_kgpm3, TopMD = top, BottomMD = bot });
                }
            }

            str.EnsureInvariants(bitMD);
        }

        /// <summary>
        /// Find minimal dump V (m³) that brings dP down to reseat, limited by near-bit slug availability.
        /// Injects that volume as a slug slice at the annulus bottom and slides the string down by the equivalent length.
        /// Returns the applied volume.
        /// </summary>
        private static double DumpVolumeToTargetReseat(
            NumericalTripModelService.Stack str,
            NumericalTripModelService.Stack ann,
            double bitMD,
            double sabp_kPa,
            double targetReseat_kPa,
            double slugRho,
            IGeometryService geom,
            Func<double, double> tvdOfMd,
            double maxDumpLenThisStep_m)
        {
            var (slugTop, slugBot, hasSlug) = FindSlugSpan(str.DebugLayers, slugRho);
            if (!hasSlug) return 0.0;

            double window = Math.Max(maxDumpLenThisStep_m, 0.0);
            double segTop0 = Math.Max(slugTop, bitMD - window);
            double segBot0 = Math.Min(slugBot, bitMD);
            if (segBot0 <= segTop0 + EPS) return 0.0;

            double vMax = geom.VolumeInString_m3(segTop0, segBot0);
            if (vMax <= 1e-12) return 0.0;

            double dP0 = str.PressureAtBit_kPa(0.0, bitMD) - ann.PressureAtBit_kPa(sabp_kPa, bitMD);
            if (dP0 <= targetReseat_kPa + 1e-9) return 0.0;

            double lo = 0.0, hi = vMax;
            for (int it = 0; it < 32; it++)
            {
                double mid = 0.5 * (lo + hi);
                if (mid <= 1e-12 && it > 4) break;

                var strC = CloneStack(str, geom, tvdOfMd);
                var annC = CloneStack(ann, geom, tvdOfMd);

                double lenString = geom.LengthForStringVolume_m(0.0, mid);
                SlideDownStringByLenPreserve(strC, bitMD, lenString);

                double lenAnn = geom.LengthForAnnulusVolume_m(0.0, mid);
                InjectAtBottomAnnulus(annC, bitMD, slugRho, lenAnn);

                double dPafter = strC.PressureAtBit_kPa(0.0, bitMD) - annC.PressureAtBit_kPa(sabp_kPa, bitMD);

                if (dPafter <= targetReseat_kPa)
                    hi = mid;
                else
                    lo = mid;

                if (hi - lo <= 1e-6) break;
            }

            if (hi > 1e-12)
            {
                double lenString = geom.LengthForStringVolume_m(0.0, hi);
                SlideDownStringByLenPreserve(str, bitMD, lenString);

                double lenAnn = geom.LengthForAnnulusVolume_m(0.0, hi);
                InjectAtBottomAnnulus(ann, bitMD, slugRho, lenAnn);

                ann.EnsureInvariants(bitMD);
                str.EnsureInvariants(bitMD);
            }

            return hi;
        }

        private static NumericalTripModelService.Stack CloneStack(
            NumericalTripModelService.Stack src,
            IGeometryService geom,
            Func<double, double> tvdOfMd)
        {
            var dst = new NumericalTripModelService.Stack(src.Side, geom, tvdOfMd);
            foreach (var L in src.DebugLayers)
                dst.DebugLayers.Add(new NumericalTripModelService.Layer
                    { Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD });
            return dst;
        }

        private static double ComputeSwab_kPa(
            NumericalTripModelService.Stack ann,
            IGeometryService geom,
            double theta600,
            double theta300,
            double hoistSpeed_m_per_min,
            double eccFactor,
            double step_m,
            double sabpSafety)
        {
            var annDbg = ann.DebugLayers;
            if (annDbg == null || annDbg.Count == 0) return 0.0;

            var layers = new List<JoshWellControl.Services.Layer>(annDbg.Count);
            foreach (var dl in annDbg)
            {
                layers.Add(new JoshWellControl.Services.Layer
                {
                    Rho_kgpm3 = dl.Rho,
                    TopMD_m = dl.TopMD,
                    BottomMD_m = dl.BottomMD
                });
            }

            var swab = new SwabEstimatorService();
            var est = swab.EstimateFromLayers_PowerLaw(
                layers,
                theta600, theta300,
                hoistSpeed_m_per_min,
                eccentricityFactor: Math.Max(1.0, eccFactor),
                step_m: Math.Max(0.5, step_m),
                geom: geom,
                traj: null,
                sabpSafety: sabpSafety);

            // Recommended cushion to offset swab (kPa)
            return Math.Max(0.0, est.RecommendedSABP_kPa);
        }

        private static bool ShouldFloatBeClosed(
            double Pstr_bit, double Pann_bit,
            double crack_kPa, double reseat_kPa,
            bool wasClosedPrev,
            bool useSwabAssist, double swabAssist_kPa)
        {
            // Positive dP means string side is higher than annulus side.
            double dP = Pstr_bit - Pann_bit;
            double crackEff = useSwabAssist ? Math.Max(0.0, crack_kPa - swabAssist_kPa) : crack_kPa;

            // Hysteresis:
            // - If it was closed, it OPENS when dP >= crackEff.
            // - If it was open, it CLOSES when dP <= reseat.
            if (wasClosedPrev)
                return !(dP >= crackEff - 1e-9); // true => stay closed, false => open
            else
                return (dP <= reseat_kPa + 1e-9); // true => close, false => stay open
        }
    }
}

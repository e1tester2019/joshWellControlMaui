using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
    public interface IAdvancedTripModelService
    {
        List<TripStep> Run(AdvancedTripModelService.Input input, IGeometryService geom);
    }

    /// <summary>
    /// Trip simulator with enhanced float/slug handling: evaluates bit pressure balance each pull,
    /// allows the slug to drain iteratively to its balance point, and tracks string over-pull head.
    /// </summary>
    public sealed class AdvancedTripModelService : IAdvancedTripModelService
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

            // Debug / tracing
            public bool DebugCsv { get; init; } = false;           // write a CSV trace per step/stage
            public string? DebugCsvFile { get; init; } = null;      // optional path; auto-named if null
            public bool MergePocketSameRho { get; init; } = true;   // if false, keep per-step slices even with same ρ

            // Swab (optional)
            public double HoistSpeed_m_per_min { get; init; } = 10.0; // pipe speed for swab calc
            public double EccentricityFactor { get; init; } = 1.0;    // ≥1.0
            public int SwabEveryNSteps { get; init; } = 0;            // 0 = disabled; compute every N steps if >0
            public double SwabTheta600 { get; init; } = 84;           // Fann 600 for Power-Law approx
            public double SwabTheta300 { get; init; } = 48;           // Fann 300 for Power-Law approx
            public double SwabStep_m { get; init; } = 5.0;            // segment size inside estimator
            public double SwabSabpSafety { get; init; } = 1.10;       // RecommendedSABP = total * this
            /// <summary>Extra swab boost to mimic bit restriction (e.g., 0.5 open area → ~2x). 1.0 = off.</summary>
            public double BitSwabBoost { get; init; } = 2.0;

            // Slug pulse (optional): when float cracks open, dump a step-limited amount
            public bool UseSlugPulse { get; init; } = true;
            public double MaxDumpLenPerCrack_m { get; init; } = 0.0; // 0 => use Step_m
        }

        // ------------ Public run API ------------
        public List<TripStep> Run(Input input, IGeometryService geom)
        {
            var (_, steps) = RunWithTally(input, geom, buildSteps: true);
            return steps;
        }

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

            var str = new NumericalTripModelService.Stack(NumericalTripModelService.Side.String, geom, tvdOfMd);
            var ann = new NumericalTripModelService.Stack(NumericalTripModelService.Side.Annulus, geom, tvdOfMd);

            str.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);
            ann.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);

            if (input.SlugPlaceAtMD_m > 0 && input.SlugDensity_kgpm3 > 0)
                NumericalTripModelService.StackOps.PaintInterval(
                    str, 0.0, Math.Min(bitMD, input.SlugPlaceAtMD_m), input.SlugDensity_kgpm3);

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

            double totalDump_m3 = 0.0;
            double totalTopup_m3 = 0.0;
            double totalWetFill_m3 = 0.0;
            double sabpSum = 0.0;
            int sabpCount = 0;
            double esdTD_last = 0.0;
            double stringOverPull_m = 0.0;
            
            // Running conservation tallies (steel removed vs surface top-up we pumped)
            double totalSteelOutReq_m3 = 0.0;   // cumulative minimum that MUST be filled from surface
            double totalSurfaceTopUp_m3 = 0.0;  // cumulative (kill + base) actually pumped from surface
            // Volume credit from slug pulses (treated as pit gain / return to surface)
            double totalPulseCredit_m3 = 0.0; // cumulative vDump credited against surface top-up

            // Debug CSV trace
            System.IO.StreamWriter? trace = null;
            if (input.DebugCsv)
            {
                var docs = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Personal),
                    "..", "Documents");
                docs = Path.GetFullPath(docs); // normalize to /.../Containers/.../Documents
                
                string defaultName = $"TripTrace_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv";
                string fileName = string.IsNullOrWhiteSpace(input.DebugCsvFile)
                    ? defaultName
                    : Path.GetFileName(input.DebugCsvFile);
                string path = Path.Combine(docs, fileName);
                System.Diagnostics.Debug.WriteLine($"[TracePath] Writing to: {path}");

                trace = new StreamWriter(path, append: false);
                trace.WriteLine("step,stage,bitMD,bitTVD,SABP_kPa,Pocket_dP_kPa,Ann_dP_kPa,TargetP_TD_kPa,side,topMD,botMD,topTVD,botTVD,rho_kgpm3,deltaP_kPa");
            }

            void TraceStage(string stage, int stepNo)
            {
                if (trace == null) return;
                double bitTvdNow = tvdOfMd(bitMD);
                // Define targetP_TD_kPa for this context
                double targetP_TD_kPa = input.TargetESDAtBit_kgpm3 * G * tdTvd / 1000.0;
                // Snapshot just the pocket (what we’re diagnosing)
                NormalizePocket(pocket, bitMD, input.MergePocketSameRho);
                var rows = SnapshotPocketBelowBit(pocket, bitMD, tvdOfMd);
                var totals = SumRows(rows);
                var annTot = QuickTotalsStack(ann, bitMD, tvdOfMd, geom);
                foreach (var r in rows)
                {
                    trace.WriteLine(string.Join(',', new object[]{
                        stepNo, stage, bitMD.ToString("F1"), bitTvdNow.ToString("F1"), sabp_kPa.ToString("F1"),
                        totals.DeltaP_kPa.ToString("F1"), annTot.DeltaP_kPa.ToString("F1"), targetP_TD_kPa.ToString("F1"),
                        r.Side, r.TopMD.ToString("F1"), r.BottomMD.ToString("F1"), r.TopTVD.ToString("F1"), r.BottomTVD.ToString("F1"),
                        r.Rho_kgpm3.ToString("F1"), r.DeltaHydroStaticPressure_kPa.ToString("F1")
                    }));
                }
                if (rows.Count == 0)
                {
                    // Write an empty marker so we can see stages with no pocket
                    trace.WriteLine(string.Join(',', new object[]{ stepNo, stage, bitMD.ToString("F1"), bitTvdNow.ToString("F1"), sabp_kPa.ToString("F1"),
                        totals.DeltaP_kPa.ToString("F1"), annTot.DeltaP_kPa.ToString("F1"), targetP_TD_kPa.ToString("F1"),
                        "Pocket", "", "", "", "", "", "" }));
                }
                trace.Flush();
            }

            bool floatClosed;
            int stepIndex = 0;
            bool wasClosedPrev;
            {
                double Pann0 = ann.PressureAtBit_kPa(sabp_kPa, bitMD);
                double Pstr0 = ComputeStringPressureAtBit(str, bitMD, stringOverPull_m, input.BaseMudDensity_kgpm3);

                double swabAssist0 = input.UseSwabAssistOnCrack
                    ? ComputeSwab_kPa(
                        ann, geom,
                        input.SwabTheta600, input.SwabTheta300,
                        input.HoistSpeed_m_per_min, input.EccentricityFactor * Math.Max(1.0, input.BitSwabBoost),
                        Math.Max(1.0, input.SwabStep_m),
                        input.SwabSabpSafety)
                    : 0.0;

                bool prevClosed = true;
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
                // Per-step credit from slug pulses (counts toward surface returns)
                double vPulseToAnnulus_m3_step = 0.0;

                double Pann_bit = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                double Pstr_bit = ComputeStringPressureAtBit(str, oldBitMD, stringOverPull_m, input.BaseMudDensity_kgpm3);
                double dP = Pstr_bit - Pann_bit;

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
                bool justCracked = prev && !floatClosed;
                wasClosedPrev = floatClosed;

                // Trace before pulse
                TraceStage("before_pulse", stepIndex);

                if (input.UseSlugPulse && justCracked)
                {
                    double crackEffStep = input.UseSwabAssistOnCrack
                        ? Math.Max(0.0, input.CrackFloatPressure_kPa - swabAssist)
                        : input.CrackFloatPressure_kPa;
                    double dumpWindow = (input.MaxDumpLenPerCrack_m > 0 ? input.MaxDumpLenPerCrack_m : Math.Max(input.Step_m, 0.0));

                    int slugIter = 0;
                    while (slugIter++ < 25)
                    {
                        double Pann_now = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                        double Pstr_now = ComputeStringPressureAtBit(str, oldBitMD, stringOverPull_m, input.BaseMudDensity_kgpm3);
                        double dPnow = Pstr_now - Pann_now;

                        if (dPnow <= input.ReseatFloatPressure_kPa + 1e-9) break;

                        double vDump = DumpVolumeToTargetReseat(
                            str, ann, oldBitMD, sabp_kPa, input.ReseatFloatPressure_kPa,
                            input.SlugDensity_kgpm3, geom, tvdOfMd, dumpWindow,
                            ref stringOverPull_m, input.BaseMudDensity_kgpm3);
                        if (vDump <= 1e-12) break;

                        totalDump_m3 += vDump;
                        // Credit: dump into annulus below bit is assumed to displace same volume to surface
                        vPulseToAnnulus_m3_step += vDump;

                        var totalsPocketLoop = QuickTotalsPocket(pocket, oldBitMD, tvdOfMd);
                        var totalsAnnulusLoop = QuickTotalsStack(ann, oldBitMD, tvdOfMd, geom);
                        double targetP_TD_kPa_loop = input.TargetESDAtBit_kgpm3 * G * tdTvd / 1000.0;
                        double sabp_raw_loop = Math.Max(0.0, targetP_TD_kPa_loop - totalsPocketLoop.DeltaP_kPa - totalsAnnulusLoop.DeltaP_kPa);
                        sabp_kPa = input.HoldSABPOpen ? 0.0 : Math.Min(sabp_raw_loop, input.SabpMax_kPa);

                        Pann_now = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                        Pstr_now = ComputeStringPressureAtBit(str, oldBitMD, stringOverPull_m, input.BaseMudDensity_kgpm3);
                        dPnow = Pstr_now - Pann_now;

                        if (dPnow <= input.ReseatFloatPressure_kPa + 1e-9)
                        {
                            floatClosed = true;
                            wasClosedPrev = true;
                            break;
                        }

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

                    Pann_bit = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                    Pstr_bit = ComputeStringPressureAtBit(str, oldBitMD, stringOverPull_m, input.BaseMudDensity_kgpm3);
                }
                // Trace after pulse
                TraceStage("after_pulse", stepIndex);

                Pann_bit = ann.PressureAtBit_kPa(sabp_kPa, oldBitMD);
                Pstr_bit = ComputeStringPressureAtBit(str, oldBitMD, stringOverPull_m, input.BaseMudDensity_kgpm3);
                dP = Pstr_bit - Pann_bit;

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
                    if (lenA < 90)
                    {
                        Console.WriteLine("Hi");
                    }
                    lenPocket = Math.Max(lenA, lenS);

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

                    //SlideDownStringByLenPreserve(str, oldBitMD, dL);
                }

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

                // Trace after carving
                TraceStage("after_carve", stepIndex);

                // Build the pocket by layering string and annulus fluids appropriately
                double pocketTopMD = bitMD;
                if (!floatClosed)
                {
                    if (lenS > 1e-9 && vS > 1e-12)
                    {
                        double rhoString = mS / vS;
                        PocketAddBelowBit(pocket, pocketTopMD, rhoString, lenS);
                        pocketTopMD += lenS;
                    }
                    if (lenA > 1e-9 && vA > 1e-12)
                    {
                        double rhoAnn = mA / vA;
                        PocketAddBelowBit(pocket, pocketTopMD, rhoAnn, lenA);
                        pocketTopMD += lenA;
                    }
                }
                else
                {
                    if (lenA > 1e-9 && vA > 1e-12)
                    {
                        double rhoAnn = mA / vA;
                        PocketAddBelowBit(pocket, pocketTopMD, rhoAnn, lenA);
                        pocketTopMD += lenA;
                    }
                }

                lenPocket = Math.Max(0.0, pocketTopMD - bitMD);
                NormalizePocket(pocket, bitMD, input.MergePocketSameRho);
                
                // --- Minimum replacement from surface: always replace removed steel/OD displacement ---
                // If float is CLOSED (wet pull): replace OD volume. If OPEN (dry): replace steel area only.
                double minFillFromSurface_m3 = floatClosed
                    ? geom.VolumeOfStringOD_m3(oldBitMD - dL, oldBitMD)   // closed-end displacement (OD × dL)
                    : geom.SteelArea_m2(oldBitMD) * dL;                   // dry displacement (steel area × dL)

                // Allow slug pulse credit (treated as pit gain) to offset this step’s surface minimum
                double minFillFromSurface_net_m3 = Math.Max(0.0, minFillFromSurface_m3 - vPulseToAnnulus_m3_step);

                double need_m3 = floatClosed
                    ? geom.VolumeOfStringOD_m3(0, dL)
                    : geom.SteelArea_m2(bitMD) * dL;

                // Enforce hard floor on required surface top-up this step, after accounting for pulse credit
                need_m3 = Math.Max(need_m3, minFillFromSurface_net_m3);
                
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

                // Trace after backfill/top-up
                TraceStage("after_backfill", stepIndex);

                // Update conservation tallies
                totalSteelOutReq_m3 += minFillFromSurface_m3;                 // gross required by steel removal
                totalPulseCredit_m3  += vPulseToAnnulus_m3_step;               // credit from pulses (pit gain)
                totalSurfaceTopUp_m3 += (usedKill_m3_step + usedBase_m3_step); // actual pumped from surface

                // Net requirement = steel removal − pulse credit (can’t be negative)
                double netRequired_m3 = Math.Max(0.0, totalSteelOutReq_m3 - totalPulseCredit_m3);

                // Safety check: do not allow cumulative under-fill relative to net requirement
                if (totalSurfaceTopUp_m3 + 1e-9 < netRequired_m3)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[TopUpShortfall] step={stepIndex} bitMD={bitMD:F1} minReq={minFillFromSurface_m3:F3} pulseCred={vPulseToAnnulus_m3_step:F3} used={usedKill_m3_step + usedBase_m3_step:F3} cum_req={totalSteelOutReq_m3:F3} cum_cred={totalPulseCredit_m3:F3} net_req={netRequired_m3:F3} cum_used={totalSurfaceTopUp_m3:F3}");
                }

                NumericalTripModelService.LayerTotals totalsPocket;
                NumericalTripModelService.LayerTotals totalsAnnulus;
                NumericalTripModelService.LayerTotals totalsString;
                List<LayerRow> stringRows;
                List<LayerRow> pocketRows;
                List<LayerRow> annulusRows;

                if (buildSteps && input.EmitSnapshots)
                {
                    NormalizePocket(pocket, bitMD, input.MergePocketSameRho);
                    pocketRows = SnapshotPocketBelowBit(pocket, bitMD, tvdOfMd);
                    annulusRows = SnapshotStackAboveBit(ann, bitMD, tvdOfMd, geom);
                    stringRows = SnapshotStackAboveBit(str, bitMD, tvdOfMd, geom);
                    totalsPocket = SumRows(pocketRows);
                    totalsAnnulus = SumRows(annulusRows);
                    totalsString = SumRows(stringRows);
                }
                else
                {
                    pocketRows = new List<LayerRow>();
                    annulusRows = new List<LayerRow>();
                    stringRows = new List<LayerRow>();
                    NormalizePocket(pocket, bitMD, input.MergePocketSameRho);
                    totalsPocket = QuickTotalsPocket(pocket, bitMD, tvdOfMd);
                    totalsAnnulus = QuickTotalsStack(ann, bitMD, tvdOfMd, geom);
                    totalsString = QuickTotalsStack(str, bitMD, tvdOfMd, geom);
                }

                // Trace before finalize
                TraceStage("finalize", stepIndex);

                double targetP_TD_kPa = input.TargetESDAtBit_kgpm3 * G * tdTvd / 1000.0;
                double sabp_raw = Math.Max(0.0, targetP_TD_kPa - totalsPocket.DeltaP_kPa - totalsAnnulus.DeltaP_kPa);
                sabp_kPa = input.HoldSABPOpen ? 0.0 : Math.Min(sabp_raw, input.SabpMax_kPa);

                sabpSum += sabp_kPa; sabpCount++;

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

                esdTD_last = (totalsPocket.DeltaP_kPa + totalsAnnulus.DeltaP_kPa + sabp_kPa) / 0.00981 / tdTvd;

                if (buildSteps)
                {
                    double bitTvd = tvdOfMd(bitMD);
                    double esdBit = (totalsAnnulus.DeltaP_kPa + sabp_kPa) / Math.Max(bitTvd, 1e-6) / 0.00981;

                    // UI-only: mass/volume density of the pocket (not used for physics)
                    double rhoMixDisplay = vPocket > 1e-12 ? (mPocket / vPocket) : input.BaseMudDensity_kgpm3;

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
                        RhoMix: rhoMixDisplay,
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
                        LayersString = stringRows,
                        TotalsPocket = totalsPocket,
                        TotalsAnnulus = totalsAnnulus,
                        TotalsString = totalsString,
                        SwabDropToBit_kPa = swab_kPa,
                        SABP_Dynamic_kPa = sabpDyn_kPa
                    });
                }

                // (Optional) Emit CSV pulse credit summary if enabled
                if (trace != null)
                {
                    // Write a summary row for this step, appending pulse credit columns
                    double bitTvdNow = tvdOfMd(bitMD);
                    var totals = SumRows(new List<LayerRow>()); // dummy, unused
                    var annTot = QuickTotalsStack(ann, bitMD, tvdOfMd, geom);
                    string summary_a = $"minFill={minFillFromSurface_m3:F3};minFillNet={minFillFromSurface_net_m3:F3}";
                    string summary_b = $"cumSteelReq={totalSteelOutReq_m3:F3};cumTopUp={totalSurfaceTopUp_m3:F3}";
                    string summary_c = $"pulseCredStep={vPulseToAnnulus_m3_step:F3};cumPulseCred={totalPulseCredit_m3:F3}";
                    trace.WriteLine(string.Join(',', new object[]{
                        stepIndex, "step_summary", bitMD.ToString("F1"), bitTvdNow.ToString("F1"), sabp_kPa.ToString("F1"),
                        totals.DeltaP_kPa.ToString("F1"), annTot.DeltaP_kPa.ToString("F1"), targetP_TD_kPa.ToString("F1"),
                        "Summary", "", "", "", "",
                        "", "",
                        summary_a,
                        summary_b,
                        summary_c
                    }));
                    trace.Flush();
                }

                stepIndex++;
                if (floatClosed)
                {
                    stringOverPull_m = Math.Min(stringOverPull_m + dL, step);
                }
                else
                {
                    stringOverPull_m = 0.0;
                }
            }

            double avgSabp = sabpCount > 0 ? (sabpSum / sabpCount) : 0.0;
            double finalESD_TD = esdTD_last;

            if (trace != null) { trace.Flush(); trace.Dispose(); }

            return (new RunTally(finalESD_TD, avgSabp, totalDump_m3, totalTopup_m3, totalWetFill_m3), results);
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

        private static void NormalizePocket(List<NumericalTripModelService.Layer> pocket, double bitMD, bool mergeSameRho)
        {
            if (pocket == null || pocket.Count == 0) return;

            // 1) Remove any segment fully above the bit
            pocket.RemoveAll(L => L.BottomMD <= bitMD + EPS);

            // 2) Clip segments so they start at or below the bit
            for (int i = 0; i < pocket.Count; i++)
            {
                var L = pocket[i];
                double top = Math.Max(L.TopMD, bitMD);
                double bot = Math.Max(L.BottomMD, top);
                L.TopMD = top;
                L.BottomMD = bot;
                pocket[i] = L;
            }

            // 3) Sort by TopMD increasing (moving down from bit)
            pocket.Sort((a, b) => a.TopMD.CompareTo(b.TopMD));

            if (!mergeSameRho)
            {
                // Only clip overlaps without merging equal-ρ; ensure no overlaps
                var cleaned = new List<NumericalTripModelService.Layer>(pocket.Count);
                foreach (var cur in pocket)
                {
                    if (cleaned.Count == 0) { cleaned.Add(cur); continue; }
                    var prev = cleaned[^1];
                    if (cur.TopMD <= prev.BottomMD + EPS)
                    {
                        var fixedCur = cur; fixedCur.TopMD = Math.Max(prev.BottomMD, cur.TopMD);
                        if (fixedCur.BottomMD > fixedCur.TopMD + EPS) cleaned.Add(fixedCur);
                    }
                    else
                    {
                        cleaned.Add(cur);
                    }
                }
                pocket.Clear();
                pocket.AddRange(cleaned);
                return;
            }

            // 4) De-overlap and merge adjacent equal-density segments
            var dst = new List<NumericalTripModelService.Layer>(pocket.Count);
            foreach (var cur in pocket)
            {
                if (dst.Count == 0)
                {
                    dst.Add(cur);
                    continue;
                }

                var prev = dst[^1];
                if (cur.TopMD <= prev.BottomMD + EPS)
                {
                    var fixedCur = cur;
                    fixedCur.TopMD = Math.Max(prev.BottomMD, cur.TopMD);
                    if (fixedCur.BottomMD <= fixedCur.TopMD + EPS) continue; // fully covered

                    if (Math.Abs(prev.Rho - fixedCur.Rho) < 1e-6 && Math.Abs(prev.BottomMD - fixedCur.TopMD) < 1e-9)
                    {
                        prev.BottomMD = fixedCur.BottomMD;
                        dst[^1] = prev;
                    }
                    else
                    {
                        dst.Add(fixedCur);
                    }
                }
                else
                {
                    if (Math.Abs(prev.Rho - cur.Rho) < 1e-6 && Math.Abs(prev.BottomMD - cur.TopMD) < 1e-9)
                    {
                        prev.BottomMD = cur.BottomMD;
                        dst[^1] = prev;
                    }
                    else
                    {
                        dst.Add(cur);
                    }
                }
            }

            pocket.Clear();
            pocket.AddRange(dst);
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

        private static double ComputeStringPressureAtBit(
            NumericalTripModelService.Stack str,
            double bitMD,
            double overPull_m,
            double fallbackRho)
        {
            double pressure_kPa = str.PressureAtBit_kPa(0.0, bitMD);

            if (overPull_m > EPS)
            {
                var layers = str.DebugLayers;
                double rhoAtBit = layers.Count > 0 ? layers[^1].Rho : fallbackRho;
                pressure_kPa += rhoAtBit * G * overPull_m / 1000.0;
            }

            return pressure_kPa;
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
            double maxDumpLenThisStep_m,
            ref double stringOverPull_m,
            double fallbackRho)
        {
            // compute near-bit slug availability (only the part that actually sits above the bit within window)
            var (slugTop, slugBot, hasSlug) = FindSlugSpan(str.DebugLayers, slugRho);
            if (!hasSlug) return 0.0;

            double window = Math.Max(maxDumpLenThisStep_m, 0.0);
            double segTop0 = Math.Max(slugTop, bitMD - window);
            double segBot0 = Math.Min(slugBot, bitMD);
            if (segBot0 <= segTop0 + EPS) return 0.0;

            double vMax = geom.VolumeInString_m3(segTop0, segBot0);
            if (vMax <= 1e-12) return 0.0;

            // If already below reseat, nothing to do
            double dP0 = str.PressureAtBit_kPa(0.0, bitMD) - ann.PressureAtBit_kPa(sabp_kPa, bitMD);
            if (dP0 <= targetReseat_kPa + 1e-9) return 0.0;

            // Bisection on volume in [0, vMax]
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

                stringOverPull_m = Math.Max(0.0, stringOverPull_m - lenString);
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
            // Positive dP means string-side pressure exceeds annulus at the bit
            double dP = Pstr_bit - Pann_bit;
            double crackEff = useSwabAssist ? Math.Max(0.0, crack_kPa - swabAssist_kPa) : crack_kPa;

            bool shouldOpen = dP >= crackEff - 1e-9;        // closed -> open when ≥ crack
            bool shouldCloseFromOpen = dP <= reseat_kPa + 1e-9; // open -> close when ≤ reseat

            if (wasClosedPrev) return !shouldOpen;  // remain closed until it cracks
            else              return shouldCloseFromOpen; // once open, close only on reseat
        }
    }
}

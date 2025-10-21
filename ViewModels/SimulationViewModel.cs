using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Storage;

namespace JoshWellControl.ViewModels;

public sealed partial class SimulationViewModel : StateBackedViewModel
{
	[ObservableProperty] private ObservableCollection<TripStep> steps = new();
	[ObservableProperty] private ObservableCollection<TripStepRowVM> debugSteps = new();
	[ObservableProperty] private bool canRun = true;
	[ObservableProperty] private string validationMessage = "";
	
	private TripRunExportBundle? _lastExport;
	public bool CanExport => _lastExport is not null;
	
	private sealed record TripRunExportBundle(TripRunInputSnapshot Input, TripRunAnalyzer.TripRunRecommendation Recommendation, IReadOnlyList<TripStep> Steps);

	private static void Log(string msg) => Debug.WriteLine($"[SimVM] {DateTime.Now:HH:mm:ss.fff} {msg}");

	private readonly INumericalTripModelService _engine;
	private readonly TrajectoryService _trajectory;

	public SimulationViewModel(INumericalTripModelService engine, ProjectState state, TrajectoryService trajectory,
		DefaultsService storage) : base(state, storage)
	{
		_engine = engine;
		_trajectory = trajectory;
		LoadFromState();
	}

	public override void LoadFromState()
	{
	}

	public override void FlushToState()
	{
	}

	[RelayCommand]
	private void Validate()
	{
		var inputs = BuildInputs();
		//var (ok, msg) = _engine.ValidateInputs(inputs);
		CanRun = true;
		var msg = "You need to implement the validation logic!!!";
		ValidationMessage = msg;
	}

	[RelayCommand(CanExecute = nameof(CanRun))]
	private void Run()
	{
		Log("Run() — starting NumericalTripModelService.Run()");
		_lastExport = null;
		OnPropertyChanged(nameof(CanExport));
		ExportJsonCommand.NotifyCanExecuteChanged();
		// var inputs = BuildInputs();
		// var (ok, msg) = _engine.ValidateInputs(inputs);
		// if (!ok) { ValidationMessage = msg; return; }
		//

		var surveys = State.Surveys;
		_trajectory.SetSurveys(surveys);
		var geom = new GeometryService(State.DrillString, State.Annulus); // fresh snapshot


		var results = _engine.Run(new NumericalTripModelService.TripInput
		{
			TvdOfMd = md => _trajectory.TvdFromMd(md), // a delegate
			ShoeTvd_m = _trajectory.TvdFromMd(State.DrillString.Max(x => x.ToMD_m)),
			StartBitMD_m = State.Settings.StartMD_m,
			EndMD_m = State.Settings.EndMD_m,
			Step_m = State.Settings.Step_m,
			BaseMudDensity_kgpm3 = State.Settings.BaseMudDensity_kgpm3,
			SlugDensity_kgpm3 = State.Slug.Density_kgpm3,
			SlugPlaceAtMD_m = State.Slug.PlaceAtMD_m,
			SlugTotalVolume_m3 = State.Slug.TotalVolume_m3,
			BackfillDensity_kgpm3 = State.Backfill.BackfillDensity_kgpm3,
			FixedBackfillVolume_m3 = State.Backfill.FixedVolume_m3,
			SwitchToBaseAfterFixed = State.Backfill.SwitchToBaseAfterFixed,
			TargetESDAtBit_kgpm3 = State.Settings.PorePressurePlusOverKill_kgpm3,
			InitialSABP_kPa = State.Settings.InitialSABP_kPa,
			PipeDisplacement_m3 = (from, to) => PipeDispFromSections(State.DrillString, from, to),
			CrackFloatPressure_kPa = State.Settings.CrackFloatsPressure_kPa,
			SkipSlugEqualizationInSimulation = !State.Settings.UsePredictedPillDrop,
			MeasuredPitGainAtStart_m3 = State.Settings.UserPitGainFromSlug
		}, geom);

		Steps = new ObservableCollection<TripStep>(results);
		Log($"Run() — produced {results.Count} steps.");
		if (results.Count > 0)
		{
			var last = results[^1];
			Log($"Run() — end: BitTVD={last.BitTVD_m:F0} m, SABP={last.SABP_kPa:F0} kPa, ESD@TD={last.ESDatTD_kgpm3:F1} kg/m³, ESD@Bit={last.ESDatBit_kgpm3:F1} kg/m³");
		}

		// Build once, off-UI (or on UI, but in memory first)
		var vmList = new List<TripStepRowVM>(results.Count);

		for (int i = 0; i < results.Count; i++)
		{
			try
			{
				vmList.Add(new TripStepRowVM(results[i]));
			}
			catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine($"VM build failed at index {i}: {ex}");
				throw; // keep this during debugging so you see the real stack
			}
		}

		// Now assign to the property the CollectionView binds to
		DebugSteps = new ObservableCollection<TripStepRowVM>(vmList);
		OnPropertyChanged(nameof(DebugSteps));
	}

	[RelayCommand(CanExecute = nameof(CanRun))]
	private void RunSlugPulseSim()
	{
		Log("RunSlugPulseSim() — starting");
		_lastExport = null;
		OnPropertyChanged(nameof(CanExport));
		ExportJsonCommand.NotifyCanExecuteChanged();
		var surveys = State.Surveys;
		_trajectory.SetSurveys(surveys);
		var geom = new GeometryService(State.DrillString, State.Annulus); // fresh snapshot

		var startBit = State.Settings.StartMD_m;
		var endBit = State.Settings.EndMD_m;
		var tvdOfShoe = _trajectory.TvdFromMd(1111);
		var baseRho = State.Settings.BaseMudDensity_kgpm3;
		var slugRho = State.Slug.Density_kgpm3;
		var slugTopMd = State.Slug.PlaceAtMD_m;
		var slugVol = State.Slug.TotalVolume_m3;
		var killRho = State.Backfill.BackfillDensity_kgpm3;
		var fixedKillVol = State.Backfill.FixedVolume_m3;
		var switchToBaseAfterFixed = State.Backfill.SwitchToBaseAfterFixed;
		var targetEcd = State.Settings.PorePressurePlusOverKill_kgpm3;
		var initialSabp = State.Settings.InitialSABP_kPa;
		var step_m = State.Settings.Step_m;

		var crack_kPa = State.Settings.CrackFloatsPressure_kPa;

		Log($"Sim inputs: step={step_m} m, SABP0={initialSabp:F0} kPa, base={baseRho:F0}, slug={slugRho:F0}@{slugTopMd:F0}m V={slugVol:F2} m³, kill={killRho:F0} (fixed={fixedKillVol:F2} m³, switchBase={switchToBaseAfterFixed}), crack={crack_kPa:F0} kPa");

		var runner = new SlugPulseTripService();
		var results = runner.Run(new SlugPulseTripService.Input
		{
			TvdOfMd = md => _trajectory.TvdFromMd(md),
			StartBitMD_m = startBit,
			EndMD_m = endBit,
			ShoeTvd_m = tvdOfShoe,
			BaseMudDensity_kgpm3 = baseRho,
			SlugDensity_kgpm3 = slugRho,
			SlugPlaceAtMD_m = slugTopMd,
			SlugTotalVolume_m3 = slugVol,
			BackfillDensity_kgpm3 = killRho,
			FixedBackfillVolume_m3 = fixedKillVol,
			SwitchToBaseAfterFixed = switchToBaseAfterFixed,
			TargetESDAtBit_kgpm3 = targetEcd,
			InitialSABP_kPa = initialSabp,
			Step_m = step_m,
			HoistSpeed_m_per_min = 10,
			CrackFloatPressure_kPa = crack_kPa,
			ReseatFloatPressure_kPa = crack_kPa * 0.6,
			BitFlowArea_m2 = 2.5e-4,
			BitDischargeCoeff = 0.62,
			MaxDumpFracPerStep = 0.5,
			SkipSlugEqualizationInSimulation = false,
			HoldSABPOpen = false,
			UseSwabAssistOnCrack = true,
			// NEW (optional)
			EmitSnapshots = false, // keep on for UI
			EmitDebugKVs = false, // keep on for UI
			SwabEveryNSteps = 1 // 1 = every step (or 5/10 to lighten CPU)
		}, geom);

		Steps = new ObservableCollection<TripStep>(results);
		Log($"RunSlugPulseSim() — produced {results.Count} steps.");
		if (results.Count > 0)
		{
			var first = results[0];
			var last  = results[^1];
			Log($"Start: BitMD={first.BitMD_m:F0} m, BitTVD={first.BitTVD_m:F0} m");
			Log($"End:   BitMD={last.BitMD_m:F0} m, BitTVD={last.BitTVD_m:F0} m, SABP={last.SABP_kPa:F0} kPa, ESD@TD={last.ESDatTD_kgpm3:F1} kg/m³, BackfillRemain={last.BackfillRemaining_m3:F2} m³");
		}

		// Build once, off-UI (or on UI, but in memory first)
		var vmList = new List<TripStepRowVM>(results.Count);

		for (int i = 0; i < results.Count; i++)
		{
			try
			{
				vmList.Add(new TripStepRowVM(results[i]));
			}
			catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine($"VM build failed at index {i}: {ex}");
				throw; // keep this during debugging so you see the real stack
			}
		}

		DebugSteps = new ObservableCollection<TripStepRowVM>(vmList);
		OnPropertyChanged(nameof(DebugSteps));
	}

	[RelayCommand(CanExecute = nameof(CanRun))]
	private void RunSlugPulseOptimize()
	{
		Log("RunSlugPulseOptimize() — starting");
		var surveys = State.Surveys;
		_trajectory.SetSurveys(surveys);
		var geom = new GeometryService(State.DrillString, State.Annulus);

		var baseInput = new SlugPulseTripService.Input
		{
			TvdOfMd = md => _trajectory.TvdFromMd(md),
			StartBitMD_m = State.Settings.StartMD_m,
			EndMD_m = State.Settings.EndMD_m,
			ShoeTvd_m = _trajectory.TvdFromMd(State.DrillString.Max(x => x.ToMD_m)),

			BaseMudDensity_kgpm3 = State.Settings.BaseMudDensity_kgpm3,

			SlugDensity_kgpm3 = State.Slug.Density_kgpm3,
			SlugPlaceAtMD_m = State.Slug.PlaceAtMD_m,
			SlugTotalVolume_m3 = State.Slug.TotalVolume_m3,

			BackfillDensity_kgpm3 = State.Backfill.BackfillDensity_kgpm3,
			FixedBackfillVolume_m3 = State.Backfill.FixedVolume_m3,
			SwitchToBaseAfterFixed = State.Backfill.SwitchToBaseAfterFixed,

			TargetESDAtBit_kgpm3 = State.Settings.PorePressurePlusOverKill_kgpm3,
			InitialSABP_kPa = State.Settings.InitialSABP_kPa,

			Step_m = Math.Clamp(State.Settings.Step_m, 10, 25),
			HoistSpeed_m_per_min = 10,

			CrackFloatPressure_kPa = State.Settings.CrackFloatsPressure_kPa,
			ReseatFloatPressure_kPa = State.Settings.CrackFloatsPressure_kPa * 0.1,
			BitFlowArea_m2 = 2.5e-4,
			BitDischargeCoeff = 0.62,
			MaxDumpFracPerStep = 0.25,

			SkipSlugEqualizationInSimulation = false,
			HoldSABPOpen = true,
			UseSwabAssistOnCrack = false,

			// NEW (recommended for optimizer)
			EmitSnapshots = false, // speed
			EmitDebugKVs = false, // speed
			SwabEveryNSteps = 0 // disable swab calc in scoring pass
		};
		Log($"BaseRun: step={baseInput.Step_m} m, HoldSABPOpen={baseInput.HoldSABPOpen}, SABP0={baseInput.InitialSABP_kPa:F0} kPa, base={baseInput.BaseMudDensity_kgpm3:F0}, slug0={baseInput.SlugDensity_kgpm3:F0}, kill0={baseInput.BackfillDensity_kgpm3:F0}, crack={baseInput.CrackFloatPressure_kPa:F0} kPa");

		var opt = new SlugPulseTripService.OptimizeInput
		{
			BaseRun = baseInput,
			SlugMin_kgpm3 = Math.Max(State.Settings.BaseMudDensity_kgpm3 + 25, baseInput.SlugDensity_kgpm3 - 150),
			SlugMax_kgpm3 = Math.Min(2300, baseInput.SlugDensity_kgpm3 + 150),
			SlugStep_kgpm3 = 5,
			KillMin_kgpm3 = Math.Max(State.Settings.BaseMudDensity_kgpm3, baseInput.BackfillDensity_kgpm3 - 150),
			KillMax_kgpm3 = Math.Min(2300, baseInput.BackfillDensity_kgpm3 + 150),
			KillStep_kgpm3 = 5,
			TargetESD_Tol_kgpm3 = 0.25,

			// weights (tune to taste)
			W_Dump_m3 = 1.0,
			W_Topup_m3 = 1.0,
			W_WetFill_m3 = 1.5,
			W_SABP_kPa = 0.02,
			W_ESD_kgpm3 = 500.0
		};
		Log($"Search: Slug=[{opt.SlugMin_kgpm3:F0}..{opt.SlugMax_kgpm3:F0}]@{opt.SlugStep_kgpm3:F0}, Kill=[{opt.KillMin_kgpm3:F0}..{opt.KillMax_kgpm3:F0}]@{opt.KillStep_kgpm3:F0}, Tol={opt.TargetESD_Tol_kgpm3:F2}");

		var svc = new SlugPulseTripService();
		var (report, bestRun) =
			svc.OptimizeThenRun(opt, geom); // re-runs best with snapshots on by default (your UI run can do that)
		Log("Optimize finished.");
		Log($"Best: slug={report.BestSlug_kgpm3:F0} kg/m³, kill={report.BestKill_kgpm3:F0} kg/m³, dump={report.TotalDump_m3:F2} m³, wet={report.TotalWetFill_m3:F2} m³, avg SABP={report.AvgSABP_kPa:F0} kPa, TD ESD={report.FinalESD_TD_kgpm3:F1} kg/m³, steps={bestRun.Count}");
		if (bestRun.Count > 0)
		{
			var last = bestRun[^1];
			Log($"Best run end: BitTVD={last.BitTVD_m:F0} m, SABP={last.SABP_kPa:F0} kPa, ESD@TD={last.ESDatTD_kgpm3:F1} kg/m³, BackfillRemain={last.BackfillRemaining_m3:F2} m³");
		}
		
		Log("Re-running winner with SABP control (HoldSABPOpen=false) + full snapshots...");

        // Build a presentation-ready input (we may tweak BackfillDensity below after a trim pass)
        var finalInput = new SlugPulseTripService.Input
        {
            // geometry & mapping
            TvdOfMd = baseInput.TvdOfMd,
            StartBitMD_m = baseInput.StartBitMD_m,
            EndMD_m = baseInput.EndMD_m,
            ShoeTvd_m = baseInput.ShoeTvd_m,

            // fluids
            BaseMudDensity_kgpm3 = baseInput.BaseMudDensity_kgpm3,
            SlugDensity_kgpm3 = report.BestSlug_kgpm3,          // <-- winner
            SlugPlaceAtMD_m = baseInput.SlugPlaceAtMD_m,
            SlugTotalVolume_m3 = baseInput.SlugTotalVolume_m3,
            BackfillDensity_kgpm3 = report.BestKill_kgpm3,      // <-- will be trimmed below
            FixedBackfillVolume_m3 = baseInput.FixedBackfillVolume_m3,
            SwitchToBaseAfterFixed = baseInput.SwitchToBaseAfterFixed,

            // control targets
            TargetESDAtBit_kgpm3 = baseInput.TargetESDAtBit_kgpm3,
            InitialSABP_kPa = baseInput.InitialSABP_kPa,

            // stepping & dynamics for the **final** presentation run
            Step_m = State.Settings.Step_m,                     // use the UI step for display
            HoistSpeed_m_per_min = baseInput.HoistSpeed_m_per_min,
            CrackFloatPressure_kPa = baseInput.CrackFloatPressure_kPa,
            ReseatFloatPressure_kPa = baseInput.ReseatFloatPressure_kPa,
            BitFlowArea_m2 = baseInput.BitFlowArea_m2,
            BitDischargeCoeff = baseInput.BitDischargeCoeff,
            MaxDumpFracPerStep = baseInput.MaxDumpFracPerStep,

            // behavior toggles
            SkipSlugEqualizationInSimulation = baseInput.SkipSlugEqualizationInSimulation,
            HoldSABPOpen = false,                               // <-- IMPORTANT: let SABP do its job
            UseSwabAssistOnCrack = baseInput.UseSwabAssistOnCrack,

            // visuals/diagnostics on for this final run
            EmitSnapshots = true,
            EmitDebugKVs = true,
            SwabEveryNSteps = 1
        };

        // ---- fast helper to evaluate a given kill density (no snapshots, coarser step) ----
        List<TripStep> RunOnce(double kill, bool fast)
        {
            var input = new SlugPulseTripService.Input
            {
                // geometry & mapping
                TvdOfMd = finalInput.TvdOfMd,
                StartBitMD_m = finalInput.StartBitMD_m,
                EndMD_m = finalInput.EndMD_m,
                ShoeTvd_m = finalInput.ShoeTvd_m,

                // fluids (slug fixed; kill varied)
                BaseMudDensity_kgpm3 = finalInput.BaseMudDensity_kgpm3,
                SlugDensity_kgpm3 = finalInput.SlugDensity_kgpm3,
                SlugPlaceAtMD_m = finalInput.SlugPlaceAtMD_m,
                SlugTotalVolume_m3 = finalInput.SlugTotalVolume_m3,
                BackfillDensity_kgpm3 = kill,
                FixedBackfillVolume_m3 = finalInput.FixedBackfillVolume_m3,
                SwitchToBaseAfterFixed = finalInput.SwitchToBaseAfterFixed,

                // control targets
                TargetESDAtBit_kgpm3 = finalInput.TargetESDAtBit_kgpm3,
                InitialSABP_kPa = finalInput.InitialSABP_kPa,

                // dynamics (faster if requested)
                Step_m = fast ? Math.Clamp(State.Settings.Step_m, 10, 25) : State.Settings.Step_m,
                HoistSpeed_m_per_min = finalInput.HoistSpeed_m_per_min,
                CrackFloatPressure_kPa = finalInput.CrackFloatPressure_kPa,
                ReseatFloatPressure_kPa = finalInput.ReseatFloatPressure_kPa,
                BitFlowArea_m2 = finalInput.BitFlowArea_m2,
                BitDischargeCoeff = finalInput.BitDischargeCoeff,
                MaxDumpFracPerStep = finalInput.MaxDumpFracPerStep,

                // behavior toggles
                SkipSlugEqualizationInSimulation = finalInput.SkipSlugEqualizationInSimulation,
                HoldSABPOpen = false,
                UseSwabAssistOnCrack = finalInput.UseSwabAssistOnCrack,

                // visuals
                EmitSnapshots = !fast,
                EmitDebugKVs = !fast,
                SwabEveryNSteps = fast ? 0 : 1
            };
            return svc.Run(input, geom);
        }

        // ---- bisection on kill density to target ~0 kPa final SABP ----
        double tolSabp = 10.0;   // acceptable residual at surface
        int maxIter = 12;
        double baseKill = report.BestKill_kgpm3;
        double kLo = Math.Max(finalInput.BaseMudDensity_kgpm3, baseKill - 40);
        double kHi = Math.Min(2300, baseKill + 40);

        var runLo = RunOnce(kLo, fast: true);
        var runHi = RunOnce(kHi, fast: true);
        double sLo = runLo[^1].SABP_kPa;
        double sHi = runHi[^1].SABP_kPa;

        if (Math.Sign(sLo) == Math.Sign(sHi))
        {
            // expand the bracket once
            kLo = Math.Max(finalInput.BaseMudDensity_kgpm3, baseKill - 80);
            kHi = Math.Min(2300, baseKill + 80);
            runLo = RunOnce(kLo, fast: true);
            runHi = RunOnce(kHi, fast: true);
            sLo = runLo[^1].SABP_kPa;
            sHi = runHi[^1].SABP_kPa;
        }

        List<TripStep> trimmedRun = null;
        double bestKill = baseKill;

        if (Math.Sign(sLo) != Math.Sign(sHi))
        {
            for (int it = 0; it < maxIter; it++)
            {
                double kMid = 0.5 * (kLo + kHi);
                var runMid = RunOnce(kMid, fast: true);
                double sMid = runMid[^1].SABP_kPa;
                Log($"Kill trim it={it}: kLo={kLo:F1} ({sLo:F1} kPa), kMid={kMid:F1} ({sMid:F1} kPa), kHi={kHi:F1} ({sHi:F1} kPa)");

                if (Math.Abs(sMid) <= tolSabp)
                {
                    bestKill = kMid;
                    trimmedRun = runMid;
                    break;
                }

                if (Math.Sign(sMid) == Math.Sign(sLo)) { kLo = kMid; sLo = sMid; runLo = runMid; }
                else { kHi = kMid; sHi = sMid; runHi = runMid; }

                // track current best end
                bestKill = Math.Abs(sLo) < Math.Abs(sHi) ? kLo : kHi;
                trimmedRun = Math.Abs(sLo) < Math.Abs(sHi) ? runLo : runHi;
            }
        }
        else
        {
            // no straddle: take the end with smaller |SABP|
            if (Math.Abs(sLo) <= Math.Abs(sHi)) { bestKill = kLo; trimmedRun = runLo; }
            else { bestKill = kHi; trimmedRun = runHi; }
            Log("Kill trim: bracket did not straddle 0; using end with smaller |SABP|.");
        }

        // Final presentation run with bestKill
        finalInput.BackfillDensity_kgpm3 = bestKill;
        finalInput.Step_m = State.Settings.Step_m;
        finalInput.EmitSnapshots = true;
        finalInput.EmitDebugKVs = true;
        finalInput.SwabEveryNSteps = 1;

        var finalResults = svc.Run(finalInput, geom);
        Log($"Final rerun (after trim): steps={finalResults.Count}, last SABP={finalResults[^1].SABP_kPa:F0} kPa, ESD@TD={finalResults[^1].ESDatTD_kgpm3:F1} kg/m³, bestKill={bestKill:F1} kg/m³");

        // Apply winners to state (for UI)
        State.Slug.Density_kgpm3 = report.BestSlug_kgpm3;
        State.Backfill.BackfillDensity_kgpm3 = bestKill;

        // Show the optimized run
        Steps = new ObservableCollection<TripStep>(finalResults);

        // (Optional) a quick summary string for the UI
        ValidationMessage = $"Best slug={report.BestSlug_kgpm3:F0} kg/m³, " +
                            $"kill={bestKill:F0} kg/m³ (trimmed), " +
                            $"dump={report.TotalDump_m3:F2} m³, " +
                            $"wet={report.TotalWetFill_m3:F2} m³, " +
                            $"avg SABP={report.AvgSABP_kPa:F0} kPa, " +
                            $"TD ESD={report.FinalESD_TD_kgpm3:F0} kg/m³";

        // Rebuild the debug rows for the UI
        var vmListFinal = new List<TripStepRowVM>(finalResults.Count);
        for (int i = 0; i < finalResults.Count; i++) vmListFinal.Add(new TripStepRowVM(finalResults[i]));
        DebugSteps = new ObservableCollection<TripStepRowVM>(vmListFinal);
        OnPropertyChanged(nameof(DebugSteps));
	}

	[RelayCommand(CanExecute = nameof(CanRun))]
	private void RunBaseFirstTripService()
    {
        Log("RunBaseFirstTripService() — starting (advanced float model)");

        _lastExport = null;
        OnPropertyChanged(nameof(CanExport));
        ExportJsonCommand.NotifyCanExecuteChanged();

        var surveys = State.Surveys;
        _trajectory.SetSurveys(surveys);
        var geom = new GeometryService(State.DrillString, State.Annulus);

        double startBit = State.Settings.StartMD_m;
        double endBit = State.Settings.EndMD_m;
        double shoeTvd = _trajectory.TvdFromMd(State.DrillString.Max(x => x.ToMD_m));
        double killSwitchStart = State.Backfill.SwitchToKillAtMD_m ?? startBit;
        double? switchBackToBase = State.Backfill.SwitchBackToBaseAtMD_m;

        var input = new AdvancedTripModelService.Input
        {
            TvdOfMd = md => _trajectory.TvdFromMd(md),
            ShoeTvd_m = shoeTvd,
            StartBitMD_m = startBit,
            EndMD_m = endBit,
            Step_m = State.Settings.Step_m,

            BaseMudDensity_kgpm3 = State.Settings.BaseMudDensity_kgpm3,
            SlugDensity_kgpm3 = State.Slug.Density_kgpm3,
            SlugPlaceAtMD_m = State.Slug.PlaceAtMD_m,
            SlugTotalVolume_m3 = State.Slug.TotalVolume_m3,

            BackfillDensity_kgpm3 = State.Backfill.BackfillDensity_kgpm3,
            FixedBackfillVolume_m3 = State.Backfill.FixedVolume_m3,
            SwitchToBaseAfterFixed = State.Backfill.SwitchToBaseAfterFixed,

            TargetESDAtBit_kgpm3 = State.Settings.PorePressurePlusOverKill_kgpm3,
            InitialSABP_kPa = State.Settings.InitialSABP_kPa,
            HoldSABPOpen = false,

            CrackFloatPressure_kPa = State.Settings.CrackFloatsPressure_kPa,
            ReseatFloatPressure_kPa = State.Settings.CrackFloatsPressure_kPa * 0.1,

            SkipSlugEqualizationInSimulation = !State.Settings.UsePredictedPillDrop,
            MeasuredPitGainAtStart_m3 = State.Settings.UserPitGainFromSlug,

            BaseFirstUntilSlugDepth = true,
            SwitchToKillAtMD_m = killSwitchStart,
            SwitchBackToBaseAtMD_m = switchBackToBase,

            EmitSnapshots = true,
            EmitDebugKVs = true,
            SabpMax_kPa = double.PositiveInfinity,
            UseSlugPulse = true,
            MaxDumpLenPerCrack_m = 0.0,
            DebugCsv = true,
            MergePocketSameRho = true
        };

        var svc = new AdvancedTripModelService();
        var results = svc.Run(input, geom);

        var vmList = new List<TripStepRowVM>(results.Count);
        for (int i = 0; i < results.Count; i++)
        {
            try { vmList.Add(new TripStepRowVM(results[i])); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VM build failed at index {i}: {ex}");
                throw;
            }
        }

        Steps = new ObservableCollection<TripStep>(results);

        var snapshot = new TripRunInputSnapshot
        {
            StartBitMD_m = startBit,
            EndMD_m = endBit,
            Step_m = State.Settings.Step_m,
            BaseMudDensity_kgpm3 = State.Settings.BaseMudDensity_kgpm3,
            TargetESDAtBit_kgpm3 = State.Settings.PorePressurePlusOverKill_kgpm3,
            InitialSABP_kPa = State.Settings.InitialSABP_kPa,
            CrackFloatPressure_kPa = State.Settings.CrackFloatsPressure_kPa,
            HoldSABPOpen = State.Settings.HoldSABPConstant,
            SwitchToBaseAfterFixed = State.Backfill.SwitchToBaseAfterFixed,
            SwitchToKillAtMD_m = killSwitchStart,
            SwitchBackToBaseAtMD_m = switchBackToBase,
            Slug = new SlugPlanSnapshot
            {
                Density_kgpm3 = State.Slug.Density_kgpm3,
                PlaceAtMD_m = State.Slug.PlaceAtMD_m,
                TotalVolume_m3 = State.Slug.TotalVolume_m3
            },
            Backfill = new BackfillPlanSnapshot
            {
                FixedVolume_m3 = State.Backfill.FixedVolume_m3,
                BackfillDensity_kgpm3 = State.Backfill.BackfillDensity_kgpm3
            }
        };

        const double recommendationTolerance = 0.25;
        var recommendation = TripRunAnalyzer.Analyze(results, snapshot.TargetESDAtBit_kgpm3, recommendationTolerance);

        // if (recommendation.KillStartMD_m.HasValue)
        //     State.Backfill.SwitchToKillAtMD_m = recommendation.KillStartMD_m;
        // if (recommendation.KillStopMD_m.HasValue)
        //     State.Backfill.SwitchBackToBaseAtMD_m = recommendation.KillStopMD_m;

        var lastStep = results.Count > 0 ? results[^1] : null;
        string summary = lastStep is null
            ? "No steps produced."
            : $"Final SABP={lastStep.SABP_kPa:F0} kPa, ESD@TD={lastStep.ESDatTD_kgpm3:F1} kg/m³, Backfill remaining={lastStep.BackfillRemaining_m3:F2} m³.";

        ValidationMessage = $"{summary}{Environment.NewLine}Recommendation: {recommendation.Summary}";

        _lastExport = new TripRunExportBundle(snapshot, recommendation, results);
        OnPropertyChanged(nameof(CanExport));
        ExportJsonCommand.NotifyCanExecuteChanged();

        DebugSteps = new ObservableCollection<TripStepRowVM>(vmList);
        OnPropertyChanged(nameof(DebugSteps));
    }


	[RelayCommand(CanExecute = nameof(CanExport))]
	private async Task ExportJsonAsync()
	{
		if (_lastExport is null)
		{
			ValidationMessage = "No simulation run available for export.";
			return;
		}

		try
		{
			var export = TripRunExportFactory.Create(
				_lastExport.Input,
				_lastExport.Recommendation,
				_lastExport.Steps,
				scenario: "BaseFirstTrip");

			var json = JsonSerializer.Serialize(export, new JsonSerializerOptions
			{
				WriteIndented = true
			});

			var fileName = $"TripRun_{DateTime.Now:yyyyMMdd_HHmm}.json";
			var path = Path.Combine(FileSystem.CacheDirectory, fileName);
			File.WriteAllText(path, json);

			await Share.RequestAsync(new ShareFileRequest
			{
				Title = "Share Trip Run",
				File = new ShareFile(path)
			});

			ValidationMessage = $"Exported trip run to {fileName}.";
		}
		catch (Exception ex)
		{
			ValidationMessage = $"Export failed: {ex.Message}";
		}
	}

	private static double PipeDispFromSections(
		IReadOnlyList<JoshWellControl.Models.DrillStringSection> sections,
		double fromMD, double toMD)
	{
		if (toMD < fromMD) (fromMD, toMD) = (toMD, fromMD);

		double total_m3 = 0.0;
		foreach (var s in sections)
		{
			// overlap of [fromMD,toMD] with this section
			double a = Math.Max(fromMD, s.FromMD_m);
			double b = Math.Min(toMD, s.ToMD_m);
			if (b <= a) continue;

			double od_m = (s.Tubular?.OuterDiameter_mm ?? 0) / 1000.0;
			double id_m = (s.Tubular?.InnerDiameter_mm ?? 0) / 1000.0;
			double area_m2 = Math.PI * 0.25 * (od_m * od_m - id_m * id_m);
			total_m3 += area_m2 * (b - a);
		}

		return total_m3;
	}

	[RelayCommand]
	private void Clear()
	{
		Steps.Clear();
		DebugSteps.Clear();
		ValidationMessage = "Cleared.";
		_lastExport = null;
		OnPropertyChanged(nameof(CanExport));
		ExportJsonCommand.NotifyCanExecuteChanged();
	}

	private TripInputs BuildInputs() => new TripInputs
	{
		Surveys = State.Surveys,
		DrillString = State.DrillString,
		Annulus = State.Annulus,
		Slug = State.Slug,
		Backfill = State.Backfill,
		Settings = State.Settings,
		Window = State.Window,
		HoleBottomMD_m = State.DrillString.Max(x => x.ToMD_m),
	};
}

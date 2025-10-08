using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;
using JoshWellControl.Services;

namespace JoshWellControl.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;
using System.Collections.ObjectModel;

public sealed partial class SimulationViewModel : StateBackedViewModel
{
	[ObservableProperty] private ObservableCollection<TripStep> steps = new();
	[ObservableProperty] private ObservableCollection<TripStepRowVM> debugSteps = new();
	[ObservableProperty] private bool canRun = true;
	[ObservableProperty] private string validationMessage = "";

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
			UseSwabAssistOnCrack = true
		}, geom);

		Steps = new ObservableCollection<TripStep>(results);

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

			Step_m = State.Settings.Step_m,
			HoistSpeed_m_per_min = 10,

			CrackFloatPressure_kPa = State.Settings.CrackFloatsPressure_kPa,
			ReseatFloatPressure_kPa = State.Settings.CrackFloatsPressure_kPa * 0.6,
			BitFlowArea_m2 = 2.5e-4,
			BitDischargeCoeff = 0.62,
			MaxDumpFracPerStep = 1.0,

			SkipSlugEqualizationInSimulation = false,
			HoldSABPOpen = false,
			UseSwabAssistOnCrack = true
		};

		var opt = new SlugPulseTripService.OptimizeInput
		{
			BaseRun = baseInput,

			// pick sensible ranges around current picks
			SlugMin_kgpm3 = Math.Max(State.Settings.BaseMudDensity_kgpm3 + 50, baseInput.SlugDensity_kgpm3 - 100),
			SlugMax_kgpm3 = 2200,
			SlugStep_kgpm3 = 5,

			KillMin_kgpm3 = Math.Max(State.Settings.BaseMudDensity_kgpm3, baseInput.BackfillDensity_kgpm3 - 80),
			KillMax_kgpm3 = baseInput.BackfillDensity_kgpm3 + 80,
			KillStep_kgpm3 = 5,

			TargetESD_Tol_kgpm3 = 1,

			// scoring tastes (tune later)
			W_Dump_m3 = 1.0, // prefer more slug dumped to annulus
			W_Topup_m3 = 1.0, // dislike topping up
			W_WetFill_m3 = 1.5, // especially dislike wet-pipe topup
			W_SABP_kPa = 0.02, // prefer lower SABP on average
			W_ESD_kgpm3 = 500.0 // penalize being off target ESD
		};

		var svc = new SlugPulseTripService();
		var (report, bestRun) = svc.OptimizeThenRun(opt, geom);

		// Apply the winning densities to UI state (optional)
		State.Slug.Density_kgpm3 = report.BestSlug_kgpm3;
		State.Backfill.BackfillDensity_kgpm3 = report.BestKill_kgpm3;

		// Show the optimized run
		Steps = new ObservableCollection<TripStep>(bestRun);

		// (Optional) a quick summary string for the UI
		ValidationMessage = $"Best slug={report.BestSlug_kgpm3:F0} kg/m³, " +
		                   $"kill={report.BestKill_kgpm3:F0} kg/m³, " +
		                   $"dump={report.TotalDump_m3:F2} m³, " +
		                   $"wet={report.TotalWetFill_m3:F2} m³, " +
		                   $"avg SABP={report.AvgSABP_kPa:F0} kPa, " +
		                   $"TD ESD={report.FinalESD_TD_kgpm3:F0} kg/m³";

		// If you also keep DebugSteps (row VMs) like in your RunSlugPulseSim():
		var vmList = new List<TripStepRowVM>(bestRun.Count);
		for (int i = 0; i < bestRun.Count; i++) vmList.Add(new TripStepRowVM(bestRun[i]));
		DebugSteps = new ObservableCollection<TripStepRowVM>(vmList);
		OnPropertyChanged(nameof(DebugSteps));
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
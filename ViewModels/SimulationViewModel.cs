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

	public SimulationViewModel(INumericalTripModelService engine, ProjectState state, TrajectoryService trajectory, DefaultsService storage) : base(state, storage)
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
			TvdOfMd = md => _trajectory.TvdFromMd(md),  // a delegate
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
			double b = Math.Min(toMD,   s.ToMD_m);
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
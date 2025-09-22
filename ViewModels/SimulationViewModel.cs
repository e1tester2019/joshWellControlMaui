using JoshWellControl.Models;
using JoshWellControl.Services;

namespace JoshWellControl.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;
using System.Collections.ObjectModel;

public sealed partial class SimulationViewModel : ObservableObject
{
	[ObservableProperty] private ObservableCollection<TripStep> steps = new();
	[ObservableProperty] private bool canRun = true;
	[ObservableProperty] private string validationMessage = "";

	private readonly INumericalTripModelService _engine;
	private readonly ProjectState _state;
	private readonly TrajectoryService _trajectory;

	public SimulationViewModel(INumericalTripModelService engine, ProjectState state, TrajectoryService trajectory)
	{
		_engine = engine;
		_state = state;
		_trajectory = trajectory;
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
		
		var surveys = _state.Surveys;
		_trajectory.SetSurveys(surveys);
		
		var results = _engine.Run(new NumericalTripModelService.TripInput
		{
			TvdOfMd = md => _trajectory.TvdFromMd(md),  // a delegate
			ShoeTvd_m = _trajectory.TvdFromMd(_state.DrillString.Max(x => x.ToMD_m)), 
			StartBitMD_m = _state.Settings.StartMD_m,
			EndMD_m = _state.Settings.EndMD_m,
			Step_m = _state.Settings.Step_m,
			BaseMudDensity_kgpm3 = _state.Settings.BaseMudDensity_kgpm3,
			SlugDensity_kgpm3 = _state.Slug.Density_kgpm3,
			SlugPlaceAtMD_m = _state.Slug.PlaceAtMD_m,
			SlugTotalVolume_m3 = _state.Slug.TotalVolume_m3,
			BackfillDensity_kgpm3 = _state.Backfill.BackfillDensity_kgpm3,
			FixedBackfillVolume_m3 = _state.Backfill.FixedVolume_m3,
			SwitchToBaseAfterFixed = _state.Backfill.SwitchToBaseAfterFixed,
			TargetESDAtBit_kgpm3 = _state.Settings.PorePressurePlusOverKill_kgpm3,
			InitialSABP_kPa = _state.Settings.InitialSABP_kPa
		});
		
		Steps = new ObservableCollection<TripStep>(results);
	}

	[RelayCommand]
	private void Clear()
	{
		Steps.Clear();
		ValidationMessage = "Cleared.";
	}

	private TripInputs BuildInputs() => new TripInputs
	{
		Surveys = _state.Surveys,
		DrillString = _state.DrillString,
		Annulus = _state.Annulus,
		Slug = _state.Slug,
		Backfill = _state.Backfill,
		Settings = _state.Settings,
		Window = _state.Window,
	};
}
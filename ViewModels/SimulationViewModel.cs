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
	[ObservableProperty] private ObservableCollection<Models.TripStep> steps = new();
	[ObservableProperty] private bool canRun = true;
	[ObservableProperty] private string validationMessage = "";

	private readonly INumericalTripModelService _engine;
	private readonly ProjectState _state;

	public SimulationViewModel(INumericalTripModelService engine, ProjectState state)
	{
		_engine = engine;
		_state = state;
	}

	[RelayCommand]
	private void Validate()
	{
		var inputs = BuildInputs();
		var (ok, msg) = _engine.ValidateInputs(inputs);
		CanRun = ok;
		ValidationMessage = msg;
	}

	[RelayCommand(CanExecute = nameof(CanRun))]
	private void Run()
	{
		var inputs = BuildInputs();
		var (ok, msg) = _engine.ValidateInputs(inputs);
		if (!ok) { ValidationMessage = msg; return; }

		Steps = new ObservableCollection<TripStep>(_engine.Run(inputs));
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
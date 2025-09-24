using CommunityToolkit.Mvvm.Messaging;
using JoshWellControl.Models;
using JoshWellControl.Services;

namespace JoshWellControl.ViewModels;

public sealed class ProjectViewModel : StateBackedViewModel
{
	// Child VMs share the SAME ProjectState
	public DrillStringViewModel DrillString { get; }
	public AnnulusViewModel     Annulus     { get; }
	public SurveysViewModel     Surveys     { get; }
	public TripPlanViewModel    TripPlan    { get; }
	public SimulationViewModel  Simulation  { get; }
	
	public WindowViewModel      Window     { get; }

	public ProjectViewModel(ProjectState state,
		DefaultsService storage,
		ITrajectoryService traj,
		INumericalTripModelService engine,
		IMessenger? bus = null)
		: base(state, storage, bus)
	{
		// pass the same ProjectState down
		DrillString = new DrillStringViewModel(state, storage);
		Annulus     = new AnnulusViewModel(state, storage);
		Surveys     = new SurveysViewModel(traj, state, storage);
		TripPlan    = new TripPlanViewModel(state, storage);
		Simulation  = new SimulationViewModel(engine, state, (TrajectoryService)traj, storage);
	}

	public override void LoadFromState()
	{
		// Typically child VMs pull directly in their constructors,
		// but call these if you want explicit refresh points:
		DrillString.LoadFromState();
		Annulus.LoadFromState();
		Surveys.LoadFromState();
		TripPlan.LoadFromState();
		// Simulation usually doesn’t mirror state until Run
	}

	public override void FlushToState()
	{
		// Push everything back
		DrillString.FlushToState();
		Annulus.FlushToState();
		Surveys.FlushToState();
		TripPlan.FlushToState();
		Window.FlushToState();
		Save();
	}
}
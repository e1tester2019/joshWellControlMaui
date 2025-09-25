using System;
using System.Linq;
using CommunityToolkit.Mvvm.Messaging;
using JoshWellControl.Models;
using JoshWellControl.Services;

namespace JoshWellControl.ViewModels;

public sealed class ProjectViewModel : StateBackedViewModel
{
	// Child VMs share the SAME ProjectState
	public DrillStringViewModel DrillString { get; }
	public AnnulusViewModel Annulus { get; }
	public SurveysViewModel Surveys { get; }
	public TripPlanViewModel TripPlan { get; }
	public SimulationViewModel Simulation { get; }
	public WindowViewModel Window { get; }

	public ProjectViewModel(
		ProjectState state,
		DefaultsService storage,
		ITrajectoryService traj,
		INumericalTripModelService engine,
		DrillStringViewModel drillString,      // inject from DI
		AnnulusViewModel annulus,
		SurveysViewModel surveys,
		TripPlanViewModel tripPlan,            // inject from DI (singleton)
		SimulationViewModel simulation,
		IMessenger? bus = null)
		: base(state, storage, bus)
	{
		DrillString = drillString;
		Annulus     = annulus;
		Surveys     = surveys;
		TripPlan    = tripPlan;
		Simulation  = simulation;

		Bus.Register<DrillStringAppliedMessage>(this, (_, __) => UpdateModelling());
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

	protected void UpdateModelling()
	{
		State.Settings.PorePressurePlusOverKill_kgpm3 = (State.Window.Pore?.Gradient_kgpm3perm ?? 0) +
		                                                State.Settings.DesiredOverKillDensity_kgpm3;

		State.Slug.PlaceAtTVD_m =
			State.Surveys.FirstOrDefault(x => Math.Abs(x.Md_m - State.Slug.PlaceAtMD_m) < 10)?.Tvd_m ??
			State.Slug.PlaceAtTVD_m;
		var deepestSurveyTVD = State.Surveys.Max(x => x.Tvd_m);

		State.Slug.TotalVolume_m3 =
			State.Slug.PlaceAtMD_m * State.DrillString.FirstOrDefault()?.Tubular.Capacity_m3perm ?? 0.0;

		State.Slug.MudWeightDiff_kgpm3 =
			State.Settings.PorePressurePlusOverKill_kgpm3 - State.Settings.BaseMudDensity_kgpm3;

		State.Slug.KillWellPressure_kPa = State.Slug.MudWeightDiff_kgpm3 * deepestSurveyTVD * 0.00981;
		State.Slug.Density_kgpm3 = (State.Slug.KillWellPressure_kPa + State.Settings.CrackFloatsPressure_kPa) /
		                           State.Slug.PlaceAtTVD_m / 0.00981 +
		                           State.Settings.PorePressurePlusOverKill_kgpm3;
		State.Slug.PipeKillMudWeightDiff_kgpm3 =
			State.Slug.Density_kgpm3 - State.Settings.BaseMudDensity_kgpm3;

		var openHoleDiameter = State.Annulus.First(x => x.Name == "Open Hole").HoleOrCasingOD_mm;
		var openHoleCapacity = Math.Pow(openHoleDiameter, 2) * 0.0007854 / 1000;
		var openHoleHeight = State.Slug.TotalVolume_m3 / openHoleCapacity;
		State.Slug.KillPipePressure_kPa = openHoleHeight * State.Slug.PipeKillMudWeightDiff_kgpm3 * 0.00981;
		State.Slug.KillAnnularPressure_kPa = State.Slug.KillWellPressure_kPa - State.Slug.KillPipePressure_kPa;

		State.Backfill.FixedVolume_m3 = State.DrillString.Sum(x =>
		{
			var displacement = x.Tubular.Displacement_m3perm;
			var length = x.Length_m;
			return length * displacement;
		});

		var casedHoleDiameter = State.Annulus.First(x => x.Name == "Casing").HoleOrCasingOD_mm;
		var casedHoleCapacity = Math.Pow(casedHoleDiameter, 2) * 0.0007854 / 1000;
		var casedHoleHeight = State.Backfill.FixedVolume_m3 / casedHoleCapacity;

		State.Backfill.BackfillDensity_kgpm3 = State.Slug.KillAnnularPressure_kPa / casedHoleHeight / 0.00981 +
		                                       State.Settings.BaseMudDensity_kgpm3;
		State.Backfill.SwitchToBaseAfterFixed = true;

		State.Settings.InitialSABP_kPa =
			(State.Settings.PorePressurePlusOverKill_kgpm3 - State.Settings.BaseMudDensity_kgpm3) * deepestSurveyTVD *
			0.00981;

		TripPlan.LoadFromState();
	}
}
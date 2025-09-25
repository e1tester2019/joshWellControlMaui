using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.Messaging;
using JoshWellControl.Helpers;
using JoshWellControl.Models;
using JoshWellControl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Controls;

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
		DrillStringViewModel drillString, // inject from DI
		AnnulusViewModel annulus,
		SurveysViewModel surveys,
		TripPlanViewModel tripPlan, // inject from DI (singleton)
		SimulationViewModel simulation,
		IMessenger? bus = null)
		: base(state, storage, bus)
	{
		DrillString = drillString;
		Annulus = annulus;
		Surveys = surveys;
		TripPlan = tripPlan;
		Simulation = simulation;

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

		State.Backfill.SwitchToBaseAfterFixed = false;

		State.Settings.InitialSABP_kPa =
			(State.Settings.PorePressurePlusOverKill_kgpm3 - State.Settings.BaseMudDensity_kgpm3) * deepestSurveyTVD *
			0.00981;

		var _trajectory = Application.Current.MainPage.Handler.MauiContext.Services.GetService<TrajectoryService>();
		var _engine = Application.Current.MainPage.Handler.MauiContext.Services
			.GetService<INumericalTripModelService>();

		if (_trajectory != null && _engine != null)
		{
			var rhoBase = State.Settings.BaseMudDensity_kgpm3;
			var rhoKill = FindBackfillKillDensityByBisection(_engine, _trajectory, State, rhoBase);
			State.Backfill.BackfillDensity_kgpm3 = rhoKill;
		}


		TripPlan.LoadFromState();
	}

	private double FindBackfillKillDensityByBisection(
		INumericalTripModelService engine,
		TrajectoryService traj,
		ProjectState state,
		double rhoBase_kgpm3,
		double rhoMin_kgpm3 = 900, // lower bound
		double rhoMax_kgpm3 = 2400, // upper bound
		int maxIter = 24,
		double tol_kPa = 0.5) // how close to 0 kPa we accept
	{
		// 1) Prepare geometry & TVD delegate from *current* state
		var geom = new GeometryService(state.DrillString, state.Annulus);
		var surveys = state.Surveys;
		traj.SetSurveys(surveys);
		Func<double, double> tvdOfMd = md => traj.TvdFromMd(md);

		// Helper: run once at a given rhoKill and return END sabp (kPa)
		double RunAndGetFinalSabp(double rhoKill)
		{
			var input = new NumericalTripModelService.TripInput
			{
				TvdOfMd = tvdOfMd,
				ShoeTvd_m = tvdOfMd(state.DrillString.Max(x => x.ToMD_m)),
				StartBitMD_m = state.Settings.StartMD_m,
				EndMD_m = state.Settings.EndMD_m, // should be 0
				Step_m = state.Settings.Step_m,
				BaseMudDensity_kgpm3 = rhoBase_kgpm3,
				SlugDensity_kgpm3 = state.Slug.Density_kgpm3,
				SlugPlaceAtMD_m = state.Slug.PlaceAtMD_m,
				SlugTotalVolume_m3 = state.Slug.TotalVolume_m3,
				BackfillDensity_kgpm3 = rhoKill, // <— the variable we’re solving
				FixedBackfillVolume_m3 = state.Backfill.FixedVolume_m3,
				SwitchToBaseAfterFixed = false,
				TargetESDAtBit_kgpm3 = state.Settings.PorePressurePlusOverKill_kgpm3,
				InitialSABP_kPa = state.Settings.InitialSABP_kPa,
				PipeDisplacement_m3 = (from, to) => PipeDispFromSections(state.DrillString, from, to),
				CrackFloatPressure_kPa = state.Settings.CrackFloatsPressure_kPa
			};

			var steps = engine.Run(input, geom);
			// last step should be bitMD≈EndMD_m; take its SABP
			return steps.Count == 0 ? double.NaN : steps[^1].SABP_kPa;
		}

		// 2) Evaluate brackets
		double fMin = RunAndGetFinalSabp(rhoMin_kgpm3);
		double fMax = RunAndGetFinalSabp(rhoMax_kgpm3);

		// We want f(rho)=0 with f monotone decreasing. Ensure the root is bracketed.
		// If not bracketed, widen or early-return sensible fallback.
		if (double.IsNaN(fMin) || double.IsNaN(fMax))
			return rhoBase_kgpm3;

		// If fMin <= 0 already, density is overkill at the low bound
		if (fMin <= tol_kPa) return rhoMin_kgpm3;
		// If fMax > 0, even very heavy kill still needs SABP -> cannot hit 0
		if (fMax > tol_kPa) return rhoMax_kgpm3;

		double lo = rhoMin_kgpm3, hi = rhoMax_kgpm3;
		double flo = fMin, fhi = fMax;

		for (int i = 0; i < maxIter; i++)
		{
			double mid = 0.5 * (lo + hi);
			double fmid = RunAndGetFinalSabp(mid);

			if (double.IsNaN(fmid))
				break;

			// Target is 0. Accept within tolerance.
			if (Math.Abs(fmid) <= tol_kPa)
				return mid;

			// Because f is decreasing: if fmid > 0, need MORE density -> move lo up
			if (fmid > 0)
			{
				lo = mid;
				flo = fmid;
			}
			else
			{
				hi = mid;
				fhi = fmid;
			}
		}

		// Return best guess (closer to 0)
		return Math.Abs(flo) < Math.Abs(fhi) ? lo : hi;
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
}
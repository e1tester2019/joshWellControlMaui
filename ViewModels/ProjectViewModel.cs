using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

	private readonly ITrajectoryService trajectoryService;
	private readonly INumericalTripModelService numericalTripModelService;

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

		numericalTripModelService = engine;
		trajectoryService = traj;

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

	public void TryModeling(double slugOverbalance = 250)
	{
		// Example: keep slug 250 kg/m³ heavier than kill, and solve for kill so final SABP ~ 0 kPa
		var (rhoKill, proof) = SolveKillAndSlugForZeroSABP(
			slugMinusKill_kgpm3: State.Slug.DesiredSlugDelta_kgpm3);

		// Optionally push result into state / UI
		State.Backfill.BackfillDensity_kgpm3 = rhoKill;
		State.Slug.Density_kgpm3 = rhoKill + slugOverbalance;

		if (!State.Backfill.SwitchToBaseAfterFixed  || !State.Settings.UsePredictedPillDrop)
		{
			var rKill = FindBackfillKillDensityByBisection(
            	numericalTripModelService,
            	Application.Current.MainPage.Handler.MauiContext.Services.GetService<TrajectoryService>(),
            	State);
    
            State.Backfill.BackfillDensity_kgpm3 = rKill;
		}

		TripPlan.LoadFromState();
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
		double? rhoMinOpt_kgpm3 = null, // if null, start at base mud
		double? rhoMaxOpt_kgpm3 = null, // if null, base + 800
		int maxIter = 60,
		double tol_kPa = 0.5)
	{
		// 1) Geometry + TVD mapping built from *current* state
		var geom = new GeometryService(state.DrillString, state.Annulus);
		traj.SetSurveys(state.Surveys);
		Func<double, double> tvdOfMd = md => traj.TvdFromMd(md);

		// Big "infinite" kill volume so we never run out
		const double INF_VOL = 1e12;

		// Helper: run with a given kill density and return final RAW SABP
		double RunAndGetFinalSabpRaw(double rhoKill)
		{
			var input = new NumericalTripModelService.TripInput
			{
				TvdOfMd = tvdOfMd,
				ShoeTvd_m = tvdOfMd(state.DrillString.Max(x => x.ToMD_m)),

				StartBitMD_m = state.Settings.StartMD_m,
				EndMD_m = state.Settings.EndMD_m, // 0 for surface
				Step_m = state.Settings.Step_m,

				BaseMudDensity_kgpm3 = state.Settings.BaseMudDensity_kgpm3,

				// keep YOUR slug as-is (we’re just solving kill density)
				SlugDensity_kgpm3 = state.Slug.Density_kgpm3,
				SlugPlaceAtMD_m = state.Slug.PlaceAtMD_m,
				SlugTotalVolume_m3 = state.Slug.TotalVolume_m3,

				// <-- The unknown we're solving for:
				BackfillDensity_kgpm3 = rhoKill,
				FixedBackfillVolume_m3 = INF_VOL, // never runs out
				SwitchToBaseAfterFixed = false, // never switch

				TargetESDAtBit_kgpm3 = state.Settings.PorePressurePlusOverKill_kgpm3,
				InitialSABP_kPa = state.Settings.InitialSABP_kPa,

				CrackFloatPressure_kPa = state.Settings.CrackFloatsPressure_kPa,

				PipeDisplacement_m3 = (from, to) => PipeDispFromSections(state.DrillString, from, to),

				// If your model supports it and you want *diagnostic* raw SABP,
				// keep applied SABP clamped, but solver reads SABP_kPa_Raw from the step.
				HoldSABPOpen = true,
				SkipSlugEqualizationInSimulation = !State.Settings.UsePredictedPillDrop,
				MeasuredPitGainAtStart_m3 = State.Settings.UserPitGainFromSlug
			};

			var steps = engine.Run(input, geom);
			if (steps.Count == 0) return double.NaN;

			// Use RAW (unclamped) value from the last step!
			return steps[^1].SABP_kPa_Raw;
		}

		// 2) Initial bracket: start from base mud to "heavy enough"
		double baseRho = state.Settings.BaseMudDensity_kgpm3;
		double lo = rhoMinOpt_kgpm3 ?? baseRho; // often ~base mud
		double hi = rhoMaxOpt_kgpm3 ?? (baseRho + 800); // generous

		double flo = RunAndGetFinalSabpRaw(lo);
		double fhi = RunAndGetFinalSabpRaw(hi);

		// Widen until we straddle zero (or give up after a few tries)
		int widen = 0;
		while (!(flo <= 0 && fhi >= 0) && !(flo >= 0 && fhi <= 0) && widen++ < 10)
		{
			// assume monotone decreasing: SABP_raw goes DOWN as rho goes UP
			lo = Math.Max(100, lo - 200);
			hi = hi + 300;

			flo = RunAndGetFinalSabpRaw(lo);
			fhi = RunAndGetFinalSabpRaw(hi);
		}

		if (double.IsNaN(flo) || double.IsNaN(fhi))
			return baseRho; // fallback

		// If low bound already ≤0, it’s overkill at the low end → return lo
		if (flo <= tol_kPa) return lo;
		// If high bound still >0, even heavy mud cannot reach 0 → return hi
		if (fhi > tol_kPa) return hi;

		// 3) Bisection
		for (int i = 0; i < maxIter; i++)
		{
			double mid = 0.5 * (lo + hi);
			double fmid = RunAndGetFinalSabpRaw(mid);
			if (double.IsNaN(fmid)) break;

			if (Math.Abs(fmid) <= tol_kPa)
				return mid;

			// monotone decreasing: fmid>0 => need MORE density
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

		// Best guess (closest to zero)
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

	private (double killRho, List<TripStep> proof) SolveKillAndSlugForZeroSABP(
		double slugMinusKill_kgpm3 = 250,
		double tol_kPa = 1,
		int maxIter = 300,
		double minKill_kgpm3 = 800, // safer, realistic floor
		double maxKill_kgpm3 = 2400, // realistic ceiling
		bool forceDryPipe = false)
	{
		// ---- Wiring ----
		var _trajectory = Application.Current.MainPage.Handler.MauiContext.Services.GetService<TrajectoryService>();
		if (_trajectory == null) return (0, new List<TripStep>());
		_trajectory.SetSurveys(State.Surveys);
		var geom = new GeometryService(State.DrillString, State.Annulus);

		const double INF_VOL = 1e12;
		const double FORCE_CLOSED = 1e9;
		double crack = forceDryPipe ? FORCE_CLOSED : State.Settings.CrackFloatsPressure_kPa;

		(double sabp, List<TripStep> run) Eval(double killRho)
		{
			double slugRho = killRho + slugMinusKill_kgpm3;

			var res = numericalTripModelService.Run(new NumericalTripModelService.TripInput
			{
				TvdOfMd = md => _trajectory.TvdFromMd(md),
				ShoeTvd_m = _trajectory.TvdFromMd(State.DrillString.Max(x => x.ToMD_m)),

				StartBitMD_m = State.Settings.StartMD_m,
				EndMD_m = State.Settings.EndMD_m,
				Step_m = State.Settings.Step_m,

				BaseMudDensity_kgpm3 = State.Settings.BaseMudDensity_kgpm3,

				SlugDensity_kgpm3 = slugRho,
				SlugPlaceAtMD_m = State.Slug.PlaceAtMD_m,
				SlugTotalVolume_m3 = State.Slug.TotalVolume_m3,

				BackfillDensity_kgpm3 = killRho,
				FixedBackfillVolume_m3 = INF_VOL,
				SwitchToBaseAfterFixed = false,

				TargetESDAtBit_kgpm3 = State.Settings.PorePressurePlusOverKill_kgpm3,
				InitialSABP_kPa = State.Settings.InitialSABP_kPa,

				CrackFloatPressure_kPa = crack,

				PipeDisplacement_m3 = (from, to) => PipeDispFromSections(State.DrillString, from, to),
				HoldSABPOpen = true,
				SkipSlugEqualizationInSimulation = !State.Settings.UsePredictedPillDrop,
				MeasuredPitGainAtStart_m3 = State.Settings.UserPitGainFromSlug,
			}, geom);

			double finalSabp = (res.Count > 0) ? res[^1].SABP_kPa : double.NaN;
			return (finalSabp, res);
		}

		// ---- 1) Seed guess near pore+OK at shoe (rule of thumb) ----
		// If you have a quick estimate, use it. Otherwise center bracket around BaseMud.
		double baseRho = State.Settings.BaseMudDensity_kgpm3;
		double g = Math.Clamp(baseRho + 150, minKill_kgpm3, maxKill_kgpm3);

		var (sg, rg) = Eval(g);
		if (!double.IsNaN(sg) && Math.Abs(sg) <= tol_kPa)
			return (g, rg);

		// ---- 2) Actively bracket: walk outwards until sign changes ----
		double a = g, b = g;
		double fa = sg, fb = sg;

		double step = 100; // kg/m3 step for expansion
		bool bracketed = false;

		for (int i = 0; i < 20 && !bracketed; i++)
		{
			// Expand low side
			a = Math.Max(minKill_kgpm3, a - step);
			(fa, _) = Eval(a);
			if (!double.IsNaN(fa) && Math.Sign(fa) != Math.Sign(sg))
			{
				bracketed = true;
				b = g;
				fb = sg;
				break;
			}

			// Expand high side
			b = Math.Min(maxKill_kgpm3, b + step);
			(fb, _) = Eval(b);
			if (!double.IsNaN(fb) && Math.Sign(fb) != Math.Sign(sg))
			{
				bracketed = true;
				a = g;
				fa = sg;
				break;
			}

			step *= 1.5; // widen expansion
		}

		// ---- 3) If still not bracketed, pick best absolute SABP over a coarse scan ----
		if (!bracketed)
		{
			double bestKill = g, bestAbs = double.IsNaN(sg) ? double.PositiveInfinity : Math.Abs(sg);
			List<TripStep> bestRun = rg;

			for (double k = minKill_kgpm3; k <= maxKill_kgpm3; k += 50)
			{
				var (s, r) = Eval(k);
				if (!double.IsNaN(s) && Math.Abs(s) < bestAbs)
				{
					bestAbs = Math.Abs(s);
					bestKill = k;
					bestRun = r;
					if (bestAbs <= tol_kPa) break;
				}
			}

			return (bestKill, bestRun);
		}

		// ---- 4) Bisection on [a,b] where fa and fb have opposite signs ----
		double left = a, right = b;
		double fL = fa, fR = fb;
		List<TripStep> proof = rg;
		double bestKillB = g;
		double bestAbsB = Math.Abs(sg);

		for (int it = 0; it < maxIter; it++)
		{
			double mid = 0.5 * (left + right);
			var (fm, rm) = Eval(mid);
			if (!double.IsNaN(fm) && Math.Abs(fm) < bestAbsB)
			{
				bestAbsB = Math.Abs(fm);
				bestKillB = mid;
				proof = rm;
			}

			if (double.IsNaN(fm) || Math.Abs(fm) <= tol_kPa)
				return (mid, rm);

			if (Math.Sign(fm) == Math.Sign(fL))
			{
				left = mid;
				fL = fm;
			}
			else
			{
				right = mid;
				fR = fm;
			}
		}

		return (bestKillB, proof);
	}
}
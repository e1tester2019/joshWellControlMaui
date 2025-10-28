using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
	// ---------- Public surface ----------

	public interface IRealTimeTripEngine2
	{
		// Current state (for header)
		RealTimeStatus GetStatus();

		// One-shot plan for a proposed step (pure, no mutation)
		StepPlan PlanStep(StepRequest req);

		// Apply a previously planned step (mutates)
		CommitRow CommitStep(StepRequest req, StepPlan plan);

		// Initialize from a TripInput when no simulation steps are provided
		void Initialize(NumericalTripModelService.TripInput simInput, IGeometryService geom);

		// Simulator binding (unchanged)
		void BindToSimulation(NumericalTripModelService.TripInput simInput, IReadOnlyList<TripStep> simSteps,
			IGeometryService geom);
	}

	public sealed record StepRequest(
		double Pull_m, // user’s intended pull length
		double? TopFill_m3, // user input or null to auto
		double? TopFillRho_kgpm3, // user input or null → use active
		double? TargetSABP_kPa, // optional override; otherwise engine computes
		double HoistSpeed_mpm // for swab estimate (placeholder now)
	);

	public sealed record StepPlan(
		// Geometry
		double WetBackfill_m3,
		double DryBackfill_m3,

		// Pulse prediction (if crack)
		bool WillCrack,
		double PredictedPitGain_m3,

		// Backfill policy
		double MinimumBackfill_m3, // to avoid influx this step
		double RecommendedBackfill_m3, // policy: currently conservative = minimum
		double RecommendedBackfillRho_kgpm3,

		// Choke policy
		double SABP_Static_kPa, // to hold target ESD@TD after fill
		double SABP_Dynamic_kPa, // static + swab
		double Swab_kPa,

		// Pressures/ESDs after fill (before hoist)
		double ESD_TD_AfterFill_kgpm3,

		// Pocket & coverage (what would be pushed into pocket on this pull)
		double PocketAddLen_m,
		double PocketMixRho_kgpm3,

		// Explanation lines (order shown in UI)
		IReadOnlyList<(string Key, string Val)> Explain
	);

	public sealed record CommitRow(
		int Index,
		double OldBitMD_m,
		double NewBitMD_m,
		bool FloatClosedAfter,
		double SABP_kPa,
		double ESD_TD_kgpm3,
		double ActualTopFill_m3,
		double ActualTopFillRho_kgpm3,
		double PitGainFromPulse_m3,
		double Tanks_m3
	);

	// ---------- Engine implementation ----------

	public sealed class RealTimeTripEngine2 : IRealTimeTripEngine2
	{
		private const double G = 9.81;
		private const double EPS = 1e-9;

		// Core wiring/state
		private IGeometryService _geom = default!;
		private Func<double, double> _tvd = default!;
		private NumericalTripModelService.Stack _str = default!;
		private NumericalTripModelService.Stack _ann = default!;
		private readonly List<NumericalTripModelService.Layer> _pocket = new();

		private NumericalTripModelService.TripInput? _simInput;
		private IReadOnlyList<TripStep>? _simSteps;

		private double _bitMD;
		private double _tdTvd; // TVD at initial bind (fixed TD reference like the simulator)
		private double _sabp_kPa;
		private double _targetESD_TD_kgpm3;
		private double _crack_kPa, _reseat_kPa;
		private double _parcelVol_m3;
		private double _tanks_m3;
		private bool _wasClosedPrev = true;
		private readonly SwabEstimatorService _swab = new SwabEstimatorService();

		public IGeometryService Geometry => _geom;

		// Snapshot for rebuilding/undo (kept simple here)
		private (NumericalTripModelService.Stack str,
			NumericalTripModelService.Stack ann,
			List<NumericalTripModelService.Layer> pocket,
			double bitMD, double sabp, double tanks, bool wasClosedPrev) _snapshot;

		// ---------- Binding / reset ----------

		// Initialize when you don't have sim steps yet; delegates to BindToSimulation with an empty list
		public void Initialize(NumericalTripModelService.TripInput simInput, IGeometryService geom)
		{
			BindToSimulation(simInput, Array.Empty<TripStep>(), geom);
		}

		public void BindToSimulation(NumericalTripModelService.TripInput simInput, IReadOnlyList<TripStep> simSteps,
			IGeometryService geom)
		{
			_simInput = simInput;
			_simSteps = simSteps;

			_geom = geom;
			_tvd = simInput.TvdOfMd ??
			       throw new ArgumentNullException(nameof(simInput.TvdOfMd), "TripInput.TvdOfMd must be provided.");

			_bitMD = simInput.StartBitMD_m;
			_tdTvd = _tvd(_bitMD); // fix TD reference to match simulator (constant)
			_sabp_kPa = Math.Max(0.0, simInput.InitialSABP_kPa);
			_crack_kPa = Math.Max(0.0, simInput.CrackFloatPressure_kPa);
			_reseat_kPa = Math.Max(0.0, _crack_kPa * 0.10);
			_parcelVol_m3 = Math.Max(1e-6, simInput.ParcelVolume_m3);
			_targetESD_TD_kgpm3 = simInput.TargetESDAtBit_kgpm3; // same field name used in sim
			_tanks_m3 = 0.0;
			_wasClosedPrev = true;

			_str = new NumericalTripModelService.Stack(NumericalTripModelService.Side.String, _geom, _tvd);
			_ann = new NumericalTripModelService.Stack(NumericalTripModelService.Side.Annulus, _geom, _tvd);

			_str.SeedUniform(simInput.BaseMudDensity_kgpm3, 0.0, _bitMD);
			_ann.SeedUniform(simInput.BaseMudDensity_kgpm3, 0.0, _bitMD);

			// Paint slug (STRING side 0..PlaceAtMD)
			if (simInput.SlugPlaceAtMD_m > 0 && simInput.SlugDensity_kgpm3 > 0)
			{
				NumericalTripModelService.StackOps.PaintInterval(
					_str, 0.0, Math.Min(_bitMD, simInput.SlugPlaceAtMD_m), simInput.SlugDensity_kgpm3);
			}

			// One-time equalization (parcel pulse) at reset, tuned to hold target@TD
			if (simInput.SlugTotalVolume_m3 > EPS && simInput.SlugDensity_kgpm3 > 0)
			{
				double tdTvd = _tdTvd;
				double targetP_TD_kPa = _targetESD_TD_kgpm3 * G * tdTvd / 1000.0;
				double sabpLocal = _sabp_kPa;

				double moved = SlugPulse_Parcels(
					_str, _ann, ref sabpLocal,
					_bitMD, _reseat_kPa, _parcelVol_m3,
					_geom, _tvd, targetP_TD_kPa, _pocket,
					enableDebug: false);

				_sabp_kPa = sabpLocal;
				if (moved > 1e-12) _tanks_m3 += moved;
				_str.EnsureInvariants(_bitMD);
				_ann.EnsureInvariants(_bitMD);
			}

			// Snapshot
			_snapshot = (Clone(_str), Clone(_ann),
				_pocket.Select(L => new NumericalTripModelService.Layer
					{ Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD }).ToList(),
				_bitMD, _sabp_kPa, _tanks_m3, _wasClosedPrev);
		}

		// ---------- Planning (pure) ----------

		public StepPlan PlanStep(StepRequest req)
		{
			EnsureReady();

			// Sanity & clamp
			double dL = Math.Max(0.0, req.Pull_m);
			if (dL > _bitMD) dL = _bitMD; // don't pull above surface

			double mdTop = Math.Max(0.0, _bitMD - dL);
			double mdBot = _bitMD;

			// Geometry: wet (OD displacement) vs dry (steel only)
			// We'll determine Closed/Open based on current state.
			double Pann_bit = _ann.PressureAtBit_kPa(_sabp_kPa, _bitMD);
			double Pstr_bit = _str.PressureAtBit_kPa(0.0, _bitMD);
			bool closedNow = (Pstr_bit <= Pann_bit);
			bool willCrack = !closedNow && (Pstr_bit - Pann_bit) >= Math.Max(0.0, _crack_kPa - 1e-6);

			double wet_m3 = _geom.VolumeOfStringOD_m3(mdTop, mdBot);
			double dry_m3 = _geom.SteelArea_m2(mdBot) * dL;

			// Clone state for a "preview after fill" (no hoist yet)
			var sC = Clone(_str);
			var aC = Clone(_ann);
			var pC = _pocket.Select(L => new NumericalTripModelService.Layer
				{ Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD }).ToList();

			// Backfill policy (conservative minimum: avoid influx)
			double baseRho = InferBaseRho();
			double fillRho = Math.Max(0.0, req.TopFillRho_kgpm3 ?? baseRho);
			double minBackfill = closedNow ? wet_m3 : dry_m3; // geometry-only need for this pull

			// CREDIT: if we expect a crack+pulse on this step, subtract the predicted pit gain
			// (the pulse will push that much to surface so you don't need to add it at the choke).
			// Use the same prediction used for display below.
			var (pulseCredit_m3, _esdAfterPulse) = PredictOnePulsePitGainAndESD(
				_str, _ann, _pocket, _bitMD, _sabp_kPa, _reseat_kPa, _parcelVol_m3, _tvd, _geom, _tdTvd, _targetESD_TD_kgpm3);
			// Only apply the credit if we actually expect to crack from current state.
			double effectivePulseCredit_m3 = willCrack ? Math.Max(0.0, pulseCredit_m3) : 0.0;
			minBackfill = Math.Max(0.0, minBackfill - effectivePulseCredit_m3);

			// If the user supplied a specific fill, respect it for preview; otherwise use minimum
			double fill_m3 = Math.Max(0.0, req.TopFill_m3 ?? minBackfill);
			if (fill_m3 > 1e-12 && fillRho > 0)
				aC.AddBackfillFromSurface(fillRho, fill_m3, _bitMD);

			// Compute SABP static to maintain target@TD after this fill (no hoist)
			double tdTvd = _tdTvd;
			double targetP_TD_kPa = _targetESD_TD_kgpm3 * G * tdTvd / 1000.0;
			var totalsAnn = SumRowsAboveBit(aC, _bitMD, _tvd, _geom);
			var totalsPok = SumPocket(pC, _bitMD, _tvd);
			double sabpStatic = Math.Max(0.0, targetP_TD_kPa - totalsPok.dP_kPa - totalsAnn.dP_kPa);

			// Swab using annulus layers after fill (match simulator approach)
			double swab_kPa = 0.0;
			try
			{
				var layers = new List<JoshWellControl.Services.Layer>();
				foreach (var dl in aC.DebugLayers)
				{
					layers.Add(new JoshWellControl.Services.Layer
					{
						Rho_kgpm3 = dl.Rho,
						TopMD_m = dl.TopMD,
						BottomMD_m = dl.BottomMD
					});
				}

				if (layers.Count > 0)
				{
					// Use same defaults as simulator; speed comes from request
					double theta600 = 84;
					double theta300 = 48;
					double hoistSpeed_mpm = Math.Max(0.0, req.HoistSpeed_mpm);
					double ecc = 1.0;
					double step_m = 5.0;
					double sabpSafety = 1.10;

					var est = _swab.EstimateFromLayers_PowerLaw(
						layers,
						theta600, theta300,
						hoistSpeed_mpermin: hoistSpeed_mpm,
						eccentricityFactor: ecc,
						step_m: step_m,
						geom: _geom,
						traj: null,
						sabpSafety: sabpSafety
					);

					swab_kPa = Math.Max(0.0, est.RecommendedSABP_kPa);
				}
			}
			catch
			{
				// leave swab_kPa = 0 on any failure
			}

			double sabpDynamic = Math.Max(0.0, sabpStatic + swab_kPa);

			// Predict pit gain if crack (on a clean clone from *current* columns)
			var (pitGain_m3, esdAfterPulse) = PredictOnePulsePitGainAndESD(
				_str, _ann, _pocket, _bitMD, _sabp_kPa, _reseat_kPa, _parcelVol_m3, _tvd, _geom, _tdTvd, _targetESD_TD_kgpm3);

			// Pocket that would be added *if we hoisted by dL*
			double pocketLen = dL;
			// Mix rho if OPEN during hoist; if CLOSED, pocket is annulus-only
			double pocketMixRho = closedNow ? EstimateAnnulusRhoNearBit() : EstimateMixRhoIfOpenDuringHoist(dL);

			// Recommended backfill policy: keep it conservative == minimum for now
			double recommendedBackfill = minBackfill;

			// ESD after fill (no hoist)
			double esdTD_AfterFill =
				(totalsAnn.dP_kPa + totalsPok.dP_kPa + sabpStatic) / 0.00981 / Math.Max(tdTvd, 1e-6);

			var explain = new List<(string Key, string Val)>
			{
				("Phase", closedNow ? "CLOSED (wet replacement)" : "OPEN (dry replacement)"),
				("Wet m³", wet_m3.ToString("F3")),
				("Dry m³", dry_m3.ToString("F3")),
				("Min backfill m³", minBackfill.ToString("F3")),
				("Pulse credit m³", effectivePulseCredit_m3.ToString("F3")),
				("Fill used m³", fill_m3.ToString("F3")),
				("Fill ρ kg/m³", fillRho.ToString("F1")),
				("SABP static kPa", sabpStatic.ToString("F0")),
				("SABP dynamic kPa", sabpDynamic.ToString("F0")),
				("Will crack", willCrack ? "Yes" : "No"),
				("Pred pit gain m³", pitGain_m3.ToString("F3")),
				("ESD@TD after fill kg/m³", esdTD_AfterFill.ToString("F2"))
			};

			return new StepPlan(
				WetBackfill_m3: wet_m3,
				DryBackfill_m3: dry_m3,
				WillCrack: willCrack,
				PredictedPitGain_m3: pitGain_m3,
				MinimumBackfill_m3: minBackfill,
				RecommendedBackfill_m3: recommendedBackfill,
				RecommendedBackfillRho_kgpm3: fillRho,
				SABP_Static_kPa: sabpStatic,
				SABP_Dynamic_kPa: sabpDynamic,
				Swab_kPa: swab_kPa,
				ESD_TD_AfterFill_kgpm3: esdTD_AfterFill,
				PocketAddLen_m: pocketLen,
				PocketMixRho_kgpm3: pocketMixRho,
				Explain: explain
			);
		}

		// ---------- Commit (mutates) ----------

		public CommitRow CommitStep(StepRequest req, StepPlan plan)
		{
			EnsureReady();

			// 1) Apply SABP target
			_sabp_kPa = req.TargetSABP_kPa ?? plan.SABP_Static_kPa;
			// 2) Apply top-fill BEFORE hoist
			double fill_m3 = req.TopFill_m3 ?? 0.0;
			double fill_rho = req.TopFillRho_kgpm3 ?? 0.0;
			if (fill_m3 > 1e-12 && fill_rho > 0)
			{
				_ann.AddBackfillFromSurface(fill_rho, fill_m3, _bitMD);
				_tanks_m3 = Math.Max(0.0, _tanks_m3 - fill_m3);
				_ann.EnsureInvariants(_bitMD);
			}

			double oldBit = _bitMD;

			// 3) Decide float state and fire parcel-pulse if we just cracked this step
			double Pann_bit = _ann.PressureAtBit_kPa(_sabp_kPa, oldBit);
			double Pstr_bit = _str.PressureAtBit_kPa(0.0, oldBit);
			bool floatClosed = (Pstr_bit <= Pann_bit);
			bool justCracked = (!floatClosed) && _wasClosedPrev;

			double pulsePitGain_m3 = 0.0;
			if (justCracked)
			{
				pulsePitGain_m3 = SlugPulse_Parcels(
					_str, _ann, ref _sabp_kPa,
					oldBit, _reseat_kPa, _parcelVol_m3,
					_geom, _tvd,
					_targetESD_TD_kgpm3 * G * _tdTvd / 1000.0,
					_pocket, enableDebug: false);

				if (pulsePitGain_m3 > 1e-12) _tanks_m3 += pulsePitGain_m3;

				// Refresh bit pressures after pulse
				Pann_bit = _ann.PressureAtBit_kPa(_sabp_kPa, oldBit);
				Pstr_bit = _str.PressureAtBit_kPa(0.0, oldBit);
				floatClosed = (Pstr_bit <= Pann_bit);
			}

			// --- 4) Hoist by req.Pull_m (clamped) ---
			double dL = Math.Max(0.0, req.Pull_m);
			if (dL > oldBit) dL = oldBit;
			double newBit = Math.Max(0.0, oldBit - dL);

			if (dL > 1e-12)
			{
				if (floatClosed)
				{
					// CLOSED (mirror NumericalTripService):
					// 1) carve ANNULUS bottom by dL (flows that will feed the pocket this step)
					var (_, mA, vA) = NumericalTripModelService.StackOps
						.TakeBottomMassByLen(_ann, /*annulus=*/true, dL, _geom);

					// 2) steel OD displacement contributes to the ANNULUS stream (not to pits)
					double vSteel = _geom.VolumeOfStringOD_m3(oldBit - dL, oldBit);
					double rhoA = vA > 1e-12 ? (mA / vA) : EstimateAnnulusRhoNearBit();
					mA += rhoA * vSteel;
					vA += vSteel;

					// 3) compute the pocket mixture for this step
					double rhoMix = vA > 1e-12 ? (mA / vA) : rhoA;

					// 4) re-anchor stacks like the sim:
					//    - string rides with the pipe in absolute MD
					_str.TranslateAllLayersBy(-dL, oldBit);

					//    - annulus stays in the well frame this step (no push-uphole injection)
					//      just clamp invariants at the *new* bit depth
					_bitMD = newBit;
					_ann.EnsureInvariants(_bitMD);

					// 5) append the pocket *below the new bit*
					PocketAddBelowBit(_pocket, _bitMD, rhoMix, dL);
				}
				else
				{
					// OPEN: (your existing branch is fine)
					var (_, mS, vS) = NumericalTripModelService.StackOps.TakeBottomMassByLen(_str, false, dL, _geom);
					var (_, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(_ann, true, dL, _geom);

					double vOD = _geom.SteelArea_m2(oldBit) * dL;
					double rhoAn = vA > 1e-12 ? (mA / vA) : EstimateAnnulusRhoNearBit();
					mA += rhoAn * vOD;
					vA += vOD;

					double rhoMix = (vS + vA) > 1e-12 ? (mS + mA) / (vS + vA) : rhoAn;

					_ann.AdjustBit(newBit);
					_str.AdjustBit(newBit);
					_ann.EnsureInvariants(newBit);

					_bitMD = newBit;
					PocketAddBelowBit(_pocket, _bitMD, rhoMix, dL);
				}

				_str.EnsureInvariants(_bitMD);
				_ann.EnsureInvariants(_bitMD);
				_wasClosedPrev = floatClosed;
			}

			// 5) Compile a commit row snapshot from current status
			var st = GetStatus();

			return new CommitRow(
				Index: (_simSteps?.Count ?? 0) + 1,
				OldBitMD_m: oldBit,
				NewBitMD_m: _bitMD,
				FloatClosedAfter: st.FloatClosed,
				SABP_kPa: st.SABP_kPa,
				ESD_TD_kgpm3: st.ESD_TD_kgpm3,
				ActualTopFill_m3: fill_m3,
				ActualTopFillRho_kgpm3: fill_rho,
				PitGainFromPulse_m3: pulsePitGain_m3,
				Tanks_m3: st.Tanks_m3
			);
		}

		// ---------- Status ----------

		public RealTimeStatus GetStatus()
		{
			EnsureReady();

			double bitTvd = _tvd(_bitMD);
			double tdTvd = _tdTvd;

			double Pann = _ann.PressureAtBit_kPa(_sabp_kPa, _bitMD);
			double Pstr = _str.PressureAtBit_kPa(0.0, _bitMD);
			bool closed = (Pstr <= Pann);
			double dP = Pstr - Pann;

			var totalsAnn = SumRowsAboveBit(_ann, _bitMD, _tvd, _geom);
			var totalsPok = SumPocket(_pocket, _bitMD, _tvd);
			double esdTD = (totalsAnn.dP_kPa + totalsPok.dP_kPa + _sabp_kPa) / 0.00981 / Math.Max(tdTvd, 1e-6);

			double rhoAtBit = RhoAtBit(_str, _bitMD);
			double baseRho = InferBaseRho();
			double slugRho = InferSlugRho();
			var slug = EstimateSlugTopInString(_bitMD, slugRho, baseRho);

			double mdToOpen = closed ? EstimateMDToCrack(_str, _ann, _bitMD, _sabp_kPa, _crack_kPa, _geom) : 0.0;

			// Forecast one pulse (on clones) if already open/near-crack
			double expectedPitGain = 0.0, expectedESD = esdTD;
			if (!closed || dP >= _crack_kPa - 1e-6)
			{
				(expectedPitGain, expectedESD) = PredictOnePulsePitGainAndESD(
					_str, _ann, _pocket, _bitMD, _sabp_kPa, _reseat_kPa, _parcelVol_m3, _tvd, _geom, _tdTvd, _targetESD_TD_kgpm3);
			}

			return new RealTimeStatus
			{
				BitMD_m = _bitMD,
				BitTVD_m = bitTvd,
				SABP_kPa = _sabp_kPa,
				FloatClosed = closed,
				PstrBit_kPa = Pstr,
				PannBit_kPa = Pann,
				DP_Bit_kPa = dP,
				Crack_kPa = _crack_kPa,
				Reseat_kPa = _reseat_kPa,
				RhoAtBit_String_kgpm3 = rhoAtBit,
				ESD_TD_kgpm3 = esdTD,
				Tanks_m3 = _tanks_m3,
				SlugFrontToBit_m = DistanceSlugFrontToBit_m(_str, _bitMD, rhoAtBit + 1e-6),
				WillOpenNow = (dP >= _crack_kPa - 1e-6),
				MD_ToOpenIfClosed_m = mdToOpen,
				ExpectedPitGainIfOpen_m3 = expectedPitGain,
				ExpectedAnnulusESD_TD_kgpm3 = expectedESD,
				LastPulsePitGain_m3 = 0,
				CumulativePitGain_m3 = 0, // this engine doesn't track per-step history; your VM can sum commit rows
				HasSlugInString = slug.ok,
				SlugTopMD_m = slug.ok ? slug.topMD : -1,
				SlugTopTVD_m = slug.ok ? slug.topTVD : -1,
				SlugBlockLen_m = slug.ok ? slug.lenMD : 0,
				SlugBlockVol_m3 = slug.ok ? slug.vol_m3 : 0
			};
		}

		// ---------- Helpers (mostly copies from your original engine) ----------

		private void EnsureReady()
		{
			if (_geom is null || _str is null || _ann is null || _tvd is null)
				throw new InvalidOperationException("Engine not bound. Call BindToSimulation(...) first.");
		}

		private static NumericalTripModelService.Stack Clone(NumericalTripModelService.Stack src)
		{
			var dst = new NumericalTripModelService.Stack(
				src.Side,
				(IGeometryService)typeof(NumericalTripModelService.Stack)
					.GetField("_geom",
						System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
					.GetValue(src)!,
				(Func<double, double>)typeof(NumericalTripModelService.Stack)
					.GetField("_tvd",
						System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
					.GetValue(src)!);

			foreach (var L in src.DebugLayers)
				dst.DebugLayers.Add(new NumericalTripModelService.Layer
					{ Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD });

			return dst;
		}

		private double EstimateAnnulusRhoNearBit()
		{
			var Ls = _ann.DebugLayers;
			return (Ls.Count > 0) ? Ls[^1].Rho : 0.0;
		}

		private double EstimateMixRhoIfOpenDuringHoist(double dL)
		{
			// crude estimate using last layer densities on both sides
			var sLs = _str.DebugLayers;
			var aLs = _ann.DebugLayers;
			double rhoS = (sLs.Count > 0) ? sLs[^1].Rho : InferBaseRho();
			double rhoA = (aLs.Count > 0) ? aLs[^1].Rho : InferBaseRho();
			// weight volumes roughly similar; refine if needed
			return 0.5 * (rhoS + rhoA);
		}

		private static double RhoAtBit(NumericalTripModelService.Stack str, double bitMD)
		{
			var Ls = str.DebugLayers;
			return (Ls.Count > 0) ? Ls[^1].Rho : 0.0;
		}

		private double InferBaseRho()
		{
			double r = double.PositiveInfinity;
			foreach (var L in _str.DebugLayers) r = Math.Min(r, L.Rho);
			foreach (var L in _ann.DebugLayers) r = Math.Min(r, L.Rho);
			return double.IsInfinity(r) ? 0.0 : r;
		}

		private double InferSlugRho()
		{
			double r = 0.0;
			foreach (var L in _str.DebugLayers) r = Math.Max(r, L.Rho);
			return r;
		}

		private (bool ok, double topMD, double topTVD, double lenMD, double vol_m3)
			EstimateSlugTopInString(double bitMD, double slugRho_kgpm3, double baseRho_kgpm3, double tol = 5.0)
		{
			double thr = 0.5 * (slugRho_kgpm3 + baseRho_kgpm3);
			var Ls = _str.DebugLayers;
			if (Ls.Count == 0) return (false, 0, 0, 0, 0);

			double? top = null, bot = null;
			for (int i = Ls.Count - 1; i >= 0; i--)
			{
				var L = Ls[i];
				double a = Math.Max(0.0, Math.Min(L.TopMD, bitMD));
				double b = Math.Max(0.0, Math.Min(L.BottomMD, bitMD));
				if (b <= a) continue;

				bool heavy = (L.Rho >= thr - tol);
				if (heavy)
				{
					if (bot is null) bot = b;
					top = a;
				}
				else if (bot is not null) break;
			}

			if (top is null || bot is null || bot <= top) return (false, 0, 0, 0, 0);
			double len = bot.Value - top.Value;
			double vol = _geom.VolumeInString_m3(top.Value, bot.Value);
			double tvdTop = _tvd(top.Value);
			return (true, top.Value, tvdTop, len, vol);
		}

		private static (double tvd_m, double dP_kPa) SumRowsAboveBit(
			NumericalTripModelService.Stack stack, double bitMD, Func<double, double> tvdOfMd, IGeometryService geom)
		{
			double tvd = 0, dP = 0;
			foreach (var L in stack.DebugLayers)
			{
				double a = Math.Max(0.0, Math.Min(L.TopMD, bitMD));
				double b = Math.Max(0.0, Math.Min(L.BottomMD, bitMD));
				if (b <= a) continue;
				double ta = tvdOfMd(a), tb = tvdOfMd(b);
				double dH = Math.Max(0.0, tb - ta);
				tvd += dH;
				dP += L.Rho * G * dH / 1000.0;
			}

			return (tvd, dP);
		}

		private static (double tvd_m, double dP_kPa) SumPocket(
			List<NumericalTripModelService.Layer> pocket, double bitMD, Func<double, double> tvdOfMd)
		{
			double tvd = 0, dP = 0;
			foreach (var L in pocket)
			{
				if (L.BottomMD <= bitMD + EPS) continue;
				double a = Math.Max(L.TopMD, bitMD);
				double b = L.BottomMD;
				if (b <= a) continue;
				double ta = tvdOfMd(a), tb = tvdOfMd(b);
				double dH = Math.Max(0.0, tb - ta);
				tvd += dH;
				dP += L.Rho * G * dH / 1000.0;
			}

			return (tvd, dP);
		}

		private static double DistanceSlugFrontToBit_m(NumericalTripModelService.Stack str, double bitMD,
			double rhoAtBitThreshold)
		{
			var Ls = str.DebugLayers;
			double dist = 0.0;
			for (int i = Ls.Count - 1; i >= 0; i--)
			{
				var L = Ls[i];
				if (L.BottomMD <= 0) continue;
				if (L.Rho >= rhoAtBitThreshold - 1e-6) return dist;
				dist += Math.Max(0.0, L.BottomMD - L.TopMD);
				if (L.TopMD <= 0) break;
			}

			return dist;
		}

		private static double EstimateMDToCrack(
			NumericalTripModelService.Stack str, NumericalTripModelService.Stack ann, double bitMD,
			double sabp_kPa, double crack_kPa, IGeometryService geom)
		{
			var sC = Clone(str);
			var aC = Clone(ann);
			double acc = 0.0;
			const double step = 1.0;
			for (int it = 0; it < 20000; it++)
			{
				double Pann = aC.PressureAtBit_kPa(sabp_kPa, bitMD);
				double Pstr = sC.PressureAtBit_kPa(0.0, bitMD);
				if (Pstr - Pann >= crack_kPa - 1e-9) break;
				sC.TranslateAllLayersBy(-step, bitMD);
				acc += step;
			}

			return acc;
		}

		private static void PocketAddBelowBit(List<NumericalTripModelService.Layer> pocket, double bitMD, double rho, double len)
		{
			if (len <= EPS) return;
			double top = bitMD;
			double bot = bitMD + len;

			if (pocket.Count > 0)
			{
				var last = pocket[^1];
				bool contiguous = Math.Abs(last.BottomMD - top) < 1e-9;
				bool sameRho   = Math.Abs(last.Rho - rho) < 1e-6;
				if (contiguous && sameRho)
				{
					last.BottomMD = bot;
					pocket[^1] = last;
					return;
				}
			}

			pocket.Add(new NumericalTripModelService.Layer { Rho = rho, TopMD = top, BottomMD = bot });
		}

		private static (double pitGain_m3, double esdTD_kgpm3) PredictOnePulsePitGainAndESD(
			NumericalTripModelService.Stack str,
			NumericalTripModelService.Stack ann,
			List<NumericalTripModelService.Layer> pocket,
			double bitMD, double sabp_kPa, double reseat_kPa, double parcelVol_m3,
			Func<double, double> tvdOfMd, IGeometryService geom, double tdTvdFixed, double targetESD_TD_kgpm3)
		{
			var sC = Clone(str);
			var aC = Clone(ann);
			var pC = pocket.Select(L => new NumericalTripModelService.Layer
				{ Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD }).ToList();

			double tdTvd = tdTvdFixed;
			double targetP_TD_kPa = targetESD_TD_kgpm3 * G * tdTvd / 1000.0;

			double sabp_local = sabp_kPa;
			double moved_m3 = SlugPulse_Parcels(
				sC, aC, ref sabp_local,
				bitMD, reseat_kPa, Math.Max(1e-6, parcelVol_m3),
				geom, tvdOfMd, targetP_TD_kPa, pC, false);

			var totalsAnn = SumRowsAboveBit(aC, bitMD, tvdOfMd, geom);
			var totalsPok = SumPocket(pC, bitMD, tvdOfMd);
			double esdTD = (totalsAnn.dP_kPa + totalsPok.dP_kPa + sabp_local) / 0.00981 / Math.Max(tdTvd, 1e-6);

			return (moved_m3, esdTD);
		}

		private static double SlugPulse_Parcels(
			NumericalTripModelService.Stack stringStack,
			NumericalTripModelService.Stack annulusStack,
			ref double sabp_kPa,
			double bitMD, double reseat_kPa, double parcelVol_m3,
			IGeometryService geom, Func<double, double> tvdOfMd,
			double targetP_TD_kPa,
			List<NumericalTripModelService.Layer> pocketLayers,
			bool enableDebug)
		{
			parcelVol_m3 = Math.Max(1e-6, parcelVol_m3);
			double moved_m3 = 0.0;

			for (int iter = 0; iter < 4000; iter++)
			{
				double Pann_now = annulusStack.PressureAtBit_kPa(sabp_kPa, bitMD);
				double Pstr_now = stringStack.PressureAtBit_kPa(0.0, bitMD);
				double dPnow = Pstr_now - Pann_now;
				if (dPnow <= reseat_kPa + 1e-9) break;

				double reqLenStr = geom.LengthForStringVolume_m(0.0, parcelVol_m3);
				var (lenS, mS, vS) =
					NumericalTripModelService.StackOps.TakeBottomMassByLen(stringStack, false, reqLenStr, geom);
				if (vS <= 1e-12 || lenS <= 1e-9) break;

				double rhoParcel = mS / vS;

				// Preserve string span with AIR at surface
				stringStack.AddAirFromSurface(vS, bitMD, geom);

				// Inject parcel at annulus bit and push uphole (pit gain)
				double pitGain_m3 = annulusStack.InjectParcelAtBit_PushUphole(rhoParcel, vS, bitMD, geom);
				moved_m3 += pitGain_m3;

				annulusStack.EnsureInvariants(bitMD);
				stringStack.EnsureInvariants(bitMD);

				if (enableDebug)
				{
					System.Diagnostics.Debug.WriteLine(
						$"[parcel] MD=[{(bitMD - lenS):F1}-{bitMD:F1}] V={vS:F3} m³ ρ={rhoParcel:F1} pit+={pitGain_m3:F3} m³");
				}

				var totalsPok = SumPocket(pocketLayers, bitMD, tvdOfMd);
				var totalsAnn = SumRowsAboveBit(annulusStack, bitMD, tvdOfMd, geom);
				double sabp_raw = Math.Max(0.0, targetP_TD_kPa - totalsPok.dP_kPa - totalsAnn.dP_kPa);
				sabp_kPa = Math.Max(0.0, sabp_raw);
			}

			return moved_m3;
		}
	}
}
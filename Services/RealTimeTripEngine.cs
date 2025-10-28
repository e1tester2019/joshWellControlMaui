using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
	public interface IRealTimeTripEngine
	{
		// one-time initialization from a finished simulation’s input
		void New(NumericalTripModelService.TripInput simInput, IGeometryService geom);

		// 🔧 VM shim: initialize directly from raw pieces
		void Initialize(
			Func<double, double> tvdOfMd,
			IGeometryService geom,
			double bitMD,
			double shoeTvd_m,
			double baseRho_kgpm3,
			double slugRho_kgpm3,
			double slugTopMD_m,
			double slugTotalVolume_m3,
			double crack_kPa,
			double reseat_kPa,
			double targetESD_TD_kgpm3,
			double initialSABP_kPa,
			double parcelVol_m3 = 0.1);
		

		// UI: prepare/edit a draft step
		RealTimeTripEngine.DraftStep AddStep(); // creates an editable draft bound to engine "now"
		RealTimeTripEngine.StepPreview Forecast(RealTimeTripEngine.DraftStep draft); // pure preview (no mutation)
		void CommitStep(RealTimeTripEngine.DraftStep draft); // apply the step to live stacks (mutation) and lock it
		void DeleteLastCommittedStep(); // undo last commit (rebuild from snapshot + replay)

		// current status for headers/tiles
		RealTimeStatus GetStatus();

		// compare to sim later
		void BindToSimulation(NumericalTripModelService.TripInput input, IReadOnlyList<TripStep> simSteps);
		RealTimeTripEngine.RealTimeJobReport FinalizeJobComparison();

		// collections for UI
		ObservableCollection<RealTimeTripEngine.DraftStep> Drafts { get; }
		ObservableCollection<RealTimeTripEngine.CommitRow> Commits { get; }
		
		double HoistSpeed_mpm { get; set; }
		double SwabSafety { get; set; }
		void SetSwabEstimator(Func<IReadOnlyList<NumericalTripModelService.Layer>, double, double, double, double, double> f);
	}

	public sealed class RealTimeTripEngine : IRealTimeTripEngine
	{
		private const double G = 9.81;
		private const double EPS = 1e-9;
		private bool _didInitialEqualization = false;
		private double _initialPitGain_m3 = 0.0;
		
		// Optional swab estimator provided by the VM/app layer.
		// Return the estimated swab drop (kPa) at the bit for a given hoist step.
		public Func<
			IReadOnlyList<NumericalTripModelService.Layer>, // annulus layers (current)
			double,                                         // oldBitMD (before hoist)
			double,                                         // pullLen_m (dL)
			double,                                         // hoistSpeed_mpm
			double                                          // safetyFactor (e.g., 1.0..1.2)
			, double>? _swabEstimator;

		public double HoistSpeed_mpm { get; set; } = 10.0;   // tune from UI if you like
		public double SwabSafety { get; set; } = 1.1;        // mimic sim’s 1.1
		public void SetSwabEstimator(Func<IReadOnlyList<NumericalTripModelService.Layer>, double, double, double, double, double> f)
			=> _swabEstimator = f;

		// ----------------- public DTOs -----------------
		public sealed class DraftStep
		{
			// user-editable
			public double TargetBitMD_m { get; set; } // where they plan to hoist to
			public double? TopFill_m3 { get; set; }
			public double? TopFillRho_kgpm3 { get; set; }
			public double HoldSABP_kPa { get; set; }
			public bool IsLocked { get; internal set; }

			// conveniences for UI
			public int Index { get; internal set; } // visual row #
		}

		public sealed record StepPreview(
			double WetBackfill_m3,
			double DryBackfill_m3,
			double TargetSabpStatic_kPa,
			double TargetSabpDynamic_kPa,
			double ExpectedPitGain_m3,
			double ExpectedAnnulusESD_TD_kgpm3);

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

		public sealed record TripStepLogRow(
			int Index,
			double OldBitMD_m,
			double BitMD_m,
			bool FloatClosed,
			string FloatIntent,
			double PstrBit_kPa,
			double PannBit_kPa,
			double DP_Bit_kPa,
			double SABP_kPa,
			double ESD_TD_kgpm3,
			double ExpectedPitGain_m3,
			double RecommendedBackfill_m3,
			double RecommendedBackfillRho_kgpm3,
			double ActualTopFill_m3,
			double ActualTopFillRho_kgpm3,
			double PitGainFromPulse_m3,
			double Tanks_m3);

		public sealed record RealTimeJobReport(
			double TotalTopFill_m3,
			double TotalPitGain_m3,
			List<RealTimeJobReport.StepCompare> Steps)
		{
			public sealed record StepCompare(
				int Index,
				double BitMD_m,
				double SimSABP_kPa,
				double ActualSABP_kPa,
				double SimESD_TD_kgpm3,
				double ActualESD_TD_kgpm3,
				double ActualTopFill_m3,
				double PitGainFromPulse_m3);
		}

		// ----------------- engine state -----------------
		private IGeometryService _geom = default!;
		private Func<double, double> _tvd = default!;
		private NumericalTripModelService.Stack _str = default!;
		private NumericalTripModelService.Stack _ann = default!;
		private readonly List<NumericalTripModelService.Layer> _pocket = new();

		private NumericalTripModelService.TripInput? _simInput;
		private IReadOnlyList<TripStep>? _simSteps;

		private double _bitMD;
		private double _sabp_kPa;
		private double _targetESD_TD_kgpm3;
		private double _crack_kPa, _reseat_kPa;
		private double _parcelVol_m3;
		private double _tanks_m3;
		private bool _wasClosedPrev = true;

		// for undo: a pristine snapshot of the initialized columns/parameters
		private (NumericalTripModelService.Stack str,
			NumericalTripModelService.Stack ann,
			List<NumericalTripModelService.Layer> pocket,
			double bitMD, double sabp, double tanks,
			bool wasClosedPrev) _snapshot;

		public ObservableCollection<DraftStep> Drafts { get; } = new();
		public ObservableCollection<CommitRow> Commits { get; } = new();

		// ----------------- wiring -----------------
		public void New(NumericalTripModelService.TripInput simInput, IGeometryService geom)
		{
			if (simInput is null) throw new ArgumentNullException(nameof(simInput));
			if (geom is null) throw new ArgumentNullException(nameof(geom));
			if (simInput.TvdOfMd is null)
				throw new InvalidOperationException(
					"TripInput.TvdOfMd must be provided (e.g., md => trajectory.TvdFromMd(md)).");

			// Wire inputs and basic fields
			_simInput = simInput;
			_geom = geom;
			_tvd = simInput.TvdOfMd;

			_bitMD = simInput.StartBitMD_m;
			_sabp_kPa = simInput.InitialSABP_kPa;
			_crack_kPa = simInput.CrackFloatPressure_kPa;
			_reseat_kPa = Math.Max(0.0, _crack_kPa * 0.10); // same heuristic used elsewhere
			_parcelVol_m3 = Math.Max(1e-6, simInput.ParcelVolume_m3);
			_targetESD_TD_kgpm3 = simInput.TargetESDAtBit_kgpm3; // (name kept for compatibility)

			// Build fresh stacks
			_str = new NumericalTripModelService.Stack(NumericalTripModelService.Side.String, _geom, _tvd);
			_ann = new NumericalTripModelService.Stack(NumericalTripModelService.Side.Annulus, _geom, _tvd);

			// Seed base mud everywhere to current bit depth
			_str.SeedUniform(simInput.BaseMudDensity_kgpm3, 0.0, _bitMD);
			_ann.SeedUniform(simInput.BaseMudDensity_kgpm3, 0.0, _bitMD);

			// Paint slug in STRING from surface to PlaceAtMD (capped at bit)
			if (simInput.SlugPlaceAtMD_m > 0 && simInput.SlugDensity_kgpm3 > 0)
				NumericalTripModelService.StackOps.PaintInterval(
					_str, 0.0, Math.Min(_bitMD, simInput.SlugPlaceAtMD_m), simInput.SlugDensity_kgpm3);

			// Reset bookkeeping
			_pocket.Clear();
			_tanks_m3 = 0.0;
			_wasClosedPrev = true;

			// —— One-time slug equalization at reset (NOT on every suggest/preview) ——
			_didInitialEqualization = false;
			_initialPitGain_m3 = 0.0;

			if (simInput.SlugTotalVolume_m3 > EPS && simInput.SlugDensity_kgpm3 > 0)
			{
				// Maintain target ESD@TD while pulsing across the bit
				double tdTvd = _tvd(_bitMD);
				double targetP_TD_kPa = _targetESD_TD_kgpm3 * G * tdTvd / 1000.0;

				double sabpLocal = _sabp_kPa; // will be updated parcel-by-parcel
				double moved = SlugPulse_Parcels(
					_str, _ann, ref sabpLocal,
					_bitMD, _reseat_kPa, _parcelVol_m3,
					_geom, _tvd, targetP_TD_kPa, _pocket,
					enableDebug: false);

				_sabp_kPa = sabpLocal;
				if (moved > 1e-12)
				{
					_tanks_m3 += moved; // pit gain from initial equalization
					_initialPitGain_m3 = moved;
				}

				_didInitialEqualization = true;
				_str.EnsureInvariants(_bitMD);
				_ann.EnsureInvariants(_bitMD);
			}

			// Finalize a pristine snapshot for undo/replay
			SaveSnapshot();

			// Clear any old UI rows
			Drafts.Clear();
			Commits.Clear();
		}

		public DraftStep AddStep()
		{
			var d = new DraftStep
			{
				Index = Drafts.Count + Commits.Count + 1,
				TargetBitMD_m = Math.Max(0.0, _bitMD - 5.0), // small default pull; user edits
				HoldSABP_kPa = _sabp_kPa
			};
			Drafts.Add(d);
			return d;
		}

		public StepPreview Forecast(DraftStep draft)
		{
			// clamp target MD
			double targetMD = Math.Max(0.0, Math.Min(draft.TargetBitMD_m, _bitMD));
			double dL = _bitMD - targetMD;

			// geometry helpers
			double wet = _geom.VolumeOfStringOD_m3(targetMD, _bitMD);
			double dry = _geom.SteelArea_m2(_bitMD) * dL;

			// clone current state
			var sC = Clone(_str);
			var aC = Clone(_ann);
			var pC = _pocket.Select(L => new NumericalTripModelService.Layer
				{ Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD }).ToList();

			// optional preview top fill BEFORE any pulse preview
			if ((draft.TopFill_m3 ?? 0) > 1e-12 && (draft.TopFillRho_kgpm3 ?? 0) > 0)
				aC.AddBackfillFromSurface(draft.TopFillRho_kgpm3!.Value, draft.TopFill_m3!.Value, _bitMD);

			// static SABP target
			double tdTvd = _tvd(_bitMD);
			double targetP_TD_kPa = _targetESD_TD_kgpm3 * G * tdTvd / 1000.0;
			var totalsAnn = SumRowsAboveBit(aC, _bitMD, _tvd, _geom);
			var totalsPok = SumPocket(pC, _bitMD, _tvd);
			double sabpStatic = Math.Max(0.0, targetP_TD_kPa - totalsPok.dP_kPa - totalsAnn.dP_kPa);
			double sabpDynamic = sabpStatic; // hook swab later

			// expected pulse outcome if open/near-open
			double sabpLocal = Math.Max(0.0, draft.HoldSABP_kPa);
			var (pitGain, esdAfter) = PredictOnePulsePitGainAndESD(sC, aC, pC, _bitMD, sabpLocal,
				_reseat_kPa, _parcelVol_m3, _tvd, _geom, _targetESD_TD_kgpm3);

			return new StepPreview(wet, dry, sabpStatic, sabpDynamic, pitGain, esdAfter);
		}

		public void CommitStep(DraftStep draft)
		{
			if (draft.IsLocked) return;

			// 0) Start from the user's requested static choke (may be re-tuned later)
			_sabp_kPa = Math.Max(0.0, draft.HoldSABP_kPa);

			double oldBit = _bitMD;
			double newBit = Math.Max(0.0, Math.Min(draft.TargetBitMD_m, oldBit));
			double dL = oldBit - newBit;

			// Cache requested top-fill (applied later, after hoist/pocket)
			double requestedFill = Math.Max(0.0, draft.TopFill_m3 ?? 0.0);
			double requestedFillRho = Math.Max(0.0, draft.TopFillRho_kgpm3 ?? 0.0);

			// 1) Decide float state at OLD bit (before any carve/hoist)
			double Pann_bit = _ann.PressureAtBit_kPa(_sabp_kPa, oldBit);
			double Pstr_bit = _str.PressureAtBit_kPa(0.0, oldBit);
			bool floatClosed = (Pstr_bit <= Pann_bit);

			// --- NEW: allow swab to crack the float for this step ---
			double dL_forStep = Math.Max(0.0, dL);
			double swab_kPa = 0.0;
			if (_swabEstimator != null && dL_forStep > 1e-9)
			{
				// Estimate the swab drop we’ll see as we start pulling this step
				swab_kPa = Math.Max(0.0, _swabEstimator(_ann.DebugLayers, oldBit, dL_forStep, HoistSpeed_mpm, SwabSafety));
			}

			// Dynamic annulus pressure at the bit when hoist begins
			double Pann_dyn = Math.Max(0.0, Pann_bit - swab_kPa);

			// If it was closed, check whether swab will open it as we start this step
			bool willCrackWithSwab = (Pstr_bit - Pann_dyn) >= _crack_kPa - 1e-6;
			bool justCracked = (!floatClosed && _wasClosedPrev) || (floatClosed && _wasClosedPrev && willCrackWithSwab);

			// If swab implies cracking, treat as open for the rest of this step’s logic
			if (floatClosed && willCrackWithSwab)
				floatClosed = false;

			// 2) If just cracked, run one parcel pulse (string→annulus) that re-tunes SABP each parcel
			double pulsePitGain_m3 = 0.0;
			if (justCracked)
			{
				pulsePitGain_m3 = SlugPulseOnceInternal(ref _sabp_kPa, oldBit, _reseat_kPa, _parcelVol_m3, _tvd,
					_targetESD_TD_kgpm3, enableDebug: false);
				if (pulsePitGain_m3 > 1e-12) _tanks_m3 += pulsePitGain_m3;

				// Refresh float state after pulse
				Pann_bit = _ann.PressureAtBit_kPa(_sabp_kPa, oldBit);
				Pstr_bit = _str.PressureAtBit_kPa(0.0, oldBit);
				floatClosed = (Pstr_bit <= Pann_bit);
			}

			// 3) Perform the hoist and pocket creation (matches simulator ordering)
			double lenPocket = 0.0;
			double mPocket = 0.0, vPocket = 0.0;

			if (dL > 1e-12)
			{
				if (floatClosed)
				{
					// CLOSED: string rides with the pipe (absolute MD shift up); annulus stays in well frame
					_str.TranslateAllLayersBy(-dL, oldBit);

					// Carve annulus bottom by dL (fluid that will feed the below-bit pocket)
					var (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(_ann, true, dL, _geom);

					// Wet-pull OD displacement adds to annulus-side contribution this step
					double vSteelWet_m3 = _geom.VolumeOfStringOD_m3(oldBit - dL, oldBit);
					double rhoAnn = vA > 1e-12 ? (mA / vA) : EstimateAnnulusRhoNearBit();
					mA += rhoAnn * vSteelWet_m3;
					vA += vSteelWet_m3;

					mPocket = mA;
					vPocket = vA;
					lenPocket = lenA; // ≈ dL

					// Clamp/merge at old bit, then move bit
					_ann.EnsureInvariants(oldBit);

					_bitMD = newBit;
					_str.EnsureInvariants(_bitMD);
					_ann.EnsureInvariants(_bitMD);

					// Append pocket at the NEW bit with the mixed density
					double rhoMix = (vPocket > 1e-12) ? (mPocket / vPocket) : EstimateAnnulusRhoNearBit();
					PocketAddBelowBit(_pocket, _bitMD, rhoMix, lenPocket);
				}
				else
				{
					// OPEN: both sides drain into the pocket; steel is DRY displacement credited to annulus side
					var (lenS, mS, vS) = NumericalTripModelService.StackOps.TakeBottomMassByLen(_str, false, dL, _geom);
					var (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(_ann, true, dL, _geom);

					double vSteelDry_m3 = _geom.SteelArea_m2(oldBit) * dL;
					double rhoAnn = vA > 1e-12 ? (mA / vA) : EstimateAnnulusRhoNearBit();
					mA += rhoAnn * vSteelDry_m3;
					vA += vSteelDry_m3;

					mPocket = mA + mS;
					vPocket = vA + vS;
					lenPocket = Math.Min(lenA, lenS); // ≈ dL

					// Move bit and re-anchor both stacks (flows exchanged already at bit)
					_bitMD = newBit;
					_ann.AdjustBit(_bitMD);
					_str.AdjustBit(_bitMD);
					_ann.EnsureInvariants(_bitMD);
					_str.EnsureInvariants(_bitMD);

					// Append pocket at the NEW bit
					double rhoMix = (vPocket > 1e-12) ? (mPocket / vPocket) : EstimateAnnulusRhoNearBit();
					PocketAddBelowBit(_pocket, _bitMD, rhoMix, lenPocket);
				}

				_wasClosedPrev = floatClosed;
			}

			// 4) Apply TOP-FILL from surface *after* hoist/pocket (sim order). This reduces tanks.
			double actualFill = 0.0;
			double actualFillRho = 0.0;
			if (requestedFill > 1e-12 && requestedFillRho > 0.0)
			{
				_ann.AddBackfillFromSurface(requestedFillRho, requestedFill, _bitMD);
				_tanks_m3 = Math.Max(0.0, _tanks_m3 - requestedFill);
				_ann.EnsureInvariants(_bitMD);
				actualFill = requestedFill;
				actualFillRho = requestedFillRho;
			}

			// 5) Recompute static SABP now to hit target ESD@TD with the updated columns (like the sim)
			{
				double tdTvd = _tvd(_bitMD);
				double targetP_TD_kPa = _targetESD_TD_kgpm3 * G * tdTvd / 1000.0;
				var totalsAnn = SumRowsAboveBit(_ann, _bitMD, _tvd, _geom);
				var totalsPok = SumPocket(_pocket, _bitMD, _tvd);
				double sabpStatic = Math.Max(0.0, targetP_TD_kPa - totalsPok.dP_kPa - totalsAnn.dP_kPa);
				_sabp_kPa = sabpStatic;
			}

			// 6) Capture status for the commit row
			var st = GetStatus();
			Commits.Add(new CommitRow(
				Index: Commits.Count + 1,
				OldBitMD_m: oldBit,
				NewBitMD_m: _bitMD,
				FloatClosedAfter: st.FloatClosed,
				SABP_kPa: st.SABP_kPa,
				ESD_TD_kgpm3: st.ESD_TD_kgpm3,
				ActualTopFill_m3: actualFill,
				ActualTopFillRho_kgpm3: actualFillRho,
				PitGainFromPulse_m3: pulsePitGain_m3,
				Tanks_m3: st.Tanks_m3
			));

			draft.IsLocked = true;
			Drafts.Remove(draft);
		}

		public void DeleteLastCommittedStep()
		{
			if (Commits.Count == 0) return;
			// remove last
			var removed = Commits[^1];
			Commits.RemoveAt(Commits.Count - 1);

			// rebuild from snapshot + replay remaining commits
			RestoreSnapshot();
			var toReplay = Commits.ToList();
			Commits.Clear();

			foreach (var c in toReplay)
			{
				var d = new DraftStep
				{
					TargetBitMD_m = c.NewBitMD_m,
					TopFill_m3 = c.ActualTopFill_m3,
					TopFillRho_kgpm3 = c.ActualTopFillRho_kgpm3,
					HoldSABP_kPa = c.SABP_kPa
				};
				CommitStep(d);
			}
		}

		public void BindToSimulation(NumericalTripModelService.TripInput input, IReadOnlyList<TripStep> simSteps)
		{
			_simInput = input;
			_simSteps = simSteps;
		}

		public RealTimeJobReport FinalizeJobComparison()
		{
			var steps = new List<RealTimeJobReport.StepCompare>(Commits.Count);
			double topFillTot = 0.0, pitTot = 0.0;

			foreach (var row in Commits)
			{
				double simSabp = 0.0, simEsd = 0.0;
				if (_simSteps != null && _simSteps.Count > 0)
				{
					TripStep? best = null;
					double bestD = double.MaxValue;
					foreach (var s in _simSteps)
					{
						double d = Math.Abs(s.BitMD_m - row.NewBitMD_m);
						if (d < bestD)
						{
							bestD = d;
							best = s;
						}
					}

					if (best != null)
					{
						simSabp = best.SABP_kPa;
						simEsd = best.ESDatTD_kgpm3;
					}
				}

				steps.Add(new RealTimeJobReport.StepCompare(
					row.Index,
					row.NewBitMD_m,
					simSabp,
					row.SABP_kPa,
					simEsd,
					row.ESD_TD_kgpm3,
					row.ActualTopFill_m3,
					row.PitGainFromPulse_m3));

				topFillTot += row.ActualTopFill_m3;
				pitTot += row.PitGainFromPulse_m3;
			}

			return new RealTimeJobReport(topFillTot, pitTot, steps);
		}

		public RealTimeStatus GetStatus()
		{
			double bitTvd = _tvd(_bitMD);
			double tdTvd = _tvd(_bitMD);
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

			double expectedPitGain = 0.0, expectedESD = esdTD;
			if (!closed || dP >= _crack_kPa - 1e-6)
			{
				(expectedPitGain, expectedESD) = PredictOnePulsePitGainAndESD(
					_str, _ann, _pocket, _bitMD, _sabp_kPa, _reseat_kPa, _parcelVol_m3, _tvd, _geom,
					_targetESD_TD_kgpm3);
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
				WillOpenNow = (dP >= _crack_k_pa_safe(_crack_kPa) - 1e-6),
				MD_ToOpenIfClosed_m = mdToOpen,
				ExpectedPitGainIfOpen_m3 = expectedPitGain,
				ExpectedAnnulusESD_TD_kgpm3 = expectedESD,
				LastPulsePitGain_m3 = 0, // we don’t retain “last” here; commit row records per-step pit gain
				CumulativePitGain_m3 = Commits.Sum(c => c.PitGainFromPulse_m3),
				HasSlugInString = slug.ok,
				SlugTopMD_m = slug.ok ? slug.topMD : -1,
				SlugTopTVD_m = slug.ok ? slug.topTVD : -1,
				SlugBlockLen_m = slug.ok ? slug.lenMD : 0,
				SlugBlockVol_m3 = slug.ok ? slug.vol_m3 : 0
			};
		}

		// ----------------- internals (mostly copied/tightened from your prior file) -----------------
		private void SaveSnapshot()
		{
			_snapshot = (
				Clone(_str),
				Clone(_ann),
				_pocket.Select(L => new NumericalTripModelService.Layer
					{ Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD }).ToList(),
				_bitMD, _sabp_kPa, _tanks_m3, _wasClosedPrev
			);
		}

		private void RestoreSnapshot()
		{
			_str = Clone(_snapshot.str);
			_ann = Clone(_snapshot.ann);
			_pocket.Clear();
			_pocket.AddRange(_snapshot.pocket.Select(L => new NumericalTripModelService.Layer
				{ Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD }));
			_bitMD = _snapshot.bitMD;
			_sabp_kPa = _snapshot.sabp;
			_tanks_m3 = _snapshot.tanks;
			_wasClosedPrev = _snapshot.wasClosedPrev;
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

		private static double RhoAtBit(NumericalTripModelService.Stack str, double bitMD)
		{
			var Ls = str.DebugLayers;
			return (Ls.Count > 0) ? Ls[^1].Rho : 0.0;
		}

		public double InferBaseRho()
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

		private static void PocketAddBelowBit(List<NumericalTripModelService.Layer> pocket, double bitMD, double rho,
			double len)
		{
			if (len <= EPS) return;
			pocket.Add(new NumericalTripModelService.Layer { Rho = rho, TopMD = bitMD, BottomMD = bitMD + len });
		}

		private static (double pitGain_m3, double esdTD_kgpm3) PredictOnePulsePitGainAndESD(
			NumericalTripModelService.Stack str,
			NumericalTripModelService.Stack ann,
			List<NumericalTripModelService.Layer> pocket,
			double bitMD,
			double sabp_kPa,
			double reseat_kPa,
			double parcelVol_m3,
			Func<double, double> tvdOfMd,
			IGeometryService geom,
			double targetESD_TD_kgpm3)
		{
			var sC = Clone(str);
			var aC = Clone(ann);
			var pC = pocket.Select(L => new NumericalTripModelService.Layer
				{ Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD }).ToList();

			double tdTvd = tvdOfMd(bitMD);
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

		private double SlugPulseOnceInternal(
			ref double sabp_kPa, double bitMD, double reseat_kPa, double parcelVol_m3,
			Func<double, double> tvdOfMd, double targetESD_TD_kgpm3, bool enableDebug)
		{
			double targetP_TD_kPa = targetESD_TD_kgpm3 * G * tvdOfMd(bitMD) / 1000.0;

			return SlugPulse_Parcels(
				_str, _ann, ref sabp_kPa,
				bitMD, reseat_kPa, parcelVol_m3,
				_geom, tvdOfMd, targetP_TD_kPa, _pocket, enableDebug);
		}

		// identical to the version you already have in NumericalTripModelService.cs (kept private here)
		private static double SlugPulse_Parcels(
			NumericalTripModelService.Stack stringStack,
			NumericalTripModelService.Stack annulusStack,
			ref double sabp_kPa,
			double bitMD,
			double reseat_kPa,
			double parcelVol_m3,
			IGeometryService geom,
			Func<double, double> tvdOfMd,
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
				stringStack.AddAirFromSurface(vS, bitMD, geom);
				double pitGain_m3 = annulusStack.InjectParcelAtBit_PushUphole(rhoParcel, vS, bitMD, geom);
				moved_m3 += pitGain_m3;

				annulusStack.EnsureInvariants(bitMD);
				stringStack.EnsureInvariants(bitMD);

				if (enableDebug)
				{
					System.Diagnostics.Debug.WriteLine(
						$"[parcel-pulse] String→Ann MD=[{(bitMD - lenS):F1}-{bitMD:F1}] V={vS:F3} m³ ρ={rhoParcel:F1} pit+={pitGain_m3:F3} m³");
				}

				var totalsPok = SumPocket(pocketLayers, bitMD, tvdOfMd);
				var totalsAnn = SumRowsAboveBit(annulusStack, bitMD, tvdOfMd, geom);
				double sabp_raw = Math.Max(0.0, targetP_TD_kPa - totalsPok.dP_kPa - totalsAnn.dP_kPa);
				sabp_kPa = Math.Max(0.0, sabp_raw);
			}

			return moved_m3;
		}

		// tiny helper to avoid typos
		private static double _crack_k_pa_safe(double c) => c;
// --- 🔧 SHIMS FOR VIEWMODEL COMPATIBILITY --- //

		public void Initialize(
			Func<double, double> tvdOfMd,
			IGeometryService geom,
			double bitMD,
			double shoeTvd_m,
			double baseRho_kgpm3,
			double slugRho_kgpm3,
			double slugTopMD_m,
			double slugTotalVolume_m3,
			double crack_kPa,
			double reseat_kPa,
			double targetESD_TD_kgpm3,
			double initialSABP_kPa,
			double parcelVol_m3 = 0.1)
		{
			var fakeInput = new NumericalTripModelService.TripInput
			{
				StartBitMD_m = bitMD,
				BaseMudDensity_kgpm3 = baseRho_kgpm3,
				SlugDensity_kgpm3 = slugRho_kgpm3,
				SlugPlaceAtMD_m = slugTopMD_m,
				SlugTotalVolume_m3 = slugTotalVolume_m3,
				CrackFloatPressure_kPa = crack_kPa,
				ParcelVolume_m3 = parcelVol_m3,
				TargetESDAtBit_kgpm3 = targetESD_TD_kgpm3,
				InitialSABP_kPa = initialSABP_kPa,
				ShoeTvd_m = shoeTvd_m,
				EndMD_m = 0,
				// ✅ the missing line:
				TvdOfMd = tvdOfMd
			};

			New(fakeInput, geom);
		}

		// expose Geometry for SuggestForRow()
		public IGeometryService Geometry => _geom;

		// compatibility helper for ViewModel Preview button
		public (double pitGain_m3, double esdTD_kgpm3) PredictOnePulsePitGainAndESD_ForDraft(
			double pull_m,
			double topFill_m3,
			double topFillRho_kgpm3,
			double holdSABP_kPa)
		{
			// Delegate to the real-time preview we already have
			return GetHelpersFor(_bitMD - pull_m, holdSABP_kPa) is var h
				? (h.ExpectedPitGain_m3, h.ExpectedAnnulusESD_TD_kgpm3)
				: (0, 0);
		}

		// compatibility wrapper for your Lock() call
		public TripStepLogRow RunSingleStep(
			int stepIndex,
			double pullLength_m,
			double? topFill_m3,
			double? topFillRho_kgpm3,
			double holdSABP_kPa,
			double? overrideBackfillRho_kgpm3 = null)
		{
			// mimic the older behavior: commit one draft internally
			var draft = new DraftStep
			{
				TargetBitMD_m = Math.Max(0.0, _bitMD - pullLength_m),
				TopFill_m3 = topFill_m3,
				TopFillRho_kgpm3 = topFillRho_kgpm3,
				HoldSABP_kPa = holdSABP_kPa
			};

			CommitStep(draft);

			var s = GetStatus();
			return new TripStepLogRow(
				stepIndex,
				OldBitMD_m: _bitMD + pullLength_m,
				BitMD_m: _bitMD,
				FloatClosed: s.FloatClosed,
				FloatIntent: s.FloatClosed ? "Closed" : "Open",
				PstrBit_kPa: s.PstrBit_kPa,
				PannBit_kPa: s.PannBit_kPa,
				DP_Bit_kPa: s.DP_Bit_kPa,
				SABP_kPa: s.SABP_kPa,
				ESD_TD_kgpm3: s.ESD_TD_kgpm3,
				ExpectedPitGain_m3: s.ExpectedPitGainIfOpen_m3,
				RecommendedBackfill_m3: 0,
				RecommendedBackfillRho_kgpm3: 0,
				ActualTopFill_m3: topFill_m3 ?? 0,
				ActualTopFillRho_kgpm3: topFillRho_kgpm3 ?? 0,
				PitGainFromPulse_m3: s.LastPulsePitGain_m3,
				Tanks_m3: s.Tanks_m3
			);
		}

		public StepPreview GetHelpersFor(double targetBitMD_m, double holdSABP_kPa)
		{
			// clamp target
			targetBitMD_m = Math.Max(0.0, Math.Min(targetBitMD_m, _bitMD));
			double dL = _bitMD - targetBitMD_m;

			// geometry (wet/dry)
			double wet_m3 = _geom.VolumeOfStringOD_m3(targetBitMD_m, _bitMD);
			double dry_m3 = _geom.SteelArea_m2(_bitMD) * dL;

			// clone current state (no mutation)
			var sC = Clone(_str);
			var aC = Clone(_ann);
			var pC = _pocket.Select(L => new NumericalTripModelService.Layer
				{ Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD }).ToList();

			// static SABP target (match sim)
			double tdTvd = _tvd(_bitMD);
			double targetP_TD_kPa = _targetESD_TD_kgpm3 * G * tdTvd / 1000.0;

			var totalsAnn = SumRowsAboveBit(aC, _bitMD, _tvd, _geom);
			var totalsPok = SumPocket(pC, _bitMD, _tvd);
			double sabpStatic = Math.Max(0.0, targetP_TD_kPa - totalsPok.dP_kPa - totalsAnn.dP_kPa);
			double sabpDynamic = sabpStatic; // plug swab later

			// expected pulse outcome at the requested hold SABP
			var (pitGain, esdAfter) = PredictOnePulsePitGainAndESD(
				sC, aC, pC, _bitMD, Math.Max(0.0, holdSABP_kPa),
				_reseat_kPa, _parcelVol_m3, _tvd, _geom, _targetESD_TD_kgpm3);

			return new StepPreview(
				WetBackfill_m3: wet_m3,
				DryBackfill_m3: dry_m3,
				TargetSabpStatic_kPa: sabpStatic,
				TargetSabpDynamic_kPa: sabpDynamic,
				ExpectedPitGain_m3: pitGain,
				ExpectedAnnulusESD_TD_kgpm3: esdAfter);
		}
		// --- END engine ---
	}
}
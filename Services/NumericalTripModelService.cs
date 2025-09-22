using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
	public interface INumericalTripModelService
	{
		(bool ok, string message) ValidateInputs(TripInputs input);
		IReadOnlyList<TripStep> Run(TripInputs input);
	}

	public sealed class NumericalTripModelService : INumericalTripModelService
	{
		private const double G = 9.80665;

		private readonly ITrajectoryService _traj;
		private readonly IGeometryService _geom;

		public NumericalTripModelService(ITrajectoryService traj, IGeometryService geom)
		{
			_traj = traj;
			_geom = geom;
		}

		// ------------------- Public API -------------------

		public (bool ok, string message) ValidateInputs(TripInputs input)
		{
			if (input.Surveys is null || input.Surveys.Count < 1)
				return (false, "No surveys provided.");
			if (input.DrillString is null || input.DrillString.Count < 1)
				return (false, "No drill string sections provided.");
			if (input.Annulus is null || input.Annulus.Count < 1)
				return (false, "No annulus sections provided.");
			if (input.Settings.Step_m <= 0)
				return (false, "Step must be > 0.");
			if (input.Settings.StartMD_m <= input.Settings.EndMD_m)
				return (false, "StartMD must be deeper than EndMD.");
			if (input.Slug.TotalVolume_m3 < 0 || input.Backfill.FixedVolume_m3 < 0)
				return (false, "Volumes must be non-negative.");
			if (input.Settings.BaseMudDensity_kgpm3 < 500 || input.Settings.BaseMudDensity_kgpm3 > 2000)
				return (false, "Base mud density out of expected range.");
			if (input.Slug.Density_kgpm3 < 500 || input.Slug.Density_kgpm3 > 2500)
				return (false, "Slug density out of expected range.");

			try
			{
				_traj.ValidateSurveys(input.Surveys.ToList());
			}
			catch (Exception ex)
			{
				return (false, $"Survey validation failed: {ex.Message}");
			}

			return (true, "OK");
		}

		public IReadOnlyList<TripStep> Run(TripInputs input)
		{
			var (ok, msg) = ValidateInputs(input);
			if (!ok) throw new ArgumentException(msg);

			// Build helpers
			var trajRes = _traj.Compute(input.Surveys);
			var tvdOfMd = _traj.BuildTvdOfMd(trajRes);
			double bitMD = input.Settings.StartMD_m;
			double step = Math.Abs(input.Settings.Step_m);

			// Initialize layer stacks (string + annulus). For this first pass:
			// - String contains: [top->bit] Base mud, with a slug at the bottom sized by slug volume.
			// - Annulus contains: [surface->bit] Base mud.
			var stringStack = new LayerStack(side: FlowSide.String, _geom, tvdOfMd);
			var annulusStack = new LayerStack(side: FlowSide.Annulus, _geom, tvdOfMd);

			// Seed annulus: one layer base mud from surface to bit
			annulusStack.SeedUniform(input.Settings.BaseMudDensity_kgpm3, surfaceMD: 0.0, bitMD);

			// Seed string: base mud everywhere, but inject a slug at the bottom sized by volume
			stringStack.SeedUniform(input.Settings.BaseMudDensity_kgpm3, surfaceMD: 0.0, bitMD);

			// Seed string with base mud + placed slug (from 0m down to PlaceAtMD)
			if (input.Slug.TotalVolume_m3 > 0 && input.Slug.PlaceAtMD_m > 0)
			{
				SeedStringWithPlacedSlug(
					stringStack,
					baseRho: input.Settings.BaseMudDensity_kgpm3,
					slugRho: input.Slug.Density_kgpm3,
					placeAtMD: input.Slug.PlaceAtMD_m,  // e.g. 3415
					bitMD: bitMD);
			}
			else
			{
				// No slug: just fill with base mud
				stringStack.SeedUniform(input.Settings.BaseMudDensity_kgpm3, surfaceMD: 0.0, bitMD);
			}

			double backfillRemaining = input.Backfill.FixedVolume_m3;
			double sabp_kPa = input.Settings.InitialSABP_kPa;

			// Pre-compute shoe TVD (use top of first annulus section as “shoe” if cased)
			//double shoeMD = input.Annulus.Min(a => a.ToMD_m);
			double shoeTVD = tvdOfMd(input.Annulus.Max(a => a.ToMD_m));

			var results = new List<TripStep>(capacity: (int)Math.Ceiling((bitMD - input.Settings.EndMD_m) / step) + 2);

			// Main loop: pull up by "step" until EndMD
			while (bitMD > input.Settings.EndMD_m + 1e-9)
			{
				// -------- 0) Step geometry --------
				double nextMD = Math.Max(input.Settings.EndMD_m, bitMD - step);
				double dL = bitMD - nextMD; // pulled this step (m)

				// -------- 1) Remove string internal volume (POOH) --------
				//     (string interval that exits the hole is removed from in-hole volume)
				stringStack.ShrinkInHoleFromTop(dL, bitMD);

				// -------- 2) Move annular fluid to below-bit pocket --------
				// The annular interval that used to be between (nextMD, bitMD) is now below the bit.
				// We don't model the pocket explicitly; just tell the annulus the new bit anchor.
				annulusStack.AdjustBit(depthNewBitMD: nextMD);

				// -------- 3) Backfill the annulus from surface so system stays full --------
				// Compute the net volume required for this pull. Helper already handles piecewise area.
				double needBackfill = annulusStack.RequiredBackfillVolumeForPull(bitMD, nextMD);

				if (needBackfill > 0)
				{
					double disp = input.DrillString.FirstOrDefault()?.Tubular.Displacement_m3perm ?? 0;
					double pipeDisplacement = disp  *
						(bitMD - nextMD);
					
					// 3a) Use fixed backfill volume at specified density first
					if (backfillRemaining > 0)
					{
						double v = Math.Min(pipeDisplacement, needBackfill);
						annulusStack.AddBackfillFromSurface(input.Backfill.BackfillDensity_kgpm3, v, nextMD);
						needBackfill -= v;
						backfillRemaining -= v;
					}

					// 3b) Optionally switch to base mud once fixed volume is consumed
					if (needBackfill > 1e-12 && input.Backfill.SwitchToBaseAfterFixed)
						annulusStack.AddBackfillFromSurface(input.Settings.BaseMudDensity_kgpm3, needBackfill, nextMD);
				}

				// -------- 4) (Optional) Let the slug fall naturally inside string --------
				// If your LayerStack already models slug migration, calling EqualizeAcrossBit
				// is enough. Otherwise, keep this as a no-op.

				// -------- 5) Iterate mud into annulus until pressure converges (u-tube) --------
				// We do a few small relaxation iterations so the across-bit ΔP is ~0 under current SABP.
				// Uses your existing EqualizeAcrossBit(string->annulus only; NRV).
				{
					const int maxIter = 8;
					const double tol_kPa = 5.0; // stop if ΔP equilibrates within ~5 kPa
					double lastESD = double.NaN;

					for (int it = 0; it < maxIter; it++)
					{
						EqualizeAcrossBit(stringStack, annulusStack, sabp_kPa, bitMD: nextMD);

						// crude convergence test: ESD@bit change is tiny
						double bitTVD_iter = tvdOfMd(nextMD);
						double esd_iter = annulusStack.ESDkgpm3AtTVD(bitTVD_iter, sabp_kPa);
						if (!double.IsNaN(lastESD) && Math.Abs(esd_iter - lastESD) * 9.81 < tol_kPa) break;
						lastESD = esd_iter;
					}
				}

				// -------- 6) Apply backpressure to hit target EMW (gentle controller) --------
				// Target: keep ESD@bit between pore and frac window (or on a chosen target).
				// We'll bias to the middle of the window at the bit unless user overrides.
				{
					double bitTVD = tvdOfMd(nextMD);
					// Window at bit
					double pore_kgpm3 = input.Window.PoreGradient_kgpm3AtTVD(bitTVD);
					double frac_kgpm3 = input.Window.FracGradient_kgpm3AtTVD(bitTVD);
					double target_kgpm3;

					target_kgpm3 = input.Settings.PorePressurePlusOverKill_kgpm3;
					
					double esd_now = annulusStack.ESDkgpm3AtTVD(bitTVD, sabp_kPa);

					// kPa needed at surface to nudge ESD at bit toward target:
					// Δp = (target - actual)*ρ_ref*g*ΔTVD_equivalent  -> we approximate with a proportional controller in kPa.
					double err_kgpm3 = target_kgpm3 - esd_now;
					double Kp = 20.0; // small gain: ~20 kPa per kg/m³ error
					double deltaBP = Kp * err_kgpm3;

					// Bound the change to avoid oscillation and respect hardware
					double maxStep_kPa = 150.0;
					deltaBP = Math.Clamp(deltaBP, -maxStep_kPa, maxStep_kPa);

					// Never go negative SABP if your MPD rig can’t pull vacuum:
					sabp_kPa = Math.Max(0.0, sabp_kPa + deltaBP);
				}

				// -------- 7) Record outputs at new bit depth --------
				{
					double bitTVD = tvdOfMd(nextMD);
					double esdBit = annulusStack.ESDkgpm3AtTVD(bitTVD, sabp_kPa);
					double esdShoe = annulusStack.ESDkgpm3AtTVD(shoeTVD, sabp_kPa);

					var (slugTop, slugBot) = stringStack.CurrentSlugMDSpan(nextMD);

					results.Add(new TripStep
					{
						BitMD_m = nextMD,
						BitTVD_m = bitTVD,
						ESDatBit_kgpm3 = esdBit,
						ESDatShoe_kgpm3 = esdShoe,
						SABP_kPa = sabp_kPa,
						SlugTopMD_m = slugTop,
						SlugBottomMD_m = slugBot,
						BackfillRemaining_m3 = Math.Max(backfillRemaining, 0)
					});
				}

				// advance
				bitMD = nextMD;
			}

			return results;

			return results;
		}
		
		private static void SeedStringWithPlacedSlug(
			LayerStack stringStack,
			double baseRho, double slugRho,
			double placeAtMD, // e.g., heel MD where you stopped pumping slug into the pipe
			double bitMD)
		{
			stringStack.SeedUniform(baseRho, surfaceMD: 0.0, bitMD: bitMD);

			// Clamp placement inside [0, bitMD]
			var slugTop = 0.0;
			var slugBottom = Math.Clamp(placeAtMD, 0.0, bitMD);
			if (slugBottom <= slugTop) return;

			// Replace the span [0, slugBottom] with slug rho
			// Do it by carving the first layer(s)
			stringStack.ReplaceTopSpan(slugTop, slugBottom, slugRho);
		}

		// ------------------- Core physics -------------------

		private static void EqualizeAcrossBit(LayerStack stringStack, LayerStack annulusStack, double sabp_kPa,
			double bitMD)
		{
			// Compute pressures at bit on each side; if P_string > P_annulus, drop volume until balance.
			// We use a simple bisection on drop volume in [0, V_stringNearBit].
			double Pann_kPa = annulusStack.PressureAtBit_kPa(sabp_kPa, bitMD);
			double Pstr_kPa = stringStack.PressureAtBit_kPa(bitMD);

			if (Pstr_kPa <= Pann_kPa + 1e-3)
				return; // already balanced (or annulus heavier)

			// Upper bound: all string fluid at the very bottom slice could drop
			double vMax = stringStack.MaxDroppableVolumeAtBit(bitMD);
			if (vMax <= 0) return;

			double lo = 0.0, hi = vMax;
			for (int iter = 0; iter < 40; iter++)
			{
				double mid = 0.5 * (lo + hi);

				stringStack.TryVirtualDropToAnnulus(mid, annulusStack, bitMD, out var vctx);
				double Pann2 = annulusStack.PressureAtBit_kPa(sabp_kPa, bitMD);
				double Pstr2 = stringStack.PressureAtBit_kPa(bitMD);

				bool ok = Pstr2 <= Pann2;
				// revert virtual
				stringStack.RevertVirtual(vctx);
				annulusStack.RevertVirtual(vctx, annulusStack);

				if (ok) hi = mid;
				else lo = mid;

				if (Math.Abs(hi - lo) < 1e-6) break;
			}

			// Apply final drop = hi
			stringStack.CommitDropToAnnulus(hi, annulusStack, bitMD);
		}

		// ------------------- Internal types -------------------

		private enum FlowSide
		{
			String,
			Annulus
		}

		private sealed class Layer
		{
			public double Rho { get; set; } // kg/m3
			public double TopMD { get; set; } // MD top (m)
			public double BottomMD { get; set; } // MD bottom (m)
		}

		private sealed class LayerStack
		{
			private readonly FlowSide _side;
			private readonly IGeometryService _geom;
			private readonly Func<double, double> _tvd;
			private readonly List<Layer> _layers = new(); // ordered top->bottom along the side

			public LayerStack(FlowSide side, IGeometryService geom, Func<double, double> tvdOfMd)
			{
				_side = side;
				_geom = geom;
				_tvd = tvdOfMd;
			}

			public void SeedUniform(double rho, double surfaceMD, double bitMD)
			{
				_layers.Clear();
				_layers.Add(new Layer { Rho = rho, TopMD = surfaceMD, BottomMD = bitMD });
			}
			
			// Replace a top span [topMD, bottomMD] with a new rho by splitting/rewriting layers
			public void ReplaceTopSpan(double topMD, double bottomMD, double newRho)
			{
				if (bottomMD <= topMD) return;

				// Remove any portion of existing layers that sits inside [topMD, bottomMD],
				// then insert a single layer with newRho there, and keep the rest as-is.
				var newLayers = new List<Layer>();
				double cursor = 0.0;

				foreach (var L in _layers)
				{
					// keep part below 'topMD'
					if (L.TopMD < topMD)
					{
						var keepTop = L.TopMD;
						var keepBot = Math.Min(L.BottomMD, topMD);
						if (keepBot > keepTop) newLayers.Add(new Layer { Rho = L.Rho, TopMD = keepTop, BottomMD = keepBot });
					}

					// keep part above 'bottomMD'
					if (L.BottomMD > bottomMD)
					{
						var keepTop = Math.Max(L.TopMD, bottomMD);
						var keepBot = L.BottomMD;
						// We’ll push after inserting slug; defer for now
						newLayers.Add(new Layer { Rho = L.Rho, TopMD = keepTop, BottomMD = keepBot });
					}
				}

				// Insert slug layer and then re-order + normalize
				newLayers.Add(new Layer { Rho = newRho, TopMD = topMD, BottomMD = bottomMD });
				_layers.Clear();
				foreach (var L in newLayers.OrderBy(x => x.TopMD))
					_layers.Add(L);

				// keep contiguous with same rho
				for (int i = _layers.Count - 2; i >= 0; i--)
					if (Math.Abs(_layers[i].Rho - _layers[i + 1].Rho) < 1e-9 &&
					    Math.Abs(_layers[i].BottomMD - _layers[i + 1].TopMD) < 1e-9)
					{
						_layers[i].BottomMD = _layers[i + 1].BottomMD;
						_layers.RemoveAt(i + 1);
					}
			}
			
			// Find length ΔMD from 'topMD' such that VolumeInString(topMD, topMD+Δ) ≈ vol
			private double LengthForVolumeAtTop(double topMD, double vol_m3)
			{
				if (vol_m3 <= 1e-12) return 0.0;

				// Maximum usable length down to the bit
				double maxLen = (_layers.Count > 0 ? _layers[^1].BottomMD : topMD) - topMD;
				if (maxLen <= 0) return 0.0;

				// Binary search for stability with varying capacities
				double lo = 0.0, hi = maxLen;
				for (int it = 0; it < 32; it++)
				{
					double mid = 0.5 * (lo + hi);
					double v = _geom.VolumeInString_m3(topMD, topMD + mid);
					if (v < vol_m3) lo = mid; else hi = mid;
				}
				return Math.Min(hi, maxLen);
			}

			// Put a heavy slug at the TOP: [0 .. slugBottomMD], keep base mud below until the bit
			public void OverlayTopSlug(double rhoSlug, double slugVolume_m3, double bitMD)
			{
				if (slugVolume_m3 <= 1e-12)
					return;

				// Compute the MD length corresponding to the requested slug volume from surface downward
				double slugLen = LengthForVolumeAtTop(0.0, slugVolume_m3);
				double slugBottom = Math.Min(bitMD, slugLen);

				// If we seeded uniform earlier, the first layer is base mud [0..bitMD]
				double baseRho = (_layers.Count > 0) ? _layers[0].Rho : rhoSlug;

				_layers.Clear();
				// Heavy slug at the top
				_layers.Add(new Layer { Rho = rhoSlug, TopMD = 0.0, BottomMD = slugBottom });

				// Base mud from slug bottom to the bit (if any remaining)
				if (slugBottom < bitMD)
					_layers.Add(new Layer { Rho = baseRho, TopMD = slugBottom, BottomMD = bitMD });
			}

			// Seed string as uniform base, then overlay a placed slug as pumped from surface

			public void ShrinkInHoleFromTop(double dL, double currentBitMD)
			{
				// Reduce total in-hole length by dL from the top
				double remaining = dL;
				for (int i = 0; i < _layers.Count && remaining > 0; i++)
				{
					var L = _layers[i];
					double span = L.BottomMD - L.TopMD;
					if (span <= 0) continue;

					double take = Math.Min(span, remaining);
					L.TopMD += take;
					remaining -= take;
				}

				// Drop empty layers
				_layers.RemoveAll(L => L.BottomMD - L.TopMD <= 1e-9);

				// Shift bottoms to new bit depth (re-anchor)
				double currentTop = _layers.Count > 0 ? _layers[0].TopMD : currentBitMD;
				double shift = (currentBitMD - (_layers.Count > 0 ? _layers[^1].BottomMD : currentBitMD));
				if (Math.Abs(shift) > 1e-9)
				{
					foreach (var L in _layers)
					{
						L.TopMD += shift;
						L.BottomMD += shift;
					}
				}
			}

			public void AdjustBit(double depthNewBitMD)
			{
				// Re-anchor the bottom of the stack to bit MD, preserving layer lengths
				if (_layers.Count == 0) return;
				double totalLen = _layers.Sum(L => L.BottomMD - L.TopMD);
				double newTop = Math.Max(0.0, depthNewBitMD - totalLen);
				double cursor = newTop;

				foreach (var L in _layers)
				{
					double len = L.BottomMD - L.TopMD;
					L.TopMD = cursor;
					L.BottomMD = cursor + len;
					cursor = L.BottomMD;
				}
			}

			public double RequiredBackfillVolumeForPull(double oldBitMD, double newBitMD)
			{
				// Approx: integrate annulus capacity between newBitMD..oldBitMD
				return _geom.VolumeInAnnulus_m3(newBitMD, oldBitMD);
			}

			public void AddBackfillFromSurface(double rho, double volume_m3)
			{
				if (volume_m3 <= 0) return;

				// Convert volume to length at top using piecewise annulus area
				double len = _geom.LengthForAnnulusVolume_m(_layers.Count > 0 ? _layers[0].TopMD : 0.0, volume_m3);
				// Extend or add a top layer
				if (_layers.Count > 0 && Math.Abs(_layers[0].Rho - rho) < 1e-6)
				{
					_layers[0].TopMD -= len; // grow upward
					if (_layers[0].TopMD < 0) _layers[0].TopMD = 0;
				}
				else
				{
					// Insert new top layer
					double oldTop = _layers.Count > 0 ? _layers[0].TopMD : 0.0;
					_layers.Insert(0, new Layer { Rho = rho, TopMD = Math.Max(0.0, oldTop - len), BottomMD = oldTop });
				}
			}
			
			// Paint backfill from surface, push stack downward, trim overflow at bottom.
			public void AddBackfillFromSurface(double rho, double volume_m3, double bitMD)
			{
			    if (volume_m3 <= 1e-12) return;

			    // Convert requested volume into MD length starting at surface.
			    double addLen = _geom.LengthForAnnulusVolume_m(0.0, volume_m3);
			    if (addLen <= 0) return;

			    // 1) Ensure there is a top layer with desired rho, covering [0..addLen]
			    if (_layers.Count == 0)
			    {
			        _layers.Add(new Layer { Rho = rho, TopMD = 0.0, BottomMD = Math.Min(addLen, bitMD) });
			    }
			    else if (Math.Abs(_layers[0].Rho - rho) < 1e-6)
			    {
			        // Extend existing top layer
			        _layers[0].TopMD = 0.0;
			        _layers[0].BottomMD = Math.Min(bitMD, _layers[0].BottomMD + addLen);
			    }
			    else
			    {
			        // Insert a fresh top layer
			        _layers.Insert(0, new Layer { Rho = rho, TopMD = 0.0, BottomMD = Math.Min(addLen, bitMD) });
			    }

			    // 2) Push all layers below the top by addLen, preserving individual spans
			    double cursor = _layers[0].BottomMD; // where the next layer should start
			    for (int i = 1; i < _layers.Count; i++)
			    {
			        double span = Math.Max(0.0, (_layers[i].BottomMD - _layers[i].TopMD));
			        double newTop = cursor;
			        double newBottom = newTop + span;
			        _layers[i].TopMD = newTop;
			        _layers[i].BottomMD = newBottom;
			        cursor = newBottom;
			    }

			    // 3) If we overflow the bit, trim from the bottom-most layer(s)
			    double overflow = Math.Max(0.0, cursor - bitMD);
			    for (int i = _layers.Count - 1; overflow > 0 && i >= 0; i--)
			    {
			        double span = _layers[i].BottomMD - _layers[i].TopMD;
			        if (span <= 0) { _layers.RemoveAt(i); continue; }

			        double take = Math.Min(span, overflow);
			        _layers[i].BottomMD -= take;
			        overflow -= take;

			        if (_layers[i].BottomMD - _layers[i].TopMD <= 1e-9)
			            _layers.RemoveAt(i);
			    }

			    // 4) Clean up tiny/empty segments and ensure top starts at 0
			    _layers.RemoveAll(L => L.BottomMD - L.TopMD <= 1e-9);
			    if (_layers.Count > 0 && _layers[0].TopMD > 1e-9)
			        _layers[0].TopMD = 0.0;

			    // 5) Optional: merge adjacent equal-rho layers to keep the stack tidy
			    for (int i = 0; i + 1 < _layers.Count; )
			    {
			        if (Math.Abs(_layers[i].Rho - _layers[i + 1].Rho) < 1e-6 &&
			            Math.Abs(_layers[i].BottomMD - _layers[i + 1].TopMD) < 1e-9)
			        {
			            _layers[i].BottomMD = _layers[i + 1].BottomMD;
			            _layers.RemoveAt(i + 1);
			        }
			        else i++;
			    }
			}

			public double PressureAtBit_kPa(double sabp_kPa, double bitMD)
			{
				// P(surface) = sabp on annulus; 0 on string
				double P0 = _side == FlowSide.Annulus ? sabp_kPa : 0.0;

				double P = P0;
				double z0 = 0.0;
				double tvdBit = _tvd(bitMD);

				foreach (var L in _layers)
				{
					double top = Math.Max(0.0, L.TopMD);
					double bottom = Math.Min(bitMD, L.BottomMD);
					if (bottom <= top) continue;

					double tvdTop = _tvd(top);
					double tvdBottom = _tvd(bottom);
					double dh = Math.Max(0.0, tvdBottom - tvdTop);
					P += L.Rho * G * dh / 1000.0; // Pa->kPa
				}

				return P;
			}

			public double PressureAtBit_kPa(double bitMD)
			{
				// call main method with sabp=0
				return PressureAtBit_kPa(0.0, bitMD);
			}

			public double ESDkgpm3AtTVD(double tvd, double sabp_kPa)
			{
				// Convert total pressure at TVD (annulus) to equivalent static density
				if (_side != FlowSide.Annulus) throw new InvalidOperationException("ESD only defined on annulus.");
				double P = sabp_kPa; // surface
				double accTvd = 0.0;
				foreach (var L in _layers)
				{
					// intersect layer TVD span with [0, tvd]
					double topT = _tvd(L.TopMD);
					double botT = _tvd(L.BottomMD);
					double seg = Math.Clamp(tvd - topT, 0, Math.Max(0, botT - topT));
					P += L.Rho * G * seg / 1000.0;
					accTvd += seg;
					if (accTvd >= tvd) break;
				}

				if (tvd <= 1e-6) return 0;
				// ESD = P / (g * h)
				return (P * 1000.0) / (G * tvd);
			}

			public double MaxDroppableVolumeAtBit(double bitMD)
			{
				// Volume represented by a small bottom slice that can move through the bit.
				// For stability, allow up to e.g. bottom 5 meters equivalent.
				double len = Math.Min(5.0, _layers.Sum(L => L.BottomMD - L.TopMD));
				if (len <= 0) return 0;
				// Use local string area at near-bit (string side only); if annulus side (shouldn't be called), fallback annulus area
				if (_side == FlowSide.String)
					return _geom.VolumeInString_m3(bitMD - len, bitMD);
				else
					return _geom.VolumeInAnnulus_m3(bitMD - len, bitMD);
			}

			// --- Virtual drop context to support bisection without mutating permanently ---
			internal sealed class VirtualCtx
			{
				public int LayersCountBefore { get; set; }
				public Layer? MutatedBottomCopy { get; set; }
				public double DroppedLen { get; set; }
				public double DroppedRho { get; set; }
				public int AnnulusLayersCountBefore { get; set; }
				// NEW: snapshot the last annulus layer (if any) so we can restore exact MDs & rho
				public Layer? AnnulusBottomCopy { get; set; }
			}

			public bool TryVirtualDropToAnnulus(double dropVolume_m3, LayerStack annulus, double bitMD,
				out VirtualCtx ctx)
			{
				ctx = new VirtualCtx
				{
					LayersCountBefore = _layers.Count,
					AnnulusLayersCountBefore = annulus._layers.Count
				};

				if (dropVolume_m3 <= 1e-12 || _layers.Count == 0) return true;

				// Convert volume to length at bottom (string area)
				double len = _geom.LengthForStringVolume_m(bitMD, dropVolume_m3);
				ctx.DroppedLen = len;

				// --- STRING: snapshot bottom
				var bottom = _layers[^1];
				ctx.MutatedBottomCopy = new Layer { Rho = bottom.Rho, TopMD = bottom.TopMD, BottomMD = bottom.BottomMD };

				// --- ANNULUS: snapshot bottom (if any)
				if (annulus._layers.Count > 0)
				{
					var abot = annulus._layers[^1];
					ctx.AnnulusBottomCopy = new Layer { Rho = abot.Rho, TopMD = abot.TopMD, BottomMD = abot.BottomMD };
				}

				// Trim bottom len from string; take its rho
				double newBottom = Math.Max(bottom.TopMD, bottom.BottomMD - len);
				double rho = bottom.Rho;
				ctx.DroppedRho = rho;

				bottom.BottomMD = newBottom;
				if (bottom.BottomMD - bottom.TopMD <= 1e-9) _layers.RemoveAt(_layers.Count - 1);

				// Add same length to annulus just below bit (approx: prepend at bottom)
				annulus.AcceptDropBelowBit(rho, len, bitMD);

				return true;
			}

			public void RevertVirtual(VirtualCtx ctx, LayerStack? annulus = null)
			{
				// --- restore THIS stack (string or annulus depending on who calls) ---
				_layers.RemoveRange(Math.Min(ctx.LayersCountBefore, _layers.Count),
					Math.Max(0, _layers.Count - ctx.LayersCountBefore));

				if (_layers.Count > 0 && ctx.MutatedBottomCopy != null)
				{
					_layers[^1].Rho      = ctx.MutatedBottomCopy.Rho;
					_layers[^1].TopMD    = ctx.MutatedBottomCopy.TopMD;
					_layers[^1].BottomMD = ctx.MutatedBottomCopy.BottomMD;
				}

				// --- restore the OTHER stack (the annulus you mutated during TryVirtualDropToAnnulus) ---
				if (annulus != null)
				{
					annulus._layers.RemoveRange(Math.Min(ctx.AnnulusLayersCountBefore, annulus._layers.Count),
						Math.Max(0, annulus._layers.Count - ctx.AnnulusLayersCountBefore));

					if (annulus._layers.Count > 0 && ctx.AnnulusBottomCopy != null)
					{
						annulus._layers[^1].Rho      = ctx.AnnulusBottomCopy.Rho;
						annulus._layers[^1].TopMD    = ctx.AnnulusBottomCopy.TopMD;
						annulus._layers[^1].BottomMD = ctx.AnnulusBottomCopy.BottomMD;
					}
				}
			}

			public void CommitDropToAnnulus(double dropVolume_m3, LayerStack annulus, double bitMD)
			{
				if (dropVolume_m3 <= 1e-12) return;

				double len = _geom.LengthForStringVolume_m(bitMD, dropVolume_m3);
				if (_layers.Count == 0 || len <= 0) return;

				var bottom = _layers[^1];
				double take = Math.Min(len, bottom.BottomMD - bottom.TopMD);
				double rho = bottom.Rho;

				bottom.BottomMD -= take;
				if (bottom.BottomMD - bottom.TopMD <= 1e-9) _layers.RemoveAt(_layers.Count - 1);

				annulus.AcceptDropBelowBit(rho, take, bitMD);
			}

			private void AcceptDropBelowBit(double rho, double len_m, double bitMD)
			{
				if (_layers.Count == 0 || len_m <= 0)
				{
					_layers.Add(new Layer { Rho = rho, TopMD = bitMD - len_m, BottomMD = bitMD });
					return;
				}

				var last = _layers[^1];
				if (Math.Abs(last.Rho - rho) < 1e-6)
				{
					last.BottomMD += len_m; // extend upward toward bit
					if (last.BottomMD > bitMD) last.BottomMD = bitMD;
				}
				else
				{
					_layers.Add(new Layer { Rho = rho, TopMD = Math.Max(0, bitMD - len_m), BottomMD = bitMD });
				}
			}

			public (double slugTopMD, double slugBottomMD) CurrentSlugMDSpan(double bitMD)
			{
				// Return the deepest heavy layer span in STRING (if side is string)
				if (_side != FlowSide.String || _layers.Count == 0) return (double.NaN, double.NaN);
				var L = _layers[^1];
				return (L.TopMD, L.BottomMD);
			}

			public double LengthForVolumeAtBottom(double bitMD, double vol_m3)
			{
				return _side == FlowSide.String
					? _geom.LengthForStringVolume_m(bitMD, vol_m3)
					: _geom.LengthForAnnulusVolume_m(bitMD, vol_m3);
			}
		}
	}
}
using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Services
{
	internal static class StackExtensions
	{
		public static double PressureAtBit_k_pa_safe(this NumericalTripModelService.Stack ann, double sabp_kPa,
			double bitMD)
			=> ann.PressureAtBit_kPa(sabp_kPa, bitMD);
	}

	public interface INumericalTripModelService
	{
		List<TripStep> Run(NumericalTripModelService.TripInput input, IGeometryService geom);
		List<TripStep> RunMudCap(NumericalTripModelService.TripInput input, IGeometryService geom);
	}

	public sealed class NumericalTripModelService : INumericalTripModelService
	{
		private const double G = 9.81; // m/s²
		private const double EPS = 1e-9;
		private const double RhoAir_kgpm3 = 1.2;

		// -------- Public input DTO --------

		// put this inside NumericalTripModelService (same file), outside Run(), or as a private nested type
		public record StepState(
			double OldBitMD,
			double BitMD,
			double DL,
			double BitTvd,
			bool FloatClosed,
			double CrackFloat_kPa,
			double PstrBit_kPa,
			double PannBit_kPa,
			double VS,
			double MS,
			double VA,
			double MA,
			double LenPocket,
			double RhoMix,
			double PocketTvdCovered,
			double RemainTvd,
			double P_ann_toBit_kPa,
			double P_pocket_toTD_kPa,
			double TargetP_TD_kPa,
			double SABP_kPa,
			double NeedBeforeFill_m3,
			double UsedKill_m3,
			double UsedBase_m3,
			double BackfillRemaining_m3,
			double SABP_Dynamic_kPa,
			double SwabDropToBit_kPa
		);

		public sealed class TripInput
		{
			public required Func<double, double> TvdOfMd { get; init; } // TVD(md)
			public required double ShoeTvd_m { get; init; }
			public required double StartBitMD_m { get; init; }
			public required double EndMD_m { get; init; }
			public required double CrackFloatPressure_kPa { get; init; }
			public double Step_m { get; init; } = 10.0;
			public required double BaseMudDensity_kgpm3 { get; init; }
			public double SlugDensity_kgpm3 { get; init; }
			public double SlugPlaceAtMD_m { get; init; }
			public double SlugTotalVolume_m3 { get; init; }
			public double BackfillDensity_kgpm3 { get; init; }
			public double FixedBackfillVolume_m3 { get; init; }
			public bool SwitchToBaseAfterFixed { get; init; } = true;
			public required double TargetESDAtBit_kgpm3 { get; init; }
			public double InitialSABP_kPa { get; init; } = 0.0;
			public Func<double /*newBitMD*/, double /*oldBitMD*/, double /*m3*/>? PipeDisplacement_m3 { get; init; }
			public bool HoldSABPOpen { get; init; } = false; // NEW: keep SABP at 0 during the run

			public SwabSettings SwabSettings { get; init; } = new SwabSettings();

			public bool SkipSlugEqualizationInSimulation { get; init; } =
				false; // when true, do NOT auto-equalize in Run()

			public double? MeasuredPitGainAtStart_m3 { get; init; } // optional: apply measured pit gain before the run

			// --- Parcel-based setup equalization & debugging ---
			public bool UseParcelEqualizationAtStart { get; init; } =
				true; // use parcel model for the one-time equalization

			public double ParcelVolume_m3 { get; init; } = 0.1; // 100 L parcels for debug-friendly movement
			public bool EnableParcelDebug { get; init; } = false; // emit parcel moves to Debug output
			public bool UseSlugPulse { get; init; } = true;
			public double MaxDumpLenPerCrack_m { get; init; } = 0.0; // 0 => use Step_m
		}

		/// <summary>
		/// Apply a measured pit gain to the STRING only (annulus unchanged).
		/// </summary>
		public void ApplyMeasuredEqualizationPitGain_StringOnly(Stack stringStack, double bitMD,
			double measuredPitGain_m3, double slugRho_kgpm3, double baseRho_kgpm3, IGeometryService geom)
		{
			if (measuredPitGain_m3 <= EPS) return;
			RestructureStringForPitGain_StringOnly(stringStack, bitMD, measuredPitGain_m3, slugRho_kgpm3, baseRho_kgpm3,
				geom);
		}

		// -------- Internal model --------
		public enum Side
		{
			String,
			Annulus
		}

		public sealed class Layer
		{
			public double Rho; // kg/m³
			public double TopMD; // m
			public double BottomMD; // m
		}

		/// <summary>MD-stacked layers, top→bottom. Uses TVD(md) for hydrostatic.</summary>
		public sealed class Stack
		{
			public Side Side { get; }
			private readonly IGeometryService _geom;
			private readonly Func<double, double> _tvd;
			private readonly List<Layer> _L = new(); // ordered top->bottom (increasing MD)

			public Stack(Side side, IGeometryService geom, Func<double, double> tvdOfMd)
			{
				Side = side;
				_geom = geom;
				_tvd = tvdOfMd;
			}

			public List<Layer> DebugLayers => _L;

			public void SeedUniform(double rho, double topMD, double bottomMD)
			{
				_L.Clear();
				_L.Add(new Layer
					{ Rho = rho, TopMD = Math.Min(topMD, bottomMD), BottomMD = Math.Max(topMD, bottomMD) });
			}

			/// <summary>Re-anchor stack to new bit MD preserving per-layer lengths.</summary>
			public void AdjustBit(double newBitMD)
			{
				if (_L.Count == 0) return;
				double totalLen = _L.Sum(x => x.BottomMD - x.TopMD);
				double newTop = Math.Max(0.0, newBitMD - totalLen);

				double cursor = newTop;
				foreach (var x in _L)
				{
					double len = x.BottomMD - x.TopMD;
					x.TopMD = cursor;
					x.BottomMD = (cursor += len);
				}
			}

			/// <summary>Shrink from the top by dL, then re-anchor bottoms at current bit.</summary>
			public void ShrinkFromTop(double dL, double currentBitMD)
			{
				double rem = dL;
				for (int i = 0; i < _L.Count && rem > 0; i++)
				{
					var L = _L[i];
					double span = L.BottomMD - L.TopMD;
					double take = Math.Min(span, rem);
					L.TopMD += take;
					rem -= take;
				}

				_L.RemoveAll(L => L.BottomMD - L.TopMD <= EPS);
				AdjustBit(currentBitMD);
			}
			// inside NumericalTripModelService.Stack
			/// <summary>
			/// Translate every layer by ΔMD in the well's absolute MD frame (positive = deeper).
			/// Then clamp to [0, bitMD] and re-merge.
			/// </summary>
			public void TranslateAllLayersBy(double deltaMD, double bitMD)
			{
				if (_L.Count == 0 || Math.Abs(deltaMD) <= 1e-12) return;
				for (int i = 0; i < _L.Count; i++)
				{
					_L[i].TopMD    += deltaMD;
					_L[i].BottomMD += deltaMD;
				}
				EnsureInvariants(bitMD);
			}

			/// <summary>Backfill at surface by volume (pushes column down, trims at bit).</summary>
			public void AddBackfillFromSurface(double rho, double volume_m3, double bitMD)
			{
				if (volume_m3 <= 1e-12) return;
				double len = _geom.LengthForAnnulusVolume_m(0.0, volume_m3);
				if (len <= 1e-12) return;

				var Ls = _L;

				// Ensure top slice with desired rho at MD=0
				if (Ls.Count == 0 || Math.Abs(Ls[0].TopMD) > 1e-9 || Math.Abs(Ls[0].Rho - rho) > 1e-6)
					Ls.Insert(0, new Layer { Rho = rho, TopMD = 0.0, BottomMD = 0.0 });

				// Extend top slice
				Ls[0].BottomMD += len;

				// Push everything else down-hole by +len
				for (int i = 1; i < Ls.Count; i++)
				{
					Ls[i].TopMD += len;
					Ls[i].BottomMD += len;
				}

				EnsureInvariants(bitMD);
			}

			/// <summary>Annulus hydrostatic to bit (includes SABP if annulus), clamped to current bitMD.</summary>
			public double PressureAtBit_kPa(double sabp_kPa, double bitMD)
			{
				double P = (Side == Side.Annulus ? sabp_kPa : 0.0);

				foreach (var L in _L)
				{
					double a = Math.Max(0.0, Math.Min(L.TopMD, bitMD));
					double b = Math.Max(0.0, Math.Min(L.BottomMD, bitMD));
					if (b <= a) continue;

					double tvdA = _tvd(a);
					double tvdB = _tvd(b);
					double dH = Math.Max(0.0, tvdB - tvdA);
					P += L.Rho * G * dH / 1000.0;
				}

				return P;
			}

			/// <summary>Total pressure to a target TVD (annulus only; uses SABP + layered hydrostatic).</summary>
			public double PressureAtTvd_kPa(double sabp_kPa, double bitMD, double targetTvd)
			{
				if (Side != Side.Annulus) throw new InvalidOperationException("Only for annulus.");
				double hTarget = Math.Min(Math.Max(0.0, targetTvd), Math.Max(0.0, _tvd(bitMD)));
				if (hTarget <= 1e-12) return sabp_kPa;

				double P = sabp_kPa;
				double acc = 0.0;

				foreach (var L in _L)
				{
					double a = Math.Max(0.0, Math.Min(L.TopMD, bitMD));
					double b = Math.Max(0.0, Math.Min(L.BottomMD, bitMD));
					if (b <= a) continue;

					double tvdA = _tvd(a);
					double tvdB = _tvd(b);
					double seg = Math.Min(hTarget - acc, Math.Max(0.0, tvdB - tvdA));
					if (seg <= 1e-12) break;

					P += L.Rho * G * seg / 1000.0;
					acc += seg;
				}

				return P;
			}

			public double ESDkgpm3AtTvd(double targetTvd, double sabp_kPa, double bitMD)
			{
				if (Side != Side.Annulus) throw new InvalidOperationException("ESD only defined on annulus.");
				double h = Math.Min(Math.Max(0.0, targetTvd), Math.Max(0.0, _tvd(bitMD)));
				if (h <= 1e-12) return 0.0;
				double P = PressureAtTvd_kPa(sabp_kPa, bitMD, targetTvd);
				return (P * 1000.0) / (G * h);
			}

			public double RequiredBackfillForPull(double oldBitMD, double newBitMD)
				=> _geom.VolumeInAnnulus_m3(newBitMD, oldBitMD);

			public void EnsureInvariants(double bitMD)
			{
				var Ls = _L;
				if (Ls.Count == 0) return;

				// Clamp, drop empties
				foreach (var L in Ls)
				{
					L.TopMD = Math.Max(0.0, Math.Min(L.TopMD, bitMD));
					L.BottomMD = Math.Max(0.0, Math.Min(L.BottomMD, bitMD));
				}

				Ls.RemoveAll(L => (L.BottomMD - L.TopMD) <= 1e-12);

				// Sort
				Ls.Sort((a, b) => a.TopMD.CompareTo(b.TopMD));

				// Snap contiguity
				if (Ls.Count > 0 && Math.Abs(Ls[0].TopMD) > 1e-9) Ls[0].TopMD = 0.0;
				for (int i = 1; i < Ls.Count; i++)
					Ls[i].TopMD = Ls[i - 1].BottomMD;

				// Merge identical-ρ neighbors
				for (int i = 1; i < Ls.Count;)
				{
					if (Math.Abs(Ls[i].Rho - Ls[i - 1].Rho) < 1e-6 &&
					    Math.Abs(Ls[i].TopMD - Ls[i - 1].BottomMD) < 1e-9)
					{
						Ls[i - 1].BottomMD = Ls[i].BottomMD;
						Ls.RemoveAt(i);
					}
					else i++;
				}
			}

			// inside NumericalTripModelService.Stack (or the Stack in SlugPulseTripService)
			public void AddAirFromSurface(double volume_m3, double bitMD, IGeometryService geom)
			{
				if (Side != Side.String) throw new InvalidOperationException("Air fill applies to STRING only.");
				if (volume_m3 <= 1e-12) return;

				// Convert volume to a string length at surface
				double addLen = geom.LengthForStringVolume_m(0.0, volume_m3);
				if (addLen <= 1e-12) return;

				var Ls = _L;

				// Ensure there's an air slice at MD=0
				const double RhoAir_kgpm3 = 1.2;
				if (Ls.Count == 0 || Math.Abs(Ls[0].TopMD) > 1e-9 || Math.Abs(Ls[0].Rho - RhoAir_kgpm3) > 1e-6)
				{
					Ls.Insert(0, new Layer { Rho = RhoAir_kgpm3, TopMD = 0.0, BottomMD = 0.0 });
				}
					

				// Grow the air slice by addLen
				Ls[0].BottomMD += addLen;

				// Push every other layer down by the same amount
				for (int i = 1; i < Ls.Count; i++)
				{
					Ls[i].TopMD += addLen;
					Ls[i].BottomMD += addLen;
				}

				// Clamp to bit and fix contiguity
				EnsureInvariants(bitMD);
			}

			/// <summary>
			/// ANNULUS ONLY. Inject a parcel at the bit and push the entire annulus column uphole,
			/// ejecting equivalent volume at surface (pit gain).
			/// Returns the pit gain volume (≈ input volume_m3, clamped by geometry/numerics).
			/// </summary>
			public double InjectParcelAtBit_PushUphole(double rho_kgpm3, double volume_m3, double bitMD,
				IGeometryService geom)
			{
				if (Side != Side.Annulus)
					throw new InvalidOperationException("InjectParcelAtBit_PushUphole applies to ANNULUS only.");
				if (volume_m3 <= 1e-12) return 0.0;

				// Convert the incoming volume to an annulus length at the bit.
				double len = geom.LengthForAnnulusVolume_m(0.0, volume_m3);
				if (len <= 1e-12) return 0.0;

				var Ls = _L;

				// 1) Push the entire annulus column UP by 'len' (toward surface).
				//    MD increases downhole, so "uphole" means shifting MD coordinates downward.
				for (int i = 0; i < Ls.Count; i++)
				{
					Ls[i].TopMD = Math.Max(0.0, Ls[i].TopMD - len);
					Ls[i].BottomMD = Math.Max(0.0, Ls[i].BottomMD - len);
				}

				// 2) Append the injected parcel at the bottom [bitMD - len, bitMD].
				//    Merge with existing last slice if rho matches and it is contiguous.
				double newTop = Math.Max(0.0, bitMD - len);
				double newBot = bitMD;

				if (Ls.Count > 0)
				{
					var last = Ls[^1];
					bool contiguous = Math.Abs(last.BottomMD - newTop) < 1e-9;
					bool sameRho = Math.Abs(last.Rho - rho_kgpm3) < 1e-6;
					if (contiguous && sameRho)
					{
						last.BottomMD = newBot;
						Ls[^1] = last;
					}
					else
					{
						Ls.Add(new Layer { Rho = rho_kgpm3, TopMD = newTop, BottomMD = newBot });
					}
				}
				else
				{
					Ls.Add(new Layer { Rho = rho_kgpm3, TopMD = newTop, BottomMD = newBot });
				}

				// 3) Clamp & merge. Anything that moved above MD<0 is implicitly ejected at surface (pit gain).
				EnsureInvariants(bitMD);

				// Estimate pit gain by geometry for the shifted-out top length.
				// Incompressible assumption ⇒ pit gain ≈ injected volume.
				double lenClamped = Math.Min(len, bitMD);
				double pitGain_m3 = geom.VolumeInAnnulus_m3(0.0, lenClamped);
				// Numerical small differences: return the smaller of requested vs. geometric.
				return Math.Min(volume_m3, pitGain_m3);
			}

			private static (double PkPa, double covTvd) IntegrateAnnulusToTvd_kPa(
				NumericalTripModelService.Stack ann,
				double sabp_kPa,
				double bitMD,
				double targetTvd,
				Func<double, double> tvdOfMd)
			{
				// Cover from surface to min(bitTVD, targetTvd)
				double bitTvd = tvdOfMd(bitMD);
				double h = Math.Max(0.0, Math.Min(targetTvd, bitTvd));
				if (h <= EPS) return (sabp_kPa, 0.0);

				double P = sabp_kPa; // SABP applies at surface only
				double acc = 0.0;

				foreach (var L in ann.DebugLayers)
				{
					// intersect layer with [0 .. bitMD]
					double a = Math.Max(0.0, Math.Min(L.TopMD, bitMD));
					double b = Math.Max(0.0, Math.Min(L.BottomMD, bitMD));
					if (b <= a + 1e-12) continue;

					double tvdA = tvdOfMd(a);
					double tvdB = tvdOfMd(b);
					double segH = Math.Max(0.0, tvdB - tvdA);
					if (segH <= 1e-12) continue;

					double use = Math.Min(h - acc, segH);
					if (use <= 1e-12) break;

					P += L.Rho * G * use / 1000.0;
					acc += use;
					if (h - acc <= 1e-12) break;
				}

				return (P, acc);
			}

			private static (double PkPa, double covTvd) IntegratePocketFromBitToTvd_kPa(
				List<NumericalTripModelService.Layer> pocket,
				double bitMD,
				double targetTvd,
				Func<double, double> tvdOfMd)
			{
				double bitTvd = tvdOfMd(bitMD);
				if (targetTvd <= bitTvd + 1e-12) return (0.0, 0.0);

				double h = targetTvd - bitTvd; // only below-bit column
				double P = 0.0;
				double acc = 0.0;

				// Only layers with BottomMD > bitMD; integrate in MD order
				foreach (var L in pocket)
				{
					if (L.BottomMD <= bitMD + 1e-12) continue;

					double a = Math.Max(L.TopMD, bitMD);
					double b = L.BottomMD;
					if (b <= a + 1e-12) continue;

					double tvdA = tvdOfMd(a);
					double tvdB = tvdOfMd(b);
					double segH = Math.Max(0.0, tvdB - tvdA);
					if (segH <= 1e-12) continue;

					double use = Math.Min(h - acc, segH);
					P += L.Rho * G * use / 1000.0;
					acc += use;
					if (h - acc <= 1e-12) break;
				}

				return (P, acc);
			}

			public static double ESD_kgpm3_WithCoverageCheck(
				NumericalTripModelService.Stack annulus,
				List<NumericalTripModelService.Layer> pocket,
				double sabp_kPa,
				double bitMD,
				double targetTvd,
				Func<double, double> tvdOfMd,
				string dbgPrefix = "")
			{
				// Piece A: surface → min(bit, target)
				var (Pann, H1) = Stack.IntegrateAnnulusToTvd_kPa(annulus, sabp_kPa, bitMD, targetTvd, tvdOfMd);

				// Piece B: bit → target (only if target is below bit)
				var (Ppok, H2) = Stack.IntegratePocketFromBitToTvd_kPa(pocket, bitMD, targetTvd, tvdOfMd);

				double cov = H1 + H2; // total TVD we actually covered
				double miss = Math.Max(0.0, targetTvd - cov);
				double Ptot = Pann + Ppok;

				// if (dbgPrefix == "BIT:")
				// {
				// 	System.Diagnostics.Debug.WriteLine(
				// 		$"{dbgPrefix} bitMD={bitMD:F1}  targetTVD={targetTvd:F1}  H1(ann)={H1:F1}  H2(pocket)={H2:F1}  miss={miss:F6}  " +
				// 		$"Pann={Pann:F0} kPa  Ppok={Ppok:F0} kPa  Ptot={Ptot:F0} kPa ECD={(Ptot / H1 / 0.00981):F1}");
				// }
				// Optional: loud debug so you can see coverage every step
				// System.Diagnostics.Debug.WriteLine(
				// 	$"{dbgPrefix} targetTVD={targetTvd:F1}  H1(ann)={H1:F1}  H2(pocket)={H2:F1}  miss={miss:F6}  " +
				// 	$"Pann={Pann:F0} kPa  Ppok={Ppok:F0} kPa  Ptot={Ptot:F0} kPa");

				// Assert coverage; if we’re short (due to pocket gap), you’ll see it immediately.
				if (miss > 1e-6)
				{
					System.Diagnostics.Debug.WriteLine(
						$"{dbgPrefix} WARNING: TVD coverage short by {miss:F6} m (check pocket continuity or MD→TVD mapping).");
				}

				// ESD = total pressure / (g * targetTVD)
				double H = Math.Max(targetTvd, 1e-12);
				return (Ptot * 1000.0) / (G * H);
			}
		}

		// -------- Pocket (below-bit) helpers --------
		public static class PocketOps
		{
			public static void AddBelowBit(List<Layer> pocket, double bitMD, double rho, double len)
			{
				if (len <= 1e-9) return;
				double top = bitMD;
				double bot = bitMD + len;

				if (pocket.Count > 0)
				{
					var last = pocket[^1];
					if (Math.Abs(last.Rho - rho) < 1e-6 && Math.Abs(last.BottomMD - top) < 1e-9)
					{
						last.BottomMD = bot;
						pocket[^1] = last;
						return;
					}
				}

				pocket.Add(new Layer { Rho = rho, TopMD = top, BottomMD = bot });
			}

			/// <summary>Hydrostatic from pocket between bit and target TVD, TVD computed per-layer via tvdOfMd.</summary>
			public static double PressureToTvd_kPa(List<Layer> pocket, double bitMD, double targetTvd,
				Func<double, double> tvdOfMd)
			{
				double bitTvd = tvdOfMd(bitMD);
				double remainingTvd = Math.Max(0.0, targetTvd - bitTvd);
				if (remainingTvd <= 1e-9) return 0.0;

				double PkPa = 0.0;
				foreach (var L in pocket)
				{
					if (L.BottomMD <= bitMD + 1e-9) continue; // entirely above bit

					double segTopMD = Math.Max(L.TopMD, bitMD);
					double segBotMD = L.BottomMD;
					if (segBotMD <= segTopMD + 1e-9) continue;

					double segTopTvd = tvdOfMd(segTopMD);
					double segBotTvd = tvdOfMd(segBotMD);
					double segTvd = Math.Max(0.0, segBotTvd - segTopTvd);
					if (segTvd <= 1e-12) continue;

					double useTvd = Math.Min(remainingTvd, segTvd);
					PkPa += L.Rho * G * useTvd / 1000.0;

					remainingTvd -= useTvd;
					if (remainingTvd <= 1e-9) break;
				}

				return PkPa;
			}
		}

		// -------- StackOps (mutations shared by string/annulus) --------
		public static class StackOps
		{
			public static (double len, double mass, double vol) TakeBottomMassByVolume(
				Stack stack, bool sideAnnulus, double volReq_m3, IGeometryService geom, double tolVol = 1e-6)
			{
				var Ls = stack.DebugLayers;
				if (Ls.Count == 0 || volReq_m3 <= tolVol) return (0, 0, 0);

				double remainingV = volReq_m3;
				double totLen = 0.0, totVol = 0.0, totMass = 0.0;

				while (remainingV > tolVol && Ls.Count > 0)
				{
					var last = Ls[^1];
					double a = last.TopMD;
					double b = last.BottomMD;
					double span = b - a;
					if (span <= 1e-12) { Ls.RemoveAt(Ls.Count - 1); continue; }

					// If this slice has zero capacity, skip it completely.
					double sliceVol = sideAnnulus ? geom.VolumeInAnnulus_m3(a, b) : geom.VolumeInString_m3(a, b);
					if (sliceVol <= 1e-12)
					{
						Ls.RemoveAt(Ls.Count - 1);
						continue;
					}

					// Binary search the length to get the volume we still need from [a,b].
					double lo = 0.0, hi = span;
					for (int it = 0; it < 40; it++)
					{
						double mid = 0.5 * (lo + hi);
						double segTop = b - mid;
						double segVol = sideAnnulus ? geom.VolumeInAnnulus_m3(segTop, b) : geom.VolumeInString_m3(segTop, b);
						if (segVol >= remainingV) hi = mid; else lo = mid;
					}

					double take = hi;
					double segTop2 = b - take;
					double segVol2 = sideAnnulus ? geom.VolumeInAnnulus_m3(segTop2, b) : geom.VolumeInString_m3(segTop2, b);
					double segMass2 = last.Rho * segVol2;

					totLen += take;
					totVol += segVol2;
					totMass += segMass2;

					last.BottomMD -= take;
					if (last.BottomMD - last.TopMD <= 1e-12) Ls.RemoveAt(Ls.Count - 1);

					remainingV = Math.Max(0.0, volReq_m3 - totVol);
				}

				return (totLen, totMass, totVol);
			}
			
			/// Take exactly `lenReq` from the bottom of a stack, returning (len, mass, vol).
			public static (double len, double mass, double vol) TakeBottomMassByLen(
				Stack stack, bool sideAnnulus, double lenReq, IGeometryService geom)
			{
				var Ls = stack.DebugLayers;
				if (Ls.Count == 0 || lenReq <= 1e-9) return (0, 0, 0);

				double remaining = lenReq;
				double totLen = 0.0, totVol = 0.0, totMass = 0.0;

				while (remaining > 1e-9 && Ls.Count > 0)
				{
					var last = Ls[^1];
					double a = last.TopMD;
					double b = last.BottomMD;
					double span = b - a;
					if (span <= 1e-12)
					{
						Ls.RemoveAt(Ls.Count - 1);
						continue;
					}

					double take = Math.Min(span, remaining);
					double segTop = b - take;
					double segBot = b;

					double segVol = sideAnnulus
						? geom.VolumeInAnnulus_m3(segTop, segBot)
						: geom.VolumeInString_m3(segTop, segBot);
					double segMass = last.Rho * segVol;

					totLen += take;
					totVol += segVol;
					totMass += segMass;

					last.BottomMD -= take;
					if (last.BottomMD - last.TopMD <= 1e-12) Ls.RemoveAt(Ls.Count - 1);

					remaining -= take;
					//Console.WriteLine($"{(sideAnnulus ? "ANN" : "STR")} take {take:F1}m  [{segTop:F1}-{segBot:F1}] " +
					//                $"V={segVol:F3} m3  rho={last.Rho:F1}  dM={segMass:F1}kg");
				}

				return (totLen, totMass, totVol);
			}

			public static void PaintInterval(Stack stack, double fromMD, double toMD, double rho)
			{
				if (toMD <= fromMD) return;
				SplitAt(stack, fromMD);
				SplitAt(stack, toMD);
				var Ls = stack.DebugLayers;
				for (int i = 0; i < Ls.Count; i++)
				{
					var L = Ls[i];
					if (L.TopMD >= fromMD && L.BottomMD <= toMD)
						L.Rho = rho;
				}
			}

			public static void SplitAt(Stack stack, double md)
			{
				var Ls = stack.DebugLayers;
				for (int i = 0; i < Ls.Count; i++)
				{
					var L = Ls[i];
					if (md > L.TopMD + EPS && md < L.BottomMD - EPS)
					{
						var right = new Layer { Rho = L.Rho, TopMD = md, BottomMD = L.BottomMD };
						L.BottomMD = md;
						Ls.Insert(i + 1, right);
						return;
					}
				}
			}
		}

		// snapshot layers that are *below the bit* for this step
		public static List<LayerRow> SnapshotLayers(
			Stack ann, Stack str, IReadOnlyList<Layer> pocket,
			Func<double, double> tvdOfMd, IGeometryService geom, double bitMD)
		{
			var list = new List<LayerRow>(64);

			void addStack(string side, IEnumerable<Layer> Ls)
			{
				foreach (var L in Ls)
				{
					// only keep the part below current bit
					if (L.BottomMD <= bitMD + 1e-9) continue;
					double a = Math.Max(L.TopMD, bitMD);
					double b = L.BottomMD;
					if (b - a <= 1e-9) continue;

					double topTvd = tvdOfMd(a);
					double botTvd = tvdOfMd(b);
					double vol = side == "Annulus"
						? geom.VolumeInAnnulus_m3(a, b)
						: geom.VolumeInString_m3(a, b);

					list.Add(new LayerRow
					{
						Side = side,
						TopMD = a, BottomMD = b,
						TopTVD = topTvd, BottomTVD = botTvd,
						Rho_kgpm3 = L.Rho,
						Volume_m3 = vol
					});
				}
			}

			addStack("Annulus", ann.DebugLayers);
			addStack("String", str.DebugLayers);

			// pocket is already a list of MD slices
			foreach (var P in pocket)
			{
				if (P.BottomMD <= bitMD + 1e-9) continue;
				double a = Math.Max(P.TopMD, bitMD);
				double b = P.BottomMD;
				if (b - a <= 1e-9) continue;

				list.Add(new LayerRow
				{
					Side = "Pocket",
					TopMD = a, BottomMD = b,
					TopTVD = tvdOfMd(a), BottomTVD = tvdOfMd(b),
					Rho_kgpm3 = P.Rho,
					Volume_m3 = /* optional: geom.VolumeInAnnulus_m3(a,b) if treated annular */
						0.0 // leave 0 if you don't want to assume geometry for pocket
				});
			}

			// (Optional) sort: Pocket deepest last, then Annulus, then String, all by TopMD
			list.Sort((x, y) =>
			{
				int sideRank(string s) => s == "Pocket" ? 2 : s == "Annulus" ? 1 : 0;
				int r = sideRank(y.Side).CompareTo(sideRank(x.Side));
				return r != 0 ? r : x.TopMD.CompareTo(y.TopMD);
			});

			return list;
		}

		public static string f0(double x) => x.ToString("F0");
		public static string f1(double x) => x.ToString("F1");
		public static string f2(double x) => x.ToString("F2");
		public static string f3(double x) => x.ToString("F3");

		// -------- Core Run --------
		public List<TripStep> Run(TripInput input, IGeometryService _geom)
		{

			ProjectState projectState =
				Application.Current.MainPage.Handler.MauiContext.Services.GetService<ProjectState>();
			var _swab = new SwabEstimatorService();

			var tvdOfMd = input.TvdOfMd;

			double bitMD = input.StartBitMD_m;
			double step = Math.Max(0.1, input.Step_m);
			double sabp_kPa = input.InitialSABP_kPa;

			// Stacks
			var stringStack = new Stack(Side.String, _geom, tvdOfMd);
			var annulusStack = new Stack(Side.Annulus, _geom, tvdOfMd);

			// Seed: base mud everywhere
			stringStack.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);
			annulusStack.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);

			// Place slug in STRING 0..PlaceAtMD
			if (input.SlugPlaceAtMD_m > 0 && input.SlugDensity_kgpm3 > 0)
				StackOps.PaintInterval(stringStack, 0.0, Math.Min(bitMD, input.SlugPlaceAtMD_m),
					input.SlugDensity_kgpm3);

			// One-time equalization:
			// - If SkipSlugEqualizationInSimulation == false (default), behave as before.
			// - If true and MeasuredPitGainAtStart_m3 is provided, apply the measured value to the STRING only (annulus unchanged).
			if (!input.SkipSlugEqualizationInSimulation)
			{
				if (input.UseParcelEqualizationAtStart)
					EqualizeAcrossBit_Once_Parcels(stringStack, annulusStack, ref sabp_kPa, bitMD,
						input.SlugTotalVolume_m3, input.ParcelVolume_m3, input.EnableParcelDebug, _geom);
				else
					EqualizeAcrossBit_Once(stringStack, annulusStack, ref sabp_kPa, bitMD, input.SlugTotalVolume_m3,
						_geom);
			}
			else if (input.MeasuredPitGainAtStart_m3.HasValue && input.MeasuredPitGainAtStart_m3.Value > EPS)
			{
				ApplyMeasuredEqualizationPitGain_StringOnly(
					stringStack,
					bitMD,
					input.MeasuredPitGainAtStart_m3.Value,
					slugRho_kgpm3: input.SlugDensity_kgpm3,
					baseRho_kgpm3: input.BaseMudDensity_kgpm3,
					geom: _geom);
			}
			
			double backfillRemaining = input.FixedBackfillVolume_m3;
			var results = new List<TripStep>(capacity: (int)Math.Ceiling((bitMD - input.EndMD_m) / step) + 8);

			var pocketLayers = new List<Layer>();
			var endOfWellTD = tvdOfMd(input.StartBitMD_m);

			#region newLoop
			bool wasClosedPrev = stringStack.PressureAtBit_kPa(0.0, bitMD) <= annulusStack.PressureAtBit_kPa(sabp_kPa, bitMD);
			double tdTvd = tvdOfMd(input.StartBitMD_m);
			double targetP_TD_kPa = input.TargetESDAtBit_kgpm3 /* rename to TargetESDAtTD_kgpm3 later */
				* 9.81 * tdTvd / 1000.0;

			while (bitMD > input.EndMD_m + 1e-9)
			{
				double nextMD = Math.Max(input.EndMD_m, bitMD - step);
				double dL = bitMD - nextMD;
				double oldBitMD = bitMD;
				// 1) Decide float state BEFORE any carve (stacks unchanged here)
				double Pann_bit = annulusStack.PressureAtBit_kPa(sabp_kPa, oldBitMD);
				double Pstr_bit = stringStack.PressureAtBit_kPa(0.0, oldBitMD);
				bool floatClosed = (Pstr_bit <= Pann_bit);
				bool justCracked = (!floatClosed) && wasClosedPrev;
				double pulseSurfaceGain_m3_step = 0.0;

				if (input.UseSlugPulse && justCracked)
				{
					// Use 10% of crack as reseat (you already do that in input). Or add a dedicated field if preferred.
					double reseat_kPa = input.CrackFloatPressure_kPa * 0.1;

					double movedPulse_m3 = SlugPulse_Parcels(
						stringStack, annulusStack,
						ref sabp_kPa,
						oldBitMD,
						reseat_kPa,
						input.ParcelVolume_m3,
						_geom, tvdOfMd,
						targetP_TD_kPa,
						pocketLayers,
						input.EnableParcelDebug);

					pulseSurfaceGain_m3_step += movedPulse_m3;

					// Refresh pressures/state after pulse (may have reseated the float)
					Pann_bit = annulusStack.PressureAtBit_kPa(sabp_kPa, oldBitMD);
					Pstr_bit = stringStack.PressureAtBit_kPa(0.0, oldBitMD);
					floatClosed = (Pstr_bit <= Pann_bit);

					System.Diagnostics.Debug.WriteLine(
					    $"[pulse] moved={movedPulse_m3:F3} m³  sabp={sabp_kPa:F0} kPa  " +
					    $"Pstr@bit={stringStack.PressureAtBit_kPa(0.0, oldBitMD):F0}  " +
					    $"Pann@bit={annulusStack.PressureAtBit_kPa(sabp_kPa, oldBitMD):F0}  " +
					    $"ΔP={stringStack.PressureAtBit_kPa(0.0, oldBitMD) - annulusStack.PressureAtBit_kPa(sabp_kPa, oldBitMD):F0}  " +
					    $"floatClosed={floatClosed}");
				}
				
				// 2) Carve only what actually feeds the pocket for THIS step
				double mPocket = 0, vPocket = 0;
				double lenPocket = 0;
				double mA = 0, vA = 0, lenA = 0, mS = 0, vS = 0, lenS = 0;

				if (!floatClosed)
				{
					// OPEN: both sides drain
					(lenS, mS, vS) = StackOps.TakeBottomMassByLen(stringStack, false, dL, _geom);
					(lenA, mA, vA) = StackOps.TakeBottomMassByLen(annulusStack, true, dL, _geom);

					// NEW: steel displacement goes to annulus-side flow
					double vSteel = _geom.SteelArea_m2(oldBitMD) * dL; // use the span for this step
					double rhoA = vA > 1e-12 ? (mA / vA) : input.BaseMudDensity_kgpm3; // fallback if vA tiny
					mA += rhoA * vSteel;
					vA += vSteel;

					mPocket = mA + mS;
					vPocket = vA + vS;
					lenPocket = Math.Min(lenA, lenS); // ≈ dL
				}
				else
				{
					// CLOSED: only annulus flows to pocket; do NOT carve string
					(lenA, mA, vA) = StackOps.TakeBottomMassByLen(annulusStack, true, dL, _geom);

					double vSteel = _geom.VolumeOfStringOD_m3(oldBitMD - dL, oldBitMD);

					double rhoA = vA > 1e-12 ? (mA / vA) : input.BaseMudDensity_kgpm3;
					mA += rhoA * vSteel;
					vA += vSteel;

					mPocket = mA;
					vPocket = vA;
					lenPocket = lenA; // ≈ dL
				}

				double rhoMix = (vPocket > 1e-12) ? (mPocket / vPocket) : input.BaseMudDensity_kgpm3;
				// 3) Re-anchor first...
				bitMD = nextMD;

				if (floatClosed)
				{
					// String fluid moves with the pipe in absolute MD (toward surface by -dL).
					stringStack.TranslateAllLayersBy(-dL, bitMD);

					// Annulus does NOT ride with pipe; it stays in the well frame.
					// We already carved its bottom and accounted OD displacement into vA/mA.
					// Just clamp it to the new bit.
					annulusStack.EnsureInvariants(bitMD);
				}
				else
				{
					// When OPEN, you carved both sides bottom by dL and added pocket.
					// Re-anchoring both stacks to the new bit is acceptable in this case,
					// because flows have been exchanged at the bit for this step.
					annulusStack.AdjustBit(bitMD);
					stringStack.AdjustBit(bitMD);
					annulusStack.EnsureInvariants(bitMD);
				}
				
				var sLs = stringStack.DebugLayers;
				double rhoAtBit = sLs.Count > 0 ? sLs[^1].Rho : input.BaseMudDensity_kgpm3;
				System.Diagnostics.Debug.WriteLine($"[dbg] bitMD={bitMD:F1}  floatClosed={floatClosed}  rhoAtBit={rhoAtBit:F1}");

				// ...then append the pocket AT THE NEW BIT
				PocketOps.AddBelowBit(pocketLayers, bitMD, rhoMix, lenPocket);

				// 4) Surface backfill need for this step (geometry per your rules)
				double perMeter;
				if (floatClosed)
					perMeter = _geom.VolumeOfStringOD_m3(oldBitMD - dL, oldBitMD);
				else
					perMeter = _geom.SteelArea_m2(oldBitMD) * dL;

				double need = perMeter;
				double needBeforeFill_m3 = need;
				double usedKillThisStep_m3 = 0.0;
				double usedBaseThisStep_m3 = 0.0;

				if (pulseSurfaceGain_m3_step > 1e-12)
				{
					double credit = Math.Min(need, pulseSurfaceGain_m3_step);
					need -= credit; // the pulse already sent this to pits
				}

				if (need > 1e-12)
				{
					double useKill = Math.Min(need, backfillRemaining);
					if (!input.SwitchToBaseAfterFixed) useKill = need;
					if (useKill > 1e-12)
					{
						annulusStack.AddBackfillFromSurface(input.BackfillDensity_kgpm3, useKill, bitMD);
						backfillRemaining -= useKill;
						need -= useKill;
						usedKillThisStep_m3 = useKill; // <-- track for BuildKVs
					}

					if (need > 1e-12 && input.SwitchToBaseAfterFixed)
					{
						annulusStack.AddBackfillFromSurface(input.BaseMudDensity_kgpm3, need, bitMD);
						usedBaseThisStep_m3 = need; // <-- track for BuildKVs
						need = 0.0;
					}

					annulusStack.EnsureInvariants(bitMD);
				}

				// Recompute bit pressures after pocket & fill so diagnostics match final state of the step
				Pann_bit = annulusStack.PressureAtBit_kPa(sabp_kPa, bitMD);
				Pstr_bit = stringStack.PressureAtBit_kPa(0.0, bitMD);
				System.Diagnostics.Debug.WriteLine($"[sim] bitMD={bitMD:F1} Pstr@bit={Pstr_bit:F0} Pann@bit={Pann_bit:F0} SABP={sabp_kPa:F0}");

				// 5) Pressures and SABP using updated stacks and pocket
				// double P_ann_toBit_kPa = annulusStack.PressureAtBit_kPa(0.0, bitMD);
				// double P_pocket_toTD_kPa = PocketOps.PressureToTvd_kPa(pocketLayers, bitMD, tdTvd, tvdOfMd);

				// (re)add the TVD coverage diagnostics you used before:
				double bTVD = tvdOfMd(bitMD);
				double remainTvd = Math.Max(0, tdTvd - bTVD); // <-- for BuildKVs
				double pocketTvdCovered = 0.0; // <-- for BuildKVs

				foreach (var L in pocketLayers)
				{
					if (L.BottomMD <= bitMD + 1e-9) continue;
					double a = Math.Max(L.TopMD, bitMD);
					double b = L.BottomMD;
					double dv = Math.Max(0.0, tvdOfMd(b) - tvdOfMd(a));
					pocketTvdCovered += dv;
				}
				// 6) ESDs + record (bitMD is already nextMD)

				// NEW: build all three snapshots while stacks are in-scope for this step and use them to determine ECD.
				var pocketRows = SnapshotPocketBelowBit(pocketLayers, bitMD, tvdOfMd);
				var annulusRows = SnapshotStackAboveBit(annulusStack, bitMD, tvdOfMd, _geom);
				var stringRows = SnapshotStackAboveBit(stringStack, bitMD, tvdOfMd, _geom);
				// NEW: compute totals once
				var totalsPocket = Sum(pocketRows);
				var totalsAnnulus = Sum(annulusRows);
				var totalsString = Sum(stringRows);
				double sabp_kpa_raw = 0;
				double swab_kPa = 0;
				double sabpDyn_kPa = 0;

				if (input.HoldSABPOpen)
				{
					sabp_kPa = 0;
					sabp_kpa_raw = targetP_TD_kPa - totalsPocket.DeltaP_kPa - totalsAnnulus.DeltaP_kPa;
				}
				else
				{
					sabp_kPa = Math.Max(0, targetP_TD_kPa - totalsPocket.DeltaP_kPa - totalsAnnulus.DeltaP_kPa);
					// inside while-loop in NumericalTripModelService.Run, after ESDs and sabp_kPa computed

					var l = new List<JoshWellControl.Services.Layer>();
					foreach (var dl in annulusStack.DebugLayers)
					{
						l.Add(new JoshWellControl.Services.Layer
						{
							Rho_kgpm3 = dl.Rho,
							TopMD_m = dl.TopMD,
							BottomMD_m = dl.BottomMD
						});
					}

					if (l.Count > 0)
					{
						// Use Power-Law with the same 600/300 for all layers
						double theta600 = 84;
						double theta300 = 48;

						var est = _swab.EstimateFromLayers_PowerLaw(
							l,
							theta600, theta300,
							hoistSpeed_mpermin: 10, // your sim speed in m/s? convert
							eccentricityFactor: 1,
							step_m: 5,
							geom: _geom,
							traj: null, // or pass a sampler if you want TVD in the profile
							sabpSafety: 1.1
						);
						swab_kPa = Math.Max(0.0, est.RecommendedSABP_kPa);
					}

					// “Dynamic” choke you’d need to maintain same bottomhole pressure
					sabpDyn_kPa = Math.Max(0.0, sabp_kPa + swab_kPa);

				}

				double bitTvd = tvdOfMd(bitMD);
				double esdTD = (totalsPocket.DeltaP_kPa + totalsAnnulus.DeltaP_kPa + sabp_kPa) / 0.00981 / tdTvd;
				double esdBit = (totalsAnnulus.DeltaP_kPa + sabp_kPa) / bitTvd / 0.00981;
				double esdShoe = -1;

				esdBit = esdBit > 0 ? esdBit : 0;

				var state = new StepState(
					OldBitMD: oldBitMD,
					BitMD: bitMD,
					DL: dL,
					BitTvd: bitTvd,
					FloatClosed: floatClosed, // state at start of step
					CrackFloat_kPa: input.CrackFloatPressure_kPa,
					PstrBit_kPa: Pstr_bit, // now reflects post-fill state at end of step
					PannBit_kPa: Pann_bit, // now reflects post-fill state at end of step
					VS: vS, MS: mS, VA: vA, MA: mA,
					LenPocket: lenPocket,
					RhoMix: rhoMix,
					PocketTvdCovered: pocketTvdCovered,
					RemainTvd: remainTvd,
					P_ann_toBit_kPa: totalsAnnulus.DeltaP_kPa,
					P_pocket_toTD_kPa: totalsPocket.DeltaP_kPa,
					TargetP_TD_kPa: targetP_TD_kPa,
					SABP_kPa: sabp_kPa,
					NeedBeforeFill_m3: needBeforeFill_m3,
					UsedKill_m3: usedKillThisStep_m3,
					UsedBase_m3: usedBaseThisStep_m3,
					BackfillRemaining_m3: Math.Max(0.0, backfillRemaining),
					SABP_Dynamic_kPa: sabpDyn_kPa, // NEW
					SwabDropToBit_kPa: swab_kPa // NEW
				);

				var kvs = BuildKVs(state);
				var layers = SnapshotLayers(annulusStack, stringStack, pocketLayers, tvdOfMd, _geom, bitMD);

				var tripStep = new TripStep
				{
					BitMD_m = bitMD,
					BitTVD_m = bitTvd,
					SABP_kPa = sabp_kPa,
					SABP_kPa_Raw = sabp_kpa_raw,
					ShoeTVD_m = input.ShoeTvd_m,
					BottomTVD_m = endOfWellTD,
					ESDatBit_kgpm3 = esdBit,
					ESDatShoe_kgpm3 = esdShoe,
					BackfillRemaining_m3 = Math.Max(0.0, backfillRemaining),
					ESDatTD_kgpm3 = esdTD,
					ESDatBottom_kgpm3 = esdTD,
					BaseMud_kgpm3 = input.BaseMudDensity_kgpm3,
					// diagnostics / UI
					Details = kvs,
					LayersPocket = pocketRows,
					LayersAnnulus = annulusRows,
					LayersString = stringRows,
					TotalsPocket = totalsPocket,
					TotalsAnnulus = totalsAnnulus,
					TotalsString = totalsString,
					SwabDropToBit_kPa = swab_kPa,
					SABP_Dynamic_kPa = sabpDyn_kPa
				};
				results.Add(tripStep);
				wasClosedPrev = floatClosed;
			}

			#endregion

			#region helperForDebug

			List<DebugKV> BuildKVs(StepState s) => new()
			{
				new() { Key = "MD step", Value = $"{f0(s.OldBitMD)} → {f0(s.BitMD)} (dL={f1(s.DL)} m)" },
				new() { Key = "Bit TVD", Value = $"{f1(s.BitTvd)} m" },

				new() { Key = "Float closed", Value = $"{s.FloatClosed} (crack={f0(s.CrackFloat_kPa)} kPa)" },
				new() { Key = "Pstr@bit", Value = $"{f0(s.PstrBit_kPa)} kPa" },
				new() { Key = "Pann@bit", Value = $"{f0(s.PannBit_kPa)} kPa" },

				new() { Key = "Carve vS/mS", Value = $"{f3(s.VS)} m³ / {f1(s.MS)} kg" },
				new() { Key = "Carve vA/mA", Value = $"{f3(s.VA)} m³ / {f1(s.MA)} kg" },
				new()
				{
					Key = "Pocket len/v/m", Value = $"{f1(s.LenPocket)} m / {f3(s.VA + s.VS)} m³ / {f1(s.MA + s.MS)} kg"
				},
				new() { Key = "ρmix", Value = $"{f1(s.RhoMix)} kg/m³" },

				new() { Key = "Pocket TVD covered", Value = $"{f1(s.PocketTvdCovered)} m" },
				new() { Key = "Remain TVD→TD", Value = $"{f1(s.RemainTvd)} m" },

				new() { Key = "P_ann→bit", Value = $"{f0(s.P_ann_toBit_kPa)} kPa" },
				new() { Key = "P_pocket→TD", Value = $"{f0(s.P_pocket_toTD_kPa)} kPa" },
				new() { Key = "Target P@TD", Value = $"{f0(s.TargetP_TD_kPa)} kPa" },
				new() { Key = "SABP", Value = $"{f0(s.SABP_kPa)} kPa" },

				new() { Key = "Backfill need (this step)", Value = $"{f3(s.NeedBeforeFill_m3)} m³" },
				new() { Key = "Kill used / Base used", Value = $"{f3(s.UsedKill_m3)} / {f3(s.UsedBase_m3)} m³" },
				new() { Key = "Backfill remaining", Value = $"{f3(s.BackfillRemaining_m3)} m³" },
			};

			#endregion

			return results;
		}

		public List<TripStep> RunMudCap(TripInput input, IGeometryService _geom)
		{
			
			ProjectState projectState =
				Application.Current.MainPage.Handler.MauiContext.Services.GetService<ProjectState>();
			var _swab = new SwabEstimatorService();
			double sabp_kPa = 0.0; // here to not have to rewrite code that is already working for modelling the trip.
			var tvdOfMd = input.TvdOfMd;
			
			double bitMD = input.StartBitMD_m;
			double step = Math.Max(0.1, input.Step_m);
			
			var stringStack = new Stack(Side.String, _geom, tvdOfMd);
			var annulusStack = new Stack(Side.Annulus, _geom, tvdOfMd);

			// Seed: base mud everywhere
			stringStack.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);
			annulusStack.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);
			
			double backfillRemaining = input.FixedBackfillVolume_m3;
			
			var results = new List<TripStep>(capacity: (int)Math.Ceiling((bitMD - input.EndMD_m) / step) + 8);
			
			var pocketLayers = new List<Layer>();
			var endOfWellTD = tvdOfMd(input.StartBitMD_m);

			#region testSeeds

			//Dry Pipe Slug
			StackOps.PaintInterval(stringStack, 0.0, 355,
				2100);
			//Balance Slug
			StackOps.PaintInterval(stringStack, 1595, 1970,
				1800);
			//Annulus Slug
			StackOps.PaintInterval(annulusStack, 1268, 1643,
				1800);
			
			EqualizeAcrossBit_Once_Parcels(stringStack, annulusStack, ref sabp_kPa, bitMD,
				1.8, input.ParcelVolume_m3, input.EnableParcelDebug, _geom);

			#endregion
			
			
			bool wasClosedPrev = stringStack.PressureAtBit_kPa(0.0, bitMD) <= annulusStack.PressureAtBit_kPa(sabp_kPa, bitMD);
			double tdTvd = tvdOfMd(input.StartBitMD_m);
			double targetP_TD_kPa = input.TargetESDAtBit_kgpm3 /* rename to TargetESDAtTD_kgpm3 later */
				* 9.81 * tdTvd / 1000.0;
			

			#region tripLoop
			while (bitMD > input.EndMD_m + 1e-9)
			{
				double nextMD = Math.Max(input.EndMD_m, bitMD - step);
				double dL = bitMD - nextMD;
				double oldBitMD = bitMD;
				// 1) Decide float state BEFORE any carve (stacks unchanged here)
				double Pann_bit = annulusStack.PressureAtBit_kPa(sabp_kPa, oldBitMD);
				double Pstr_bit = stringStack.PressureAtBit_kPa(0.0, oldBitMD);
				bool floatClosed = (Pstr_bit <= Pann_bit);
				bool justCracked = (!floatClosed) && wasClosedPrev;
				double pulseSurfaceGain_m3_step = 0.0;

				if (input.UseSlugPulse && justCracked)
				{
					// Use 10% of crack as reseat (you already do that in input). Or add a dedicated field if preferred.
					double reseat_kPa = input.CrackFloatPressure_kPa * 0.1;

					double movedPulse_m3 = SlugPulse_Parcels(
						stringStack, annulusStack,
						ref sabp_kPa,
						oldBitMD,
						reseat_kPa,
						input.ParcelVolume_m3,
						_geom, tvdOfMd,
						targetP_TD_kPa,
						pocketLayers,
						input.EnableParcelDebug);


					pulseSurfaceGain_m3_step += movedPulse_m3;

					// Refresh pressures/state after pulse (may have reseated the float)
					Pann_bit = annulusStack.PressureAtBit_kPa(sabp_kPa, oldBitMD);
					Pstr_bit = stringStack.PressureAtBit_kPa(0.0, oldBitMD);
					floatClosed = (Pstr_bit <= Pann_bit);

					System.Diagnostics.Debug.WriteLine(
					    $"[pulse] moved={movedPulse_m3:F3} m³  sabp={sabp_kPa:F0} kPa  " +
					    $"Pstr@bit={stringStack.PressureAtBit_kPa(0.0, oldBitMD):F0}  " +
					    $"Pann@bit={annulusStack.PressureAtBit_kPa(sabp_kPa, oldBitMD):F0}  " +
					    $"ΔP={stringStack.PressureAtBit_kPa(0.0, oldBitMD) - annulusStack.PressureAtBit_kPa(sabp_kPa, oldBitMD):F0}  " +
					    $"floatClosed={floatClosed}");
				}
				
				// 2) Carve only what actually feeds the pocket for THIS step
				double mPocket = 0, vPocket = 0;
				double lenPocket = 0;
				double mA = 0, vA = 0, lenA = 0, mS = 0, vS = 0, lenS = 0;

				if (!floatClosed)
				{
					// OPEN: both sides drain
					(lenS, mS, vS) = StackOps.TakeBottomMassByLen(stringStack, false, dL, _geom);
					(lenA, mA, vA) = StackOps.TakeBottomMassByLen(annulusStack, true, dL, _geom);

					// NEW: steel displacement goes to annulus-side flow
					double vSteel = _geom.SteelArea_m2(oldBitMD) * dL; // use the span for this step
					double rhoA = vA > 1e-12 ? (mA / vA) : input.BaseMudDensity_kgpm3; // fallback if vA tiny
					mA += rhoA * vSteel;
					vA += vSteel;

					mPocket = mA + mS;
					vPocket = vA + vS;
					lenPocket = Math.Min(lenA, lenS); // ≈ dL
				}
				else
				{
					// CLOSED: only annulus flows to pocket; do NOT carve string
					(lenA, mA, vA) = StackOps.TakeBottomMassByLen(annulusStack, true, dL, _geom);

					double vSteel = _geom.VolumeOfStringOD_m3(oldBitMD - dL, oldBitMD);

					double rhoA = vA > 1e-12 ? (mA / vA) : input.BaseMudDensity_kgpm3;
					mA += rhoA * vSteel;
					vA += vSteel;

					mPocket = mA;
					vPocket = vA;
					lenPocket = lenA; // ≈ dL
				}

				double rhoMix = (vPocket > 1e-12) ? (mPocket / vPocket) : input.BaseMudDensity_kgpm3;
				// 3) Re-anchor first...
				bitMD = nextMD;

				if (floatClosed)
				{
					// String fluid moves with the pipe in absolute MD (toward surface by -dL).
					stringStack.TranslateAllLayersBy(-dL, bitMD);

					// Annulus does NOT ride with pipe; it stays in the well frame.
					// We already carved its bottom and accounted OD displacement into vA/mA.
					// Just clamp it to the new bit.
					annulusStack.EnsureInvariants(bitMD);
				}
				else
				{
					// When OPEN, you carved both sides bottom by dL and added pocket.
					// Re-anchoring both stacks to the new bit is acceptable in this case,
					// because flows have been exchanged at the bit for this step.
					annulusStack.AdjustBit(bitMD);
					stringStack.AdjustBit(bitMD);
					annulusStack.EnsureInvariants(bitMD);
					stringStack.EnsureInvariants(bitMD);
				}
				
				var sLs = stringStack.DebugLayers;
				double rhoAtBit = sLs.Count > 0 ? sLs[^1].Rho : input.BaseMudDensity_kgpm3;
				System.Diagnostics.Debug.WriteLine($"[dbg] bitMD={bitMD:F1}  floatClosed={floatClosed}  rhoAtBit={rhoAtBit:F1}");

				// ...then append the pocket AT THE NEW BIT
				PocketOps.AddBelowBit(pocketLayers, bitMD, rhoMix, lenPocket);

				// 4) Surface backfill need for this step (geometry per your rules)
				double perMeter;
				if (floatClosed)
					perMeter = _geom.VolumeOfStringOD_m3(oldBitMD - dL, oldBitMD);
				else
					perMeter = _geom.SteelArea_m2(oldBitMD) * dL;

				double need = perMeter;
				double needBeforeFill_m3 = need;
				double usedKillThisStep_m3 = 0.0;
				double usedBaseThisStep_m3 = 0.0;

				if (pulseSurfaceGain_m3_step > 1e-12)
				{
					double credit = Math.Min(need, pulseSurfaceGain_m3_step);
					need -= credit; // the pulse already sent this to pits
				}

				if (need > 1e-12)
				{
					double useKill = Math.Min(need, backfillRemaining);
					if (!input.SwitchToBaseAfterFixed) useKill = need;
					if (useKill > 1e-12)
					{
						annulusStack.AddBackfillFromSurface(input.BackfillDensity_kgpm3, useKill, bitMD);
						backfillRemaining -= useKill;
						need -= useKill;
						usedKillThisStep_m3 = useKill; // <-- track for BuildKVs
					}

					if (need > 1e-12 && input.SwitchToBaseAfterFixed)
					{
						annulusStack.AddBackfillFromSurface(input.BaseMudDensity_kgpm3, need, bitMD);
						usedBaseThisStep_m3 = need; // <-- track for BuildKVs
						need = 0.0;
					}

					annulusStack.EnsureInvariants(bitMD);
				}

				// Recompute bit pressures after pocket & fill so diagnostics match final state of the step
				Pann_bit = annulusStack.PressureAtBit_kPa(sabp_kPa, bitMD);
				Pstr_bit = stringStack.PressureAtBit_kPa(0.0, bitMD);
				System.Diagnostics.Debug.WriteLine($"[sim] bitMD={bitMD:F1} Pstr@bit={Pstr_bit:F0} Pann@bit={Pann_bit:F0} SABP={sabp_kPa:F0}");

				// 5) Pressures and SABP using updated stacks and pocket
				// double P_ann_toBit_kPa = annulusStack.PressureAtBit_kPa(0.0, bitMD);
				// double P_pocket_toTD_kPa = PocketOps.PressureToTvd_kPa(pocketLayers, bitMD, tdTvd, tvdOfMd);

				// (re)add the TVD coverage diagnostics you used before:
				double bTVD = tvdOfMd(bitMD);
				double remainTvd = Math.Max(0, tdTvd - bTVD); // <-- for BuildKVs
				double pocketTvdCovered = 0.0; // <-- for BuildKVs

				foreach (var L in pocketLayers)
				{
					if (L.BottomMD <= bitMD + 1e-9) continue;
					double a = Math.Max(L.TopMD, bitMD);
					double b = L.BottomMD;
					double dv = Math.Max(0.0, tvdOfMd(b) - tvdOfMd(a));
					pocketTvdCovered += dv;
				}
				// 6) ESDs + record (bitMD is already nextMD)

				// NEW: build all three snapshots while stacks are in-scope for this step and use them to determine ECD.
				var pocketRows = SnapshotPocketBelowBit(pocketLayers, bitMD, tvdOfMd);
				var annulusRows = SnapshotStackAboveBit(annulusStack, bitMD, tvdOfMd, _geom);
				var stringRows = SnapshotStackAboveBit(stringStack, bitMD, tvdOfMd, _geom);
				// NEW: compute totals once
				var totalsPocket = Sum(pocketRows);
				var totalsAnnulus = Sum(annulusRows);
				var totalsString = Sum(stringRows);
				double sabp_kpa_raw = 0;
				double swab_kPa = 0;
				double sabpDyn_kPa = 0;

				if (input.HoldSABPOpen)
				{
					sabp_kpa_raw = targetP_TD_kPa - totalsPocket.DeltaP_kPa - totalsAnnulus.DeltaP_kPa;
				}
				else
				{
					var l = new List<JoshWellControl.Services.Layer>();
					foreach (var dl in annulusStack.DebugLayers)
					{
						l.Add(new JoshWellControl.Services.Layer
						{
							Rho_kgpm3 = dl.Rho,
							TopMD_m = dl.TopMD,
							BottomMD_m = dl.BottomMD
						});
					}

					if (l.Count > 0)
					{
						// Use Power-Law with the same 600/300 for all layers
						double theta600 = 45;
						double theta300 = 29;

						var est = _swab.EstimateFromLayers_PowerLaw(
							l,
							theta600, theta300,
							hoistSpeed_mpermin: 10, // your sim speed in m/s? convert
							eccentricityFactor: 1,
							step_m: 5,
							geom: _geom,
							traj: null, // or pass a sampler if you want TVD in the profile
							sabpSafety: 1.1
						);
						swab_kPa = Math.Max(0.0, est.RecommendedSABP_kPa);
					}
				}

				double bitTvd = tvdOfMd(bitMD);
				double esdTD = (totalsPocket.DeltaP_kPa + totalsAnnulus.DeltaP_kPa + sabp_kPa) / 0.00981 / tdTvd;
				double esdBit = (totalsAnnulus.DeltaP_kPa + sabp_kPa) / bitTvd / 0.00981;
				double esdShoe = -1;

				esdBit = esdBit > 0 ? esdBit : 0;

				var state = new StepState(
					OldBitMD: oldBitMD,
					BitMD: bitMD,
					DL: dL,
					BitTvd: bitTvd,
					FloatClosed: floatClosed, // state at start of step
					CrackFloat_kPa: input.CrackFloatPressure_kPa,
					PstrBit_kPa: Pstr_bit, // now reflects post-fill state at end of step
					PannBit_kPa: Pann_bit, // now reflects post-fill state at end of step
					VS: vS, MS: mS, VA: vA, MA: mA,
					LenPocket: lenPocket,
					RhoMix: rhoMix,
					PocketTvdCovered: pocketTvdCovered,
					RemainTvd: remainTvd,
					P_ann_toBit_kPa: totalsAnnulus.DeltaP_kPa,
					P_pocket_toTD_kPa: totalsPocket.DeltaP_kPa,
					TargetP_TD_kPa: targetP_TD_kPa,
					SABP_kPa: sabp_kPa,
					NeedBeforeFill_m3: needBeforeFill_m3,
					UsedKill_m3: usedKillThisStep_m3,
					UsedBase_m3: usedBaseThisStep_m3,
					BackfillRemaining_m3: Math.Max(0.0, backfillRemaining),
					SABP_Dynamic_kPa: sabpDyn_kPa, // NEW
					SwabDropToBit_kPa: swab_kPa // NEW
				);

				var kvs = BuildKVs(state);
				var layers = SnapshotLayers(annulusStack, stringStack, pocketLayers, tvdOfMd, _geom, bitMD);

				var tripStep = new TripStep
				{
					BitMD_m = bitMD,
					BitTVD_m = bitTvd,
					SABP_kPa = sabp_kPa,
					SABP_kPa_Raw = sabp_kpa_raw,
					ShoeTVD_m = input.ShoeTvd_m,
					BottomTVD_m = endOfWellTD,
					ESDatBit_kgpm3 = esdBit,
					ESDatShoe_kgpm3 = esdShoe,
					BackfillRemaining_m3 = Math.Max(0.0, backfillRemaining),
					ESDatTD_kgpm3 = esdTD,
					ESDatBottom_kgpm3 = esdTD,
					BaseMud_kgpm3 = input.BaseMudDensity_kgpm3,
					// diagnostics / UI
					Details = kvs,
					LayersPocket = pocketRows,
					LayersAnnulus = annulusRows,
					LayersString = stringRows,
					TotalsPocket = totalsPocket,
					TotalsAnnulus = totalsAnnulus,
					TotalsString = totalsString,
					SwabDropToBit_kPa = swab_kPa,
					SABP_Dynamic_kPa = sabpDyn_kPa
				};
				results.Add(tripStep);
				wasClosedPrev = floatClosed;
			}

			#endregion
			#region helperForDebug

			List<DebugKV> BuildKVs(StepState s) => new()
			{
				new() { Key = "MD step", Value = $"{f0(s.OldBitMD)} → {f0(s.BitMD)} (dL={f1(s.DL)} m)" },
				new() { Key = "Bit TVD", Value = $"{f1(s.BitTvd)} m" },

				new() { Key = "Float closed", Value = $"{s.FloatClosed} (crack={f0(s.CrackFloat_kPa)} kPa)" },
				new() { Key = "Pstr@bit", Value = $"{f0(s.PstrBit_kPa)} kPa" },
				new() { Key = "Pann@bit", Value = $"{f0(s.PannBit_kPa)} kPa" },

				new() { Key = "Carve vS/mS", Value = $"{f3(s.VS)} m³ / {f1(s.MS)} kg" },
				new() { Key = "Carve vA/mA", Value = $"{f3(s.VA)} m³ / {f1(s.MA)} kg" },
				new()
				{
					Key = "Pocket len/v/m", Value = $"{f1(s.LenPocket)} m / {f3(s.VA + s.VS)} m³ / {f1(s.MA + s.MS)} kg"
				},
				new() { Key = "ρmix", Value = $"{f1(s.RhoMix)} kg/m³" },

				new() { Key = "Pocket TVD covered", Value = $"{f1(s.PocketTvdCovered)} m" },
				new() { Key = "Remain TVD→TD", Value = $"{f1(s.RemainTvd)} m" },

				new() { Key = "P_ann→bit", Value = $"{f0(s.P_ann_toBit_kPa)} kPa" },
				new() { Key = "P_pocket→TD", Value = $"{f0(s.P_pocket_toTD_kPa)} kPa" },
				new() { Key = "Target P@TD", Value = $"{f0(s.TargetP_TD_kPa)} kPa" },
				new() { Key = "SABP", Value = $"{f0(s.SABP_kPa)} kPa" },

				new() { Key = "Backfill need (this step)", Value = $"{f3(s.NeedBeforeFill_m3)} m³" },
				new() { Key = "Kill used / Base used", Value = $"{f3(s.UsedKill_m3)} / {f3(s.UsedBase_m3)} m³" },
				new() { Key = "Backfill remaining", Value = $"{f3(s.BackfillRemaining_m3)} m³" },
			};
			#endregion
			
			return results;
		}

		public readonly struct LayerTotals
		{
			public LayerTotals(int count, double tvd_m, double deltaP_kPa)
			{
				Count = count;
				TVD_m = tvd_m;
				DeltaP_kPa = deltaP_kPa;
			}

			public int Count { get; }
			public double TVD_m { get; } // sum of TVD spans (clamped to below-bit segments)
			public double DeltaP_kPa { get; } // sum of rho*g*ΔTVD/1000 per layer segment
		}

		// Pocket snapshot: pocketLayers is List<Layer> (your existing Layer type).
		public static List<LayerRow> SnapshotPocketBelowBit(
			List<Layer> pocketLayers,
			double bitMD,
			Func<double, double> tvdOfMd)
		{
			var rows = new List<LayerRow>(capacity: pocketLayers.Count);
			foreach (var L in pocketLayers)
			{
				if (L.BottomMD <= bitMD + 1e-9) continue; // ignore above-bit
				double a = Math.Max(L.TopMD, bitMD);
				double b = L.BottomMD;
				if (b - a <= 1e-9) continue;

				double tvdTop = tvdOfMd(a);
				double tvdBot = tvdOfMd(b);
				double dTvd = Math.Max(0.0, tvdBot - tvdTop);
				double dPkPa = L.Rho * G * dTvd / 1000.0;

				rows.Add(new LayerRow
				{
					Side = "Pocket",
					TopMD = a,
					BottomMD = b,
					TopTVD = tvdTop,
					BottomTVD = tvdBot,
					Rho_kgpm3 = L.Rho,
					DeltaHydroStaticPressure_kPa = dPkPa,
				});
			}

			return rows;
		}

		// Stack snapshot: works for either annulusStack or stringStack.
		public static List<LayerRow> SnapshotStackAboveBit(
			Stack stack,
			double bitMD,
			Func<double, double> tvdOfMd,
			IGeometryService geom)
		{
			var layers = stack.DebugLayers; // current state
			var rows = new List<LayerRow>(layers.Count);

			// If you can't access an enum, pass sideLabel in as a parameter
			string sideLabel = stack.Side == Side.Annulus ? "Annulus" : "String";

			// We want only the portion of each layer that overlaps [0, bitMD]
			const double eps = 1e-9;

			foreach (var L in layers)
			{
				double segTop = Math.Max(0.0, L.TopMD);
				double segBot = Math.Min(bitMD, L.BottomMD);

				if (segBot - segTop <= eps) continue; // no overlap above the bit

				double tvdTop = tvdOfMd(segTop);
				double tvdBot = tvdOfMd(segBot);
				double dTvd = Math.Max(0.0, tvdBot - tvdTop);

				// ΔP = ρ*g*ΔTVD / 1000 (kPa) ; make sure G matches the rest of your code
				double dPkPa = L.Rho * NumericalTripModelService.G * dTvd / 1000.0;

				// Segment volume for totals
				double vol = sideLabel == "Annulus"
					? geom.VolumeInAnnulus_m3(segTop, segBot)
					: geom.VolumeInString_m3(segTop, segBot);

				rows.Add(new LayerRow
				{
					Side = sideLabel,
					TopMD = segTop,
					BottomMD = segBot,
					TopTVD = tvdTop,
					BottomTVD = tvdBot,
					Rho_kgpm3 = L.Rho,
					DeltaHydroStaticPressure_kPa = dPkPa, // fix spelling if your model used Deta*
					Volume_m3 = vol
				});
			}

			return rows;
		}

		// Totals for a set of rows (used by your footer bindings)
		public static LayerTotals Sum(IEnumerable<LayerRow> rows)
		{
			double tvd = 0, dP = 0;
			int count = 0;
			foreach (var r in rows)
			{
				tvd += Math.Max(0.0, r.BottomTVD - r.TopTVD);
				dP += r.DeltaHydroStaticPressure_kPa;
				count++;
			}

			return new LayerTotals(count, tvd, dP);
		}

		// -------- One-time equalization to create pit gain and re-stripe the string --------
		public void EqualizeAcrossBit_Once(Stack str, Stack ann, ref double sabp_kPa, double bitMD, double slugVolume,
			IGeometryService geom)
		{
			double Pstr = str.PressureAtBit_kPa(0.0, bitMD);
			double Pann = ann.PressureAtBit_k_pa_safe(sabp_kPa: sabp_kPa, bitMD: bitMD); // helper below

			double pitGain = (Pann <= EPS) ? 0.0 : (Pstr / Pann - 1.0) * Math.Max(0.0, slugVolume);

			double slugDensity = str.DebugLayers.Count == 0 ? 0.0 : str.DebugLayers.Max(x => x.Rho);
			double baseDensity = str.DebugLayers.Count == 0 ? 0.0 : str.DebugLayers.Min(x => x.Rho);

			RestructureStringForPitGain_StringOnly(str, bitMD, pitGain, slugDensity, baseDensity, geom);
		}

		/// <summary>
		/// Restructure STRING using known pit-gain volume (AIR at top, shift slug, fill with BASE).
		/// Keeps total span [0..bitMD]. Annulus remains untouched.
		/// </summary>
		public void RestructureStringForPitGain_StringOnly(
			Stack stringStack, double bitMD, double pitGainVolume_m3, double slugRho_kgpm3, double baseRho_kgpm3,
			IGeometryService geom)
		{
			if (pitGainVolume_m3 <= EPS) return;

			var layers = stringStack.DebugLayers;
			if (layers.Count == 0) return;

			double airLenTop_m = geom.LengthForStringVolume_m(Math.Max(0.0, layers[0].TopMD), pitGainVolume_m3);
			if (airLenTop_m <= EPS) return;

			var (slugTop, slugBot, found) = FindSlugSpan(layers, slugRho_kgpm3);
			double slugLen = found ? Math.Max(0.0, slugBot - slugTop) : 0.0;

			double airTop = 0.0;
			double airBot = Math.Min(bitMD, airLenTop_m);

			double sTop2 = Math.Max(airBot, slugTop + airLenTop_m);
			double sBot2 = sTop2 + slugLen;

			if (sBot2 > bitMD - EPS && slugLen > EPS)
			{
				sBot2 = bitMD;
				sTop2 = Math.Max(airBot, sBot2 - slugLen);
			}

			layers.Clear();
			if (airBot - airTop > EPS) layers.Add(new Layer { Rho = RhoAir_kgpm3, TopMD = airTop, BottomMD = airBot });
			if (sTop2 - airBot > EPS) layers.Add(new Layer { Rho = baseRho_kgpm3, TopMD = airBot, BottomMD = sTop2 });
			if (slugLen > EPS) layers.Add(new Layer { Rho = slugRho_kgpm3, TopMD = sTop2, BottomMD = sTop2 + slugLen });
			double afterTop = (slugLen > EPS) ? (sTop2 + slugLen) : airBot;
			if (bitMD - afterTop > EPS)
				layers.Add(new Layer { Rho = baseRho_kgpm3, TopMD = afterTop, BottomMD = bitMD });
		}

		public static (double top, double bottom, bool found) FindSlugSpan(List<Layer> layers, double slugRho,
			double tol = 1e-3)
		{
			double? t = null, b = null;
			foreach (var L in layers)
			{
				bool isSlug = Math.Abs(L.Rho - slugRho) < tol;
				if (isSlug)
				{
					if (t == null) t = L.TopMD;
					b = L.BottomMD;
				}
				else if (t != null) break;
			}

			return (t ?? 0.0, b ?? 0.0, t.HasValue && b.HasValue && b.Value > (t.Value + EPS));
		}

		// --- Parcel debug support ---
		public static void ParcelLog(bool enabled, string msg)
		{
			if (!enabled) return;
			System.Diagnostics.Debug.WriteLine(msg);
		}

		/// <summary>
		/// One-time equalization using parcel moves (STRING only): pops fixed-volume parcels from the bottom of STRING,
		/// treats them as pit-gain (surface), and inserts air at top. ANNULUS unchanged. Stops when Pstr ≤ Pann or
		/// we have moved up to 'slugVolume' or no STRING volume remains near the bit.
		/// </summary>
		public static void EqualizeAcrossBit_Once_Parcels(
			Stack str, Stack ann, ref double sabp_kPa, double bitMD,
			double slugVolume_m3, double parcelVol_m3, bool dbgEnable, IGeometryService geom)
		{
			parcelVol_m3 = Math.Max(1e-6, parcelVol_m3);
			double moved_m3 = 0.0;

			for (int iter = 0; iter < 2000; iter++)
			{
				// current pressures
				double Pstr = str.PressureAtBit_kPa(0.0, bitMD);
				double Pann = ann.PressureAtBit_k_pa_safe(sabp_kPa: sabp_kPa, bitMD: bitMD);

				if (Pstr <= Pann + 1e-9) break;
				if (moved_m3 >= slugVolume_m3 - 1e-9) break;

				// Take a parcel from the STRING bottom
				// var (parcelLen, mParcel, vParcel) = StackOps.TakeBottomMassByLen(str, false,
				// 	geom.LengthForStringVolume_m(0.0, parcelVol_m3), geom);
				var (parcelLen, mParcel, vParcel) = StackOps.TakeBottomMassByVolume(
					str, sideAnnulus: false, volReq_m3: parcelVol_m3, geom);
				
				if (vParcel <= 1e-12) break;
				double rhoParcel = mParcel / vParcel;

				// Push this parcel into the ANNULUS at the bit and move column uphole (surface pit gain).
				double pitGain_m3 = ann.InjectParcelAtBit_PushUphole(rhoParcel, vParcel, bitMD, geom);

				// (Optional) Air into STRING at surface equivalent to parcel length to keep total span.
				str.AddAirFromSurface(vParcel, bitMD, geom);

				ParcelLog(dbgEnable,
					$"[parcel-setup] POP String [{(bitMD - geom.LengthForStringVolume_m(0.0, vParcel)):F1}-{bitMD:F1}]MD  " +
					$"V={vParcel:F3} m3  ρ={rhoParcel:F1}  → Ann(push up) pitGain={pitGain_m3:F3} m3");

				moved_m3 += vParcel;
			}
		}
		// Move fixed-volume parcels from STRING bottom → ANNULUS bottom while float is open,
		// recomputing SABP to hold target@TD after each move, and stopping at reseat.
		// Returns total pit-gain (≈ total moved m³).
		public static double SlugPulse_Parcels(
		    Stack stringStack,
		    Stack annulusStack,
		    ref double sabp_kPa,
		    double bitMD,
		    double reseat_kPa,
		    double parcelVol_m3,
		    IGeometryService geom,
		    Func<double,double> tvdOfMd,
		    double targetP_TD_kPa,
		    List<Layer> pocketLayers,
		    bool enableDebug)
		{
		    parcelVol_m3 = Math.Max(1e-6, parcelVol_m3);
		    double moved_m3 = 0.0;

		    for (int iter = 0; iter < 4000; iter++)
		    {
		        // Check current ΔP at the bit
		        double Pann_now = annulusStack.PressureAtBit_kPa(sabp_kPa, bitMD);
		        double Pstr_now = stringStack.PressureAtBit_kPa(0.0, bitMD);
		        double dPnow = Pstr_now - Pann_now;
		        if (dPnow <= reseat_kPa + 1e-9) break;

				// One parcel: remove a fixed volume from STRING bottom (capacity-safe)
		        var (lenS, mS, vS) = StackOps.TakeBottomMassByVolume(stringStack, sideAnnulus: false, volReq_m3: parcelVol_m3, geom);
		        if (vS <= 1e-12 || lenS <= 1e-12) break;
		        if (vS <= 1e-12 || lenS <= 1e-9) break;

		        double rhoParcel = mS / vS;

		        // Preserve string span: add AIR at surface for removed volume
		        stringStack.AddAirFromSurface(vS, bitMD, geom);

		        // Inject parcel at annulus bit (pushes column uphole ⇒ pit gain)
		        double pitGain_m3 = annulusStack.InjectParcelAtBit_PushUphole(rhoParcel, vS, bitMD, geom);
		        moved_m3 += pitGain_m3;

		        annulusStack.EnsureInvariants(bitMD);
		        stringStack.EnsureInvariants(bitMD);

		        if (enableDebug)
		        {
		            System.Diagnostics.Debug.WriteLine(
		                $"[parcel-pulse] String→Ann MD=[{(bitMD-lenS):F1}-{bitMD:F1}] V={vS:F3} m³ ρ={rhoParcel:F1} pit+={pitGain_m3:F3} m³");
		        }

		        // Recompute SABP to maintain target@TD with updated columns
		        var totalsPocketLoop  = Sum(SnapshotPocketBelowBit(pocketLayers, bitMD, tvdOfMd));
		        var totalsAnnulusLoop = Sum(SnapshotStackAboveBit(annulusStack, bitMD, tvdOfMd, geom));
		        double sabp_raw_loop  = Math.Max(0.0, targetP_TD_kPa - totalsPocketLoop.DeltaP_kPa - totalsAnnulusLoop.DeltaP_kPa);
		        sabp_kPa = Math.Max(0.0, sabp_raw_loop);
		    }

		    return moved_m3;
		}
	}
}
using System;
using System.Collections.Generic;
using System.Linq;
namespace JoshWellControl.Services
{
	public interface INumericalTripModelService
	{
		(bool ok, string message) ValidateInputs(Models.Models.TripInputs input);
		IReadOnlyList<Models.Models.TripStep> Run(Models.Models.TripInputs input);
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

        public (bool ok, string message) ValidateInputs(Models.Models.TripInputs input)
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

        public IReadOnlyList<Models.Models.TripStep> Run(Models.Models.TripInputs input)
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
            if (input.Slug.TotalVolume_m3 > 0)
            {
                // Convert slug volume to length at bottom (use local string area at near-bit)
                double slugLen = stringStack.LengthForVolumeAtBottom(bitMD, input.Slug.TotalVolume_m3);
                stringStack.ReplaceBottomWithSlug(input.Slug.Density_kgpm3, slugLen);
            }

            double backfillRemaining = input.Backfill.FixedVolume_m3;
            double sabp_kPa = input.Settings.InitialSABP_kPa;

            // Pre-compute shoe TVD (use top of first annulus section as “shoe” if cased)
            double shoeMD = input.Annulus.Min(a => a.FromMD_m);
            double shoeTVD = tvdOfMd(shoeMD);

            var results = new List<Models.Models.TripStep>(capacity: (int)Math.Ceiling((bitMD - input.Settings.EndMD_m) / step) + 2);

            // Main loop: pull up by "step" until EndMD
            while (bitMD > input.Settings.EndMD_m + 1e-9)
            {
                double nextMD = Math.Max(input.Settings.EndMD_m, bitMD - step);
                double dL = bitMD - nextMD; // pulled length this step (m)

                // 1) Move bit up: annulus interval at bottom falls below bit (we don't model below-bit pocket explicitly)
                //    Shrink string in-hole by dL (remove top), extend top above rotary is ignored in this model.
                stringStack.ShrinkInHoleFromTop(dL, bitMD);
                annulusStack.AdjustBit(depthNewBitMD: nextMD); // re-anchor annulus to new bit depth

                // 2) Backfill annulus from surface so system stays full
                //    Volume to add ≈ AnnulusArea(bit midpoint) * dL (piecewise handled in helper)
                double needBackfill = annulusStack.RequiredBackfillVolumeForPull(bitMD, nextMD);
                if (needBackfill > 0)
                {
                    if (backfillRemaining > 0)
                    {
                        double v = Math.Min(backfillRemaining, needBackfill);
                        annulusStack.AddBackfillFromSurface(input.Backfill.BackfillDensity_kgpm3, v);
                        needBackfill -= v;
                        backfillRemaining -= v;
                    }
                    if (needBackfill > 1e-12 && input.Backfill.SwitchToBaseAfterFixed)
                        annulusStack.AddBackfillFromSurface(input.Settings.BaseMudDensity_kgpm3, needBackfill);
                }

                // 3) U-tube equalization across the bit (string -> annulus only; NRV)
                EqualizeAcrossBit(stringStack, annulusStack, sabp_kPa, bitMD: nextMD);

                // 4) Record outputs at new bit depth
                double bitTVD = tvdOfMd(nextMD);
                double esdBit = annulusStack.ESDkgpm3AtTVD(bitTVD, sabp_kPa);
                double esdShoe = annulusStack.ESDkgpm3AtTVD(shoeTVD, sabp_kPa);

                var (slugTop, slugBot) = stringStack.CurrentSlugMDSpan(nextMD);

                results.Add(new Models.Models.TripStep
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

                bitMD = nextMD;
            }

            return results;
        }

        // ------------------- Core physics -------------------

        private static void EqualizeAcrossBit(LayerStack stringStack, LayerStack annulusStack, double sabp_kPa, double bitMD)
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
                annulusStack.RevertVirtual(vctx);

                if (ok) hi = mid; else lo = mid;

                if (Math.Abs(hi - lo) < 1e-6) break;
            }

            // Apply final drop = hi
            stringStack.CommitDropToAnnulus(hi, annulusStack, bitMD);
        }

        // ------------------- Internal types -------------------

        private enum FlowSide { String, Annulus }

        private sealed class Layer
        {
            public double Rho { get; set; }         // kg/m3
            public double TopMD { get; set; }       // MD top (m)
            public double BottomMD { get; set; }    // MD bottom (m)
        }

        private sealed class LayerStack
        {
            private readonly FlowSide _side;
            private readonly IGeometryService _geom;
            private readonly Func<double, double> _tvd;
            private readonly List<Layer> _layers = new(); // ordered top->bottom along the side

            public LayerStack(FlowSide side, IGeometryService geom, Func<double,double> tvdOfMd)
            {
                _side = side; _geom = geom; _tvd = tvdOfMd;
            }

            public void SeedUniform(double rho, double surfaceMD, double bitMD)
            {
                _layers.Clear();
                _layers.Add(new Layer { Rho = rho, TopMD = surfaceMD, BottomMD = bitMD });
            }

            public void ReplaceBottomWithSlug(double rhoSlug, double slugLen_m)
            {
                if (_layers.Count == 0) return;
                var last = _layers[^1];
                double len = Math.Min(slugLen_m, last.BottomMD - last.TopMD);
                if (len <= 0) return;

                // Split bottom piece
                double slugTop = last.BottomMD - len;
                var baseTop = last.TopMD;
                var baseBottom = slugTop;

                _layers.RemoveAt(_layers.Count - 1);
                if (baseBottom > baseTop)
                    _layers.Add(new Layer { Rho = last.Rho, TopMD = baseTop, BottomMD = baseBottom });
                _layers.Add(new Layer { Rho = rhoSlug, TopMD = slugTop, BottomMD = last.BottomMD });
            }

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
            }

            public bool TryVirtualDropToAnnulus(double dropVolume_m3, LayerStack annulus, double bitMD, out VirtualCtx ctx)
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

                // Trim bottom len from string; take its rho
                var bottom = _layers[^1];
                ctx.MutatedBottomCopy = new Layer { Rho = bottom.Rho, TopMD = bottom.TopMD, BottomMD = bottom.BottomMD };
                double newBottom = Math.Max(bottom.TopMD, bottom.BottomMD - len);
                double rho = bottom.Rho;
                ctx.DroppedRho = rho;

                bottom.BottomMD = newBottom;
                if (bottom.BottomMD - bottom.TopMD <= 1e-9) _layers.RemoveAt(_layers.Count - 1);

                // Add same length to annulus just below bit (approx: prepend at bottom)
                annulus.AcceptDropBelowBit(rho, len, bitMD);

                return true;
            }

            public void RevertVirtual(VirtualCtx ctx)
            {
                // Restore string
                _layers.RemoveRange(Math.Min(ctx.LayersCountBefore, _layers.Count), Math.Max(0, _layers.Count - ctx.LayersCountBefore));
                if (_layers.Count > 0 && ctx.MutatedBottomCopy != null)
                {
                    // Restore exact last layer
                    _layers[^1].Rho = ctx.MutatedBottomCopy.Rho;
                    _layers[^1].TopMD = ctx.MutatedBottomCopy.TopMD;
                    _layers[^1].BottomMD = ctx.MutatedBottomCopy.BottomMD;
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
using System;
using System.Collections.Generic;
using System.Linq;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
    public interface INumericalTripModelService
    {
        List<TripStep> Run(NumericalTripModelService.TripInput input);
    }

    public sealed class NumericalTripModelService : INumericalTripModelService
    {
        private const double G   = 9.80665; // m/s²
        private const double EPS = 1e-9;
        private const double RhoAir_kgpm3 = 1.2;

        private readonly IGeometryService _geom;
        public NumericalTripModelService(IGeometryService geom) => _geom = geom;

        // -------- Public input DTO --------
        public sealed class TripInput
        {
            // Geometry / mapping
            public required Func<double, double> TvdOfMd { get; init; } // TVD(md)
            public required double ShoeTvd_m { get; init; }
            public required double StartBitMD_m { get; init; }
            public required double EndMD_m { get; init; }
            public double Step_m { get; init; } = 10.0;

            // Fluids
            public required double BaseMudDensity_kgpm3 { get; init; }

            // Slug placed in STRING from surface to PlaceAtMD (does not move until bit reaches it)
            public double SlugDensity_kgpm3 { get; init; }
            public double SlugPlaceAtMD_m { get; init; }
            public double SlugTotalVolume_m3 { get; init; }

            // Annulus backfill
            public double BackfillDensity_kgpm3 { get; init; }
            public double FixedBackfillVolume_m3 { get; init; }
            public bool SwitchToBaseAfterFixed { get; init; } = true;

            // Choke target (pre-contact control)
            public required double TargetESDAtBit_kgpm3 { get; init; }

            // Initial SABP
            public double InitialSABP_kPa { get; init; } = 0.0;
            
            public Func<double /*fromMD*/, double /*toMD*/, double /*m3*/>? PipeDisplacement_m3 { get; init; }
        }

        // -------- Internal model --------
        public enum Side { String, Annulus }

        public sealed class Layer
        {
            public double Rho;      // kg/m³
            public double TopMD;    // m
            public double BottomMD; // m
        }

        /// <summary>
        /// MD-stacked layers, top→bottom. Uses TVD(md) for hydrostatic.
        /// </summary>
        public sealed class Stack
        {
            private readonly Side _side;
            private readonly IGeometryService _geom;
            private readonly Func<double, double> _tvd;
            private readonly List<Layer> _L = new(); // ordered top->bottom (increasing MD)

            public Stack(Side side, IGeometryService geom, Func<double,double> tvdOfMd)
            {
                _side = side; _geom = geom; _tvd = tvdOfMd;
            }

            public List<Layer> DebugLayers => _L; // for controlled internal helpers

            public void SeedUniform(double rho, double topMD, double bottomMD)
            {
                _L.Clear();
                _L.Add(new Layer { Rho = rho, TopMD = Math.Min(topMD, bottomMD), BottomMD = Math.Max(topMD, bottomMD) });
            }

            public void AdjustBit(double newBitMD)
            {
                if (_L.Count == 0) return;
                double total = _L.Sum(x => x.BottomMD - x.TopMD);
                double newTop = Math.Max(0.0, newBitMD - total);
                double cursor = newTop;
                foreach (var x in _L)
                {
                    double len = x.BottomMD - x.TopMD;
                    x.TopMD = cursor;
                    x.BottomMD = cursor + len;
                    cursor = x.BottomMD;
                }
            }

            public void ShrinkFromTop(double dL, double currentBitMD)
            {
                double rem = dL;
                for (int i = 0; i < _L.Count && rem > 0; i++)
                {
                    var x = _L[i];
                    double span = x.BottomMD - x.TopMD;
                    double take = Math.Min(span, rem);
                    x.TopMD += take;
                    rem -= take;
                }
                _L.RemoveAll(x => x.BottomMD - x.TopMD <= 1e-9);
                // re-anchor bottoms to the bit
                AdjustBit(currentBitMD);
            }

            /// <summary>Replace bottom-most length with new rho (inject at bit).</summary>
            public void ReplaceBottomWith(double rho, double len, double bitMD)
            {
                if (len <= 0 || _L.Count == 0) return;

                var last = _L[^1];
                double usable = Math.Min(len, last.BottomMD - last.TopMD);
                double splitTop = last.BottomMD - usable;

                // split last
                _L.RemoveAt(_L.Count - 1);
                if (splitTop > last.TopMD)
                    _L.Add(new Layer { Rho = last.Rho, TopMD = last.TopMD, BottomMD = splitTop });
                _L.Add(new Layer { Rho = rho, TopMD = splitTop, BottomMD = last.BottomMD });

                // if len exceeded bottom span, extend with new layer
                double extra = len - usable;
                if (extra > 1e-9)
                    _L.Add(new Layer { Rho = rho, TopMD = Math.Max(0, bitMD - extra), BottomMD = bitMD });

                MergeNeighbors();
            }

            /// <summary>Backfill at surface by volume (converted to top length).</summary>
            public void AddBackfillFromSurface(double rho, double volume_m3)
            {
                if (volume_m3 <= 0) return;
                var topMd = _L.Count > 0 ? _L[0].TopMD : 0.0;
                double len = _geom.LengthForAnnulusVolume_m(topMd, volume_m3);

                if (_L.Count > 0 && Math.Abs(_L[0].Rho - rho) < 1e-9)
                    _L[0].TopMD = Math.Max(0.0, _L[0].TopMD - len);
                else
                    _L.Insert(0, new Layer { Rho = rho, TopMD = Math.Max(0.0, topMd - len), BottomMD = topMd });
            }

            /// <summary>
            /// Volume required to keep the system full when pulling (use annulus capacity over pulled interval).
            /// </summary>
            public double RequiredBackfillForPull(double oldBitMD, double newBitMD)
                => _geom.VolumeInAnnulus_m3(newBitMD, oldBitMD);

            public double PressureAtBit_kPa(double sabp_kPa, double bitMD)
            {
                double P = (_side == Side.Annulus ? sabp_kPa : 0.0);

                foreach (var x in _L)
                {
                    double a = Math.Max(0.0, Math.Min(x.TopMD, bitMD));
                    double b = Math.Max(0.0, Math.Min(x.BottomMD, bitMD));
                    if (b <= a) continue;

                    double tvdA = _tvd(a);
                    double tvdB = _tvd(b);
                    double dH = Math.Max(0.0, tvdB - tvdA);
                    P += x.Rho * G * dH / 1000.0; // kPa
                }
                return P;
            }

            public double ESDkgpm3AtTvd(double targetTvd, double sabp_kPa, double bitMD)
            {
                if (_side != Side.Annulus) throw new InvalidOperationException("ESD only defined on annulus.");
                double bitTvd = _tvd(bitMD);
                double h = Math.Min(Math.Max(0.0, targetTvd), Math.Max(0.0, bitTvd));
                if (h <= 1e-9) return 0.0;

                double P = sabp_kPa;
                double acc = 0.0;

                foreach (var x in _L)
                {
                    double a = Math.Max(0.0, Math.Min(x.TopMD, bitMD));
                    double b = Math.Max(0.0, Math.Min(x.BottomMD, bitMD));
                    if (b <= a) continue;

                    double tvdA = _tvd(a);
                    double tvdB = _tvd(b);
                    double seg = Math.Min(h - acc, Math.Max(0.0, tvdB - tvdA));
                    if (seg <= 1e-12) break;

                    P   += x.Rho * G * seg / 1000.0;
                    acc += seg;
                    if (acc >= h - 1e-12) break;
                }

                return (P * 1000.0) / (G * h);
            }

            public (double top, double bottom)? BottomSpan()
                => _L.Count == 0 ? null : (_L[^1].TopMD, _L[^1].BottomMD);

            public void MergeNeighbors()
            {
                for (int i = _L.Count - 2; i >= 0; i--)
                {
                    var a = _L[i];
                    var b = _L[i + 1];
                    if (Math.Abs(a.Rho - b.Rho) < 1e-9 &&
                        Math.Abs(a.BottomMD - b.TopMD) < 1e-9)
                    {
                        a.BottomMD = b.BottomMD;
                        _L.RemoveAt(i + 1);
                    }
                }
            }
        }

        // --------- Lightweight layer editing helpers (work on the stack’s internal list safely) ---------
        private static class StackOps
        {
            public static void PaintInterval(Stack stack, double fromMD, double toMD, double rho)
            {
                if (toMD <= fromMD) return;
                var layers = stack.DebugLayers;
                SplitAt(stack, fromMD);
                SplitAt(stack, toMD);
                for (int i = 0; i < layers.Count; i++)
                {
                    var L = layers[i];
                    if (L.TopMD >= fromMD && L.BottomMD <= toMD)
                        L.Rho = rho;
                }
            }

            private static void SplitAt(Stack stack, double md)
            {
                var Ls = stack.DebugLayers;
                for (int i = 0; i < Ls.Count; i++)
                {
                    var L = Ls[i];
                    if (md > L.TopMD + 1e-9 && md < L.BottomMD - 1e-9)
                    {
                        var right = new Layer { Rho = L.Rho, TopMD = md, BottomMD = L.BottomMD };
                        L.BottomMD = md;
                        Ls.Insert(i + 1, right);
                        return;
                    }
                }
            }
        }

        // --------- Core Run ---------
        public List<TripStep> Run(TripInput input)
        {
            var tvdOfMd = input.TvdOfMd;

            double bitMD    = input.StartBitMD_m;
            double step     = Math.Max(0.1, input.Step_m);
            double sabp_kPa = input.InitialSABP_kPa;

            // Stacks
            var stringStack  = new Stack(Side.String,  _geom, tvdOfMd);
            var annulusStack = new Stack(Side.Annulus, _geom, tvdOfMd);

            // Seed: base mud everywhere
            stringStack.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);
            annulusStack.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);

            // Place slug in STRING 0..PlaceAtMD (does not move until the bit reaches it)
            if (input.SlugPlaceAtMD_m > 0 && input.SlugDensity_kgpm3 > 0)
                StackOps.PaintInterval(stringStack, 0.0, Math.Min(bitMD, input.SlugPlaceAtMD_m), input.SlugDensity_kgpm3);

            // One-time equalization to create pit gain and re-stripe the string (air/slug/base) without touching annulus
            EqualizeAcrossBit_Once(stringStack, annulusStack, ref sabp_kPa, bitMD, input.SlugTotalVolume_m3);

            bool slugInjectedAtBit = false;
            double initialBitMD = bitMD;
            double backfillRemaining = Math.Max(0, input.FixedBackfillVolume_m3);

            var results = new List<TripStep>(capacity: (int)Math.Ceiling((bitMD - input.EndMD_m) / step) + 8);

            while (bitMD > input.EndMD_m + 1e-9)
            {
                double nextMD = Math.Max(input.EndMD_m, bitMD - step);
                double dL = bitMD - nextMD; // pulled this step

                // 1) Pull pipe: shrink string from top; re-anchor annulus to new bit depth
                stringStack.ShrinkFromTop(dL, bitMD);
                annulusStack.AdjustBit(nextMD);

                // 2) Backfill annulus by pipe OD displacement (using annulus volume over pulled interval)
                //double need = annulusStack.RequiredBackfillForPull(bitMD, nextMD);
                double need = input.PipeDisplacement_m3?.Invoke(nextMD, bitMD) 
                              ?? annulusStack.RequiredBackfillForPull(bitMD, nextMD); // fallback to current behavior
                if (need > 0)
                {
                    if (backfillRemaining > 0)
                    {
                        double v = Math.Min(need, backfillRemaining);
                        annulusStack.AddBackfillFromSurface(input.BackfillDensity_kgpm3, v);
                        need -= v;
                        backfillRemaining -= v;
                    }
                    if (need > 1e-12 && input.SwitchToBaseAfterFixed)
                        annulusStack.AddBackfillFromSurface(input.BaseMudDensity_kgpm3, need);
                }

                // 3) When the bit reaches the placed slug, inject the remaining slug at the bottom (once)
                if (!slugInjectedAtBit && input.SlugTotalVolume_m3 > 0 && input.SlugPlaceAtMD_m > 0)
                {
                    if (nextMD <= input.SlugPlaceAtMD_m + 1e-6)
                    {
                        // Remaining slug length still inside the hole (it “stayed put” while pulling)
                        double pulledFromTop = Math.Max(0.0, initialBitMD - nextMD);
                        double slugLenLeft = Math.Max(0.0, input.SlugPlaceAtMD_m - pulledFromTop);
                        if (slugLenLeft > 0)
                            stringStack.ReplaceBottomWith(input.SlugDensity_kgpm3, slugLenLeft, nextMD);
                        slugInjectedAtBit = true;
                    }
                }

                // 4) Choke control
                if (!slugInjectedAtBit)
                {
                    // BEFORE slug contact: hold target ESD at bit
                    double bitTVD = tvdOfMd(nextMD);
                    double P_ann_noSABP = annulusStack.PressureAtBit_kPa(0.0, nextMD);
                    double targetP_kPa  = input.TargetESDAtBit_kgpm3 * G * bitTVD / 1000.0;
                    sabp_kPa = Math.Max(0.0, targetP_kPa - P_ann_noSABP);
                }
                else
                {
                    // AFTER slug contact: relax SABP toward equalization (MVP)
                    double P_ann = annulusStack.PressureAtBit_kPa(sabp_kPa, nextMD);
                    double P_str = stringStack.PressureAtBit_kPa(0.0, nextMD);
                    double delta = (P_ann - P_str);
                    if (delta > 1e-3)
                        sabp_kPa = Math.Max(0.0, sabp_kPa - 0.25 * delta); // simple relaxation
                }

                // 5) Record
                double bitTvd  = tvdOfMd(nextMD);
                double esdBit  = annulusStack.ESDkgpm3AtTvd(bitTvd,          sabp_kPa, nextMD);
                double esdShoe = annulusStack.ESDkgpm3AtTvd(input.ShoeTvd_m, sabp_kPa, nextMD);

                double slugTop = double.NaN, slugBot = double.NaN;
                if (slugInjectedAtBit)
                {
                    var span = stringStack.BottomSpan();
                    if (span.HasValue) { slugTop = span.Value.top; slugBot = span.Value.bottom; }
                }
                else if (input.SlugPlaceAtMD_m > 0)
                {
                    // Report the planned in-hole span (0..PlaceAtMD shortened by pulling), clamped at bit
                    double pulledFromTop = Math.Max(0.0, initialBitMD - nextMD);
                    slugTop = 0.0;
                    slugBot = Math.Max(0.0, Math.Min(input.SlugPlaceAtMD_m, nextMD) - pulledFromTop);
                }

                results.Add(new TripStep
                {
                    BitMD_m = nextMD,
                    BitTVD_m = bitTvd,
                    SABP_kPa = sabp_kPa,
                    ESDatBit_kgpm3 = esdBit,
                    ESDatShoe_kgpm3 = esdShoe,
                    SlugTopMD_m = slugTop,
                    SlugBottomMD_m = slugBot,
                    BackfillRemaining_m3 = Math.Max(0.0, backfillRemaining)
                });

                bitMD = nextMD;
            }

            return results;
        }

        // -------- One-time equalization to create pit gain and re-stripe the string (air/slug/base) --------
        private void EqualizeAcrossBit_Once(Stack str, Stack ann, ref double sabp_kPa, double bitMD, double slugVolume)
        {
            // Pressures at bit
            double Pstr = str.PressureAtBit_kPa(0.0, bitMD);        // string surface = 0 kPa
            double Pann = ann.PressureAtBit_kPa(sabp_kPa, bitMD);   // annulus has SABP at surface

            // Pit gain from pressure ratio *entered slug volume* (your chosen heuristic)
            double pitGain = (Pann <= EPS) ? 0.0 : (Pstr / Pann - 1.0) * Math.Max(0.0, slugVolume);

            // Get densities present in the string now (max ≈ slug, min ≈ base)
            double slugDensity = str.DebugLayers.Count == 0 ? 0.0 : str.DebugLayers.Max(x => x.Rho);
            double baseDensity = str.DebugLayers.Count == 0 ? 0.0 : str.DebugLayers.Min(x => x.Rho);

            RestructureStringForPitGain_StringOnly(str, bitMD, pitGain, slugDensity, baseDensity);
        }

        /// <summary>
        /// Restructure STRING using known pit-gain volume:
        /// - Insert AIR at top (volume→length via string capacity at top).
        /// - Shift the slug (same length/density) deeper by that length.
        /// - Fill the rest with BASE density.
        /// - Keep total MD span [0..bitMD]. Annulus remains untouched.
        /// </summary>
        internal void RestructureStringForPitGain_StringOnly(
            Stack stringStack,
            double bitMD,
            double pitGainVolume_m3,
            double slugRho_kgpm3,
            double baseRho_kgpm3)
        {
            if (pitGainVolume_m3 <= EPS) return;

            var layers = stringStack.DebugLayers;
            if (layers.Count == 0) return;

            // Convert pit gain volume to top length in string
            double topRefMD = Math.Max(0.0, layers[0].TopMD); // typically 0
            double airLenTop_m = _geom.LengthForStringVolume_m(topRefMD, pitGainVolume_m3);
            if (airLenTop_m <= EPS) return;

            // Find current slug span
            var (slugTop, slugBot, found) = FindSlugSpan(layers, slugRho_kgpm3);
            double slugLen = found ? Math.Max(0.0, slugBot - slugTop) : 0.0;

            // New placements
            double airTop = 0.0;
            double airBot = Math.Min(bitMD, airLenTop_m);

            double sTop2 = Math.Max(airBot, slugTop + airLenTop_m);
            double sBot2 = sTop2 + slugLen;

            // keep slug inside hole
            if (sBot2 > bitMD - EPS && slugLen > EPS)
            {
                sBot2 = bitMD;
                sTop2 = Math.Max(airBot, sBot2 - slugLen);
            }

            // Rebuild: AIR, BASE(before), SLUG, BASE(after)
            layers.Clear();

            if (airBot - airTop > EPS)
                layers.Add(new Layer { Rho = RhoAir_kgpm3, TopMD = airTop, BottomMD = airBot });

            if (sTop2 - airBot > EPS)
                layers.Add(new Layer { Rho = baseRho_kgpm3, TopMD = airBot, BottomMD = sTop2 });

            if (slugLen > EPS)
                layers.Add(new Layer { Rho = slugRho_kgpm3, TopMD = sTop2, BottomMD = sTop2 + slugLen });

            double afterTop = (slugLen > EPS) ? (sTop2 + slugLen) : airBot;
            if (bitMD - afterTop > EPS)
                layers.Add(new Layer { Rho = baseRho_kgpm3, TopMD = afterTop, BottomMD = bitMD });
        }

        private static (double top, double bottom, bool found) FindSlugSpan(
            List<Layer> layers, double slugRho, double tol = 1e-3)
        {
            double? t = null;
            double? b = null;

            foreach (var L in layers)
            {
                bool isSlug = Math.Abs(L.Rho - slugRho) < tol;
                if (isSlug)
                {
                    if (t == null) t = L.TopMD;
                    b = L.BottomMD;
                }
                else if (t != null)
                {
                    break;
                }
            }

            return (t ?? 0.0, b ?? 0.0, t.HasValue && b.HasValue && b.Value > (t.Value + EPS));
        }
    }
}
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
        private const double G = 9.80665; // m/s²

        private readonly IGeometryService _geom;

        public NumericalTripModelService(IGeometryService geom) => _geom = geom;

        // ---------- Public Input DTO (minimal & explicit) ----------
        public sealed class TripInput
        {
            // Geometry / mapping
            public required Func<double, double> TvdOfMd { get; init; }     // TVD(md)
            public required double ShoeTvd_m { get; init; }                 // casing shoe TVD
            public required double StartBitMD_m { get; init; }              // initial bit MD
            public required double EndMD_m { get; init; }                   // target pull-out MD
            public double Step_m { get; init; } = 10.0;                     // pull increment

            // Fluids
            public required double BaseMudDensity_kgpm3 { get; init; }

            // Slug (placed inside pipe from surface down to PlaceAtMD; remains there until contact)
            public double SlugDensity_kgpm3 { get; init; }                  // kill mud in pipe
            public double SlugPlaceAtMD_m { get; init; }                    // where you stopped pumping slug (e.g., heel MD)
            public double SlugTotalVolume_m3 { get; init; }                 // total pumped volume

            // Backfill policy (annulus)
            public double BackfillDensity_kgpm3 { get; init; }              // pp+overkill mud
            public double FixedBackfillVolume_m3 { get; init; }             // optional cap
            public bool SwitchToBaseAfterFixed { get; init; } = true;

            // Pressure window target (for choke control BEFORE slug contact)
            public required double TargetESDAtBit_kgpm3 { get; init; }      // pore + overkill

            // Initial SABP
            public double InitialSABP_kPa { get; init; } = 0.0;
        }

        // ---------- Internal Layer Model ----------
        private enum Side { String, Annulus }

        private sealed class Layer
        {
            public double Rho;      // kg/m³
            public double TopMD;    // m along hole
            public double BottomMD; // m along hole
        }

        private sealed class Stack
        {
            private readonly Side _side;
            private readonly IGeometryService _geom;
            private readonly Func<double, double> _tvd;
            private readonly List<Layer> _L = new(); // ordered top->bottom (increasing MD)

            public Stack(Side side, IGeometryService geom, Func<double,double> tvdOfMd)
            {
                _side = side; _geom = geom; _tvd = tvdOfMd;
            }

            public void SeedUniform(double rho, double topMD, double bottomMD)
            {
                _L.Clear();
                _L.Add(new Layer { Rho = rho, TopMD = Math.Min(topMD,bottomMD), BottomMD = Math.Max(topMD,bottomMD) });
            }

            public void AdjustBit(double newBitMD)
            {
                if (_L.Count == 0) return;
                double total = _L.Sum(x => x.BottomMD - x.TopMD);
                double newTop = Math.Max(0.0, newBitMD - total);
                double cursor = newTop;
                foreach (var x in _L)
                {
                    var len = x.BottomMD - x.TopMD;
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
                    var span = x.BottomMD - x.TopMD;
                    var take = Math.Min(span, rem);
                    x.TopMD += take;
                    rem -= take;
                }
                _L.RemoveAll(x => x.BottomMD - x.TopMD <= 1e-9);

                // re-anchor bottoms to the bit
                AdjustBit(currentBitMD);
            }

            // Replace bottom-most length with given rho (inject at bit)
            public void ReplaceBottomWith(double rho, double len, double bitMD)
            {
                if (len <= 0 || _L.Count == 0) return;
                var last = _L[^1];
                var usable = Math.Min(len, last.BottomMD - last.TopMD);
                var newBottomTop = last.BottomMD - usable;

                // split last
                _L.RemoveAt(_L.Count - 1);
                if (newBottomTop > last.TopMD)
                    _L.Add(new Layer { Rho = last.Rho, TopMD = last.TopMD, BottomMD = newBottomTop });
                _L.Add(new Layer { Rho = rho, TopMD = newBottomTop, BottomMD = last.BottomMD });

                // If len > usable (rare edge), extend with new layer
                var extra = len - usable;
                if (extra > 1e-9)
                    _L.Add(new Layer { Rho = rho, TopMD = Math.Max(0, bitMD - extra), BottomMD = bitMD });

                MergeNeighbors();
            }

            // Add backfill at surface (grow upwards at top)
            public void AddBackfillFromSurface(double rho, double volume_m3)
            {
                if (volume_m3 <= 0) return;
                var topMd = _L.Count > 0 ? _L[0].TopMD : 0.0;
                double len = _geom.LengthForAnnulusVolume_m(topMd, volume_m3); // convert vol→length at current top

                if (_L.Count > 0 && Math.Abs(_L[0].Rho - rho) < 1e-9)
                    _L[0].TopMD = Math.Max(0.0, _L[0].TopMD - len);
                else
                    _L.Insert(0, new Layer { Rho = rho, TopMD = Math.Max(0.0, topMd - len), BottomMD = topMd });
            }

            public double RequiredBackfillForPull(double oldBitMD, double newBitMD)
                => _geom.VolumeOfStringOD_m3(newBitMD, oldBitMD); // pipe OD displacement (correct)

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
                if (_side != Side.Annulus) throw new InvalidOperationException();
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

        // ---------- Core Run ----------
        public List<TripStep> Run(TripInput input)
        {
            var tvdOfMd = input.TvdOfMd;

            double bitMD   = input.StartBitMD_m;
            double step    = Math.Max(0.1, input.Step_m);
            double sabp_kPa = input.InitialSABP_kPa;

            // Stacks
            var stringStack  = new Stack(Side.String,  _geom, tvdOfMd);
            var annulusStack = new Stack(Side.Annulus, _geom, tvdOfMd);

            // Seed: base mud everywhere
            stringStack.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);
            annulusStack.SeedUniform(input.BaseMudDensity_kgpm3, 0.0, bitMD);

            // Slug metadata (does NOT move until contact)
            bool slugInjectedAtBit = false;
            double initialBitMD = bitMD;

            // Backfill bookkeeping
            double backfillRemaining = Math.Max(0, input.FixedBackfillVolume_m3);

            var results = new List<TripStep>(capacity: (int)Math.Ceiling((bitMD - input.EndMD_m) / step) + 8);

            while (bitMD > input.EndMD_m + 1e-9)
            {
                double nextMD = Math.Max(input.EndMD_m, bitMD - step);
                double dL = bitMD - nextMD; // pulled this step

                // 1) Pull pipe: shrink string from top; re-anchor stacks to new bit depth
                stringStack.ShrinkFromTop(dL, bitMD);
                annulusStack.AdjustBit(nextMD);

                // 2) Backfill annulus by pipe OD displacement
                double need = annulusStack.RequiredBackfillForPull(bitMD, nextMD);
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

                // 3) If slug placement has reached the bit, inject remaining slug ONCE at bottom
                if (!slugInjectedAtBit && input.SlugTotalVolume_m3 > 0 && input.SlugPlaceAtMD_m > 0)
                {
                    if (nextMD <= input.SlugPlaceAtMD_m + 1e-6)
                    {
                        // Remaining slug length inside the hole = max(0, PlaceAtMD - pulledFromTop)
                        double pulledFromTop = Math.Max(0.0, initialBitMD - nextMD);
                        double slugLenLeft = Math.Max(0.0, input.SlugPlaceAtMD_m - pulledFromTop);

                        if (slugLenLeft > 0)
                            stringStack.ReplaceBottomWith(input.SlugDensity_kgpm3, slugLenLeft, nextMD);

                        slugInjectedAtBit = true;
                    }
                }

                // 4) Choke control BEFORE slug contact: hold target ESD at bit
                if (!slugInjectedAtBit)
                {
                    double bitTVD = tvdOfMd(nextMD);
                    double P_ann_noSABP = annulusStack.PressureAtBit_kPa(0.0, nextMD);
                    double targetP_kPa  = input.TargetESDAtBit_kgpm3 * G * bitTVD / 1000.0;
                    sabp_kPa = Math.Max(0.0, targetP_kPa - P_ann_noSABP);
                }
                else
                {
                    // AFTER slug contact: simple u-tube equalization step (MVP)
                    // Bring annulus/string bit pressures closer by an incremental drop (no NRV modeled here).
                    double P_ann = annulusStack.PressureAtBit_kPa(sabp_kPa, nextMD);
                    double P_str = stringStack.PressureAtBit_kPa(0.0, nextMD);

                    // If string is heavier at bit, expect annulus pressure to rise and required SABP to fall.
                    // We crudely relax SABP toward equality (you can replace with a bisection + virtual drops later).
                    double delta = (P_ann - P_str);
                    if (delta > 1e-3) sabp_kPa = Math.Max(0.0, sabp_kPa - 0.25 * delta); // relax 25% per step
                }

                // 5) Record
                double bitTvd  = tvdOfMd(nextMD);
                double esdBit  = annulusStack.ESDkgpm3AtTvd(bitTvd,        sabp_kPa, nextMD);
                double esdShoe = annulusStack.ESDkgpm3AtTvd(input.ShoeTvd_m, sabp_kPa, nextMD);

                // Slug span in STRING (if injected); before contact we report planned placement span
                double slugTop = double.NaN, slugBot = double.NaN;
                if (slugInjectedAtBit)
                {
                    var span = stringStack.BottomSpan();
                    if (span.HasValue) { slugTop = span.Value.top; slugBot = span.Value.bottom; }
                }
                else if (input.SlugPlaceAtMD_m > 0)
                {
                    slugTop = 0.0;
                    // the in-hole bottom shortens as you pull from surface; clamp to bit
                    double pulledFromTop = Math.Max(0.0, initialBitMD - nextMD);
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
    }
}
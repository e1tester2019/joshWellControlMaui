using System;
using System.Collections.Generic;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
    public interface IEcdMudCapCalculatorService
    {
        /// <summary>
        /// Run design-only pass: compute slug volume and initial placement to meet TargetESD at Control TVD
        /// and finish with FinalSlugTopTVD when out of hole.
        /// </summary>
        EcdMudCapInput Design(EcdMudCapInput input, IGeometryService geom, Func<double,double> tvdOfMd);

        /// <summary>
        /// Run full simulation (POOH) and return per-step results with layer snapshots for drawing.
        /// </summary>
        List<EcdMudCapStep> Run(EcdMudCapInput input, IGeometryService geom, Func<double,double> tvdOfMd);
    }

    public sealed class EcdMudCapCalculatorService : IEcdMudCapCalculatorService
    {
        private const double G = 9.81;

        public EcdMudCapInput Design(EcdMudCapInput input, IGeometryService geom, Func<double,double> tvdOfMd)
        {
            // Required final slug thickness below control TVD (static ESD match)
            // H_final = (rho_ESD - rho_m) / (rho_s - rho_m) * TVD(control)
            double H_final = Math.Max(0.0, (input.TargetESD_kgpm3 - input.BaseMudDensity_kgpm3)
                                            / Math.Max(1e-9, (input.SlugDensity_kgpm3 - input.BaseMudDensity_kgpm3))
                                            * input.ControlTVD_m);

            double finalTop = Math.Max(0.0, input.ControlTVD_m - H_final);
            // Enforce operator constraint for final slug top
            if (finalTop < input.FinalSlugTopTVD_m)
            {
                // if user insists on a shallower top, raise slug density to compensate (simple solve)
                double numer = (input.TargetESD_kgpm3 - input.BaseMudDensity_kgpm3) * input.ControlTVD_m;
                double denom = Math.Max(1e-9, input.ControlTVD_m - input.FinalSlugTopTVD_m);
                double rho_s_needed = input.BaseMudDensity_kgpm3 + numer / denom;
                input.SlugDensity_kgpm3 = rho_s_needed;
                H_final = (input.TargetESD_kgpm3 - input.BaseMudDensity_kgpm3)
                          / Math.Max(1e-9, (input.SlugDensity_kgpm3 - input.BaseMudDensity_kgpm3))
                          * input.ControlTVD_m;
                finalTop = input.ControlTVD_m - H_final;
            }

            // Predict total drop (simple geometry-only estimate): ΔH_drop ≈ V_removed / A_ann_above
            // We'll run a quick coarse estimate using the OD volume over POOH.
            double totalRemovedAnnulusVol_m3 =
                geom.VolumeInAnnulus_m3(input.EndBitMD_m, input.StartBitMD_m); // OD displacement path

            // convert this volume to an equivalent TVD at surface in annulus; best-effort (use LengthForAnnulusVolume)
            double dropLen_m = geom.LengthForAnnulusVolume_m(0.0, totalRemovedAnnulusVol_m3);
            // NOTE: LengthForAnnulusVolume is MD-based; we’ll assume near-vertical at top (good enough for pre-job).
            double deltaH_drop_m = dropLen_m;

            double initialTop = Math.Max(0.0, finalTop - deltaH_drop_m);
            input.SlugInitialTopTVD_m ??= initialTop;

            // Compute an initial slug volume from TVD span using annulus geometry from the control depth downward.
            // For pre-job we’ll convert desired TVD-thickness to MD length at control neighborhood.
            // If you prefer exact, do a small downward search using A_ann(z).
            double approxMDlen = geom.LengthForAnnulusVolume_m(0.0, 1.0); // m per 1 m³ at surface annulus
            if (approxMDlen <= 1e-6) approxMDlen = 1.0;
            double H_initial = input.ControlTVD_m - input.SlugInitialTopTVD_m.Value;
            double Vslug_guess_m3 = H_initial / approxMDlen; // rough
            input.SlugVolume_m3 ??= Math.Max(0.5, Vslug_guess_m3);

            // Set balancing & dry-pipe default volumes if user hasn’t provided
            input.BalancingVolume_m3 ??= input.SlugVolume_m3;
            input.DryPipeVolume_m3 ??= Math.Max(0.5, 0.25 * input.SlugVolume_m3.Value);

            return input;
        }

        public List<EcdMudCapStep> Run(EcdMudCapInput input, IGeometryService geom, Func<double,double> tvdOfMd)
        {
            // 1) Make sure design fields are populated
            input = Design(input, geom, tvdOfMd);

            // 2) Build layered stacks (string/annulus) with base mud, then paint slugs.
            var ann = new NumericalTripModelService.Stack(NumericalTripModelService.Side.Annulus, geom, tvdOfMd);
            var str = new NumericalTripModelService.Stack(NumericalTripModelService.Side.String,  geom, tvdOfMd);

            double bitMD = input.StartBitMD_m;
            str.SeedUniform(input.BaseMudDensity_kgpm3, 0, bitMD);
            ann.SeedUniform(input.BaseMudDensity_kgpm3, 0, bitMD);

            // Place initial annular slug by painting bottom region up to a depth that yields Input.SlugVolume_m3 from the bit
            // Simpler: inject parcel at bit repeatedly until volume achieved, then let column shift up.
            double remaining = input.SlugVolume_m3!.Value;
            while (remaining > 1e-9)
            {
                double chunk = Math.Min(remaining, 0.5); // 0.5 m³ parcels for a clean column
                ann.InjectParcelAtBit_PushUphole(input.SlugDensity_kgpm3, chunk, bitMD, geom);
                remaining -= chunk;
            }
            // Place balancing slug inside string co-located: paint bottom region with same volume equivalent
            // Convert same volume to a string length at the bit and paint
            {
                double lenStr = geom.LengthForStringVolume_m(0.0, input.BalancingVolume_m3!.Value);
                NumericalTripModelService.StackOps.PaintInterval(str, Math.Max(0, bitMD - lenStr), bitMD, input.BalancingDensity_kgpm3);
            }

            // Place dry-pipe slug at top of string (to generate air gap later)
            {
                double len = geom.LengthForStringVolume_m(0.0, input.DryPipeVolume_m3!.Value);
                // Put it just above the base mud (we’ll structure string after equalization to create air-at-top + slug below)
                NumericalTripModelService.StackOps.PaintInterval(str, 0, Math.Min(len, bitMD), input.DryPipeDensity_kgpm3);
            }

            // 3) Equalize across bit once (string only restructure) to create initial pit gain / air
            var svc = new NumericalTripModelService();
            double sabp_kPa = 0;
            svc.EqualizeAcrossBit_Once(str, ann, ref sabp_kPa, bitMD, input.SlugVolume_m3.Value, geom);

            // 4) Now simulate POOH with step ΔL, recomputing SABP to hold Target ESD@Control
            var steps = new List<EcdMudCapStep>(capacity: (int)Math.Ceiling((input.StartBitMD_m - input.EndBitMD_m) / Math.Max(0.1, input.Step_m)) + 8);
            double targetP_Control_kPa = input.TargetESD_kgpm3 * G * input.ControlTVD_m / 1000.0;
            var pocket = new List<NumericalTripModelService.Layer>();

            while (bitMD > input.EndBitMD_m + 1e-9)
            {
                double nextMD = Math.Max(input.EndBitMD_m, bitMD - Math.Max(0.1, input.Step_m));
                double dL = bitMD - nextMD;

                // Determine float state from bit press (post previous step)
                double Pann_bit = ann.PressureAtBit_kPa(sabp_kPa, bitMD);
                double Pstr_bit = str.PressureAtBit_kPa(0.0, bitMD);
                bool floatClosed = (Pstr_bit <= Pann_bit);

                // Carve bottom by dL
                double mA=0,vA=0,lenA=0,mS=0,vS=0,lenS=0;
                if (!floatClosed)
                {
                    (lenS, mS, vS) = NumericalTripModelService.StackOps.TakeBottomMassByLen(str,  false, dL, geom);
                    (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(ann,  true,  dL, geom);
                    // Add OD displacement to annulus side
                    double vSteel = geom.SteelArea_m2(bitMD) * dL;
                    double rhoA = vA > 1e-12 ? mA / vA : input.BaseMudDensity_kgpm3;
                    mA += rhoA*vSteel; vA += vSteel;
                }
                else
                {
                    (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(ann,  true,  dL, geom);
                    double vSteel = geom.VolumeOfStringOD_m3(bitMD - dL, bitMD);
                    double rhoA = vA > 1e-12 ? mA / vA : input.BaseMudDensity_kgpm3;
                    mA += rhoA*vSteel; vA += vSteel;
                }

                // Move bit
                bitMD = nextMD;

                // Re-anchor stacks
                if (floatClosed)
                {
                    str.TranslateAllLayersBy(-dL, bitMD); // string rides with pipe
                    ann.EnsureInvariants(bitMD);          // annulus stays in well frame
                }
                else
                {
                    str.AdjustBit(bitMD);
                    ann.AdjustBit(bitMD);
                    ann.EnsureInvariants(bitMD);
                }

                // Build pocket (below-bit) for hydrostatics to control TVD if needed
                double vPocket = vA + vS;
                double mPocket = mA + mS;
                double lenPocket = Math.Max(lenA, lenS);
                double rhoMix = vPocket > 1e-12 ? mPocket / vPocket : input.BaseMudDensity_kgpm3;
                NumericalTripModelService.PocketOps.AddBelowBit(pocket, bitMD, rhoMix, lenPocket);

                // Compute ΔP annulus to bit and pocket to control TVD
                var annRows = NumericalTripModelService.SnapshotStackAboveBit(ann, bitMD, tvdOfMd, geom);
                var pokRows = NumericalTripModelService.SnapshotPocketBelowBit(pocket, bitMD, tvdOfMd);
                var annTotals = NumericalTripModelService.Sum(annRows);
                var pokTotals = NumericalTripModelService.Sum(pokRows);

                // SABP to hit Target at Control TVD (surface + ann + pocket = target)
                sabp_kPa = Math.Max(0.0, targetP_Control_kPa - annTotals.DeltaP_kPa - pokTotals.DeltaP_kPa);

                // ESD at control TVD & at bit
                double bitTVD = tvdOfMd(bitMD);
                double esdControl = (annTotals.DeltaP_kPa + pokTotals.DeltaP_kPa + sabp_kPa) / (0.00981 * input.ControlTVD_m);
                double esdBit     = (annTotals.DeltaP_kPa + sabp_kPa) / Math.Max(1e-6, 0.00981 * bitTVD);
                if (esdBit < 0) esdBit = 0;

                // String rows for drawing
                var strRows = NumericalTripModelService.SnapshotStackAboveBit(str, bitMD, tvdOfMd, geom);

                steps.Add(new EcdMudCapStep
                {
                    BitMD_m = bitMD,
                    BitTVD_m = bitTVD,
                    SABP_kPa = sabp_kPa,
                    ESDatControl_kgpm3 = esdControl,
                    ESDatBit_kgpm3 = esdBit,
                    AnnulusDeltaP_kPa = annTotals.DeltaP_kPa,
                    PocketDeltaP_kPa = pokTotals.DeltaP_kPa,
                    LayersAnnulus = ToLayerSnapshots(annRows),
                    LayersString  = ToLayerSnapshots(strRows),
                    LayersPocket  = ToLayerSnapshots(pokRows),
                });
            }

            return steps;
        }

        private static List<LayerSnapshot> ToLayerSnapshots(List<LayerRow> rows)
        {
            var list = new List<LayerSnapshot>(rows.Count);
            foreach (var r in rows)
            {
                list.Add(new LayerSnapshot
                {
                    Side = r.Side,
                    TopMD = r.TopMD,
                    BottomMD = r.BottomMD,
                    TopTVD = r.TopTVD,
                    BottomTVD = r.BottomTVD,
                    Rho_kgpm3 = r.Rho_kgpm3,
                    Volume_m3 = r.Volume_m3,
                    DeltaHydroStaticPressure_kPa = r.DeltaHydroStaticPressure_kPa
                });
            }
            return list;
        }
    }
}
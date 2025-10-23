using System;
using System.Collections.Generic;
using JoshWellControl.Models;

namespace JoshWellControl.Services
{
    public interface IRealTimeTripEngine
    {
        void Initialize(
            Func<double,double> tvdOfMd,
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

        // Field updates
        void OnHoistTo(double newBitMD);                     // you tell engine current bit MD
        void OnTopFill(double volume_m3, double rho_kgpm3);  // you tell engine the actual top-fill you pumped
        void SetSABP(double sabp_kPa);                       // you tell engine what choke you’re holding
        void SetTankVolume(double pits_m3);                  // just stored/echoed back in status

        // Optional: force a pulse now (for “what if”)
        double FirePulseOnce();

        // Status & forecast for UI
        RealTimeStatus GetStatus();
    }

    public sealed class RealTimeStatus
    {
        // “Now”
        public required double BitMD_m { get; init; }
        public required double BitTVD_m { get; init; }
        public required double SABP_kPa { get; init; }
        public required bool FloatClosed { get; init; }
        public required double PstrBit_kPa { get; init; }
        public required double PannBit_kPa { get; init; }
        public required double DP_Bit_kPa { get; init; }
        public required double Crack_kPa { get; init; }
        public required double Reseat_kPa { get; init; }
        public required double RhoAtBit_String_kgpm3 { get; init; }
        public required double ESD_TD_kgpm3 { get; init; }
        public required double Tanks_m3 { get; init; }

        // “Where’s the slug?”
        public required double SlugFrontToBit_m { get; init; } // MD distance (string side) from slug front to bit

        // Forecasts
        public required bool WillOpenNow { get; init; }        // DP_Bit >= Crack?
        public required double MD_ToOpenIfClosed_m { get; init; } // how much further hoist until we expect crack (estimate)
        public required double ExpectedPitGainIfOpen_m3 { get; init; } // simulate one parcel-pulse on clones
        public required double ExpectedAnnulusESD_TD_kgpm3 { get; init; } // post-pulse projection

        // Reporting: pit gain and slug position
        public required double LastPulsePitGain_m3 { get; init; }
        public required double CumulativePitGain_m3 { get; init; }
        public required bool   HasSlugInString { get; init; }
        public required double SlugTopMD_m { get; init; }      // MD of the heavy block top nearest the bit
        public required double SlugTopTVD_m { get; init; }     // TVD of that top
        public required double SlugBlockLen_m { get; init; }   // MD length of heavy block
        public required double SlugBlockVol_m3 { get; init; }  // volume of heavy block (string geometry)
    }

    public sealed class RealTimeTripEngine : IRealTimeTripEngine
    {
        private const double G = 9.81;
        private const double EPS = 1e-9;

        // External plumbing
        private IGeometryService _geom = default!;
        private Func<double,double> _tvdOfMd = default!;
        public IGeometryService Geometry => _geom;

        // Working columns
        private NumericalTripModelService.Stack _str = default!;
        private NumericalTripModelService.Stack _ann = default!;
        private readonly List<NumericalTripModelService.Layer> _pocket = new();

        // Control + config
        private double _bitMD;
        private double _shoeTvd_m;
        private double _targetESD_TD_kgpm3;
        private double _sabp_kPa;
        private double _parcelVol_m3;
        private double _crack_kPa, _reseat_kPa;

        // Book-keeping
        private double _tanks_m3;
        private bool _wasClosedPrev = true;
        private double _lastPulsePitGain_m3 = 0.0;
        private double _cumPulsePitGain_m3  = 0.0;
        
        public bool IsInitialized =>
            _geom is not null && _str is not null && _ann is not null && _tvdOfMd is not null;

        public void Initialize(
            Func<double,double> tvdOfMd,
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
            _geom = geom;
            _tvdOfMd = tvdOfMd;
            _bitMD = bitMD;
            _shoeTvd_m = shoeTvd_m;
            _targetESD_TD_kgpm3 = targetESD_TD_kgpm3;
            _sabp_kPa = initialSABP_kPa;
            _parcelVol_m3 = Math.Max(1e-6, parcelVol_m3);
            _crack_kPa = crack_kPa;
            _reseat_kPa = reseat_kPa;

            _str = new NumericalTripModelService.Stack(NumericalTripModelService.Side.String, geom, tvdOfMd);
            _ann = new NumericalTripModelService.Stack(NumericalTripModelService.Side.Annulus, geom, tvdOfMd);

            // base everywhere
            _str.SeedUniform(baseRho_kgpm3, 0.0, _bitMD);
            _ann.SeedUniform(baseRho_kgpm3, 0.0, _bitMD);

            // lay slug in string (0..slugTopMD_m)
            if (slugRho_kgpm3 > 0 && slugTopMD_m > 0)
                NumericalTripModelService.StackOps.PaintInterval(_str, 0.0, Math.Min(_bitMD, slugTopMD_m), slugRho_kgpm3);

            // optional: one-time parcel equalization to pits (if you want it now, else skip)
            // (We’ll start live without mutating initial condition.)
        }

        public void SetSABP(double sabp_kPa) => _sabp_kPa = Math.Max(0.0, sabp_kPa);
        public void SetTankVolume(double pits_m3) => _tanks_m3 = Math.Max(0.0, pits_m3);

        public void OnTopFill(double volume_m3, double rho_kgpm3)
        {
            if (volume_m3 <= 1e-12) return;
            // Push annulus down from surface by this volume (like your AddBackfillFromSurface)
            _ann.AddBackfillFromSurface(rho_kgpm3, volume_m3, _bitMD);
            _tanks_m3 = Math.Max(0.0, _tanks_m3 - volume_m3);
        }

        public void OnHoistTo(double newBitMD)
        {
            if (newBitMD >= _bitMD - 1e-9) return; // only trip-out
            double dL = _bitMD - newBitMD;
            double oldBitMD = _bitMD;

            // Decide float state BEFORE changes
            double Pann_bit = _ann.PressureAtBit_kPa(_sabp_kPa, oldBitMD);
            double Pstr_bit = _str.PressureAtBit_kPa(0.0, oldBitMD);
            bool floatClosed = (Pstr_bit <= Pann_bit);
            bool justCracked = (!floatClosed) && _wasClosedPrev;

            // If just cracked, execute a parcel pulse (String→Ann), SABP retuned to target@TD each parcel
            if (justCracked)
            {
                double moved_m3 = SlugPulseOnceInternal(
                    ref _sabp_kPa, oldBitMD, _reseat_kPa, _parcelVol_m3, _tvdOfMd, _targetESD_TD_kgpm3, enableDebug:false);
                _lastPulsePitGain_m3 = moved_m3;
                _cumPulsePitGain_m3  += moved_m3;
                if (moved_m3 > 1e-12) _tanks_m3 += moved_m3; // pit gain
                // refresh pressures
                Pann_bit = _ann.PressureAtBit_kPa(_sabp_kPa, oldBitMD);
                Pstr_bit = _str.PressureAtBit_kPa(0.0, oldBitMD);
                floatClosed = (Pstr_bit <= Pann_bit);
            }

            // Now hoist by dL:
            if (floatClosed)
            {
                // String rides uphole in WELL frame (translate by -dL)
                _str.TranslateAllLayersBy(-dL, oldBitMD);
                // Annulus: carve bottom annulus that feeds below-bit pocket and add OD displacement to annulus flow
                var (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(_ann, true, dL, _geom);
                double vOD = _geom.VolumeOfStringOD_m3(oldBitMD - dL, oldBitMD);
                double rhoAnn = vA > 1e-12 ? (mA / vA) : EstimateAnnulusRhoNearBit();
                // push OD displacement as same-density parcel at bit (uphole)
                if (vOD > 1e-12) _ann.InjectParcelAtBit_PushUphole(rhoAnn, vOD, oldBitMD, _geom);

                _ann.EnsureInvariants(oldBitMD);
            }
            else
            {
                // OPEN: both sides flow across the bit this step; re-anchor is OK after carving
                var (lenS, mS, vS) = NumericalTripModelService.StackOps.TakeBottomMassByLen(_str, false, dL, _geom);
                var (lenA, mA, vA) = NumericalTripModelService.StackOps.TakeBottomMassByLen(_ann, true, dL, _geom);
                double vOD = _geom.SteelArea_m2(oldBitMD) * dL;
                double rhoAnn = vA > 1e-12 ? (mA / vA) : EstimateAnnulusRhoNearBit();
                // add OD to annular flow
                mA += rhoAnn * vOD; vA += vOD;

                // simple mixed slice to pocket (optional in real-time; you can also drop pocket entirely)
                double rhoMix = (vS + vA) > 1e-12 ? (mS + mA) / (vS + vA) : rhoAnn;
                // stash one mixed slice under bit (for completeness)
                PocketAddBelowBit(_pocket, oldBitMD - dL, rhoMix, dL);

                _ann.AdjustBit(newBitMD);
                _str.AdjustBit(newBitMD);
                _ann.EnsureInvariants(newBitMD);
            }

            // Finally update bit and clamp both columns
            _bitMD = newBitMD;
            _str.EnsureInvariants(_bitMD);
            _ann.EnsureInvariants(_bitMD);

            _wasClosedPrev = floatClosed;
        }

        public double FirePulseOnce()
        {
            double moved = SlugPulseOnceInternal(
                ref _sabp_kPa, _bitMD, _reseat_kPa, _parcelVol_m3, _tvdOfMd, _targetESD_TD_kgpm3, enableDebug:true);
            _lastPulsePitGain_m3 = moved;
            _cumPulsePitGain_m3  += moved;
            _tanks_m3            += moved;
            return moved;
        }

        public RealTimeStatus GetStatus()
        {
            if (!IsInitialized)
                throw new InvalidOperationException("RealTimeTripEngine.Initialize(...) must be called before GetStatus().");
            
            double bitTvd = _tvdOfMd(_bitMD);
            double tdTvd = _tvdOfMd(_bitMD); // TD for this live section (if you want fixed TD, set from init)
            double Pann = _ann.PressureAtBit_kPa(_sabp_kPa, _bitMD);
            double Pstr = _str.PressureAtBit_kPa(0.0, _bitMD);
            bool closed = (Pstr <= Pann);
            double dP = Pstr - Pann;
            double rhoAtBit = RhoAtBit(_str, _bitMD);

            // ESD at TD (annulus + pocket to TD)
            var totalsAnn = SumRowsAboveBit(_ann, _bitMD, _tvdOfMd, _geom);
            var totalsPok = SumPocket(_pocket, _bitMD, _tvdOfMd);
            double targetP_TD_kPa = _targetESD_TD_kgpm3 * G * tdTvd / 1000.0;
            double esdTD = (totalsAnn.dP_kPa + totalsPok.dP_kPa + _sabp_kPa) / 0.00981 / Math.Max(tdTvd, 1e-6);

            // Where’s the slug front vs bit?
            double distSlugToBit = DistanceSlugFrontToBit_m(_str, _bitMD, rhoAtBitThreshold: rhoAtBit + 1e-6);

            // Compute slug-block info
            double baseRho = InferBaseRho();
            double slugRho = InferSlugRho();
            var slug = EstimateSlugTopInString(_bitMD, slugRho, baseRho);

            // Forecasts
            // A) if closed, estimate MD to crack by translating string until dP >= crack
            double mdToOpen = closed ? EstimateMDToCrack(_str, _ann, _bitMD, _sabp_kPa, _crack_kPa, _geom) : 0.0;

            // B) If open now or nearly, simulate one pulse on clones to estimate pit gain & post-pulse ESD
            double expectedPitGain = 0.0, expectedESD = esdTD;
            if (!closed || dP >= _crack_kPa - 1e-6)
            {
                (expectedPitGain, expectedESD) = PredictOnePulsePitGainAndESD(
                    _str, _ann, _pocket, _bitMD, _sabp_kPa, _reseat_kPa, _parcelVol_m3, _tvdOfMd, _geom, _targetESD_TD_kgpm3);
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
                SlugFrontToBit_m = distSlugToBit,
                WillOpenNow = (dP >= _crack_kPa - 1e-6),
                MD_ToOpenIfClosed_m = mdToOpen,
                ExpectedPitGainIfOpen_m3 = expectedPitGain,
                ExpectedAnnulusESD_TD_kgpm3 = expectedESD,
                LastPulsePitGain_m3   = _lastPulsePitGain_m3,
                CumulativePitGain_m3  = _cumPulsePitGain_m3,
                HasSlugInString       = slug.ok,
                SlugTopMD_m           = slug.ok ? slug.topMD  : -1,
                SlugTopTVD_m          = slug.ok ? slug.topTVD : -1,
                SlugBlockLen_m        = slug.ok ? slug.lenMD  : 0,
                SlugBlockVol_m3       = slug.ok ? slug.vol_m3 : 0
            };
        }

        // ----------------- internals -----------------

        private double SlugPulseOnceInternal(
            ref double sabp_kPa, double bitMD, double reseat_kPa, double parcelVol_m3,
            Func<double,double> tvdOfMd, double targetESD_TD_kgpm3, bool enableDebug)
        {
            // Use your new helper (already added in NumericalTripModelService)
            double targetP_TD_kPa = targetESD_TD_kgpm3 * G * tvdOfMd(bitMD) / 1000.0;

            return SlugPulse_Parcels(
                _str, _ann, ref sabp_kPa,
                bitMD, reseat_kPa, parcelVol_m3,
                _geom, tvdOfMd, targetP_TD_kPa, _pocket, enableDebug);
        }

        // same body you added earlier; referenced here
        private static double SlugPulse_Parcels(
            NumericalTripModelService.Stack stringStack,
            NumericalTripModelService.Stack annulusStack,
            ref double sabp_kPa,
            double bitMD,
            double reseat_kPa,
            double parcelVol_m3,
            IGeometryService geom,
            Func<double,double> tvdOfMd,
            double targetP_TD_kPa,
            List<NumericalTripModelService.Layer> pocketLayers,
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

                // One parcel from STRING bottom by volume→length conversion
                double reqLenStr = geom.LengthForStringVolume_m(0.0, parcelVol_m3);
                var (lenS, mS, vS) = NumericalTripModelService.StackOps.TakeBottomMassByLen(stringStack, false, reqLenStr, geom);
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
                var totalsPocketLoop  = SumPocket(pocketLayers, bitMD, tvdOfMd);
                var totalsAnnulusLoop = SumRowsAboveBit(annulusStack, bitMD, tvdOfMd, geom);
                double sabp_raw_loop  = Math.Max(0.0, targetP_TD_kPa - totalsPocketLoop.dP_kPa - totalsAnnulusLoop.dP_kPa);
                sabp_kPa = Math.Max(0.0, sabp_raw_loop);
            }

            return moved_m3;
        }

        // Clone columns, run one full parcel pulse (until reseat) on the clones, and report (pitGain, ESD@TD)_after.
        private static (double pitGain_m3, double esdTD_kgpm3) PredictOnePulsePitGainAndESD(
            NumericalTripModelService.Stack str,
            NumericalTripModelService.Stack ann,
            List<NumericalTripModelService.Layer> pocket,
            double bitMD,
            double sabp_kPa,
            double reseat_kPa,
            double parcelVol_m3,
            Func<double,double> tvdOfMd,
            IGeometryService geom,
            double targetESD_TD_kgpm3)
        {
            // Clone stacks
            var sC = Clone(str);
            var aC = Clone(ann);
            // Clone pocket (shallow copy of layers)
            var pC = new List<NumericalTripModelService.Layer>(pocket.Count);
            foreach (var L in pocket)
                pC.Add(new NumericalTripModelService.Layer { Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD });

            // Compute target P@TD
            double tdTvd = tvdOfMd(bitMD);
            double targetP_TD_kPa = targetESD_TD_kgpm3 * G * tdTvd / 1000.0;

            // Run a full pulse on clones
            double sabp_local = sabp_kPa;
            double moved_m3 = SlugPulse_Parcels(
                sC, aC, ref sabp_local,
                bitMD, reseat_kPa, parcelVol_m3,
                geom, tvdOfMd, targetP_TD_kPa, pC, enableDebug:false);

            // ESD after pulse on clones
            var totalsAnn = SumRowsAboveBit(aC, bitMD, tvdOfMd, geom);
            var totalsPok = SumPocket(pC, bitMD, tvdOfMd);
            double esdTD = (totalsAnn.dP_kPa + totalsPok.dP_kPa + sabp_local) / 0.00981 / Math.Max(tdTvd, 1e-6);

            return (moved_m3, esdTD);
        }

        private static void PocketAddBelowBit(List<NumericalTripModelService.Layer> pocket, double bitMD, double rho, double len)
        {
            if (len <= EPS) return;
            pocket.Add(new NumericalTripModelService.Layer { Rho = rho, TopMD = bitMD, BottomMD = bitMD + len });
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
        // Returns (ok, topMD, topTVD, botMD, lenMD, vol_m3) for the heavy block nearest the bit
        private (bool ok, double topMD, double topTVD, double botMD, double lenMD, double vol_m3)
        EstimateSlugTopInString(double bitMD, double slugRho_kgpm3, double baseRho_kgpm3, double tol = 5.0)
        {
            double thr = 0.5 * (slugRho_kgpm3 + baseRho_kgpm3); // midpoint threshold
            var Ls = _str.DebugLayers;
            if (Ls.Count == 0) return (false, 0, 0, 0, 0, 0);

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

            if (top is null || bot is null || bot <= top) return (false, 0, 0, 0, 0, 0);

            double len = bot.Value - top.Value;
            double vol = _geom.VolumeInString_m3(top.Value, bot.Value);
            double tvdTop = _tvdOfMd(top.Value);
            return (true, top.Value, tvdTop, bot.Value, len, vol);
        }

        private static (double tvd_m, double dP_kPa) SumRowsAboveBit(
            NumericalTripModelService.Stack stack, double bitMD, Func<double,double> tvdOfMd, IGeometryService geom)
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
            List<NumericalTripModelService.Layer> pocket, double bitMD, Func<double,double> tvdOfMd)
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

        private static double DistanceSlugFrontToBit_m(NumericalTripModelService.Stack str, double bitMD, double rhoAtBitThreshold)
        {
            // Walk up from bottom of string to find the first non-air heavier cut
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
            return dist; // rough; you can refine if needed
        }

        private static double EstimateMDToCrack(
            NumericalTripModelService.Stack str, NumericalTripModelService.Stack ann, double bitMD,
            double sabp_kPa, double crack_kPa, IGeometryService geom)
        {
            // Clone + translate in small increments until dP >= crack
            var sC = Clone(str); var aC = Clone(ann);
            double acc = 0.0;
            const double step = 1.0; // 1 m resolution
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

        private static NumericalTripModelService.Stack Clone(NumericalTripModelService.Stack src)
        {
            var dst = new NumericalTripModelService.Stack(src.Side, 
                (IGeometryService)typeof(NumericalTripModelService.Stack)
                    .GetField("_geom", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .GetValue(src)!,
                (Func<double,double>)typeof(NumericalTripModelService.Stack)
                    .GetField("_tvd", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .GetValue(src)!);
            foreach (var L in src.DebugLayers)
                dst.DebugLayers.Add(new NumericalTripModelService.Layer { Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD });
            return dst;
        }
        
        public sealed record TripStepLogRow(
            int Index,
            double OldBitMD_m,
            double BitMD_m,
            bool FloatClosed,
            string FloatIntent,            // "Closed", "Near-crack", "Open"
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

        public TripStepLogRow RunSingleStep(
            int stepIndex,
            double pullLength_m,
            double? topFill_m3,
            double? topFillRho_kgpm3,
            double holdSABP_kPa,
            double? overrideBackfillRho_kgpm3 = null)
        {
            // 1) Apply SABP
            SetSABP(holdSABP_kPa);

            // 2) Pre-step status
            var s0 = GetStatus();
            double oldBit = s0.BitMD_m;

            // 3) Optional top-fill BEFORE hoist (how it’s usually done in the field)
            double actualFill = Math.Max(0.0, topFill_m3 ?? 0.0);
            double actualFillRho = Math.Max(0.0, topFillRho_kgpm3 ?? 0.0);
            if (actualFill > 1e-12 && actualFillRho > 0)
                OnTopFill(actualFill, actualFillRho);

            // 4) Predict pulse intent (if open or near crack)
            var pre = GetStatus();
            bool nearCrack = !pre.FloatClosed && pre.DP_Bit_kPa < (pre.Crack_kPa + 200); // 200 kPa “near”
            double expectedPitGain = pre.ExpectedPitGainIfOpen_m3;

            // 5) Recommended backfill for THIS hoist (wet vs dry, minus expected pit gain if likely to pulse)
            double dL = Math.Max(0.0, oldBit - Math.Max(0.0, oldBit - pullLength_m));
            double baseReco = pre.FloatClosed
                ? _geom.VolumeOfStringOD_m3(oldBit - dL, oldBit)               // wet (float closed)
                : _geom.SteelArea_m2(oldBit) * dL;                             // dry (float open)
            double likelyPulseAdj = (!pre.FloatClosed || nearCrack) ? expectedPitGain : 0.0;
            double recommendedBackfill = Math.Max(0.0, baseReco - likelyPulseAdj);
            double recoRho = overrideBackfillRho_kgpm3 ?? InferBaseRho();

            // 6) Hoist
            OnHoistTo(oldBit - dL); // handles closed/open, parcel pulse on justCracked, OD displacement, etc.

            // 7) Post-step status
            var s1 = GetStatus();

            // Float intent label
            string intent =
                s1.FloatClosed ? "Closed" :
                (s1.DP_Bit_kPa >= s1.Crack_kPa - 1e-6 ? "Open" : "Near-crack");

            // Pit gain this step is (cum - previous cum), but we only have s1.LastPulse + Cum.
            // To keep it simple here we use the reported last pulse from engine for this step.
            double pitGainThisStep = s1.LastPulsePitGain_m3;

            return new TripStepLogRow(
                stepIndex,
                OldBitMD_m: oldBit,
                BitMD_m: s1.BitMD_m,
                FloatClosed: s1.FloatClosed,
                FloatIntent: intent,
                PstrBit_kPa: s1.PstrBit_kPa,
                PannBit_kPa: s1.PannBit_kPa,
                DP_Bit_kPa: s1.DP_Bit_kPa,
                SABP_kPa: s1.SABP_kPa,
                ESD_TD_kgpm3: s1.ESD_TD_kgpm3,
                ExpectedPitGain_m3: expectedPitGain,
                RecommendedBackfill_m3: recommendedBackfill,
                RecommendedBackfillRho_kgpm3: recoRho,
                ActualTopFill_m3: actualFill,
                ActualTopFillRho_kgpm3: actualFillRho,
                PitGainFromPulse_m3: pitGainThisStep,
                Tanks_m3: s1.Tanks_m3
            );
        }
        
        // Preview helper used by TripStepBuilderViewModel:
// Applies optional top-fill on CLONES, then simulates one parcel pulse (no hoist) on the clones.
// Returns the expected pit gain (m³) from that pulse and the post-pulse ESD@TD (kg/m³).
        public (double pitGain_m3, double esdTD_kgpm3) PredictOnePulsePitGainAndESD_ForDraft(
            double pull_m,
            double topFill_m3,
            double topFillRho_kgpm3,
            double holdSABP_kPa)
        {
            // 1) Clone current state
            var sC = Clone(_str);
            var aC = Clone(_ann);

            // clone pocket
            var pC = new List<NumericalTripModelService.Layer>(_pocket.Count);
            foreach (var L in _pocket)
                pC.Add(new NumericalTripModelService.Layer { Rho = L.Rho, TopMD = L.TopMD, BottomMD = L.BottomMD });

            double bitMD = _bitMD;
            double sabp  = Math.Max(0.0, holdSABP_kPa);

            // 2) Optional top-fill BEFORE pulse (matches how the UI previews)
            if (topFill_m3 > 1e-12 && topFillRho_kgpm3 > 0)
                aC.AddBackfillFromSurface(topFillRho_kgpm3, topFill_m3, bitMD);

            // 3) Compute target P@TD from current target ESD
            double tdTvd = _tvdOfMd(bitMD);
            double targetP_TD_kPa = _targetESD_TD_kgpm3 * G * tdTvd / 1000.0;

            // 4) Run a single “pulse until reseat” on clones (no hoist in preview)
            double moved_m3 = SlugPulse_Parcels(
                sC, aC, ref sabp,
                bitMD, _reseat_kPa, Math.Max(1e-6, _parcelVol_m3),
                _geom, _tvdOfMd, targetP_TD_kPa, pC,
                enableDebug: false);

            // 5) Post-pulse ESD@TD on clones
            var totalsAnn = SumRowsAboveBit(aC, bitMD, _tvdOfMd, _geom);
            var totalsPok = SumPocket(pC, bitMD, _tvdOfMd);
            double esdTD = (totalsAnn.dP_kPa + totalsPok.dP_kPa + sabp) / 0.00981 / Math.Max(tdTvd, 1e-6);

            return (moved_m3, esdTD);
        }
    }
}
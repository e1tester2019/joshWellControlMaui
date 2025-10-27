namespace JoshWellControl.Services
{
    public sealed class RealTimeStatus
    {
        // “Now”
        public double BitMD_m { get; init; }
        public double BitTVD_m { get; init; }
        public double SABP_kPa { get; init; }
        public bool   FloatClosed { get; init; }
        public double PstrBit_kPa { get; init; }
        public double PannBit_kPa { get; init; }
        public double DP_Bit_kPa  { get; init; }
        public double Crack_kPa   { get; init; }
        public double Reseat_kPa  { get; init; }
        public double RhoAtBit_String_kgpm3 { get; init; }
        public double ESD_TD_kgpm3 { get; init; }
        public double Tanks_m3 { get; init; }

        // “Where’s the slug?”
        public double SlugFrontToBit_m { get; init; } // MD distance in STRING from slug front to bit

        // Forecasts
        public bool   WillOpenNow { get; init; }                // DP_Bit >= Crack?
        public double MD_ToOpenIfClosed_m { get; init; }        // extra hoist to crack
        public double ExpectedPitGainIfOpen_m3 { get; init; }   // one pulse on clones
        public double ExpectedAnnulusESD_TD_kgpm3 { get; init; } // post-pulse projection

        // Reporting: pit gain and slug position
        public double LastPulsePitGain_m3 { get; init; }
        public double CumulativePitGain_m3 { get; init; }
        public bool   HasSlugInString { get; init; }
        public double SlugTopMD_m { get; init; }
        public double SlugTopTVD_m { get; init; }
        public double SlugBlockLen_m { get; init; }
        public double SlugBlockVol_m3 { get; init; }

        // Handy factory for a safe default (pre-init)
        public static RealTimeStatus Empty(double bitMD = 0, double bitTvd = 0) => new()
        {
            BitMD_m = bitMD,
            BitTVD_m = bitTvd,
            SABP_kPa = 0,
            FloatClosed = true,
            PstrBit_kPa = 0,
            PannBit_kPa = 0,
            DP_Bit_kPa = 0,
            Crack_kPa = 0,
            Reseat_kPa = 0,
            RhoAtBit_String_kgpm3 = 0,
            ESD_TD_kgpm3 = 0,
            Tanks_m3 = 0,
            SlugFrontToBit_m = 0,
            WillOpenNow = false,
            MD_ToOpenIfClosed_m = 0,
            ExpectedPitGainIfOpen_m3 = 0,
            ExpectedAnnulusESD_TD_kgpm3 = 0,
            LastPulsePitGain_m3 = 0,
            CumulativePitGain_m3 = 0,
            HasSlugInString = false,
            SlugTopMD_m = -1,
            SlugTopTVD_m = -1,
            SlugBlockLen_m = 0,
            SlugBlockVol_m3 = 0
        };
    }
}
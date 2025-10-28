using System.Collections.Generic;

namespace JoshWellControl.Models
{
    public sealed class EcdMudCapInput
    {
        public double TargetESD_kgpm3 { get; set; } = 1320;
        public double BaseMudDensity_kgpm3 { get; set; } = 1200;
        public double SlugDensity_kgpm3 { get; set; } = 1800;
        public double BalancingDensity_kgpm3 { get; set; } = 1800;
        public double DryPipeDensity_kgpm3 { get; set; } = 2120;

        public double ControlTVD_m { get; set; } = 2910;      // z_c
        public double FinalSlugTopTVD_m { get; set; } = 2040;  // when out of hole
        public double Step_m { get; set; } = 10;

        // Bit path
        public double StartBitMD_m { get; set; } = 4220;
        public double EndBitMD_m { get; set; } = 0;

        // Optional: If you want to override slug sizing
        public double? SlugInitialTopTVD_m { get; set; } // initial placement (predicted top)
        public double? SlugVolume_m3 { get; set; }
        public double? BalancingVolume_m3 { get; set; }
        public double? DryPipeVolume_m3 { get; set; }
    }
    
    /// <summary>
    /// Serializable holder for ECD Mud Cap parameters and design results.
    /// Mirrors EcdMudCapInput so the VM can LoadFromState / FlushToState easily.
    /// </summary>
    public sealed class EcdMudCapState
    {
        public double TargetESD_kgpm3 { get; set; }
        public double BaseMudDensity_kgpm3 { get; set; }
        public double SlugDensity_kgpm3 { get; set; }
        public double BalancingDensity_kgpm3 { get; set; }
        public double DryPipeDensity_kgpm3 { get; set; }

        public double ControlTVD_m { get; set; }
        public double FinalSlugTopTVD_m { get; set; }
        public double Step_m { get; set; }

        public double StartBitMD_m { get; set; }
        public double EndBitMD_m { get; set; }

        public double? SlugInitialTopTVD_m { get; set; }
        public double? SlugVolume_m3 { get; set; }
        public double? BalancingVolume_m3 { get; set; }
        public double? DryPipeVolume_m3 { get; set; }
    }

    public sealed class EcdMudCapStep
    {
        public double BitMD_m { get; set; }
        public double BitTVD_m { get; set; }

        public double SABP_kPa { get; set; }
        public double ESDatBit_kgpm3 { get; set; }
        public double ESDatControl_kgpm3 { get; set; }

        public double AnnulusDeltaP_kPa { get; set; }
        public double PocketDeltaP_kPa { get; set; }

        // Snapshots for drawing
        public List<LayerSnapshot> LayersAnnulus { get; set; } = new();
        public List<LayerSnapshot> LayersString  { get; set; } = new();
        public List<LayerSnapshot> LayersPocket  { get; set; } = new();
    }

    public sealed class LayerSnapshot
    {
        public string Side { get; set; } = "";       // "Annulus" | "String" | "Pocket"
        public double TopMD { get; set; }
        public double BottomMD { get; set; }
        public double TopTVD { get; set; }
        public double BottomTVD { get; set; }
        public double Rho_kgpm3 { get; set; }
        public double Volume_m3 { get; set; } // optional
        public double DeltaHydroStaticPressure_kPa { get; set; }
    }
}
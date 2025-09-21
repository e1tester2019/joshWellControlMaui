using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public sealed partial class TripSettings : ObservableObject
{
	public double StartMD_m { get; set; }
	public double EndMD_m { get; set; } // usually 0
	public double Step_m { get; set; } = 2.0;
	public double BaseMudDensity_kgpm3 { get; set; }
	public double DesiredOverKillDensity_kgpm3 { get; set; }
	public double InitialSABP_kPa { get; set; } // starting choke target
	public double CrackFloatsPressure_kPa { get; set; }
	public double PorePressurePlusOverKill_kgpm3 { get; set; }
		
	public bool HoldSABPConstant { get; set; } = true; // else follow model feedback later
}
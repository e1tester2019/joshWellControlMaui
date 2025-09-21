namespace JoshWellControl.Models;

public sealed class BackfillPlan
{
	public double FixedVolume_m3 { get; set; }
	public double BackfillDensity_kgpm3 { get; set; } // for the fixed-volume phase
	public bool SwitchToBaseAfterFixed { get; set; } = true;
}
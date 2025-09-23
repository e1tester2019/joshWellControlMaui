namespace JoshWellControl.Models;

public sealed class LayerRow
{
	public string Side { get; init; } = "";     // "Annulus" | "String" | "Pocket"
	public double TopMD { get; init; }
	public double BottomMD { get; init; }
	public double TopTVD { get; init; }
	public double BottomTVD { get; init; }
	public double Rho_kgpm3 { get; init; }
	public double Volume_m3 { get; init; }
	public double DeltaHydroStaticPressure_kPa { get; set; }
}
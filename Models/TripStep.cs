namespace JoshWellControl.Models;

public sealed class TripStep
{
	public double BitMD_m { get; init; }
	public double BitTVD_m { get; init; }
	public double ESDatBit_kgpm3 { get; init; }
	public double ESDatShoe_kgpm3 { get; init; }
	public double SABP_kPa { get; init; }
	public double SlugTopMD_m { get; init; }
	public double SlugBottomMD_m { get; init; }
	public double BackfillRemaining_m3 { get; init; }
}
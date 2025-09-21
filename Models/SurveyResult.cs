namespace JoshWellControl.Models;

public sealed class SurveyResult
{
	public double MD_m { get; init; }
	public double Inc_deg { get; init; }
	public double Azi_deg { get; init; }

	public double TVD_m { get; init; }
	public double North_m { get; init; }
	public double East_m { get; init; }

	public double VS_m { get; init; }                 // Vertical Section along ref azimuth
	public double DLS_deg_per_30m { get; init; }      // Dogleg Severity
	public double BuildRate_deg_per_30m { get; init; } // ΔInc per 30m
	public double TurnRate_deg_per_30m { get; init; }  // ΔAzi per 30m (right-hand positive)
}
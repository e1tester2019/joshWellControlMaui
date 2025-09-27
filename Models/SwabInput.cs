namespace JoshWellControl.Models;

public sealed class SwabInput
{
	// Fluid & rheology
	public double Rho_kgpm3 { get; set; }                 // mud density
	public SwabModelType Model { get; set; } = SwabModelType.SimpleBingham;

	// Power-law (if Model = PowerLaw)
	public double? PL_K_Pa_s_n { get; set; }              // K [Pa·s^n]
	public double? PL_n { get; set; }                     // n [-]

	// Bingham (if Model = Bingham)
	public double? BG_YieldStress_Pa { get; set; }        // τy [Pa]
	public double? BG_PlasticVisc_Pa_s { get; set; }      // PV [Pa·s]

	// Hoisting & path
	public double HoistSpeed_mps { get; set; }            // up pipe speed
	public double StartMD_m { get; set; }                 // deeper MD
	public double EndMD_m { get; set; }                   // shallower MD
	public double Step_m { get; set; } = 5.0;             // integration step

	// Geometry fudge
	public double EccentricityFactor { get; set; } = 1.0; // 1.0..1.3 conservative bump

	// SABP guidance
	public double SabpSafetyFactor { get; set; } = 1.15;
	
	public double? Theta600 {get; set;}
	public double? Theta300 {get; set;}
	
	
}